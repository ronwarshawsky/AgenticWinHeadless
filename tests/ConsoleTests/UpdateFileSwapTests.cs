using BgDeskUpdate;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace BgDesk.Tests;

[TestClass]
public class UpdateFileSwapTests
{
    [TestMethod, Timeout(10000)]
    public void ReplacesAndRollsBackWhileOriginalFileIsOpen()
    {
        var directory = Path.Combine(Path.GetTempPath(), "bgdesk-swap-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var installed = Path.Combine(directory, "installed.exe");
        var staged = Path.Combine(directory, "staged.exe");
        var backup = Path.Combine(directory, "backup.exe");
        var rollback = Path.Combine(directory, "rollback.exe");
        var displaced = Path.Combine(directory, "displaced.exe");
        try
        {
            File.WriteAllText(installed, "old");
            File.WriteAllText(staged, "new");
            using (File.Open(installed, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                UpdateFileSwap.Replace(installed, staged, backup);
                Assert.AreEqual("new", File.ReadAllText(installed));
                Assert.AreEqual("old", File.ReadAllText(backup));
                UpdateFileSwap.Rollback(installed, backup, rollback, displaced);
                Assert.AreEqual("old", File.ReadAllText(installed));
                Assert.AreEqual("new", File.ReadAllText(displaced));
                Assert.AreEqual("old", File.ReadAllText(backup));
            }
            Assert.ThrowsException<IOException>(() => UpdateFileSwap.Replace(installed, backup, displaced));
            Assert.AreEqual("old", File.ReadAllText(installed));
        }
        finally
        {
            foreach (var file in new[] { installed, staged, backup, rollback, displaced })
                if (File.Exists(file)) File.Delete(file);
            Directory.Delete(directory);
        }
    }
}
