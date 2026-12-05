using System.Drawing;
using System.Text.Json.Nodes;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace BgDesk.Tests;

[TestClass]
public class DesktopDisplayTests
{
    [TestMethod, Timeout(5000)]
    public void WindowsSessionEnumerationFindsTheCurrentSession()
    {
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        Assert.IsTrue(ChildSession.TryExists(self.SessionId, out var exists));
        Assert.IsTrue(exists);
        if (Common.WTSGetChildSessionId(out var child) && child != uint.MaxValue)
        {
            Assert.IsTrue(ChildSession.TryExists((int)child, out var childExists));
            Assert.IsTrue(childExists);
        }
    }

    [TestMethod, Timeout(5000)]
    public void PresetsHaveExpectedCapacityAndBlockMovingOccupiedAreas()
    {
        foreach (var preset in DisplaySettings.Presets)
            Assert.AreEqual(preset.Capacity, DesktopLayout.Slots(new Rectangle(0, 0, preset.Width, preset.Height)).Count);
        var full = DesktopLayout.Slots(new Rectangle(0, 0, 6360, 3228));
        var small = DesktopLayout.Slots(new Rectangle(0, 0, 3240, 2208));
        Assert.IsTrue(DesktopLayout.Preserves([(0, full[0]), (1, full[1])], small));
        Assert.IsFalse(DesktopLayout.Preserves([(2, full[2])], small));
        Assert.IsFalse(DesktopLayout.Preserves([(4, full[4])], small));
    }

    [TestMethod, Timeout(5000)]
    public void PendingResolutionRoundTripsWithoutReplacingActiveResolution()
    {
        var directory = Path.Combine(Path.GetTempPath(), "bgdesk-display-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, "display.json");
        try
        {
            Assert.AreEqual(DisplaySettings.Default, DisplaySettings.Read(file).Active);
            var state = new DisplaySettings.State(DisplaySettings.Default, DisplaySettings.Presets[0]);
            DisplaySettings.Write(state, file);
            Assert.AreEqual(state, DisplaySettings.Read(file));
            Assert.AreEqual((6360, 3228, false), DisplaySettings.Startup(state, true, 6360, 3228, 0, 0));
            Assert.AreEqual((1680, 1188, true), DisplaySettings.Startup(state, false, 0, 0, 0, 0));
            Assert.AreEqual((1920, 1080, false), DisplaySettings.Startup(state, false, 0, 0, 1920, 1080));
            File.WriteAllText(file, "not json");
            Assert.AreEqual(DisplaySettings.Default, DisplaySettings.Read(file).Active);
        }
        finally { if (File.Exists(file)) File.Delete(file); Directory.Delete(directory); }
    }

    [TestMethod, Timeout(5000)]
    public void RestartNoticeIsAcknowledgedOnlyByItsMatchingToken()
    {
        var directory = Path.Combine(Path.GetTempPath(), "bgdesk-notice-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, "notice.json");
        try
        {
            var saved = RestartNotice.Write(new JsonArray("agent-1", "agent-2"), file);
            Assert.AreEqual(saved, RestartNotice.Read(file));
            RestartNotice.DeleteIfMatches(Guid.NewGuid().ToString("N"), file);
            Assert.IsTrue(File.Exists(file));
            RestartNotice.DeleteIfMatches(saved.Token, file);
            Assert.IsFalse(File.Exists(file));
            File.WriteAllText(file, "invalid");
            Assert.AreEqual("[\"*\"]", RestartNotice.Read(file)!.Value.Keys);
        }
        finally { if (File.Exists(file)) File.Delete(file); Directory.Delete(directory); }
    }

    [TestMethod, Timeout(10000)]
    public async Task ResizeWaitsForActionsAndBlocksNewActionsUntilFinished()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var action = Task.Run(() =>
        {
            using var lease = LayoutLifecycle.Enter();
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
        });
        try
        {
            Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(3)));
            Assert.ThrowsException<InvalidOperationException>(() => LayoutLifecycle.Begin(100));
        }
        finally { release.Set(); }
        await action.WaitAsync(TimeSpan.FromSeconds(3));
        using (LayoutLifecycle.Begin())
        {
            Exception? blocked = null;
            var other = new Thread(() => { try { using var lease = LayoutLifecycle.Enter(100); } catch (Exception error) { blocked = error; } });
            other.Start();
            Assert.IsTrue(other.Join(TimeSpan.FromSeconds(3)));
            Assert.IsInstanceOfType(blocked, typeof(InvalidOperationException));
            StringAssert.Contains(blocked!.Message, "changing resolution");
            LayoutLifecycle.Uncertain();
        }
        try { Assert.ThrowsException<InvalidOperationException>(() => LayoutLifecycle.Enter()); }
        finally { LayoutLifecycle.Verified(); }
        using (LayoutLifecycle.Enter()) { }
    }
}
