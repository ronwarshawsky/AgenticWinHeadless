using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace BgDesk;

// Keeps the original window in its source session, but outside the visible desktop.
// A separate watcher restores its saved placement if the source helper dies.
internal sealed class WindowHandoff : IDisposable
{
    readonly IntPtr _window;
    readonly Placement _original;
    readonly Point _originalPosition;
    readonly Point _parked;
    readonly Mutex _mutex;
    readonly Process _watcher;

    WindowHandoff(IntPtr window, Placement original, Point originalPosition, Point parked, Mutex mutex, Process watcher)
        => (_window, _original, _originalPosition, _parked, _mutex, _watcher) = (window, original, originalPosition, parked, mutex, watcher);

    internal static WindowHandoff Begin(Process target, IntPtr window, IntPtr preferredForeground = default)
    {
        var mutex = new Mutex(true, $@"Local\agenticwinheadless-handoff-{target.Id}-{target.StartTime.ToUniversalTime().Ticks}-{window.ToInt64()}", out var acquired);
        if (!acquired) { mutex.Dispose(); throw new InvalidOperationException("This window already has a background handoff"); }
        Process? watcher = null;
        var original = new Placement { length = Marshal.SizeOf<Placement>() };
        var originalPosition = Point.Empty;
        var altered = false;
        try
        {
            if (!GetWindowPlacement(window, ref original) || !GetWindowRect(window, out var bounds)) throw new InvalidOperationException("Cannot read the original window placement");
            originalPosition = new Point(bounds.left, bounds.top);
            var screen = SystemInformation.VirtualScreen;
            var x = (long)screen.Left - (bounds.right - bounds.left) - 512;
            if (x < -32768 || x > 32767) throw new InvalidOperationException("Cannot park this window outside the visible desktop");
            var parked = new Point((int)x, screen.Top);
            using var self = Process.GetCurrentProcess();
            watcher = Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, ArgumentList = { "window-handoff-watch" } })
                ?? throw new IOException("Cannot start window recovery");
            watcher.StandardInput.WriteLine(new JsonObject { ["owner_pid"] = self.Id, ["owner_start"] = self.StartTime.ToUniversalTime().Ticks,
                ["target_pid"] = target.Id, ["target_start"] = target.StartTime.ToUniversalTime().Ticks, ["hwnd"] = window.ToInt64(),
                ["x"] = parked.X, ["y"] = parked.Y, ["original_x"] = bounds.left, ["original_y"] = bounds.top, ["show"] = original.showCmd, ["flags"] = original.flags,
                ["min_x"] = original.min.X, ["min_y"] = original.min.Y, ["max_x"] = original.max.X, ["max_y"] = original.max.Y,
                ["left"] = original.normal.left, ["top"] = original.normal.top, ["right"] = original.normal.right, ["bottom"] = original.normal.bottom }.ToJsonString());
            watcher.StandardInput.Close();
            if (watcher.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult() != "ready" || watcher.HasExited)
                throw new IOException("Window recovery did not start");
            // Chrome's consent dialog can reactivate the browser. Release focus while it is
            // still visible; Windows may refuse activation transfers from a parked window.
            if (HasSourceForeground(window) && !MoveForegroundAway(window, screen, preferredForeground))
                throw new InvalidOperationException("Could not release keyboard focus from the handed-off application");
            if (original.showCmd == 3) { ShowWindow(window, 4); altered = true; } // Restore without activation.
            var moved = SetWindowPos(window, IntPtr.Zero, parked.X, parked.Y, 0, 0, 0x0001 | 0x0004 | 0x0010);
            altered |= moved;
            if (!moved ||
                !GetWindowRect(window, out var after) || after.left != parked.X || after.top != parked.Y || screen.IntersectsWith(Rectangle.FromLTRB(after.left, after.top, after.right, after.bottom)))
                throw new InvalidOperationException("The application could not be moved out of the visible desktop");
            if (HasSourceForeground(window) && !MoveForegroundAway(window, screen, preferredForeground))
                throw new InvalidOperationException("Could not release keyboard focus from the handed-off application");
            if (IsCloaked(window)) throw new InvalidOperationException("The handed-off window is on an inactive virtual desktop; select its original desktop and retry");
            return new WindowHandoff(window, original, originalPosition, parked, mutex, watcher);
        }
        catch
        {
            if (altered)
            {
                if (original.showCmd == 3) SetWindowPlacement(window, ref original);
                else SetWindowPos(window, IntPtr.Zero, originalPosition.X, originalPosition.Y, 0, 0, 0x0001 | 0x0004 | 0x0010);
            }
            watcher?.Dispose(); mutex.ReleaseMutex(); mutex.Dispose(); throw;
        }
    }

    public void Dispose()
    {
        try { if (!Restore(_window, _parked, _original, _originalPosition)) throw new IOException("Could not restore the application window"); }
        finally { _watcher.Dispose(); _mutex.ReleaseMutex(); _mutex.Dispose(); }
    }

    internal void EnsureParked()
    {
        if (!IsWindow(_window) || !GetWindowRect(_window, out var current) || current.left != _parked.X || current.top != _parked.Y ||
            SystemInformation.VirtualScreen.IntersectsWith(Rectangle.FromLTRB(current.left, current.top, current.right, current.bottom)))
            throw new InvalidOperationException("The source window moved during handoff; return control and start again");
    }

    // A posted input can asynchronously activate the off-screen application.
    // Only return focus to the exact window that held it immediately before
    // that background operation; never search another desktop or unrelated
    // window in this recovery path.
    internal bool RestoreForegroundAfterOwnInput(IntPtr previous, uint inputTick)
    {
        EnsureParked();
        if (!HasSourceForeground(_window)) return true;
        if (previous == IntPtr.Zero || previous == _window ||
            !TryLastRealInput(out var now) || now != inputTick) return false;
        return MoveForegroundAway(_window, SystemInformation.VirtualScreen, previous, allowAlternates: false, requiredInputTick: inputTick);
    }

    internal static bool TryLastRealInput(out uint tick)
    {
        var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        tick = 0;
        if (!GetLastInputInfo(ref info)) return false;
        tick = info.Time;
        return true;
    }
    [StructLayout(LayoutKind.Sequential)] struct LastInputInfo { public uint Size, Time; }
    [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LastInputInfo info);
    static bool Restore(IntPtr window, Point parked, Placement original, Point originalPosition)
    {
        if (!IsWindow(window)) return true;
        if (!GetWindowRect(window, out var current)) return false;
        if (current.left == parked.X && current.top == parked.Y)
        {
            if (original.showCmd == 3) return SetWindowPlacement(window, ref original);
            return SetWindowPos(window, IntPtr.Zero, originalPosition.X, originalPosition.Y, 0, 0, 0x0001 | 0x0004 | 0x0010) &&
                GetWindowRect(window, out var restored) && restored.left == originalPosition.X && restored.top == originalPosition.Y;
        }
        // Do not override a user's move. If it is still offscreen, surface the failure.
        return SystemInformation.VirtualScreen.IntersectsWith(Rectangle.FromLTRB(current.left, current.top, current.right, current.bottom));
    }

    internal static int Watch()
    {
        try
        {
            var q = JsonNode.Parse(Console.In.ReadLine() ?? "")!.AsObject();
            using var owner = Process.GetProcessById((int)q["owner_pid"]!);
            using var target = Process.GetProcessById((int)q["target_pid"]!);
            using var self = Process.GetCurrentProcess();
            if (owner.SessionId != self.SessionId || target.SessionId != self.SessionId || owner.HasExited || target.HasExited ||
                owner.StartTime.ToUniversalTime().Ticks != (long)q["owner_start"]! || target.StartTime.ToUniversalTime().Ticks != (long)q["target_start"]!) return 2;
            var window = new IntPtr((long)q["hwnd"]!);
            GetWindowThreadProcessId(window, out var pid);
            if (pid != target.Id) return 2;
            var original = new Placement { length = Marshal.SizeOf<Placement>(), flags = (int)q["flags"]!, showCmd = (int)q["show"]!,
                min = new Point((int)q["min_x"]!, (int)q["min_y"]!), max = new Point((int)q["max_x"]!, (int)q["max_y"]!),
                normal = new Rect { left = (int)q["left"]!, top = (int)q["top"]!, right = (int)q["right"]!, bottom = (int)q["bottom"]! } };
            var parked = new Point((int)q["x"]!, (int)q["y"]!);
            var originalPosition = new Point((int)q["original_x"]!, (int)q["original_y"]!);
            _ = owner.Handle; _ = target.Handle;
            Console.Out.WriteLine("ready"); Console.Out.Flush();
            owner.WaitForExit();
            target.Refresh();
            if (!target.HasExited && target.StartTime.ToUniversalTime().Ticks == (long)q["target_start"]!)
            {
                GetWindowThreadProcessId(window, out pid);
                if (pid == target.Id) Restore(window, parked, original, originalPosition);
            }
            return 0;
        }
        catch (Exception) { return 1; }
    }

    // IsWindowVisible is also true for windows on a different virtual desktop.
    // Never activate one: Windows would switch the user's desktop and cloak the source.
    static bool IsCloaked(IntPtr hwnd) => DwmGetWindowAttribute(hwnd, 14, out var cloaked, sizeof(int)) != 0 || cloaked != 0;

    static bool HasSourceForeground(IntPtr source)
    {
        var foreground = GetForegroundWindow();
        return foreground == source || (foreground != IntPtr.Zero && GetAncestor(foreground, 3) == source);
    }

    static bool MoveForegroundAway(IntPtr source, Rectangle screen, IntPtr preferred, bool allowAlternates = true, uint? requiredInputTick = null)
    {
        if (!HasSourceForeground(source)) return true;
        bool Eligible(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || hwnd == source || GetAncestor(hwnd, 3) == source ||
                !IsWindow(hwnd) || !IsWindowVisible(hwnd) || !IsWindowEnabled(hwnd) || IsIconic(hwnd) || IsCloaked(hwnd) ||
                GetWindow(hwnd, 4) != IntPtr.Zero || !GetWindowRect(hwnd, out var r)) return false;
            return screen.IntersectsWith(Rectangle.FromLTRB(r.left, r.top, r.right, r.bottom));
        }
        var candidates = new List<IntPtr>();
        if (Eligible(preferred)) candidates.Add(preferred);
        if (allowAlternates) EnumWindows((hwnd, _) =>
        {
            if (Eligible(hwnd) && !candidates.Contains(hwnd)) candidates.Add(hwnd);
            return true;
        }, IntPtr.Zero);

        bool Confirm()
        {
            // Foreground activation can be asynchronous across application threads.
            for (var i = 0; i < 5; i++)
            {
                if (GetForegroundWindow() != IntPtr.Zero && !HasSourceForeground(source)) return true;
                Thread.Sleep(30);
            }
            return false;
        }

        bool UserInputUnchanged() => requiredInputTick is null ||
            TryLastRealInput(out var tick) && tick == requiredInputTick;
        foreach (var next in candidates.Take(8))
        {
            if (!HasSourceForeground(source)) return true;
            if (!Eligible(next)) continue;
            if (!UserInputUnchanged()) return false;
            SetForegroundWindow(next);
            if (Confirm()) return true;
            var current = GetCurrentThreadId();
            var active = GetWindowThreadProcessId(GetForegroundWindow(), out _);
            var destination = GetWindowThreadProcessId(next, out _);
            var attachedActive = active != 0 && active != current && AttachThreadInput(current, active, true);
            var attachedDestination = destination != 0 && destination != current && destination != active &&
                AttachThreadInput(current, destination, true);
            try { if (UserInputUnchanged()) SetForegroundWindow(next); }
            finally
            {
                if (attachedDestination) AttachThreadInput(current, destination, false);
                if (attachedActive) AttachThreadInput(current, active, false);
            }
            if (Confirm()) return true;
        }
        return !HasSourceForeground(source) && GetForegroundWindow() != IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)] struct Rect { public int left, top, right, bottom; }
    [StructLayout(LayoutKind.Sequential)] struct Placement { public int length, flags, showCmd; public Point min, max; public Rect normal; }
    delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr data);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc callback, IntPtr data);
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool IsWindowEnabled(IntPtr hwnd);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr hwnd, uint command);
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll")] static extern bool GetWindowPlacement(IntPtr hwnd, ref Placement placement);
    [DllImport("user32.dll")] static extern bool SetWindowPlacement(IntPtr hwnd, ref Placement placement);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hwnd, int command);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out int pid);
    [DllImport("user32.dll")] static extern bool AttachThreadInput(uint attach, uint target, bool attachInput);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
}
