using backend.main.application.environment;

using FluentAssertions;

namespace backend.tests.Unit.Application.EnvironmentConfig;

public class AppEnvironmentNameTests
{
    [Fact]
    public void Resolve_ShouldDefaultToProduction_WhenNoVariableIsSet()
    {
        AppEnvironmentName.Resolve(_ => null).Should().Be("production");
        AppEnvironmentName.Resolve(_ => "  ").Should().Be("production");
    }

    [Fact]
    public void Resolve_ShouldPreferEnvironment_ThenAspNetCore_ThenDotNet()
    {
        var values = new Dictionary<string, string?>
        {
            ["ENVIRONMENT"] = null,
            ["ASPNETCORE_ENVIRONMENT"] = " Testing ",
            ["DOTNET_ENVIRONMENT"] = "Development"
        };

        AppEnvironmentName.Resolve(key => values.GetValueOrDefault(key)).Should().Be("testing");

        values["ENVIRONMENT"] = "Staging";
        AppEnvironmentName.Resolve(key => values.GetValueOrDefault(key)).Should().Be("staging");
    }

    [Theory]
    [InlineData("development", true)]
    [InlineData("dev", true)]
    [InlineData("test", true)]
    [InlineData("testing", true)]
    [InlineData("production", false)]
    [InlineData("staging", false)]
    public void IsNonProduction_ShouldOnlyAcceptDevelopmentAndTestNames(string name, bool expected)
    {
        AppEnvironmentName.IsNonProduction(name).Should().Be(expected);
    }
}
