namespace Nitpick.Benchmark;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        if (args is [] or ["--help"] or ["-h"] or ["/?"])
        {
            Console.WriteLine(BenchmarkOptions.Help);
            return 0;
        }

        try
        {
            if (args is ["restore"])
            {
                Sandbox.RestoreLeftovers(Console.WriteLine);
                return 0;
            }

            return new Benchmark(BenchmarkOptions.Parse(args)).Run();
        }
        catch (ArgumentException exception)
        {
            Console.Error.WriteLine($"{exception.Message}{Environment.NewLine}Run with --help.");
            return 2;
        }
        // Everything is caught, because the PC is only put back as it was if the exception has a handler.
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
    }
}
