namespace WebInputWindowChecks;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--self-test"]) return SelfTest.Run();
        if (args is not ["--window", "A" or "B"])
        {
            Console.Error.WriteLine("WebInputWindowChecks --self-test | --window A | --window B");
            return 2;
        }

        if (!Application.SetHighDpiMode(HighDpiMode.PerMonitorV2))
        {
            Console.Error.WriteLine("需要 PerMonitorV2，未打开窗口。");
            return 1;
        }
        using var window = new CheckWindow(args[1]);
        Application.Run(window);
        return 0;
    }
}
