using System.Text.Json.Nodes;

namespace BgDesk;

// A pipe can outlive its host and answer from a previous child session.
internal static class AgentSession
{
    internal static bool Matches(bool childKnown, uint childSession, JsonObject? agent)
    {
        if (!childKnown || childSession == uint.MaxValue || agent is null) return false;
        try { return (long?)agent["session"] == childSession; }
        catch (InvalidOperationException) { return false; }
    }
}
