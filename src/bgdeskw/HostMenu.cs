using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;

namespace BgDesk;

public sealed partial class HostForm
{
    AreaOverlay? _areaOverlay;
    ToolStripMenuItem? _areasItem;
    bool _showAreas, _displayChanging, _sessionAction;

    void InitializeDesktopMenu()
    {
        var bar = new MenuStrip();
        var desktop = new ToolStripMenuItem("Desktop");
        desktop.DropDownItems.Add("Zoom in", null, (_, _) => ZoomDesktop(120, ViewCenter()));
        desktop.DropDownItems.Add("Zoom out", null, (_, _) => ZoomDesktop(-120, ViewCenter()));
        desktop.DropDownItems.Add("Fit desktop", null, (_, _) => FitDesktop());
        desktop.DropDownItems.Add(new ToolStripSeparator());
        _areasItem = new ToolStripMenuItem("Show work areas") { CheckOnClick = true };
        _areasItem.CheckedChanged += (_, _) => { _showAreas = _areasItem.Checked; UpdateOverlayVisibility(); };
        desktop.DropDownItems.Add(_areasItem);
        var resolutions = new ToolStripMenuItem("Desktop resolution");
        foreach (var preset in DisplaySettings.Presets)
        {
            var selected = preset;
            var item = new ToolStripMenuItem { Tag = preset };
            item.Click += async (_, _) => await ChooseResolution(selected);
            resolutions.DropDownItems.Add(item);
        }
        resolutions.DropDownOpening += (_, _) =>
        {
            var pending = DisplaySettings.Read().Pending;
            foreach (ToolStripMenuItem item in resolutions.DropDownItems)
            {
                var preset = (DisplaySettings.Size)item.Tag!;
                item.Checked = preset.Width == _width && preset.Height == _height;
                item.Text = $"{preset.Width} × {preset.Height} — {preset.Capacity} {(preset.Capacity == 1 ? "area" : "areas")}" + (pending == preset ? " (next restart)" : "");
            }
        };
        desktop.DropDownItems.Add(resolutions);
        desktop.DropDownItems.Add(new ToolStripSeparator());
        desktop.DropDownItems.Add("Reconnect viewer", null, async (_, _) => await ReconnectViewer());
        desktop.DropDownItems.Add("Restart background session…", null, (_, _) => RequestSessionAction(true));
        desktop.DropDownItems.Add("Shut down background session…", null, (_, _) => RequestSessionAction(false));
        bar.Items.Add(desktop);
        MainMenuStrip = bar;
        Controls.Add(bar);
        bar.Dock = DockStyle.Top;
        _viewport.Scroll += (_, _) => PositionAreaOverlay();
        _viewport.Resize += (_, _) => PositionAreaOverlay();
        Move += (_, _) => PositionAreaOverlay();
        Resize += (_, _) => UpdateOverlayVisibility();
    }

    Point ViewCenter() => new(_viewport.ClientSize.Width / 2, _viewport.ClientSize.Height / 2);
    void FitDesktop()
    {
        _fitZoom = Math.Min(1, Math.Min((double)Math.Max(1, _viewport.ClientSize.Width) / _width,
            (double)Math.Max(1, _viewport.ClientSize.Height) / _height));
        _zoom = _fitZoom;
        _rdp.Size = new Size(Math.Max(1, (int)Math.Round(_width * _zoom)), Math.Max(1, (int)Math.Round(_height * _zoom)));
        _viewport.AutoScrollPosition = Point.Empty;
        PositionAreaOverlay();
    }

    void UpdateOverlayVisibility()
    {
        if (!_showAreas || !_peek || WindowState == FormWindowState.Minimized || !IsHandleCreated)
        { _areaOverlay?.Stop(); return; }
        _areaOverlay ??= new AreaOverlay(() => (_zoom, _viewport.AutoScrollPosition));
        PositionAreaOverlay();
        if (!_areaOverlay.Visible) _areaOverlay.Show(this);
        _areaOverlay.Start();
    }
    void PositionAreaOverlay()
    {
        if (_areaOverlay is null || !_showAreas || !_peek || !IsHandleCreated || !_viewport.IsHandleCreated) return;
        _areaOverlay.Bounds = _viewport.RectangleToScreen(_viewport.ClientRectangle);
        _areaOverlay.Invalidate();
    }
    void DisposeDesktopMenu() { _areaOverlay?.Dispose(); }

    async Task ChooseResolution(DisplaySettings.Size selected)
    {
        if (_displayChanging || _sessionAction) return;
        using var dialog = new Form { Text = "Desktop resolution", FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false,
            MinimizeBox = false, StartPosition = FormStartPosition.CenterParent, ClientSize = new Size(470, 190), ShowInTaskbar = false };
        var text = new Label { Dock = DockStyle.Top, Height = 75, Padding = new Padding(14),
            Text = $"{selected.Width} × {selected.Height} supports {selected.Capacity} {(selected.Capacity == 1 ? "work area" : "work areas")}.\nChoose when to apply this change." };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, Padding = new Padding(12), AutoSize = false };
        var choice = 0;
        void AddChoice(string title, int value) { var b = new Button { Text = title, Width = 430, Height = 28 }; b.Click += (_, _) => { choice = value; dialog.Close(); }; buttons.Controls.Add(b); }
        AddChoice("Apply live — keep existing areas when they fit", 1);
        AddChoice("Restart background session now…", 2);
        AddChoice("Apply on next background session restart", 3);
        dialog.Controls.Add(buttons); dialog.Controls.Add(text);
        dialog.ShowDialog(this);
        if (choice == 0) return;
        if (choice == 1) { await ApplyLiveResolution(selected); return; }
        if (choice == 2)
        {
            if (!ConfirmSessionAction(true)) return;
            try { var current = DisplaySettings.Read(); DisplaySettings.Write(new(current.Active, selected)); }
            catch (Exception ex) { ShowProblem("Could not save the resolution", ex.Message); return; }
            BeginSessionAction(true);
            return;
        }
        try { var current = DisplaySettings.Read(); DisplaySettings.Write(new(current.Active, selected)); MessageBox.Show(this, "The resolution will change when the background Windows session is next restarted.", "BgDesk", MessageBoxButtons.OK, MessageBoxIcon.Information); }
        catch (Exception ex) { ShowProblem("Could not save the resolution", ex.Message); }
    }

    async Task ApplyLiveResolution(DisplaySettings.Size selected)
    {
        if (_displayChanging || _sessionAction) return;
        if (selected.Width == _width && selected.Height == _height)
        {
            try
            {
                var current = DisplaySettings.Read();
                if (current.Pending is not null) DisplaySettings.Write(new(selected, null));
                MessageBox.Show(this, current.Pending is null ? "That resolution is already active." : "That resolution is already active; the pending change was cleared.", "BgDesk");
            }
            catch (Exception ex) { ShowProblem("Could not save the resolution", ex.Message); }
            return;
        }
        _displayChanging = true;
        _rdp.Enabled = false;
        using var channel = new ResizeChannel();
        var begun = false; var attempted = false; var accepted = false; var applied = false;
        var oldWidth = _width; var oldHeight = _height;
        try
        {
            var first = await channel.Call(new JsonObject { ["op"] = "layout.begin", ["width"] = selected.Width, ["height"] = selected.Height });
            oldWidth = (int)first["width"]!; oldHeight = (int)first["height"]!; begun = true;
            attempted = true;
            UpdateRdpDisplay(selected.Width, selected.Height);
            accepted = true;
            if (!await WaitDisplay(channel, selected.Width, selected.Height)) throw new TimeoutException("Windows did not confirm the requested resolution.");
            await channel.Call(new JsonObject { ["op"] = "layout.commit" }); begun = false;
            applied = true;
            _width = selected.Width; _height = selected.Height;
            FitDesktop();
            Common.WriteState(_loggedIn ? "logged-in" : "connected", null, _width, _height);
            DisplaySettings.Write(new(selected, null));
            MessageBox.Show(this, "The background desktop resolution changed. Agents should take a fresh screenshot.", "BgDesk", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            var suffix = "";
            if (begun)
            {
                try
                {
                    if (attempted)
                    {
                        var now = await channel.Call(new JsonObject { ["op"] = "ping" });
                        if (accepted || (int?)now["width"] != oldWidth || (int?)now["height"] != oldHeight)
                        {
                            UpdateRdpDisplay(oldWidth, oldHeight);
                            if (!await WaitDisplay(channel, oldWidth, oldHeight)) throw new InvalidOperationException("The old resolution did not return.");
                        }
                    }
                    var result = await channel.Call(new JsonObject { ["op"] = "layout.abort" });
                    if ((bool?)result["restored"] != true) suffix = " The previous resolution could not be verified; restart the background session before continuing.";
                }
                catch { suffix = " The previous resolution could not be verified; restart the background session before continuing."; }
            }
            ShowProblem(applied ? "Resolution changed, but settings could not be saved" : "Could not change the desktop resolution", ex.Message + suffix);
        }
        finally { _rdp.Enabled = true; _displayChanging = false; }
    }

    void UpdateRdpDisplay(int width, int height)
    {
        dynamic control = _rdp.Ocx;
        // Physical dimensions are approximate millimetres at 96 dpi; scale stays at 100%.
        control.UpdateSessionDisplaySettings((uint)width, (uint)height, (uint)Math.Clamp(width * 254 / 960, 10, 10000),
            (uint)Math.Clamp(height * 254 / 960, 10, 10000), 0u, 100u, 100u);
    }
    static async Task<bool> WaitDisplay(ResizeChannel channel, int width, int height)
    {
        var until = DateTime.UtcNow.AddSeconds(12);
        while (DateTime.UtcNow < until)
        {
            var ping = await channel.Call(new JsonObject { ["op"] = "ping" });
            if ((int?)ping["width"] == width && (int?)ping["height"] == height) return true;
            await Task.Delay(250);
        }
        return false;
    }

    sealed class ResizeChannel : IDisposable
    {
        NamedPipeClientStream? _pipe;
        StreamReader? _reader;
        StreamWriter? _writer;
        public async Task<JsonObject> Call(JsonObject request)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            if (_pipe is null)
            {
                _pipe = new NamedPipeClientStream(".", Common.AgentPipe, PipeDirection.InOut, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
                await _pipe.ConnectAsync(timeout.Token);
                _reader = new StreamReader(_pipe, new UTF8Encoding(false), leaveOpen: true);
                _writer = new StreamWriter(_pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
            }
            await _writer!.WriteLineAsync(request.ToJsonString().AsMemory(), timeout.Token);
            var result = JsonNode.Parse(await _reader!.ReadLineAsync(timeout.Token) ?? "")!.AsObject();
            if ((bool?)result["ok"] != true) throw new InvalidOperationException((string?)result["error"] ?? "The background agent rejected the request.");
            return result;
        }
        public void Dispose()
        {
            try { _writer?.Dispose(); } catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
            try { _reader?.Dispose(); } catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
            _pipe?.Dispose();
        }
    }

    async Task ReconnectViewer()
    {
        if (_displayChanging || _sessionAction) return;
        _displayChanging = true;
        try
        {
            dynamic control = _rdp.Ocx;
            if ((int)control.Connected == 0)
            {
                _events?.Disconnect(); _events = null;
                _loggedIn = false;
                Common.WriteState("connecting", null, _width, _height);
                Connect();
            }
            var until = DateTime.UtcNow.AddSeconds(60);
            while (DateTime.UtcNow < until)
            {
                try
                {
                    using var channel = new ResizeChannel();
                    var ping = await channel.Call(new JsonObject { ["op"] = "ping" });
                    if ((int)control.Connected != 0 && Common.WTSGetChildSessionId(out var session) && session != uint.MaxValue && (int?)ping["session"] == (int)session)
                    {
                        MessageBox.Show(this, "The viewer and background agent are connected.", "BgDesk", MessageBoxButtons.OK, MessageBoxIcon.Information);
                        return;
                    }
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidOperationException) { }
                await Task.Delay(500);
            }
            throw new TimeoutException("The viewer or background agent did not reconnect. The existing session was preserved.");
        }
        catch (Exception ex) { ShowProblem("Could not reconnect the viewer", ex.Message); }
        finally { _displayChanging = false; }
    }

    void ScheduleNoticeAcknowledgement(string token)
    {
        var timer = new System.Windows.Forms.Timer { Interval = 500 };
        timer.Tick += (_, _) =>
        {
            if (_closing) { timer.Stop(); timer.Dispose(); return; }
            var gate = DesktopLifecycle.TryEnter();
            if (gate is null) return;
            try { RestartNotice.DeleteIfMatches(token); timer.Stop(); timer.Dispose(); }
            catch { timer.Stop(); timer.Dispose(); }
            finally { DesktopLifecycle.Leave(gate); }
        };
        timer.Start();
    }

    bool ConfirmSessionAction(bool restart) => MessageBox.Show(this,
        $"{(restart ? "Restart" : "Shut down")} the background Windows session? All work areas and their applications will close, and unsaved work may be lost. Codex sessions remain open.",
        "BgDesk", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes;

    void RequestSessionAction(bool restart)
    {
        if (_sessionAction || _displayChanging || !ConfirmSessionAction(restart)) return;
        BeginSessionAction(restart);
    }

    void BeginSessionAction(bool restart)
    {
        if (_sessionAction || _displayChanging) return;
        try
        {
            using var self = System.Diagnostics.Process.GetCurrentProcess();
            var start = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true, WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden };
            foreach (var arg in new[] { "session-action", restart ? "restart" : "shutdown", self.Id.ToString(), self.StartTime.ToUniversalTime().Ticks.ToString() }) start.ArgumentList.Add(arg);
            _sessionAction = true;
            _rdp.Enabled = false;
            var helper = System.Diagnostics.Process.Start(start) ?? throw new IOException("Could not start the session coordinator.");
            helper.Exited += (_, _) =>
            {
                try { if (!IsDisposed && IsHandleCreated) BeginInvoke(() => { _sessionAction = false; _rdp.Enabled = true; }); } catch (InvalidOperationException) { }
                helper.Dispose();
            };
            helper.EnableRaisingEvents = true;
        }
        catch (Exception ex) { _sessionAction = false; _rdp.Enabled = true; ShowProblem("Could not start the session action", ex.Message); }
    }
    void ShowProblem(string title, string message) => MessageBox.Show(this, message, title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
}
