namespace backend.main.application.environment
{
    /// <summary>
    /// Environment detection for dev/test-only bypass switches (captcha,
    /// seed-account MFA) read from <see cref="IConfiguration"/>. It shares
    /// <see cref="AppEnvironmentName"/> with <see cref="EnvironmentSetting"/>, so an
    /// unset environment is production everywhere and a bypass can never fail open.
    /// </summary>
    internal static class BypassEnvironment
    {
        public static string ResolveName(IConfiguration config) =>
            AppEnvironmentName.Resolve(key => config[key]);

        public static bool IsNonProduction(string environmentName) =>
            AppEnvironmentName.IsNonProduction(environmentName);

        public static bool ParseBool(string? value) =>
            bool.TryParse(value, out var parsed) && parsed;
    }
}
