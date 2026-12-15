using System.Net;

using backend.main.application.environment;
using backend.main.shared.utilities.logger;

using Microsoft.AspNetCore.HttpOverrides;

using IPNetwork = System.Net.IPNetwork;

namespace backend.main.application.security
{
    /// <summary>
    /// Applies <c>X-Forwarded-For</c> and <c>X-Forwarded-Proto</c> only when the request arrives
    /// from a configured proxy. Browsers reach the API through the SSR server, which replaces any
    /// client-supplied forwarding headers with a single entry of its own, so
    /// <c>ForwardedHeaders:KnownProxies</c> (or <c>KnownNetworks</c>) must name that server for
    /// rate limits, abuse controls, and security events to see the real client address.
    /// </summary>
    public static class ForwardedHeadersConfiguration
    {
        public const string SectionName = "ForwardedHeaders";
        public const int DefaultForwardLimit = 1;

        public static IServiceCollection AddForwardedHeaders(
            this IServiceCollection services,
            IConfiguration config
        )
        {
            // Read inside Configure so host-level configuration overrides are honoured.
            services.Configure<ForwardedHeadersOptions>(options => Apply(options, config));
            return services;
        }

        internal static void Apply(ForwardedHeadersOptions options, IConfiguration config)
        {
            var section = config.GetSection(SectionName);

            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            options.ForwardLimit = ParseForwardLimit(section["ForwardLimit"]);
            options.RequireHeaderSymmetry = true;

            var proxies = ReadList(section, "KnownProxies");
            foreach (var proxy in proxies)
            {
                if (!IPAddress.TryParse(proxy, out var address))
                    throw new InvalidOperationException(
                        $"ForwardedHeaders:KnownProxies entry '{proxy}' is not an IP address."
                    );

                options.KnownProxies.Add(address);
            }

            var networks = ReadList(section, "KnownNetworks");
            foreach (var network in networks)
            {
                if (!IPNetwork.TryParse(network, out var parsed))
                    throw new InvalidOperationException(
                        $"ForwardedHeaders:KnownNetworks entry '{network}' is not a CIDR network such as 10.0.0.0/8."
                    );

                options.KnownIPNetworks.Add(parsed);
            }

            var environmentName = AppEnvironmentName.Resolve(key => config[key]);
            if (proxies.Count == 0 && networks.Count == 0 && !AppEnvironmentName.IsNonProduction(environmentName))
            {
                // Not fatal: a directly exposed API needs no trusted proxy. Behind the SSR proxy,
                // though, every client then shares the proxy's address and IP budgets.
                Logger.Warn(
                    "ForwardedHeaders:KnownProxies and KnownNetworks are empty. Behind the SSR proxy or an ingress, " +
                    "every request will appear to come from the proxy; configure them (docs/CONFIGURATION.md)."
                );
            }
        }

        private static int ParseForwardLimit(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return DefaultForwardLimit;

            if (!int.TryParse(value, out var limit) || limit < 1)
                throw new InvalidOperationException(
                    $"ForwardedHeaders:ForwardLimit must be a positive integer, got '{value}'."
                );

            return limit;
        }

        private static List<string> ReadList(IConfigurationSection section, string key) =>
            (section.GetSection(key).Get<string[]>() ?? [])
                .Select(entry => entry.Trim())
                .Where(entry => entry.Length > 0)
                .ToList();
    }
}
