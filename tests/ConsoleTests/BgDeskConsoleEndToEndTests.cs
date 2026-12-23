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

    [TestMethod, Timeout(60000)]
    public async Task NativeBrowserAccessibilityReportsChangesWhileParked()
    {
        var exe = Environment.GetEnvironmentVariable("BGDESK_TEST_EXE") ?? throw new AssertFailedException("BGDESK_TEST_EXE missing");
        var pid = int.Parse(Environment.GetEnvironmentVariable("BGDESK_CHROME_PID") ?? "0");
        var hwndValue = long.Parse(Environment.GetEnvironmentVariable("BGDESK_CHROME_HWND") ?? "0");
        using var browser = Process.GetProcessById(pid);
        var hwnd = new IntPtr(hwndValue);
        Assert.IsTrue(GetWindowRect(hwnd, out var original));
        var root = System.Windows.Automation.AutomationElement.FromHandle(hwnd);
        System.Windows.Automation.AutomationElement? Find(string name) => root.FindFirst(
            System.Windows.Automation.TreeScope.Descendants,
            new System.Windows.Automation.PropertyCondition(System.Windows.Automation.AutomationElement.NameProperty, name));
        var until = DateTime.UtcNow.AddSeconds(10);
        while (Find("RED_STATE") is null && DateTime.UtcNow < until) await Task.Delay(250);
        Assert.IsNotNull(Find("RED_STATE"), "The fixture's initial accessible text was unavailable");
        var pipeName = "bgdesk-window-source-" + Guid.NewGuid().ToString("N");
        using var helper = Process.Start(new ProcessStartInfo(Path.Combine(Path.GetDirectoryName(exe)!, "bgdeskw.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
            ArgumentList = { "window-source", pid.ToString(), browser.StartTime.ToUniversalTime().Ticks.ToString(), hwndValue.ToString(), pipeName }
        })!;
        try
        {
            using (var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
            {
                await pipe.ConnectAsync(15000);
                using var input = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
                using var output = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                await output.WriteLineAsync(new JsonObject { ["op"] = "frame" }.ToJsonString());
                var frame = JsonNode.Parse((await input.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)))!)!.AsObject();
                Assert.IsNull(frame["error"], frame.ToJsonString());
                await output.WriteLineAsync(new JsonObject { ["op"] = "click", ["x"] = (int)frame["width"]! / 2, ["y"] = (int)frame["height"]! / 2 }.ToJsonString());
                var click = JsonNode.Parse((await input.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)))!)!.AsObject();
                Assert.IsNull(click["error"], click.ToJsonString());
                until = DateTime.UtcNow.AddSeconds(10);
                var changedTitle = false;
                while (DateTime.UtcNow < until)
                {
                    browser.Refresh();
                    changedTitle = browser.MainWindowTitle.Contains("fixture changed", StringComparison.Ordinal);
                    if (changedTitle && Find("GREEN_STATE") is not null) break;
                    await Task.Delay(250);
                }
                Assert.IsTrue(changedTitle, "The browser did not report the fixture click");
                Assert.IsNotNull(Find("GREEN_STATE"), "Accessibility did not expose the changed content while the window was parked");
            }
            await helper.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.AreEqual(0, helper.ExitCode, await helper.StandardError.ReadToEndAsync());
            Assert.IsTrue(GetWindowRect(hwnd, out var restored));
            Assert.AreEqual(original.Left, restored.Left);
            Assert.AreEqual(original.Top, restored.Top);
        }
        finally { if (!helper.HasExited) { helper.Kill(); await helper.WaitForExitAsync(); } }
    }

    [TestMethod, Timeout(60000)]
    public async Task NativeBrowserSourceUpdatesAndRestoresTheWindow()
    {
        var exe = Environment.GetEnvironmentVariable("BGDESK_TEST_EXE") ?? throw new AssertFailedException("BGDESK_TEST_EXE missing");
        var pid = int.Parse(Environment.GetEnvironmentVariable("BGDESK_CHROME_PID") ?? "0");
        var hwndValue = long.Parse(Environment.GetEnvironmentVariable("BGDESK_CHROME_HWND") ?? "0");
        using var browser = Process.GetProcessById(pid);
        var hwnd = new IntPtr(hwndValue);
        Assert.IsTrue(GetWindowRect(hwnd, out var original));
        using (var initialImage = new System.Drawing.Bitmap(original.Right - original.Left, original.Bottom - original.Top))
        using (var graphics = System.Drawing.Graphics.FromImage(initialImage))
        {
            var dc = graphics.GetHdc();
            try { Assert.IsTrue(PrintWindow(hwnd, dc, 2), "Could not capture the initial browser window"); }
            finally { graphics.ReleaseHdc(dc); }
            var color = initialImage.GetPixel(initialImage.Width / 2, initialImage.Height / 2);
            Assert.IsTrue(color.R > 160 && color.G < 90, $"The browser fixture was not visibly red before handoff: {color}");
        }
        var pipeName = "bgdesk-window-source-" + Guid.NewGuid().ToString("N");
        using var helper = Process.Start(new ProcessStartInfo(Path.Combine(Path.GetDirectoryName(exe)!, "bgdeskw.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
            ArgumentList = { "window-source", pid.ToString(), browser.StartTime.ToUniversalTime().Ticks.ToString(), hwndValue.ToString(), pipeName }
        })!;
        try
        {
            using (var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
            {
                await pipe.ConnectAsync(15000);
                using var input = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
                using var output = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                async Task<JsonObject> Call(JsonObject request)
                {
                    await output.WriteLineAsync(request.ToJsonString());
                    var reply = JsonNode.Parse((await input.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)))!)!.AsObject();
                    Assert.IsNull(reply["error"], reply.ToJsonString());
                    return reply;
                }
                async Task<(System.Drawing.Color Color, int Width, int Height)> Frame()
                {
                    var reply = await Call(new JsonObject { ["op"] = "frame" });
                    using var bytes = new MemoryStream(Convert.FromBase64String((string)reply["png"]!));
                    using var bitmap = new System.Drawing.Bitmap(bytes);
                    if (Environment.GetEnvironmentVariable("BGDESK_TEST_SCREENSHOT") is { Length: > 0 } path) bitmap.Save(path);
                    return (bitmap.GetPixel(bitmap.Width / 2, bitmap.Height / 2), bitmap.Width, bitmap.Height);
                }
                var before = await Frame();
                var ready = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < ready && !(before.Color.R > 160 && before.Color.G < 90))
                {
                    await Task.Delay(500);
                    before = await Frame();
                }
                await Call(new JsonObject { ["op"] = "click", ["x"] = before.Width / 2, ["y"] = before.Height / 2 });
                var until = DateTime.UtcNow.AddSeconds(10);
                var after = before;
                var changedTitle = false;
                while (DateTime.UtcNow < until)
                {
                    await Task.Delay(500);
                    after = await Frame();
                    browser.Refresh();
                    changedTitle = browser.MainWindowTitle.Contains("fixture changed", StringComparison.Ordinal);
                    if (changedTitle && after.Color.G > 150 && after.Color.R < 90) break;
                }
                Assert.IsTrue(changedTitle, "The browser did not report the fixture click");
                Assert.IsTrue(before.Color.R > 160 && before.Color.G < 90, $"Initial browser pixels were not red: {before.Color}");
                Assert.IsTrue(after.Color.G > 150 && after.Color.R < 90, $"Browser pixels did not change after input: {after.Color}");
            }
            await helper.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.AreEqual(0, helper.ExitCode, await helper.StandardError.ReadToEndAsync());
            Assert.IsTrue(GetWindowRect(hwnd, out var restored));
            Assert.AreEqual(original.Left, restored.Left);
            Assert.AreEqual(original.Top, restored.Top);
        }
        finally
        {
            if (!helper.HasExited) { helper.Kill(); await helper.WaitForExitAsync(); }
        }
    }

    [TestMethod, Timeout(120000)]
    public async Task NativeBrowserHandoffUpdatesTheViewAndRestoresTheWindow()
    {
        var exe = Environment.GetEnvironmentVariable("BGDESK_TEST_EXE") ?? throw new AssertFailedException("BGDESK_TEST_EXE missing");
        var pid = int.Parse(Environment.GetEnvironmentVariable("BGDESK_CHROME_PID") ?? "0");
        var hwndValue = long.Parse(Environment.GetEnvironmentVariable("BGDESK_CHROME_HWND") ?? "0");
        Assert.IsTrue(pid > 0 && hwndValue > 0, "A disposable browser fixture is required");
        using var browser = Process.GetProcessById(pid);
        Assert.IsTrue(browser.ProcessName.Equals("chrome", StringComparison.OrdinalIgnoreCase) || browser.ProcessName.Equals("msedge", StringComparison.OrdinalIgnoreCase));
        var hwnd = new IntPtr(hwndValue);
        Assert.IsTrue(GetWindowRect(hwnd, out var original));
        var peerValue = long.Parse(Environment.GetEnvironmentVariable("BGDESK_PEER_HWND") ?? "0");
        var peer = new IntPtr(peerValue);
        var peerOriginal = new NativeRect();
        if (peerValue != 0)
        {
            Assert.IsTrue(GetWindowRect(peer, out peerOriginal));
            var fixtureBounds = $"target=({original.Left},{original.Top},{original.Right},{original.Bottom}) peer=({peerOriginal.Left},{peerOriginal.Top},{peerOriginal.Right},{peerOriginal.Bottom})";
            Assert.AreEqual(original.Left, peerOriginal.Left, "The fixture windows must overlap: " + fixtureBounds);
            Assert.AreEqual(original.Top, peerOriginal.Top, "The fixture windows must overlap: " + fixtureBounds);
            Assert.AreEqual(original.Right, peerOriginal.Right, "The fixture windows must have the same width: " + fixtureBounds);
            Assert.AreEqual(original.Bottom, peerOriginal.Bottom, "The fixture windows must have the same height: " + fixtureBounds);
        }
        using var mcp = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, ArgumentList = { "mcp" } })!;
        var viewerPid = 0;
        try
        {
            await Request(mcp, 1, "initialize", new JsonObject { ["protocolVersion"] = "2025-03-26", ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "native-browser-e2e", ["version"] = "1" } });
            var opened = await Tool(mcp, 2, "open_window_view", new JsonObject { ["pid"] = pid, ["hwnd"] = hwndValue });
            var match = Regex.Match((string)opened["content"]![0]!["text"]!, @"viewer pid (\d+)");
            Assert.IsTrue(match.Success, opened.ToJsonString());
            viewerPid = int.Parse(match.Groups[1].Value);
            var listed = await Tool(mcp, 3, "list_windows", new JsonObject());
            var windows = JsonNode.Parse((string)listed["content"]![0]!["text"]!)!.AsArray();
            var viewer = windows.First(w => (string?)w?["title"] == $"Window view — PID {pid}")!;
            var bounds = viewer["rect"]!.AsArray();
            var x = ((int)bounds[0]! + (int)bounds[2]!) / 2;
            var y = ((int)bounds[1]! + (int)bounds[3]!) / 2;

            async Task<System.Drawing.Color> ReadPixel(int id)
            {
                var shot = await Tool(mcp, id, "screenshot", new JsonObject());
                var image = shot["content"]!.AsArray().First(c => (string?)c?["type"] == "image")!;
                using var bytes = new MemoryStream(Convert.FromBase64String((string)image["data"]!));
                using var bitmap = new System.Drawing.Bitmap(bytes);
                if (Environment.GetEnvironmentVariable("BGDESK_TEST_SCREENSHOT") is { Length: > 0 } path) bitmap.Save(path);
                return bitmap.GetPixel(x, y);
            }

            var ready = DateTime.UtcNow.AddSeconds(20);
            System.Drawing.Color before = default;
            while (DateTime.UtcNow < ready)
            {
                before = await ReadPixel(4);
                if (before.R > 160 && before.G < 90) break;
                await Task.Delay(500);
            }
            Assert.IsTrue(before.R > 160 && before.G < 90, $"Initial browser pixels were not red: {before}");
            await Tool(mcp, 11, "scroll", new JsonObject { ["x"] = x, ["y"] = y, ["direction"] = "down", ["amount"] = 4 });
            var scrollDeadline = DateTime.UtcNow.AddSeconds(15);
            var scrolled = before;
            while (DateTime.UtcNow < scrollDeadline)
            {
                await Task.Delay(500);
                scrolled = await ReadPixel(12);
                if (scrolled.B > 150 && scrolled.R < 90) break;
            }
            Assert.IsTrue(scrolled.B > 150 && scrolled.R < 90, $"Browser view did not scroll: {scrolled}");
            await Tool(mcp, 13, "scroll", new JsonObject { ["x"] = x, ["y"] = y, ["direction"] = "up", ["amount"] = 4 });
            var resetDeadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < resetDeadline)
            {
                await Task.Delay(500);
                before = await ReadPixel(14);
                if (before.R > 160 && before.G < 90) break;
            }
            Assert.IsTrue(before.R > 160 && before.G < 90, $"Browser view did not return to its initial position: {before}");
            await Tool(mcp, 5, "click", new JsonObject { ["x"] = x, ["y"] = y });
            var until = DateTime.UtcNow.AddSeconds(15);
            System.Drawing.Color after = default;
            while (DateTime.UtcNow < until)
            {
                after = await ReadPixel(6);
                if (after.G > 150 && after.R < 90) break;
                await Task.Delay(500);
            }
            var clickedTitle = new StringBuilder(256);
            GetWindowText(hwnd, clickedTitle, clickedTitle.Capacity);
            Assert.IsTrue(after.G > 150 && after.R < 90, $"Browser view did not update after the click: {after}; target title: {clickedTitle}");
            var typingForeground = GetForegroundWindow();
            var typingResult = await Tool(mcp, 9, "type", new JsonObject { ["text"] = "x" });
            var navigationDeadline = DateTime.UtcNow.AddSeconds(20);
            var navigated = false;
            System.Drawing.Color navigatedColor = default;
            while (DateTime.UtcNow < navigationDeadline)
            {
                await Task.Delay(500);
                navigatedColor = await ReadPixel(10);
                var title = new StringBuilder(256);
                GetWindowText(hwnd, title, title.Capacity);
                navigated = title.ToString().Contains("fixture navigated", StringComparison.Ordinal);
                if (navigated && navigatedColor.R > 180 && navigatedColor.G > 150 && navigatedColor.B < 90) break;
            }
            var finalTitle = new StringBuilder(256);
            GetWindowText(hwnd, finalTitle, finalTitle.Capacity);
            Assert.IsTrue(navigated, $"Text input did not trigger the fixture's real navigation; target title: {finalTitle}; " +
                $"source foreground: {typingForeground == hwnd}; tool result: {typingResult.ToJsonString()}");
            Assert.IsTrue(navigatedColor.R > 180 && navigatedColor.G > 150 && navigatedColor.B < 90,
                $"Browser view did not update after navigation: {navigatedColor}");
            await Tool(mcp, 7, "close_window_view", new JsonObject { ["viewer_pid"] = viewerPid });
            viewerPid = 0;
            Assert.IsTrue(GetWindowRect(hwnd, out var restored));
            Assert.AreEqual(original.Left, restored.Left);
            Assert.AreEqual(original.Top, restored.Top);
            Assert.IsFalse(browser.HasExited);
            if (peerValue != 0)
            {
                Assert.IsTrue(GetWindowRect(peer, out var peerAfter));
                Assert.AreEqual(peerOriginal.Left, peerAfter.Left, "The other browser window moved");
                Assert.AreEqual(peerOriginal.Top, peerAfter.Top, "The other browser window moved");
                var peerTitle = new StringBuilder(256);
                GetWindowText(peer, peerTitle, peerTitle.Capacity);
                StringAssert.Contains(peerTitle.ToString(), "BgDesk overlapping peer fixture");
            }
        }
        finally
        {
            if (viewerPid != 0) { try { await Tool(mcp, 8, "close_window_view", new JsonObject { ["viewer_pid"] = viewerPid }); } catch { } }
            try { mcp.StandardInput.Close(); } catch (IOException) { }
            try { await mcp.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (TimeoutException) { mcp.Kill(); await mcp.WaitForExitAsync(); }
            var error = await mcp.StandardError.ReadToEndAsync();
            if (!string.IsNullOrWhiteSpace(error)) Console.WriteLine("Handoff diagnostics: " + error);
        }
    }

    [TestMethod, Timeout(120000)]
    public async Task NativeBrowserViewPreservesFocusWithoutInput()
    {
        var exe = Environment.GetEnvironmentVariable("BGDESK_TEST_EXE") ?? throw new AssertFailedException("BGDESK_TEST_EXE missing");
        var pid = int.Parse(Environment.GetEnvironmentVariable("BGDESK_CHROME_PID") ?? "0");
        var hwnd = new IntPtr(long.Parse(Environment.GetEnvironmentVariable("BGDESK_CHROME_HWND") ?? "0"));
        Assert.AreNotEqual(hwnd, GetForegroundWindow(), "The fixture window must begin in the background");
        var before = await FixtureDocumentHasFocus("BgDesk disposable browser fixture");
        Assert.IsFalse(before, "The covered fixture must begin unfocused");
        using var mcp = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, ArgumentList = { "mcp" } })!;
        var viewerPid = 0;
        try
        {
            await Request(mcp, 1, "initialize", new JsonObject { ["protocolVersion"] = "2025-03-26", ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "browser-focus-e2e", ["version"] = "1" } });
            var opened = await Tool(mcp, 2, "open_window_view", new JsonObject { ["pid"] = pid, ["hwnd"] = hwnd.ToInt64() });
            var match = Regex.Match((string)opened["content"]![0]!["text"]!, @"viewer pid (\d+)");
            Assert.IsTrue(match.Success, opened.ToJsonString());
            viewerPid = int.Parse(match.Groups[1].Value);
            await Tool(mcp, 3, "close_window_view", new JsonObject { ["viewer_pid"] = viewerPid });
            viewerPid = 0;
            Assert.AreNotEqual(hwnd, GetForegroundWindow(), "The browser unexpectedly became the foreground window");
            Assert.AreEqual(before, await FixtureDocumentHasFocus("BgDesk disposable browser fixture"), "The browser focus state changed after the view closed without input");
        }
        finally
        {
            if (viewerPid != 0) { try { await Tool(mcp, 4, "close_window_view", new JsonObject { ["viewer_pid"] = viewerPid }); } catch { } }
            mcp.StandardInput.Close();
            try { await mcp.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (TimeoutException) { mcp.Kill(); await mcp.WaitForExitAsync(); }
        }
    }

    static async Task<bool> FixtureDocumentHasFocus(string title)
    {
        var profile = Environment.GetEnvironmentVariable("BGDESK_TEST_PROFILE") ?? throw new AssertFailedException("Disposable browser profile missing");
        var port = int.Parse((await File.ReadAllLinesAsync(Path.Combine(profile, "DevToolsActivePort")))[0]);
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        JsonNode? target = null;
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (target is null && DateTime.UtcNow < deadline)
        {
            var targets = JsonNode.Parse(await http.GetStringAsync($"http://127.0.0.1:{port}/json/list"))!.AsArray();
            target = targets.SingleOrDefault(item => (string?)item?["title"] == title);
            if (target is null) await Task.Delay(200);
        }
        Assert.IsNotNull(target, "The disposable browser fixture did not appear in its debugging target list");
        using var socket = new System.Net.WebSockets.ClientWebSocket();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await socket.ConnectAsync(new Uri((string)target["webSocketDebuggerUrl"]!), timeout.Token);
        await socket.SendAsync(Encoding.UTF8.GetBytes("{\"id\":1,\"method\":\"Runtime.evaluate\",\"params\":{\"expression\":\"document.hasFocus()\",\"returnByValue\":true}}"),
            System.Net.WebSockets.WebSocketMessageType.Text, true, timeout.Token);
        var bytes = new byte[8192];
        while (true)
        {
            using var buffer = new MemoryStream();
            System.Net.WebSockets.WebSocketReceiveResult part;
            do { part = await socket.ReceiveAsync(bytes, timeout.Token); buffer.Write(bytes, 0, part.Count); } while (!part.EndOfMessage);
            var response = JsonNode.Parse(buffer.ToArray())!;
            if ((int?)response["id"] == 1) return (bool)response["result"]!["result"]!["value"]!;
        }
    }

    [TestMethod, Timeout(60000)]
    public async Task NativeBrowserWithoutDebuggingReportsSetupAndDoesNotMoveWindow()
    {
        var exe = Environment.GetEnvironmentVariable("BGDESK_TEST_EXE") ?? throw new AssertFailedException("BGDESK_TEST_EXE missing");
        var pid = int.Parse(Environment.GetEnvironmentVariable("BGDESK_CHROME_PID") ?? "0");
        var hwnd = new IntPtr(long.Parse(Environment.GetEnvironmentVariable("BGDESK_CHROME_HWND") ?? "0"));
        using var browser = Process.GetProcessById(pid);
        Assert.IsTrue(GetWindowRect(hwnd, out var original));
        using var mcp = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, ArgumentList = { "mcp" } })!;
        try
        {
            await Request(mcp, 1, "initialize", new JsonObject { ["protocolVersion"] = "2025-03-26", ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "browser-setup-e2e", ["version"] = "1" } });
            var response = await Request(mcp, 2, "tools/call", new JsonObject { ["name"] = "open_window_view",
                ["arguments"] = new JsonObject { ["pid"] = pid, ["hwnd"] = hwnd.ToInt64() } });
            var result = response["result"]!;
            Assert.AreEqual(true, (bool?)result["isError"], result.ToJsonString());
            var inspect = browser.ProcessName.Equals("msedge", StringComparison.OrdinalIgnoreCase) ? "edge://inspect" : "chrome://inspect/#remote-debugging";
            StringAssert.Contains((string)result["content"]![0]!["text"]!, inspect);
            Assert.IsTrue(GetWindowRect(hwnd, out var after));
            Assert.AreEqual(original.Left, after.Left);
            Assert.AreEqual(original.Top, after.Top);
            Assert.IsFalse(browser.HasExited);
        }
        finally
        {
            mcp.StandardInput.Close();
            try { await mcp.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (TimeoutException) { mcp.Kill(); await mcp.WaitForExitAsync(); }
        }
    }

    [TestMethod, Timeout(120000)]
    public async Task NativeBrowserRendererCrashRestoresWindow()
    {
        var exe = Environment.GetEnvironmentVariable("BGDESK_TEST_EXE") ?? throw new AssertFailedException("BGDESK_TEST_EXE missing");
        var profile = Environment.GetEnvironmentVariable("BGDESK_TEST_PROFILE") ?? throw new AssertFailedException("Disposable browser profile missing");
        var pid = int.Parse(Environment.GetEnvironmentVariable("BGDESK_CHROME_PID") ?? "0");
        var hwnd = new IntPtr(long.Parse(Environment.GetEnvironmentVariable("BGDESK_CHROME_HWND") ?? "0"));
        using var browser = Process.GetProcessById(pid);
        Assert.IsTrue(GetWindowRect(hwnd, out var original));
        var port = int.Parse((await File.ReadAllLinesAsync(Path.Combine(profile, "DevToolsActivePort")))[0]);
        using var mcp = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, ArgumentList = { "mcp" } })!;
        var viewerPid = 0;
        try
        {
            await Request(mcp, 1, "initialize", new JsonObject { ["protocolVersion"] = "2025-03-26", ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "browser-crash-e2e", ["version"] = "1" } });
            var opened = await Tool(mcp, 2, "open_window_view", new JsonObject { ["pid"] = pid, ["hwnd"] = hwnd.ToInt64() });
            var match = Regex.Match((string)opened["content"]![0]!["text"]!, @"viewer pid (\d+)");
            Assert.IsTrue(match.Success, opened.ToJsonString());
            viewerPid = int.Parse(match.Groups[1].Value);
            Assert.IsTrue(GetWindowRect(hwnd, out var parked));
            Assert.AreNotEqual(original.Left, parked.Left);

            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            var targets = JsonNode.Parse(await http.GetStringAsync($"http://127.0.0.1:{port}/json/list"))!.AsArray();
            var fixture = targets.Single(item => (string?)item?["title"] == "BgDesk disposable browser fixture")!;
            using (var socket = new System.Net.WebSockets.ClientWebSocket())
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await socket.ConnectAsync(new Uri((string)fixture["webSocketDebuggerUrl"]!), timeout.Token);
                var request = Encoding.UTF8.GetBytes("{\"id\":1,\"method\":\"Page.crash\"}");
                await socket.SendAsync(request, System.Net.WebSockets.WebSocketMessageType.Text, true, timeout.Token);
            }
            var deadline = DateTime.UtcNow.AddSeconds(30);
            var restored = false;
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(250);
                restored = GetWindowRect(hwnd, out var current) && current.Left == original.Left && current.Top == original.Top;
                if (restored) break;
            }
            Assert.IsTrue(restored, "The browser window was not restored after the disposable renderer crashed");
            Assert.IsFalse(browser.HasExited, "Renderer failure should not close the browser process");
            var shot = await Tool(mcp, 3, "screenshot", new JsonObject());
            var image = shot["content"]!.AsArray().First(c => (string?)c?["type"] == "image")!;
            if (Environment.GetEnvironmentVariable("BGDESK_TEST_SCREENSHOT") is { Length: > 0 } path)
                await File.WriteAllBytesAsync(path, Convert.FromBase64String((string)image["data"]!));
            await Tool(mcp, 4, "close_window_view", new JsonObject { ["viewer_pid"] = viewerPid });
            viewerPid = 0;
        }
        finally
        {
            if (viewerPid != 0) { try { await Tool(mcp, 5, "close_window_view", new JsonObject { ["viewer_pid"] = viewerPid }); } catch { } }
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
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr window, StringBuilder title, int length);
    [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr window, IntPtr dc, uint flags);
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
