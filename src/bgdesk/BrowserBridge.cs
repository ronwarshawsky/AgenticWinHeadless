using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;

namespace BgDesk;

// Chrome's native-messaging process. The pipe is restricted to this Windows user.
internal static class BrowserBridge
{
    internal const string Origin = "chrome-extension://ehmpfhahonkcjemabomofmnfecpeimpj/";
    internal const string PipePrefix = "agenticwinheadless-browser-";
    const int MaxMessage = 1024 * 1024;
    static readonly HashSet<string> Operations = ["snapshot", "debug_open", "debug_check", "debug_close", "debug_capture", "debug_chunk", "debug_action"];

    internal static int Run(string origin)
    {
        if (origin != Origin) return 2;
        using var input = Console.OpenStandardInput();
        using var output = Console.OpenStandardOutput();
        using var replies = new BlockingCollection<JsonObject>();
        var reader = new Thread(() =>
        {
            try { while (true) replies.Add(Read(input)); }
            catch (Exception) { Environment.Exit(0); }
        }) { IsBackground = true };
        reader.Start();
        while (true)
        {
            using var pipe = new NamedPipeServerStream(PipePrefix + Environment.ProcessId, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
            pipe.WaitForConnection();
            try
            {
                var request = ReadPipe(pipe);
                var id = (string?)request["id"];
                if (string.IsNullOrWhiteSpace(id) || id.Length > 128 || !Operations.Contains((string?)request["operation"] ?? ""))
                    throw new InvalidDataException("Unsupported browser request");
                Write(output, request);
                var deadline = DateTime.UtcNow.AddSeconds((string?)request["operation"] == "debug_capture" ? 10 : 5);
                JsonObject? response = null;
                while (true)
                {
                    var remaining = deadline - DateTime.UtcNow;
                    if (remaining <= TimeSpan.Zero || !replies.TryTake(out var candidate, remaining)) break;
                    if ((string?)candidate["id"] == id) { response = candidate; break; }
                }
                Write(pipe, response ?? new JsonObject { ["id"] = id, ["ok"] = false, ["error"] = "Browser extension did not respond" });
            }
            catch (Exception) { /* A disconnected or invalid client does not stop the host. */ }
        }
    }

    internal static JsonObject Read(Stream stream)
    {
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        var length = reader.ReadInt32();
        if (length is <= 0 or > MaxMessage) throw new InvalidDataException("Invalid browser message length");
        var bytes = reader.ReadBytes(length);
        if (bytes.Length != length) throw new EndOfStreamException();
        return JsonNode.Parse(bytes)?.AsObject() ?? throw new InvalidDataException("Invalid browser message");
    }

    static JsonObject ReadPipe(Stream stream)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var header = new byte[4];
        stream.ReadExactlyAsync(header, timeout.Token).AsTask().GetAwaiter().GetResult();
        var length = BitConverter.ToInt32(header);
        if (length is <= 0 or > MaxMessage) throw new InvalidDataException("Invalid browser message length");
        var data = new byte[length];
        stream.ReadExactlyAsync(data, timeout.Token).AsTask().GetAwaiter().GetResult();
        return JsonNode.Parse(data)?.AsObject() ?? throw new InvalidDataException("Invalid browser message");
    }

    internal static void Write(Stream stream, JsonObject message)
    {
        var bytes = Encoding.UTF8.GetBytes(message.ToJsonString());
        if (bytes.Length is <= 0 or > MaxMessage) throw new InvalidDataException("Browser message is too large");
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write(bytes.Length); writer.Write(bytes); writer.Flush();
    }
}
