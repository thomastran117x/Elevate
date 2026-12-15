namespace backend.main.application.bootstrap
{
    /// <summary>
    /// The API image runs <c>dotnet</c> as PID 1. The kernel drops signals that PID 1 has not
    /// installed a handler for, so the runtime's abort after an unhandled exception never lands
    /// and the process spins at full CPU instead of exiting. A startup that fails closed, such as
    /// invalid production configuration, then looks healthy to Docker and Kubernetes. Exiting
    /// explicitly makes the failure a visible crash that the orchestrator restarts and reports.
    /// </summary>
    public static class ContainerExitOnUnhandledException
    {
        public const int ExitCode = 1;

        public static void Register()
        {
            if (!ShouldRegister(Environment.ProcessId))
                return;

            AppDomain.CurrentDomain.UnhandledException += (_, args) =>
                Handle(args.ExceptionObject, Console.Error, Environment.Exit);
        }

        internal static bool ShouldRegister(int processId) => processId == 1;

        internal static void Handle(object exceptionObject, TextWriter error, Action<int> exit)
        {
            error.WriteLine($"Unhandled exception. {exceptionObject}");
            error.Flush();
            exit(ExitCode);
        }
    }
}
