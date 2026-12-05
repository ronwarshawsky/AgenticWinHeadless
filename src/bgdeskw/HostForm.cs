using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace BgDesk;

[ComImport, Guid("302D8188-0052-4807-806A-362B628F9AC5"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMsRdpExtendedSettings
{
    void put_Property([MarshalAs(UnmanagedType.BStr)] string name, [In] ref object value);
    [return: MarshalAs(UnmanagedType.Struct)]
    object get_Property([MarshalAs(UnmanagedType.BStr)] string name);
}

[ComImport, Guid("336D5562-EFA8-482E-8CB3-C5C0FC7A7DB6"), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
public interface IMsTscAxEvents
{
    [DispId(2)] void OnConnected();
    [DispId(3)] void OnLoginComplete();
    [DispId(4)] void OnDisconnected(int discReason);
    [DispId(10)] void OnFatalError(int errorCode);
    [DispId(22)] void OnLogonError(int error);
}

sealed class RdpAx : AxHost
{
    // MsRdpClient9NotSafeForScripting
    public RdpAx() : base("8b918b82-7985-4c24-89df-c33ad2bbfbcd") { }
    public object Ocx => GetOcx()!;
}

/// <summary>
/// Keeps the child session's display alive. The window stays off-screen (never minimised,
/// because a minimised RDP client suppresses output) unless the user asks to look at it.
/// </summary>
[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
public sealed partial class HostForm : Form, IMsTscAxEvents
{
    static readonly Point Offscreen = new(-32000, -32000);

    int _width, _height;
    readonly bool _applyPending, _showOnStart;
    readonly RdpAx _rdp = new();
    readonly Panel _viewport = new() { Dock = DockStyle.Fill, AutoScroll = true };
    readonly NotifyIcon _tray = new();
    readonly Icon _trayIcon;
    readonly ToolStripMenuItem _toggle = new();
    AxHost.ConnectionPointCookie? _events;
    bool _loggedIn, _peek, _closing;
    double _fitZoom;
    double _zoom;
    readonly MouseHookProc _mouseHookCallback;
    IntPtr _mouseHook;
    (string user, string password)? _unsaved;
    bool _autostartInstalled;
    readonly System.Windows.Forms.Timer _idleTimer = new() { Interval = 5000 };
    readonly TimeSpan _idleTimeout = DesktopLifecycle.IdleTimeout(Environment.GetEnvironmentVariable("BGDESK_IDLE_TIMEOUT_MINUTES"));
    readonly IdleDeadline _idleDeadline;
    bool _checkingIdle;
    Mutex? _shutdownGate;

    public HostForm(int width, int height, bool applyPending = false, bool showOnStart = false)
    {
        _width = width;
        _height = height;
        _applyPending = applyPending;
        _showOnStart = showOnStart;
        _idleDeadline = new IdleDeadline(_idleTimeout);
        Text = "BgDesk";
        FormBorderStyle = FormBorderStyle.Sizable;
        // The live RDP control is kept off-screen when the view is closed. A
        // taskbar button for that off-screen window looks like a stuck window.
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        Location = Offscreen;
        var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 800);
        _fitZoom = Math.Min(1, Math.Min((double)Math.Max(160, area.Width - 80) / width,
            (double)Math.Max(120, area.Height - 100) / height));
        _zoom = _fitZoom;
        ClientSize = new Size(Math.Max(1, (int)Math.Round(width * _zoom)), Math.Max(1, (int)Math.Round(height * _zoom)));
        _rdp.Dock = DockStyle.None;
        _rdp.Size = ClientSize;
        _viewport.Controls.Add(_rdp);
        Controls.Add(_viewport);
        InitializeDesktopMenu();
        _mouseHookCallback = MouseHook;

        _toggle.Click += (_, _) => SetPeek(!_peek);
        var menu = new ContextMenuStrip();
        menu.Items.Add("Open agent workplace", null, (_, _) => OpenWorkplace());
        menu.Items.Add(_toggle);
        menu.Items.Add("Exit", null, (_, _) => Shutdown());
        _trayIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? (Icon)SystemIcons.Application.Clone();
        Icon = _trayIcon;
        _tray.Icon = _trayIcon;
        _tray.Text = "BgDesk";
        _tray.ContextMenuStrip = menu;
        _tray.Visible = true;
        SetPeek(false);
        WebHub.Start();
        if (_idleTimeout > TimeSpan.Zero)
        {
            _idleTimer.Tick += CheckIdle;
            _idleTimer.Start();
        }
    }

    async void CheckIdle(object? sender, EventArgs e)
    {
        if (_checkingIdle) return;
        if (_closing || !_loggedIn || _peek) { _idleDeadline.Reset(); return; }
        _checkingIdle = true;
        try
        {
            if (!Common.WTSGetChildSessionId(out var id) || id == uint.MaxValue) { _idleDeadline.Reset(); return; }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            if (!await DesktopLifecycle.EmptyDesktopAsync((int)id, timeout.Token)) { _idleDeadline.Reset(); return; }
            if (!_idleDeadline.ObserveEmpty(Environment.TickCount64) || DesktopLifecycle.HasLegacyClients()) return;
            var gate = DesktopLifecycle.TryEnter();
            if (gate is null) return;
            var shutdown = false;
            try
            {
                if (_closing || _peek || DesktopLifecycle.HasLegacyClients()) return;
                using var recheck = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                if (!DesktopLifecycle.EmptyDesktopAsync((int)id, recheck.Token).GetAwaiter().GetResult()) { _idleDeadline.Reset(); return; }
                // Keep the mutex owned by the UI thread until process exit. A waiting client then
                // sees an abandoned mutex only after this host has actually stopped.
                Common.WriteState("stopped", "Idle timeout", _width, _height);
                Quit();
                _shutdownGate = gate;
                shutdown = true;
            }
            finally { if (!shutdown) DesktopLifecycle.Leave(gate); }
        }
        catch (Exception ex) { Diagnostics.Debug("host.idle_check.failed", ex.HResult); _idleDeadline.Reset(); } // An unknown session or an unresponsive agent is never treated as idle.
        finally { _checkingIdle = false; }
    }

    static void OpenWorkplace()
    {
        if (Common.WebPort == 0) return;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Common.WebUrl(Common.WebPort)) { UseShellExecute = true }); } catch { }
    }

    protected override bool ShowWithoutActivation => true;

    void SetPeek(bool on)
    {
        _peek = on;
        _toggle.Text = on ? "Hide background desktop" : "Show background desktop";
        if (on)
        {
            var area = Screen.PrimaryScreen!.WorkingArea;
            var x = area.Left + Math.Max(0, (area.Width - Width) / 2);
            var y = area.Top + Math.Max(0, (area.Height - Height) / 2);
            if (IsHandleCreated)
            {
                if (!SetWindowPos(Handle, IntPtr.Zero, x, y, 0, 0, 0x0011))
                    _tray.ShowBalloonTip(3000, "BgDesk", "Could not show the background desktop window.", ToolTipIcon.Warning);
                else
                {
                    Activate(); // This path is reached only when the user explicitly selects Show.
                    StartMouseHook();
                }
            }
            else Location = new Point(x, y);
        }
        else if (IsHandleCreated)
        {
            StopMouseHook();
            if (!SetWindowPos(Handle, IntPtr.Zero, Offscreen.X, Offscreen.Y, 0, 0, 0x0015))
                _tray.ShowBalloonTip(3000, "BgDesk", "Could not hide the background desktop window.", ToolTipIcon.Warning);
        }
        else Location = Offscreen;
        UpdateOverlayVisibility();
    }

    void StartMouseHook()
    {
        if (_mouseHook != IntPtr.Zero) return;
        _mouseHook = SetWindowsHookEx(14, _mouseHookCallback, GetModuleHandle(null), 0);
        if (_mouseHook == IntPtr.Zero)
            _tray.ShowBalloonTip(3000, "BgDesk", "Desktop zoom is unavailable: the mouse hook could not be installed.", ToolTipIcon.Warning);
    }

    void StopMouseHook()
    {
        if (_mouseHook == IntPtr.Zero) return;
        UnhookWindowsHookEx(_mouseHook);
        _mouseHook = IntPtr.Zero;
    }

    IntPtr MouseHook(int code, IntPtr message, IntPtr data)
    {
        if (code == 0 && message.ToInt64() == 0x020a && _peek && IsHandleCreated &&
            GetForegroundWindow() == Handle && (GetAsyncKeyState(0x11)) < 0)
        {
            var mouse = Marshal.PtrToStructure<MouseHookData>(data);
            var target = WindowFromPoint(mouse.Point);
            if (target == Handle || IsChild(Handle, target))
            {
                var delta = unchecked((short)(mouse.MouseData >> 16));
                if (delta != 0)
                {
                    var anchor = _viewport.PointToClient(mouse.Point);
                    BeginInvoke(() => { if (_peek && !IsDisposed) ZoomDesktop(delta, anchor); });
                    return new IntPtr(1);
                }
            }
        }
        return CallNextHookEx(_mouseHook, code, message, data);
    }

    void ZoomDesktop(int delta, Point anchor)
    {
        var next = Math.Clamp(_zoom * Math.Pow(1.15, delta / 120.0), _fitZoom, 1.0);
        var centerX = (-_viewport.AutoScrollPosition.X + anchor.X) / _zoom;
        var centerY = (-_viewport.AutoScrollPosition.Y + anchor.Y) / _zoom;
        _zoom = next;
        _rdp.Size = new Size(Math.Max(1, (int)Math.Round(_width * _zoom)), Math.Max(1, (int)Math.Round(_height * _zoom)));
        _viewport.AutoScrollPosition = new Point(Math.Max(0, (int)Math.Round(centerX * _zoom - anchor.X)),
            Math.Max(0, (int)Math.Round(centerY * _zoom - anchor.Y)));
        PositionAreaOverlay();
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        SetPeek(_showOnStart);
        FitDesktop();
        BeginInvoke(() => { if (!_peek && !IsDisposed) SetPeek(false); });
        Common.WriteState("connecting", null, _width, _height);
        try { Connect(); }
        catch (Exception ex)
        {
            Diagnostics.Failure("host.connect.failed", ex);
            if (_peek) { RemoveAutostart(); Common.WriteState("error", ex.Message, _width, _height); ShowProblem("Could not connect BgDesk", ex.Message); }
            else Fail("connect: " + ex.Message);
        }
    }

    void Connect()
    {
        Diagnostics.Info("host.connect.start");
        dynamic rdp = _rdp.Ocx;
        _events = new AxHost.ConnectionPointCookie(_rdp.Ocx, this, typeof(IMsTscAxEvents));

        rdp.Server = "localhost";
        rdp.DesktopWidth = _width;
        rdp.DesktopHeight = _height;
        rdp.ColorDepth = 32;

        dynamic adv = rdp.AdvancedSettings9;
        Try(() => adv.EnableCredSspSupport = true);
        Try(() => adv.GrabFocusOnConnect = false);
        Try(() => adv.DisplayConnectionBar = false);
        Try(() => adv.SmartSizing = true);
        // The agent desktop keeps its own clipboard and devices; nothing leaks into the user's session.
        Try(() => adv.RedirectClipboard = false);
        Try(() => adv.RedirectDrives = false);
        Try(() => adv.RedirectPrinters = false);
        Try(() => adv.RedirectSmartCards = false);
        Try(() => rdp.SecuredSettings3.AudioRedirectionMode = 2);
        Try(() => rdp.SecuredSettings3.KeyboardHookMode = 0);

        object yes = true;
        ((IMsRdpExtendedSettings)_rdp.Ocx).put_Property("ConnectToChildSession", ref yes);

        var cred = Cred.Read();
        if (cred is null)
        {
            Common.WriteState("credentials", null, _width, _height);
            cred = Cred.Prompt($"{Environment.MachineName}\\{Environment.UserName}");
            if (cred is null) throw new OperationCanceledException("credential prompt cancelled");
            _unsaved = cred;
            Common.WriteState("connecting", null, _width, _height);
        }
        var (user, password) = cred.Value;
        var slash = user.IndexOf('\\');
        rdp.Domain = slash >= 0 ? user[..slash] : Environment.MachineName;
        rdp.UserName = slash >= 0 ? user[(slash + 1)..] : user;
        adv.ClearTextPassword = password;

        // userinit runs the logon script as soon as the child session logs on, well before Explorer gets
        // to the Run keys. Both entries are removed again once the agent answers.
        var command = $"\"{Application.ExecutablePath}\" agent";
        using (var env = Registry.CurrentUser.CreateSubKey(Common.LogonScriptKey))
        using (var run = Registry.CurrentUser.CreateSubKey(Common.AutostartKey))
            StartupEntries.Install(env, run, command);
        _autostartInstalled = true;

        // HKCU is shared with the child session, so its "startup already processed" markers can be written from
        // here before its Explorer starts; the user's startup apps are then not launched a second time.
        var markers = new System.Windows.Forms.Timer { Interval = 50 };
        var ticks = 0;
        markers.Tick += (_, _) =>
        {
            if (++ticks > 1200 || _closing) { markers.Stop(); return; }
            if (!Common.WTSGetChildSessionId(out var id) || id == uint.MaxValue) return;
            foreach (var marker in new[] { "StartupHasBeenRun", "RunStuffHasBeenRun" })
                Try(() => Registry.CurrentUser.CreateSubKey($@"{Common.SessionInfoKey}\{id}\{marker}", RegistryKeyPermissionCheck.Default, RegistryOptions.Volatile)?.Dispose());
            if (_loggedIn) markers.Stop();
        };
        markers.Start();

        rdp.Connect();
        Diagnostics.Debug("host.connect.invoked");

        // The agent answering is the proof that the session is up; the autostart entries have then done their job.
        var poll = new System.Windows.Forms.Timer { Interval = 500 };
        poll.Tick += (_, _) =>
        {
            if (_closing) { poll.Stop(); return; }
            if (!AgentClient.Reachable(100)) return;
            // An agent of a session that is still logging off can answer too; only this session's counts. Removing
            // the autostart entries on its word would leave this session without an agent.
            if (!Common.WTSGetChildSessionId(out var id) || id == uint.MaxValue) return;
            try
            {
                using var client = new AgentClient();
                var ping = client.Call(new JsonObject { ["op"] = "ping" }, 300);
                if ((int?)ping["session"] != (int)id) return;
                if (_applyPending && (int?)ping["width"] == _width && (int?)ping["height"] == _height
                    && DisplaySettings.Preset(_width, _height) is { } selected)
                {
                    var settings = DisplaySettings.Read();
                    if (settings.Pending == selected) Try(() => DisplaySettings.Write(new(selected, null)));
                }
                if ((string?)ping["restartToken"] is { Length: > 0 } token) ScheduleNoticeAcknowledgement(token);
            }
            catch { return; }
            poll.Stop();
            LoggedIn();
            RemoveAutostart();
        };
        poll.Start();
    }

    static void Try(Action a) { try { a(); } catch { } }

    public void OnConnected() { Diagnostics.Info("host.connected"); Common.WriteState("connected", null, _width, _height); }

    public void OnLoginComplete() => LoggedIn();

    /// <summary>
    /// The session is usable. Remote Desktop does not always say so (a logon that had to wait for another
    /// one to finish reports a logon notice instead), so this is also called once the agent answers.
    /// </summary>
    void LoggedIn()
    {
        if (_loggedIn) return;
        _loggedIn = true;
        Diagnostics.Info("host.logged_in");
        // Only a password that actually logged on is kept.
        if (_unsaved is { } c) { Try(() => Cred.Write(c.user, c.password)); _unsaved = null; }
        Common.WriteState("logged-in", null, _width, _height);
    }
    void RemoveAutostart()
    {
        if (!_autostartInstalled) return;
        var ours = $"\"{Application.ExecutablePath}\" agent";
        Try(() => { using var key = Registry.CurrentUser.OpenSubKey(Common.AutostartKey, true); StartupEntries.RemoveIfOurs(key, Common.AutostartValue, ours); });
        Try(() => { using var key = Registry.CurrentUser.OpenSubKey(Common.LogonScriptKey, true); StartupEntries.RemoveIfOurs(key, Common.LogonScriptValue, ours); });
    }

    public void OnDisconnected(int discReason)
    {
        if (_closing) return;
        Diagnostics.Info("host.disconnected.reason", discReason);
        string text = "";
        try
        {
            dynamic rdp = _rdp.Ocx;
            int ext = (int)rdp.ExtendedDisconnectReason;
            Diagnostics.Info("host.disconnected.extended", ext);
            text = $"{(string)rdp.GetErrorDescription((uint)discReason, (uint)ext)} (reason {discReason}, extended {ext})";
        }
        catch { text = $"reason {discReason}"; }
        if (_sessionAction) { Common.WriteState("disconnected", text, _width, _height); Quit(); }
        else if (_peek)
        {
            _loggedIn = false;
            Common.WriteState("disconnected", text, _width, _height);
            BeginInvoke(() => { if (!_closing && _peek) ShowProblem("BgDesk disconnected", text + " Use Desktop → Reconnect viewer to retry."); });
        }
        else if (_loggedIn) { Common.WriteState("disconnected", text, _width, _height); Quit(); }
        else
        {
            // Forget saved credentials only when Remote Desktop actually reports a logon failure.
            if (_unsaved is null && CredentialFailure.ShouldForgetSaved(discReason)) Cred.Delete();
            Fail(text);
        }
    }

    public void OnFatalError(int errorCode)
    {
        Diagnostics.Info("host.fatal.code", errorCode);
        if (_peek && !_sessionAction) { _loggedIn = false; Common.WriteState("error", $"fatal error {errorCode}", _width, _height); ShowProblem("BgDesk connection failed", $"Windows reported error {errorCode}. Use Desktop → Reconnect viewer to retry."); }
        else Fail($"fatal error {errorCode}");
    }

    // A notice from the logon, not necessarily a failure (for example, having to wait for an earlier
    // session to finish logging off). A real failure ends in OnDisconnected.
    public void OnLogonError(int error)
    {
        Diagnostics.Info("host.logon.notice", error);
        if (!_loggedIn) Common.WriteState("connected", $"logon notice {error}", _width, _height);
    }

    void Fail(string detail)
    {
        Diagnostics.Failure("host.failed");
        Common.WriteState("error", detail, _width, _height);
        Quit();
    }

    /// <summary>Tray exit: log the child session off so nothing keeps running without a display.</summary>
    void Shutdown()
    {
        try
        {
            using var c = new AgentClient();
            c.Call(new JsonObject { ["op"] = "logoff" }, 500);
        }
        catch { }
        Common.WriteState("stopped", null, _width, _height);
        Quit();
    }

    void Quit()
    {
        if (_closing) return;
        Diagnostics.Info("host.stop");
        _closing = true;
        WebHub.Stop();
        RemoveAutostart();
        _tray.Visible = false;
        BeginInvoke(() =>
        {
            try { ((dynamic)_rdp.Ocx).Disconnect(); } catch { }
            Application.Exit();
        });
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // Closing the peek window only hides it; the desktop keeps running.
        if (!_closing && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            SetPeek(false);
            return;
        }
        base.OnFormClosing(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        DisposeDesktopMenu();
        StopMouseHook();
        _tray.Dispose();
        _trayIcon.Dispose();
        base.OnFormClosed(e);
    }

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] static extern bool IsChild(IntPtr parent, IntPtr child);
    [StructLayout(LayoutKind.Sequential)] struct MouseHookData
    {
        public Point Point;
        public uint MouseData, Flags, Time;
        public UIntPtr ExtraInfo;
    }
    delegate IntPtr MouseHookProc(int code, IntPtr message, IntPtr data);
    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SetWindowsHookEx(int id, MouseHookProc callback, IntPtr module, uint thread);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Point point);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string? name);
}
