using System.Reflection;
using System.Text;

namespace BgDesk;

static class Skill
{
    public const string Uri = "skill://bgdesk/SKILL.md";
    public const string Description = "Use the agenticwinheadless MCP server for background Windows computer use and GUI automation, including screenshots, mouse and keyboard input, and desktop app testing.";

    public static string Text()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("BgDesk.Skill")
            ?? throw new InvalidOperationException("The bundled BgDesk skill is missing.");
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true));
        return reader.ReadToEnd();
    }

    public static string Install(string agent)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var root = agent.ToLowerInvariant() switch
        {
            "codex" => Environment.GetEnvironmentVariable("CODEX_HOME") is { Length: > 0 } configured
                ? configured : Path.Combine(home, ".codex"),
            "claude-code" => Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is { Length: > 0 } configured
                ? configured : Path.Combine(home, ".claude"),
            _ => throw new ArgumentException("Choose 'codex' or 'claude-code'.")
        };
        var directory = Path.Combine(root, "skills", "bgdesk");
        var destination = Path.Combine(directory, "SKILL.md");
        var content = Text();
        Directory.CreateDirectory(directory);
        try
        {
            using var file = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var writer = new StreamWriter(file, new UTF8Encoding(false));
            writer.Write(content);
            return $"Installed BgDesk skill: {destination}";
        }
        catch (IOException) when (File.Exists(destination))
        {
            if (File.ReadAllText(destination) == content) return $"BgDesk skill is already installed: {destination}";
            throw new InvalidOperationException($"An existing skill differs and was preserved: {destination}");
        }
    }
}
