using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;

namespace BgDesk;

/// <summary>One-view relay; only the helper, never the MCP server, attaches to the target console.</summary>
internal sealed class ConsoleRelay : IDisposable
{
    readonly NamedPipeServerStream _pipe;
    readonly CancellationTokenSource _stop = new();
    readonly int _pid;
    readonly long _start;
    readonly string _workerExecutable;
    internal string Name { get; }
    internal Task Completion { get; private set; } = Task.CompletedTask;

    ConsoleRelay(int pid, long start, string workerExecutable)
    {
        (_pid, _start) = (pid, start);
        _workerExecutable = workerExecutable;
        Name = "bgdesk-console-relay-" + Guid.NewGuid().ToString("N");
        _pipe = new NamedPipeServerStream(Name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
    }

    internal static ConsoleRelay Start(int pid, long start, string? workerExecutable = null)
    {
        var relay = new ConsoleRelay(pid, start, workerExecutable ?? Path.Combine(AppContext.BaseDirectory, "agenticwinheadless.exe"));
        relay.Completion = Task.Run(relay.Serve);
        return relay;
    }

    async Task Serve()
    {
        Process? worker = null;
        try
        {
            using var connect = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            connect.CancelAfter(TimeSpan.FromSeconds(20));
            await _pipe.WaitForConnectionAsync(connect.Token);
            using var input = new StreamReader(_pipe, new UTF8Encoding(false), leaveOpen: true);
            using var output = new StreamWriter(_pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            try
            {
                worker = Process.Start(new ProcessStartInfo(_workerExecutable)
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardInput = true, RedirectStandardOutput = true,
                    ArgumentList = { "console-read", _pid.ToString(), _start.ToString() },
                }) ?? throw new IOException("Could not start console reader");
                var ready = await worker.StandardOutput.ReadLineAsync(_stop.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
                var readyObject = JsonNode.Parse(ready ?? throw new IOException("Console reader exited before startup"))!.AsObject();
                if ((string?)readyObject["error"] is { } failure) throw new IOException(failure);
                if ((bool?)readyObject["ready"] != true) throw new IOException("Console reader did not confirm startup");
                while (await input.ReadLineAsync(_stop.Token) is { } command && command == "read")
                {
                    await worker.StandardInput.WriteLineAsync("read");
                    await worker.StandardInput.FlushAsync(_stop.Token);
                    var line = await worker.StandardOutput.ReadLineAsync(_stop.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
                    if (line is null) throw new IOException("Console reader exited");
                    await output.WriteLineAsync(line);
                }
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                if (_pipe.IsConnected) await output.WriteLineAsync(new JsonObject { ["error"] = error.Message }.ToJsonString());
            }
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { }
        finally
        {
            if (worker is not null)
            {
                try { worker.StandardInput.Close(); } catch (IOException) { }
                try { if (!worker.WaitForExit(3000)) worker.Kill(); } catch (InvalidOperationException) { }
                worker.Dispose();
            }
            Dispose();
        }
    }

    public void Dispose()
    {
        try { _stop.Cancel(); } catch (ObjectDisposedException) { }
        _pipe.Dispose();
    }
}
