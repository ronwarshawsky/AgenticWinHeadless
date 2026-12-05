namespace BgDesk;

// A live workplace socket alone does not prove that it is attached to the expected child session.
internal static class WorkplaceReadiness
{
    internal static bool IsReady(bool layersOk, bool pingOk, bool hostAlive, int? recordedHostPid,
        int currentHostPid, string? hostState, bool childKnown, uint childSession, int? agentSession) =>
        layersOk && pingOk && hostAlive && recordedHostPid == currentHostPid &&
        (hostState is "connected" or "logged-in") && childKnown && childSession != uint.MaxValue &&
        agentSession is >= 0 && (uint)agentSession.Value == childSession;
}
