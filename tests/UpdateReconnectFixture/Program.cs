using System.Text.Json.Nodes;
using BgDesk;

var oldBefore = AreaLifecycle.Blocked("agent-old", "click");
var oldScreenshot = AreaLifecycle.Blocked("agent-old", "screenshot");
var newBefore = AreaLifecycle.Blocked("agent-new", "click");
var screenshotNotice = AreaLifecycle.Blocked("agent-screenshot", "screenshot");
var nextScreenshot = AreaLifecycle.Blocked("agent-screenshot", "screenshot");
var notice = AreaLifecycle.ScreenshotTaken("agent-old");
Console.WriteLine(new JsonObject
{
    ["oldBefore"] = oldBefore,
    ["oldScreenshot"] = oldScreenshot,
    ["newBefore"] = newBefore,
    ["screenshotNotice"] = screenshotNotice,
    ["nextScreenshot"] = nextScreenshot,
    ["notice"] = notice,
    ["oldAfter"] = AreaLifecycle.Blocked("agent-old", "click"),
    ["pendingAfter"] = new JsonArray(AreaLifecycle.PendingReconnectKeys().Keys.Select(key => (JsonNode?)JsonValue.Create(key)).ToArray()),
}.ToJsonString());
