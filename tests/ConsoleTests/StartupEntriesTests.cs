using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.Win32;

namespace BgDesk.Tests;

[TestClass]
public class StartupEntriesTests
{
    const string Command = "\"C:\\BgDesk\\bgdeskw.exe\" agent";

    [TestMethod, Timeout(5000)]
    public void EmptyAndExistingOwnEntriesCanBeInstalledAndRemoved()
    {
        WithKeys((environment, run) =>
        {
            StartupEntries.Install(environment, run, Command);
            StartupEntries.Install(environment, run, Command);
            Assert.AreEqual(Command, environment.GetValue(Common.LogonScriptValue));
            Assert.AreEqual(Command, run.GetValue(Common.AutostartValue));
            StartupEntries.RemoveIfOurs(environment, Common.LogonScriptValue, Command);
            StartupEntries.RemoveIfOurs(run, Common.AutostartValue, Command);
            Assert.IsNull(environment.GetValue(Common.LogonScriptValue));
            Assert.IsNull(run.GetValue(Common.AutostartValue));
        });
    }

    [TestMethod, Timeout(5000)]
    public void DifferentEntriesArePreservedWithoutPartialChanges()
    {
        WithKeys((environment, run) =>
        {
            environment.SetValue(Common.LogonScriptValue, Command);
            run.SetValue(Common.AutostartValue, "other command");
            Assert.ThrowsException<InvalidOperationException>(() => StartupEntries.Install(environment, run, Command));
            Assert.AreEqual(Command, environment.GetValue(Common.LogonScriptValue));
            Assert.AreEqual("other command", run.GetValue(Common.AutostartValue));
            StartupEntries.RemoveIfOurs(run, Common.AutostartValue, Command);
            Assert.AreEqual("other command", run.GetValue(Common.AutostartValue));
            environment.SetValue(Common.LogonScriptValue, 42, RegistryValueKind.DWord);
            run.DeleteValue(Common.AutostartValue);
            Assert.ThrowsException<InvalidOperationException>(() => StartupEntries.Install(environment, run, Command));
            Assert.AreEqual(42, environment.GetValue(Common.LogonScriptValue));
            Assert.IsNull(run.GetValue(Common.AutostartValue));
        });
    }

    [TestMethod, Timeout(5000)]
    public void FailedSecondWriteRollsBackOnlyTheEntryCreatedByThisAttempt()
    {
        var path = @"Software\AgenticWinHeadless.Tests\" + Guid.NewGuid().ToString("N");
        try
        {
            using var environment = Registry.CurrentUser.CreateSubKey(path + @"\Environment");
            using (Registry.CurrentUser.CreateSubKey(path + @"\Run")) { }
            using var readOnlyRun = Registry.CurrentUser.OpenSubKey(path + @"\Run", writable: false)!;
            Assert.ThrowsException<UnauthorizedAccessException>(() => StartupEntries.Install(environment, readOnlyRun, Command));
            Assert.IsNull(environment.GetValue(Common.LogonScriptValue));
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(path, false); }
    }

    static void WithKeys(Action<RegistryKey, RegistryKey> action)
    {
        var path = @"Software\AgenticWinHeadless.Tests\" + Guid.NewGuid().ToString("N");
        try
        {
            using var environment = Registry.CurrentUser.CreateSubKey(path + @"\Environment");
            using var run = Registry.CurrentUser.CreateSubKey(path + @"\Run");
            action(environment, run);
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(path, false); }
    }
}
