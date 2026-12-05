using System.Text.Json.Nodes;

namespace BgDesk;

// A pending choice applies only when a new child session is started.
public static class DisplaySettings
{
    public readonly record struct Size(int Width, int Height, int Capacity);
    public static readonly Size[] Presets = [new(1680, 1188, 1), new(3240, 2208, 4), new(6360, 3228, 12)];
    public static Size Default => Presets[2];
    public static string PathName => Path.Combine(Common.DataDir, "display-settings.json");
    public readonly record struct State(Size Active, Size? Pending);

    public static Size? Preset(int width, int height)
    {
        foreach (var preset in Presets) if (preset.Width == width && preset.Height == height) return preset;
        return null;
    }

    public static (int Width, int Height, bool ApplyPending) Startup(State state, bool childExists, int previousWidth, int previousHeight, int requestedWidth, int requestedHeight)
    {
        if (requestedWidth > 0 && requestedHeight > 0) return (requestedWidth, requestedHeight, false);
        var selected = childExists ? state.Active : state.Pending ?? state.Active;
        if (childExists && previousWidth > 0 && previousHeight > 0) return (previousWidth, previousHeight, false);
        return (selected.Width, selected.Height, !childExists && state.Pending is not null);
    }

    public static State Read(string? path = null)
    {
        try
        {
            var json = JsonNode.Parse(File.ReadAllText(path ?? PathName))!.AsObject();
            var active = Preset((int?)json["activeWidth"] ?? 0, (int?)json["activeHeight"] ?? 0) ?? Default;
            var pending = Preset((int?)json["pendingWidth"] ?? 0, (int?)json["pendingHeight"] ?? 0);
            return new(active, pending);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException or FormatException or OverflowException or NullReferenceException) { return new(Default, null); }
    }

    public static void Write(State value, string? path = null)
    {
        if (Preset(value.Active.Width, value.Active.Height) is null || value.Pending is { } p && Preset(p.Width, p.Height) is null)
            throw new ArgumentException("Unsupported desktop resolution.");
        var target = path ?? PathName;
        var temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var json = new JsonObject { ["activeWidth"] = value.Active.Width, ["activeHeight"] = value.Active.Height,
                ["pendingWidth"] = value.Pending?.Width, ["pendingHeight"] = value.Pending?.Height };
            File.WriteAllText(temp, json.ToJsonString());
            File.Move(temp, target, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
