using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace BgDesk.Tests;

[TestClass]
public class WorkplaceReadinessTests
{
    [TestMethod, Timeout(5000)]
    public void ReadyRequiresMatchingLiveHostAndChildSession()
    {
        static bool Ready(bool layers = true, bool ping = true, bool hostAlive = true, int? recordedPid = 11,
            string? state = "logged-in", bool childKnown = true, uint child = 3, int? agent = 3) =>
            WorkplaceReadiness.IsReady(layers, ping, hostAlive, recordedPid, 11, state, childKnown, child, agent);

        Assert.IsTrue(Ready());
        Assert.IsTrue(Ready(state: "connected"));
        Assert.IsFalse(Ready(layers: false));
        Assert.IsFalse(Ready(ping: false));
        Assert.IsFalse(Ready(hostAlive: false));
        Assert.IsFalse(Ready(recordedPid: 12));
        Assert.IsFalse(Ready(state: "disconnected"));
        Assert.IsFalse(Ready(childKnown: false));
        Assert.IsFalse(Ready(child: uint.MaxValue));
        Assert.IsFalse(Ready(agent: 4));
        Assert.IsFalse(Ready(agent: null));
    }
}
