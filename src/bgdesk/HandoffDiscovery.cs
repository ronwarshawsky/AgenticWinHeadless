using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;

namespace BgDesk;

internal static class HandoffDiscovery
{
    internal static JsonObject List()
    {
        using var self = Process.GetCurrentProcess();
        var windows = new JsonArray();
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || IsIconic(hwnd)) return true;
            if (DwmGetWindowAttribute(hwnd, 14, out var cloaked, sizeof(int)) != 0 || cloaked != 0) return true;
            var title = new StringBuilder(4096);
            if (GetWindowText(hwnd, title, title.Capacity) == 0) return true;
            GetWindowThreadProcessId(hwnd, out var pid);
            try
            {
                using var p = Process.GetProcessById((int)pid);
                if (p.SessionId == self.SessionId && !p.HasExited)
                    windows.Add(new JsonObject { ["pid"] = p.Id, ["hwnd"] = hwnd.ToInt64(), ["title"] = title.ToString(), ["process"] = p.ProcessName });
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
            return true;
        }, IntPtr.Zero);

        var browsers = new JsonArray();
        var expected = Environment.ProcessPath;
        foreach (var host in Process.GetProcessesByName("agenticwinheadless"))
        {
            using (host)
            {
                try
                {
                    if (host.Id == self.Id || host.SessionId != self.SessionId || host.HasExited ||
                        !string.Equals(host.MainModule?.FileName, expected, StringComparison.OrdinalIgnoreCase)) continue;
                    using var pipe = new NamedPipeClientStream(".", BrowserBridge.PipePrefix + host.Id, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    pipe.Connect(100);
                    var id = Guid.NewGuid().ToString("N");
                    BrowserBridge.Write(pipe, new JsonObject { ["id"] = id, ["operation"] = "snapshot" });
                    var response = Read(pipe, TimeSpan.FromSeconds(5));
                    if ((string?)response["id"] != id || (bool?)response["ok"] != true) continue;
                    response.Remove("id"); response.Remove("ok"); response["browser_host_pid"] = host.Id;
                    browsers.Add(response);
                }
                catch (Exception e) when (e is IOException or TimeoutException or InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception or UnauthorizedAccessException) { }
            }
        }
        return new JsonObject { ["windows"] = windows, ["browsers"] = browsers,
            ["browser_setup"] = browsers.Count == 0 ? "No connected AgenticWinHeadless browser extension was found." : "connected" };
    }

    static JsonObject Read(Stream stream, TimeSpan limit)
    {
        using var timeout = new CancellationTokenSource(limit);
        try
        {
            var header = new byte[4]; stream.ReadExactlyAsync(header, timeout.Token).AsTask().GetAwaiter().GetResult();
            var size = BitConverter.ToInt32(header);
            if (size is <= 0 or > 1024 * 1024) throw new IOException("Invalid browser response");
            var data = new byte[size]; stream.ReadExactlyAsync(data, timeout.Token).AsTask().GetAwaiter().GetResult();
            return JsonNode.Parse(data)?.AsObject() ?? throw new IOException("Invalid browser response");
        }
        catch (OperationCanceledException) { throw new TimeoutException("Browser discovery timed out"); }
    }

    delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr data);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc callback, IntPtr data);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hwnd);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int count);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
}
