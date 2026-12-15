using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;

using backend.main.application.security;
using backend.main.features.auth.contracts.requests;
using backend.main.features.auth.events;
using backend.main.features.auth.token;
using backend.main.utilities;
using backend.tests.Integration.Infrastructure;

using FluentAssertions;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace backend.tests.Integration.Application.Security;

/// <summary>
/// Drives requests through the real pipeline as if they arrived from the SSR proxy or from an
/// untrusted peer, and checks which client address and scheme the API settles on.
/// </summary>
[Collection(IntegrationTestCollection.Name)]
public sealed class ForwardedHeadersEndpointTests
{
    private const string SsrProxy = "10.0.0.5";
    private const string ClientA = "198.51.100.20";
    private const string ClientB = "198.51.100.21";

    [Fact]
    public async Task TrustedProxy_ShouldApplyTheForwardedClientAddressAndScheme()
    {
        var probe = new ConnectionProbe(SsrProxy);
        await using var app = await CreateAppAsync(probe, new("ForwardedHeaders:KnownProxies:0", SsrProxy));

        await GetCsrfAsync(app, forwardedFor: ClientA, forwardedProto: "http");

        // The test client speaks https; seeing http proves the proxy's proto was applied.
        probe.Last.Should().Be((ClientA, "http"));
    }

    [Theory]
    [InlineData("https", true)]
    [InlineData("http", false)]
    public async Task CsrfCookie_ShouldBeSecureExactlyWhenTheClientUsedHttps(string forwardedProto, bool secure)
    {
        var probe = new ConnectionProbe(SsrProxy);
        await using var app = await CreateAppAsync(probe, new("ForwardedHeaders:KnownProxies:0", SsrProxy));

        var cookie = await GetCsrfAsync(app, forwardedFor: ClientA, forwardedProto: forwardedProto);

        cookie.Contains("; secure", StringComparison.OrdinalIgnoreCase).Should().Be(secure, cookie);
    }

    [Fact]
    public async Task TrustedNetwork_ShouldApplyTheForwardedClientAddress()
    {
        var probe = new ConnectionProbe("10.1.2.3");
        await using var app = await CreateAppAsync(probe, new("ForwardedHeaders:KnownNetworks:0", "10.0.0.0/8"));

        await GetCsrfAsync(app, forwardedFor: ClientA, forwardedProto: "https");

        probe.Last.Should().Be((ClientA, "https"));
    }

    [Fact]
    public async Task UntrustedPeer_ShouldNotBeAbleToChooseItsAddressOrScheme()
    {
        var probe = new ConnectionProbe("203.0.113.9");
        await using var app = await CreateAppAsync(probe, new("ForwardedHeaders:KnownProxies:0", SsrProxy));

        await GetCsrfAsync(app, forwardedFor: "1.2.3.4", forwardedProto: "http");

        probe.Last.Should().Be(("203.0.113.9", "https"));
    }

    [Fact]
    public async Task ForwardedAddressWithoutProto_ShouldBeIgnored()
    {
        // The SSR proxy always sends both; a lone X-Forwarded-For is not from it.
        var probe = new ConnectionProbe(SsrProxy);
        await using var app = await CreateAppAsync(probe, new("ForwardedHeaders:KnownProxies:0", SsrProxy));

        await GetCsrfAsync(app, forwardedFor: ClientA, forwardedProto: null);

        probe.Last.Should().Be((SsrProxy, "https"));
    }

    [Fact]
    public async Task SecurityEvents_ShouldHashEachForwardedClient_NotTheProxy()
    {
        var probe = new ConnectionProbe(SsrProxy);
        var sink = new RecordingSink();
        await using var app = await CreateAppAsync(
            probe,
            new("ForwardedHeaders:KnownProxies:0", SsrProxy),
            sink);
        await app.SeedUserAsync("forwarded-events@example.com", username: "forwarded-events");

        (await FailLoginAsync(app, ClientA)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await FailLoginAsync(app, ClientB)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var hasher = app.Services.GetRequiredService<AuthIdentifierHasher>();
        sink.Events
            .Where(securityEvent => securityEvent.Definition == AuthSecurityEvents.SignInFailed)
            .Select(securityEvent => securityEvent.SourceIpHash)
            .Should().Equal(hasher.HashSourceIp(ClientA), hasher.HashSourceIp(ClientB))
            .And.NotContain(hasher.HashSourceIp(SsrProxy));
    }

    private static Task<AuthApiTestApp> CreateAppAsync(
        ConnectionProbe probe,
        KeyValuePair<string, string?> trust,
        RecordingSink? sink = null) =>
        AuthApiTestApp.CreateAsync(
            serviceOverrides: services =>
            {
                services.AddSingleton<IStartupFilter>(probe);
                if (sink is not null)
                    services.AddSingleton<IAuthSecurityEventSink>(sink);
            },
            configurationOverrides: new Dictionary<string, string?> { [trust.Key] = trust.Value });

    private static async Task<string> GetCsrfAsync(AuthApiTestApp app, string forwardedFor, string? forwardedProto)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/auth/csrf");
        request.Headers.Add("X-Forwarded-For", forwardedFor);
        if (forwardedProto is not null)
            request.Headers.Add("X-Forwarded-Proto", forwardedProto);

        using var response = await app.Client.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await app.DescribeFailureAsync(response));
        return response.Headers.GetValues("Set-Cookie")
            .Single(cookie => cookie.StartsWith($"{CsrfConfiguration.CsrfCookieName}=", StringComparison.Ordinal));
    }

    private static async Task<HttpResponseMessage> FailLoginAsync(AuthApiTestApp app, string forwardedFor)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
        {
            Content = JsonContent.Create(new LoginRequest
            {
                Username = "forwarded-events",
                Password = "certainly not the right passphrase",
                Captcha = "captcha",
                Transport = SessionTransportResolver.ApiValue,
            })
        };
        request.Headers.Add("X-Forwarded-For", forwardedFor);
        request.Headers.Add("X-Forwarded-Proto", "https");
        request.Headers.Add(HttpUtility.TrustedDeviceHeaderName, "known-device");
        request.Headers.Add(CsrfConfiguration.CsrfHeaderName, await app.GetCsrfTokenAsync());
        return await app.Client.SendAsync(request);
    }

    /// <summary>
    /// Gives each request a TCP peer address, as Kestrel would (the test server leaves it unset),
    /// and records the address and scheme the rest of the pipeline settled on.
    /// </summary>
    private sealed class ConnectionProbe(string peerAddress) : IStartupFilter
    {
        private readonly ConcurrentQueue<(string? Address, string Scheme)> _seen = new();

        public (string? Address, string Scheme) Last => _seen.Last();

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nextMiddleware) =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Parse(peerAddress);
                // UseForwardedHeaders rewrites the connection in place before the endpoint runs.
                // Record it as the response starts, which the client cannot observe before.
                context.Response.OnStarting(() =>
                {
                    _seen.Enqueue((context.Connection.RemoteIpAddress?.ToString(), context.Request.Scheme));
                    return Task.CompletedTask;
                });
                return nextMiddleware(context);
            });
            next(app);
        };
    }

    private sealed class RecordingSink : IAuthSecurityEventSink
    {
        public ConcurrentQueue<AuthSecurityEvent> Events { get; } = new();

        public void Write(AuthSecurityEvent securityEvent) => Events.Enqueue(securityEvent);
    }
}
