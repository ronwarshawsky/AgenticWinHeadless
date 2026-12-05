using System.Runtime.InteropServices;

namespace BgDesk;

static class Program
{
    [DllImport("user32.dll")]
    static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    [STAThread]
    static int Main(string[] args)
    {
        if (args.FirstOrDefault() is "host" or "agent")
            Diagnostics.Start(args[0], args[0] == "host" && args.Length > 3 && Guid.TryParseExact(args[3], "N", out _) ? args[3] : null);
        // Per-monitor v2, so agent coordinates are physical pixels of the virtual desktop.
        SetProcessDpiAwarenessContext(new IntPtr(-4));

        switch (args.FirstOrDefault())
        {
            case "session-action":
                return SessionAction.Run(args);
            case "window-source" when args.Length == 5:
                return WindowSource.Run(args[1], args[2], args[3], args[4]);
            case "window-source-browser" when args.Length == 5:
                return WindowSource.Run(args[1], args[2], args[3], args[4], browser: true);
            case "browser-lease-watch" when args.Length == 1:
                return BrowserWindowLease.Watch();
            case "window-handoff-watch" when args.Length == 1:
                return WindowHandoff.Watch();
            case "window-view" when args.Length == 4:
                return WindowView.Run(args[1], args[2], args[3]);
            case "console-view" when args.Length == 4:
                return ConsoleView.Run(args[1], args[2], args[3], null);
            case "console-view" when args.Length == 5:
                return ConsoleView.Run(args[1], args[2], args[3], args[4]);
            case "host":
                var width = args.Length > 1 ? int.Parse(args[1]) : 1440;
                var height = args.Length > 2 ? int.Parse(args[2]) : 900;
                using (var single = new Mutex(true, @"Local\bgdesk-host", out var first))
                {
                    if (!first) return 0;
                    Application.EnableVisualStyles();
                    Application.Run(new HostForm(width, height, args.Contains("--apply-pending"), args.Contains("--show")));
                }
                return 0;
            case "agent":
                return Agent.Run();
            default:
                return 2;
        }
    }
}
