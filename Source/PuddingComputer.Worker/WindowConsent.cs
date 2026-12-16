using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using PuddingComputer.Connection;
using PuddingComputer.Windows;

namespace PuddingComputer.Worker;

/// <summary>Owned by this short-lived worker. UIA and capture remain on the MTA thread.</summary>
internal static class WindowConsent
{
    internal const string Timeout = "window_access_timeout: 窗口授权已超时。请等待用户准备好后再发起新请求，不要自动重试。";
    internal const string Denied = "window_access_denied";
    internal static string? Decision(bool allowed, TimeSpan elapsed) =>
        elapsed >= TimeSpan.FromSeconds(WindowProtocol.ConsentSeconds) ? Timeout : allowed ? null : Denied;

    internal static string? Request(string app, int pid, string title, string capabilities, CancellationToken ct)
    {
        string? result = "window_prompt_unavailable";
        var ui = new Thread(() =>
        {
            try { result = Show(app, pid, title, capabilities, ct); }
            catch (Exception e) when (e is not OutOfMemoryException) { result = "window_prompt_unavailable"; }
        }) { IsBackground = true };
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        ui.Join();
        ct.ThrowIfCancellationRequested();
        return result;
    }

    private static string? Show(string app, int pid, string title, string capabilities, CancellationToken ct)
    {
        var panel = new StackPanel { Margin = new Thickness(24, 20, 24, 20) };
        var dialog = new Window
        {
            Title = "PuddingStudio · 确认窗口访问", Topmost = true, ShowInTaskbar = true,
            WindowStartupLocation = WindowStartupLocation.CenterScreen, ResizeMode = ResizeMode.NoResize,
            Width = 460, SizeToContent = SizeToContent.Height, Content = panel,
            Background = SystemColors.WindowBrush, Foreground = SystemColors.WindowTextBrush,
            FontSize = 14
        };
        TextBlock Line(string text, int size = 14)
        {
            var line = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = size,
                Margin = new Thickness(0, 0, 0, 10) };
            panel.Children.Add(line);
            return line;
        }
        Line("允许本轮助手访问这个窗口吗？", 19).FontWeight = FontWeights.SemiBold;
        Line($"{app}　进程 {pid}").FontWeight = FontWeights.Bold;
        Line($"「{title}」");
        Line($"允许{capabilities}。授权仅限此窗口，最长 3 分钟。");
        Line("允许后请暂时松开鼠标和键盘，以免与助手的操作冲突。");
        var time = Line($"还剩 {WindowProtocol.ConsentSeconds} 秒，超时将取消。", 13);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        panel.Children.Add(buttons);
        var deny = new Button { Content = "拒绝", IsCancel = true, IsDefault = true, MinWidth = 88, Height = 34 };
        var allow = new Button { Content = "本轮允许", MinWidth = 106, Height = 34, Margin = new Thickness(10, 0, 0, 0) };
        buttons.Children.Add(deny);
        buttons.Children.Add(allow);

        var clock = Stopwatch.StartNew();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        string? result = Denied;
        timer.Tick += (_, _) =>
        {
            var left = WindowProtocol.ConsentSeconds - (int)clock.Elapsed.TotalSeconds;
            if (left <= 0 || ct.IsCancellationRequested || InteractiveDesktop.BlockReason() is not null)
            {
                result = left <= 0 ? Timeout : "desktop_unavailable";
                dialog.Close();
                return;
            }
            time.Text = $"还剩 {left} 秒，超时将取消。";
        };
        deny.Click += (_, _) => dialog.DialogResult = false;
        allow.Click += (_, _) =>
        {
            result = Decision(true, clock.Elapsed);
            dialog.DialogResult = result is null;
        };
        dialog.ContentRendered += (_, _) => deny.Focus();
        timer.Start();
        try { dialog.ShowDialog(); }
        finally { timer.Stop(); }
        return result;
    }
}
