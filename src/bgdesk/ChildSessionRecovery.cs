using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json.Nodes;

namespace BgDesk;

// Reconnect only; never log off a session or close its applications during recovery.
static class ChildSessionRecovery
{
    const int Disconnected = 4;
    const int MinIdleMilliseconds = 5 * 60 * 1000;

    public static void EnsureSafe(uint id, int disconnectWaitMs = 10000)
    {
        var user = QueryString(id, 5); // WTSUserName
        var domain = QueryString(id, 7); // WTSDomainName
        var current = WindowsIdentity.GetCurrent().Name;
        var owner = string.IsNullOrEmpty(domain) ? user : domain + "\\" + user;
        if (!string.Equals(owner, current, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The existing child session is active or belongs to another user; it was preserved.");

        // RDP may still report Active for a few seconds after the host process exits.
        var until = Environment.TickCount64 + Math.Max(0, disconnectWaitMs);
        while (QueryInt(id, 8) != Disconnected)
        {
            if (Environment.TickCount64 >= until)
                throw new InvalidOperationException("The existing child session is active or belongs to another user; it was preserved.");
            Thread.Sleep(200);
        }

        using var client = new AgentClient();
        JsonObject ping;
        try { ping = client.Call(new JsonObject { ["op"] = "ping" }, 300); }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("The existing background agent's activity cannot be verified; the session was preserved.", ex);
        }
        if ((bool?)ping["ok"] != true || (long?)ping["session"] != id)
            throw new InvalidOperationException("The existing background agent does not match the child session; it was preserved.");
        var overview = client.Call(new JsonObject { ["op"] = "workplace.layers" });
        if ((bool?)overview["ok"] != true || overview["layers"] is not JsonArray layers || !LayersIdle(layers))
            throw new InvalidOperationException("The existing background desktop is in use or its activity cannot be verified; it was preserved.");
    }

    internal static bool LayersIdle(JsonArray layers) => layers.All(node =>
        node is JsonObject layer && (string?)layer["state"] == "idle" &&
        (long?)layer["lastAgoMs"] is long age && age >= MinIdleMilliseconds);

    static int QueryInt(uint id, int info)
    {
        var ptr = Query(id, info, out var bytes);
        try { return bytes >= sizeof(int) ? Marshal.ReadInt32(ptr) : throw new InvalidOperationException("Invalid session state."); }
        finally { WTSFreeMemory(ptr); }
    }

    static string QueryString(uint id, int info)
    {
        var ptr = Query(id, info, out _);
        try { return Marshal.PtrToStringUni(ptr) ?? ""; }
        finally { WTSFreeMemory(ptr); }
    }

    static IntPtr Query(uint id, int info, out int bytes)
    {
        if (!WTSQuerySessionInformation(IntPtr.Zero, id, info, out var ptr, out bytes))
            throw new InvalidOperationException("Could not verify the existing child session; it was preserved.");
        return ptr;
    }

    [DllImport("wtsapi32.dll", EntryPoint = "WTSQuerySessionInformationW", SetLastError = true)]
    static extern bool WTSQuerySessionInformation(IntPtr server, uint session, int info, out IntPtr buffer, out int bytes);
    [DllImport("wtsapi32.dll")]
    static extern void WTSFreeMemory(IntPtr buffer);
}
