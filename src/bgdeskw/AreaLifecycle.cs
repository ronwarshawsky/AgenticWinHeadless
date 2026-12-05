using System.Collections.Concurrent;
using System.Text.Json.Nodes;

namespace BgDesk;

// Coordinates operator lifecycle requests with work already admitted for the same area.
static class AreaLifecycle
{
    sealed class State
    {
        public readonly ReaderWriterLockSlim Lock = new(LockRecursionPolicy.SupportsRecursion);
        public bool NeedsScreenshot;
        public bool ReconnectNoticePending;
        public bool CleanupFailed;
        public string? Notice;
    }

    static readonly RestartNotice.Marker? RestartMarker = RestartNotice.Read();
    static readonly (bool All, HashSet<string> Keys) Reconnect = LoadReconnectKeys();
    internal static string? RestartToken => RestartMarker?.Token;

    static (bool All, HashSet<string> Keys) LoadReconnectKeys()
    {
        var current = ParseReconnectKeys(Environment.GetEnvironmentVariable("AGENTICWINHEADLESS_RECONNECT_KEYS"));
        var restart = ParseReconnectKeys(RestartMarker?.Keys);
        current.Keys.UnionWith(restart.Keys);
        return (current.All || restart.All, current.Keys);
    }
    static readonly ConcurrentDictionary<string, State> States = new();
    static State For(string key) => States.GetOrAdd(key, name => new State
    {
        NeedsScreenshot = Reconnect.All || Reconnect.Keys.Contains(name),
        ReconnectNoticePending = Reconnect.All || Reconnect.Keys.Contains(name),
        Notice = RestartMarker is null ? "BgDesk was updated; your previous work area was closed." : "The background session restarted; your previous work area was closed.",
    });

    // An invalid update marker fails closed: no old client may act on an unseen screen.
    internal static (bool All, HashSet<string> Keys) ParseReconnectKeys(string? encoded)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(encoded)) return (false, result);
        if (encoded.Length > 8192) return (true, result);
        try
        {
            if (JsonNode.Parse(encoded) is not JsonArray keys || keys.Count > 256) return (true, result);
            foreach (var item in keys)
            {
                if (item is not JsonValue value || !value.TryGetValue<string>(out var key) ||
                    string.IsNullOrWhiteSpace(key) || key.Length > 256 || key.Any(char.IsControl)) return (true, new HashSet<string>(StringComparer.Ordinal));
                if (key == "*") return (true, new HashSet<string>(StringComparer.Ordinal));
                result.Add(key);
            }
            return (false, result);
        }
        catch (System.Text.Json.JsonException) { return (true, new HashSet<string>(StringComparer.Ordinal)); }
    }

    sealed class Lease(ReaderWriterLockSlim gate, bool write) : IDisposable
    {
        bool disposed;
        public void Dispose() { if (disposed) return; disposed = true; if (write) gate.ExitWriteLock(); else gate.ExitReadLock(); }
    }

    public static IDisposable Enter(string key, bool exclusive = false, int timeoutMs = 3000)
    {
        var gate = For(key).Lock;
        var acquired = exclusive ? gate.TryEnterWriteLock(timeoutMs) : gate.TryEnterReadLock(timeoutMs);
        if (!acquired) throw new InvalidOperationException("The work area is busy; try again after its current action finishes.");
        return new Lease(gate, exclusive);
    }

    // The caller holds the area's lifecycle lease.
    public static void Changed(string key, string notice)
    {
        var state = For(key);
        lock (state) { state.NeedsScreenshot = true; state.CleanupFailed = false; state.Notice = notice; }
    }

    public static void Failed(string key)
    {
        var state = For(key);
        lock (state) { state.NeedsScreenshot = true; state.CleanupFailed = true; }
    }

    public static void DisplayChanged(string key)
    {
        var state = For(key);
        lock (state) { state.NeedsScreenshot = true; state.Notice = "The background desktop resolution changed."; }
    }

    public static string? Blocked(string key, string op)
    {
        var state = For(key);
        lock (state)
        {
            if (state.CleanupFailed && op is not ("windows" or "release" or "ask_user"))
                return "Not done: work-area cleanup was incomplete. Ask the user to inspect the workplace error and retry cleanup.";
            if (state.NeedsScreenshot && (op is not ("screenshot" or "windows" or "release" or "ask_user") || op == "screenshot" && state.ReconnectNoticePending))
            {
                state.ReconnectNoticePending = false;
                return $"Not done: {state.Notice} Take a screenshot before continuing.";
            }
            return null;
        }
    }

    public static bool NeedsRecovery(string key)
    {
        var state = For(key);
        lock (state) return state.CleanupFailed;
    }

    // Preserve notifications for clients that have not returned since an earlier update,
    // including an area the operator closed before this update began.
    public static (bool All, string[] Keys) PendingReconnectKeys()
    {
        if (Reconnect.All) return (true, []);
        var keys = new HashSet<string>(Reconnect.Keys, StringComparer.Ordinal);
        foreach (var entry in States)
        {
            lock (entry.Value)
            {
                if (entry.Value.NeedsScreenshot) keys.Add(entry.Key);
                else keys.Remove(entry.Key);
            }
        }
        return (false, keys.ToArray());
    }

    public static string? ScreenshotTaken(string key)
    {
        var state = For(key);
        lock (state)
        {
            if (!state.NeedsScreenshot || state.CleanupFailed) return null;
            state.NeedsScreenshot = false;
            return state.Notice;
        }
    }
}
