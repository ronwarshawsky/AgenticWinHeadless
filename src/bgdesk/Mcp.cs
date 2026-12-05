using System.Text.Json.Nodes;

namespace BgDesk;

/// <summary>Minimal MCP stdio server (newline-delimited JSON-RPC) exposing the agent desktop.</summary>
static class Mcp
{
    static readonly AgentClient Client = new();
    static readonly string LayerKey = "agent-" + Guid.NewGuid().ToString("N")[..8];
    static readonly Dictionary<int, System.Diagnostics.Process> WindowSources = [];

    static JsonObject Tool(string name, string description, JsonObject? props = null, params string[] required) => new()
    {
        ["name"] = name,
        ["description"] = description,
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = props ?? new JsonObject(),
            ["required"] = new JsonArray(required.Select(r => (JsonNode)r).ToArray()),
        },
    };

    static JsonObject P(string type, string description) => new() { ["type"] = type, ["description"] = description };

    static JsonObject Xy() => new()
    {
        ["x"] = P("integer", "X in screenshot pixels"),
        ["y"] = P("integer", "Y in screenshot pixels"),
    };

    static string? ClientName;

    static JsonObject With(this JsonObject o, string key, JsonObject value) { o[key] = value; return o; }

    static JsonObject Input() => P("string", "auto (default) or real. Actions are done without waiting for other agents where that is safe; real forces real input, for an app that ignored one.");

    static JsonArray Tools() =>
    [
        Tool("get_skill", "Read the bundled AgenticWinHeadless skill without starting the background desktop."),
        Tool("install_bgdesk_skill", "Install the bundled skill for the selected agent; an existing different skill is preserved.",
            new JsonObject { ["agent"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("codex", "claude-code"), ["description"] = "Agent whose user-level skill directory should receive this skill." } }, "agent"),
        Tool("desktop_status", "Report the current background session and host status without starting a session or creating an agent layer."),
        Tool("screenshot", "Capture your layer: your own 1440x900 area of a background Windows desktop that the user does not see and that no other agent shares. Start programs in it with launch. Coordinates for every other tool are pixels of this image."),
        Tool("click", "Click in your layer.",
            Xy().With("button", P("string", "left (default), right or middle"))
                .With("count", P("integer", "1 = single (default), 2 = double, 3 = triple"))
                .With("modifiers", P("string", "Keys held during the click, e.g. ctrl or ctrl+shift"))
                .With("input", Input()), "x", "y"),
        Tool("mouse_move", "Move the pointer (hover).", Xy().With("input", Input()), "x", "y"),
        Tool("drag", "Press at the first point, move through each waypoint and release at the last. Works between different application windows (drag and drop).",
            new JsonObject
            {
                ["path"] = new JsonObject
                {
                    ["type"] = "array",
                    ["description"] = "Two or more [x, y] points",
                    ["items"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "integer" } },
                },
                ["button"] = P("string", "left (default), right or middle"),
                ["modifiers"] = P("string", "Keys held during the drag, e.g. ctrl"),
            }, "path"),
        Tool("scroll", "Scroll the wheel at a position.",
            Xy().With("direction", P("string", "up, down (default), left or right")).With("amount", P("integer", "Wheel notches, default 3")).With("input", Input()), "x", "y"),
        Tool("key", "Press key chords, space separated, e.g. \"ctrl+s\", \"enter\", \"win+r\". Shortcuts that act on the whole screen (Alt+Tab, Win+D and other Win combinations) are refused, since other agents share it.",
            new JsonObject { ["keys"] = P("string", "Chords such as ctrl+a ctrl+c"), ["input"] = Input() }, "keys"),
        Tool("type", "Type text into the focused control.", new JsonObject { ["text"] = P("string", "Text to type"), ["input"] = Input() }, "text"),
        Tool("launch", "Start a program, document, folder or URL in your layer; its windows open there. Chromium browsers and Electron apps get a profile of their own per layer, so they start without the user's logins. When a program only passes its work to a copy already running, the result says so.",
            new JsonObject { ["command"] = P("string", "Executable, file path or URL"), ["args"] = P("string", "Command-line arguments"), ["cwd"] = P("string", "Working directory") }, "command"),
        Tool("list_windows", "List the visible windows in your layer with their rectangles."),
        Tool("list_handoff_windows", "List visible windows in the current desktop session and connected browser tabs eligible for handoff."),
        Tool("open_console_view", "Open a read-only live view of one existing process's visible console buffer.",
            new JsonObject { ["pid"] = P("integer", "Process ID attached to the console") }, "pid"),
        Tool("open_window_view", "Open an interactive background view of an explicitly selected window or browser tab. The application stays in its original session.",
            new JsonObject { ["pid"] = P("integer", "Window owner process ID"), ["hwnd"] = P("integer", "Top-level Windows window handle"),
                ["browser_host_pid"] = P("integer", "AgenticWinHeadless browser bridge process ID"), ["tab_id"] = P("integer", "Exact browser tab ID"),
                ["window_id"] = P("integer", "Exact browser window ID"), ["url"] = P("string", "Exact current browser tab URL") }, "pid", "hwnd"),
        Tool("close_window_view", "Close one background window view and return control without closing the source app or other layer windows.",
            new JsonObject { ["viewer_pid"] = P("integer", "Viewer PID returned by open_window_view") }, "viewer_pid"),
        Tool("clipboard_read", "Read text from your layer's clipboard (separate from the user's clipboard and from other agents')."),
        Tool("clipboard_write", "Put text on your layer's clipboard.", new JsonObject { ["text"] = P("string", "Text") }, "text"),
        Tool("ask_user", "Ask the user for help when you cannot go on without them: a login, a captcha, a payment, or a decision that is theirs. The user sees your message in the agent workplace, can take over your screen, and hands it back. The call waits for that (up to wait_seconds), then tells you what happened. Take a screenshot afterwards: the screen will have changed.",
            new JsonObject { ["message"] = P("string", "What you need, in a sentence or two"), ["wait_seconds"] = P("integer", "How long to wait for the user, default 300") }, "message"),
        Tool("desktop_stop", "Close your layer and everything running on it."),
    ];

    public static void Run()
    {
        using var idleAware = DesktopLifecycle.RegisterClient();
        var stdout = Console.Out;
        while (Console.In.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            JsonObject msg;
            try { msg = (JsonObject)JsonNode.Parse(line)!; } catch { continue; }
            var id = msg["id"]?.DeepClone();
            if (id is null) continue; // notification

            var res = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id };
            switch ((string?)msg["method"])
            {
                case "initialize":
                    ClientName = (string?)msg["params"]?["clientInfo"]?["name"];
                    res["result"] = new JsonObject
                    {
                        ["protocolVersion"] = (string?)msg["params"]?["protocolVersion"] ?? "2025-06-18",
                        ["capabilities"] = new JsonObject { ["tools"] = new JsonObject(), ["resources"] = new JsonObject() },
                        ["serverInfo"] = new JsonObject { ["name"] = "bgdesk", ["version"] = "2.0.0" },
                        ["instructions"] = "Use get_skill or resource skill://bgdesk/SKILL.md for background desktop guidance. Install the skill only when requested.",
                    };
                    break;
                case "ping":
                    res["result"] = new JsonObject();
                    break;
                case "tools/list":
                    res["result"] = new JsonObject { ["tools"] = Tools() };
                    break;
                case "resources/list":
                    res["result"] = new JsonObject { ["resources"] = new JsonArray(new JsonObject
                    {
                        ["uri"] = Skill.Uri, ["name"] = "BgDesk skill", ["description"] = Skill.Description, ["mimeType"] = "text/markdown"
                    }) };
                    break;
                case "resources/read":
                    if ((string?)msg["params"]?["uri"] != Skill.Uri)
                        res["error"] = new JsonObject { ["code"] = -32602, ["message"] = "Unknown resource URI" };
                    else
                        res["result"] = new JsonObject { ["contents"] = new JsonArray(new JsonObject
                        {
                            ["uri"] = Skill.Uri, ["mimeType"] = "text/markdown", ["text"] = Skill.Text()
                        }) };
                    break;
                case "tools/call":
                    res["result"] = CallTool((string)msg["params"]!["name"]!, msg["params"]!["arguments"] as JsonObject ?? new JsonObject());
                    break;
                default:
                    res["error"] = new JsonObject { ["code"] = -32601, ["message"] = "method not found" };
                    break;
            }
            stdout.WriteLine(res.ToJsonString());
            stdout.Flush();
        }
    }

    static JsonObject Text(string text, bool error = false) => new()
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
        ["isError"] = error,
    };

    static JsonObject CallTool(string name, JsonObject args)
    {
        // Log only a fixed allowlist of lifecycle operations, never request data or input actions.
        var tracked = name switch
        {
            "launch" => "tool.launch", "open_window_view" => "tool.open_window_view",
            "close_window_view" => "tool.close_window_view", "open_console_view" => "tool.open_console_view",
            "desktop_stop" => "tool.stop", _ => null,
        };
        var started = tracked is null ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();
        var previousAttempt = tracked is null ? null : Diagnostics.SetAttempt(Guid.NewGuid().ToString("N"));
        if (tracked is not null) Diagnostics.Info(tracked + ".start");
        System.Diagnostics.Process? windowSource = null;
        var windowOpened = false;
        var areaReserved = false;
        try
        {
            if (name == "get_skill") return Text(Skill.Text());
            if (name == "install_bgdesk_skill") return Text(Skill.Install((string?)args["agent"] ?? throw new ArgumentException("agent is required")));
            if (name == "desktop_status") return Text(Desktop.Status().ToJsonString());
            if (name == "list_handoff_windows") return Text(HandoffDiscovery.List().ToJsonString());
            if (name == "close_window_view" && !WindowSources.ContainsKey((int?)args["viewer_pid"] ?? 0))
                throw new InvalidOperationException("Window view is not owned by this client or has already closed");
            Desktop.EnsureUp();
            var q = (JsonObject)args.DeepClone();
            q["op"] = name switch { "list_windows" => "windows", "desktop_stop" => "release", _ => name };
            if (name == "open_console_view")
            {
                var pid = (int?)q["pid"] ?? throw new ArgumentException("pid is required");
                if (pid <= 0) throw new ArgumentException("pid must be positive");
                using var target = System.Diagnostics.Process.GetProcessById(pid);
                if (target.HasExited) throw new InvalidOperationException("The selected process exited");
                q["start_time"] = target.StartTime.ToUniversalTime().Ticks;
            }
            if (name is "open_window_view" or "close_window_view")
            {
                var reservation = Client.Call(new JsonObject { ["op"] = "area.begin", ["layer"] = LayerKey }, retryOnDisconnect: false);
                if ((bool?)reservation["ok"] == true)
                {
                    if (reservation["held"] is not null) return Text((string)reservation["notice"]!);
                    areaReserved = true;
                }
                else if (!((string?)reservation["error"] ?? "").Contains("unknown op", StringComparison.OrdinalIgnoreCase))
                    Program.Check(reservation);
            }
            if (name == "open_window_view")
            {
                var pid = (int?)q["pid"] ?? throw new ArgumentException("pid is required");
                var hwnd = (long?)q["hwnd"] ?? throw new ArgumentException("hwnd is required");
                if (pid <= 0 || hwnd <= 0) throw new ArgumentException("Invalid window identity");
                using var target = System.Diagnostics.Process.GetProcessById(pid);
                using var self = System.Diagnostics.Process.GetCurrentProcess();
                if (target.HasExited || target.SessionId != self.SessionId) throw new InvalidOperationException("Window must be in the BgDesk host session");
                var browser = target.ProcessName.Equals("chrome", StringComparison.OrdinalIgnoreCase) || target.ProcessName.Equals("msedge", StringComparison.OrdinalIgnoreCase);
                if (browser && ((int?)q["browser_host_pid"] is null || (long?)q["tab_id"] is null ||
                    (long?)q["window_id"] is null || (string?)q["url"] is null))
                    throw new ArgumentException("Browser handoff requires an active AgenticWinHeadless extension and exact tab identity from list_handoff_windows");
                var start = target.StartTime.ToUniversalTime().Ticks;
                var source = "bgdesk-window-source-" + Guid.NewGuid().ToString("N");
                windowSource = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "bgdeskw.exe"))
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = browser,
                    ArgumentList = { browser ? "window-source-browser" : "window-source", pid.ToString(), start.ToString(), hwnd.ToString(), source },
                }) ?? throw new IOException("Could not start window helper");
                if (browser)
                {
                    windowSource.StandardInput.WriteLine(new JsonObject { ["host_pid"] = (int?)q["browser_host_pid"],
                        ["tab_id"] = (long?)q["tab_id"], ["window_id"] = (long?)q["window_id"], ["url"] = (string?)q["url"] }.ToJsonString());
                    windowSource.StandardInput.Close();
                }
                q["source"] = source;
                q["source_pid"] = windowSource.Id;
                q["source_start"] = windowSource.StartTime.ToUniversalTime().Ticks;
            }
            // Each MCP server process is one agent and works on its own layer, which the agent side
            // creates on first use and removes when this connection ends.
            q["layer"] = LayerKey;
            q["owner"] = name != "desktop_stop";
            // The workplace page names each layer after the program that is using it.
            if (!string.IsNullOrWhiteSpace(ClientName)) q["agent"] = ClientName;
            // Reserve a layer while the lifecycle gate is held; then independent layers can run concurrently.
            var lifecycleGate = DesktopLifecycle.Enter();
            try
            {
                Desktop.EnsureUp();
                if (name != "desktop_stop")
                    Program.Check(Client.Call(new JsonObject { ["op"] = "windows", ["layer"] = LayerKey, ["owner"] = true }, retryOnDisconnect: !areaReserved));
                else
                {
                    var stopped = Program.Check(Client.Call(q, retryOnDisconnect: false));
                    if (stopped["held"] is not null) return Text((string)stopped["notice"]!);
                    foreach (var helper in WindowSources.Values) helper.Dispose();
                    WindowSources.Clear();
                    return Text("layer closed");
                }
            }
            finally { DesktopLifecycle.Leave(lifecycleGate); }
            var response = Client.Call(q, retryOnDisconnect: !areaReserved);
            if (name == "open_console_view" && response["attach_error"] is not null)
            {
                var pid = (int)q["pid"]!;
                using var target = System.Diagnostics.Process.GetProcessById(pid);
                using var self = System.Diagnostics.Process.GetCurrentProcess();
                if (target.HasExited || target.StartTime.ToUniversalTime().Ticks != (long)q["start_time"]!)
                    throw new InvalidOperationException("The selected process exited or its identity changed");
                if (target.SessionId != self.SessionId)
                    throw new InvalidOperationException($"Direct attachment failed (Windows error {response["attach_error"]}) and the selected process is outside the BgDesk host session");
                var relay = ConsoleRelay.Start(pid, (long)q["start_time"]!);
                try
                {
                    q["relay"] = relay.Name;
                    response = Client.Call(q);
                    Program.Check(response);
                }
                catch { relay.Dispose(); throw; }
            }
            var r = Program.Check(response);
            // A held operation was not executed. In particular, do not dispose or kill a
            // window source when a close request was held by the user or a reset.
            if (r["held"] is not null) return Text((string)r["notice"]!);
            if (name == "close_window_view")
            {
                var viewerPid = (int)args["viewer_pid"]!;
                using var helper = WindowSources[viewerPid];
                WindowSources.Remove(viewerPid);
                if (!helper.WaitForExit(10000))
                {
                    try { helper.Kill(); helper.WaitForExit(5000); } catch (InvalidOperationException) { }
                    throw new TimeoutException("Window view closed, but restoration timed out; the recovery helper was asked to restore it");
                }
                if (helper.ExitCode != 0) throw new IOException("Window view closed, but the source helper reported a restoration error");
                if (areaReserved)
                    Program.Check(Client.Call(new JsonObject { ["op"] = "area.view-confirmed", ["layer"] = LayerKey, ["viewer_pid"] = viewerPid }, retryOnDisconnect: false));
            }
            if (name == "desktop_stop") return Text("layer closed");
            if (name == "ask_user") return Text((string)r["note"]!);

            switch (name)
            {
                case "screenshot":
                    return new JsonObject
                    {
                        ["content"] = new JsonArray(
                            new JsonObject { ["type"] = "image", ["data"] = (string)r["png"]!, ["mimeType"] = "image/png" },
                            new JsonObject { ["type"] = "text", ["text"] = ((string?)r["notice"] is { } screenshotNotice ? screenshotNotice + " " : "") + $"{r["width"]}x{r["height"]}, pointer at {r["cursor"]!.ToJsonString()}" }),
                        ["isError"] = false,
                    };
                case "list_windows":
                    return Text(r["windows"]!.ToJsonString());
                case "clipboard_read":
                    return Text((string)r["text"]!);
                case "launch":
                    return Text((string?)r["note"] ?? $"started (pid {r["pid"]})", r["note"] is not null);
                case "open_console_view":
                    if ((int?)r["pid"] is null) throw new IOException("Console viewer did not report its process ID");
                    return Text($"Opened read-only console view (viewer pid {r["pid"]}, transport {(string?)r["transport"] ?? "unknown"}).");
                case "open_window_view":
                    if ((int?)r["pid"] is null) throw new IOException("Window viewer did not report its process ID");
                    if (windowSource is null) throw new IOException("Window source did not start");
                    _ = windowSource.Handle; // Keep a stable handle so a fast exit still has a readable exit code.
                    WindowSources[(int)r["pid"]!] = windowSource;
                    windowOpened = true;
                    return Text($"Opened window view (viewer pid {r["pid"]}); input is posted and application effects require verification.");
                case "close_window_view":
                    return Text("Window view closed and handoff released.");
                default:
                    // An action done without taking the front may be ignored by an app; say when nothing showed.
                    var text = r["changed"] is { } c && !(bool)c
                        ? "ok, but nothing visibly changed. Take a screenshot; if the app ignored it, repeat with input=real."
                        : "ok";
                    return Text(r["notice"] is { } notice ? $"{text}. {(string)notice!}" : text);
            }
        }
        catch (Exception ex)
        {
            if (tracked is not null) Diagnostics.Failure(tracked + ".failed", ex);
            return Text(ex.Message, true);
        }
        finally
        {
            if (tracked is not null)
            {
                Diagnostics.Info(tracked + ".end", (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                Diagnostics.SetAttempt(previousAttempt);
            }
            if (windowSource is not null)
            {
                if (!windowOpened) { try { if (!windowSource.HasExited) windowSource.Kill(); } catch (InvalidOperationException) { } }
                if (!windowOpened) windowSource.Dispose();
            }
            if (areaReserved)
                try { Client.Call(new JsonObject { ["op"] = "area.end", ["layer"] = LayerKey }, retryOnDisconnect: false); } catch { }
        }
    }
}
