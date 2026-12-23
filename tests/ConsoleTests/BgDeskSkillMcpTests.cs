using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace BgDesk.Tests;

[TestClass]
public class BgDeskSkillMcpTests
{
    [TestMethod, Timeout(15000)]
    public async Task CliInstallsBundledSkillToConfiguredCodexHome()
    {
        var exe = Environment.GetEnvironmentVariable("BGDESK_TEST_EXE") ?? throw new AssertFailedException("BGDESK_TEST_EXE missing");
        var parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "bgdesk-skill-tests")) + Path.DirectorySeparatorChar;
        var root = Path.Combine(parent, Guid.NewGuid().ToString("N"));
        try
        {
            using var process = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true, ArgumentList = { "install-skill", "codex" },
                Environment = { ["CODEX_HOME"] = root } })!;
            var output = await process.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(0, process.ExitCode);
            StringAssert.Contains(output, "Installed BgDesk skill");
            StringAssert.Contains(await File.ReadAllTextAsync(Path.Combine(root, "skills", "bgdesk", "SKILL.md")), "name: bgdesk");
        }
        finally
        {
            if (!Path.GetFullPath(root).StartsWith(parent, StringComparison.OrdinalIgnoreCase)) throw new IOException("Unexpected test path");
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [TestMethod, Timeout(30000)]
    public async Task BundledSkillIsDiscoverableAndInstallsWithoutOverwriting()
    {
        var exe = Environment.GetEnvironmentVariable("BGDESK_TEST_EXE") ?? throw new AssertFailedException("BGDESK_TEST_EXE missing");
        var root = Path.Combine(Path.GetTempPath(), "bgdesk-skill-tests", Guid.NewGuid().ToString("N"));
        var codex = Path.Combine(root, "codex");
        var claude = Path.Combine(root, "claude");
        Directory.CreateDirectory(root);
        using var process = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { "mcp" }, Environment = { ["CODEX_HOME"] = codex, ["CLAUDE_CONFIG_DIR"] = claude } })!;
        async Task<JsonNode> Request(int id, string method, JsonObject? args = null)
        {
            await process.StandardInput.WriteLineAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id,
                ["method"] = method, ["params"] = args ?? new JsonObject() }.ToJsonString());
            var line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
            return JsonNode.Parse(line ?? throw new IOException("MCP server exited"))!;
        }
        async Task<JsonNode> Tool(int id, string name, JsonObject? arguments = null) =>
            (await Request(id, "tools/call", new JsonObject { ["name"] = name, ["arguments"] = arguments ?? new JsonObject() }))["result"]!;
        try
        {
            var init = await Request(1, "initialize", new JsonObject { ["protocolVersion"] = "2025-03-26", ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "skill-test", ["version"] = "1" } });
            Assert.IsNotNull(init["result"]!["capabilities"]!["resources"]);
            var tools = await Request(11, "tools/list");
            Assert.IsTrue(tools["result"]!["tools"]!.AsArray().Any(item => (string?)item?["name"] == "get_skill"));
            Assert.IsFalse(tools["result"]!["tools"]!.AsArray().Any(item => (string?)item?["name"] == "get_bgdesk_skill"));
            Assert.IsTrue(tools["result"]!["tools"]!.AsArray().Any(item => (string?)item?["name"] == "install_bgdesk_skill"));
            var list = await Request(2, "resources/list");
            Assert.AreEqual("skill://bgdesk/SKILL.md", (string?)list["result"]!["resources"]![0]!["uri"]);
            var read = await Request(3, "resources/read", new JsonObject { ["uri"] = "skill://bgdesk/SKILL.md" });
            var skill = (string)read["result"]!["contents"]![0]!["text"]!;
            StringAssert.Contains(skill, "name: bgdesk");
            StringAssert.Contains(skill, "agenticwinheadless");
            StringAssert.Contains(skill, "chrome://inspect/#remote-debugging");
            var description = skill.Split('\n').First(line => line.StartsWith("description: "))["description: ".Length..].TrimEnd('\r');
            Assert.AreEqual(description, (string?)list["result"]!["resources"]![0]!["description"]);
            var get = await Tool(4, "get_skill");
            Assert.AreEqual(skill, (string?)get["content"]![0]!["text"]);
            var unknown = await Request(5, "resources/read", new JsonObject { ["uri"] = "skill://other/SKILL.md" });
            Assert.AreEqual(-32602, (int?)unknown["error"]!["code"]);

            var installed = await Tool(6, "install_bgdesk_skill", new JsonObject { ["agent"] = "codex" });
            Assert.AreEqual(false, (bool?)installed["isError"]);
            var path = Path.Combine(codex, "skills", "bgdesk", "SKILL.md");
            Assert.AreEqual(skill, await File.ReadAllTextAsync(path));
            var again = await Tool(7, "install_bgdesk_skill", new JsonObject { ["agent"] = "codex" });
            StringAssert.Contains((string)again["content"]![0]!["text"]!, "already installed");
            await File.WriteAllTextAsync(path, "custom skill");
            var conflict = await Tool(8, "install_bgdesk_skill", new JsonObject { ["agent"] = "codex" });
            Assert.AreEqual(true, (bool?)conflict["isError"]);
            Assert.AreEqual("custom skill", await File.ReadAllTextAsync(path));
            var claudeResult = await Tool(9, "install_bgdesk_skill", new JsonObject { ["agent"] = "claude-code" });
            Assert.AreEqual(false, (bool?)claudeResult["isError"]);
            Assert.AreEqual(skill, await File.ReadAllTextAsync(Path.Combine(claude, "skills", "bgdesk", "SKILL.md")));
            var invalid = await Tool(10, "install_bgdesk_skill", new JsonObject { ["agent"] = "other" });
            Assert.AreEqual(true, (bool?)invalid["isError"]);
        }
        finally
        {
            process.StandardInput.Close();
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (TimeoutException) { process.Kill(); await process.WaitForExitAsync(); }
            var parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "bgdesk-skill-tests")) + Path.DirectorySeparatorChar;
            if (!Path.GetFullPath(root).StartsWith(parent, StringComparison.OrdinalIgnoreCase)) throw new IOException("Unexpected test path");
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}
