using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Diagnostics;
using System.Text.Json.Nodes;

namespace BgDesk.Tests;

[TestClass]
public class AreaLifecycleTests
{
    [TestMethod, Timeout(10000)]
    public void ResetBlocksActionsUntilAnActualScreenshotCompletes()
    {
        var key = Guid.NewGuid().ToString("N");
        using (AreaLifecycle.Enter(key, exclusive: true)) AreaLifecycle.Changed(key, "The user reset your work area.");
        CollectionAssert.Contains(AreaLifecycle.PendingReconnectKeys().Keys, key);
        using (AreaLifecycle.Enter(key))
        {
            StringAssert.Contains(AreaLifecycle.Blocked(key, "click")!, "Take a screenshot");
            StringAssert.Contains(AreaLifecycle.Blocked(key, "click")!, "Take a screenshot");
            Assert.IsNull(AreaLifecycle.Blocked(key, "windows"));
            Assert.IsNull(AreaLifecycle.Blocked(key, "screenshot"));
            Assert.AreEqual("The user reset your work area.", AreaLifecycle.ScreenshotTaken(key));
            CollectionAssert.DoesNotContain(AreaLifecycle.PendingReconnectKeys().Keys, key);
            Assert.IsNull(AreaLifecycle.Blocked(key, "click"));
            Assert.IsNull(AreaLifecycle.ScreenshotTaken(key));
            AreaLifecycle.Failed(key);
            AreaLifecycle.DisplayChanged(key);
            StringAssert.Contains(AreaLifecycle.Blocked(key, "screenshot")!, "cleanup was incomplete");
            Assert.IsNull(AreaLifecycle.Blocked(key, "release"));
            Assert.IsNull(AreaLifecycle.ScreenshotTaken(key));
            StringAssert.Contains(AreaLifecycle.Blocked(key, "click")!, "cleanup was incomplete");
        }
    }

    [TestMethod, Timeout(10000)]
    public void ReconnectSnapshotSelectsOnlyOldAreasAndFailsClosedIfInvalid()
    {
        var none = AreaLifecycle.ParseReconnectKeys(null);
        Assert.IsFalse(none.All);
        Assert.AreEqual(0, none.Keys.Count);
        var two = AreaLifecycle.ParseReconnectKeys("[\"agent-1\",\"agent-2\",\"agent-1\"]");
        Assert.IsFalse(two.All);
        CollectionAssert.AreEquivalent(new[] { "agent-1", "agent-2" }, two.Keys.ToArray());
        Assert.IsTrue(AreaLifecycle.ParseReconnectKeys("not-json").All);
        Assert.IsTrue(AreaLifecycle.ParseReconnectKeys("[\"\\n\"]").All);
        Assert.IsTrue(AreaLifecycle.ParseReconnectKeys("[1]").All);
        Assert.IsTrue(AreaLifecycle.ParseReconnectKeys("[\"*\"]").All);
        Assert.IsTrue(AreaLifecycle.ParseReconnectKeys("[" + string.Join(",", Enumerable.Repeat("\"a\"", 257)) + "]").All);
    }

    [TestMethod, Timeout(20000)]
    public async Task ReconnectSnapshotIsAppliedAtProcessStartup()
    {
        async Task<JsonObject> Run(string? snapshot)
        {
            var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in new[] { "exec", "--runtimeconfig", Path.Combine(AppContext.BaseDirectory, "ConsoleTests.runtimeconfig.json"),
                Path.Combine(AppContext.BaseDirectory, "UpdateReconnectFixture.dll") }) start.ArgumentList.Add(argument);
            if (snapshot is null) start.Environment.Remove("AGENTICWINHEADLESS_RECONNECT_KEYS");
            else start.Environment["AGENTICWINHEADLESS_RECONNECT_KEYS"] = snapshot;
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the reconnect fixture.");
            try
            {
                var output = await process.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(5));
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                Assert.AreEqual(0, process.ExitCode, await process.StandardError.ReadToEndAsync());
                return JsonNode.Parse(output)!.AsObject();
            }
            finally { if (!process.HasExited) { process.Kill(); await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); } }
        }

        var resumed = await Run("[\"agent-old\",\"agent-screenshot\",\"agent-inactive\"]");
        StringAssert.Contains((string)resumed["oldBefore"]!, "Take a screenshot");
        Assert.IsNull(resumed["oldScreenshot"]);
        Assert.IsNull(resumed["newBefore"]);
        StringAssert.Contains((string)resumed["screenshotNotice"]!, "updated");
        Assert.IsNull(resumed["nextScreenshot"]);
        StringAssert.Contains((string)resumed["notice"]!, "updated");
        Assert.IsNull(resumed["oldAfter"]);
        var pending = resumed["pendingAfter"]!.AsArray().Select(item => (string)item!).ToArray();
        CollectionAssert.Contains(pending, "agent-screenshot");
        CollectionAssert.Contains(pending, "agent-inactive");
        CollectionAssert.DoesNotContain(pending, "agent-old");
        var invalid = await Run("invalid");
        StringAssert.Contains((string)invalid["oldBefore"]!, "Take a screenshot");
        StringAssert.Contains((string)invalid["newBefore"]!, "Take a screenshot");
        var ordinary = await Run(null);
        Assert.IsNull(ordinary["oldBefore"]);
        Assert.IsNull(ordinary["newBefore"]);
        Assert.IsNull(ordinary["screenshotNotice"]);
    }

    [TestMethod, Timeout(10000)]
    public async Task LifecycleWaitsForTheSameAreaButNotAnotherArea()
    {
        var key = Guid.NewGuid().ToString("N");
        var other = Guid.NewGuid().ToString("N");
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var running = Task.Run(() =>
        {
            using var action = AreaLifecycle.Enter(key);
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Action was not released");
        });
        try
        {
            Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(3)));
            using (AreaLifecycle.Enter(other, exclusive: true, timeoutMs: 500)) { }
            Assert.ThrowsException<InvalidOperationException>(() => AreaLifecycle.Enter(key, exclusive: true, timeoutMs: 100));
        }
        finally { release.Set(); }
        await running.WaitAsync(TimeSpan.FromSeconds(3));
        using (AreaLifecycle.Enter(key, exclusive: true, timeoutMs: 500)) { }
    }
}
