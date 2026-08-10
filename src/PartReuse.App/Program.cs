namespace PartReuse.App;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length == 3 &&
            string.Equals(args[0], ExtractionWorkerProtocol.WorkerArgument, StringComparison.Ordinal))
            return ExtractionWorkerHost.RunAsync(args[1], args[2]).GetAwaiter().GetResult();

        var application = new App();
        application.InitializeComponent();
        return application.Run();
    }
}
