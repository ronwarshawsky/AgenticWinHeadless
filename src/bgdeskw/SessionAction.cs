using System.Diagnostics;
using System.Text.Json.Nodes;

namespace BgDesk;

// Runs outside the viewer so the lifecycle mutex remains held while the old
// host exits and, for restart, the replacement host and agent become ready.
static class SessionAction
{
    public static int Run(string[] args)
    {
        try { Execute(args); return 0; }
        catch (Exception ex) { MessageBox.Show(ex.Message, "BgDesk session action failed", MessageBoxButtons.OK, MessageBoxIcon.Warning); return 1; }
    }

    static JsonObject Check(JsonObject result)
    {
        if ((bool?)result["ok"] != true) throw new InvalidOperationException((string?)result["error"] ?? "The background agent rejected the request.");
        return result;
    }

    static void Execute(string[] args)
    {
        if (args.Length != 4 || args[1] is not ("restart" or "shutdown") || !int.TryParse(args[2], out var hostId) || !long.TryParse(args[3], out var hostStart))
            throw new ArgumentException("Invalid session action.");
        using var host = Process.GetProcessById(hostId);
        using var self = Process.GetCurrentProcess();
        if (host.HasExited || host.SessionId != self.SessionId || host.StartTime.ToUniversalTime().Ticks != hostStart || (int?)Common.ReadState()?["pid"] != hostId)
            throw new InvalidOperationException("The background host changed; the session was not restarted.");
        _ = host.Handle;

        using var gate = new Mutex(false, @"Local\bgdesk-desktop-lifecycle");
        var acquired = false;
        try
        {
            try { acquired = gate.WaitOne(TimeSpan.FromSeconds(30)); } catch (AbandonedMutexException) { acquired = true; }
            if (!acquired) throw new TimeoutException("An agent is still starting a work area. Try again when it is idle.");
            using var client = new AgentClient();
            var ping = Check(client.Call(new JsonObject { ["op"] = "ping" }, 3000, retryOnDisconnect: false));
            var session = (int?)ping["session"] ?? throw new InvalidOperationException("The background session could not be identified.");
            var agentId = (int?)ping["agentPid"] ?? throw new InvalidOperationException("The background agent could not be identified.");
            if (!Common.WTSGetChildSessionId(out var child) || child == uint.MaxValue || session != (int)child || session == self.SessionId)
                throw new InvalidOperationException("The background session could not be verified; nothing was stopped.");
            using var agent = Process.GetProcessById(agentId);
            if (agent.HasExited || agent.SessionId != session) throw new InvalidOperationException("The background agent changed; nothing was stopped.");
            _ = agent.Handle;
            Check(client.Call(new JsonObject { ["op"] = "layout.pause" }, 3000, retryOnDisconnect: false));
            var layers = Check(client.Call(new JsonObject { ["op"] = "workplace.layers" }, 3000, retryOnDisconnect: false));
            var pending = Check(client.Call(new JsonObject { ["op"] = "workplace.reconnect-pending" }, 3000, retryOnDisconnect: false));
            var all = (bool?)pending["all"] == true;
            var keys = new HashSet<string>(StringComparer.Ordinal);
            if (layers["layers"] is JsonArray live)
                foreach (var item in live) if ((string?)item?["key"] is { Length: > 0 } key) keys.Add(key);
            if (pending["keys"] is JsonArray waiting)
                foreach (var item in waiting) if ((string?)item is { Length: > 0 } key) keys.Add(key);
            if (RestartNotice.Read() is { } prior)
            {
                if (JsonNode.Parse(prior.Keys) is JsonArray old)
                    foreach (var item in old) if ((string?)item is { Length: > 0 } key) { if (key == "*") all = true; else keys.Add(key); }
            }
            if (keys.Count > 256) throw new InvalidOperationException("Too many work areas need reconnection; no session action was performed.");
            var notices = new JsonArray((all ? new[] { "*" } : keys.ToArray()).Select(key => (JsonNode?)JsonValue.Create(key)).ToArray());
            RestartNotice.Write(notices);
            Check(client.Call(new JsonObject { ["op"] = "logoff" }, 3000, retryOnDisconnect: false));
            if (!agent.WaitForExit(45000)) throw new TimeoutException("The background Windows session did not log off. Its applications may be blocking shutdown.");
            if (!host.WaitForExit(30000)) throw new TimeoutException("The old BgDesk viewer did not close after logoff.");
            WaitForSessionEnd(session);
            if (args[1] == "shutdown") return;

            var settings = DisplaySettings.Read();
            var previousWidth = (int?)ping["width"] ?? settings.Active.Width;
            var previousHeight = (int?)ping["height"] ?? settings.Active.Height;
            var targetWidth = settings.Pending?.Width ?? previousWidth;
            var targetHeight = settings.Pending?.Height ?? previousHeight;
            var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, WindowStyle = ProcessWindowStyle.Normal };
            foreach (var arg in new[] { "host", targetWidth.ToString(), targetHeight.ToString(), Guid.NewGuid().ToString("N"), "--show" }) start.ArgumentList.Add(arg);
            if (settings.Pending is not null) start.ArgumentList.Add("--apply-pending");
            using var replacement = Process.Start(start) ?? throw new IOException("Could not start the new BgDesk host.");
            var until = DateTime.UtcNow.AddSeconds(90);
            while (DateTime.UtcNow < until)
            {
                if (replacement.HasExited) throw new IOException("The new BgDesk host exited before becoming ready.");
                var state = Common.ReadState();
                if ((int?)state?["pid"] == replacement.Id && Common.WTSGetChildSessionId(out var current) && current != uint.MaxValue)
                {
                    try
                    {
                        using var probe = new AgentClient();
                        var answer = Check(probe.Call(new JsonObject { ["op"] = "ping" }, 500, retryOnDisconnect: false));
                        if ((int?)answer["session"] == (int)current && (int?)answer["width"] == targetWidth && (int?)answer["height"] == targetHeight) return;
                    }
                    catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException) { }
                }
                Thread.Sleep(300);
            }
            throw new TimeoutException("The new background session did not become ready. Check the BgDesk viewer before retrying.");
        }
        finally { if (acquired) gate.ReleaseMutex(); }
    }

    static void WaitForSessionEnd(int session)
    {
        var until = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < until)
        {
            if (!ChildSession.TryExists(session, out var exists)) throw new InvalidOperationException("Could not verify that the old Windows session ended.");
            if (!exists) return;
            Thread.Sleep(300);
        }
        throw new TimeoutException("Windows has not confirmed that the old background session ended; no new session was started.");
    }
}
