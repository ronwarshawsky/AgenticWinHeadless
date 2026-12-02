using System.Text.Json.Nodes;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace BgDesk.Tests;

[TestClass]
public class McpRegistrationTests
{
    const string NewName = "agenticwinheadless";
    const string Command = @"C:\Apps\AgenticWinHeadless\bgdesk.exe";

    static string NewFile(string content)
    {
        var dir = Path.Combine(Path.GetTempPath(), "agentic-registration-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "config");
        File.WriteAllText(path, content);
        return path;
    }

    static void Cleanup(string path)
    {
        var parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "agentic-registration-tests")) + Path.DirectorySeparatorChar;
        var dir = Path.GetFullPath(Path.GetDirectoryName(path)!);
        if (!dir.StartsWith(parent, StringComparison.OrdinalIgnoreCase)) throw new IOException("Unexpected test path");
        Directory.Delete(dir, true);
    }

    [TestMethod, Timeout(15000)]
    public void CodexMigratesNestedApprovalsAndRetainsOtherSettings()
    {
        var original = "[other]\nkey = 5\n\n[mcp_servers.bgdesk]\ncommand = 'old.exe'\nargs = ['mcp']\ntool_timeout_sec = 320\n\n[mcp_servers.bgdesk.tools.click]\napproval_mode = 'approve'\n";
        var path = NewFile(original);
        try
        {
            Install.CodexFile(path, NewName, Command, ["mcp"], false, true);
            var result = File.ReadAllText(path);
            StringAssert.Contains(result, "[mcp_servers.agenticwinheadless]");
            StringAssert.Contains(result, "[mcp_servers.agenticwinheadless.tools.click]");
            StringAssert.Contains(result, "approval_mode = 'approve'");
            StringAssert.Contains(result, "tool_timeout_sec = 320");
            StringAssert.Contains(result, "command = '" + Command + "'");
            StringAssert.Contains(result, "[other]\nkey = 5");
            Assert.IsFalse(result.Contains("[mcp_servers.bgdesk"));
            var backup = Directory.GetFiles(Path.GetDirectoryName(path)!, "config.bak-agenticwinheadless-*");
            Assert.AreEqual(1, backup.Length);
            Assert.AreEqual(original, File.ReadAllText(backup[0]));
            Install.CodexFile(path, NewName, Command, ["mcp"], false, true);
            Assert.AreEqual(result, File.ReadAllText(path));
        }
        finally { Cleanup(path); }
    }

    [TestMethod, Timeout(15000)]
    public void CodexConflictsNeverChangeConfiguration()
    {
        foreach (var original in new[] {
            "[mcp_servers.bgdesk]\ncommand = 'old'\n[mcp_servers.agenticwinheadless]\ncommand = 'other'\n",
            "[mcp_servers.agenticwinheadless]\ncommand = 'other'\n" })
        {
            var path = NewFile(original);
            try
            {
                Assert.ThrowsException<InvalidOperationException>(() => Install.CodexFile(path, NewName, Command, ["mcp"], false, true));
                Assert.AreEqual(original, File.ReadAllText(path));
                Assert.AreEqual(0, Directory.GetFiles(Path.GetDirectoryName(path)!, "*.bak-*").Length);
            }
            finally { Cleanup(path); }
        }
    }

    [TestMethod, Timeout(15000)]
    public void CodexFreshCustomAndUninstallAreScoped()
    {
        var path = NewFile("[other]\nx = 1\n");
        try
        {
            Install.CodexFile(path, NewName, Command, ["mcp"], false, true);
            StringAssert.Contains(File.ReadAllText(path), "[mcp_servers.agenticwinheadless]");
            Install.CodexFile(path, "custom", Command, ["mcp"], false, false);
            Install.CodexFile(path, NewName, Command, ["mcp"], true, false);
            var result = File.ReadAllText(path);
            Assert.IsFalse(result.Contains("[mcp_servers.agenticwinheadless]"));
            StringAssert.Contains(result, "[mcp_servers.custom]");
            StringAssert.Contains(result, "[other]");
        }
        finally { Cleanup(path); }
    }

    [TestMethod, Timeout(15000)]
    public void JsonMigratesSettingsAndRejectsConflicts()
    {
        var path = NewFile("{\"mcpServers\":{\"bgdesk\":{\"command\":\"old.exe\",\"args\":[\"mcp\"],\"timeout\":123},\"other\":{\"command\":\"other\"}}}");
        var entry = new JsonObject { ["command"] = Command, ["args"] = new JsonArray("mcp") };
        try
        {
            Install.JsonFile(path, "mcpServers", entry, NewName, false, true);
            var servers = JsonNode.Parse(File.ReadAllText(path))!["mcpServers"]!;
            Assert.IsNull(servers["bgdesk"]);
            Assert.AreEqual(Command, (string?)servers[NewName]!["command"]);
            Assert.AreEqual(123, (int?)servers[NewName]!["timeout"]);
            Assert.IsNotNull(servers["other"]);
            servers["bgdesk"] = new JsonObject { ["command"] = "old" };
            var conflicting = new JsonObject { ["mcpServers"] = servers.DeepClone() }.ToJsonString();
            File.WriteAllText(path, conflicting);
            Assert.ThrowsException<InvalidOperationException>(() => Install.JsonFile(path, "mcpServers", entry, NewName, false, true));
            Assert.AreEqual(conflicting, File.ReadAllText(path));
        }
        finally { Cleanup(path); }
    }
}
