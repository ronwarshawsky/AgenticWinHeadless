using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;

namespace BgDesk;

/// <summary>Uses the existing authenticated browser bridge; never requests window focus.</summary>
internal sealed class BrowserWindowLease : IDisposable
{
    readonly int _hostPid;
    readonly long _tabId, _windowId;
    readonly string _url;
    readonly string _lease = Guid.NewGuid().ToString("N");
    bool _attachmentAttempted;
    Process? _watcher;

    internal BrowserWindowLease(JsonObject args, IntPtr target, int targetPid)
    {
        _hostPid = (int?)args["host_pid"] ?? throw new ArgumentException("Browser bridge process ID is required");
        _tabId = (long?)args["tab_id"] ?? throw new ArgumentException("Browser tab ID is required");
        _windowId = (long?)args["window_id"] ?? throw new ArgumentException("Browser window ID is required");
        _url = (string?)args["url"] ?? throw new ArgumentException("Browser tab URL is required");
        if (_hostPid <= 0 || _tabId < 0 || _windowId < 0 || _url.Length is 0 or > 8192) throw new ArgumentException("Invalid browser identity");
        var snapshot = Call(new JsonObject { ["operation"] = "snapshot" });
        var tabs = snapshot["tabs"]?.AsArray() ?? throw new IOException("Browser snapshot is unavailable");
        var requested = tabs.Where(t => (long?)t?["id"] == _tabId && (long?)t?["window_id"] == _windowId && (string?)t?["url"] == _url).ToArray();
        if (requested.Length != 1) throw new InvalidOperationException("Selected browser tab changed or is unavailable");
        var active = tabs.Where(t => (long?)t?["window_id"] == _windowId && (bool?)t?["active"] == true).ToArray();
        if (active.Length != 1 || (string?)active[0]?["title"] is not { Length: > 0 } title)
            throw new InvalidOperationException("Cannot identify the active browser window");
        var browser = (string?)snapshot["browser"];
        var suffix = browser switch { "chrome.exe" => " - Google Chrome", "msedge.exe" => " - Microsoft Edge", _ => throw new IOException("Unsupported browser") };
        using var owner = Process.GetProcessById(targetPid);
        if (!string.Equals(owner.ProcessName + ".exe", browser, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Browser bridge and window process do not match");
        if (tabs.Count(t => (bool?)t?["active"] == true && (string?)t?["title"] == title) != 1)
            throw new InvalidOperationException("Browser window title is ambiguous");
        var matches = new List<IntPtr>();
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || IsIconic(hwnd) || DwmGetWindowAttribute(hwnd, 14, out var cloaked, sizeof(int)) != 0 || cloaked != 0) return true;
            GetWindowThreadProcessId(hwnd, out var pid);
            try
            {
                using var process = Process.GetProcessById(pid);
                if (!string.Equals(process.ProcessName + ".exe", browser, StringComparison.OrdinalIgnoreCase)) return true;
                var buffer = new StringBuilder(16384);
                GetWindowText(hwnd, buffer, buffer.Capacity);
                if (buffer.ToString() == title || buffer.ToString() == title + suffix) matches.Add(hwnd);
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            return true;
        }, IntPtr.Zero);
        if (matches.Count != 1 || matches[0] != target) throw new InvalidOperationException("Browser window mapping is ambiguous or changed");
    }

    internal void Attach()
    {
        using var self = Process.GetCurrentProcess();
        var executable = Environment.ProcessPath ?? throw new IOException("Cannot start browser selection recovery");
        var watcher = Process.Start(new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, ArgumentList = { "browser-lease-watch" } })
            ?? throw new IOException("Cannot start browser selection recovery");
        try
        {
            watcher.StandardInput.WriteLine(new JsonObject { ["owner_pid"] = self.Id, ["owner_start"] = self.StartTime.ToUniversalTime().Ticks,
                ["host_pid"] = _hostPid, ["window_id"] = _windowId, ["lease"] = _lease }.ToJsonString());
            watcher.StandardInput.Close();
            var ready = watcher.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            if (ready != "ready" || watcher.HasExited) throw new IOException("Browser selection recovery did not start");
            _watcher = watcher;
        }
        catch { watcher.Dispose(); throw; }
        _attachmentAttempted = true;
        Call(new JsonObject { ["operation"] = "debug_open", ["tab_id"] = _tabId, ["window_id"] = _windowId, ["url"] = _url, ["lease"] = _lease });
    }

    internal sealed record BrowserState(string Url, bool Active);

    internal BrowserState Check()
    {
        if (_watcher is null || _watcher.HasExited) throw new IOException("Browser selection recovery stopped");
        var response = Call(new JsonObject { ["operation"] = "debug_check", ["window_id"] = _windowId, ["lease"] = _lease });
        return new BrowserState((string?)response["url"] ?? throw new IOException("Browser tab URL is unavailable"), (bool?)response["active"] == true);
    }

    internal sealed record Frame(string Id, string Url, string Png, double Width, double Height);

    internal Frame Capture()
    {
        var response = Call(new JsonObject { ["operation"] = "debug_capture", ["window_id"] = _windowId, ["lease"] = _lease });
        var id = (string?)response["capture_id"] ?? throw new IOException("Browser capture identity unavailable");
        var url = (string?)response["url"] ?? throw new IOException("Browser capture URL unavailable");
        var width = (double?)response["width"] ?? 0;
        var height = (double?)response["height"] ?? 0;
        var length = (int?)response["length"] ?? 0;
        var part = (string?)response["chunk"] ?? throw new IOException("Browser capture data unavailable");
        if (length is <= 0 or > 24 * 1024 * 1024 || part.Length == 0 || part.Length > length ||
            !double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0)
            throw new IOException("Invalid browser capture metadata");
        var data = new StringBuilder(length).Append(part);
        while (data.Length < length)
        {
            var next = Call(new JsonObject { ["operation"] = "debug_chunk", ["window_id"] = _windowId,
                ["lease"] = _lease, ["capture_id"] = id, ["offset"] = data.Length });
            part = (string?)next["chunk"] ?? throw new IOException("Browser capture chunk unavailable");
            if (part.Length == 0 || part.Length > length - data.Length) throw new IOException("Invalid browser capture chunk");
            data.Append(part);
        }
        return new Frame(id, url, data.ToString(), width, height);
    }

    internal void Act(JsonObject request, string captureId)
    {
        request["operation"] = "debug_action";
        request["window_id"] = _windowId;
        request["lease"] = _lease;
        request["capture_id"] = captureId;
        Call(request);
    }

    public void Dispose()
    {
        if (!_attachmentAttempted) return;
        _attachmentAttempted = false;
        try { Call(new JsonObject { ["operation"] = "debug_close", ["window_id"] = _windowId, ["lease"] = _lease }); }
        catch (Exception error) when (error is IOException or TimeoutException or InvalidOperationException or UnauthorizedAccessException or ArgumentException) { }
        finally { _watcher?.Dispose(); _watcher = null; }
    }

    internal static int Watch()
    {
        try
        {
            var args = JsonNode.Parse(Console.In.ReadLine() ?? throw new IOException("Missing recovery identity"))!.AsObject();
            var ownerPid = (int)args["owner_pid"]!;
            var ownerStart = (long)args["owner_start"]!;
            var hostPid = (int)args["host_pid"]!;
            var windowId = (long)args["window_id"]!;
            var lease = (string)args["lease"]!;
            if (ownerPid <= 0 || hostPid <= 0 || windowId < 0 || lease.Length != 32 || !lease.All(Uri.IsHexDigit)) return 2;
            using var parent = Process.GetProcessById(ownerPid);
            using var self = Process.GetCurrentProcess();
            if (parent.SessionId != self.SessionId || parent.StartTime.ToUniversalTime().Ticks != ownerStart || parent.HasExited) return 2;
            _ = parent.Handle; // Hold an identity-stable process handle before selection can begin.
            Console.Out.WriteLine("ready"); Console.Out.Flush();
            parent.WaitForExit();
            try { Call(hostPid, new JsonObject { ["operation"] = "debug_close", ["window_id"] = windowId, ["lease"] = lease }); }
            catch (Exception error) when (error is IOException or TimeoutException or InvalidOperationException or UnauthorizedAccessException or ArgumentException) { }
            return 0;
        }
        catch (Exception) { return 1; }
    }

    JsonObject Call(JsonObject request) => Call(_hostPid, request);

    static JsonObject Call(int hostPid, JsonObject request)
    {
        using var host = Process.GetProcessById(hostPid);
        using var self = Process.GetCurrentProcess();
        var expected = Path.Combine(AppContext.BaseDirectory, "agenticwinheadless.exe");
        if (host.HasExited || host.SessionId != self.SessionId || !string.Equals(host.MainModule?.FileName, expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Browser bridge process changed");
        var id = Guid.NewGuid().ToString("N"); request["id"] = id;
        var payload = Encoding.UTF8.GetBytes(request.ToJsonString());
        if (payload.Length > 1_048_576) throw new IOException("Browser bridge request is too large");
        using var stream = new NamedPipeClientStream(".", "agenticwinheadless-browser-" + hostPid, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        stream.Connect(2000);
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write(payload.Length); writer.Write(payload); writer.Flush();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var header = new byte[4];
        try { stream.ReadExactlyAsync(header, timeout.Token).AsTask().GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { throw new TimeoutException("Browser bridge did not respond"); }
        var length = BitConverter.ToInt32(header);
        if (length is <= 0 or > 1_048_576) throw new IOException("Invalid browser bridge response length");
        var bytes = new byte[length];
        try { stream.ReadExactlyAsync(bytes, timeout.Token).AsTask().GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { throw new TimeoutException("Browser bridge response timed out"); }
        var response = JsonNode.Parse(bytes)!.AsObject();
        if ((string?)response["id"] != id || (bool?)response["ok"] != true) throw new IOException((string?)response["error"] ?? "Browser bridge rejected the operation or tab identity changed");
        return response;
    }

    delegate bool EnumWindow(IntPtr hwnd, IntPtr param);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindow callback, IntPtr param);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hwnd);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out int pid);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int count);
}
