using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace BgDesk.Tests;

[TestClass]
public class DesktopLifecycleTests
{
    [TestMethod, Timeout(5000)]
    public void TimeoutUsesTenMinutesByDefaultAndZeroDisables()
    {
        Assert.AreEqual(TimeSpan.FromMinutes(10), DesktopLifecycle.IdleTimeout(null));
        Assert.AreEqual(TimeSpan.FromMinutes(10), DesktopLifecycle.IdleTimeout("bad"));
        Assert.AreEqual(TimeSpan.FromMinutes(10), DesktopLifecycle.IdleTimeout("-1"));
        Assert.AreEqual(TimeSpan.Zero, DesktopLifecycle.IdleTimeout("0"));
        Assert.AreEqual(TimeSpan.FromMinutes(5), DesktopLifecycle.IdleTimeout("5"));
    }

    [TestMethod, Timeout(5000)]
    public void IdleDeadlineResetsWhenWorkResumes()
    {
        var deadline = new IdleDeadline(TimeSpan.FromMinutes(10));
        Assert.IsFalse(deadline.ObserveEmpty(1000));
        Assert.IsFalse(deadline.ObserveEmpty(600999));
        deadline.Reset();
        Assert.IsFalse(deadline.ObserveEmpty(601000));
        Assert.IsFalse(deadline.ObserveEmpty(1200999));
        Assert.IsTrue(deadline.ObserveEmpty(1201000));
        Assert.IsFalse(new IdleDeadline(TimeSpan.Zero).ObserveEmpty(999999));
    }

    [TestMethod, Timeout(5000)]
    public void GateBlocksOtherThreadsUntilReleased()
    {
        var gate = DesktopLifecycle.Enter();
        try
        {
            Mutex? other = null;
            var thread = new Thread(() => { other = DesktopLifecycle.TryEnter(); if (other is not null) DesktopLifecycle.Leave(other); });
            thread.Start();
            Assert.IsTrue(thread.Join(2000));
            Assert.IsNull(other);
        }
        finally { DesktopLifecycle.Leave(gate); }
        Mutex? next = null;
        var worker = new Thread(() => { next = DesktopLifecycle.TryEnter(); if (next is not null) DesktopLifecycle.Leave(next); });
        worker.Start();
        Assert.IsTrue(worker.Join(2000));
        Assert.IsNotNull(next);
    }
}
