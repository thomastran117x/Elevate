using backend.main.features.events;
using backend.main.features.payment;
using backend.main.shared.exceptions.http;
using backend.main.shared.utilities.logger;

using Stripe;
using Stripe.Checkout;

namespace backend.main.features.payment
{
    public class StripePaymentService : IPaymentService
    {
        private readonly IPaymentRepository _paymentRepository;
        private readonly IEventsService _eventsService;
        private readonly string _webhookSecret;

        public StripePaymentService(
            IPaymentRepository paymentRepository,
            IEventsService eventsService)
        {
            _paymentRepository = paymentRepository;
            _eventsService = eventsService;

            StripeConfiguration.ApiKey = Environment.GetEnvironmentVariable("STRIPE_API_KEY")
                ?? throw new InvalidOperationException("STRIPE_API_KEY is not configured.");

            _webhookSecret = Environment.GetEnvironmentVariable("STRIPE_WEBHOOK_SECRET")
                ?? throw new InvalidOperationException("STRIPE_WEBHOOK_SECRET is not configured.");
        }

        public async Task<Payment> CreatePaymentSession(int userId, string userRole, int eventId, string? idempotencyKey = null)
        {
            try
            {
                // 1. Idempotency: return the existing payment for this key immediately.
                if (!string.IsNullOrEmpty(idempotencyKey))
                {
                    var keyed = await _paymentRepository.GetByIdempotencyKeyAsync(idempotencyKey);
                    if (keyed != null)
                        return keyed;
                }

                await _eventsService.EnsureCanViewEventAsync(eventId, userId, userRole);
                var ev = await _eventsService.GetEvent(eventId);

                // Viewable no longer implies registerable. Paused and cancelled events both keep
                // their detail page so people who already signed up do not lose it, which means
                // this path can be reached for an event that is off sale — and unlike every other
                // write path it never checked. Taking money for a registration the product says
                // is closed is the worst version of that gap.
                //
                // Deliberately placed after the idempotency early-return above: a client retrying
                // a request it made before the pause is the same logical attempt, and should get
                // its existing payment back rather than a new error.
                if (!EventLifecyclePolicy.AllowsRegistration(ev.LifecycleState))
                    throw new ConflictException("Registration is only available for published events.");

                if (ev.registerCost == 0)
                    throw new BadRequestException("This event is free and does not require payment.");

                // 2. Atomically claim or fetch an active payment slot.
                //    The serializable transaction inside prevents concurrent inserts.
                var stub = new Payment
                {
                    UserId = userId,
                    EventId = eventId,
                    Amount = ev.registerCost,
                    Currency = "usd",
                    Status = PaymentStatus.Pending,
                    IdempotencyKey = idempotencyKey
                };

                var active = await _paymentRepository.GetOrCreateActiveAsync(userId, eventId, stub);

                if (active.Status == PaymentStatus.Succeeded)
                    throw new ConflictException("You have already paid for this event.");

                // 3. Reuse the existing checkout URL if this slot already has one
                //    (e.g. a previous request created the Stripe session but the client retried).
                if (active.CheckoutUrl != null)
                    return active;

                // 4. Create Stripe Checkout Session outside the transaction.
                var successUrl = Environment.GetEnvironmentVariable("STRIPE_SUCCESS_URL")
                    ?? "http://localhost:4200/payment/success";
                var cancelUrl = Environment.GetEnvironmentVariable("STRIPE_CANCEL_URL")
                    ?? "http://localhost:4200/payment/cancel";

                // Payment methods come from the Stripe Dashboard: Stripe.net 53 dropped the
                // per-session PaymentMethodTypes list. The webhook therefore cannot assume a
                // completed session has been paid; see HandleWebhook.
                var options = new SessionCreateOptions
                {
                    LineItems = new List<SessionLineItemOptions>
                    {
                        new SessionLineItemOptions
                        {
                            PriceData = new SessionLineItemPriceDataOptions
                            {
                                Currency = "usd",
                                UnitAmount = ev.registerCost,
                                ProductData = new SessionLineItemPriceDataProductDataOptions
                                {
                                    Name = ev.Name,
                                    Description = ev.Description
                                }
                            },
                            Quantity = 1
                        }
                    },
                    Mode = "payment",
                    SuccessUrl = successUrl + "?session_id={CHECKOUT_SESSION_ID}",
                    CancelUrl = cancelUrl,
                    Metadata = new Dictionary<string, string>
                    {
                        { "userId", userId.ToString() },
                        { "eventId", eventId.ToString() }
                    }
                };

                var sessionService = new SessionService();
                var session = await sessionService.CreateAsync(options);

                return await _paymentRepository.UpdateCheckoutDetailsAsync(active.Id, session.Id, session.Url)
                    ?? throw new InternalServerErrorException("Failed to update payment with checkout details.");
            }
            catch (Exception e)
            {
                if (e is AppException)
                    throw;

                Logger.Error($"[StripePaymentService] CreatePaymentSession failed: {e}");
                throw new InternalServerErrorException();
            }
        }

        public async Task<Payment> GetPayment(int paymentId)
        {
            try
            {
                return await _paymentRepository.GetByIdAsync(paymentId)
                    ?? throw new ResourceNotFoundException($"Payment {paymentId} not found.");
            }
            catch (Exception e)
            {
                if (e is AppException)
                    throw;

                Logger.Error($"[StripePaymentService] GetPayment failed: {e}");
                throw new InternalServerErrorException();
            }
        }

        public async Task<List<Payment>> GetPaymentsByUser(int userId, int page = 1, int pageSize = 20)
        {
            try
            {
                return await _paymentRepository.GetByUserIdAsync(userId, page, pageSize);
            }
            catch (Exception e)
            {
                if (e is AppException)
                    throw;

                Logger.Error($"[StripePaymentService] GetPaymentsByUser failed: {e}");
                throw new InternalServerErrorException();
            }
        }

        public async Task HandleWebhook(string payload, string signature)
        {
            try
            {
                var stripeEvent = EventUtility.ConstructEvent(payload, signature, _webhookSecret);

                var session = stripeEvent.Data.Object as Session;
                if (session == null)
                    return;

                if (stripeEvent.Type == EventTypes.CheckoutSessionCompleted)
                {
                    // Completing checkout is not the same as paying. A delayed method such as a
                    // bank debit completes the session while still "unpaid" and settles later
                    // through the async_payment events below, so leave the payment Pending.
                    if (session.PaymentStatus is "paid" or "no_payment_required")
                        await UpdateSessionPaymentAsync(session, PaymentStatus.Succeeded, session.PaymentIntentId);
                }
                else if (stripeEvent.Type == EventTypes.CheckoutSessionAsyncPaymentSucceeded)
                {
                    await UpdateSessionPaymentAsync(session, PaymentStatus.Succeeded, session.PaymentIntentId);
                }
                else if (stripeEvent.Type == EventTypes.CheckoutSessionAsyncPaymentFailed)
                {
                    await UpdateSessionPaymentAsync(session, PaymentStatus.Failed, session.PaymentIntentId);
                }
                else if (stripeEvent.Type == EventTypes.CheckoutSessionExpired)
                {
                    await UpdateSessionPaymentAsync(session, PaymentStatus.Failed, null);
                }
            }
            catch (StripeException e)
            {
                Logger.Error($"[StripePaymentService] Webhook signature verification failed: {e}");
                throw new BadRequestException("Invalid webhook signature.");
            }
            catch (Exception e)
            {
                if (e is AppException)
                    throw;

                Logger.Error($"[StripePaymentService] HandleWebhook failed: {e}");
                throw new InternalServerErrorException();
            }
        }

        /// <summary>
        /// Moves the payment behind a Checkout session to <paramref name="status"/>. Sessions this
        /// service did not create (another integration on the same Stripe account) are ignored.
        /// </summary>
        private async Task UpdateSessionPaymentAsync(
            Session session, PaymentStatus status, string? paymentIntentId)
        {
            var payment = await _paymentRepository.GetByExternalSessionIdAsync(session.Id);
            if (payment == null)
                return;

            await _paymentRepository.UpdateStatusAsync(payment.Id, status, paymentIntentId);
        }

        public async Task<Payment> RefundPayment(int paymentId, int requestingUserId)
        {
            try
            {
                var payment = await GetPayment(paymentId);

                if (payment.UserId != requestingUserId)
                    throw new ForbiddenException("Not allowed.");

                if (payment.Status != PaymentStatus.Succeeded)
                    throw new BadRequestException("Only succeeded payments can be refunded.");

                if (string.IsNullOrEmpty(payment.ExternalPaymentIntentId))
                    throw new InternalServerErrorException("Payment intent ID not found.");

                var refundService = new RefundService();
                await refundService.CreateAsync(new RefundCreateOptions
                {
                    PaymentIntent = payment.ExternalPaymentIntentId
                });

                return await _paymentRepository.UpdateStatusAsync(
                    payment.Id,
                    PaymentStatus.Refunded,
                    payment.ExternalPaymentIntentId)
                    ?? throw new InternalServerErrorException("Refund status update failed.");
            }
            catch (Exception e)
            {
                if (e is AppException)
                    throw;

                Logger.Error($"[StripePaymentService] RefundPayment failed: {e}");
                throw new InternalServerErrorException();
            }
        }
    }
}


