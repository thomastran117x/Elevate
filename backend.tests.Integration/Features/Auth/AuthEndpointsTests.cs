using System.Net;
using System.Net.Http.Json;

using backend.main.features.auth;
using backend.main.features.auth.contracts.requests;
using backend.main.features.auth.contracts.responses;
using backend.main.features.auth.mfa.session;
using backend.main.features.auth.oauth;
using backend.main.features.auth.oauth.links;
using backend.main.features.auth.password;
using backend.main.features.auth.token;
using backend.main.infrastructure.database.core;
using backend.main.shared.responses;
using backend.main.shared.providers.messages;
using backend.main.utilities;

using backend.tests.Integration.Infrastructure;

using FluentAssertions;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace backend.tests.Integration.Features.Auth;

[Collection(IntegrationTestCollection.Name)]
public class AuthEndpointsTests
{
    [Fact]
    public async Task Signup_AndVerifyByToken_ShouldCreateAuthenticatedSession()
    {
        await using var app = await AuthApiTestApp.CreateAsync();

        var session = await app.SignUpAndVerifyByTokenAsync("verify-token@example.com");
        var createdUser = await app.FindUserByEmailAsync("verify-token@example.com");

        session.AccessToken.Should().NotBeNullOrWhiteSpace();
        session.RefreshToken.Should().BeNull();
        createdUser.Should().NotBeNull();
        createdUser!.Usertype.Should().Be("Participant");
    }

    [Fact]
    public async Task Signup_AndVerifyByOtp_ShouldCreateAuthenticatedSession()
    {
        await using var app = await AuthApiTestApp.CreateAsync();

        var signup = await app.PostJsonWithCsrfAsync("/api/auth/signup", new SignUpRequest
        {
            Email = "verify-otp@example.com",
            Username = "verify-otp",
            Password = AuthApiTestApp.DefaultPassword,
            Usertype = "Organizer",
            Captcha = "captcha"
        });
        signup.StatusCode.Should().Be(HttpStatusCode.OK);

        var signupBody = await app.ReadApiResponseAsync<VerificationChallengeResponse>(signup);
        var message = app.Publisher.EmailMessages.Last(email =>
            email.Type == EmailMessageType.VerifyEmail && email.Email == "verify-otp@example.com");

        var verify = await app.PostJsonWithCsrfAsync("/api/auth/verify/otp", new OtpVerificationRequest
        {
            Challenge = signupBody.Data!.Challenge,
            Code = message.Code!,
        });

        verify.StatusCode.Should().Be(HttpStatusCode.OK);
        var verifyBody = await app.ReadApiResponseAsync<AuthenticatedSessionResponse>(verify);
        verifyBody.Data!.AccessToken.Should().NotBeNullOrWhiteSpace();
        (await app.FindUserByEmailAsync("verify-otp@example.com"))!.Usertype.Should().Be("Organizer");
    }

    [Fact]
    public async Task SignupModeration_ShouldNotChangeHistoricalLoginOrOpaqueCredentials()
    {
        await using var app = await AuthApiTestApp.CreateAsync();

        var signup = await app.PostJsonWithCsrfAsync("/api/auth/signup", new SignUpRequest
        {
            Email = "prohibited-signup@example.com",
            Username = "porn",
            Password = AuthApiTestApp.DefaultPassword,
            Usertype = "Participant",
            Captcha = "captcha"
        });
        var signupBody = await signup.Content.ReadAsStringAsync();
        signup.StatusCode.Should().Be(HttpStatusCode.BadRequest, signupBody);
        signupBody.Should().Contain("Username").And.Contain("prohibited language");

        const string exactPassword = "  <porn> login passphrase  ";
        var historical = await app.SeedUserAsync(
            "historical-login@example.com",
            password: exactPassword,
            username: "porn");
        await app.SeedKnownDeviceAsync(historical.Id, "historical-login-device");

        var session = await app.LoginApiAsync(
            "porn",
            password: exactPassword,
            trustedDeviceToken: "historical-login-device");
        session.AccessToken.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Login_ShouldSucceedForKnownDevice_AndRejectInvalidCredentials()
    {
        await using var app = await AuthApiTestApp.CreateAsync();
        var user = await app.SeedUserAsync("login@example.com");
        await app.SeedKnownDeviceAsync(user.Id, "known-device");

        var badLogin = await app.PostJsonWithCsrfAsync("/api/auth/login", new LoginRequest
        {
            Username = "login",
            Password = "WrongPassword123!",
            Captcha = "captcha"
        });

        badLogin.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var loginRequest = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
        {
            Content = JsonContent.Create(new LoginRequest
            {
                Username = "login",
                Password = AuthApiTestApp.DefaultPassword,
                Captcha = "captcha"
            })
        };
        loginRequest.Headers.Add(HttpUtility.TrustedDeviceHeaderName, "known-device");
        loginRequest.Headers.Add(backend.main.application.security.CsrfConfiguration.CsrfHeaderName, await app.GetCsrfTokenAsync());

        var login = await app.Client.SendAsync(loginRequest);

        login.StatusCode.Should().Be(HttpStatusCode.OK);
        var loginBody = await app.ReadApiResponseAsync<LoginAuthenticationResponse>(login);
        loginBody.Data!.Type.Should().Be("authenticated");
        loginBody.Data.Auth.Should().NotBeNull();
        loginBody.Data.Auth!.RefreshToken.Should().BeNull();
        AuthApiTestApp.ExtractCookie(login, HttpUtility.RefreshCookieName).Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task ForgotPassword_ShouldReturnChallengeForExistingUsers_AndPlaceholderForUnknownUsers()
    {
        await using var app = await AuthApiTestApp.CreateAsync();
        await app.SeedUserAsync("forgot@example.com");

        var existing = await app.PostJsonWithCsrfAsync("/api/auth/recovery/password", new PasswordRecoveryRequest
        {
            Username = "forgot",
            Captcha = "captcha"
        });
        existing.StatusCode.Should().Be(HttpStatusCode.OK);
        app.Publisher.EmailMessages.Should().ContainSingle(message =>
            message.Type == EmailMessageType.ResetPassword && message.Email == "forgot@example.com");

        app.Publisher.Clear();

        var missing = await app.PostJsonWithCsrfAsync("/api/auth/forgot-password", new ForgotPasswordRequest
        {
            Username = "missing",
            Captcha = "captcha"
        });
        missing.StatusCode.Should().Be(HttpStatusCode.OK);
        var missingBody = await app.ReadApiResponseAsync<VerificationChallengeResponse>(missing);
        missingBody.Data!.Challenge.Should().NotBeNullOrWhiteSpace();
        app.Publisher.EmailMessages.Should().BeEmpty();
    }

    [Fact]
    public async Task ChangePassword_ShouldSupportTokenAndOtpFlows()
    {
        await using var app = await AuthApiTestApp.CreateAsync();
        var user = await app.SeedUserAsync("reset@example.com", AuthApiTestApp.DefaultPassword);
        await app.SeedKnownDeviceAsync(user.Id, "trusted-reset-device");
        var originalHash = user.Password;

        var forgotByToken = await app.PostJsonWithCsrfAsync("/api/auth/recovery/password", new PasswordRecoveryRequest
        {
            Username = "reset",
            Captcha = "captcha"
        });
        forgotByToken.StatusCode.Should().Be(HttpStatusCode.OK);

        var tokenEmail = app.Publisher.EmailMessages.Last(message =>
            message.Type == EmailMessageType.ResetPassword && message.Email == "reset@example.com");

        var resetByToken = await app.PostJsonWithCsrfAsync(
            $"/api/auth/reset-password?token={Uri.EscapeDataString(tokenEmail.Token)}",
            new ResetPasswordRequest
            {
                Password = "fresh lagoon kite 2026"
            });
        resetByToken.StatusCode.Should().Be(HttpStatusCode.OK);
        app.Publisher.EmailMessages.Should().Contain(message =>
            message.Type == EmailMessageType.PasswordChanged
            && message.Email == "reset@example.com");

        var hashAfterTokenReset = await app.QueryDbAsync(db =>
            db.Users.Where(u => u.Id == user.Id).Select(u => u.Password).SingleAsync());
        hashAfterTokenReset.Should().NotBe(originalHash);

        var loginAfterTokenReset = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
        {
            Content = JsonContent.Create(new LoginRequest
            {
                Username = "reset",
                Password = "fresh lagoon kite 2026",
                Captcha = "captcha"
            })
        };
        loginAfterTokenReset.Headers.Add(HttpUtility.TrustedDeviceHeaderName, "trusted-reset-device");
        loginAfterTokenReset.Headers.Add(backend.main.application.security.CsrfConfiguration.CsrfHeaderName, await app.GetCsrfTokenAsync());

        var loginTokenFlow = await app.Client.SendAsync(loginAfterTokenReset);
        loginTokenFlow.StatusCode.Should().Be(HttpStatusCode.OK);

        app.Publisher.Clear();

        var forgotByOtp = await app.PostJsonWithCsrfAsync("/api/auth/forgot-password", new ForgotPasswordRequest
        {
            Username = "reset",
            Captcha = "captcha"
        });
        var forgotBody = await app.ReadApiResponseAsync<VerificationChallengeResponse>(forgotByOtp);
        var otpEmail = app.Publisher.EmailMessages.Last(message =>
            message.Type == EmailMessageType.ResetPassword && message.Email == "reset@example.com");

        var resetByOtp = await app.PostJsonWithCsrfAsync("/api/auth/change-password", new ChangePasswordRequest
        {
            Password = "otp chosen passphrase 77",
            Challenge = forgotBody.Data!.Challenge,
            Code = otpEmail.Code!
        });
        var otpResetBody = await resetByOtp.Content.ReadAsStringAsync();
        resetByOtp.StatusCode.Should().Be(HttpStatusCode.OK, otpResetBody);

        var hashAfterOtpReset = await app.QueryDbAsync(db =>
            db.Users.Where(u => u.Id == user.Id).Select(u => u.Password).SingleAsync());
        hashAfterOtpReset.Should().NotBe(hashAfterTokenReset);

        var loginAfterOtpReset = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
        {
            Content = JsonContent.Create(new LoginRequest
            {
                Username = "reset",
                Password = "otp chosen passphrase 77",
                Captcha = "captcha"
            })
        };
        loginAfterOtpReset.Headers.Add(HttpUtility.TrustedDeviceHeaderName, "trusted-reset-device");
        loginAfterOtpReset.Headers.Add(backend.main.application.security.CsrfConfiguration.CsrfHeaderName, await app.GetCsrfTokenAsync());

        var otpLogin = await app.Client.SendAsync(loginAfterOtpReset);
        otpLogin.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task RecoverUsername_ShouldSendUsernameAndRemainGenericForUnknownEmail()
    {
        await using var app = await AuthApiTestApp.CreateAsync();
        await app.SeedUserAsync("member@example.com");

        var existing = await app.PostJsonWithCsrfAsync(
            "/api/auth/recovery/username",
            new UsernameRecoveryRequest
            {
                Email = "member@example.com",
                Captcha = "captcha"
            }
        );

        existing.StatusCode.Should().Be(HttpStatusCode.OK);
        app.Publisher.EmailMessages.Should().ContainSingle(message =>
            message.Type == EmailMessageType.UsernameReminder
            && message.Email == "member@example.com"
            && message.Username == "member");

        app.Publisher.Clear();
        var missing = await app.PostJsonWithCsrfAsync(
            "/api/auth/recovery/username",
            new UsernameRecoveryRequest
            {
                Email = "missing@example.com",
                Captcha = "captcha"
            }
        );

        missing.StatusCode.Should().Be(HttpStatusCode.OK);
        app.Publisher.EmailMessages.Should().BeEmpty();
    }

    [Fact]
    public async Task Refresh_ShouldRotateCookies_AndRejectRefreshTokenReuse()
    {
        await using var app = await AuthApiTestApp.CreateAsync();

        await app.SignUpAndVerifyByTokenAsync("refresh@example.com");

        var browserRefreshA = await app.PostJsonWithCsrfAsync("/api/auth/refresh", new RefreshTokenRequest());
        browserRefreshA.StatusCode.Should().Be(HttpStatusCode.OK);
        var cookieRefreshA = AuthApiTestApp.ExtractCookie(browserRefreshA, HttpUtility.RefreshCookieName);
        var cookieBindingA = AuthApiTestApp.ExtractCookie(browserRefreshA, HttpUtility.RefreshBindingCookieName);

        var browserRefreshB = await app.PostJsonWithCsrfAsync("/api/auth/refresh", new RefreshTokenRequest());
        browserRefreshB.StatusCode.Should().Be(HttpStatusCode.OK);
        var cookieRefreshB = AuthApiTestApp.ExtractCookie(browserRefreshB, HttpUtility.RefreshCookieName);
        var cookieBindingB = AuthApiTestApp.ExtractCookie(browserRefreshB, HttpUtility.RefreshBindingCookieName);

        cookieRefreshA.Should().NotBeNullOrWhiteSpace();
        cookieBindingA.Should().NotBeNullOrWhiteSpace();
        cookieRefreshB.Should().NotBeNullOrWhiteSpace();
        cookieBindingB.Should().NotBeNullOrWhiteSpace();
        cookieRefreshB.Should().NotBe(cookieRefreshA);
        cookieBindingB.Should().NotBe(cookieBindingA);

        var apiSession = await app.SignUpAndVerifyByTokenAsync(
            "api-refresh@example.com",
            transport: SessionTransportResolver.ApiValue);
        apiSession.RefreshToken.Should().NotBeNullOrWhiteSpace();
        apiSession.SessionBindingToken.Should().NotBeNullOrWhiteSpace();

        var apiRefresh = await app.Client.PostAsJsonAsync("/api/auth/api/refresh", new RefreshTokenRequest
        {
            RefreshToken = apiSession.RefreshToken,
            SessionBindingToken = apiSession.SessionBindingToken
        });
        apiRefresh.StatusCode.Should().Be(HttpStatusCode.OK);

        var replay = await app.Client.PostAsJsonAsync("/api/auth/api/refresh", new RefreshTokenRequest
        {
            RefreshToken = apiSession.RefreshToken,
            SessionBindingToken = apiSession.SessionBindingToken
        });

        replay.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Logout_ShouldRevokeActiveRefreshSession()
    {
        await using var app = await AuthApiTestApp.CreateAsync();

        var apiSession = await app.SignUpAndVerifyByTokenAsync(
            "logout@example.com",
            transport: SessionTransportResolver.ApiValue);

        var logout = await app.Client.PostAsJsonAsync("/api/auth/api/logout", new RefreshTokenRequest
        {
            RefreshToken = apiSession.RefreshToken,
            SessionBindingToken = apiSession.SessionBindingToken
        });
        logout.StatusCode.Should().Be(HttpStatusCode.OK);

        var replay = await app.Client.PostAsJsonAsync("/api/auth/api/refresh", new RefreshTokenRequest
        {
            RefreshToken = apiSession.RefreshToken,
            SessionBindingToken = apiSession.SessionBindingToken
        });

        replay.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Refresh_ShouldRevokeTheSession_WhenARotatedTokenIsReplayedAfterTheGraceWindow()
    {
        var clock = new AdvanceableTimeProvider();
        await using var app = await AuthApiTestApp.CreateAsync(serviceOverrides: services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(clock);
        });

        var first = await app.SignUpAndVerifyByTokenAsync(
            "refresh-reuse@example.com",
            transport: SessionTransportResolver.ApiValue);
        var newest = await RefreshApiAsync(app, first);
        var sessionId = ReadSessionId(newest.AccessToken);
        await app.GrantStepUpProofAsync(newest.AccessToken);

        clock.Advance(TimeSpan.FromSeconds(11));
        var replay = await PostApiRefreshAsync(app, first);

        replay.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await app.Cache.KeyExistsAsync($"refresh:v2:session:{sessionId}")).Should().BeFalse();
        (await app.Cache.KeyExistsAsync(StepUpProofKeys.ForSession(sessionId))).Should().BeFalse();

        // The newest token dies with the session, whichever party was holding it.
        var next = await PostApiRefreshAsync(app, newest);
        next.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Refresh_ShouldKeepTheSession_WhenADuplicateArrivesWithinTheGraceWindow()
    {
        await using var app = await AuthApiTestApp.CreateAsync();

        var first = await app.SignUpAndVerifyByTokenAsync(
            "refresh-duplicate@example.com",
            transport: SessionTransportResolver.ApiValue);
        var newest = await RefreshApiAsync(app, first);

        var duplicate = await PostApiRefreshAsync(app, first);
        duplicate.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var next = await PostApiRefreshAsync(app, newest);
        next.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task OAuthCompletion_ShouldSupportSuccess_TransportMismatch_AndExpiredState()
    {
        await using var app = await AuthApiTestApp.CreateAsync();
        app.OAuth.RegisterGoogleToken(
            "google-new-user",
            new OAuthUser("google-user-1", "google.new@example.com", "Google New", "google"));
        app.OAuth.RegisterGoogleToken(
            "google-expired-user",
            new OAuthUser("google-user-2", "google.expired@example.com", "Google Expired", "google"));

        var pending = await app.PostJsonWithCsrfAsync("/api/auth/google", new GoogleRequest
        {
            Token = "google-new-user"
        });
        pending.StatusCode.Should().Be(HttpStatusCode.OK);
        var pendingBody = await app.ReadApiResponseAsync<OAuthAuthenticationResponse>(pending);
        pendingBody.Data!.RequiresRoleSelection.Should().BeTrue();

        var mismatch = await app.PostJsonWithCsrfAsync("/api/auth/oauth/complete", new CompleteOAuthSignupRequest
        {
            SignupToken = pendingBody.Data.SignupToken!,
            Usertype = "Participant",
            Transport = SessionTransportResolver.ApiValue
        });
        mismatch.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var linkedUser = await app.SeedUserAsync(
            "google.new@example.com",
            googleId: "google-user-1");
        await app.SeedKnownDeviceAsync(linkedUser.Id, "oauth-known-device");

        var successRequest = new HttpRequestMessage(HttpMethod.Post, "/api/auth/oauth/complete")
        {
            Content = JsonContent.Create(new CompleteOAuthSignupRequest
            {
                SignupToken = pendingBody.Data.SignupToken!,
                Usertype = "Participant"
            })
        };
        successRequest.Headers.Add(HttpUtility.TrustedDeviceHeaderName, "oauth-known-device");
        successRequest.Headers.Add(
            backend.main.application.security.CsrfConfiguration.CsrfHeaderName,
            await app.GetCsrfTokenAsync());

        var success = await app.Client.SendAsync(successRequest);
        var successBody = await success.Content.ReadAsStringAsync();
        success.StatusCode.Should().Be(HttpStatusCode.OK, successBody);
        (await app.FindUserByEmailAsync("google.new@example.com")).Should().NotBeNull();

        var expiredPending = await app.PostJsonWithCsrfAsync("/api/auth/google", new GoogleRequest
        {
            Token = "google-expired-user"
        });
        var expiredBody = await app.ReadApiResponseAsync<OAuthAuthenticationResponse>(expiredPending);
        await app.DeletePendingOAuthSignupAsync(expiredBody.Data!.SignupToken!);

        var expired = await app.PostJsonWithCsrfAsync("/api/auth/oauth/complete", new CompleteOAuthSignupRequest
        {
            SignupToken = expiredBody.Data.SignupToken!,
            Usertype = "Organizer"
        });
        expired.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    /// <summary>
    /// Every account gets a username, including ones created through a provider. Without this the
    /// column keeps acquiring nulls and /api/auth/me falls back to showing the email as the handle.
    /// </summary>
    [Fact]
    public async Task CompleteOAuthSignup_ShouldRequireAUsernameWhenTheProviderAccountIsNew()
    {
        await using var app = await AuthApiTestApp.CreateAsync();

        app.OAuth.RegisterGoogleToken(
            "google-username-token",
            new OAuthUser("google-username-1", "oauth.username@example.com", "OAuth User", "google"));

        var pending = await app.PostJsonWithCsrfAsync("/api/auth/google", new GoogleRequest
        {
            Token = "google-username-token",
            Transport = SessionTransportResolver.ApiValue
        });
        var pendingBody = await app.ReadApiResponseAsync<OAuthAuthenticationResponse>(pending);
        pendingBody.Data!.RequiresRoleSelection.Should().BeTrue();
        var signupToken = pendingBody.Data.SignupToken!;

        var missing = await app.PostJsonWithCsrfAsync("/api/auth/oauth/complete", new CompleteOAuthSignupRequest
        {
            SignupToken = signupToken,
            Usertype = "Participant",
            Transport = SessionTransportResolver.ApiValue
        });
        missing.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var malformed = await app.PostJsonWithCsrfAsync("/api/auth/oauth/complete", new CompleteOAuthSignupRequest
        {
            SignupToken = signupToken,
            Usertype = "Participant",
            Username = "a..b",
            Transport = SessionTransportResolver.ApiValue
        });
        malformed.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var prohibited = await app.PostJsonWithCsrfAsync("/api/auth/oauth/complete", new CompleteOAuthSignupRequest
        {
            SignupToken = signupToken,
            Usertype = "Participant",
            Username = "porn",
            Transport = SessionTransportResolver.ApiValue
        });
        prohibited.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await prohibited.Content.ReadAsStringAsync())
            .Should().Contain("Username").And.Contain("prohibited language");

        // None of the rejections consumed the pending signup, so the same token still completes.
        var success = await app.PostJsonWithCsrfAsync("/api/auth/oauth/complete", new CompleteOAuthSignupRequest
        {
            SignupToken = signupToken,
            Usertype = "Participant",
            Username = "  OAuth.User  ",
            Transport = SessionTransportResolver.ApiValue
        });
        var successBody = await app.ReadApiResponseAsync<AuthenticatedSessionResponse>(success);
        success.StatusCode.Should().Be(HttpStatusCode.OK);

        var request = new HttpRequestMessage(HttpMethod.Get, "/api/auth/me");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer", successBody.Data!.AccessToken);
        var me = await app.Client.SendAsync(request);
        var meBody = await app.ReadApiResponseAsync<CurrentUserResponse>(me);
        meBody.Data!.Username.Should().Be("oauth.user");
    }

    /// <summary>
    /// A name claimed between the provider callback and this call is a 409, and the pending signup
    /// survives it, so the user can pick another name on the same token.
    /// </summary>
    [Fact]
    public async Task CompleteOAuthSignup_ShouldAllowARetryAfterTheUsernameWasTaken()
    {
        await using var app = await AuthApiTestApp.CreateAsync();

        await app.SeedUserAsync("holder@example.com", username: "contested-name");
        app.OAuth.RegisterGoogleToken(
            "google-retry-token",
            new OAuthUser("google-retry-1", "oauth.retry@example.com", "OAuth Retry", "google"));

        var pending = await app.PostJsonWithCsrfAsync("/api/auth/google", new GoogleRequest
        {
            Token = "google-retry-token",
            Transport = SessionTransportResolver.ApiValue
        });
        var signupToken = (await app.ReadApiResponseAsync<OAuthAuthenticationResponse>(pending))
            .Data!.SignupToken!;

        var conflict = await app.PostJsonWithCsrfAsync("/api/auth/oauth/complete", new CompleteOAuthSignupRequest
        {
            SignupToken = signupToken,
            Usertype = "Participant",
            Username = "contested-name",
            Transport = SessionTransportResolver.ApiValue
        });
        conflict.StatusCode.Should().Be(HttpStatusCode.Conflict);

        var retry = await app.PostJsonWithCsrfAsync("/api/auth/oauth/complete", new CompleteOAuthSignupRequest
        {
            SignupToken = signupToken,
            Usertype = "Participant",
            Username = "uncontested-name",
            Transport = SessionTransportResolver.ApiValue
        });
        retry.StatusCode.Should().Be(HttpStatusCode.OK);

        var created = await app.FindUserByEmailAsync("oauth.retry@example.com");
        created!.Username.Should().Be("uncontested-name");
    }

    /// <summary>
    /// The executable form of "enforce on new values only". SeedUserAsync writes straight to the
    /// DbContext, bypassing CreateUserAsync, so it can plant the kind of row the backfill migration
    /// produced: those accounts must still sign in and still resolve their public profile.
    /// </summary>
    [Fact]
    public async Task LegacyUsernamesThatPredateTheFormatRules_ShouldStillWork()
    {
        await using var app = await AuthApiTestApp.CreateAsync();

        // Repeated separators and mixed case: exactly what the backfill migration could emit.
        var legacy = await app.SeedUserAsync("legacy@example.com", username: "Legacy__Name");
        await app.SeedKnownDeviceAsync(legacy.Id, "legacy-device");

        await app.LoginApiAsync("Legacy__Name", trustedDeviceToken: "legacy-device");

        var profile = await app.Client.GetAsync("/api/profile/Legacy__Name");
        profile.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    /// <summary>
    /// Accounts created before Argon2id carry BCrypt hashes. They must keep signing in, and the
    /// first successful login replaces the hash without invalidating any session.
    /// </summary>
    [Fact]
    public async Task Login_ShouldUpgradeALegacyBcryptHash_InPlace()
    {
        await using var app = await AuthApiTestApp.CreateAsync();
        const string password = "Password123!";
        var legacyHash = BCrypt.Net.BCrypt.HashPassword(password, workFactor: 4);
        var user = await app.SeedUserAsync("legacy-hash@example.com", passwordHash: legacyHash);
        await app.SeedKnownDeviceAsync(user.Id, "legacy-hash-device");

        await app.LoginApiAsync("legacy-hash", password, trustedDeviceToken: "legacy-hash-device");

        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDatabaseContext>();
        var stored = await db.Users.AsNoTracking().SingleAsync(u => u.Id == user.Id);
        stored.Password.Should().StartWith("$argon2id$");
        stored.AuthVersion.Should().Be(user.AuthVersion);
        scope.ServiceProvider.GetRequiredService<IPasswordHasher>().Verify(password, stored.Password)
            .Should().Be(PasswordVerificationResult.Success);
    }

    /// <summary>
    /// A rotation bumps AuthVersion and then sweeps the account's sessions from Redis, but the
    /// sweep revokes nothing when Redis is unreachable. Bumping the version without the sweep
    /// stands in for that outage: the surviving session must still be refused.
    /// </summary>
    [Fact]
    public async Task Refresh_ShouldRejectSession_WhenAuthVersionChangedWithoutRevocation()
    {
        await using var app = await AuthApiTestApp.CreateAsync();
        await app.SignUpAndVerifyByTokenAsync("refresh-version@example.com");
        var user = await app.FindUserByEmailAsync("refresh-version@example.com");

        var refresh = await app.PostJsonWithCsrfAsync("/api/auth/refresh", new RefreshTokenRequest());
        refresh.StatusCode.Should().Be(HttpStatusCode.OK);

        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDatabaseContext>();
            await db.Users
                .Where(u => u.Id == user!.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(u => u.AuthVersion, u => u.AuthVersion + 1));
        }

        var staleRefresh = await app.PostJsonWithCsrfAsync("/api/auth/refresh", new RefreshTokenRequest());
        staleRefresh.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var retry = await app.PostJsonWithCsrfAsync("/api/auth/refresh", new RefreshTokenRequest());
        retry.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Me_ShouldReturnCurrentUserForAuthenticatedAccessToken()
    {
        await using var app = await AuthApiTestApp.CreateAsync();

        var session = await app.SignUpAndVerifyByTokenAsync(
            "me@example.com",
            role: "Organizer",
            username: "me-user");
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/auth/me");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", session.AccessToken);

        var response = await app.Client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await app.ReadApiResponseAsync<CurrentUserResponse>(response);
        body.Data!.Email.Should().Be("me@example.com");
        body.Data.Usertype.Should().Be("Organizer");
    }

    [Fact]
    public async Task BrowserLogout_AndVerificationLinkEndpoints_ShouldSupportRedirectAndRevocation()
    {
        await using var app = await AuthApiTestApp.CreateAsync();

        var signup = await app.PostJsonWithCsrfAsync("/api/auth/signup", new SignUpRequest
        {
            Email = "browser-logout@example.com",
            Username = "browser-logout",
            Password = AuthApiTestApp.DefaultPassword,
            Usertype = "Participant",
            Captcha = "captcha"
        });
        signup.StatusCode.Should().Be(HttpStatusCode.OK);

        var verifyEmail = app.Publisher.EmailMessages.Last(message =>
            message.Type == EmailMessageType.VerifyEmail && message.Email == "browser-logout@example.com");

        var verifyRedirect = await app.Client.GetAsync($"/api/auth/verify?token={Uri.EscapeDataString(verifyEmail.Token)}");
        verifyRedirect.StatusCode.Should().Be(HttpStatusCode.Found);
        verifyRedirect.Headers.Location.Should().NotBeNull();
        verifyRedirect.Headers.Location!.ToString()
            .Should().Be($"http://localhost:3090/auth/verify?token={Uri.EscapeDataString(verifyEmail.Token)}");

        var verify = await app.PostJsonWithCsrfAsync("/api/auth/verify", new VerificationTokenRequest
        {
            Token = verifyEmail.Token
        });
        verify.StatusCode.Should().Be(HttpStatusCode.OK);

        var refresh = await app.PostJsonWithCsrfAsync("/api/auth/refresh", new RefreshTokenRequest());
        refresh.StatusCode.Should().Be(HttpStatusCode.OK);

        var logout = await app.PostJsonWithCsrfAsync("/api/auth/logout", new RefreshTokenRequest());
        logout.StatusCode.Should().Be(HttpStatusCode.OK);
        (await logout.Content.ReadAsStringAsync()).Should().Contain("logout is successful");

        var replayRefresh = await app.PostJsonWithCsrfAsync("/api/auth/refresh", new RefreshTokenRequest());
        replayRefresh.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var secondLogout = await app.PostJsonWithCsrfAsync("/api/auth/logout", new RefreshTokenRequest());
        secondLogout.StatusCode.Should().Be(HttpStatusCode.OK);
        (await secondLogout.Content.ReadAsStringAsync()).Should().Contain("already logged out");
    }

    [Fact]
    public async Task CsrfToken_FetchedWhileSignedIn_ShouldPassTheCsrfCheck()
    {
        // When a write is rejected with CSRF_VALIDATION_FAILED, the SPA fetches a new token with its
        // bearer token attached. The CSRF check runs before authentication, so that token must be
        // issued to the anonymous user or the retried write is rejected again.
        await using var app = await AuthApiTestApp.CreateAsync();
        var user = await app.SeedUserAsync("csrf-refetch@example.com");
        await app.SeedKnownDeviceAsync(user.Id, "known-device");
        var session = await app.LoginApiAsync(user.Username!);

        using var csrfResponse = await app.GetWithBearerAsync("/api/auth/csrf", session.AccessToken);
        csrfResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var csrfBody = System.Text.Json.JsonDocument.Parse(await csrfResponse.Content.ReadAsStringAsync());
        var token = csrfBody.RootElement.GetProperty("data").GetProperty("token").GetString();

        using var logout = new HttpRequestMessage(HttpMethod.Post, "/api/auth/logout")
        {
            Content = JsonContent.Create(new RefreshTokenRequest())
        };
        logout.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer",
            session.AccessToken);
        logout.Headers.Add(backend.main.application.security.CsrfConfiguration.CsrfHeaderName, token);
        using var response = await app.Client.SendAsync(logout);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await app.DescribeFailureAsync(response));
    }

    [Fact]
    public async Task DeviceVerificationEndpoints_ShouldRedirectAndAuthenticatePendingDevice()
    {
        await using var app = await AuthApiTestApp.CreateAsync();
        await app.SeedUserAsync("new-device@example.com");

        var login = await app.PostJsonWithCsrfAsync("/api/auth/login", new LoginRequest
        {
            Username = "new-device",
            Password = AuthApiTestApp.DefaultPassword,
            Captcha = "captcha",
            Transport = SessionTransportResolver.ApiValue
        });
        login.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await login.Content.ReadAsStringAsync()).Should().Contain("Device verification required");

        var deviceEmail = app.Publisher.EmailMessages.Last(message =>
            message.Type == EmailMessageType.NewDevice && message.Email == "new-device@example.com");

        var verifyRedirect = await app.Client.GetAsync($"/api/auth/device/verify?token={Uri.EscapeDataString(deviceEmail.Token)}");
        verifyRedirect.StatusCode.Should().Be(HttpStatusCode.Found);
        verifyRedirect.Headers.Location.Should().NotBeNull();
        verifyRedirect.Headers.Location!.ToString()
            .Should().Be($"http://localhost:3090/auth/device/verify?token={Uri.EscapeDataString(deviceEmail.Token)}");

        var verify = await app.Client.PostAsJsonAsync("/api/auth/device/verify", new VerificationTokenRequest
        {
            Token = deviceEmail.Token,
            Transport = SessionTransportResolver.ApiValue
        });
        verify.StatusCode.Should().Be(HttpStatusCode.OK);
        var verifyBody = await app.ReadApiResponseAsync<AuthenticatedSessionResponse>(verify);
        verifyBody.Data!.AccessToken.Should().NotBeNullOrWhiteSpace();
        verifyBody.Data.RefreshToken.Should().NotBeNullOrWhiteSpace();
        verifyBody.Data.SessionBindingToken.Should().NotBeNullOrWhiteSpace();

        var refresh = await app.Client.PostAsJsonAsync("/api/auth/api/refresh", new RefreshTokenRequest
        {
            RefreshToken = verifyBody.Data.RefreshToken,
            SessionBindingToken = verifyBody.Data.SessionBindingToken
        });
        refresh.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task OAuthCodeAndMicrosoftEndpoints_ShouldAuthenticateLinkedUsers()
    {
        await using var googleApp = await AuthApiTestApp.CreateAsync();

        googleApp.OAuth.RegisterGoogleToken(
            "google-code-token",
            new OAuthUser("google-linked-id", "google.code@example.com", "Google Code User", "google"));

        var googleUser = await googleApp.SeedUserAsync(
            "google.code@example.com",
            googleId: "google-linked-id");
        await googleApp.SeedKnownDeviceAsync(googleUser.Id, "google-code-device");

        var googleRequest = await CreateCsrfRequestAsync(
            googleApp,
            "/api/auth/google/code",
            new GoogleCodeRequest
            {
                Code = "google-code-token",
                CodeVerifier = "verifier",
                RedirectUri = "https://app.test/oauth/callback",
                Transport = SessionTransportResolver.ApiValue
            },
            trustedDeviceToken: "google-code-device");

        var googleResponse = await googleApp.Client.SendAsync(googleRequest);
        googleResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var googleBody = await googleApp.ReadApiResponseAsync<OAuthAuthenticationResponse>(googleResponse);
        googleBody.Data!.RequiresRoleSelection.Should().BeFalse();
        googleBody.Data.Auth.Should().NotBeNull();
        googleBody.Data.Auth!.AccessToken.Should().NotBeNullOrWhiteSpace();
        googleBody.Data.Auth.RefreshToken.Should().NotBeNullOrWhiteSpace();

        await using var microsoftApp = await AuthApiTestApp.CreateAsync();

        microsoftApp.OAuth.RegisterMicrosoftToken(
            "microsoft-token",
            new OAuthUser("microsoft-linked-id", "microsoft.user@example.com", "Microsoft User", "microsoft"));

        var microsoftUser = await microsoftApp.SeedUserAsync(
            "microsoft.user@example.com",
            microsoftId: "microsoft-linked-id");
        await microsoftApp.SeedKnownDeviceAsync(microsoftUser.Id, "microsoft-device");

        var microsoftRequest = await CreateCsrfRequestAsync(
            microsoftApp,
            "/api/auth/microsoft",
            new MicrosoftRequest
            {
                Token = "microsoft-token",
                Transport = SessionTransportResolver.ApiValue
            },
            trustedDeviceToken: "microsoft-device");

        var microsoftResponse = await microsoftApp.Client.SendAsync(microsoftRequest);
        microsoftResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var microsoftBody = await microsoftApp.ReadApiResponseAsync<OAuthAuthenticationResponse>(microsoftResponse);
        microsoftBody.Data!.RequiresRoleSelection.Should().BeFalse();
        microsoftBody.Data.Auth.Should().NotBeNull();
        microsoftBody.Data.Auth!.AccessToken.Should().NotBeNullOrWhiteSpace();
        microsoftBody.Data.Auth.RefreshToken.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task OAuthSignIn_ShouldReturnConflict_WhenEmailMatchesAnAccountLinkedToAnotherIdentity()
    {
        await using var app = await AuthApiTestApp.CreateAsync();
        await app.SeedUserAsync("linked.owner@example.com", googleId: "google-owner");
        await app.SeedUserAsync("ms.owner@example.com", microsoftId: "ms-owner");

        // A different identity of the same provider reporting the address.
        app.OAuth.RegisterGoogleToken(
            "google-newcomer",
            new OAuthUser("google-newcomer", "linked.owner@example.com", "New Holder", "google"));
        // The other provider reporting an address whose account is linked elsewhere.
        app.OAuth.RegisterGoogleToken(
            "google-cross-provider",
            new OAuthUser("google-cross", "ms.owner@example.com", "New Holder", "google"));
        app.OAuth.RegisterMicrosoftToken(
            "ms-cross-provider",
            new OAuthUser("ms-cross", "linked.owner@example.com", "New Holder", "microsoft"));

        var sameProvider = await app.PostJsonWithCsrfAsync("/api/auth/google", new GoogleRequest
        {
            Token = "google-newcomer"
        });
        var googleOntoMicrosoft = await app.PostJsonWithCsrfAsync("/api/auth/google", new GoogleRequest
        {
            Token = "google-cross-provider"
        });
        var microsoftOntoGoogle = await app.PostJsonWithCsrfAsync("/api/auth/microsoft", new MicrosoftRequest
        {
            Token = "ms-cross-provider"
        });

        foreach (var response in new[] { sameProvider, googleOntoMicrosoft, microsoftOntoGoogle })
        {
            response.StatusCode.Should().Be(HttpStatusCode.Conflict);
            response.Headers.TryGetValues("Set-Cookie", out var cookies);
            (cookies ?? []).Should().NotContain(cookie => cookie.Contains("refresh", StringComparison.OrdinalIgnoreCase));
        }

        (await app.FindLinkedSubjectAsync("linked.owner@example.com", IdentityProviders.Google))
            .Should().Be("google-owner");
        (await app.FindLinkedSubjectAsync("linked.owner@example.com", IdentityProviders.Microsoft))
            .Should().BeNull();
        (await app.FindLinkedSubjectAsync("ms.owner@example.com", IdentityProviders.Microsoft))
            .Should().Be("ms-owner");
        (await app.FindLinkedSubjectAsync("ms.owner@example.com", IdentityProviders.Google))
            .Should().BeNull();
    }

    /// <summary>
    /// A verified Microsoft address that matches an unlinked account proposes a link and signs no
    /// one in. The owner links it by signing in to the account, stepping up, and confirming; an
    /// unverified address proposes nothing.
    /// </summary>
    [Fact]
    public async Task MicrosoftSignIn_ShouldProposeAnEmailLink_ThatOnlyTheSignedInOwnerConfirms()
    {
        await using var app = await AuthApiTestApp.CreateAsync();
        var account = await app.SeedUserAsync("ms.target@example.com");
        await app.SeedKnownDeviceAsync(account.Id, "ms-target-device");

        // Any Entra tenant can issue a token whose email claim names this account's address.
        app.OAuth.RegisterMicrosoftToken(
            "ms-unverified",
            new OAuthUser("ms-tenant-impostor", "ms.target@example.com", "Impostor", "microsoft"));
        app.OAuth.RegisterMicrosoftToken(
            "ms-verified",
            new OAuthUser("ms-mailbox-owner", "ms.target@example.com", "Owner", "microsoft", emailVerified: true));

        var unverified = await app.Client.SendAsync(await CreateCsrfRequestAsync(
            app,
            "/api/auth/microsoft",
            new MicrosoftRequest
            {
                Token = "ms-unverified",
                Transport = SessionTransportResolver.ApiValue
            },
            trustedDeviceToken: "ms-target-device"));

        unverified.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await unverified.Content.ReadAsStringAsync()).Should().Contain(MicrosoftEmailUnverifiedException.Code);
        unverified.Headers.TryGetValues("Set-Cookie", out var cookies);
        (cookies ?? []).Should().NotContain(cookie => cookie.Contains("refresh", StringComparison.OrdinalIgnoreCase));
        (await app.FindLinkedSubjectAsync("ms.target@example.com", IdentityProviders.Microsoft)).Should().BeNull();

        var verified = await app.Client.SendAsync(await CreateCsrfRequestAsync(
            app,
            "/api/auth/microsoft",
            new MicrosoftRequest
            {
                Token = "ms-verified",
                Transport = SessionTransportResolver.ApiValue
            },
            trustedDeviceToken: "ms-target-device"));

        verified.StatusCode.Should().Be(HttpStatusCode.OK);
        var proposal = (await app.ReadApiResponseAsync<OAuthAuthenticationResponse>(verified)).Data!;
        proposal.Type.Should().Be(AuthFlowResponseTypes.RequiresLinkConfirmation);
        proposal.Auth.Should().BeNull();
        proposal.LinkConfirmation!.Provider.Should().Be("microsoft");
        proposal.LinkConfirmation.MaskedEmail.Should().NotBe("ms.target@example.com");
        verified.Headers.TryGetValues("Set-Cookie", out var proposalCookies);
        (proposalCookies ?? []).Should().NotContain(cookie => cookie.Contains("refresh", StringComparison.OrdinalIgnoreCase));
        (await app.FindLinkedSubjectAsync("ms.target@example.com", IdentityProviders.Microsoft)).Should().BeNull();

        var owner = await app.LoginApiAsync("ms.target", trustedDeviceToken: "ms-target-device");

        // Confirming is a link change, so it needs the same fresh step-up as any other.
        var withoutProof = await app.PostJsonWithBearerAndCsrfAsync(
            "/api/auth/providers/link/confirm",
            new ConfirmProviderLinkRequest { LinkToken = proposal.LinkConfirmation.LinkToken },
            owner.AccessToken);
        withoutProof.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        await app.GrantStepUpProofAsync(owner.AccessToken);
        var confirmed = await app.PostJsonWithBearerAndCsrfAsync(
            "/api/auth/providers/link/confirm",
            new ConfirmProviderLinkRequest { LinkToken = proposal.LinkConfirmation.LinkToken },
            owner.AccessToken);

        confirmed.StatusCode.Should().Be(HttpStatusCode.OK, await app.DescribeFailureAsync(confirmed));
        (await app.FindLinkedSubjectAsync("ms.target@example.com", IdentityProviders.Microsoft))
            .Should().Be("ms-mailbox-owner");

        // The proposal is spent.
        var replay = await app.PostJsonWithBearerAndCsrfAsync(
            "/api/auth/providers/link/confirm",
            new ConfirmProviderLinkRequest { LinkToken = proposal.LinkConfirmation.LinkToken },
            owner.AccessToken);
        replay.StatusCode.Should().Be(HttpStatusCode.Gone);

        // From now on the subject signs in directly.
        var signIn = await app.Client.SendAsync(await CreateCsrfRequestAsync(
            app,
            "/api/auth/microsoft",
            new MicrosoftRequest
            {
                Token = "ms-verified",
                Transport = SessionTransportResolver.ApiValue
            },
            trustedDeviceToken: "ms-target-device"));
        var signedIn = (await app.ReadApiResponseAsync<OAuthAuthenticationResponse>(signIn)).Data!;
        signedIn.Type.Should().Be(AuthFlowResponseTypes.Authenticated);
        signedIn.Auth!.AccessToken.Should().NotBeNullOrWhiteSpace();
    }

    /// <summary>
    /// Accounts linked before the verification rule keep signing in by subject, including when the
    /// token now reports no address at all.
    /// </summary>
    [Fact]
    public async Task MicrosoftSignIn_ShouldAuthenticateLinkedSubject_WithoutAnEmail()
    {
        await using var app = await AuthApiTestApp.CreateAsync();
        var account = await app.SeedUserAsync("ms.linked@example.com", microsoftId: "ms-linked-subject");
        await app.SeedKnownDeviceAsync(account.Id, "ms-linked-device");

        app.OAuth.RegisterMicrosoftToken(
            "ms-no-email",
            new OAuthUser("ms-linked-subject", null, string.Empty, "microsoft"));

        var response = await app.Client.SendAsync(await CreateCsrfRequestAsync(
            app,
            "/api/auth/microsoft",
            new MicrosoftRequest
            {
                Token = "ms-no-email",
                Transport = SessionTransportResolver.ApiValue
            },
            trustedDeviceToken: "ms-linked-device"));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await app.ReadApiResponseAsync<OAuthAuthenticationResponse>(response);
        body.Data!.Auth.Should().NotBeNull();
        body.Data.Auth!.AccessToken.Should().NotBeNullOrWhiteSpace();
    }


    [Fact]
    public async Task MfaStatus_ShouldReturnEmptyState_ForAuthenticatedUser()
    {
        await using var app = await AuthApiTestApp.CreateAsync();
        var session = await app.SignUpAndVerifyByTokenAsync("mfa-status@example.com", transport: SessionTransportResolver.ApiValue);
        await app.CompleteSessionMfaByEmailAsync("mfa-status@example.com", session.AccessToken);

        var response = await app.GetWithBearerAsync("/api/auth/mfa", session.AccessToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await app.ReadApiResponseAsync<MfaSettingsResponse>(response);
        body.Data!.Email.IsEnabled.Should().BeTrue();
        body.Data.Sms.EnrollmentAvailable.Should().BeTrue();
        body.Data.Sms.IsConfigured.Should().BeFalse();
        body.Data.Sms.IsEnabled.Should().BeFalse();
        body.Data.Sms.MaskedPhoneNumber.Should().BeNull();
        body.Data.Totp.IsConfigured.Should().BeFalse();
    }

    [Fact]
    public async Task MfaStatus_ShouldBeGated_UntilSessionMfaVerified()
    {
        await using var app = await AuthApiTestApp.CreateAsync();
        var session = await app.SignUpAndVerifyByTokenAsync("mfa-gate@example.com", transport: SessionTransportResolver.ApiValue);
        var user = await app.FindUserByEmailAsync("mfa-gate@example.com");
        // Trust the device so a later fresh login resolves straight to an authenticated session.
        await app.SeedKnownDeviceAsync(user!.Id, "known-device");

        // The step-up options endpoint is reachable without prior verification and
        // always offers email as the universal fallback.
        var options = await app.GetWithBearerAsync("/api/auth/mfa/step-up/options", session.AccessToken);
        options.StatusCode.Should().Be(HttpStatusCode.OK);
        (await options.Content.ReadAsStringAsync()).Should().Contain("email");

        // Without an in-session MFA verification the security status endpoint and
        // the gated verification-status probe are both blocked.
        var gated = await app.GetWithBearerAsync("/api/auth/mfa", session.AccessToken);
        gated.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await gated.Content.ReadAsStringAsync()).Should().Contain("MFA_REQUIRED");

        var statusBefore = await app.GetWithBearerAsync("/api/auth/mfa/step-up/status", session.AccessToken);
        statusBefore.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // After an email step-up the same session may access the endpoints.
        await app.CompleteSessionMfaByEmailAsync("mfa-gate@example.com", session.AccessToken);
        var allowed = await app.GetWithBearerAsync("/api/auth/mfa", session.AccessToken);
        allowed.StatusCode.Should().Be(HttpStatusCode.OK);

        var statusAfter = await app.GetWithBearerAsync("/api/auth/mfa/step-up/status", session.AccessToken);
        statusAfter.StatusCode.Should().Be(HttpStatusCode.OK);

        // A separate fresh session (new sid) must verify again.
        var secondSession = await app.LoginApiAsync("mfa-gate");
        var secondGated = await app.GetWithBearerAsync("/api/auth/mfa", secondSession.AccessToken);
        secondGated.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task MfaEnrollmentStart_ShouldPublishSmsMessage()
    {
        await using var app = await AuthApiTestApp.CreateAsync();
        var session = await app.SignUpAndVerifyByTokenAsync("mfa-start@example.com", transport: SessionTransportResolver.ApiValue);
        await app.GrantStepUpProofAsync(session.AccessToken);

        var response = await app.PostJsonWithBearerAndCsrfAsync(
            "/api/auth/mfa/enroll/start",
            new MfaEnrollmentStartRequest
            {
                PhoneNumber = "+14165550123"
            },
            session.AccessToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await app.ReadApiResponseAsync<MfaChallengeResponse>(response);
        body.Data!.MaskedDestination.Should().Be("***-***-0123");
        app.Publisher.SmsMessages.Should().ContainSingle(message =>
            message.PhoneNumber == "+14165550123"
            && message.Challenge == body.Data.Challenge
            && message.Purpose == "mfa enrollment");
    }

    [Fact]
    public async Task MfaEnrollmentVerify_ShouldPersistEnabledEnrollment()
    {
        await using var app = await AuthApiTestApp.CreateAsync();
        var session = await app.SignUpAndVerifyByTokenAsync("mfa-verify@example.com", transport: SessionTransportResolver.ApiValue);
        await app.GrantStepUpProofAsync(session.AccessToken);

        var start = await app.PostJsonWithBearerAndCsrfAsync(
            "/api/auth/mfa/enroll/start",
            new MfaEnrollmentStartRequest
            {
                PhoneNumber = "+14165550123"
            },
            session.AccessToken);
        var startBody = await app.ReadApiResponseAsync<MfaChallengeResponse>(start);
        var sms = app.Publisher.SmsMessages.Last(message => message.Challenge == startBody.Data!.Challenge);

        var verify = await app.PostJsonWithBearerAndCsrfAsync(
            "/api/auth/mfa/enroll/verify",
            new MfaEnrollmentVerifyRequest
            {
                Challenge = startBody.Data!.Challenge,
                Code = sms.Code
            },
            session.AccessToken);

        verify.StatusCode.Should().Be(HttpStatusCode.OK);
        var verifyBody = await app.ReadApiResponseAsync<MfaSettingsResponse>(verify);
        verifyBody.Data!.Sms.IsEnabled.Should().BeTrue();
        verifyBody.Data.Sms.IsConfigured.Should().BeTrue();
        verifyBody.Data.Sms.MaskedPhoneNumber.Should().Be("***-***-0123");

        var user = await app.FindUserByEmailAsync("mfa-verify@example.com");
        var enrollment = await app.FindSmsMfaEnrollmentAsync(user!.Id);
        enrollment.Should().NotBeNull();
        enrollment!.PhoneNumber.Should().Be("+14165550123");
        enrollment.IsSmsMfaEnabled.Should().BeTrue();
        enrollment.PhoneVerifiedAtUtc.Should().NotBeNull();
    }

    [Fact]
    public async Task MfaDisable_ShouldKeepPhoneButDisableEnrollment()
    {
        await using var app = await AuthApiTestApp.CreateAsync();
        var session = await app.SignUpAndVerifyByTokenAsync("mfa-disable@example.com", transport: SessionTransportResolver.ApiValue);
        await app.GrantStepUpProofAsync(session.AccessToken);

        var start = await app.PostJsonWithBearerAndCsrfAsync(
            "/api/auth/mfa/enroll/start",
            new MfaEnrollmentStartRequest
            {
                PhoneNumber = "+14165550123"
            },
            session.AccessToken);
        var startBody = await app.ReadApiResponseAsync<MfaChallengeResponse>(start);
        var sms = app.Publisher.SmsMessages.Last(message => message.Challenge == startBody.Data!.Challenge);

        await app.PostJsonWithBearerAndCsrfAsync(
            "/api/auth/mfa/enroll/verify",
            new MfaEnrollmentVerifyRequest
            {
                Challenge = startBody.Data!.Challenge,
                Code = sms.Code
            },
            session.AccessToken);

        await app.GrantStepUpProofAsync(session.AccessToken);
        var disable = await app.PostJsonWithBearerAndCsrfAsync(
            "/api/auth/mfa/disable",
            new MfaDisableRequest(),
            session.AccessToken);

        disable.StatusCode.Should().Be(HttpStatusCode.OK);
        var disableBody = await app.ReadApiResponseAsync<MfaSettingsResponse>(disable);
        disableBody.Data!.Sms.IsEnabled.Should().BeFalse();
        disableBody.Data.Sms.IsConfigured.Should().BeTrue();
        disableBody.Data.Sms.MaskedPhoneNumber.Should().Be("***-***-0123");

        var user = await app.FindUserByEmailAsync("mfa-disable@example.com");
        var enrollment = await app.FindSmsMfaEnrollmentAsync(user!.Id);
        enrollment.Should().NotBeNull();
        enrollment!.IsSmsMfaEnabled.Should().BeFalse();
        enrollment.PhoneNumber.Should().Be("+14165550123");
        enrollment.PhoneVerifiedAtUtc.Should().NotBeNull();
    }

    [Fact]
    public async Task MfaSmsAliasRoutes_ShouldSupportEnableDisableAndRemoveFlows()
    {
        await using var app = await AuthApiTestApp.CreateAsync();
        var session = await app.SignUpAndVerifyByTokenAsync("mfa-aliases@example.com", transport: SessionTransportResolver.ApiValue);
        await app.GrantStepUpProofAsync(session.AccessToken);

        var aliasEnrollStart = await app.PostJsonWithBearerAndCsrfAsync(
            "/api/auth/mfa/sms/enroll/start",
            new MfaEnrollmentStartRequest
            {
                PhoneNumber = "+14165550123"
            },
            session.AccessToken);
        aliasEnrollStart.StatusCode.Should().Be(HttpStatusCode.OK);
        var aliasEnrollStartBody = await app.ReadApiResponseAsync<MfaChallengeResponse>(aliasEnrollStart);
        var aliasEnrollmentSms = app.Publisher.SmsMessages.Last(message => message.Challenge == aliasEnrollStartBody.Data!.Challenge);

        var aliasEnrollmentVerify = await app.PostJsonWithBearerAndCsrfAsync(
            "/api/auth/mfa/sms/enroll/verify",
            new MfaEnrollmentVerifyRequest
            {
                Challenge = aliasEnrollStartBody.Data!.Challenge,
                Code = aliasEnrollmentSms.Code
            },
            session.AccessToken);
        aliasEnrollmentVerify.StatusCode.Should().Be(HttpStatusCode.OK);
        var aliasEnrollmentBody = await app.ReadApiResponseAsync<MfaSettingsResponse>(aliasEnrollmentVerify);
        aliasEnrollmentBody.Data!.Sms.IsEnabled.Should().BeTrue();

        await app.GrantStepUpProofAsync(session.AccessToken);
        var aliasDisable = await app.PostJsonWithBearerAndCsrfAsync(
            "/api/auth/mfa/sms/disable",
            new MfaDisableRequest(),
            session.AccessToken);
        aliasDisable.StatusCode.Should().Be(HttpStatusCode.OK);
        var aliasDisableBody = await app.ReadApiResponseAsync<MfaSettingsResponse>(aliasDisable);
        aliasDisableBody.Data!.Sms.IsEnabled.Should().BeFalse();

        await app.GrantStepUpProofAsync(session.AccessToken);
        var aliasEnableStart = await app.PostJsonWithBearerAndCsrfAsync(
            "/api/auth/mfa/sms/enable/start",
            new { },
            session.AccessToken);
        aliasEnableStart.StatusCode.Should().Be(HttpStatusCode.OK);
        var aliasEnableStartBody = await app.ReadApiResponseAsync<MfaChallengeResponse>(aliasEnableStart);
        var aliasEnableSms = app.Publisher.SmsMessages.Last(message => message.Challenge == aliasEnableStartBody.Data!.Challenge);

        var aliasEnableVerify = await app.PostJsonWithBearerAndCsrfAsync(
            "/api/auth/mfa/sms/enroll/verify",
            new MfaEnrollmentVerifyRequest
            {
                Challenge = aliasEnableStartBody.Data!.Challenge,
                Code = aliasEnableSms.Code
            },
            session.AccessToken);
        aliasEnableVerify.StatusCode.Should().Be(HttpStatusCode.OK);
        var aliasEnableBody = await app.ReadApiResponseAsync<MfaSettingsResponse>(aliasEnableVerify);
        aliasEnableBody.Data!.Sms.IsEnabled.Should().BeTrue();

        await app.GrantStepUpProofAsync(session.AccessToken);
        var genericDisable = await app.PostJsonWithBearerAndCsrfAsync(
            "/api/auth/mfa/disable",
            new MfaDisableRequest(),
            session.AccessToken);
        genericDisable.StatusCode.Should().Be(HttpStatusCode.OK);

        await app.GrantStepUpProofAsync(session.AccessToken);
        var genericEnableStart = await app.PostJsonWithBearerAndCsrfAsync(
            "/api/auth/mfa/enable/start",
            new { },
            session.AccessToken);
        genericEnableStart.StatusCode.Should().Be(HttpStatusCode.OK);
        var genericEnableStartBody = await app.ReadApiResponseAsync<MfaChallengeResponse>(genericEnableStart);
        var genericEnableSms = app.Publisher.SmsMessages.Last(message => message.Challenge == genericEnableStartBody.Data!.Challenge);

        var genericEnableVerify = await app.PostJsonWithBearerAndCsrfAsync(
            "/api/auth/mfa/enroll/verify",
            new MfaEnrollmentVerifyRequest
            {
                Challenge = genericEnableStartBody.Data!.Challenge,
                Code = genericEnableSms.Code
            },
            session.AccessToken);
        genericEnableVerify.StatusCode.Should().Be(HttpStatusCode.OK);

        await app.GrantStepUpProofAsync(session.AccessToken);
        var genericRemove = await app.PostJsonWithBearerAndCsrfAsync(
            "/api/auth/mfa/remove",
            new MfaDisableRequest(),
            session.AccessToken);
        genericRemove.StatusCode.Should().Be(HttpStatusCode.OK);
        var genericRemoveBody = await app.ReadApiResponseAsync<MfaSettingsResponse>(genericRemove);
        genericRemoveBody.Data!.Sms.IsConfigured.Should().BeFalse();

        await EnrollSmsAsync(
            app,
            session.AccessToken,
            "/api/auth/mfa/enroll/start",
            "/api/auth/mfa/enroll/verify");

        await app.GrantStepUpProofAsync(session.AccessToken);
        var aliasRemove = await app.PostJsonWithBearerAndCsrfAsync(
            "/api/auth/mfa/sms/remove",
            new MfaDisableRequest(),
            session.AccessToken);
        aliasRemove.StatusCode.Should().Be(HttpStatusCode.OK);
        var aliasRemoveBody = await app.ReadApiResponseAsync<MfaSettingsResponse>(aliasRemove);
        aliasRemoveBody.Data!.Sms.IsConfigured.Should().BeFalse();
        aliasRemoveBody.Data.Sms.IsEnabled.Should().BeFalse();
    }

    [Fact]
    public async Task LoginStepUpEndpoints_ShouldSendSms_AndCompleteLogin()
    {
        var originalEnforcement = Environment.GetEnvironmentVariable("AUTH_SMS_MFA_ENFORCEMENT_ENABLED");
        var originalStepUpSms = Environment.GetEnvironmentVariable("AUTH_SMS_MFA_STEP_UP_SMS_ENABLED");
        Environment.SetEnvironmentVariable("AUTH_SMS_MFA_ENFORCEMENT_ENABLED", "true");
        Environment.SetEnvironmentVariable("AUTH_SMS_MFA_STEP_UP_SMS_ENABLED", "true");

        try
        {
            await using var app = await AuthApiTestApp.CreateAsync();

            var session = await app.SignUpAndVerifyByTokenAsync(
                "stepup@example.com",
                transport: SessionTransportResolver.ApiValue);
            await app.GrantStepUpProofAsync(session.AccessToken);

            var enrollStart = await app.PostJsonWithBearerAndCsrfAsync(
                "/api/auth/mfa/enroll/start",
                new MfaEnrollmentStartRequest
                {
                    PhoneNumber = "+14165550123"
                },
                session.AccessToken);
            var enrollStartBody = await app.ReadApiResponseAsync<MfaChallengeResponse>(enrollStart);
            var enrollmentSms = app.Publisher.SmsMessages.Last(message =>
                message.Challenge == enrollStartBody.Data!.Challenge);

            var enrollVerify = await app.PostJsonWithBearerAndCsrfAsync(
                "/api/auth/mfa/enroll/verify",
                new MfaEnrollmentVerifyRequest
                {
                    Challenge = enrollStartBody.Data!.Challenge,
                    Code = enrollmentSms.Code
                },
                session.AccessToken);
            enrollVerify.StatusCode.Should().Be(HttpStatusCode.OK);

            app.Publisher.Clear();

            var login = await app.PostJsonWithCsrfAsync("/api/auth/login", new LoginRequest
            {
                Username = "stepup",
                Password = AuthApiTestApp.DefaultPassword,
                Captcha = "captcha",
                Transport = SessionTransportResolver.ApiValue,
                ReturnUrl = "/bookings/123"
            });

            login.StatusCode.Should().Be(HttpStatusCode.OK);
            var loginBody = await app.ReadApiResponseAsync<LoginAuthenticationResponse>(login);
            loginBody.Data!.Type.Should().Be("requires_step_up");
            loginBody.Data.StepUp.Should().NotBeNull();
            loginBody.Data.StepUp!.AvailableMethods.Should().Contain(new[] { "sms", "email" });

            var startStepUp = await app.PostJsonWithCsrfAsync("/api/auth/mfa/start", new StartLoginStepUpRequest
            {
                Challenge = loginBody.Data.StepUp.Challenge,
                Method = "sms"
            });

            startStepUp.StatusCode.Should().Be(HttpStatusCode.OK);
            var startStepUpBody = await app.ReadApiResponseAsync<StartLoginStepUpResponse>(startStepUp);
            startStepUpBody.Data!.SelectedMethod.Should().Be("sms");
            startStepUpBody.Data.Challenge.Should().NotBe(loginBody.Data.StepUp.Challenge);
            app.Publisher.SmsMessages.Should().ContainSingle(message =>
                message.Challenge == startStepUpBody.Data.Challenge
                && message.Purpose == "sign-in verification");

            var stepUpSms = app.Publisher.SmsMessages.Single(message =>
                message.Challenge == startStepUpBody.Data.Challenge);

            var verifyStepUp = await app.PostJsonWithCsrfAsync("/api/auth/mfa/verify", new VerifyLoginStepUpRequest
            {
                Challenge = startStepUpBody.Data.Challenge,
                Code = stepUpSms.Code
            });

            verifyStepUp.StatusCode.Should().Be(HttpStatusCode.OK);
            var verifyStepUpBody = await app.ReadApiResponseAsync<AuthenticatedSessionResponse>(verifyStepUp);
            verifyStepUpBody.Data!.AccessToken.Should().NotBeNullOrWhiteSpace();
            verifyStepUpBody.Data.RefreshToken.Should().NotBeNullOrWhiteSpace();
            verifyStepUpBody.Data.SessionBindingToken.Should().NotBeNullOrWhiteSpace();
            verifyStepUpBody.Data.ReturnPath.Should().Be("/bookings/123");
        }
        finally
        {
            Environment.SetEnvironmentVariable("AUTH_SMS_MFA_ENFORCEMENT_ENABLED", originalEnforcement);
            Environment.SetEnvironmentVariable("AUTH_SMS_MFA_STEP_UP_SMS_ENABLED", originalStepUpSms);
        }
    }

    private static async Task<HttpRequestMessage> CreateCsrfRequestAsync(
        AuthApiTestApp app,
        string path,
        object payload,
        string? trustedDeviceToken = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(payload)
        };
        request.Headers.Add(
            backend.main.application.security.CsrfConfiguration.CsrfHeaderName,
            await app.GetCsrfTokenAsync());

        if (!string.IsNullOrWhiteSpace(trustedDeviceToken))
            request.Headers.Add(HttpUtility.TrustedDeviceHeaderName, trustedDeviceToken);

        return request;
    }

    private static async Task<AuthApiTestApp.ApiEnvelope<MfaSettingsResponse>> EnrollSmsAsync(
        AuthApiTestApp app,
        string accessToken,
        string startPath,
        string verifyPath,
        string phoneNumber = "+14165550123")
    {
        await app.GrantStepUpProofAsync(accessToken);
        var start = await app.PostJsonWithBearerAndCsrfAsync(
            startPath,
            new MfaEnrollmentStartRequest
            {
                PhoneNumber = phoneNumber
            },
            accessToken);
        start.StatusCode.Should().Be(HttpStatusCode.OK);
        var startBody = await app.ReadApiResponseAsync<MfaChallengeResponse>(start);
        var sms = app.Publisher.SmsMessages.Last(message => message.Challenge == startBody.Data!.Challenge);

        var verify = await app.PostJsonWithBearerAndCsrfAsync(
            verifyPath,
            new MfaEnrollmentVerifyRequest
            {
                Challenge = startBody.Data!.Challenge,
                Code = sms.Code
            },
            accessToken);
        verify.StatusCode.Should().Be(HttpStatusCode.OK);
        return await app.ReadApiResponseAsync<MfaSettingsResponse>(verify);
    }

    private static Task<HttpResponseMessage> PostApiRefreshAsync(
        AuthApiTestApp app,
        AuthenticatedSessionResponse session) =>
        app.Client.PostAsJsonAsync("/api/auth/api/refresh", new RefreshTokenRequest
        {
            RefreshToken = session.RefreshToken,
            SessionBindingToken = session.SessionBindingToken
        });

    private static async Task<AuthenticatedSessionResponse> RefreshApiAsync(
        AuthApiTestApp app,
        AuthenticatedSessionResponse session)
    {
        var response = await PostApiRefreshAsync(app, session);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await app.ReadApiResponseAsync<AuthenticatedSessionResponse>(response);
        body.Data.Should().NotBeNull();
        return body.Data!;
    }

    private static string ReadSessionId(string accessToken) =>
        new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler()
            .ReadJwtToken(accessToken)
            .Claims
            .First(claim => claim.Type == TokenService.SessionIdClaimType)
            .Value;

    /// <summary>Wall-clock time plus an offset the test can move forward.</summary>
    private sealed class AdvanceableTimeProvider : TimeProvider
    {
        private TimeSpan _offset;

        public void Advance(TimeSpan by) => _offset += by;

        public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + _offset;
    }
}
