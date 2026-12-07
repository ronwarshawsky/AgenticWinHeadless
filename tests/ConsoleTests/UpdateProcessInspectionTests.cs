using BgDeskUpdate;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace BgDesk.Tests;

[TestClass]
public class UpdateProcessInspectionTests
{
    [TestMethod, Timeout(5000)]
    public void IdentifiesOnlyTheActualMcpArgument()
    {
        Assert.IsTrue(ProcessInspection.IsMcpCommandLine("\"C:\\Program Files\\AgenticWinHeadless\\agenticwinheadless.exe\" mcp"));
        Assert.IsTrue(ProcessInspection.IsMcpCommandLine("\"C:\\tools\\agenticwinheadless.exe\" MCP --option"));
        Assert.IsFalse(ProcessInspection.IsMcpCommandLine("\"C:\\folder mcp\\agenticwinheadless.exe\" status"));
        Assert.IsFalse(ProcessInspection.IsMcpCommandLine("\"C:\\tools\\agenticwinheadless.exe\" other mcp"));
        Assert.IsFalse(ProcessInspection.IsMcpCommandLine("\"C:\\tools\\agenticwinheadless.exe\" mcptool"));
        Assert.IsTrue(ProcessInspection.HasRole("\"C:\\tools\\bgdeskw.exe\" window-source 123", "window-source"));
        Assert.IsFalse(ProcessInspection.HasRole("\"C:\\window-source\\bgdeskw.exe\" host", "window-source"));
        Assert.IsTrue(ProcessInspection.HasRolePrefix("\"C:\\tools\\bgdeskw.exe\" window-source-legacy 123", "window-source-"));
        Assert.IsFalse(ProcessInspection.HasRolePrefix("\"C:\\window-source-legacy\\bgdeskw.exe\" host", "window-source-"));
    }
}
