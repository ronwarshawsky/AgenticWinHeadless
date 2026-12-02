using System.Globalization;
using System.Text.Json.Nodes;

namespace BgDesk;

/// <summary>Private worker. Its stdin/stdout are pipes owned by the bridge, never the target console.</summary>
internal static class ConsoleRead
{
    internal static int Run(string pidText, string startText)
    {
        var input = Console.In;
        var output = Console.Out;
        try
        {
            if (!int.TryParse(pidText, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) ||
                !long.TryParse(startText, NumberStyles.None, CultureInfo.InvariantCulture, out var startTime))
                throw new ArgumentException("A process ID and creation time are required");
            using var reader = ConsoleBufferReader.Attach(pid, startTime);
            output.WriteLine(new JsonObject { ["ready"] = true }.ToJsonString());
            output.Flush();
            while (input.ReadLine() is { } line && line == "read")
            {
                var snapshot = reader.Read();
                output.WriteLine(new JsonObject { ["pid"] = snapshot.Pid, ["start_time"] = snapshot.StartTime,
                    ["width"] = snapshot.Width, ["height"] = snapshot.Height, ["text"] = snapshot.Text }.ToJsonString());
                output.Flush();
            }
            return 0;
        }
        catch (Exception error)
        {
            output.WriteLine(new JsonObject { ["error"] = error.Message }.ToJsonString());
            output.Flush();
            return 1;
        }
    }
}
