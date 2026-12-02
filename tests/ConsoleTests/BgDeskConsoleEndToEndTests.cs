using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Runtime.InteropServices;
using System.Text;
using System.IO.Pipes;
using System.Net.Sockets;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace BgDesk.Tests;

[TestClass]
public class BgDeskConsoleEndToEndTests
{
    [TestMethod, Timeout(30000)]
    public async Task TwoClientsRetainIndependentLayersAcrossStop()
    {
        var exe = Environment.GetEnvironmentVariable("BGDESK_TEST_EXE") ?? throw new AssertFailedException("BGDESK_TEST_EXE missing");
        Process Start() => Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, ArgumentList = { "mcp" } })!;
        using var first = Start();
        using var second = Start();
        try
        {
            foreach (var client in new[] { first, second })
                await Request(client, 1, "initialize", new JsonObject { ["protocolVersion"] = "2025-03-26", ["capabilities"] = new JsonObject(),
                    ["clientInfo"] = new JsonObject { ["name"] = "idle-lifecycle-e2e", ["version"] = "1" } });
            var calls = await Task.WhenAll(Tool(first, 2, "list_windows", new JsonObject()), Tool(second, 2, "list_windows", new JsonObject()));
            Assert.IsTrue(calls.All(result => (bool?)result["isError"] == false));
            var stopped = await Tool(first, 3, "desktop_stop", new JsonObject());
            Assert.AreEqual(false, (bool?)stopped["isError"]);
            var remaining = await Tool(second, 3, "list_windows", new JsonObject());
            Assert.AreEqual(false, (bool?)remaining["isError"]);
            await Tool(second, 4, "desktop_stop", new JsonObject());
        }
        finally
        {
            foreach (var client in new[] { first, second })
            {
                client.StandardInput.Close();
                try { await client.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (TimeoutException) { client.Kill(); await client.WaitForExitAsync(); }
            }
        }
    }

    [TestMethod, Timeout(30000)]
    public async Task BrowserWithoutBridgeIdentityIsRejectedWithoutChangingSource()
    {
        var exe = Environment.GetEnvironmentVariable("BGDESK_TEST_EXE") ?? throw new AssertFailedException("BGDESK_TEST_EXE missing");
        var currentSession = Process.GetCurrentProcess().SessionId;
        using var chrome = Process.GetProcessesByName("chrome").FirstOrDefault(p => p.SessionId == currentSession && p.MainWindowHandle != IntPtr.Zero)
            ?? throw new AssertFailedException("An existing Chrome window in the source session is required");
        var hwnd = chrome.MainWindowHandle;
        var foreground = GetForegroundWindow();
        using var mcp = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, ArgumentList = { "mcp" } })!;
        try
        {
            await Request(mcp, 1, "initialize", new JsonObject { ["protocolVersion"] = "2025-03-26", ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "browser-capture-safety-e2e", ["version"] = "1" } });
            var reply = await Request(mcp, 2, "tools/call", new JsonObject { ["name"] = "open_window_view", ["arguments"] =
                new JsonObject { ["pid"] = chrome.Id, ["hwnd"] = hwnd.ToInt64() } });
            var result = reply["result"]!;
            Assert.AreEqual(true, (bool?)result["isError"]);
            StringAssert.Contains((string)result["content"]![0]!["text"]!, "requires an active AgenticWinHeadless extension");
            chrome.Refresh();
            Assert.IsFalse(chrome.HasExited);
            Assert.AreEqual(hwnd, chrome.MainWindowHandle);
            Assert.AreEqual(foreground, GetForegroundWindow());
        }
        finally
        {
            mcp.StandardInput.Close();
            try { await mcp.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (TimeoutException) { mcp.Kill(); await mcp.WaitForExitAsync(); }
        }
    }

    [TestMethod, Timeout(30000)]
    public async Task StatusToolReportsLiveSessionWithoutCreatingLayer()
    {
        var exe = Environment.GetEnvironmentVariable("BGDESK_TEST_EXE") ?? throw new AssertFailedException("BGDESK_TEST_EXE missing");
        async Task<JsonNode> Ping()
        {
            using var process = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true, ArgumentList = { "call", "ping" } })!;
            var output = await process.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.AreEqual(0, process.ExitCode);
            return JsonNode.Parse(output)!;
        }
        var before = await Ping();
        using var mcp = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, ArgumentList = { "mcp" } })!;
        try
        {
            await Request(mcp, 1, "initialize", new JsonObject { ["protocolVersion"] = "2025-03-26", ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "status-e2e", ["version"] = "1" } });
            var tools = await Request(mcp, 2, "tools/list", new JsonObject());
            Assert.IsTrue(tools["result"]!["tools"]!.AsArray().Any(t => (string?)t?["name"] == "desktop_status"));
            var response = await Tool(mcp, 3, "desktop_status", new JsonObject());
            var status = JsonNode.Parse((string)response["content"]![0]!["text"]!)!;
            Assert.IsTrue((bool)status["ready"]!);
            Assert.IsTrue((bool)status["agentReachable"]!);
            Assert.AreEqual((long)before["session"]!, (long)status["childSessionId"]!);
            Assert.AreEqual((long)before["session"]!, (long)status["agent"]!["session"]!);
            var after = await Ping();
            CollectionAssert.AreEquivalent(before["layers"]!.AsArray().Select(n => (string)n!).ToArray(),
                after["layers"]!.AsArray().Select(n => (string)n!).ToArray(), "Status must not create a layer");
            CollectionAssert.AreEquivalent(after["layers"]!.AsArray().Select(n => (string)n!).ToArray(),
                status["agent"]!["layers"]!.AsArray().Select(n => (string)n!).ToArray(), "Status must report the real agent areas");
        }
        finally
        {
            mcp.StandardInput.Close();
            try { await mcp.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (TimeoutException) { mcp.Kill(); await mcp.WaitForExitAsync(); }
        }
    }

    [DataTestMethod, DataRow(false), DataRow(true), Timeout(120000)]
    public async Task ClientDisconnectExitsServerAndReleasesLayer(bool killed)
    {
        var exe = Environment.GetEnvironmentVariable("BGDESK_TEST_EXE") ?? throw new AssertFailedException("BGDESK_TEST_EXE missing");
        async Task<HashSet<string>> Layers()
        {
            using var ping = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true, ArgumentList = { "call", "ping" } })!;
            var output = await ping.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await ping.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.AreEqual(0, ping.ExitCode);
            return JsonNode.Parse(output)!["layers"]!.AsArray().Select(item => (string)item!).ToHashSet();
        }
        var before = await Layers();
        using var mcp = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, ArgumentList = { "mcp" } })!;
        Process? child = null;
        try
        {
            await Request(mcp, 1, "initialize", new JsonObject { ["protocolVersion"] = "2025-03-26", ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "disconnect-e2e", ["version"] = "1" } });
            var launched = await Tool(mcp, 2, "launch", new JsonObject { ["command"] = "powershell.exe", ["args"] = "-NoProfile -NoExit -Command \"Write-Output BgDeskDisconnectTest\"" });
            var message = (string)launched["content"]![0]!["text"]!;
            var match = Regex.Match(message, @"started \(pid (\d+)\)");
            Assert.IsTrue(match.Success, message);
            child = Process.GetProcessById(int.Parse(match.Groups[1].Value));
            var added = (await Layers()).Except(before).ToArray();
            Assert.AreEqual(1, added.Length, "Expected exactly one disposable layer");
            if (killed) mcp.Kill();
            else mcp.StandardInput.Close();
            await mcp.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while ((await Layers()).Contains(added[0]) && DateTime.UtcNow < deadline) await Task.Delay(200);
            Assert.IsFalse((await Layers()).Contains(added[0]), "The disconnected client left its layer behind");
            child.Refresh();
            Assert.IsTrue(child.HasExited, "A process started by the disconnected layer was left running");
        }
        finally
        {
            try { mcp.StandardInput.Close(); } catch (IOException) { }
            if (!mcp.HasExited) { mcp.Kill(); await mcp.WaitForExitAsync(); }
            child?.Dispose();
        }
    }

    [TestMethod, Timeout(120000)]
    public async Task RealChromeHelperCrashRestoresPreviousTab()
    {
        var exe = Environment.GetEnvironmentVariable("BGDESK_TEST_EXE") ?? throw new AssertFailedException("BGDESK_TEST_EXE missing");
        var chromePid = int.Parse(Environment.GetEnvironmentVariable("BGDESK_CHROME_PID") ?? "0");
        var hostPid = int.Parse(Environment.GetEnvironmentVariable("BGDESK_CHROME_HOST_PID") ?? "0");
        var hwnd = long.Parse(Environment.GetEnvironmentVariable("BGDESK_CHROME_HWND") ?? "0");
        var snapshot = BridgeCall(hostPid, new JsonObject { ["operation"] = "snapshot" });
        var tab = snapshot["tabs"]!.AsArray().Single(t => (string?)t?["title"] == "BgDesk browser input fixture");
        var tabId = (long)tab!["id"]!; var windowId = (long)tab["window_id"]!; var url = (string)tab["url"]!;
        Assert.IsFalse((bool)tab["active"]!, "The fixture must start as an inactive tab");
        var original = snapshot["tabs"]!.AsArray().Single(t => (long?)t?["window_id"] == windowId && (bool?)t?["active"] == true);
        var originalId = (long)original!["id"]!;
        var pipeName = "bgdesk-window-source-" + Guid.NewGuid().ToString("N");
        var resultPath = Path.Combine(Path.GetTempPath(), "bgdesk-crash-test-" + Guid.NewGuid().ToString("N") + ".txt");
        using var mcp = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, ArgumentList = { "mcp" } })!;
        Process? source = null;
        try
        {
            await Request(mcp, 1, "initialize", new JsonObject { ["protocolVersion"] = "2025-03-26", ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "chrome-crash-e2e", ["version"] = "1" } });
            var script = Path.Combine(AppContext.BaseDirectory, "start-browser-source.ps1");
            var helper = Path.Combine(Path.GetDirectoryName(exe)!, "bgdeskw.exe");
            await Tool(mcp, 2, "launch", new JsonObject { ["command"] = "powershell.exe", ["args"] =
                $"-NoProfile -File \"{script}\" -Exe \"{helper}\" -TargetPid {chromePid} -Handle {hwnd} -PipeName {pipeName} -HostPid {hostPid} -TabId {tabId} -WindowId {windowId} -Url \"{url}\" -ResultPath \"{resultPath}\"" });
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(20000);
            using var input = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            using var output = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            await output.WriteLineAsync(new JsonObject { ["op"] = "frame" }.ToJsonString());
            var reply = JsonNode.Parse((await input.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20)))!)!;
            Assert.IsNull(reply["error"], reply.ToJsonString());
            var selected = BridgeCall(hostPid, new JsonObject { ["operation"] = "snapshot" });
            Assert.IsTrue(selected["tabs"]!.AsArray().Any(t => (long?)t?["id"] == tabId && (bool?)t?["active"] == true));
            var pid = int.Parse(await File.ReadAllTextAsync(resultPath + ".pid"));
            source = Process.GetProcessById(pid);
            Assert.AreEqual(Path.GetFullPath(helper), source.MainModule!.FileName, true, "Unexpected helper executable");
            source.Kill(); await source.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            var deadline = DateTime.UtcNow.AddSeconds(15); var restored = false;
            while (DateTime.UtcNow < deadline)
            {
                var current = BridgeCall(hostPid, new JsonObject { ["operation"] = "snapshot" });
                if (current["tabs"]!.AsArray().Any(t => (long?)t?["id"] == originalId && (bool?)t?["active"] == true)) { restored = true; break; }
                await Task.Delay(150);
            }
            Assert.IsTrue(restored, "The browser tab was not restored after the helper crashed");
        }
        finally
        {
            if (source is not null) { if (!source.HasExited) source.Kill(); source.Dispose(); }
            try { mcp.StandardInput.Close(); } catch (IOException) { }
            try { await mcp.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (TimeoutException) { mcp.Kill(); await mcp.WaitForExitAsync(); }
            if (File.Exists(resultPath)) File.Delete(resultPath);
            if (File.Exists(resultPath + ".pid")) File.Delete(resultPath + ".pid");
        }
    }

    [TestMethod, Timeout(30000)]
    public async Task CaptureDisposableMainDesktopChromeThroughSourceHelper()
    {
        var exe = Environment.GetEnvironmentVariable("BGDESK_TEST_EXE") ?? throw new AssertFailedException("BGDESK_TEST_EXE missing");
        var pid = int.Parse(Environment.GetEnvironmentVariable("BGDESK_CHROME_PID") ?? "0");
        using var chrome = Process.GetProcessById(pid);
        var pipeName = "bgdesk-window-source-" + Guid.NewGuid().ToString("N");
        using var source = Process.Start(new ProcessStartInfo(Path.Combine(Path.GetDirectoryName(exe)!, "bgdeskw.exe")) {
            UseShellExecute = false, CreateNoWindow = true, ArgumentList = { "window-source", pid.ToString(),
                chrome.StartTime.ToUniversalTime().Ticks.ToString(), chrome.MainWindowHandle.ToInt64().ToString(), pipeName } })!;
        try
        {
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(10000);
            using var input = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            using var output = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            await output.WriteLineAsync(new JsonObject { ["op"] = "frame" }.ToJsonString());
            var reply = JsonNode.Parse((await input.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15)))!)!;
            Assert.IsNull(reply["error"], reply.ToJsonString());
            await File.WriteAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "main-chrome-source-capture.png"), Convert.FromBase64String((string)reply["png"]!));
        }
        finally
        {
            if (!source.HasExited) { source.Kill(); await source.WaitForExitAsync(); }
        }
    }

    [TestMethod, Timeout(120000)]
    public Task MainDesktopChromeTabCanBeEditedAndReturned() => ChromeHandoff(false);

    [TestMethod, Timeout(120000)]
    public Task MainDesktopActiveChromeTabCanBeEditedAndReturned() => ChromeHandoff(true);

    async Task ChromeHandoff(bool initiallyActive)
    {
        var exe = Environment.GetEnvironmentVariable("BGDESK_TEST_EXE") ?? throw new AssertFailedException("BGDESK_TEST_EXE missing");
        var chromePid = int.Parse(Environment.GetEnvironmentVariable("BGDESK_CHROME_PID") ?? "0");
        var hostPid = int.Parse(Environment.GetEnvironmentVariable("BGDESK_CHROME_HOST_PID") ?? "0");
        var hwnd = long.Parse(Environment.GetEnvironmentVariable("BGDESK_CHROME_HWND") ?? "0");
        using var chrome = Process.GetProcessById(chromePid);
        Assert.AreEqual(Process.GetCurrentProcess().SessionId, chrome.SessionId, "Chrome must be in the main desktop session");
        var snapshot = BridgeCall(hostPid, new JsonObject { ["operation"] = "snapshot" });
        var tab = snapshot["tabs"]!.AsArray().Single(t => (string?)t?["title"] == "BgDesk browser input fixture")!;
        var tabId = (long)tab["id"]!;
        var windowId = (long)tab["window_id"]!;
        Assert.AreEqual(initiallyActive, (bool)tab["active"]!, "The disposable test tab has the wrong initial selection");
        var original = snapshot["tabs"]!.AsArray().Single(t => (long?)t?["window_id"] == windowId && (bool?)t?["active"] == true)!;
        var originalId = (long)original["id"]!;
        var foreground = GetForegroundWindow();
        Assert.IsTrue(GetCursorPos(out var cursor));
        using var mcp = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, ArgumentList = { "mcp" } })!;
        try
        {
            await Request(mcp, 1, "initialize", new JsonObject { ["protocolVersion"] = "2025-03-26", ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "main-desktop-chrome-handoff", ["version"] = "1" } });
            var opened = await Tool(mcp, 2, "open_window_view", new JsonObject { ["pid"] = chromePid, ["hwnd"] = hwnd,
                ["browser_host_pid"] = hostPid, ["tab_id"] = tabId, ["window_id"] = windowId, ["url"] = (string)tab["url"]! });
            var message = (string)opened["content"]![0]!["text"]!;
            var match = Regex.Match(message, @"viewer pid (\d+)");
            Assert.IsTrue(match.Success, message);
            using var viewerProcess = Process.GetProcessById(int.Parse(match.Groups[1].Value));
            Assert.AreNotEqual(chrome.SessionId, viewerProcess.SessionId, "The viewer must be in the background session");
            var listed = await Tool(mcp, 3, "list_windows", new JsonObject());
            var windows = JsonNode.Parse((string)listed["content"]![0]!["text"]!)!.AsArray();
            var viewer = windows.First(w => (string?)w?["title"] == $"Window view — PID {chromePid}")!;
            var rect = viewer["rect"]!.AsArray();
            var beforeShot = await Tool(mcp, 4, "screenshot", new JsonObject());
            var beforeImage = beforeShot["content"]!.AsArray().First(c => (string?)c?["type"] == "image")!;
            await File.WriteAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "main-chrome-handoff-before.png"), Convert.FromBase64String((string)beforeImage["data"]!));
            Console.WriteLine("Viewer bounds: " + rect.ToJsonString());
            await Tool(mcp, 5, "click", new JsonObject { ["x"] = (int)rect[0]! + 115, ["y"] = (int)rect[1]! + 135 });
            await Task.Delay(500);
            const string changed = "BgDeskHandoffVerified";
            await Tool(mcp, 6, "type", new JsonObject { ["text"] = changed });
            var deadline = DateTime.UtcNow.AddSeconds(10);
            var observed = false;
            while (DateTime.UtcNow < deadline)
            {
                var current = BridgeCall(hostPid, new JsonObject { ["operation"] = "snapshot" });
                observed = ((string?)current["tabs"]!.AsArray().First(t => (long?)t?["id"] == tabId)!["title"])?.Contains(changed) == true;
                if (observed) break;
                await Task.Delay(150);
            }
            if (!observed)
            {
                var afterShot = await Tool(mcp, 60, "screenshot", new JsonObject());
                var afterImage = afterShot["content"]!.AsArray().First(c => (string?)c?["type"] == "image")!;
                await File.WriteAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "main-chrome-handoff-after.png"), Convert.FromBase64String((string)afterImage["data"]!));
                var latest = BridgeCall(hostPid, new JsonObject { ["operation"] = "snapshot" });
                Console.WriteLine("Target tab title: " + (string?)latest["tabs"]!.AsArray().First(t => (long?)t?["id"] == tabId)!["title"]);
            }
            Assert.IsTrue(observed, "The actual main-desktop Chrome tab did not receive the edit");
            await Tool(mcp, 7, "desktop_stop", new JsonObject());
            deadline = DateTime.UtcNow.AddSeconds(10);
            var restored = false;
            while (DateTime.UtcNow < deadline)
            {
                var current = BridgeCall(hostPid, new JsonObject { ["operation"] = "snapshot" });
                restored = current["tabs"]!.AsArray().Any(t => (long?)t?["id"] == originalId && (bool?)t?["active"] == true)
                    && current["tabs"]!.AsArray().Any(t => (long?)t?["id"] == tabId && ((string?)t?["title"])?.Contains(changed) == true);
                if (restored) break;
                await Task.Delay(150);
            }
            Assert.IsTrue(restored, "The original tab was not restored with the edit preserved in the target tab");
            chrome.Refresh(); Assert.IsFalse(chrome.HasExited, "Closing the view closed the main-desktop Chrome process");
            Assert.AreEqual(new IntPtr(hwnd), chrome.MainWindowHandle, "The original Chrome window changed");
            Assert.AreEqual(foreground, GetForegroundWindow(), "The main-desktop foreground changed");
            Assert.IsTrue(GetCursorPos(out var after));
            Assert.AreEqual(cursor.X, after.X); Assert.AreEqual(cursor.Y, after.Y);
            BridgeCall(hostPid, new JsonObject { ["operation"] = "activate", ["url"] = (string)tab["url"]! });
            deadline = DateTime.UtcNow.AddSeconds(10);
            var returned = false;
            while (DateTime.UtcNow < deadline)
            {
                var current = BridgeCall(hostPid, new JsonObject { ["operation"] = "snapshot" });
                returned = current["tabs"]!.AsArray().Any(t => (long?)t?["id"] == tabId && (bool?)t?["active"] == true &&
                    ((string?)t?["title"])?.Contains(changed) == true);
                if (returned) break;
                await Task.Delay(150);
            }
            Assert.IsTrue(returned, "The edited tab could not be selected again on the main desktop");
        }
        finally
        {
            try { mcp.StandardInput.Close(); } catch (IOException) { }
            try { await mcp.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (TimeoutException) { mcp.Kill(); await mcp.WaitForExitAsync(); }
        }
    }

    [TestMethod, Timeout(120000)]
    public async Task RealChromeWindowCanBeOperatedThroughViewer()
    {
        var exe = Environment.GetEnvironmentVariable("BGDESK_TEST_EXE") ?? throw new AssertFailedException("BGDESK_TEST_EXE missing");
        var chromePid = int.Parse(Environment.GetEnvironmentVariable("BGDESK_CHROME_PID") ?? "0");
        var hostPid = int.Parse(Environment.GetEnvironmentVariable("BGDESK_CHROME_HOST_PID") ?? "0");
        var hwnd = long.Parse(Environment.GetEnvironmentVariable("BGDESK_CHROME_HWND") ?? "0");
        var snapshot = BridgeCall(hostPid, new JsonObject { ["operation"] = "snapshot" });
        var tab = snapshot["tabs"]!.AsArray().Single(t => (string?)t?["title"] == "BgDesk browser input fixture");
        var tabId = (long)tab!["id"]!;
        Assert.IsFalse((bool)tab["active"]!, "The fixture must start as an inactive tab");
        var original = snapshot["tabs"]!.AsArray().Single(t => (long?)t?["window_id"] == (long)tab["window_id"]! && (bool?)t?["active"] == true);
        var originalId = (long)original!["id"]!;
        var navigationTest = Environment.GetEnvironmentVariable("BGDESK_NAVIGATION_TEST") == "1";
        var inputText = navigationTest ? "BgDeskViewerNavigate" : "BgDeskViewer783493";
        using var mcp = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, ArgumentList = { "mcp" } })!;
        try
        {
            await Request(mcp, 1, "initialize", new JsonObject { ["protocolVersion"] = "2025-03-26",
                ["capabilities"] = new JsonObject(), ["clientInfo"] = new JsonObject { ["name"] = "chrome-view-e2e", ["version"] = "1" } });
            await Tool(mcp, 2, "open_window_view", new JsonObject { ["pid"] = chromePid, ["hwnd"] = hwnd,
                ["browser_host_pid"] = hostPid, ["tab_id"] = tabId, ["window_id"] = (long)tab["window_id"]!, ["url"] = (string)tab["url"]! });
            var listed = await Tool(mcp, 3, "list_windows", new JsonObject());
            var windows = JsonNode.Parse((string)listed["content"]![0]!["text"]!)!.AsArray();
            var viewer = windows.First(w => (string?)w?["title"] == $"Window view — PID {chromePid}")!;
            var rect = viewer["rect"]!.AsArray();
            Console.WriteLine("Viewer bounds: " + rect.ToJsonString());
            var shot = await Tool(mcp, 4, "screenshot", new JsonObject());
            var picture = shot["content"]!.AsArray().First(c => (string?)c?["type"] == "image")!;
            await File.WriteAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "chrome-view-before.png"), Convert.FromBase64String((string)picture["data"]!));
            await Tool(mcp, 5, "click", new JsonObject { ["x"] = (int)rect[0]! + 115, ["y"] = (int)rect[1]! + 135 });
            await Task.Delay(500);
            await Tool(mcp, 6, "type", new JsonObject { ["text"] = inputText });
            var deadline = DateTime.UtcNow.AddSeconds(10);
            var title = "";
            while (DateTime.UtcNow < deadline)
            {
                var current = BridgeCall(hostPid, new JsonObject { ["operation"] = "snapshot" });
                title = (string?)current["tabs"]!.AsArray().First(t => (long?)t?["id"] == tabId)!["title"] ?? "";
                if (title.Contains(inputText)) break;
                await Task.Delay(150);
            }
            Assert.IsTrue(title.Contains(inputText), "Chrome did not receive input through the viewer");
            if (navigationTest)
            {
                var current = BridgeCall(hostPid, new JsonObject { ["operation"] = "snapshot" });
                Assert.IsTrue(((string?)current["tabs"]!.AsArray().First(t => (long?)t?["id"] == tabId)!["url"])?.Contains("?navigated=1") == true,
                    "The browser fixture did not navigate");
                await Task.Delay(2000); // Wait for the viewer's next real frame after navigation.
                await Tool(mcp, 61, "click", new JsonObject { ["x"] = (int)rect[0]! + 115, ["y"] = (int)rect[1]! + 135 });
                await Task.Delay(500);
                await Tool(mcp, 62, "type", new JsonObject { ["text"] = "After" });
                var continued = false;
                deadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < deadline)
                {
                    current = BridgeCall(hostPid, new JsonObject { ["operation"] = "snapshot" });
                    continued = ((string?)current["tabs"]!.AsArray().First(t => (long?)t?["id"] == tabId)!["title"])?.Contains("After") == true;
                    if (continued) break;
                    await Task.Delay(150);
                }
                Assert.IsTrue(continued, "The viewer did not continue operating the tab after navigation");
            }
            var foreground = GetForegroundWindow();
            await Tool(mcp, 63, "key", new JsonObject { ["keys"] = "ctrl+a" });
            await Task.Delay(500);
            var afterShortcut = BridgeCall(hostPid, new JsonObject { ["operation"] = "snapshot" });
            Console.WriteLine("Shortcut event: " + (string?)afterShortcut["tabs"]!.AsArray().First(t => (long?)t?["id"] == tabId)!["title"]);
            await Tool(mcp, 64, "type", new JsonObject { ["text"] = "BgDeskReplaced" });
            var replaced = false;
            deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                var current = BridgeCall(hostPid, new JsonObject { ["operation"] = "snapshot" });
                replaced = (string?)current["tabs"]!.AsArray().First(t => (long?)t?["id"] == tabId)!["title"] == "BgDesk browser input fixture: BgDeskReplaced";
                if (replaced) break;
                await Task.Delay(150);
            }
            Assert.IsTrue(replaced, "The browser shortcut did not select and replace the input text");
            Assert.AreEqual(foreground, GetForegroundWindow(), "The shortcut changed the source session foreground window");
            await Tool(mcp, 65, "scroll", new JsonObject { ["x"] = (int)rect[0]! + 400, ["y"] = (int)rect[1]! + 350, ["direction"] = "down", ["amount"] = 3 });
            var scrolled = false;
            deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                var current = BridgeCall(hostPid, new JsonObject { ["operation"] = "snapshot" });
                var currentTitle = (string?)current["tabs"]!.AsArray().First(t => (long?)t?["id"] == tabId)!["title"];
                var scrollMatch = Regex.Match(currentTitle ?? "", @"^BgDesk browser input fixture: scroll (\d+)$");
                scrolled = scrollMatch.Success && int.Parse(scrollMatch.Groups[1].Value) > 0;
                if (scrolled) break;
                await Task.Delay(150);
            }
            Assert.IsTrue(scrolled, "The browser page did not scroll through the viewer");
            await Tool(mcp, 7, "desktop_stop", new JsonObject());
            deadline = DateTime.UtcNow.AddSeconds(10);
            var restored = false;
            while (DateTime.UtcNow < deadline)
            {
                var current = BridgeCall(hostPid, new JsonObject { ["operation"] = "snapshot" });
                var expectedActiveId = navigationTest ? tabId : originalId;
                var expectedSelected = current["tabs"]!.AsArray().Any(t => (long?)t?["id"] == expectedActiveId && (bool?)t?["active"] == true);
                if (expectedSelected)
                {
                    var currentTab = current["tabs"]!.AsArray().First(t => (long?)t?["id"] == tabId)!;
                    var probeLease = Guid.NewGuid().ToString("N");
                    try
                    {
                        BridgeCall(hostPid, new JsonObject { ["operation"] = "select_without_focus", ["window_id"] = (long)tab["window_id"]!,
                            ["tab_id"] = tabId, ["url"] = (string)currentTab["url"]!, ["lease"] = probeLease });
                        BridgeCall(hostPid, new JsonObject { ["operation"] = "restore_without_focus", ["window_id"] = (long)tab["window_id"]!, ["lease"] = probeLease });
                        restored = true;
                        break;
                    }
                    catch (AssertFailedException) { /* The viewer still owns the selection. */ }
                }
                await Task.Delay(150);
            }
            Assert.IsTrue(restored, navigationTest ? "Closing the viewer overrode the navigated tab" : "Closing the viewer did not restore the original browser tab");
        }
        finally
        {
            try { mcp.StandardInput.Close(); } catch (IOException) { }
            try { await mcp.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (TimeoutException) { mcp.Kill(); await mcp.WaitForExitAsync(); }
        }
    }

    [TestMethod, Timeout(120000)]
    public async Task RealChromeWindowAcceptsBackgroundInputThroughSourceHelper()
    {
        var exe = Environment.GetEnvironmentVariable("BGDESK_TEST_EXE") ?? throw new AssertFailedException("BGDESK_TEST_EXE missing");
        var chromePid = int.Parse(Environment.GetEnvironmentVariable("BGDESK_CHROME_PID") ?? "0");
        var hostPid = int.Parse(Environment.GetEnvironmentVariable("BGDESK_CHROME_HOST_PID") ?? "0");
        var hwnd = long.Parse(Environment.GetEnvironmentVariable("BGDESK_CHROME_HWND") ?? "0");
        Assert.IsTrue(chromePid > 0 && hostPid > 0 && hwnd > 0, "Disposable Chrome identity is missing");
        var snapshot = BridgeCall(hostPid, new JsonObject { ["operation"]="snapshot" });
        var tab = snapshot["tabs"]!.AsArray().Single(t => (string?)t?["title"] == "BgDesk browser input fixture");
        var tabId = (long)tab!["id"]!; var windowId = (long)tab["window_id"]!; var url = (string)tab["url"]!;
        var pipeName = "bgdesk-window-source-" + Guid.NewGuid().ToString("N");
        var resultPath = Path.Combine(Path.GetTempPath(), "bgdesk-browser-source-" + Guid.NewGuid().ToString("N") + ".txt");
        using var mcp = Process.Start(new ProcessStartInfo(exe) { UseShellExecute=false, CreateNoWindow=true,
            RedirectStandardInput=true, RedirectStandardOutput=true, RedirectStandardError=true, ArgumentList={ "mcp" } })!;
        try
        {
            await Request(mcp, 1, "initialize", new JsonObject { ["protocolVersion"]="2025-03-26",
                ["capabilities"]=new JsonObject(), ["clientInfo"]=new JsonObject { ["name"]="chrome-source-e2e", ["version"]="1" } });
            var script = Path.Combine(AppContext.BaseDirectory, "start-browser-source.ps1");
            var helper = Path.Combine(Path.GetDirectoryName(exe)!, "bgdeskw.exe");
            await Tool(mcp, 2, "launch", new JsonObject { ["command"]="powershell.exe",
                ["args"]=$"-NoProfile -File \"{script}\" -Exe \"{helper}\" -TargetPid {chromePid} -Handle {hwnd} -PipeName {pipeName} -HostPid {hostPid} -TabId {tabId} -WindowId {windowId} -Url \"{url}\" -ResultPath \"{resultPath}\"" });
            using (var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
            {
            await pipe.ConnectAsync(20000);
            using var input = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            using var output = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush=true };
            async Task Invoke(JsonObject q) {
                await output.WriteLineAsync(q.ToJsonString());
                var line = await input.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
                var reply = JsonNode.Parse(line ?? throw new AssertFailedException("Browser helper disconnected"))!;
                Assert.IsNull(reply["error"], reply.ToJsonString());
                if ((string?)q["op"] != "frame") Console.WriteLine("Browser input reply: " + reply.ToJsonString());
            }
            await Invoke(new JsonObject { ["op"]="frame" });
            await Invoke(new JsonObject { ["op"]="click", ["x"]=150, ["y"]=110 });
            var clickDeadline = DateTime.UtcNow.AddSeconds(5);
            var focused = false;
            while (DateTime.UtcNow < clickDeadline)
            {
                var current = BridgeCall(hostPid, new JsonObject { ["operation"]="snapshot" });
                focused = (string?)current["tabs"]!.AsArray().First(t => (long?)t?["id"] == tabId)!["title"] == "BgDesk browser input fixture: focused";
                if (focused) break;
                await Task.Delay(150);
            }
            Assert.IsTrue(focused, "The actual Chrome page did not focus its input after the background click");
            await Invoke(new JsonObject { ["op"]="text", ["text"]="BgDeskChrome783493" });
            var until = DateTime.UtcNow.AddSeconds(10);
            var title = "";
            while (DateTime.UtcNow < until)
            {
                var current = BridgeCall(hostPid, new JsonObject { ["operation"]="snapshot" });
                title = (string?)current["tabs"]!.AsArray().First(t => (long?)t?["id"] == tabId)!["title"] ?? "";
                if (title.Contains("BgDeskChrome783493")) break;
                await Task.Delay(150);
            }
            Assert.IsTrue(title.Contains("BgDeskChrome783493"), "The actual Chrome page did not receive background input");
            }
            var exitDeadline = DateTime.UtcNow.AddSeconds(15);
            while (!File.Exists(resultPath) && DateTime.UtcNow < exitDeadline) await Task.Delay(100);
            Assert.IsTrue(File.Exists(resultPath), "Browser source did not exit after the view disconnected");
            Assert.AreEqual("0", (await File.ReadAllTextAsync(resultPath)).Trim(), "Browser source failed during cleanup");
            await Tool(mcp, 3, "desktop_stop", new JsonObject());
        }
        finally
        {
            var cleanupDeadline = DateTime.UtcNow.AddSeconds(10);
            while (!File.Exists(resultPath) && DateTime.UtcNow < cleanupDeadline) await Task.Delay(100);
            try { mcp.StandardInput.Close(); } catch (IOException) { }
            try { await mcp.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (TimeoutException) { mcp.Kill(); await mcp.WaitForExitAsync(); }
            if (File.Exists(resultPath)) File.Delete(resultPath);
            if (File.Exists(resultPath + ".pid")) File.Delete(resultPath + ".pid");
        }
    }

    [TestMethod, Timeout(120000)]
    public async Task RealChromeBridgeSelectsAndRestoresWithoutFocusingWindow()
    {
        var exe = Environment.GetEnvironmentVariable("BGDESK_TEST_EXE") ?? throw new AssertFailedException("BGDESK_TEST_EXE missing");
        var bridgeExe = Environment.GetEnvironmentVariable("BGDESK_BROWSER_BRIDGE_EXE") ?? throw new AssertFailedException("BGDESK_BROWSER_BRIDGE_EXE missing");
        using var mcp = Process.Start(new ProcessStartInfo(exe) {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, ArgumentList = { "mcp" } })!;
        try
        {
            await Request(mcp, 1, "initialize", new JsonObject { ["protocolVersion"]="2025-03-26",
                ["capabilities"]=new JsonObject(), ["clientInfo"]=new JsonObject { ["name"]="bridge-e2e", ["version"]="1" } });
            var session = Process.GetCurrentProcess().SessionId;
            var until = DateTime.UtcNow.AddSeconds(35);
            int hostPid = 0;
            while (DateTime.UtcNow < until)
            {
                var candidates = Process.GetProcessesByName("notepad-browser-bridge");
                try { hostPid = candidates.Where(p => p.SessionId != session &&
                    string.Equals(p.MainModule?.FileName, Path.GetFullPath(bridgeExe), StringComparison.OrdinalIgnoreCase))
                    .Select(p => p.Id).FirstOrDefault(); }
                finally { foreach (var p in candidates) p.Dispose(); }
                if (hostPid != 0 && File.Exists(BridgePath(hostPid))) break;
                await Task.Delay(500);
            }
            Assert.AreNotEqual(0, hostPid, "Chrome did not connect the disposable native host. The browser may not permit loading unpacked extensions via command line.");
            var snapshot = BridgeCall(hostPid, new JsonObject { ["operation"]="snapshot" });
            var tabs = snapshot["tabs"]!.AsArray();
            var active = tabs.FirstOrDefault(t => (bool?)t?["active"] == true && ((string?)t?["url"])?.StartsWith("https://example.") == true);
            Assert.IsNotNull(active, "Disposable Chrome active tab is missing");
            var windowId = (long)active!["window_id"]!;
            var inactive = tabs.FirstOrDefault(t => (long?)t?["window_id"] == windowId && (bool?)t?["active"] == false && ((string?)t?["url"])?.StartsWith("https://example.") == true);
            Assert.IsNotNull(inactive, "Disposable Chrome inactive tab is missing");
            var tabId = (long)inactive!["id"]!; var url = (string)inactive["url"]!; var lease = Guid.NewGuid().ToString("N");
            BridgeCall(hostPid, new JsonObject { ["operation"]="select_without_focus", ["window_id"]=windowId, ["tab_id"]=tabId, ["url"]=url, ["lease"]=lease });
            BridgeCall(hostPid, new JsonObject { ["operation"]="check_without_focus", ["window_id"]=windowId, ["url"]=url, ["lease"]=lease });
            var restored = BridgeCall(hostPid, new JsonObject { ["operation"]="restore_without_focus", ["window_id"]=windowId, ["lease"]=lease });
            Assert.AreEqual(true, (bool?)restored["restored"], restored.ToJsonString());
            var after = BridgeCall(hostPid, new JsonObject { ["operation"]="snapshot" });
            Assert.AreEqual(true, (bool?)after["tabs"]!.AsArray().First(t => (long?)t?["id"] == (long)active["id"]! )!["active"]);
            var secondLease = Guid.NewGuid().ToString("N");
            BridgeCall(hostPid, new JsonObject { ["operation"]="select_without_focus", ["window_id"]=windowId, ["tab_id"]=tabId, ["url"]=url, ["lease"]=secondLease });
            BridgeCall(hostPid, new JsonObject { ["operation"]="activate", ["url"]=(string)active["url"]! });
            var preserved = BridgeCall(hostPid, new JsonObject { ["operation"]="restore_without_focus", ["window_id"]=windowId, ["lease"]=secondLease });
            Assert.AreEqual(false, (bool?)preserved["restored"], "A later tab selection must not be overwritten");
            Assert.AreEqual("selection_changed", (string?)preserved["reason"]);
            var afterChange = BridgeCall(hostPid, new JsonObject { ["operation"]="snapshot" });
            Assert.AreEqual(true, (bool?)afterChange["tabs"]!.AsArray().First(t => (long?)t?["id"] == (long)active["id"]! )!["active"]);
        }
        finally
        {
            try { mcp.StandardInput.Close(); } catch (IOException) { }
            try { await mcp.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (TimeoutException) { mcp.Kill(); await mcp.WaitForExitAsync(); }
        }
    }

    static string BridgePath(int pid) => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NotepadManager", "BrowserBridge", $"bridge-{pid}.json");
    static JsonObject BridgeCall(int pid, JsonObject request)
    {
        var endpoint = JsonNode.Parse(File.ReadAllText(BridgePath(pid)))!;
        var id = Guid.NewGuid().ToString("N"); request["id"] = id;
        var bytes = Encoding.UTF8.GetBytes(new JsonObject { ["token"]=(string)endpoint["token"]!, ["request"]=request }.ToJsonString());
        using var client = new TcpClient("127.0.0.1", (int)endpoint["port"]!);
        using var stream = client.GetStream(); stream.ReadTimeout = 5000;
        using var writer = new BinaryWriter(stream, Encoding.UTF8, true); using var reader = new BinaryReader(stream, Encoding.UTF8, true);
        writer.Write(bytes.Length); writer.Write(bytes); writer.Flush();
        var size = reader.ReadInt32(); Assert.IsTrue(size > 0 && size <= 1_048_576);
        var data = reader.ReadBytes(size); Assert.AreEqual(size, data.Length);
        var response = JsonNode.Parse(data)!.AsObject();
        Assert.AreEqual(id, (string?)response["id"]); Assert.AreEqual(true, (bool?)response["ok"], response.ToJsonString());
        return response;
    }

    [TestMethod, Timeout(60000)]
    public async Task SourceHelperSupportsShortcutOnNativeControl()
    {
        var exe = Environment.GetEnvironmentVariable("BGDESK_TEST_EXE") ?? throw new AssertFailedException("BGDESK_TEST_EXE missing");
        var infoPath = Path.Combine(Path.GetTempPath(), "bgdesk-window-" + Guid.NewGuid().ToString("N") + ".json");
        using var fixture = Process.Start(new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardError = true, ArgumentList = { "-NoProfile", "-File", Path.Combine(AppContext.BaseDirectory, "window-native-fixture.ps1"), "-InfoPath", infoPath } })!;
        Process? helper = null;
        try
        {
            var until = DateTime.UtcNow.AddSeconds(20);
            while (!File.Exists(infoPath) && !fixture.HasExited && DateTime.UtcNow < until) await Task.Delay(100);
            Assert.IsTrue(File.Exists(infoPath), fixture.HasExited ? await fixture.StandardError.ReadToEndAsync() : "Fixture did not start");
            var info = JsonNode.Parse(await File.ReadAllTextAsync(infoPath))!;
            var sourceWindow = new IntPtr((long)info["window"]!);
            Assert.IsTrue(GetWindowRect(sourceWindow, out var initialBounds));
            var pipeName = "bgdesk-window-source-" + Guid.NewGuid().ToString("N");
            helper = Process.Start(new ProcessStartInfo(Path.Combine(Path.GetDirectoryName(exe)!, "bgdeskw.exe")) {
                UseShellExecute = false, CreateNoWindow = true,
                ArgumentList = { "window-source", fixture.Id.ToString(), fixture.StartTime.ToUniversalTime().Ticks.ToString(), ((long)info["window"]!).ToString(), pipeName }
            })!;
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(15000);
            Assert.IsTrue(GetWindowRect(sourceWindow, out var parkedBounds));
            Assert.AreNotEqual(initialBounds.Left, parkedBounds.Left, "The source was not parked for the handoff");
            Assert.IsTrue(parkedBounds.Right <= GetSystemMetrics(76), "The parked source remains on the visible virtual desktop");
            using var input = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            using var output = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            async Task Invoke(JsonObject q) {
                await output.WriteLineAsync(q.ToJsonString());
                var r = JsonNode.Parse((await input.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)))!)!;
                Console.WriteLine("Source reply: " + r.ToJsonString());
                Assert.IsNull(r["error"], r.ToJsonString());
            }
            await Invoke(new JsonObject { ["op"]="click", ["x"]=200, ["y"]=150 });
            await Invoke(new JsonObject { ["op"]="text", ["text"]="old text" });
            await Invoke(new JsonObject { ["op"]="chord", ["key"]=65, ["ctrl"]=true });
            await Invoke(new JsonObject { ["op"]="text", ["text"]="new text" });
            await Task.Delay(500);
            var text = new StringBuilder(256);
            SendMessageTimeout(new IntPtr((long)info["edit"]!), 0x000d, new IntPtr(text.Capacity), text, 2, 1000, out _);
            Assert.AreEqual("new text", text.ToString(), "The source helper did not apply Ctrl+A");
            Assert.IsTrue(SetWindowPos(sourceWindow, IntPtr.Zero, parkedBounds.Left + 10, parkedBounds.Top, 0, 0, 0x0001 | 0x0004 | 0x0010));
            await output.WriteLineAsync(new JsonObject { ["op"] = "text", ["text"] = "must not be sent" }.ToJsonString());
            var rejected = JsonNode.Parse((await input.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)))!)!;
            StringAssert.Contains((string)rejected["error"]!, "source window moved");
            text.Clear();
            SendMessageTimeout(new IntPtr((long)info["edit"]!), 0x000d, new IntPtr(text.Capacity), text, 2, 1000, out _);
            Assert.AreEqual("new text", text.ToString(), "Input reached the source after its position changed");
            Assert.IsTrue(SetWindowPos(sourceWindow, IntPtr.Zero, parkedBounds.Left, parkedBounds.Top, 0, 0, 0x0001 | 0x0004 | 0x0010));
            helper.Kill(); await helper.WaitForExitAsync();
            until = DateTime.UtcNow.AddSeconds(10);
            var restored = false;
            while (DateTime.UtcNow < until)
            {
                restored = GetWindowRect(sourceWindow, out var current) && current.Left == initialBounds.Left && current.Top == initialBounds.Top;
                if (restored) break;
                await Task.Delay(100);
            }
            GetWindowRect(sourceWindow, out var finalBounds);
            Assert.IsTrue(restored, $"The window was not restored after the helper exited unexpectedly: expected {initialBounds.Left},{initialBounds.Top}; got {finalBounds.Left},{finalBounds.Top}; parked {parkedBounds.Left},{parkedBounds.Top}");
            Assert.IsFalse(fixture.HasExited, "Window recovery must not stop the source application");
        }
        finally
        {
            if (helper is not null) { if (!helper.HasExited) { helper.Kill(); await helper.WaitForExitAsync(); } helper.Dispose(); }
            if (!fixture.HasExited) { fixture.Kill(); await fixture.WaitForExitAsync(); }
            if (File.Exists(infoPath)) File.Delete(infoPath);
        }
    }

    [TestMethod, Timeout(60000)]
    public async Task SourceHelperRestoresWindowWhenViewCloses()
    {
        var exe = Environment.GetEnvironmentVariable("BGDESK_TEST_EXE") ?? throw new AssertFailedException("BGDESK_TEST_EXE missing");
        var infoPath = Path.Combine(Path.GetTempPath(), "bgdesk-window-" + Guid.NewGuid().ToString("N") + ".json");
        using var fixture = Process.Start(new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardError = true, ArgumentList = { "-NoProfile", "-File", Path.Combine(AppContext.BaseDirectory, "window-native-fixture.ps1"), "-InfoPath", infoPath } })!;
        Process? helper = null;
        try
        {
            var until = DateTime.UtcNow.AddSeconds(20);
            while (!File.Exists(infoPath) && !fixture.HasExited && DateTime.UtcNow < until) await Task.Delay(100);
            Assert.IsTrue(File.Exists(infoPath), "Fixture did not start");
            var info = JsonNode.Parse(await File.ReadAllTextAsync(infoPath))!;
            var hwnd = new IntPtr((long)info["window"]!);
            Assert.IsTrue(GetWindowRect(hwnd, out var before));
            var name = "bgdesk-window-source-" + Guid.NewGuid().ToString("N");
            helper = Process.Start(new ProcessStartInfo(Path.Combine(Path.GetDirectoryName(exe)!, "bgdeskw.exe")) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
                ArgumentList = { "window-source", fixture.Id.ToString(), fixture.StartTime.ToUniversalTime().Ticks.ToString(), hwnd.ToInt64().ToString(), name } })!;
            using (var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous))
            {
                await pipe.ConnectAsync(15000);
                Assert.IsTrue(GetWindowRect(hwnd, out var parked));
                Assert.AreNotEqual(before.Left, parked.Left, "The source was not parked");
                Assert.IsTrue(parked.Right <= GetSystemMetrics(76), "The parked source remains on the visible virtual desktop");
                var input = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
                var output = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                await output.WriteLineAsync("{\"op\":\"frame\"}");
                var response = JsonNode.Parse((await input.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)))!)!;
                Assert.IsNotNull(response["png"], "Source did not provide a real window frame");
            }
            await helper.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.AreEqual(0, helper.ExitCode, "Source helper could not restore the window: " + await helper.StandardError.ReadToEndAsync());
            Assert.IsTrue(GetWindowRect(hwnd, out var after));
            Assert.AreEqual(before.Left, after.Left);
            Assert.AreEqual(before.Top, after.Top);
            Assert.IsFalse(fixture.HasExited, "Closing the view stopped the source application");
        }
        finally
        {
            if (helper is not null) { if (!helper.HasExited) { helper.Kill(); await helper.WaitForExitAsync(); } helper.Dispose(); }
            if (!fixture.HasExited) { fixture.Kill(); await fixture.WaitForExitAsync(); }
            if (File.Exists(infoPath)) File.Delete(infoPath);
        }
    }

    [TestMethod, Timeout(120000)]
    public async Task InteractiveNativeViewTypesWithoutActivatingSource()
    {
        var exe = Environment.GetEnvironmentVariable("BGDESK_TEST_EXE") ?? throw new AssertFailedException("BGDESK_TEST_EXE missing");
        var infoPath = Path.Combine(Path.GetTempPath(), "bgdesk-window-" + Guid.NewGuid().ToString("N") + ".json");
        await WaitForSourceInputIdle();
        var foreground = GetForegroundWindow();
        Assert.IsTrue(GetCursorPos(out var cursor));
        var inputBefore = LastInputTick();
        using var fixture = Process.Start(new ProcessStartInfo("powershell.exe") {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
            ArgumentList = { "-NoProfile", "-File", Path.Combine(AppContext.BaseDirectory, "window-native-fixture.ps1"), "-InfoPath", infoPath }
        }) ?? throw new AssertFailedException("Cannot start native fixture");
        using var mcp = Process.Start(new ProcessStartInfo(exe) {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, ArgumentList = { "mcp" }
        }) ?? throw new AssertFailedException("Cannot start MCP");
        try
        {
            var until = DateTime.UtcNow.AddSeconds(20);
            while (!File.Exists(infoPath) && !fixture.HasExited && DateTime.UtcNow < until) await Task.Delay(100);
            Assert.IsTrue(File.Exists(infoPath), fixture.HasExited ? await fixture.StandardError.ReadToEndAsync() : "Fixture did not start");
            var info = JsonNode.Parse(await File.ReadAllTextAsync(infoPath))!;
            var top = (long)info["window"]!; var edit = new IntPtr((long)info["edit"]!);
            await Request(mcp, 1, "initialize", new JsonObject { ["protocolVersion"]="2025-03-26",
                ["capabilities"]=new JsonObject(), ["clientInfo"]=new JsonObject { ["name"]="native-window-e2e", ["version"]="1" } });
            await Tool(mcp, 2, "open_window_view", new JsonObject { ["pid"] = fixture.Id, ["hwnd"] = top });
            var listed = await Tool(mcp, 3, "list_windows", new JsonObject());
            var windows = JsonNode.Parse((string)listed["content"]![0]!["text"]!)!.AsArray();
            var viewer = windows.First(w => (string?)w?["title"] == $"Window view — PID {fixture.Id}")!;
            var rect = viewer["rect"]!.AsArray();
            var x = (int)rect[0]! + 200;
            var y = (int)rect[1]! + 150;
            Console.WriteLine("Viewer bounds: " + rect.ToJsonString());
            Console.WriteLine("Click: " + (await Tool(mcp, 4, "click", new JsonObject { ["x"] = x, ["y"] = y })).ToJsonString());
            await Task.Delay(750);
            var afterClick = await Tool(mcp, 40, "screenshot", new JsonObject());
            var clickShot = afterClick["content"]!.AsArray().First(c => (string?)c?["type"] == "image")!;
            await File.WriteAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "native-window-after-click.png"), Convert.FromBase64String((string)clickShot["data"]!));
            Console.WriteLine("Type: " + (await Tool(mcp, 5, "type", new JsonObject { ["text"] = "BgDeskTest783493" })).ToJsonString());
            var screenshot = await Tool(mcp, 50, "screenshot", new JsonObject());
            var shot = screenshot["content"]!.AsArray().First(c => (string?)c?["type"] == "image")!;
            await File.WriteAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "native-window-interactive.png"), Convert.FromBase64String((string)shot["data"]!));
            until = DateTime.UtcNow.AddSeconds(10);
            var observed = "";
            while (DateTime.UtcNow < until)
            {
                var text = new StringBuilder(256);
                if (SendMessageTimeout(edit, 0x000d, new IntPtr(text.Capacity), text, 2, 1000, out _) != IntPtr.Zero) observed = text.ToString();
                if (observed == "BgDeskTest783493") break;
                await Task.Delay(100);
            }
            Assert.AreEqual("BgDeskTest783493", observed, "The actual source edit control did not receive the text");
            await Tool(mcp, 51, "key", new JsonObject { ["keys"] = "ctrl+a" });
            await Task.Delay(500);
            var afterKey = await Tool(mcp, 53, "screenshot", new JsonObject());
            var keyShot = afterKey["content"]!.AsArray().First(c => (string?)c?["type"] == "image")!;
            await File.WriteAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "native-window-after-key.png"), Convert.FromBase64String((string)keyShot["data"]!));
            await Tool(mcp, 52, "type", new JsonObject { ["text"] = "Δelta" });
            until = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < until)
            {
                var text = new StringBuilder(256);
                if (SendMessageTimeout(edit, 0x000d, new IntPtr(text.Capacity), text, 2, 1000, out _) != IntPtr.Zero) observed = text.ToString();
                if (observed == "Δelta") break;
                await Task.Delay(100);
            }
            Assert.AreEqual("Δelta", observed, "Shortcut selection and Unicode input did not reach the source edit control");
            var foregroundAfter = GetForegroundWindow();
            Assert.IsTrue(GetCursorPos(out var after));
            var inputAfter = LastInputTick();
            Console.WriteLine($"Source-session last input tick: {inputBefore} -> {inputAfter}");
            Assert.AreEqual(foreground, foregroundAfter, $"The source session foreground window changed; last input tick changed from {inputBefore} to {inputAfter}");
            Assert.AreEqual(cursor.X, after.X, $"The source pointer moved; last input tick changed from {inputBefore} to {inputAfter}");
            Assert.AreEqual(cursor.Y, after.Y, $"The source pointer moved; last input tick changed from {inputBefore} to {inputAfter}");
            await Tool(mcp, 6, "desktop_stop", new JsonObject());
            fixture.Refresh(); Assert.IsFalse(fixture.HasExited, "Closing the view stopped the source");
        }
        finally
        {
            try { mcp.StandardInput.Close(); } catch (IOException) { }
            try { await mcp.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (TimeoutException) { mcp.Kill(); await mcp.WaitForExitAsync(); }
            fixture.Refresh(); if (!fixture.HasExited) { fixture.Kill(); await fixture.WaitForExitAsync(); }
            if (File.Exists(infoPath)) File.Delete(infoPath);
        }
    }

    [StructLayout(LayoutKind.Sequential)] struct NativePoint { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct NativeRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr window, out NativeRect rect);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    [StructLayout(LayoutKind.Sequential)] struct LastInputInfo { public uint Size, Time; }
    static uint LastInputTick()
    {
        var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        if (!GetLastInputInfo(ref info)) throw new InvalidOperationException("Could not inspect source-session input activity");
        return info.Time;
    }
    static async Task WaitForSourceInputIdle()
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        var last = LastInputTick();
        var stableSince = DateTime.UtcNow;
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(250);
            var current = LastInputTick();
            if (current != last) { last = current; stableSince = DateTime.UtcNow; }
            if (DateTime.UtcNow - stableSince >= TimeSpan.FromSeconds(3)) return;
        }
        Assert.Fail("The source session did not become idle; pointer-isolation validation cannot run reliably");
    }
    [DllImport("user32.dll", SetLastError=true)] static extern bool GetLastInputInfo(ref LastInputInfo info);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool GetCursorPos(out NativePoint point);
    [DllImport("user32.dll", EntryPoint="SendMessageTimeoutW", CharSet=CharSet.Unicode)]
    static extern IntPtr SendMessageTimeout(IntPtr h, uint msg, IntPtr w, StringBuilder text, uint flags, uint timeout, out IntPtr result);

    [TestMethod, Timeout(120000)]
    public async Task ExistingChromeWindowCanBeViewedInBackgroundWithoutMovingIt()
    {
        var exe = Environment.GetEnvironmentVariable("BGDESK_TEST_EXE") ?? throw new AssertFailedException("BGDESK_TEST_EXE missing");
        using var chrome = Process.GetProcessesByName("chrome").FirstOrDefault(p => p.MainWindowHandle != IntPtr.Zero)
            ?? throw new AssertFailedException("No accessible Chrome window in the host session");
        var originalSession = chrome.SessionId;
        var handle = chrome.MainWindowHandle.ToInt64();
        var pipe = "bgdesk-window-probe-" + Guid.NewGuid().ToString("N");
        using var source = Process.Start(new ProcessStartInfo("powershell.exe") {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { "-NoProfile", "-File", Path.Combine(AppContext.BaseDirectory, "window-stream.ps1"),
                "-PipeName", pipe, "-TargetPid", chrome.Id.ToString(), "-Handle", handle.ToString(),
                "-Started", chrome.StartTime.ToUniversalTime().Ticks.ToString() }
        }) ?? throw new AssertFailedException("Cannot start capture source");
        using var mcp = Process.Start(new ProcessStartInfo(exe) {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, ArgumentList = { "mcp" },
        }) ?? throw new AssertFailedException("Cannot start BgDesk MCP");
        try
        {
            var ready = await source.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20));
            Assert.AreEqual("READY", ready, source.HasExited ? await source.StandardError.ReadToEndAsync() : "Capture source did not start");
            await Request(mcp, 1, "initialize", new JsonObject { ["protocolVersion"]="2025-03-26",
                ["capabilities"]=new JsonObject(), ["clientInfo"]=new JsonObject { ["name"]="chrome-view-e2e", ["version"]="1" } });
            var viewerPath = Path.Combine(AppContext.BaseDirectory, "window-view.ps1");
            await Tool(mcp, 2, "launch", new JsonObject { ["command"]="powershell.exe",
                ["args"]=$"-NoProfile -File \"{viewerPath}\" -PipeName {pipe}" });
            var until = DateTime.UtcNow.AddSeconds(30);
            var live = false;
            while (DateTime.UtcNow < until)
            {
                var windows = await Tool(mcp, 3, "list_windows", new JsonObject());
                live = ((string)windows["content"]![0]!["text"]!).Contains("Chrome read-only - live ");
                if (live) break;
                await Task.Delay(500);
            }
            Assert.IsTrue(live, source.HasExited ? await source.StandardError.ReadToEndAsync() : "Viewer did not display a frame");
            var screenshot = await Tool(mcp, 4, "screenshot", new JsonObject());
            var image = screenshot["content"]!.AsArray().First(x => (string?)x?["type"] == "image")!;
            Assert.IsTrue(((string)image["data"]!).Length > 1000, "BgDesk screenshot was empty");
            await Tool(mcp, 5, "desktop_stop", new JsonObject());
            await source.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            chrome.Refresh();
            Assert.IsFalse(chrome.HasExited, "The Chrome source must remain open");
            Assert.AreEqual(originalSession, chrome.SessionId, "The source process must remain in its session");
        }
        finally
        {
            if (!source.HasExited) { source.Kill(); await source.WaitForExitAsync(); }
            try { mcp.StandardInput.Close(); } catch (IOException) { }
            try { await mcp.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (TimeoutException) { mcp.Kill(); await mcp.WaitForExitAsync(); }
        }
    }

    [TestMethod, Timeout(120000)]
    public async Task ConPtyConsoleCanBeViewedWithoutStoppingItsProcess()
    {
        var exe = Environment.GetEnvironmentVariable("BGDESK_TEST_EXE") ?? throw new AssertFailedException("BGDESK_TEST_EXE missing");
        var fixturePath = Path.Combine(AppContext.BaseDirectory, "fixture.ps1");
        var inspectPath = Path.Combine(AppContext.BaseDirectory, "inspect-view.ps1");
        var resultPath = Path.Combine(AppContext.BaseDirectory, $"conpty-view-{Guid.NewGuid():N}.json");
        using var fixture = new PseudoConsoleFixture(fixturePath);
        using var mcp = Process.Start(new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, ArgumentList = { "mcp" },
        }) ?? throw new AssertFailedException("Could not start BgDesk MCP");
        try
        {
            var until = DateTime.UtcNow.AddSeconds(15);
            while (!fixture.Saw("BGDESK_UPDATED_783493") && DateTime.UtcNow < until) await Task.Delay(200);
            Assert.IsTrue(fixture.Saw("BGDESK_UPDATED_783493"), "ConPTY did not emit the actual fixture output: " + fixture.Observed);
            await Request(mcp, 1, "initialize", new JsonObject { ["protocolVersion"]="2025-03-26",
                ["capabilities"]=new JsonObject(), ["clientInfo"]=new JsonObject { ["name"]="conpty-e2e", ["version"]="1" } });
            var opened = await Tool(mcp, 2, "open_console_view", new JsonObject { ["pid"] = fixture.Process.Id });
            var text = (string)opened["content"]![0]!["text"]!;
            var match = Regex.Match(text, @"viewer pid (\d+), transport (direct|relay)");
            Assert.IsTrue(match.Success, text);
            var viewerPid = int.Parse(match.Groups[1].Value);
            await Tool(mcp, 3, "launch", new JsonObject { ["command"]="powershell.exe",
                ["args"]=$"-NoProfile -File \"{inspectPath}\" -ViewerPid {viewerPid} -OutputPath \"{resultPath}\"" });
            until = DateTime.UtcNow.AddSeconds(35);
            while (!File.Exists(resultPath) && DateTime.UtcNow < until) await Task.Delay(250);
            Assert.IsTrue(File.Exists(resultPath), "ConPTY viewer inspection did not finish");
            var inspected = JsonNode.Parse(await File.ReadAllTextAsync(resultPath))!.AsObject();
            Assert.AreEqual(true, (bool?)inspected["matched"], inspected.ToJsonString());
            Assert.AreEqual(true, (bool?)inspected["separateRows"], inspected.ToJsonString());
            await Tool(mcp, 4, "desktop_stop", new JsonObject());
            fixture.Process.Refresh();
            Assert.IsFalse(fixture.Process.HasExited, "Closing the view must not stop the ConPTY target");
        }
        finally
        {
            try { mcp.StandardInput.Close(); } catch (IOException) { }
            try { await mcp.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (TimeoutException) { mcp.Kill(); await mcp.WaitForExitAsync(); }
        }
    }

    [TestMethod, Timeout(120000)]
    public async Task WindowsTerminalConptyReportsActualReadOnlySupport()
    {
        var exe = Environment.GetEnvironmentVariable("BGDESK_TEST_EXE") ?? throw new AssertFailedException("BGDESK_TEST_EXE missing");
        var fixturePath = Path.Combine(AppContext.BaseDirectory, "fixture.ps1");
        var inspectPath = Path.Combine(AppContext.BaseDirectory, "inspect-view.ps1");
        var idPath = Path.Combine(AppContext.BaseDirectory, $"terminal-pid-{Guid.NewGuid():N}.txt");
        var resultPath = Path.Combine(AppContext.BaseDirectory, $"terminal-view-{Guid.NewGuid():N}.json");
        var startTerminalPath = Path.Combine(AppContext.BaseDirectory, "start-terminal.ps1");
        var errorPath = Path.Combine(AppContext.BaseDirectory, $"terminal-error-{Guid.NewGuid():N}.txt");
        using var mcp = Process.Start(new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, ArgumentList = { "mcp" },
        }) ?? throw new AssertFailedException("Could not start BgDesk MCP");
        Process? fixture = null;
        try
        {
            await Request(mcp, 1, "initialize", new JsonObject { ["protocolVersion"]="2025-03-26",
                ["capabilities"]=new JsonObject(), ["clientInfo"]=new JsonObject { ["name"]="terminal-e2e", ["version"]="1" } });
            await Tool(mcp, 2, "launch", new JsonObject { ["command"]="powershell.exe",
                ["args"]=$"-NoProfile -File \"{startTerminalPath}\" -FixturePath \"{fixturePath}\" -InfoPath \"{idPath}\" -ErrorPath \"{errorPath}\"" });
            var until = DateTime.UtcNow.AddSeconds(25);
            while (!File.Exists(idPath) && DateTime.UtcNow < until) await Task.Delay(250);
            Assert.IsTrue(File.Exists(idPath), "Windows Terminal did not start the disposable PowerShell tab: " + (File.Exists(errorPath) ? await File.ReadAllTextAsync(errorPath) : "no startup error reported"));
            var pid = int.Parse((await File.ReadAllTextAsync(idPath)).Trim());
            fixture = Process.GetProcessById(pid);
            Assert.AreNotEqual(Process.GetCurrentProcess().SessionId, fixture.SessionId, "Fixture must remain in the background session");
            var response = await Request(mcp, 3, "tools/call", new JsonObject { ["name"]="open_console_view",
                ["arguments"]=new JsonObject { ["pid"]=pid } });
            var result = response["result"]!.AsObject();
            var text = (string)result["content"]![0]!["text"]!;
            if ((bool?)result["isError"] == true)
            {
                Assert.IsTrue(text.Contains("Windows error 6") && text.Contains("outside the BgDesk host session"), text);
                Console.WriteLine("Windows Terminal ConPTY did not expose an attachable console: " + text);
            }
            else
            {
                var match = Regex.Match(text, @"viewer pid (\d+), transport (direct|relay)");
                Assert.IsTrue(match.Success, text);
                var viewerPid = int.Parse(match.Groups[1].Value);
                await Tool(mcp, 4, "launch", new JsonObject { ["command"]="powershell.exe",
                    ["args"]=$"-NoProfile -File \"{inspectPath}\" -ViewerPid {viewerPid} -OutputPath \"{resultPath}\"" });
                until = DateTime.UtcNow.AddSeconds(35);
                while (!File.Exists(resultPath) && DateTime.UtcNow < until) await Task.Delay(250);
                Assert.IsTrue(File.Exists(resultPath), "Terminal viewer inspection did not finish");
                var inspected = JsonNode.Parse(await File.ReadAllTextAsync(resultPath))!.AsObject();
                Assert.AreEqual(true, (bool?)inspected["matched"], inspected.ToJsonString());
                Assert.AreEqual(true, (bool?)inspected["separateRows"], inspected.ToJsonString());
                Console.WriteLine("Windows Terminal ConPTY view displayed live text via " + match.Groups[2].Value);
            }
            fixture.Refresh();
            Assert.IsFalse(fixture.HasExited, "Opening a view must not end the Terminal tab");
            await Tool(mcp, 5, "desktop_stop", new JsonObject());
        }
        finally
        {
            try { mcp.StandardInput.Close(); } catch (IOException) { }
            try { await mcp.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (TimeoutException) { mcp.Kill(); await mcp.WaitForExitAsync(); }
            if (fixture is not null)
            {
                fixture.Refresh();
                if (!fixture.HasExited) { fixture.Kill(entireProcessTree: true); await fixture.WaitForExitAsync(); }
                fixture.Dispose();
            }
        }
    }

    [DataTestMethod, DataRow("powershell"), DataRow("cmd"), Timeout(120000)]
    public async Task McpOpensReadOnlyViewInChildSessionAndLeavesTargetRunning(string shell)
    {
        var exe = Environment.GetEnvironmentVariable("BGDESK_TEST_EXE") ?? throw new AssertFailedException("BGDESK_TEST_EXE missing");
        var fixturePath = Path.Combine(AppContext.BaseDirectory, shell == "cmd" ? "fixture.cmd" : "fixture.ps1");
        var inspectPath = Path.Combine(AppContext.BaseDirectory, "inspect-view.ps1");
        var resultPath = Path.Combine(AppContext.BaseDirectory, $"view-result-{Guid.NewGuid():N}.json");
        using var fixture = Process.Start(new ProcessStartInfo(shell == "cmd" ? "cmd.exe" : "powershell.exe")
        {
            Arguments = shell == "cmd" ? $"/d /c \"\"{fixturePath}\"\"" : $"-NoProfile -File \"{fixturePath}\"",
            UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden,
        }) ?? throw new AssertFailedException("Could not launch console fixture");
        using var mcp = Process.Start(new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, ArgumentList = { "mcp" },
        }) ?? throw new AssertFailedException("Could not start BgDesk MCP");
        try
        {
            await Task.Delay(800);
            var init = await Request(mcp, 1, "initialize", new JsonObject { ["protocolVersion"]="2025-03-26",
                ["capabilities"]=new JsonObject(), ["clientInfo"]=new JsonObject { ["name"]="console-e2e", ["version"]="1" } });
            Assert.IsNotNull(init["result"]);
            var tools = await Request(mcp, 2, "tools/list", new JsonObject());
            Assert.IsTrue(tools.ToJsonString().Contains("open_console_view"));
            var opened = await Tool(mcp, 3, "open_console_view", new JsonObject { ["pid"] = fixture.Id });
            var text = (string)opened["content"]![0]!["text"]!;
            var match = Regex.Match(text, @"viewer pid (\d+), transport (direct|relay)");
            Assert.IsTrue(match.Success, text);
            var viewerPid = int.Parse(match.Groups[1].Value);
            using var viewer = Process.GetProcessById(viewerPid);
            Console.WriteLine("Observed cross-session console transport: " + match.Groups[2].Value);
            var listing = await Tool(mcp, 4, "list_windows", new JsonObject());
            var windows = JsonNode.Parse((string)listing["content"]![0]!["text"]!)!.AsArray();
            var firstScreen = await Tool(mcp, 40, "screenshot", new JsonObject());
            var firstImage = firstScreen["content"]!.AsArray().First(x => (string?)x?["type"] == "image")!;
            await File.WriteAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "bgdesk-console-first.png"),
                Convert.FromBase64String((string)firstImage["data"]!));
            Console.WriteLine($"Viewer alive after open: {Process.GetProcesses().Any(p => p.Id == viewerPid)}");
            await Tool(mcp, 5, "launch", new JsonObject { ["command"]="powershell.exe",
                ["args"]=$"-NoProfile -File \"{inspectPath}\" -ViewerPid {viewerPid} -OutputPath \"{resultPath}\"" });
            var until = DateTime.UtcNow.AddSeconds(35);
            while (!File.Exists(resultPath) && DateTime.UtcNow < until) await Task.Delay(250);
            Assert.IsTrue(File.Exists(resultPath), "Background inspector did not produce its result");
            var result = JsonNode.Parse(await File.ReadAllTextAsync(resultPath))!.AsObject();
            Console.WriteLine("Viewer inspection: " + result.ToJsonString());
            Assert.AreEqual(true, (bool?)result["windowFound"], "Viewer window was not found in the child session");
            Assert.AreEqual(true, (bool?)result["matched"], "The live updated marker was not displayed by the viewer");
            Assert.AreEqual(true, (bool?)result["separateRows"], "Console rows were not displayed on separate lines");
            Assert.IsTrue(windows.Any(window => (string?)window?["title"] == $"Console view — PID {fixture.Id}"), windows.ToJsonString());
            await Task.Delay(1000);
            var screenshot = await Tool(mcp, 6, "screenshot", new JsonObject());
            var image = screenshot["content"]!.AsArray().First(x => (string?)x?["type"] == "image")!;
            await File.WriteAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "bgdesk-console-e2e.png"),
                Convert.FromBase64String((string)image["data"]!));
            await Tool(mcp, 7, "desktop_stop", new JsonObject());
            fixture.Refresh();
            Assert.IsFalse(fixture.HasExited, "Closing the viewer must not stop the target console process");
            await viewer.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            try { mcp.StandardInput.Close(); } catch (IOException) { }
            try { await mcp.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (TimeoutException) { mcp.Kill(); await mcp.WaitForExitAsync(); }
            fixture.Refresh();
            if (!fixture.HasExited) { fixture.Kill(entireProcessTree: true); await fixture.WaitForExitAsync(); }
        }
    }

    static async Task<JsonObject> Tool(Process mcp, int id, string name, JsonObject args)
    {
        var reply = await Request(mcp, id, "tools/call", new JsonObject { ["name"] = name, ["arguments"] = args });
        var result = reply["result"]!.AsObject();
        Assert.AreNotEqual(true, (bool?)result["isError"], result.ToJsonString());
        return result;
    }

    static async Task<JsonObject> Request(Process mcp, int id, string method, JsonObject parameters)
    {
        await mcp.StandardInput.WriteLineAsync(new JsonObject { ["jsonrpc"]="2.0", ["id"]=id,
            ["method"]=method, ["params"]=parameters }.ToJsonString());
        await mcp.StandardInput.FlushAsync();
        var line = await mcp.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(45));
        var result = JsonNode.Parse(line ?? throw new AssertFailedException("BgDesk MCP closed stdout"))!.AsObject();
        Assert.AreEqual(id, (int?)result["id"]);
        Assert.IsNull(result["error"], result.ToJsonString());
        return result;
    }
}
