using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;

namespace BgDesk;

static class Program
{
    static int Main(string[] args)
    {
        // A successful read-only status is often polled; avoid initializing file logging for every poll.
        var loggingStarted = args.FirstOrDefault() != "status" || Diagnostics.DebugRequested();
        if (loggingStarted) Diagnostics.Start(args.FirstOrDefault() == "mcp" ? "mcp" : "cli");
        Console.OutputEncoding = new UTF8Encoding(false);
        Console.InputEncoding = new UTF8Encoding(false);
        try
        {
            if (args.Length > 0 && args[0] == BrowserBridge.Origin) return BrowserBridge.Run(args[0]);
            switch (args.FirstOrDefault())
            {
                case "console-read" when args.Length == 3:
                    return ConsoleRead.Run(args[1], args[2]);
                case "mcp":
                    Mcp.Run();
                    return 0;
                case "install-skill" when args.Length == 2:
                    Console.WriteLine(Skill.Install(args[1]));
                    return 0;
                case "install":
                case "uninstall":
                    return Install.Run(args.Skip(1).ToArray(), args[0] == "uninstall");
                case "enable":
                case "disable":
                    var on = args[0] == "enable";
                    if (!Common.WTSEnableChildSessions(on))
                        throw new InvalidOperationException($"WTSEnableChildSessions failed (error {Marshal.GetLastWin32Error()}); run from an elevated terminal");
                    Console.WriteLine(on ? "child sessions enabled" : "child sessions disabled");
                    return 0;
                case "status":
                    Console.WriteLine(Desktop.Status().ToJsonString());
                    return 0;
                case "diagnose":
                    return DiagnosticProbe.Run();
                case "up":
                    Desktop.EnsureUp(args.Length > 1 ? int.Parse(args[1]) : 0, args.Length > 2 ? int.Parse(args[2]) : 0);
                    Console.WriteLine("agent desktop ready");
                    return 0;
                case "workplace":
                    // The page that shows every agent's layer. `--print` only prints the link, which holds the token.
                    Desktop.EnsureUp();
                    var web = (int?)Common.ReadState()?["webPort"] ?? 0;
                    if (web == 0) throw new InvalidOperationException("the workplace is not available: the host could not open a port");
                    var url = Common.WebUrl(web);
                    if (args.Contains("--print")) { Console.WriteLine(url); return 0; }
                    // --app opens it as an app window of Chrome (or Edge): no tabs or address bar, like an installed app.
                    if (args.Contains("--app") && Browsers.AppWindow(url)) { Console.WriteLine($"opened http://127.0.0.1:{web}/ as an app window"); return 0; }
                    Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                    Console.WriteLine($"opened http://127.0.0.1:{web}/");
                    return 0;
                case "down":
                    Desktop.Down();
                    return 0;
                case "shot" when args.Length > 1:
                    var shotGate = DesktopLifecycle.Enter();
                    try
                    {
                        Desktop.EnsureUp();
                        using var c = new AgentClient();
                        var r = Check(c.Call(new JsonObject { ["op"] = "screenshot" }));
                        File.WriteAllBytes(args[1], Convert.FromBase64String((string)r["png"]!));
                        Console.WriteLine($"{r["width"]}x{r["height"]} -> {args[1]}");
                    }
                    finally { DesktopLifecycle.Leave(shotGate); }
                    return 0;
                case "call" when args.Length > 1:
                    var callGate = DesktopLifecycle.Enter();
                    try
                    {
                        using var c = new AgentClient();
                        var q = args.Length > 2 ? (JsonObject)JsonNode.Parse(args[2])! : new JsonObject();
                        q["op"] = args[1];
                        Console.WriteLine(c.Call(q).ToJsonString());
                    }
                    finally { DesktopLifecycle.Leave(callGate); }
                    return 0;
                default:
                    Console.Error.WriteLine("usage: agenticwinheadless mcp | install <agent> | uninstall <agent> | install-skill <codex|claude-code> | up [w h] | down | workplace [--print|--app] | status | diagnose | shot <file.png> | call <op> [json] | enable | disable");
                    Console.Error.WriteLine("agents: " + Install.Agents);
                    return 2;
            }
        }
        catch (Exception ex)
        {
            if (!loggingStarted) Diagnostics.Start("cli");
            Diagnostics.Failure("command.failed", ex);
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    public static JsonObject Check(JsonObject r) =>
        (bool)r["ok"]! ? r : throw new InvalidOperationException((string?)r["error"] ?? "agent error");
}

static class Browsers
{
    /// <summary>Opens the address as an application window of Chrome or Edge, when either is installed.</summary>
    public static bool AppWindow(string url)
    {
        foreach (var exe in new[] { "chrome.exe", "msedge.exe" })
        {
            foreach (var hive in new[] { Microsoft.Win32.Registry.CurrentUser, Microsoft.Win32.Registry.LocalMachine })
            {
                using var key = hive.OpenSubKey($@"Software\Microsoft\Windows\CurrentVersion\App Paths\{exe}");
                if (key?.GetValue(null) is string path && File.Exists(path.Trim('"')))
                {
                    Process.Start(new ProcessStartInfo(path.Trim('"'), $"--app=\"{url}\"") { UseShellExecute = false });
                    return true;
                }
            }
        }
        return false;
    }
}

static class Desktop
{
    /// <summary>Read the current state without starting or stopping a desktop or creating a layer.</summary>
    public static JsonObject Status()
    {
        var enabledKnown = Common.WTSIsChildSessionsEnabled(out var enabled);
        if (!enabledKnown) Diagnostics.Debug("status.child_enabled.failed", Marshal.GetLastWin32Error());
        var childKnown = Common.WTSGetChildSessionId(out var childSession);
        if (!childKnown) Diagnostics.Debug("status.child_session.failed", Marshal.GetLastWin32Error());
        var host = Common.ReadState();
        var hostAlive = Common.HostAlive(host);
        JsonObject? agent = null;
        string? agentError = null;
        try
        {
            using var pipe = new NamedPipeClientStream(".", Common.AgentPipe, PipeDirection.InOut, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
            pipe.Connect(300);
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
            using var reader = new StreamReader(pipe, new UTF8Encoding(false), leaveOpen: true);
            writer.WriteLine("{\"op\":\"ping\"}");
            var line = reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            agent = JsonNode.Parse(line ?? throw new IOException("The agent closed its connection."))?.AsObject()
                ?? throw new IOException("The agent returned an invalid status.");
            if ((bool?)agent["ok"] != true) throw new IOException((string?)agent["error"] ?? "The agent rejected its status request.");
            agent.Remove("ok");
        }
        catch (Exception error) when (error is IOException or TimeoutException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException)
        {
            agent = null;
            agentError = error.Message;
        }
        var reachable = agent is not null;
        var agentMatches = AgentSession.Matches(childKnown, childSession, agent);
        var ready = hostAlive && reachable && agentMatches && (string?)host?["state"] is "logged-in" or "connected";
        var detail = ready ? null
            : !enabledKnown ? "Windows child-session availability could not be determined."
            : !enabled ? "Windows child sessions are disabled."
            : !hostAlive ? "The background desktop host is not running."
            : !reachable ? "The background session agent is not reachable."
            : !childKnown || childSession == uint.MaxValue ? "The current child session could not be determined."
            : !agentMatches ? "The background agent does not match the current child session."
            : $"The background desktop host reports state '{(string?)host?["state"] ?? "unknown"}'.";
        return new JsonObject
        {
            ["childSessionsEnabled"] = enabledKnown ? enabled : null,
            ["childSessionId"] = childKnown && childSession != uint.MaxValue ? (long)childSession : null,
            ["hostAlive"] = hostAlive,
            ["host"] = host?.DeepClone(),
            ["agentReachable"] = reachable,
            ["agent"] = agent,
            ["agentError"] = agentError,
            ["ready"] = ready,
            ["detail"] = detail,
        };
    }

    public static void EnsureUp(int width = 0, int height = 0, int timeoutSec = 120)
    {
        var started = Stopwatch.GetTimestamp();
        string? previousAttempt = null;
        var starting = false;
        Diagnostics.Debug("desktop.gate.wait.start");
        try
        {
            var lifecycleGate = DesktopLifecycle.Enter();
            try { EnsureUpCore(width, height, timeoutSec, ref starting, ref previousAttempt); }
            finally { DesktopLifecycle.Leave(lifecycleGate); }
            if (starting) Diagnostics.Info("desktop.ensure.complete", (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        catch (Exception ex) { Diagnostics.Failure("desktop.ensure.failed", ex); throw; }
        finally { if (starting) Diagnostics.SetAttempt(previousAttempt); }
    }

    static void EnsureUpCore(int width, int height, int timeoutSec, ref bool starting, ref string? previousAttempt)
    {
        if (Ready()) return;
        previousAttempt = Diagnostics.SetAttempt(Guid.NewGuid().ToString("N"));
        starting = true;
        Diagnostics.Info("desktop.ensure.start");
        var childKnown = Common.WTSGetChildSessionId(out var childId);
        var childExists = !childKnown || childId != uint.MaxValue && (!ChildSession.TryExists((int)childId, out var present) || present);
        var display = DisplaySettings.Read();
        var previous = Common.ReadState();
        var startup = DisplaySettings.Startup(display, childExists, (int?)previous?["width"] ?? 0, (int?)previous?["height"] ?? 0, width, height);
        (width, height) = (startup.Width, startup.Height);

        if (!Common.WTSIsChildSessionsEnabled(out var enabled) || !enabled)
            throw new InvalidOperationException("Windows child sessions are not enabled. Run `agenticwinheadless enable` once from an elevated terminal.");

        // The agent can outlive its host (the session is then disconnected and has no display), so a reachable
        // agent is not enough. Starting the host again reconnects to the same session with its apps intact.
        if (!Common.HostAlive(Common.ReadState())) StartHost(width, height, startup.ApplyPending);

        var deadline = DateTime.UtcNow.AddSeconds(timeoutSec);
        DateTime? silentSince = null;
        var restarted = false;
        while (DateTime.UtcNow < deadline)
        {
            if (Ready()) return;
            var st = Common.ReadState();
            if ((string?)st?["state"] is "error" or "disconnected")
                throw new InvalidOperationException("agent desktop failed to start: " + (string?)st!["detail"]);
            // The user is typing the password; that time does not count.
            if ((string?)st?["state"] == "credentials") deadline = DateTime.UtcNow.AddSeconds(timeoutSec);
            // A session that is logged on but whose agent never answers cannot be used by anyone: its agent did not
            // start. Log it off and start once more.
            if ((string?)st?["state"] == "logged-in" && Common.HostAlive(st) && !AgentClient.Reachable(200))
            {
                silentSince ??= DateTime.UtcNow;
                if (!restarted && DateTime.UtcNow - silentSince > TimeSpan.FromSeconds(45))
                {
                    restarted = true;
                    throw new InvalidOperationException("Evaluation stopped: agent did not connect; existing session and host were preserved.");
                }
            }
            else silentSince = null;
            Thread.Sleep(500);
        }
        throw new TimeoutException($"agent desktop not ready after {timeoutSec}s (host state: {(string?)Common.ReadState()?["state"] ?? "none"})");
    }

    static void StartHost(int width, int height, bool applyPending = false)
    {
        Diagnostics.Info("host.start.requested");
        // Reconnect through the host; WTS may deny queries for a child still at sign-in.
        // Reconnection does not log off the session or close its applications.
        var exe = Path.Combine(AppContext.BaseDirectory, "bgdeskw.exe");
        // Do not start a host if its predecessor's state cannot be removed: the
        // caller would read that stale failure and abandon the newly started host.
        File.Delete(Common.StatePath);
        // Started through a short-lived cmd so the host is not our child: a client that kills its MCP
        // server's process tree must not take the desktop down. Shell-execute keeps it from inheriting
        // our stdio handles, which an MCP client would otherwise wait on.
        using var launcher = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c start \"\" \"{exe}\" host {width} {height} {Diagnostics.CurrentAttempt}{(applyPending ? " --apply-pending" : "")}")
        {
            UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden,
        })!;
        launcher.WaitForExit(10000);
        Diagnostics.Debug("host.launcher.exited", launcher.HasExited ? 1 : 0);
    }

    static bool Ready()
    {
        return (bool?)Status()["ready"] == true;
    }

    public static void Down()
    {
        if (AgentClient.Reachable())
        {
            using var c = new AgentClient();
            c.Call(new JsonObject { ["op"] = "logoff" });
            // Logging off takes a few seconds. Return only when it is over, so that a start right after
            // this does not mistake the session that is going away for one that is ready.
            var until = DateTime.UtcNow.AddSeconds(20);
            while (DateTime.UtcNow < until && (AgentClient.Reachable(200) || Common.HostAlive(Common.ReadState()))) Thread.Sleep(300);
            return;
        }
        // The agent is gone but its session may still be there with apps running in it.
        else if (Common.WTSGetChildSessionId(out var id) && id != uint.MaxValue)
            throw new InvalidOperationException("Agent unavailable; existing child session was preserved.");
    }
}
