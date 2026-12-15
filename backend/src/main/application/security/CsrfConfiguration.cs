using System.Security.Claims;

using backend.main.application.bootstrap;

using Microsoft.AspNetCore.Antiforgery;

namespace backend.main.application.security
{
    public static class CsrfConfiguration
    {
        public const string CsrfHeaderName = "X-CSRF-TOKEN";
        public const string CsrfCookieName = "XSRF-TOKEN";
        private static readonly HashSet<string> ProtectedAuthPostPathSet =
        [
            $"{RoutePaths.ApiAuthPath}/login",
            $"{RoutePaths.ApiAuthPath}/signup",
            $"{RoutePaths.ApiAuthPath}/email/availability",
            $"{RoutePaths.ApiAuthPath}/verify",
            $"{RoutePaths.ApiAuthPath}/verify/otp",
            $"{RoutePaths.ApiAuthPath}/google",
            $"{RoutePaths.ApiAuthPath}/google/code",
            $"{RoutePaths.ApiAuthPath}/microsoft",
            $"{RoutePaths.ApiAuthPath}/oauth/complete",
            $"{RoutePaths.ApiAuthPath}/mfa/start",
            $"{RoutePaths.ApiAuthPath}/mfa/verify",
            $"{RoutePaths.ApiAuthPath}/mfa/verify/totp",
            $"{RoutePaths.ApiAuthPath}/refresh",
            $"{RoutePaths.ApiAuthPath}/logout",
            $"{RoutePaths.ApiAuthPath}/forgot-password",
            $"{RoutePaths.ApiAuthPath}/change-password",
            $"{RoutePaths.ApiAuthPath}/recovery/password",
            $"{RoutePaths.ApiAuthPath}/recovery/username",
            $"{RoutePaths.ApiAuthPath}/reset-password",
            $"{RoutePaths.ApiAuthPath}/mfa/enroll/start",
            $"{RoutePaths.ApiAuthPath}/mfa/enroll/verify",
            $"{RoutePaths.ApiAuthPath}/mfa/enable/start",
            $"{RoutePaths.ApiAuthPath}/mfa/disable",
            $"{RoutePaths.ApiAuthPath}/mfa/remove",
            $"{RoutePaths.ApiAuthPath}/mfa/sms/enroll/start",
            $"{RoutePaths.ApiAuthPath}/mfa/sms/enroll/verify",
            $"{RoutePaths.ApiAuthPath}/mfa/sms/enable/start",
            $"{RoutePaths.ApiAuthPath}/mfa/sms/disable",
            $"{RoutePaths.ApiAuthPath}/mfa/sms/remove",
            $"{RoutePaths.ApiAuthPath}/mfa/totp/enroll/start",
            $"{RoutePaths.ApiAuthPath}/mfa/totp/enroll/verify",
            $"{RoutePaths.ApiAuthPath}/mfa/totp/enable",
            $"{RoutePaths.ApiAuthPath}/mfa/totp/disable",
            $"{RoutePaths.ApiAuthPath}/mfa/totp/remove"
        ];
        public static IReadOnlySet<string> ProtectedAuthPostPaths => ProtectedAuthPostPathSet;

        public static IServiceCollection AddCustomCsrf(this IServiceCollection services)
        {
            services.AddAntiforgery(options =>
            {
                options.HeaderName = CsrfHeaderName;
                options.Cookie.Name = CsrfCookieName;

                // JS must read it and send it back in header
                options.Cookie.HttpOnly = false;

                options.Cookie.SameSite = SameSiteMode.Strict;
                // SameAsRequest: Secure whenever the client's request was https. Behind the
                // SSR proxy that relies on X-Forwarded-Proto from a trusted proxy (see
                // ForwardedHeadersConfiguration). Antiforgery refuses Always on an http request,
                // which would break CSRF entirely for local http development.
                options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
            });

            return services;
        }
        // Paths whose state-changing requests (POST/PUT/PATCH/DELETE) are CSRF-validated.
        // Unlike the auth endpoints (POST only), these controllers mutate via several verbs.
        private static readonly string[] ProtectedPathPrefixes =
        [
            $"/{RoutePaths.ApiPrefix}/profile",
            $"{RoutePaths.ApiAuthPath}/providers",
            $"{RoutePaths.ApiAuthPath}/sessions",
            $"{RoutePaths.ApiAuthPath}/devices",
            $"{RoutePaths.ApiAuthPath}/passkeys"
        ];

        public static IApplicationBuilder UseRefreshCsrfValidation(this IApplicationBuilder app)
        {
            return app.Use(async (ctx, next) =>
            {
                if (RequiresCsrfValidation(ctx.Request))
                {
                    var antiforgery = ctx.RequestServices.GetRequiredService<IAntiforgery>();
                    await antiforgery.ValidateRequestAsync(ctx);
                }

                await next();
            });
        }

        /// <summary>
        /// Issues a CSRF token pair bound to the anonymous user, whoever is signed in.
        /// <see cref="UseRefreshCsrfValidation"/> runs before authentication, so it always validates
        /// against the anonymous user. A token bound to the signed-in user (because the request
        /// carried a bearer token) would be rejected there every time.
        /// </summary>
        public static AntiforgeryTokenSet GetAndStoreAnonymousTokens(
            this IAntiforgery antiforgery,
            HttpContext context
        )
        {
            var user = context.User;
            context.User = new ClaimsPrincipal(new ClaimsIdentity());
            try
            {
                return antiforgery.GetAndStoreTokens(context);
            }
            finally
            {
                context.User = user;
            }
        }

        internal static bool RequiresCsrfValidation(HttpRequest request)
        {
            var path = request.Path;

            if (HttpMethods.IsPost(request.Method)
                && ProtectedAuthPostPathSet.Any(p => path.StartsWithSegments(p, StringComparison.OrdinalIgnoreCase)))
                return true;

            if (IsStateChangingMethod(request.Method)
                && ProtectedPathPrefixes.Any(p => path.StartsWithSegments(p, StringComparison.OrdinalIgnoreCase)))
                return true;

            return false;
        }

        private static bool IsStateChangingMethod(string method) =>
            HttpMethods.IsPost(method)
            || HttpMethods.IsPut(method)
            || HttpMethods.IsPatch(method)
            || HttpMethods.IsDelete(method);
    }
}
