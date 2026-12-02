using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace BgDesk;

/// <summary>
/// `agenticwinheadless install &lt;agent&gt;` registers this MCP server in a coding agent's user-level configuration.
/// The existing file is backed up next to itself before it is changed.
/// </summary>
static class Install
{
    record Agent(string Id, string Label, string ConfigPath, string Key, Func<string, string[], JsonObject> Entry);

    static string Home(params string[] parts) => Path.Combine([Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), .. parts]);
    static string Roaming(params string[] parts) => Path.Combine([Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), .. parts]);

    static JsonArray Arr(IEnumerable<string> items) => new(items.Select(i => (JsonNode)i).ToArray());
    static JsonObject Stdio(string command, string[] args) => new() { ["type"] = "stdio", ["command"] = command, ["args"] = Arr(args) };
    static JsonObject Plain(string command, string[] args) => new() { ["command"] = command, ["args"] = Arr(args) };

    static readonly Agent[] JsonAgents =
    [
        new("claude-code", "Claude Code", Home(".claude.json"), "mcpServers", Stdio),
        new("claude-desktop", "Claude Desktop", Roaming("Claude", "claude_desktop_config.json"), "mcpServers", Plain),
        new("cursor", "Cursor", Home(".cursor", "mcp.json"), "mcpServers", Stdio),
        // Windsurf became Devin Desktop and moved its config; use the old location only where it is the one in use.
        new("windsurf", "Windsurf / Devin Desktop",
            Directory.Exists(Home(".codeium", "windsurf")) && !Directory.Exists(Roaming("devin"))
                ? Home(".codeium", "windsurf", "mcp_config.json")
                : Roaming("devin", "mcp_config.json"),
            "mcpServers", Plain),
        new("vscode", "VS Code (GitHub Copilot)", Roaming("Code", "User", "mcp.json"), "servers", Stdio),
        new("gemini", "Gemini CLI", Home(".gemini", "settings.json"), "mcpServers", Plain),
        new("opencode", "OpenCode", Home(".config", "opencode", "opencode.json"), "mcp",
            (command, args) => new JsonObject { ["type"] = "local", ["command"] = Arr([command, .. args]), ["enabled"] = true }),
    ];

    static string CodexConfig => Home(".codex", "config.toml");

    public static string Agents => "codex, " + string.Join(", ", JsonAgents.Select(a => a.Id)) + ", all";

    public static int Run(string[] args, bool remove)
    {
        if (args.Length == 0) throw new ArgumentException($"usage: agenticwinheadless {(remove ? "uninstall" : "install")} <{Agents}> [--name <name>]");
        var name = "agenticwinheadless";
        var explicitName = false;
        for (var i = 1; i + 1 < args.Length; i++)
            if (args[i] == "--name") { name = args[i + 1]; explicitName = true; }
        var migrate = !remove && !explicitName;

        var command = Path.Combine(AppContext.BaseDirectory, "agenticwinheadless.exe");
        string[] commandArgs = ["mcp"];

        var target = args[0].ToLowerInvariant();
        if (target == "all")
        {
            // Only agents that are already set up on this machine.
            if (File.Exists(CodexConfig)) Codex(name, command, commandArgs, remove, migrate);
            foreach (var a in JsonAgents.Where(a => Directory.Exists(Path.GetDirectoryName(a.ConfigPath)) && (a.Id != "claude-code" || File.Exists(a.ConfigPath))))
                Json(a, name, command, commandArgs, remove, migrate);
            return 0;
        }
        if (target == "codex") { Codex(name, command, commandArgs, remove, migrate); return 0; }
        var agent = JsonAgents.FirstOrDefault(a => a.Id == target) ?? throw new ArgumentException($"unknown agent '{target}'. Known: {Agents}");
        Json(agent, name, command, commandArgs, remove, migrate);
        return 0;
    }

    static void Json(Agent agent, string name, string command, string[] args, bool remove, bool migrate)
    {
        JsonFile(agent.ConfigPath, agent.Key, agent.Entry(command, args), name, remove, migrate);
        Console.WriteLine($"{agent.Label}: {(remove ? "removed" : "registered")} '{name}' in {agent.ConfigPath}");
    }

    internal static void JsonFile(string path, string key, JsonObject entry, string name, bool remove, bool migrate)
    {
        JsonObject root;
        if (File.Exists(path))
        {
            try { root = JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? throw new InvalidOperationException("Configuration root must be an object."); }
            catch (JsonException)
            {
                // A file with comments would lose them if we rewrote it, so leave it to the user.
                var snippet = new JsonObject { [key] = new JsonObject { [name] = entry.DeepClone() } };
                throw new InvalidOperationException($"{path} is not plain JSON, so it was not changed. Add this yourself:\n{snippet.ToJsonString(Indented)}");
            }
        }
        else
        {
            if (remove) return;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            root = new JsonObject();
        }

        if (root[key] is not null && root[key] is not JsonObject) throw new InvalidOperationException($"{key} is not an object; configuration was preserved.");
        if (root[key] is not JsonObject servers) root[key] = servers = new JsonObject();
        if (migrate && servers.ContainsKey("bgdesk") && servers.ContainsKey(name))
            throw new InvalidOperationException("Both bgdesk and agenticwinheadless are registered; configuration was preserved.");
        if (migrate && servers.ContainsKey("bgdesk") && servers["bgdesk"] is not JsonObject)
            throw new InvalidOperationException("Legacy server is not an object; configuration was preserved.");
        if (remove) servers.Remove(name);
        else
        {
            var existing = migrate && servers["bgdesk"] is JsonObject legacy ? legacy : servers[name] as JsonObject;
            if (servers.ContainsKey(name) && !migrate && existing is null) throw new InvalidOperationException("Conflicting server registration; configuration was preserved.");
            if (servers.ContainsKey(name) && existing is not null && !SameCommand(existing["command"], entry["command"]))
                throw new InvalidOperationException("Conflicting server registration; configuration was preserved.");
            var result = existing?.DeepClone().AsObject() ?? new JsonObject();
            foreach (var pair in entry) result[pair.Key] = pair.Value?.DeepClone();
            if (migrate) servers.Remove("bgdesk");
            servers[name] = result;
        }

        WriteWithBackup(path, root.ToJsonString(Indented));
    }

    static bool SameCommand(JsonNode? actual, JsonNode? desired)
    {
        var left = actual is JsonArray a ? (string?)a.FirstOrDefault() : (string?)actual;
        var right = desired is JsonArray b ? (string?)b.FirstOrDefault() : (string?)desired;
        return left is not null && right is not null && string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    }

    static void Codex(string name, string command, string[] args, bool remove, bool migrate)
    {
        CodexFile(CodexConfig, name, command, args, remove, migrate);
        Console.WriteLine($"Codex: {(remove ? "removed" : "registered")} '{name}' in {CodexConfig}");
    }

    internal static void CodexFile(string path, string name, string command, string[] args, bool remove, bool migrate)
    {
        var text = File.Exists(path) ? File.ReadAllText(path) : "";
        if (!File.Exists(path) && remove) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var nl = text.Contains("\r\n") ? "\r\n" : "\n";

        // Preserve existing server properties and nested per-tool approvals when migrating.
        var oldTable = new Regex(@"^(\s*\[\s*mcp_servers\s*\.\s*)(?:bgdesk|'bgdesk'|""bgdesk"")(?=\s*[.\]])");
        var newTable = new Regex(@"^\s*\[\s*mcp_servers\s*\.\s*(?:agenticwinheadless|'agenticwinheadless'|""agenticwinheadless"")(?=\s*[.\]])");
        var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        if (migrate && lines.Any(l => oldTable.IsMatch(l)))
        {
            if (lines.Any(l => newTable.IsMatch(l))) throw new InvalidOperationException("Both bgdesk and agenticwinheadless are registered; configuration was preserved.");
            lines = lines.Select(l => oldTable.Replace(l, "$1agenticwinheadless")).ToList();
            var headerAt = lines.FindIndex(l => Regex.IsMatch(l, @"^\s*\[\s*mcp_servers\s*\.\s*agenticwinheadless\s*\]"));
            if (headerAt < 0) throw new InvalidOperationException("Legacy server table is missing; configuration was preserved.");
            var end = lines.FindIndex(headerAt + 1, l => l.TrimStart().StartsWith('['));
            if (end < 0) end = lines.Count;
            var commandAt = lines.FindIndex(headerAt + 1, end - headerAt - 1, l => Regex.IsMatch(l, @"^\s*command\s*="));
            if (commandAt < 0) { lines.Insert(headerAt + 1, $"command = {Toml(command)}"); end++; }
            else lines[commandAt] = $"command = {Toml(command)}";
            if (lines.FindIndex(headerAt + 1, end - headerAt - 1, l => Regex.IsMatch(l, @"^\s*args\s*=")) < 0)
                lines.Insert(headerAt + 1, $"args = [ {string.Join(", ", args.Select(Toml))} ]");
            WriteWithBackup(path, string.Join(nl, lines));
            return;
        }

        if (!remove && name == "agenticwinheadless" && lines.Any(l => newTable.IsMatch(l)))
        {
            var headerAt = lines.FindIndex(l => Regex.IsMatch(l, @"^\s*\[\s*mcp_servers\s*\.\s*(?:agenticwinheadless|'agenticwinheadless'|""agenticwinheadless"")\s*\]"));
            if (headerAt < 0) throw new InvalidOperationException("Server table is missing; configuration was preserved.");
            var end = lines.FindIndex(headerAt + 1, l => l.TrimStart().StartsWith('['));
            if (end < 0) end = lines.Count;
            var commandAt = lines.FindIndex(headerAt + 1, end - headerAt - 1, l => Regex.IsMatch(l, @"^\s*command\s*="));
            if (commandAt < 0 || !string.Equals(lines[commandAt].Trim(), $"command = {Toml(command)}", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Conflicting server registration; configuration was preserved.");
            return;
        }

        // Drop an existing table for this server, including its sub-tables.
        var header = $"[mcp_servers.{name}]";
        var prefix = $"[mcp_servers.{name}.";
        var kept = new List<string>();
        var skipping = false;
        foreach (var line in text.Split('\n').Select(l => l.TrimEnd('\r')))
        {
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith('[')) skipping = trimmed.StartsWith(header) || trimmed.StartsWith(prefix);
            if (!skipping) kept.Add(line);
        }
        var body = string.Join(nl, kept).TrimEnd('\r', '\n');

        if (!remove)
        {
            var block = string.Join(nl,
                header,
                $"command = {Toml(command)}",
                $"args = [ {string.Join(", ", args.Select(Toml))} ]",
                // The first call may have to start the desktop.
                "tool_timeout_sec = 180");
            body = body.Length == 0 ? block : body + nl + nl + block;
        }
        WriteWithBackup(path, body + nl);
    }

    /// <summary>Literal string when possible, so Windows paths need no escaping.</summary>
    static string Toml(string s) => s.Contains('\'') ? "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"" : $"'{s}'";

    /// <summary>Keeps one copy of the file as it was before BgDesk first touched it.</summary>
    static void WriteWithBackup(string path, string contents)
    {
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temp, contents, new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(temp, path, path + ".bak-agenticwinheadless-" + Guid.NewGuid().ToString("N"));
            else File.Move(temp, path);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
}
