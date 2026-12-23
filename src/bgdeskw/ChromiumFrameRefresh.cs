using System.Diagnostics;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Text;
using System.Text.Json.Nodes;

namespace BgDesk;

// A parked Chromium window can stop updating its Windows capture surface. Asking the
// selected tab for a screenshot makes Chromium render a fresh frame; the viewer still
// captures and interacts with the original complete native window.
internal sealed class ChromiumFrameRefresh : IDisposable
{
    readonly ClientWebSocket _socket = new();
    int _nextId;
    int _windowId;
    IntPtr _window;
    readonly HashSet<int> _initialWindows = [];
    string? _tabId, _tabSession, _pageSession, _screencastSession;
    string? _inputPageSession;

    internal static bool IsBrowser(Process process) => process.ProcessName.Equals("chrome", StringComparison.OrdinalIgnoreCase) ||
        process.ProcessName.Equals("msedge", StringComparison.OrdinalIgnoreCase);

    internal static ChromiumFrameRefresh? Open(Process process, IntPtr window)
    {
        var name = process.ProcessName;
        if (!name.Equals("chrome", StringComparison.OrdinalIgnoreCase) && !name.Equals("msedge", StringComparison.OrdinalIgnoreCase)) return null;
        var browser = name.Equals("chrome", StringComparison.OrdinalIgnoreCase) ? "Chrome" : "Edge";
        var inspect = browser == "Chrome" ? "chrome://inspect/#remote-debugging" : "edge://inspect";
        var profile = UserDataDirectory(process, browser);
        var activePort = Path.Combine(profile, "DevToolsActivePort");
        if (!File.Exists(activePort)) throw new InvalidOperationException($"Enable remote debugging in {inspect}, then retry this browser handoff.");
        var lines = File.ReadAllLines(activePort);
        const string prefix = "/devtools/browser/";
        if (lines.Length < 2 || !int.TryParse(lines[0], out var port) || port is < 1 or > 65535 ||
            !lines[1].StartsWith(prefix, StringComparison.Ordinal) || !Guid.TryParse(lines[1][prefix.Length..], out _) ||
            !ListenerBelongsTo(port, process.Id))
            throw new InvalidOperationException($"The {browser} debugging connection does not belong to the selected browser. Enable remote debugging in {inspect} and retry.");
        var refresh = new ChromiumFrameRefresh();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            refresh._socket.ConnectAsync(new Uri($"ws://127.0.0.1:{port}{lines[1]}"), timeout.Token).GetAwaiter().GetResult();
            refresh.FindInitialWindows(window, timeout.Token).GetAwaiter().GetResult();
            return refresh;
        }
        catch (Exception error)
        {
            refresh.Dispose();
            throw new InvalidOperationException($"Cannot connect to the selected {browser} window. Enable remote debugging in {inspect}, approve the browser's connection prompt, and retry. {error.Message}", error);
        }
    }

    async Task FindInitialWindows(IntPtr window, CancellationToken token)
    {
        _window = window;
        foreach (var node in await Tabs(token))
        {
            if (node is not JsonObject tab) continue;
            if ((bool?)tab["embedderData"]?["tabActive"] != true) continue;
            var result = await WindowForTab((string)tab["targetId"]!, token);
            if (result is null || result["bounds"] is not JsonObject b) continue;
            if (MatchesWindow(b)) _initialWindows.Add((int)result["windowId"]!);
        }
        if (_initialWindows.Count == 0) throw new InvalidOperationException("Cannot match the selected native window to a browser window.");
    }

    // The selected HWND may initially share its bounds with several browser windows.
    // After the handoff moves that HWND, correlate its new bounds with the same
    // browser window IDs observed before the move. Reject any remaining ambiguity.
    internal void SelectParkedWindow()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        SelectParkedWindowAsync(timeout.Token).GetAwaiter().GetResult();
    }

    async Task SelectParkedWindowAsync(CancellationToken token)
    {
        var end = DateTime.UtcNow.AddSeconds(3);
        do
        {
            var moved = new HashSet<int>();
            foreach (var node in await Tabs(token))
            {
                if (node is not JsonObject tab || (bool?)tab["embedderData"]?["tabActive"] != true) continue;
                var result = await WindowForTab((string)tab["targetId"]!, token);
                if ((int?)result?["windowId"] is not { } id || !_initialWindows.Contains(id) || result?["bounds"] is not JsonObject bounds) continue;
                if (MatchesWindow(bounds)) moved.Add(id);
            }
            if (moved.Count == 1) { _windowId = moved.Single(); return; }
            await Task.Delay(100, token);
        } while (DateTime.UtcNow < end);
        throw new InvalidOperationException("Cannot uniquely verify which browser window moved with the selected native window.");
    }

    static bool Close(int? actual, double expected) => actual is not null && Math.Abs(actual.Value - expected) <= 2;

    bool MatchesWindow(JsonObject b)
    {
        if (!GetWindowRect(_window, out var r)) return false;
        var dpi = GetDpiForWindow(_window);
        var scale = dpi > 0 ? 96.0 / dpi : 1.0;
        bool Match(double factor) => Close((int?)b["left"], r.Left * factor) && Close((int?)b["top"], r.Top * factor) &&
            Close((int?)b["width"], (r.Right - r.Left) * factor) && Close((int?)b["height"], (r.Bottom - r.Top) * factor);
        return Match(1) || Match(scale);
    }

    internal void Refresh()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try { RefreshAsync(timeout.Token).GetAwaiter().GetResult(); }
        catch (BrowserProtocolException)
        {
            // Navigation can replace the page target between discovery and capture.
            // Resolve the currently selected page once more rather than using a stale session.
            _pageSession = null;
            RefreshAsync(timeout.Token).GetAwaiter().GetResult();
        }
    }

    // Use only the already consented, uniquely correlated browser page. UIA
    // gives us a screen-space document rectangle, which must match the
    // renderer's CSS viewport before its coordinates are trusted.
    internal bool TryPageClick(Point screenPoint)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        return TryPageClickAsync(screenPoint, timeout.Token).GetAwaiter().GetResult();
    }

    async Task<bool> TryPageClickAsync(Point point, CancellationToken token)
    {
        await RefreshAsync(token);
        _inputPageSession = null;
        var page = _pageSession;
        if (page is null) return false;
        var metrics = await Command("Page.getLayoutMetrics", new(), page, token);
        if (metrics["cssVisualViewport"] is not JsonObject viewport ||
            (double?)viewport["clientWidth"] is not { } width ||
            (double?)viewport["clientHeight"] is not { } height || width <= 1 || height <= 1) return false;
        if (!GetWindowRect(_window, out var native)) return false;
        System.Windows.Rect? match = null;
        bool Valid(System.Windows.Rect rect)
        {
            if (rect.IsEmpty || rect.Width < 2 || rect.Height < 2 || !rect.Contains(point.X, point.Y) ||
                rect.Left < native.Left - 2 || rect.Top < native.Top - 2 ||
                rect.Right > native.Right + 2 || rect.Bottom > native.Bottom + 2) return false;
            var sx = rect.Width / width; var sy = rect.Height / height;
            return sx >= .3 && sx <= 6 && Math.Abs(sx - sy) <= .025 * Math.Max(sx, sy);
        }
        bool ambiguous = false;
        void Consider(System.Windows.Rect rect)
        {
            if (!Valid(rect)) return;
            if (match is not null && match.Value != rect) ambiguous = true;
            else match = rect;
        }
        try
        {
            var root = AutomationElement.FromHandle(_window);
            if (root is not null)
            {
                var documents = root.FindAll(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document));
                foreach (AutomationElement document in documents) Consider(document.Current.BoundingRectangle);
            }
        }
        catch (ElementNotAvailableException) { match = null; ambiguous = false; }
        catch (InvalidOperationException) { match = null; ambiguous = false; }
        if (ambiguous) return false;
        if (match is null)
        {
            // Accessibility may not be enabled for an ordinary existing Chrome
            // profile. The native render widget must belong to this exact HWND,
            // contain the click, and match the attached page's CSS dimensions.
            // Do not infer page coordinates from the browser chrome or desktop.
            EnumChildWindows(_window, (candidate, _) =>
            {
                if (GetAncestor(candidate, 2) == _window && IsWindowVisible(candidate) &&
                    Virtual.ClassOf(candidate) == "Chrome_RenderWidgetHostHWND" &&
                    GetWindowRect(candidate, out var r) && r.Right > r.Left && r.Bottom > r.Top)
                    Consider(new System.Windows.Rect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top));
                return true;
            }, IntPtr.Zero);
        }
        if (ambiguous) return false;
        if (match is not { } bounds) return false;
        var x = (point.X - bounds.Left) * width / bounds.Width;
        var y = (point.Y - bounds.Top) * height / bounds.Height;
        if (x < 0 || y < 0 || x >= width || y >= height || page != _pageSession) return false;
        // Dispatch directly to the selected renderer, not the foreground HWND.
        await Command("Input.dispatchMouseEvent", new() { ["type"]="mouseMoved", ["x"]=x, ["y"]=y }, page, token);
        await Command("Input.dispatchMouseEvent", new() { ["type"]="mousePressed", ["x"]=x, ["y"]=y,
            ["button"]="left", ["buttons"]=1, ["clickCount"]=1 }, page, token);
        await Command("Input.dispatchMouseEvent", new() { ["type"]="mouseReleased", ["x"]=x, ["y"]=y,
            ["button"]="left", ["buttons"]=0, ["clickCount"]=1 }, page, token);
        _inputPageSession = page;
        return true;
    }

    internal bool TryPageText(string text)
    {
        if (_inputPageSession is null) return false;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        return InsertPageTextAsync(text, timeout.Token).GetAwaiter().GetResult();
    }

    async Task<bool> InsertPageTextAsync(string text, CancellationToken token)
    {
        var selected = _inputPageSession;
        await RefreshAsync(token);
        if (selected is null || selected != _pageSession)
            throw new InvalidOperationException("The selected browser page changed; click the intended control again");
        await Command("Input.insertText", new() { ["text"] = text }, selected, token);
        return true;
    }

    internal bool TryPageLineBreak(bool shift)
    {
        if (_inputPageSession is null || !shift) return false;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        return PageLineBreakAsync(timeout.Token).GetAwaiter().GetResult();
    }

    async Task<bool> PageLineBreakAsync(CancellationToken token)
    {
        var selected = _inputPageSession;
        await RefreshAsync(token);
        if (selected is null || selected != _pageSession)
            throw new InvalidOperationException("The selected browser page changed; click the intended control again");
        var key = new JsonObject { ["type"]="rawKeyDown", ["key"]="Enter", ["code"]="Enter",
            ["modifiers"]=8, ["windowsVirtualKeyCode"]=13, ["nativeVirtualKeyCode"]=13 };
        await Command("Input.dispatchKeyEvent", key, selected, token);
        key["type"]="char"; key["text"]="\r"; key["unmodifiedText"]="\r";
        await Command("Input.dispatchKeyEvent", key, selected, token);
        key["type"]="keyUp"; key.Remove("text"); key.Remove("unmodifiedText");
        await Command("Input.dispatchKeyEvent", key, selected, token);
        return true;
    }
    async Task RefreshAsync(CancellationToken token)
    {
        JsonObject? selected = null;
        foreach (var node in await Tabs(token))
        {
            if (node is not JsonObject tab) continue;
            if ((bool?)tab["embedderData"]?["tabActive"] != true) continue;
            var result = await WindowForTab((string)tab["targetId"]!, token);
            if ((int?)result?["windowId"] != _windowId) continue;
            if (result?["bounds"] is not JsonObject bounds || !MatchesWindow(bounds))
                throw new IOException("The browser window identity could not be verified after handoff");
            if (selected is not null) throw new IOException("Browser reported more than one selected tab for this window");
            selected = tab;
        }
        var tabId = (string?)selected?["targetId"] ?? throw new IOException("The selected browser tab is unavailable");
        if (_tabId != tabId || _pageSession is null)
        {
            if (_tabSession is not null)
            {
                try { await Command("Target.detachFromTarget", new() { ["sessionId"] = _tabSession }, null, token); }
                catch (BrowserProtocolException) { } // The browser may already have detached it.
            }
            _tabId = tabId; _tabSession = null; _pageSession = null; _screencastSession = null;
            var attached = await Command("Target.attachToTarget", new() { ["targetId"] = tabId, ["flatten"] = true }, null, token);
            _tabSession = (string?)attached["sessionId"] ?? throw new IOException("Could not attach to the selected browser tab");
            await Command("Target.setAutoAttach", new() { ["autoAttach"] = true, ["waitForDebuggerOnStart"] = false, ["flatten"] = true }, _tabSession, token);
            while (_pageSession is null) await ReadMessage(token);
        }
        if (_pageSession is null) throw new IOException("The selected browser page is unavailable");
        if (_screencastSession != _pageSession)
        {
            var page = _pageSession;
            await Command("Inspector.enable", new(), page, token);
            // Covered Chromium windows may otherwise stop handling input or
            // producing frames. This override lasts only for this CDP session.
            await Command("Emulation.setFocusEmulationEnabled", new() { ["enabled"] = true }, page, token);
            await Command("Page.startScreencast", new() { ["format"] = "jpeg", ["quality"] = 1,
                ["maxWidth"] = 64, ["maxHeight"] = 64, ["everyNthFrame"] = 10 }, page, token);
            _screencastSession = page;
        }
        await Command("Page.getLayoutMetrics", new(), _pageSession, token);
    }

    async Task<JsonArray> Tabs(CancellationToken token)
    {
        var filter = new JsonArray(new JsonObject { ["type"] = "tab" });
        var result = await Command("Target.getTargets", new() { ["filter"] = filter }, null, token);
        return result["targetInfos"] as JsonArray ?? throw new IOException("Browser did not report its tabs");
    }

    async Task<JsonObject?> WindowForTab(string id, CancellationToken token)
    {
        try { return await Command("Browser.getWindowForTarget", new() { ["targetId"] = id }, null, token); }
        catch (BrowserProtocolException) { return null; } // A tab may have closed while it was being inspected.
    }

    async Task<JsonObject> Command(string method, JsonObject parameters, string? session, CancellationToken token)
    {
        try
        {
            var id = ++_nextId;
            var request = new JsonObject { ["id"] = id, ["method"] = method, ["params"] = parameters };
            if (session is not null) request["sessionId"] = session;
            await _socket.SendAsync(Encoding.UTF8.GetBytes(request.ToJsonString()), WebSocketMessageType.Text, true, token);
            while (true)
            {
                var response = await ReadMessage(token);
                if ((int?)response["id"] != id) continue;
                if (response["error"] is JsonObject error) throw new BrowserProtocolException((string?)error["message"] ?? "Browser debugging command failed");
                return response["result"] as JsonObject ?? new JsonObject();
            }
        }
        catch (OperationCanceledException error) { throw new IOException("Browser debugging request timed out: " + method, error); }
    }

    async Task<JsonObject> ReadMessage(CancellationToken token)
    {
        using var message = new MemoryStream();
        var buffer = new byte[64 * 1024];
        WebSocketReceiveResult chunk;
        do
        {
            chunk = await _socket.ReceiveAsync(buffer, token);
            if (chunk.MessageType == WebSocketMessageType.Close) throw new IOException("Browser debugging connection closed");
            message.Write(buffer, 0, chunk.Count);
            if (message.Length > 20_000_000) throw new IOException("Browser debugging response is too large");
        } while (!chunk.EndOfMessage);
        var response = JsonNode.Parse(message.ToArray())?.AsObject() ?? throw new IOException("Invalid browser debugging response");
        if ((string?)response["method"] == "Inspector.targetCrashed" && (string?)response["sessionId"] == _pageSession)
            throw new IOException("The selected browser page crashed");
        if ((string?)response["method"] == "Page.screencastFrame" && (string?)response["sessionId"] is { } frameSession &&
            (int?)response["params"]?["sessionId"] is { } frameId)
        {
            var ack = new JsonObject { ["id"] = ++_nextId, ["method"] = "Page.screencastFrameAck", ["sessionId"] = frameSession,
                ["params"] = new JsonObject { ["sessionId"] = frameId } };
            await _socket.SendAsync(Encoding.UTF8.GetBytes(ack.ToJsonString()), WebSocketMessageType.Text, true, token);
        }
        if ((string?)response["method"] == "Target.attachedToTarget" && (string?)response["sessionId"] == _tabSession &&
            (string?)response["params"]?["targetInfo"]?["type"] == "page")
            _pageSession = (string?)response["params"]?["sessionId"];
        if ((string?)response["method"] == "Target.detachedFromTarget" && (string?)response["params"]?["sessionId"] == _pageSession)
            _pageSession = null;
        return response;
    }

    public void Dispose() => _socket.Dispose();
    sealed class BrowserProtocolException(string message) : IOException(message);

    static string UserDataDirectory(Process process, string browser)
    {
        var length = 0;
        _ = NtQueryInformationProcess(process.Handle, 60, IntPtr.Zero, 0, ref length);
        if (length is <= 0 or > 131072) throw new IOException("Cannot read the selected browser's profile location");
        var data = Marshal.AllocHGlobal(length);
        try
        {
            if (NtQueryInformationProcess(process.Handle, 60, data, length, ref length) != 0) throw new IOException("Cannot read the selected browser's profile location");
            var value = Marshal.PtrToStructure<UnicodeString>(data);
            var command = Marshal.PtrToStringUni(value.Buffer, value.Length / 2) ?? throw new IOException("Browser command line is unavailable");
            var argv = CommandLineToArgvW(command, out var argc);
            if (argv == IntPtr.Zero) throw new IOException("Cannot inspect the selected browser's profile location");
            try
            {
                for (var i = 1; i < argc; i++)
                {
                    var arg = Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size)) ?? "";
                    if (arg.StartsWith("--user-data-dir=", StringComparison.OrdinalIgnoreCase)) return Path.GetFullPath(arg[16..]);
                    if (arg.Equals("--user-data-dir", StringComparison.OrdinalIgnoreCase) && i + 1 < argc)
                        return Path.GetFullPath(Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, (i + 1) * IntPtr.Size))!);
                }
            }
            finally { LocalFree(argv); }
        }
        finally { Marshal.FreeHGlobal(data); }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), browser == "Chrome" ? @"Google\Chrome\User Data" : @"Microsoft\Edge\User Data");
    }

    static bool ListenerBelongsTo(int port, int pid)
    {
        var size = 0;
        _ = GetExtendedTcpTable(IntPtr.Zero, ref size, false, 2, 5, 0);
        if (size is <= 0 or > 16_000_000) return false;
        var table = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedTcpTable(table, ref size, false, 2, 5, 0) != 0) return false;
            var count = Marshal.ReadInt32(table);
            for (var i = 0; i < count; i++)
            {
                var row = IntPtr.Add(table, 4 + i * 24);
                var state = Marshal.ReadInt32(row); var addr = Marshal.ReadInt32(row, 4); var rawPort = Marshal.ReadInt32(row, 8);
                var rowPort = ((rawPort & 255) << 8) | ((rawPort >> 8) & 255);
                if (state == 2 && addr == 0x0100007f && rowPort == port && Marshal.ReadInt32(row, 20) == pid) return true;
            }
            return false;
        }
        finally { Marshal.FreeHGlobal(table); }
    }

    [StructLayout(LayoutKind.Sequential)] struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct UnicodeString { public ushort Length, MaximumLength; public IntPtr Buffer; }
    delegate bool EnumChildProc(IntPtr window, IntPtr data);
    [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr parent, EnumChildProc callback, IntPtr data);
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr window, out Rect rect);
    [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr window);
    [DllImport("ntdll.dll")] static extern int NtQueryInformationProcess(IntPtr process, int infoClass, IntPtr info, int infoLength, ref int returnLength);
    [DllImport("shell32.dll", SetLastError = true)] static extern IntPtr CommandLineToArgvW([MarshalAs(UnmanagedType.LPWStr)] string command, out int count);
    [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr memory);
    [DllImport("iphlpapi.dll")] static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool order, int family, int tableClass, uint reserved);
}
