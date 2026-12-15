namespace backend.main.application.environment
{
    /// <summary>
    /// The single resolver for the application's environment name. An unset
    /// environment resolves to <c>production</c>, so a deployment that forgets the
    /// variable gets production validation, HSTS, and bypass rules instead of
    /// silently running with development relaxations.
    /// </summary>
    public static class AppEnvironmentName
    {
        public const string Production = "production";

        private static readonly string[] Keys = ["ENVIRONMENT", "ASPNETCORE_ENVIRONMENT", "DOTNET_ENVIRONMENT"];

        public static string Resolve(Func<string, string?> lookup)
        {
            foreach (var key in Keys)
            {
                var value = lookup(key);
                if (!string.IsNullOrWhiteSpace(value))
                    return value.Trim().ToLowerInvariant();
            }

            return Production;
        }

        public static bool IsNonProduction(string environmentName) =>
            environmentName is "development" or "dev" or "test" or "testing";
    }
}
