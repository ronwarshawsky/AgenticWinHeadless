using System.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace BgDesk.Tests;

[TestClass]
public class UpdateSessionHelperTests
{
    [TestMethod, Timeout(12000)]
    public async Task RejectsTheWrongWindowsSessionBeforeStartingAnAgent()
    {
        var directory = Path.Combine(Path.GetTempPath(), "bgdesk-helper-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        using var self = Process.GetCurrentProcess();
        var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-File", Path.Combine(AppContext.BaseDirectory, "start-agent-in-session.ps1"),
            "-ControlDirectory", directory, "-HostBinary", Path.Combine(directory, "bgdeskw.exe"),
            "-ChildSessionId", (self.SessionId + 10000).ToString(), "-ParentSessionId", self.SessionId.ToString(),
            "-CoordinatorPid", self.Id.ToString(), "-CoordinatorStartTicks", self.StartTime.ToUniversalTime().Ticks.ToString(),
            "-OldAgentPid", self.Id.ToString(), "-OldAgentStartTicks", self.StartTime.ToUniversalTime().Ticks.ToString() }) start.ArgumentList.Add(argument);
        using var helper = Process.Start(start) ?? throw new InvalidOperationException("Could not start the disposable helper.");
        try
        {
            await helper.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));
            Assert.AreNotEqual(0, helper.ExitCode);
            StringAssert.Contains(await helper.StandardError.ReadToEndAsync(), "not in the expected background Windows session");
            Assert.IsFalse(File.Exists(Path.Combine(directory, "helper.ready")));
            Assert.IsFalse(File.Exists(Path.Combine(directory, "agent.started")));
        }
        finally
        {
            if (!helper.HasExited) { helper.Kill(); await helper.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
            var error = Path.Combine(directory, "helper.error");
            if (File.Exists(error)) File.Delete(error);
            Directory.Delete(directory);
        }
    }
}
