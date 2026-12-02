using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace BgDesk.Tests;

[TestClass]
public class BgDeskControlLiveTests
{
    [TestMethod, Timeout(120000)]
    public async Task UserAndAgentActionsDoNotOverlapDuringControlTransfer()
    {
        var exe = Environment.GetEnvironmentVariable("BGDESK_TEST_EXE") ?? throw new AssertFailedException("BGDESK_TEST_EXE missing");
        var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BgDesk-Codex");
        var host = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(data, "host.json")))!;
        var port = (int)host["webPort"]!;
        var token = (await File.ReadAllTextAsync(Path.Combine(data, "web.token"))).Trim();
        var origin = new Uri($"http://127.0.0.1:{port}/");
        var cookies = new CookieContainer(); cookies.Add(origin, new Cookie("bgdesk", token));
        using var http = new HttpClient(new HttpClientHandler { CookieContainer = cookies }) { Timeout = TimeSpan.FromSeconds(5) };
        using var socket = new ClientWebSocket();
        socket.Options.Cookies = cookies;
        socket.Options.SetRequestHeader("Origin", origin.ToString().TrimEnd('/'));
        await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/ws"), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        using var first = StartMcp(exe);
        using var second = StartMcp(exe);
        JsonNode? oldConfig = null;
        try
        {
            await Initialize(first); await Initialize(second);
            var baseline = (await Call(exe, "ping"))["layers"]!.AsArray().Select(n => (string)n!).ToHashSet();
            await Tool(first, 2, "launch", new JsonObject { ["command"] = "powershell.exe", ["args"] = "-NoProfile -NoExit -Command \"Write-Output BgDeskControlA\"" });
            var one = (await Call(exe, "ping"))["layers"]!.AsArray().Select(n => (string)n!).Except(baseline).Single();
            await Tool(second, 2, "launch", new JsonObject { ["command"] = "powershell.exe", ["args"] = "-NoProfile -NoExit -Command \"Write-Output BgDeskControlB\"" });
            var two = (await Call(exe, "ping"))["layers"]!.AsArray().Select(n => (string)n!).Except(baseline).Single(k => k != one);
            oldConfig = await Call(exe, "config");

            var draggingFirst = Tool(first, 3, "drag", DragPath());
            await WaitDoing(http, origin, one, "drag over");
            await Send(socket, new JsonObject { ["type"] = "take", ["id"] = 1, ["layer"] = one });
            var denied = await Ack(socket, 1);
            Assert.AreEqual(false, (bool?)denied["taken"], "Control transferred during an admitted agent action");
            Assert.AreEqual("agent", (string?)denied["holder"]);
            await draggingFirst.WaitAsync(TimeSpan.FromSeconds(30));

            await Send(socket, new JsonObject { ["type"] = "take", ["id"] = 2, ["layer"] = one });
            Assert.AreEqual(true, (bool?)(await Ack(socket, 2))["taken"], "User could not take control after the action");
            var draggingSecond = Tool(second, 3, "drag", DragPath());
            await WaitDoing(http, origin, two, "drag over");
            await Send(socket, new JsonObject { ["type"] = "input", ["id"] = 3, ["ack"] = true,
                ["layer"] = one, ["kind"] = "down", ["x"] = 100, ["y"] = 100 });
            await Task.Delay(400);
            await Call(exe, "config", new JsonObject { ["controlIdleMs"] = 1000, ["heldWaitMs"] = 200 });
            await Task.Delay(2000);
            var held = await Tool(first, 4, "click", new JsonObject { ["x"] = 120, ["y"] = 120 });
            StringAssert.Contains((string)held["content"]![0]!["text"]!, "Not done");
            await draggingSecond.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.AreEqual(true, (bool?)(await Ack(socket, 3))["ok"], "User input failed after the other agent finished");
            await Send(socket, new JsonObject { ["type"] = "input", ["id"] = 4, ["ack"] = true,
                ["layer"] = one, ["kind"] = "up", ["x"] = 100, ["y"] = 100 });
            Assert.AreEqual(true, (bool?)(await Ack(socket, 4))["ok"], "User control expired while its input was in flight");
            await Send(socket, new JsonObject { ["type"] = "release", ["id"] = 5, ["layer"] = one });
            Assert.AreEqual(true, (bool?)(await Ack(socket, 5))["ok"]);
            var after = await Tool(first, 5, "click", new JsonObject { ["x"] = 120, ["y"] = 120 });
            StringAssert.Contains((string)after["content"]![0]!["text"]!, "Not done");
            try { await Tool(first, 6, "screenshot", new JsonObject()); }
            catch (TimeoutException)
            {
                Console.WriteLine("Agent status after screenshot timeout: " + (await Call(exe, "ping")).ToJsonString());
                Console.WriteLine("Workplace status after screenshot timeout: " + (await Call(exe, "workplace.layers")).ToJsonString());
                throw;
            }
            var resumed = await Tool(first, 7, "click", new JsonObject { ["x"] = 120, ["y"] = 120 });
            Assert.IsFalse(((string)resumed["content"]![0]!["text"]!).Contains("Not done"));
        }
        finally
        {
            try
            {
                if (oldConfig is not null) await Call(exe, "config", new JsonObject { ["controlIdleMs"] = (int)oldConfig["controlIdleMs"]!, ["heldWaitMs"] = (int)oldConfig["heldWaitMs"]! });
            }
            finally
            {
                foreach (var process in new[] { first, second })
                {
                    try { process.StandardInput.Close(); } catch (IOException) { }
                    try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)); }
                    catch (TimeoutException) { process.Kill(); await process.WaitForExitAsync(); }
                }
            }
        }
    }

    static JsonObject DragPath()
    {
        var path = new JsonArray();
        for (var i = 0; i < 60; i++) path.Add(new JsonArray(i % 2 == 0 ? 100 : 220, 100));
        return new JsonObject { ["path"] = path };
    }

    static Process StartMcp(string exe) => Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true,
        RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, ArgumentList = { "mcp" } })!;

    static Task<JsonObject> Initialize(Process process) => Request(process, 1, "initialize", new JsonObject {
        ["protocolVersion"] = "2025-03-26", ["capabilities"] = new JsonObject(), ["clientInfo"] = new JsonObject { ["name"] = "control-live-test", ["version"] = "1" } });

    static async Task<JsonObject> Tool(Process process, int id, string name, JsonObject args)
    {
        var reply = await Request(process, id, "tools/call", new JsonObject { ["name"] = name, ["arguments"] = args });
        var result = reply["result"]!.AsObject();
        Assert.AreNotEqual(true, (bool?)result["isError"], result.ToJsonString());
        return result;
    }

    static async Task<JsonObject> Request(Process process, int id, string method, JsonObject args)
    {
        await process.StandardInput.WriteLineAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = args }.ToJsonString());
        var line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(35));
        var reply = JsonNode.Parse(line ?? throw new AssertFailedException("MCP exited"))!.AsObject();
        Assert.AreEqual(id, (int?)reply["id"]); Assert.IsNull(reply["error"], reply.ToJsonString());
        return reply;
    }

    static async Task<JsonNode> Call(string exe, string op, JsonObject? args = null)
    {
        var start = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("call"); start.ArgumentList.Add(op);
        if (args is not null) start.ArgumentList.Add(args.ToJsonString());
        using var process = Process.Start(start)!;
        var output = await process.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.AreEqual(0, process.ExitCode, await process.StandardError.ReadToEndAsync());
        var result = JsonNode.Parse(output)!; Assert.AreEqual(true, (bool?)result["ok"], output); return result;
    }

    static async Task WaitDoing(HttpClient http, Uri origin, string layer, string prefix)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        do
        {
            var state = JsonNode.Parse(await http.GetStringAsync(new Uri(origin, "api/state")))!;
            if (state["layers"]!.AsArray().Any(n => (string?)n?["key"] == layer && ((string?)n?["doing"])?.StartsWith(prefix) == true)) return;
            await Task.Delay(50);
        } while (DateTime.UtcNow < deadline);
        Assert.Fail("The real action did not start on the expected layer");
    }

    static async Task Send(ClientWebSocket socket, JsonObject value)
    {
        var bytes = Encoding.UTF8.GetBytes(value.ToJsonString());
        await socket.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
    }

    static async Task<JsonNode> Ack(ClientWebSocket socket, int id)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var buffer = new byte[65536];
        while (true)
        {
            using var message = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), timeout.Token);
                if (result.MessageType == WebSocketMessageType.Close) throw new AssertFailedException("Workplace WebSocket closed");
                message.Write(buffer, 0, result.Count);
            } while (!result.EndOfMessage);
            if (result.MessageType != WebSocketMessageType.Text) continue;
            var node = JsonNode.Parse(message.ToArray());
            if ((int?)node?["id"] == id && (string?)node?["type"] == "ack") return node!;
        }
    }
}
