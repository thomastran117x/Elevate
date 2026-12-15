using System.Net;
using System.Security.Claims;

using backend.main.application.security;

using FluentAssertions;

using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Timeouts;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

using Moq;

namespace backend.tests.Unit.Application.Security;

public class SecurityConfigurationTests
{
    [Fact]
    public void AddCustomCors_ShouldUseConfiguredOrigins_AndExposeExpectedHeaders()
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Cors:Origins:0"] = "https://app.example.com",
                ["Cors:Origins:1"] = "https://admin.example.com"
            })
            .Build();

        services.AddCustomCors(config);

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<CorsOptions>>().Value;
        var policy = options.GetPolicy(CorsConfiguration.DefaultPolicyName);

        policy.Should().NotBeNull();
        policy!.Origins.Should().Equal("https://app.example.com", "https://admin.example.com");
        policy.AllowAnyHeader.Should().BeTrue();
        policy.AllowAnyMethod.Should().BeTrue();
        policy.SupportsCredentials.Should().BeTrue();
        policy.ExposedHeaders.Should().Contain([
            "X-Request-Id",
            "X-RateLimit-Limit",
            "X-RateLimit-Remaining",
            "X-RateLimit-Reset"
        ]);
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Testing")]
    public void AddCustomCors_ShouldFallbackToLocalhost_WhenOriginsMissingOutsideProduction(string environment)
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ASPNETCORE_ENVIRONMENT"] = environment })
            .Build();

        services.AddCustomCors(config);

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<CorsOptions>>().Value;
        var policy = options.GetPolicy(CorsConfiguration.DefaultPolicyName);

        policy.Should().NotBeNull();
        policy!.Origins.Should().Equal("http://localhost:3090");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Production")]
    [InlineData("Staging")]
    public void AddCustomCors_ShouldRefuseToStart_WhenOriginsMissingInProduction(string? environment)
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ASPNETCORE_ENVIRONMENT"] = environment,
                ["Cors:Origins:0"] = " "
            })
            .Build();

        var act = () => services.AddCustomCors(config);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*Cors:Origins must be configured*");
    }

    [Fact]
    public void AddCustomCsrf_ShouldConfigureExpectedHeader_AndCookieSettings()
    {
        var services = new ServiceCollection();

        services.AddCustomCsrf();

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<AntiforgeryOptions>>().Value;

        options.HeaderName.Should().Be(CsrfConfiguration.CsrfHeaderName);
        options.Cookie.Name.Should().Be(CsrfConfiguration.CsrfCookieName);
        options.Cookie.HttpOnly.Should().BeFalse();
        options.Cookie.SameSite.Should().Be(SameSiteMode.Strict);
        options.Cookie.SecurePolicy.Should().Be(CookieSecurePolicy.SameAsRequest);
    }

    [Theory]
    [InlineData("/api/auth/login")]
    [InlineData("/api/auth/mfa/enroll/start")]
    [InlineData("/api/auth/mfa/enroll/verify")]
    [InlineData("/api/auth/mfa/enable/start")]
    [InlineData("/api/auth/mfa/disable")]
    [InlineData("/api/auth/mfa/remove")]
    [InlineData("/api/auth/mfa/sms/enroll/start")]
    [InlineData("/api/auth/mfa/sms/enroll/verify")]
    [InlineData("/api/auth/mfa/sms/enable/start")]
    [InlineData("/api/auth/mfa/sms/disable")]
    [InlineData("/api/auth/mfa/sms/remove")]
    [InlineData("/api/auth/mfa/totp/enroll/start")]
    [InlineData("/api/auth/mfa/totp/enroll/verify")]
    [InlineData("/api/auth/mfa/totp/enable")]
    [InlineData("/api/auth/mfa/totp/disable")]
    [InlineData("/api/auth/mfa/totp/remove")]
    [InlineData("/api/auth/mfa/verify/totp")]
    public async Task UseRefreshCsrfValidation_ShouldValidateProtectedPostRequests(string path)
    {
        var antiforgery = new Mock<IAntiforgery>();
        var services = new ServiceCollection()
            .AddSingleton(antiforgery.Object)
            .BuildServiceProvider();
        var app = new ApplicationBuilder(services);
        app.UseRefreshCsrfValidation();
        app.Run(_ => Task.CompletedTask);

        var pipeline = app.Build();
        var context = new DefaultHttpContext
        {
            RequestServices = services
        };
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = path;

        await pipeline(context);

        antiforgery.Verify(service => service.ValidateRequestAsync(context), Times.Once);
    }

    [Theory]
    [InlineData("GET", "/api/auth/login")]
    [InlineData("GET", "/api/auth/mfa/sms/disable")]
    [InlineData("POST", "/api/auth/mfa")]
    public async Task UseRefreshCsrfValidation_ShouldSkipValidation_ForUnprotectedRequests(string method, string path)
    {
        var antiforgery = new Mock<IAntiforgery>();
        var services = new ServiceCollection()
            .AddSingleton(antiforgery.Object)
            .BuildServiceProvider();
        var app = new ApplicationBuilder(services);
        app.UseRefreshCsrfValidation();
        app.Run(_ => Task.CompletedTask);

        var pipeline = app.Build();
        var context = new DefaultHttpContext
        {
            RequestServices = services
        };
        context.Request.Method = method;
        context.Request.Path = path;

        await pipeline(context);

        antiforgery.Verify(service => service.ValidateRequestAsync(It.IsAny<HttpContext>()), Times.Never);
    }

    [Fact]
    public async Task GetAndStoreAnonymousTokens_ShouldPassThePreAuthenticationCheck_WhenSignedIn()
    {
        using var services = RealAntiforgeryServices();
        var signedIn = SignedInUser();
        var context = new DefaultHttpContext { RequestServices = services, User = signedIn };

        var tokens = services.GetRequiredService<IAntiforgery>().GetAndStoreAnonymousTokens(context);

        context.User.Should().BeSameAs(signedIn, "the signed-in user is restored after issuing");
        (await PassesPreAuthenticationCheckAsync(services, tokens)).Should().BeTrue();
    }

    [Fact]
    public async Task GetAndStoreTokens_BoundToTheSignedInUser_ShouldFailThePreAuthenticationCheck()
    {
        // Why /auth/csrf issues anonymous tokens: a user-bound token can never pass the check.
        using var services = RealAntiforgeryServices();
        var context = new DefaultHttpContext { RequestServices = services, User = SignedInUser() };

        var tokens = services.GetRequiredService<IAntiforgery>().GetAndStoreTokens(context);

        (await PassesPreAuthenticationCheckAsync(services, tokens)).Should().BeFalse();
    }

    [Fact]
    public void AddForwardedHeaders_ShouldParseConfiguredProxies_AndNetworks()
    {
        var options = ForwardedHeadersOptionsFor(new Dictionary<string, string?>
        {
            ["ForwardedHeaders:KnownProxies:0"] = " 10.0.0.1 ",
            ["ForwardedHeaders:KnownProxies:1"] = "",
            ["ForwardedHeaders:KnownNetworks:0"] = "192.168.0.0/24",
            ["ForwardedHeaders:KnownNetworks:1"] = "fd00::/8"
        });

        options.ForwardedHeaders.Should().Be(
            ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto);
        options.ForwardLimit.Should().Be(1);
        options.RequireHeaderSymmetry.Should().BeTrue();
        options.KnownProxies.Should().Contain(IPAddress.Parse("10.0.0.1"));
        options.KnownIPNetworks.Should().Contain(System.Net.IPNetwork.Parse("192.168.0.0/24"));
        options.KnownIPNetworks.Should().Contain(System.Net.IPNetwork.Parse("fd00::/8"));
    }

    [Fact]
    public void AddForwardedHeaders_ShouldHonourAConfiguredForwardLimit()
    {
        var options = ForwardedHeadersOptionsFor(new Dictionary<string, string?>
        {
            ["ForwardedHeaders:ForwardLimit"] = "2"
        });

        options.ForwardLimit.Should().Be(2);
    }

    [Theory]
    [InlineData("ForwardedHeaders:KnownProxies:0", "invalid-ip", "*KnownProxies entry 'invalid-ip'*")]
    [InlineData("ForwardedHeaders:KnownNetworks:0", "bad-network", "*KnownNetworks entry 'bad-network'*")]
    [InlineData("ForwardedHeaders:KnownNetworks:0", "10.0.0.1", "*KnownNetworks entry '10.0.0.1'*")]
    [InlineData("ForwardedHeaders:ForwardLimit", "0", "*ForwardLimit must be a positive integer*")]
    [InlineData("ForwardedHeaders:ForwardLimit", "many", "*ForwardLimit must be a positive integer*")]
    public void AddForwardedHeaders_ShouldRefuseInvalidSettings(string key, string value, string message)
    {
        var act = () => ForwardedHeadersOptionsFor(new Dictionary<string, string?> { [key] = value });

        act.Should().Throw<InvalidOperationException>().WithMessage(message);
    }

    private static ForwardedHeadersOptions ForwardedHeadersOptionsFor(Dictionary<string, string?> settings)
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

        services.AddForwardedHeaders(config);

        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IOptions<ForwardedHeadersOptions>>().Value;
    }

    [Fact]
    public void AddCustomRequestTimeouts_ShouldConfigureDefaultAndLongRunningPolicies()
    {
        var services = new ServiceCollection();

        services.AddCustomRequestTimeouts();

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<RequestTimeoutOptions>>().Value;

        options.DefaultPolicy.Should().NotBeNull();
        options.DefaultPolicy!.Timeout.Should().Be(TimeSpan.FromSeconds(30));
        options.Policies.Should().ContainKey(RequestTimeoutConfiguration.LongRunning);
        options.Policies[RequestTimeoutConfiguration.LongRunning].Timeout.Should().Be(TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task UseSecurityHeaders_ShouldAppendExpectedResponseHeaders()
    {
        var services = new ServiceCollection().BuildServiceProvider();
        var app = new ApplicationBuilder(services);
        app.UseSecurityHeaders();
        app.Run(context =>
        {
            context.Response.StatusCode = StatusCodes.Status200OK;
            return Task.CompletedTask;
        });

        var pipeline = app.Build();
        var context = new DefaultHttpContext();

        await pipeline(context);

        context.Response.Headers["X-Content-Type-Options"].ToString().Should().Be("nosniff");
        context.Response.Headers["X-Frame-Options"].ToString().Should().Be("DENY");
        context.Response.Headers["X-Permitted-Cross-Domain-Policies"].ToString().Should().Be("none");
        context.Response.Headers["Referrer-Policy"].ToString().Should().Be("strict-origin-when-cross-origin");
        context.Response.Headers["Permissions-Policy"].ToString()
            .Should().Contain("camera=()");
        context.Response.Headers["Content-Security-Policy"].ToString()
            .Should().Be("default-src 'none'; frame-ancestors 'none'");
    }

    [Fact]
    public void UseHttpsEnforcement_ShouldReturnTheSameBuilder()
    {
        var services = new ServiceCollection().BuildServiceProvider();
        var app = new ApplicationBuilder(services);

        var result = app.UseHttpsEnforcement();

        result.Should().BeSameAs(app);
    }

    private static ServiceProvider RealAntiforgeryServices()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddDataProtection().UseEphemeralDataProtectionProvider();
        services.AddCustomCsrf();
        return services.BuildServiceProvider();
    }

    private static ClaimsPrincipal SignedInUser() =>
        new(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "42"), new Claim(ClaimTypes.Name, "signed-in")],
            authenticationType: "Bearer"));

    /// <summary>Validates as UseRefreshCsrfValidation does: before authentication, so anonymously.</summary>
    private static Task<bool> PassesPreAuthenticationCheckAsync(
        IServiceProvider services,
        AntiforgeryTokenSet tokens)
    {
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Method = HttpMethods.Post;
        context.Request.Headers.Cookie = $"{CsrfConfiguration.CsrfCookieName}={tokens.CookieToken}";
        context.Request.Headers[CsrfConfiguration.CsrfHeaderName] = tokens.RequestToken;
        return services.GetRequiredService<IAntiforgery>().IsRequestValidAsync(context);
    }
}
