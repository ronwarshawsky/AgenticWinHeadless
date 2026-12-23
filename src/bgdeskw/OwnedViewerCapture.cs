using System.Diagnostics;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace BgDesk;

/// <summary>Handoff views must never fall back to screen pixels belonging to another window.</summary>
internal static class OwnedViewerCapture
{
    internal static bool IsOwned(Layer layer, IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !IsWindowVisible(hwnd) || IsIconic(hwnd) ||
            GetWindowThreadProcessId(hwnd, out var pid) == 0 ||
            !layer.WindowViewProcesses.TryGetValue((int)pid, out var start)) return false;
        try
        {
            using var process = Process.GetProcessById((int)pid);
            return !process.HasExited && process.StartTime.ToUniversalTime().Ticks == start &&
                process.SessionId == Process.GetCurrentProcess().SessionId;
        }
        catch { return false; }
    }

    internal static void Capture(Layer layer, Graphics canvas)
    {
        // Compose only view windows owned by this exact layer; leave all other pixels blank.
        // PrintWindow addresses a HWND, not whatever happens to overlap its screen rectangle.
        var owned = Virtual.AppWindows().Where(hwnd => IsOwned(layer, hwnd)).ToList();
        if (owned.Count == 0) throw new InvalidOperationException("The selected window viewer is unavailable");
        canvas.Clear(Color.FromArgb(32, 34, 40));
        foreach (var hwnd in owned.AsEnumerable().Reverse())
        {
            if (!TryBounds(layer, hwnd, out var bounds))
                throw new InvalidOperationException("The selected window viewer is outside its assigned work area");
            using var frame = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(frame))
            {
                g.Clear(Color.Black);
                var hdc = g.GetHdc();
                try
                {
                    if (!PrintWindow(hwnd, hdc, 0))
                        throw new IOException("The selected window viewer could not be captured");
                }
                finally { g.ReleaseHdc(hdc); }
            }
            if (!TryBounds(layer, hwnd, out var after) || after != bounds)
                throw new IOException("The selected window viewer changed during capture");
            canvas.DrawImageUnscaled(frame, bounds.Left - layer.Tile.X, bounds.Top - layer.Tile.Y);
        }
    }

    // The isolated image is composed independently of unrelated windows. When the
    // caller selects a point in it, raise exactly that verified viewer within the
    // background layer (never the source window). Re-check normal hit testing;
    // an actual overlay, changed bounds or ambiguous viewer still fails closed.
    internal static void PrepareInput(Layer layer, IReadOnlyList<Point> points, bool keyboard, bool realKeyboard = false)
    {
        if (layer.WindowViewProcesses.Count == 0) return;
        var viewers = Virtual.AppWindows().Where(w => TryBounds(layer, w, out _)).ToList();
        IntPtr selected = IntPtr.Zero;
        if (points.Count > 0)
        {
            selected = viewers.FirstOrDefault(w => TryBounds(layer, w, out var bounds) && bounds.Contains(points[0]));
            if (selected == IntPtr.Zero || points.Any(p => !TryBounds(layer, selected, out var bounds) || !bounds.Contains(p)))
                throw new InvalidOperationException("Input would leave the selected viewer; no input was sent");
        }
        else if (keyboard)
        {
            selected = viewers.Contains(layer.VirtualTop) ? layer.VirtualTop :
                viewers.Contains(layer.LastForeground) ? layer.LastForeground :
                viewers.Count == 1 ? viewers[0] : IntPtr.Zero;
            if (selected == IntPtr.Zero)
                throw new InvalidOperationException("No unambiguous active viewer; no input was sent");
        }
        else return;
        if (!TryBounds(layer, selected, out _))
            throw new InvalidOperationException("Viewer changed; no input was sent");
        if (points.Any(p => Virtual.TopLevelAt(p) != selected) || keyboard && Virtual.TopOfZOrder() != selected)
        {
            // A previously covered viewer must become the actual target before
            // the existing dispatch routines may use it.
            Virtual.Place(selected, IntPtr.Zero);
        }
        if (!TryBounds(layer, selected, out _) ||
            points.Any(p => Virtual.TopLevelAt(p) != selected) ||
            keyboard && Virtual.TopOfZOrder() != selected)
            throw new InvalidOperationException("The selected viewer is not the visible input target; no input was sent");
        if (keyboard)
        {
            if (realKeyboard)
            {
                if (GetForegroundWindow() != selected) Virtual.Activate(selected);
                if (GetForegroundWindow() != selected || !TryBounds(layer, selected, out _))
                    throw new InvalidOperationException("The selected viewer does not have keyboard focus; no input was sent");
            }
            // Don't retain a target from a different application.
            if (layer.VirtualTop != selected || layer.LastTarget != IntPtr.Zero && GetAncestor(layer.LastTarget, 2) != selected) layer.LastTarget = IntPtr.Zero;
            layer.VirtualTop = selected;
        }
    }

    static bool TryBounds(Layer layer, IntPtr hwnd, out Rectangle bounds)
    {
        bounds = Rectangle.Empty;
        if (!IsOwned(layer, hwnd) || !GetWindowRect(hwnd, out var r) ||
            DwmGetWindowAttribute(hwnd, 14, out var cloaked, sizeof(int)) != 0 || cloaked != 0) return false;
        bounds = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
        return bounds.Width > 0 && bounds.Height > 0 && layer.Tile.Contains(bounds);
    }

    [StructLayout(LayoutKind.Sequential)] struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out int value, int size);
}
