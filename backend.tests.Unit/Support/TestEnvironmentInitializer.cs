using System.Runtime.CompilerServices;

namespace backend.tests.Unit.Support;

/// <summary>
/// Names the test environment before any test touches the static <c>EnvironmentSetting</c>. It
/// resolves the environment once per process and treats an unset one as production, which would
/// otherwise make development/test-only behaviour, such as SMS without Twilio, depend on whether
/// the machine running the tests happens to have a <c>.env</c> file.
/// </summary>
internal static class TestEnvironmentInitializer
{
    [ModuleInitializer]
    internal static void UseTestingEnvironment()
    {
        string[] keys = ["ENVIRONMENT", "ASPNETCORE_ENVIRONMENT", "DOTNET_ENVIRONMENT"];
        if (keys.All(key => string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(key))))
            // ENVIRONMENT rather than ASPNETCORE_ENVIRONMENT: the latter set to "Testing" also
            // switches HandleError to verbose responses, which some tests assert against.
            Environment.SetEnvironmentVariable("ENVIRONMENT", "test");
    }
}
