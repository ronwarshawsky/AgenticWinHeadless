using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace BgDesk.Tests;

[TestClass]
public class ConsoleReaderLiveTests
{
    [TestMethod, Timeout(30000)]
    public async Task RealPipeRelayReadsLiveConsoleAndStopsOnDisconnect()
    {
        var executable = Environment.GetEnvironmentVariable("BGDESK_TEST_EXE") ??
            throw new AssertFailedException("BGDESK_TEST_EXE must name the actual built bgdesk.exe");
        var fixturePath = Path.Combine(AppContext.BaseDirectory, "fixture.ps1");
        using var fixture = Process.Start(new ProcessStartInfo("powershell.exe")
        {
            Arguments = $"-NoProfile -File \"{fixturePath}\"",
            UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden,
        }) ?? throw new AssertFailedException("Could not launch disposable console fixture");
        try
        {
            var start = fixture.StartTime.ToUniversalTime().Ticks;
            await Task.Delay(800);
            using var relay = BgDesk.ConsoleRelay.Start(fixture.Id, start, executable);
            using (var pipe = new NamedPipeClientStream(".", relay.Name, PipeDirection.InOut,
                       PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous))
            {
                await pipe.ConnectAsync(5000);
                using var reader = new StreamReader(pipe, new UTF8Encoding(false), leaveOpen: true);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                await WaitForPipeMarker(reader, writer, "BGDESK_INITIAL_783493");
                var updated = await WaitForPipeMarker(reader, writer, "BGDESK_UPDATED_783493");
                Assert.AreEqual(fixture.Id, (int?)updated["pid"]);
                Assert.AreEqual(start, (long?)updated["start_time"]);
            }
            await relay.Completion.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.IsFalse(fixture.HasExited, "Disconnecting the viewer must not terminate the target.");
        }
        finally
        {
            if (!fixture.HasExited) { fixture.Kill(); await fixture.WaitForExitAsync(); }
        }
    }

    [TestMethod, Timeout(30000)]
    public async Task WorkerReadsLiveConsoleAndRejectsChangedIdentity()
    {
        var executable = Environment.GetEnvironmentVariable("BGDESK_TEST_EXE") ??
            throw new AssertFailedException("BGDESK_TEST_EXE must name the actual built bgdesk.exe");
        var fixturePath = Path.Combine(AppContext.BaseDirectory, "fixture.ps1");
        using var fixture = Process.Start(new ProcessStartInfo("powershell.exe")
        {
            Arguments = $"-NoProfile -File \"{fixturePath}\"",
            UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden,
        }) ?? throw new AssertFailedException("Could not launch disposable console fixture");
        try
        {
            var start = fixture.StartTime.ToUniversalTime().Ticks;
            await Task.Delay(800);
            using var worker = StartWorker(executable, fixture.Id, start);
            var ready = await Read(worker);
            Assert.AreEqual(true, (bool?)ready["ready"], ready.ToJsonString());
            var initial = await WaitForMarker(worker, "BGDESK_INITIAL_783493");
            var updated = await WaitForMarker(worker, "BGDESK_UPDATED_783493");
            Assert.AreEqual(fixture.Id, (int?)updated["pid"]);
            Assert.AreEqual(start, (long?)updated["start_time"]);
            worker.StandardInput.Close();
            await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(0, worker.ExitCode);
            Assert.IsFalse(fixture.HasExited, "The original process must remain running after detaching.");
            using var wrong = StartWorker(executable, fixture.Id, start + 1);
            var failure = await Read(wrong);
            Assert.IsNotNull(failure["error"], "A changed process identity must be rejected.");
            await wrong.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreNotEqual(0, wrong.ExitCode);
            Assert.IsFalse(fixture.HasExited);
        }
        finally
        {
            if (!fixture.HasExited) { fixture.Kill(); await fixture.WaitForExitAsync(); }
        }
    }

    static Process StartWorker(string executable, int pid, long start) => Process.Start(new ProcessStartInfo(executable)
    {
        UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
        RedirectStandardOutput = true, RedirectStandardError = true,
        ArgumentList = { "console-read", pid.ToString(), start.ToString() },
    }) ?? throw new AssertFailedException("Could not start real console worker");

    static async Task<JsonObject> Snapshot(Process worker)
    {
        await worker.StandardInput.WriteLineAsync("read");
        await worker.StandardInput.FlushAsync();
        return await Read(worker);
    }

    static async Task<JsonObject> WaitForMarker(Process worker, string marker)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        JsonObject? last = null;
        while (DateTime.UtcNow < deadline)
        {
            last = await Snapshot(worker);
            Assert.IsNull(last["error"], last.ToJsonString());
            if (((string?)last["text"])?.Contains(marker) == true) return last;
            await Task.Delay(200);
        }
        Assert.Fail($"The expected marker {marker} was not visible in the real console buffer: {last?.ToJsonString()}");
        throw new InvalidOperationException();
    }

    static async Task<JsonObject> WaitForPipeMarker(StreamReader reader, StreamWriter writer, string marker)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        JsonObject? last = null;
        while (DateTime.UtcNow < deadline)
        {
            await writer.WriteLineAsync("read");
            var line = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
            last = JsonNode.Parse(line ?? throw new AssertFailedException("Relay closed the pipe"))!.AsObject();
            Assert.IsNull(last["error"], last.ToJsonString());
            if (((string?)last["text"])?.Contains(marker) == true) return last;
            await Task.Delay(200);
        }
        Assert.Fail($"The expected marker {marker} was not visible through the real relay: {last?.ToJsonString()}");
        throw new InvalidOperationException();
    }

    static async Task<JsonObject> Read(Process worker)
    {
        var line = await worker.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
        return JsonNode.Parse(line ?? throw new AssertFailedException("Worker closed stdout"))!.AsObject();
    }
}
