using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;

namespace BgDesk;

public sealed class IdleDeadline(TimeSpan timeout)
{
    long? _since;
    public void Reset() => _since = null;
    public bool ObserveEmpty(long now)
    {
        _since ??= now;
        return timeout > TimeSpan.Zero && now - _since >= timeout.TotalMilliseconds;
    }
}

// The gate covers host start/stop and the creation of a new layer, not ongoing work on existing layers.
public static class DesktopLifecycle
{
    const string GateName = @"Local\bgdesk-desktop-lifecycle";
    const string CapabilityPrefix = @"Local\bgdesk-idle-aware-";

    public static Mutex Enter()
    {
        var gate = new Mutex(false, GateName);
        try { gate.WaitOne(); }
        catch (AbandonedMutexException) { }
        return gate;
    }

    public static void Leave(Mutex gate) { gate.ReleaseMutex(); gate.Dispose(); }
    public static Mutex? TryEnter()
    {
        var gate = new Mutex(false, GateName);
        try { if (gate.WaitOne(0)) return gate; }
        catch (AbandonedMutexException) { return gate; }
        gate.Dispose();
        return null;
    }
    public static EventWaitHandle RegisterClient() => new(false, EventResetMode.ManualReset, CapabilityPrefix + Environment.ProcessId);

    public static bool HasLegacyClients()
    {
        using var self = Process.GetCurrentProcess();
        foreach (var process in Process.GetProcessesByName("bgdesk"))
        {
            using (process)
            {
                try
                {
                    if (process.HasExited || process.SessionId != self.SessionId) continue;
                    if (!EventWaitHandle.TryOpenExisting(CapabilityPrefix + process.Id, out var marker)) return true;
                    marker.Dispose();
                }
                catch { return true; }
            }
        }
        return false;
    }

    public static TimeSpan IdleTimeout(string? text)
    {
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var minutes) ||
            !double.IsFinite(minutes) || minutes < 0 || minutes > 1440) minutes = 10;
        return TimeSpan.FromMinutes(minutes);
    }

    public static async Task<bool> EmptyDesktopAsync(int expectedSession, CancellationToken cancel)
    {
        using var pipe = new NamedPipeClientStream(".", Common.AgentPipe, PipeDirection.InOut, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
        await pipe.ConnectAsync(cancel).ConfigureAwait(false);
        using var reader = new StreamReader(pipe, new UTF8Encoding(false), leaveOpen: true);
        using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
        await writer.WriteLineAsync("{\"op\":\"ping\"}".AsMemory(), cancel).ConfigureAwait(false);
        var ping = JsonNode.Parse(await reader.ReadLineAsync(cancel).ConfigureAwait(false) ?? "") as JsonObject;
        return (bool?)ping?["ok"] == true && (int?)ping?["session"] == expectedSession &&
            ping?["layers"] is JsonArray layers && layers.Count == 0;
    }
}
