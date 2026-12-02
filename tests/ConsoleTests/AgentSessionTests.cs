using System.Text.Json.Nodes;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace BgDesk.Tests;

[TestClass]
public class AgentSessionTests
{
    [TestMethod, Timeout(5000)]
    public void OnlyCurrentKnownChildSessionMatches()
    {
        var current = JsonNode.Parse("{\"session\":3}")!.AsObject();
        var old = JsonNode.Parse("{\"session\":2}")!.AsObject();
        var malformed = JsonNode.Parse("{\"session\":\"3\"}")!.AsObject();
        Assert.IsTrue(AgentSession.Matches(true, 3, current));
        Assert.IsFalse(AgentSession.Matches(true, 3, old));
        Assert.IsFalse(AgentSession.Matches(false, 3, current));
        Assert.IsFalse(AgentSession.Matches(true, uint.MaxValue, current));
        Assert.IsFalse(AgentSession.Matches(true, 3, malformed));
        Assert.IsFalse(AgentSession.Matches(true, 3, null));
    }
}
