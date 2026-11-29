using System.Text.Json.Nodes;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace BgDesk.Tests;

[TestClass]
public class ChildSessionRecoveryTests
{
    [TestMethod, Timeout(5000)]
    public void OnlyClearlyIdleLayersAreEligible()
    {
        Assert.IsTrue(ChildSessionRecovery.LayersIdle(JsonNode.Parse("[]")!.AsArray()));
        Assert.IsTrue(ChildSessionRecovery.LayersIdle(JsonNode.Parse("[{\"state\":\"idle\",\"lastAgoMs\":300000}]")!.AsArray()));
        Assert.IsFalse(ChildSessionRecovery.LayersIdle(JsonNode.Parse("[{\"state\":\"idle\",\"lastAgoMs\":299999}]")!.AsArray()));
        Assert.IsFalse(ChildSessionRecovery.LayersIdle(JsonNode.Parse("[{\"state\":\"working\",\"lastAgoMs\":300000}]")!.AsArray()));
        Assert.IsFalse(ChildSessionRecovery.LayersIdle(JsonNode.Parse("[{\"state\":\"user\",\"lastAgoMs\":900000}]")!.AsArray()));
        Assert.IsFalse(ChildSessionRecovery.LayersIdle(JsonNode.Parse("[{\"state\":\"idle\",\"lastAgoMs\":null}]")!.AsArray()));
    }

    [TestMethod, Timeout(5000)]
    public void ConnectedChildSessionIsPreserved()
    {
        if (!Common.WTSGetChildSessionId(out var id) || id == uint.MaxValue)
            Assert.Inconclusive("No child session exists for this live safety check.");
        var error = Assert.ThrowsException<InvalidOperationException>(() => ChildSessionRecovery.EnsureSafe(id, 0));
        StringAssert.Contains(error.Message, "preserved");
    }
}
