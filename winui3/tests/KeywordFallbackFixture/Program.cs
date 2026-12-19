using System;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        // Test-only window: no real task, no scripts, no network, no configuration changes.
        if (args.Length != 2) return;
        var mode = args[0];
        var countFile = args[1];
        var window = new Window { Title = "Yomori UIA isolated fixture", Width = 430, Height = 260,
            WindowStartupLocation = WindowStartupLocation.CenterScreen, Topmost = true };
        var board = new GroupBox { Header = "测试任务", Margin = new Thickness(20) };
        AutomationProperties.SetAutomationId(board, "fixture.task");
        window.Content = board;
        var panel = new StackPanel();
        board.Content = panel;
        var idle = new TextBlock { Text = "已就绪", FontSize = 20 };
        var running = new TextBlock { Text = "任务运行中", FontSize = 20, Visibility = Visibility.Collapsed };
        var start = new Button { Content = "执行任务", Margin = new Thickness(0, 12, 0, 4) };
        AutomationProperties.SetAutomationId(start, "fixture.start");
        AutomationProperties.SetAutomationId(idle, "fixture.idle");
        AutomationProperties.SetAutomationId(running, "fixture.running");
        panel.Children.Add(idle);
        panel.Children.Add(running);
        panel.Children.Add(start);
        int invocations = 0;
        void Running()
        {
            idle.Visibility = Visibility.Collapsed;
            running.Visibility = Visibility.Visible;
        }
        start.Click += (_, _) =>
        {
            File.WriteAllText(countFile, (++invocations).ToString());
            if (mode != "timeout") Running();
        };
        if (mode == "running") Running();
        if (mode == "disabled") start.IsEnabled = false;
        if (mode == "duplicate")
        {
            var other = new Button { Content = "执行任务", Margin = new Thickness(0, 4, 0, 4) };
            AutomationProperties.SetAutomationId(other, "fixture.start");
            panel.Children.Add(other);
        }
        window.Loaded += (_, _) => window.Activate();
        new Application().Run(window);
    }
}
