using backend.main.application.bootstrap;

using FluentAssertions;

namespace backend.tests.Unit.Application.Bootstrap;

public class ContainerExitOnUnhandledExceptionTests
{
    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(4242, false)]
    public void ShouldRegister_OnlyWhenRunningAsPidOne(int processId, bool expected)
    {
        ContainerExitOnUnhandledException.ShouldRegister(processId).Should().Be(expected);
    }

    [Fact]
    public void Handle_ShouldReportTheExceptionAndExitWithAFailureCode()
    {
        using var error = new StringWriter();
        int? exitCode = null;

        ContainerExitOnUnhandledException.Handle(
            new InvalidOperationException("Missing required environment variables: JWT_SECRET_ACCESS"),
            error,
            code => exitCode = code);

        error.ToString().Should().Contain("Unhandled exception.")
            .And.Contain("Missing required environment variables: JWT_SECRET_ACCESS");
        exitCode.Should().Be(ContainerExitOnUnhandledException.ExitCode).And.NotBe(0);
    }
}
