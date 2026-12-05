using System.Runtime.InteropServices;

namespace BgDesk;

public static class ChildSession
{
    // A child-session ID can remain recorded after logoff; enumerate sessions
    // instead of treating a stale ID as a still-running desktop.
    public static bool TryExists(int session, out bool exists)
    {
        exists = true;
        if (!WTSEnumerateSessions(IntPtr.Zero, 0, 1, out var data, out var count)) return false;
        try
        {
            exists = false;
            for (var i = 0; i < count; i++)
            {
                var entry = Marshal.PtrToStructure<WtsSession>(IntPtr.Add(data, i * Marshal.SizeOf<WtsSession>()));
                if (entry.Id == session && entry.State is not (7 or 8)) { exists = true; break; }
            }
            return true;
        }
        finally { WTSFreeMemory(data); }
    }

    [StructLayout(LayoutKind.Sequential)] struct WtsSession { public int Id; public IntPtr StationName; public int State; }
    [DllImport("wtsapi32.dll", EntryPoint = "WTSEnumerateSessionsW", SetLastError = true)]
    static extern bool WTSEnumerateSessions(IntPtr server, int reserved, int version, out IntPtr sessions, out int count);
    [DllImport("wtsapi32.dll")] static extern void WTSFreeMemory(IntPtr memory);
}
