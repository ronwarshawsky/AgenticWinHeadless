using System.Text.Json.Nodes;

namespace BgDesk;

// Bridges reconnect notices across an intentional Windows-session restart.
public static class RestartNotice
{
    public readonly record struct Marker(string Token, string Keys);
    public static string PathName => Path.Combine(Common.DataDir, "restart-notice.json");

    public static Marker? Read(string? path = null)
    {
        try
        {
            var value = JsonNode.Parse(File.ReadAllText(path ?? PathName))!.AsObject();
            var token = (string?)value["token"];
            if (!Guid.TryParseExact(token, "N", out _) || value["keys"] is not JsonArray keys) return new("", "[\"*\"]");
            return new(token!, keys.ToJsonString());
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException or NullReferenceException) { return new("", "[\"*\"]"); }
    }

    public static Marker Write(JsonArray keys, string? file = null)
    {
        var token = Guid.NewGuid().ToString("N");
        var json = new JsonObject { ["token"] = token, ["keys"] = keys.DeepClone() }.ToJsonString();
        if (json.Length > 8192) throw new InvalidOperationException("Too many work areas need reconnection.");
        var path = file ?? PathName; var temp = path + "." + token + ".tmp";
        try { File.WriteAllText(temp, json); File.Move(temp, path, true); }
        finally { if (File.Exists(temp)) File.Delete(temp); }
        return new(token, keys.ToJsonString());
    }

    public static void DeleteIfMatches(string token, string? path = null)
    {
        if (Read(path) is { } marker && marker.Token == token) File.Delete(path ?? PathName);
    }
}
