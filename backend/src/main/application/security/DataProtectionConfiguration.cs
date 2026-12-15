using backend.main.infrastructure.redis;

using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.StackExchangeRedis;
using Microsoft.Extensions.Options;

using StackExchange.Redis;

namespace backend.main.application.security
{
    /// <summary>
    /// Keeps the ASP.NET Core Data Protection key ring in Redis, so antiforgery (CSRF) tokens
    /// issued by one API replica are accepted by every other replica and survive restarts and
    /// deploys. Without it each process generated its own ephemeral keys.
    /// </summary>
    /// <remarks>
    /// The repository resolves Redis on each read, not at registration. The test host adds Redis
    /// after Program registers services, and a replica that starts while Redis is down picks up
    /// the connection once the background reconnect succeeds. Until then the key ring fails
    /// closed: CSRF issuance and validation error out rather than fall back to keys that no other
    /// replica shares. Key rotation, backup, and loss are covered in
    /// docs/operations/key-rotation.md.
    /// </remarks>
    public static class DataProtectionConfiguration
    {
        /// <summary>Isolates this app's protected payloads; changing it invalidates every outstanding token.</summary>
        public const string ApplicationName = "event-api";

        /// <summary>The Redis list holding the key ring's XML elements.</summary>
        public const string RedisKey = "DataProtection-Keys";

        public static IServiceCollection AddAppDataProtection(
            this IServiceCollection services,
            bool persistKeysToRedis = true
        )
        {
            services.AddDataProtection().SetApplicationName(ApplicationName);

            if (persistKeysToRedis)
                services.AddSingleton<IConfigureOptions<KeyManagementOptions>, RedisKeyRingOptionsSetup>();

            return services;
        }

        internal static IDatabase ResolveKeyRingDatabase(IServiceProvider services) =>
            services.GetService<RedisReconnectState>()?.Resource?.Database
            ?? throw new InvalidOperationException(
                "The Data Protection key ring is stored in Redis, and Redis is unavailable. "
                + "CSRF tokens cannot be issued or validated until the connection is restored."
            );

        private sealed class RedisKeyRingOptionsSetup(IServiceProvider services)
            : IConfigureOptions<KeyManagementOptions>
        {
            public void Configure(KeyManagementOptions options) =>
                options.XmlRepository = new RedisXmlRepository(
                    () => ResolveKeyRingDatabase(services),
                    RedisKey
                );
        }
    }
}
