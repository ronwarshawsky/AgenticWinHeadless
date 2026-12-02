using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;

namespace BgDesk;

/// <summary>Runs in the source session and parks the target window while the background view is active.</summary>
internal static class WindowSource
{
    internal static int Run(string pidText, string startText, string handleText, string pipeName, bool browser = false)
    {
        if (!int.TryParse(pidText, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid <= 0 ||
            !long.TryParse(startText, NumberStyles.None, CultureInfo.InvariantCulture, out var start) || start <= 0 ||
            !long.TryParse(handleText, NumberStyles.None, CultureInfo.InvariantCulture, out var rawHandle) || rawHandle <= 0 ||
            !pipeName.StartsWith("bgdesk-window-source-", StringComparison.Ordinal) ||
            !Guid.TryParseExact(pipeName["bgdesk-window-source-".Length..], "N", out _)) return 2;
        try
        {
            using var target = Process.GetProcessById(pid);
            var top = new IntPtr(rawHandle);
            Validate(target, start, top);
            BrowserWindowLease? lease = null;
            string? browserError = null;
            if (browser)
            {
                try { lease = new BrowserWindowLease(JsonNode.Parse(Console.In.ReadLine() ?? throw new IOException("Browser identity is missing"))!.AsObject(), top, pid); }
                catch (Exception error) { browserError = error.Message; }
            }
            // An invalid browser identity must not move the user's window at all.
            using var handoff = browserError is null ? WindowHandoff.Begin(target, top) : null;
            using var browserLease = lease;
            using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            pipe.WaitForConnectionAsync(deadline.Token).GetAwaiter().GetResult();
            // The pipe owns the underlying stream. Do not flush the writer on disposal after
            // the viewer disconnects; a broken-pipe flush would mask successful restoration.
            var input = new StreamReader(pipe, new UTF8Encoding(false), leaveOpen: true);
            var output = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            var browserAttached = false;
            BrowserWindowLease.Frame? browserFrame = null;
            var browserWidth = 0;
            var browserHeight = 0;
            var browserClicked = false;
            IntPtr lastTarget = IntPtr.Zero;
            while (true)
            {
                string? line;
                try { line = input.ReadLine(); }
                catch (IOException) { break; }
                if (line is null) break;
                try
                {
                    var request = JsonNode.Parse(line)?.AsObject() ?? throw new ArgumentException("Invalid request");
                    Validate(target, start, top);
                    handoff?.EnsureParked();
                    if (browserError is not null) throw new IOException(browserError);
                    if ((string?)request["op"] != "frame" && GetForegroundWindow() == top)
                        throw new InvalidOperationException("The source application is in use on the regular desktop; return control before acting");
                    if (browserLease is not null)
                    {
                        if (!browserAttached) { browserLease.Attach(); browserAttached = true; }
                        var state = browserLease.Check();
                        var operation = (string?)request["op"];
                        if (operation == "frame")
                        {
                            var captured = browserLease.Capture();
                            if (captured.Url != state.Url || browserLease.Check().Url != captured.Url)
                                throw new IOException("The browser page changed during capture");
                            var bytes = Convert.FromBase64String(captured.Png);
                            if (bytes.Length > 20_000_000) throw new IOException("Browser capture is too large");
                            using var sourceImage = new MemoryStream(bytes);
                            using var image = Image.FromStream(sourceImage);
                            if (image.Width <= 0 || image.Height <= 0 || image.Width > 10000 || image.Height > 10000 || (long)image.Width * image.Height > 16_000_000)
                                throw new IOException("Invalid browser capture dimensions");
                            if (browserFrame?.Url != captured.Url) browserClicked = false;
                            browserFrame = captured; browserWidth = image.Width; browserHeight = image.Height;
                            output.WriteLine(new JsonObject { ["png"] = captured.Png, ["width"] = browserWidth, ["height"] = browserHeight }.ToJsonString());
                            continue;
                        }
                        if (browserFrame is null || state.Url != browserFrame.Url)
                            throw new InvalidOperationException("The browser page changed; wait for the refreshed view and click the page again");
                        if (operation is not ("click" or "scroll" or "text" or "key" or "chord")) throw new ArgumentException("Unsupported browser operation");
                        if ((operation is "text" or "key" or "chord") && !browserClicked)
                            throw new InvalidOperationException("Click the browser page before typing");
                        var action = (JsonObject)request.DeepClone();
                        action.Remove("op"); action["kind"] = operation;
                        if (operation is "click" or "scroll")
                        {
                            var x = (int?)request["x"] ?? throw new ArgumentException("Missing x");
                            var y = (int?)request["y"] ?? throw new ArgumentException("Missing y");
                            if (x < 0 || y < 0 || x >= browserWidth || y >= browserHeight) throw new ArgumentException("Point is outside the captured page");
                            action["x"] = x * browserFrame.Width / browserWidth;
                            action["y"] = y * browserFrame.Height / browserHeight;
                        }
                        browserLease.Act(action, browserFrame.Id);
                        if (operation == "click") browserClicked = true;
                        output.WriteLine(new JsonObject { ["posted"] = true }.ToJsonString());
                        continue;
                    }
                    JsonObject reply;
                    switch ((string?)request["op"])
                    {
                        case "frame":
                        {
                            var bounds = Bounds(top);
                            using var image = new Bitmap(bounds.Width, bounds.Height);
                            using (var graphics = Graphics.FromImage(image))
                            {
                                var dc = graphics.GetHdc();
                                try { if (!PrintWindow(top, dc, 2)) throw new IOException("Window capture is unavailable"); }
                                finally { graphics.ReleaseHdc(dc); }
                            }
                            using var encoded = new MemoryStream();
                            image.Save(encoded, System.Drawing.Imaging.ImageFormat.Png);
                            var frame = encoded.ToArray();
                            if (frame.Length > 20_000_000) throw new IOException("Window capture is too large");
                            Validate(target, start, top);
                            if (Bounds(top) != bounds) throw new IOException("Window dimensions changed while capturing");
                            reply = new JsonObject { ["png"] = Convert.ToBase64String(frame), ["width"] = bounds.Width, ["height"] = bounds.Height };
                            break;
                        }
                        case "click":
                        case "scroll":
                            var boundsBefore = Bounds(top);
                            var x = (int?)request["x"] ?? throw new ArgumentException("Missing x");
                            var y = (int?)request["y"] ?? throw new ArgumentException("Missing y");
                            if (x < 0 || y < 0 || x >= boundsBefore.Width || y >= boundsBefore.Height) throw new ArgumentException("Point is outside the captured window");
                            var point = new Point(boundsBefore.Left + x, boundsBefore.Top + y);
                            var topClient = point;
                            if (!ScreenToClient(top, ref topClient) || !GetClientRect(top, out var clientRect) ||
                                topClient.X < clientRect.Left || topClient.Y < clientRect.Top || topClient.X >= clientRect.Right || topClient.Y >= clientRect.Bottom)
                                throw new InvalidOperationException("Only the application client area can receive background input");
                            if ((string?)request["op"] == "click" && (target.ProcessName.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase) || target.ProcessName.Equals("CalculatorApp", StringComparison.OrdinalIgnoreCase)))
                            {
                                var title = new StringBuilder(256);
                                GetWindowText(top, title, title.Capacity);
                                if (title.ToString().Equals("Calculator", StringComparison.Ordinal))
                                {
                                    CalculatorWindowInput.Click(top, point);
                                    reply = new JsonObject { ["posted"] = true };
                                    break;
                                }
                            }
                            var child = browserLease is null ? Virtual.Deepest(top, point) : top;
                            if (GetAncestor(child, 2) != top) throw new InvalidOperationException("Input target is outside the selected window");
                            if ((string?)request["op"] == "click")
                            {
                                var client = point;
                                if (!ScreenToClient(child, ref client)) throw new InvalidOperationException("Cannot map click coordinates");
                                Post(child, 0x0200, 0, Pack(client), browserLease is not null);
                                Post(child, 0x0201, 1, Pack(client), browserLease is not null);
                                Post(child, 0x0202, 0, Pack(client), browserLease is not null);
                                lastTarget = child;
                            }
                            else
                            {
                                var delta = (int?)request["delta"] ?? throw new ArgumentException("Missing scroll delta");
                                if (delta == 0 || Math.Abs((long)delta) > 1200) throw new ArgumentException("Invalid scroll delta");
                                Post(child, 0x020a, (long)(ushort)(short)delta << 16, Pack(point), browserLease is not null);
                            }
                            reply = new JsonObject { ["posted"] = true };
                            break;
                        case "text":
                            var text = (string?)request["text"] ?? throw new ArgumentException("Missing text");
                            if (text.Length > 4096 || text.Any(char.IsControl)) throw new ArgumentException("Text must contain at most 4096 printable characters");
                            CheckInputTarget(top, lastTarget);
                            foreach (var ch in text) Post(lastTarget, 0x0102, ch, 1, browserLease is not null);
                            reply = new JsonObject { ["posted"] = true };
                            break;
                        case "key":
                            var key = (int?)request["key"] ?? throw new ArgumentException("Missing key");
                            if (key is < 1 or > 255 || key is 0x5b or 0x5c) throw new ArgumentException("Unsupported key");
                            CheckInputTarget(top, lastTarget);
                            var scan = MapVirtualKey((uint)key, 0);
                            var down = 1L | ((long)scan << 16);
                            Post(lastTarget, 0x0100, key, down, browserLease is not null);
                            Post(lastTarget, 0x0101, key, down | (1L << 30) | (1L << 31), browserLease is not null);
                            reply = new JsonObject { ["posted"] = true };
                            break;
                        case "chord":
                            var chordKey = (int?)request["key"] ?? throw new ArgumentException("Missing key");
                            if (chordKey is < 1 or > 255 || chordKey is 0x5b or 0x5c ||
                                ((bool?)request["alt"] == true && chordKey is 0x09 or 0x73))
                                throw new ArgumentException("Unsupported shortcut");
                            CheckInputTarget(top, lastTarget);
                            if (browserLease is not null)
                                throw new InvalidOperationException("Browser shortcuts are unavailable without changing the source keyboard state");
                            var translatedChars = SendChord(lastTarget, (ushort)chordKey, (bool?)request["ctrl"] == true,
                                (bool?)request["shift"] == true, (bool?)request["alt"] == true);
                            reply = new JsonObject { ["posted"] = true, ["translated_chars"] = translatedChars };
                            break;
                        default: throw new ArgumentException("Unsupported view operation");
                    }
                    reply["source_foreground"] = GetForegroundWindow() == top;
                    if (lastTarget != IntPtr.Zero) reply["input_class"] = Virtual.ClassOf(lastTarget);
                    if (lastTarget != IntPtr.Zero)
                    {
                        var gui = new GuiThreadInfo { Size = (uint)Marshal.SizeOf<GuiThreadInfo>() };
                        var thread = GetWindowThreadProcessId(lastTarget, out _);
                        if (GetGUIThreadInfo(thread, ref gui)) reply["focused_input"] = gui.Focus == lastTarget;
                    }
                    output.WriteLine(reply.ToJsonString());
                }
                catch (Exception error) { output.WriteLine(new JsonObject { ["error"] = error.Message }.ToJsonString()); }
            }
            return 0;
        }
        catch (Exception error) { try { Console.Error.WriteLine(error.Message); } catch (IOException) { } return 1; }
    }

    static void Validate(Process target, long start, IntPtr top)
    {
        target.Refresh();
        if (target.HasExited || target.StartTime.ToUniversalTime().Ticks != start) throw new InvalidOperationException("Target process exited or changed");
        if (!IsWindow(top) || GetAncestor(top, 2) != top || GetWindowThreadProcessId(top, out var pid) == 0 || pid != target.Id)
            throw new InvalidOperationException("Target window exited or changed");
        if (!IsWindowVisible(top) || IsIconic(top)) throw new InvalidOperationException("Target window is hidden or minimized");
        if (DwmGetWindowAttribute(top, 14, out var cloaked, sizeof(int)) != 0 || cloaked != 0)
            throw new InvalidOperationException("Target window is cloaked or its visibility cannot be verified");
    }

    static void CheckInputTarget(IntPtr top, IntPtr target)
    {
        if (target == IntPtr.Zero || !IsWindow(target) || GetAncestor(target, 2) != top)
            throw new InvalidOperationException("Click a control in the selected window before typing");
    }

    static Rectangle Bounds(IntPtr top)
    {
        if (!GetWindowRect(top, out var r) || r.Right <= r.Left || r.Bottom <= r.Top ||
            r.Right - (long)r.Left > 10000 || r.Bottom - (long)r.Top > 10000 ||
            (r.Right - (long)r.Left) * (r.Bottom - (long)r.Top) > 16_000_000)
            throw new InvalidOperationException("Invalid window dimensions");
        return Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
    }

    static long Pack(Point p) => (ushort)p.X | ((long)(ushort)p.Y << 16);
    static int SendChord(IntPtr target, ushort key, bool ctrl, bool shift, bool alt)
    {
        // Native edit controls expose selection directly; WinForms normally handles
        // Ctrl+A in its message loop, which is bypassed by background window messages.
        var className = new StringBuilder(256);
        GetClassName(target, className, className.Capacity);
        if (ctrl && !shift && !alt && key == 0x41 &&
            (className.ToString().Equals("Edit", StringComparison.OrdinalIgnoreCase) ||
             className.ToString().StartsWith("WindowsForms10.EDIT.", StringComparison.OrdinalIgnoreCase)))
        {
            Send(target, 0x00b1, 0, -1); // EM_SETSEL: select the entire edit control.
            return 0;
        }
        throw new InvalidOperationException("This background shortcut is not supported by the selected control");
    }
    static void Post(IntPtr hwnd, uint message, long wparam, long lparam, bool queued)
    {
        if (!queued) { Send(hwnd, message, wparam, lparam); return; }
        if (!PostMessage(hwnd, message, new IntPtr(wparam), new IntPtr(lparam)))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Windows rejected background input");
    }
    static void Send(IntPtr hwnd, uint message, long wparam, long lparam)
    {
        if (SendMessageTimeout(hwnd, message, new IntPtr(wparam), new IntPtr(lparam), 2, 1000, out _) == IntPtr.Zero)
            throw new InvalidOperationException("The application did not accept the background input");
    }

    [StructLayout(LayoutKind.Sequential)] struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct GuiThreadInfo { public uint Size, Flags; public IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret; public Rect CaretRect; }
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int count);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr h, uint flags);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out int pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder text, int count);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out Rect rect);
    [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr h, out Rect rect);
    [DllImport("user32.dll")] static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
    [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr h, IntPtr dc, uint flags);
    [DllImport("user32.dll")] static extern bool ScreenToClient(IntPtr h, ref Point point);
    [DllImport("user32.dll", EntryPoint="PostMessageW", SetLastError=true)] static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern uint MapVirtualKey(uint code, uint map);
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", SetLastError = true)]
    static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint msg, IntPtr w, IntPtr l, uint flags, uint timeout, out IntPtr result);
}
