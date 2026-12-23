using System.Globalization;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;

namespace BgDesk;

/// <summary>A view in a layer; source input is relayed without changing the source foreground window.</summary>
internal sealed class WindowView : Form
{
    readonly NamedPipeClientStream _pipe;
    readonly StreamReader _input;
    readonly StreamWriter _output;
    readonly SemaphoreSlim _serial = new(1, 1);
    readonly PictureBox _picture = new() { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom, TabStop = true };
    readonly Label _status = new() { Dock = DockStyle.Top, Height = 24, Text = "Connecting..." };
    readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };
    bool _refreshing;
    bool _inputError;
    readonly bool _browser;

    WindowView(NamedPipeClientStream pipe, int pid)
    {
        _pipe = pipe;
        try { using var source = Process.GetProcessById(pid); _browser = ChromiumFrameRefresh.IsBrowser(source); }
        catch { _browser = false; }
        _input = new StreamReader(pipe, new UTF8Encoding(false), leaveOpen: true);
        _output = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        Text = $"Window view — PID {pid}"; Width = 1000; Height = 700; KeyPreview = true;
        Controls.Add(_picture); Controls.Add(_status);
        _picture.MouseDown += async (_, e) =>
        {
            _picture.Focus();
            if (e.Button != MouseButtons.Left) { _inputError = true; _status.Text = "Only left-click is supported"; return; }
            if (MapPoint(e.Location) is { } p) await Act(new JsonObject { ["op"] = "click", ["x"] = p.X, ["y"] = p.Y });
        };
        _picture.MouseWheel += async (_, e) =>
        {
            if (MapPoint(e.Location) is { } p) await Act(new JsonObject { ["op"] = "scroll", ["x"] = p.X, ["y"] = p.Y, ["delta"] = e.Delta });
        };
        KeyPress += async (_, e) =>
        {
            if (!char.IsControl(e.KeyChar)) { e.Handled = true; await Act(new JsonObject { ["op"] = "text", ["text"] = e.KeyChar.ToString() }); }
        };
        KeyDown += async (_, e) =>
        {
            // Ctrl+V is an explicit paste into this viewer. Read only this
            // background session's clipboard and transfer the text in one
            // scoped browser action, not as individual Enter key presses.
            if (_browser && e.Control && !e.Alt && e.KeyCode == Keys.V)
            {
                e.Handled = true; e.SuppressKeyPress = true;
                try
                {
                    if (Clipboard.ContainsText()) await Act(new JsonObject { ["op"] = "paste_text", ["text"] = Clipboard.GetText() });
                    else { _inputError = true; _status.Text = "No text in the background clipboard"; }
                }
                catch (Exception error) { _inputError = true; _status.Text = "Paste unavailable: " + error.Message; }
                return;
            }
            if ((e.Control || e.Alt || (e.Shift && e.KeyCode == Keys.Enter)) && e.KeyCode is not (Keys.ControlKey or Keys.Menu or Keys.ShiftKey))
            {
                e.Handled = true; e.SuppressKeyPress = true;
                await Act(new JsonObject { ["op"] = "chord", ["key"] = (int)e.KeyCode,
                    ["ctrl"] = e.Control, ["shift"] = e.Shift, ["alt"] = e.Alt });
                return;
            }
            if (e.KeyCode is Keys.Enter or Keys.Tab or Keys.Back or Keys.Delete or Keys.Up or Keys.Down or Keys.Left or Keys.Right or Keys.Home or Keys.End or Keys.PageUp or Keys.PageDown)
            { e.Handled = true; await Act(new JsonObject { ["op"] = "key", ["key"] = (int)e.KeyCode }); }
        };
        _timer.Tick += async (_, _) => await RefreshFrame();
        FormClosed += (_, _) => { _timer.Dispose(); _pipe.Dispose(); _picture.Image?.Dispose(); };
    }

    Point? MapPoint(Point point)
    {
        var image = _picture.Image;
        if (image is null || _picture.ClientSize.Width <= 0 || _picture.ClientSize.Height <= 0) return null;
        var scale = Math.Min((double)_picture.ClientSize.Width / image.Width, (double)_picture.ClientSize.Height / image.Height);
        var left = (_picture.ClientSize.Width - image.Width * scale) / 2;
        var top = (_picture.ClientSize.Height - image.Height * scale) / 2;
        var x = (int)Math.Floor((point.X - left) / scale); var y = (int)Math.Floor((point.Y - top) / scale);
        return x >= 0 && y >= 0 && x < image.Width && y < image.Height ? new Point(x, y) : null;
    }

    async Task<JsonObject> Request(JsonObject request, bool initialFrame = false)
    {
        await _serial.WaitAsync();
        try
        {
            await _output.WriteLineAsync(request.ToJsonString());
            var line = await _input.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(initialFrame ? 75 : 10));
            var response = JsonNode.Parse(line ?? throw new IOException("Window helper disconnected"))!.AsObject();
            if ((string?)response["error"] is { } error) throw new IOException(error);
            return response;
        }
        catch (TimeoutException)
        {
            // A late response must not be consumed by a subsequent input request.
            _pipe.Dispose();
            throw;
        }
        finally { _serial.Release(); }
    }

    async Task RefreshFrame(bool initialFrame = false)
    {
        if (_refreshing || IsDisposed) return;
        _refreshing = true;
        try
        {
            var response = await Request(new JsonObject { ["op"] = "frame" }, initialFrame);
            using var stream = new MemoryStream(Convert.FromBase64String((string)response["png"]!));
            using var decoded = Image.FromStream(stream);
            var bitmap = new Bitmap(decoded);
            if (IsDisposed) { bitmap.Dispose(); return; }
            var previous = _picture.Image; _picture.Image = bitmap; previous?.Dispose();
            if (!_inputError) _status.Text = "Live window — input is posted in the source session";
        }
        catch (Exception error)
        {
            if (!IsDisposed)
            {
                _timer.Stop(); _status.Text = "Window unavailable: " + error.Message;
                var previous = _picture.Image; _picture.Image = null; previous?.Dispose();
            }
        }
        finally { _refreshing = false; }
    }

    async Task Act(JsonObject request)
    {
        try { await Request(request); if (!IsDisposed) { _inputError = false; _status.Text = "Input posted; verify the application response"; } }
        catch (Exception error) { if (!IsDisposed) { _inputError = true; _status.Text = "Input unavailable: " + error.Message; } }
    }

    internal static JsonObject Open(Layer layer, string sourcePipe, int pid, int? sourcePid = null, long? sourceStart = null)
    {
        if (!sourcePipe.StartsWith("bgdesk-window-source-", StringComparison.Ordinal) ||
            !Guid.TryParseExact(sourcePipe["bgdesk-window-source-".Length..], "N", out _)) throw new ArgumentException("Invalid source pipe");
        var startup = "bgdesk-window-ready-" + Guid.NewGuid().ToString("N");
        using var pipe = new NamedPipeServerStream(startup, PipeDirection.In, 1, PipeTransmissionMode.Byte,
            PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var waiting = pipe.WaitForConnectionAsync(timeout.Token);
        var (viewerPid, note) = Layers.Launch(layer, Path.Combine(AppContext.BaseDirectory, "bgdeskw.exe"),
            $"window-view {sourcePipe} {startup} {pid}", null);
        try
        {
            waiting.GetAwaiter().GetResult();
            using var input = new StreamReader(pipe, new UTF8Encoding(false));
            var line = input.ReadLineAsync(timeout.Token).AsTask().GetAwaiter().GetResult();
            var response = JsonNode.Parse(line ?? throw new IOException("Window viewer closed without a status"))!.AsObject();
            if ((string?)response["error"] is { } error) throw new IOException(error);
            if ((bool?)response["ready"] != true || note is not null) throw new IOException(note ?? "Window viewer did not open");
            using var viewer = Process.GetProcessById(viewerPid);
            layer.WindowViewProcesses[viewerPid] = viewer.StartTime.ToUniversalTime().Ticks;
            if (sourcePid is > 0 && sourceStart is > 0)
            {
                layer.WindowViewSources[viewerPid] = (sourcePid.Value, sourceStart.Value);
                Process? helper = null;
                try
                {
                    helper = Process.GetProcessById(sourcePid.Value);
                    if (helper.StartTime.ToUniversalTime().Ticks == sourceStart.Value)
                    {
                        _ = helper.Handle;
                        layer.WindowViewSourceHandles[viewerPid] = helper;
                        helper = null;
                    }
                }
                catch (Exception sourceError) { Diagnostics.Debug("window.source.handle.unavailable", sourceError.HResult); }
                finally { helper?.Dispose(); }
            }
            return new JsonObject { ["pid"] = viewerPid };
        }
        catch (OperationCanceledException) { throw new TimeoutException("Window viewer did not start"); }
    }

    internal static int Run(string source, string startup, string pidText)
    {
        if (!int.TryParse(pidText, NumberStyles.None, CultureInfo.InvariantCulture, out var pid)) return 2;
        using var readyPipe = new NamedPipeClientStream(".", startup, PipeDirection.Out, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
        try
        {
            readyPipe.Connect(10000);
            using var ready = new StreamWriter(readyPipe, new UTF8Encoding(false)) { AutoFlush = true };
            using var sourcePipe = new NamedPipeClientStream(".", source, PipeDirection.InOut, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
            try
            {
                sourcePipe.Connect(15000);
                Application.EnableVisualStyles();
                using var view = new WindowView(sourcePipe, pid);
                view.Shown += async (_, _) =>
                {
                    await view.RefreshFrame(initialFrame: true);
                    if (view.IsDisposed || !readyPipe.IsConnected) return;
                    try
                    {
                        if (view._picture.Image is null)
                        {
                            ready.WriteLine(new JsonObject { ["error"] = view._status.Text }.ToJsonString());
                            view.Close();
                        }
                        else
                        {
                            ready.WriteLine(new JsonObject { ["ready"] = true }.ToJsonString());
                            view._timer.Start();
                        }
                    }
                    catch (IOException) { if (!view.IsDisposed) view.Close(); }
                    catch (ObjectDisposedException) { if (!view.IsDisposed) view.Close(); }
                };
                Application.Run(view);
                return 0;
            }
            catch (Exception error) { if (readyPipe.IsConnected) ready.WriteLine(new JsonObject { ["error"] = error.Message }.ToJsonString()); return 1; }
        }
        catch (Exception) { return 1; }
    }

    internal static JsonObject Close(Layer layer, int pid)
    {
        if (!layer.WindowViewProcesses.TryGetValue(pid, out var start)) throw new InvalidOperationException("Window view is not owned by this layer");
        using var process = Process.GetProcessById(pid);
        if (process.HasExited || process.StartTime.ToUniversalTime().Ticks != start) throw new InvalidOperationException("Window view exited or changed");
        if (!process.CloseMainWindow()) throw new InvalidOperationException("Window view could not be closed");
        if (!process.WaitForExit(10000)) throw new TimeoutException("Window view did not close");
        layer.WindowViewProcesses.Remove(pid);
        return new JsonObject();
    }

    internal static void ConfirmRestored(Layer layer, int pid)
    {
        layer.WindowViewSources.Remove(pid);
        if (layer.WindowViewSourceHandles.Remove(pid, out var helper)) helper.Dispose();
    }

    internal static void Forget(Layer layer)
    {
        foreach (var helper in layer.WindowViewSourceHandles.Values) helper.Dispose();
        layer.WindowViewSourceHandles.Clear();
        layer.WindowViewSources.Clear();
    }

    // The helper is in the regular desktop session. Keep a process handle open until
    // it exits so that a successful return includes its window-restoration result.
    internal static void CloseForArea(Layer layer)
    {
        foreach (var pid in layer.WindowViewProcesses.Keys.Union(layer.WindowViewSources.Keys).ToArray())
        {
            if (!layer.WindowViewSources.TryGetValue(pid, out var source))
                throw new InvalidOperationException("Close the handed-off window view first; its restoration cannot be verified here.");
            var stored = layer.WindowViewSourceHandles.TryGetValue(pid, out var helper);
            if (!stored) helper = Process.GetProcessById(source.Pid);
            try
            {
                if (helper!.StartTime.ToUniversalTime().Ticks != source.Start)
                    throw new InvalidOperationException("The window source helper changed; inspect the original window first.");
                _ = helper.Handle;
                if (!stored) { layer.WindowViewSourceHandles[pid] = helper; stored = true; }
                if (layer.WindowViewProcesses.TryGetValue(pid, out var viewerStart))
                {
                    var running = false;
                    try
                    {
                        using var viewer = Process.GetProcessById(pid);
                        running = !viewer.HasExited && viewer.StartTime.ToUniversalTime().Ticks == viewerStart;
                    }
                    catch (ArgumentException) { }
                    catch (InvalidOperationException) { }
                    if (running) Close(layer, pid);
                    else layer.WindowViewProcesses.Remove(pid);
                }
                if (!helper.WaitForExit(10000) || helper.ExitCode != 0)
                    throw new IOException("The original window's restoration was not confirmed.");
                ConfirmRestored(layer, pid);
            }
            finally { if (!stored) helper?.Dispose(); }
        }
    }

    internal static bool Owns(Layer layer, IntPtr window)
    {
        GetWindowThreadProcessId(window, out var pid);
        if (!layer.WindowViewProcesses.TryGetValue(pid, out var start)) return false;
        try
        {
            using var process = Process.GetProcessById(pid);
            if (!process.HasExited && process.StartTime.ToUniversalTime().Ticks == start) return true;
        }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
        layer.WindowViewProcesses.Remove(pid);
        return false;
    }

    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out int pid);
}
