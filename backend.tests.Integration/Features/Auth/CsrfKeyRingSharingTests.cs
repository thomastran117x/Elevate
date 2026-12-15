using System.Net;
using System.Net.Http.Json;

using backend.main.application.security;
using backend.main.features.auth.contracts.requests;
using backend.main.features.auth.token;
using backend.main.utilities;
using backend.tests.Integration.Infrastructure;

using FluentAssertions;

using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.StackExchangeRedis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

using StackExchange.Redis;

namespace backend.tests.Integration.Features.Auth;

/// <summary>
/// CSRF tokens are protected by the Data Protection key ring. These tests run two API hosts over
/// the same Redis and check that a token minted by one is accepted by the other, as it must be
/// across replicas and across a restart.
/// </summary>
[Collection(IntegrationTestCollection.Name)]
public sealed class CsrfKeyRingSharingTests
{
    [Fact]
    public async Task CsrfToken_FromOneHost_ShouldBeAcceptedByAnotherHostSharingRedis()
    {
        // A private (non-pooled) host, so its key ring starts from this test's Redis namespace.
        await using var app = await AuthApiTestApp.CreateAsync(
            configurationOverrides: new Dictionary<string, string?> { ["Tests:CsrfKeyRing"] = "isolated" });
        var (token, cookie) = await IssueCsrfAsync(app.Client);

        using var otherHost = app.CreatePeerClient();
        using var response = await LoginWithCsrfAsync(otherHost, token, cookie);

        // 401 means CSRF validation passed and the credentials were checked; a key-ring mismatch
        // would be 400 CSRF_VALIDATION_FAILED.
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized, await app.DescribeFailureAsync(response));

        app.Services.GetRequiredService<IOptions<KeyManagementOptions>>().Value.XmlRepository
            .Should().BeOfType<RedisXmlRepository>();
        var redis = app.Services.GetRequiredService<IConnectionMultiplexer>();
        (await redis.GetDatabase(app.ResourceSlot).KeyExistsAsync(DataProtectionConfiguration.RedisKey))
            .Should().BeTrue("the shared key ring must live in Redis, not in a host-local default store");
    }

    [Fact]
    public async Task ForgedCsrfToken_ShouldStillBeRejected()
    {
        await using var app = await AuthApiTestApp.CreateAsync(
            configurationOverrides: new Dictionary<string, string?> { ["Tests:CsrfKeyRing"] = "isolated" });
        var (_, cookie) = await IssueCsrfAsync(app.Client);

        using var otherHost = app.CreatePeerClient();
        using var response = await LoginWithCsrfAsync(otherHost, "not-a-real-token", cookie);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("CSRF_VALIDATION_FAILED");
    }

    private static async Task<(string Token, string Cookie)> IssueCsrfAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/api/auth/csrf");
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<CsrfEnvelope>();
        var cookie = AuthApiTestApp.ExtractCookie(response, CsrfConfiguration.CsrfCookieName);

        cookie.Should().NotBeNullOrEmpty();
        return (body!.Data!.Token, cookie!);
    }

    private static Task<HttpResponseMessage> LoginWithCsrfAsync(HttpClient client, string token, string cookie)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
        {
            Content = JsonContent.Create(new LoginRequest
            {
                Username = "no-such-user-for-csrf",
                Password = "certainly not the right passphrase",
                Captcha = "captcha",
                Transport = SessionTransportResolver.ApiValue,
            })
        };
        // The other host's client has its own cookie jar, so carry the cookie across by hand.
        request.Headers.Add("Cookie", $"{CsrfConfiguration.CsrfCookieName}={cookie}");
        request.Headers.Add(CsrfConfiguration.CsrfHeaderName, token);
        request.Headers.Add(HttpUtility.TrustedDeviceHeaderName, "known-device");
        return client.SendAsync(request);
    }

    private sealed record CsrfEnvelope(CsrfPayload? Data);

    private sealed record CsrfPayload(string Token);
}
