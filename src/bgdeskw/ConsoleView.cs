using System.Globalization;
using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;

namespace BgDesk;

/// <summary>A read-only window in the layer. Console attachment affects only this disposable process.</summary>
internal sealed class ConsoleView : Form
{
    readonly IConsoleReader _reader;
    readonly TextBox _text = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true,
        WordWrap = false, ScrollBars = ScrollBars.Both, Font = new Font("Consolas", 10) };
    readonly Label _status = new() { Dock = DockStyle.Top, AutoSize = false, Height = 24,
        Text = "Read-only console buffer; Windows Terminal presentation may differ." };
    readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };

    ConsoleView(IConsoleReader reader, int pid, ConsoleSnapshot initial)
    {
        _reader = reader;
        Text = $"Console view — PID {pid}";
        Width = 1000;
        Height = 700;
        Controls.Add(_text);
        Controls.Add(_status);
        Display(initial);
        _timer.Tick += (_, _) => RefreshBuffer();
        Shown += (_, _) => _timer.Start();
        FormClosed += (_, _) => { _timer.Dispose(); _reader.Dispose(); };
    }

    void RefreshBuffer()
    {
        try
        {
            Display(_reader.Read());
        }
        catch (Exception error)
        {
            _timer.Stop();
            _status.Text = "Console no longer available: " + error.Message;
        }
    }

    void Display(ConsoleSnapshot snapshot)
    {
        var display = snapshot.Text.Replace("\n", "\r\n", StringComparison.Ordinal);
        if (_text.Text != display)
        {
            var position = Math.Min(_text.SelectionStart, display.Length);
            _text.Text = display;
            _text.Select(position, 0);
        }
    }

    internal static JsonObject Open(Layer layer, int pid, long startTime, string? relay)
    {
        if (pid <= 0 || startTime <= 0) throw new ArgumentException("Invalid process identity");
        var pipeName = "bgdesk-console-view-" + Guid.NewGuid().ToString("N");
        using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte,
            PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var connected = pipe.WaitForConnectionAsync(timeout.Token);
        var executable = Path.Combine(AppContext.BaseDirectory, "bgdeskw.exe");
        if (relay is not null && (!relay.StartsWith("bgdesk-console-relay-", StringComparison.Ordinal) ||
                                  !Guid.TryParseExact(relay["bgdesk-console-relay-".Length..], "N", out _)))
            throw new ArgumentException("Invalid relay identifier");
        var arguments = $"console-view {pid} {startTime} {pipeName}" + (relay is null ? "" : $" {relay}");
        var (viewerPid, note) = Layers.Launch(layer, executable, arguments, null);
        try
        {
            connected.GetAwaiter().GetResult();
            using var input = new StreamReader(pipe, new UTF8Encoding(false));
            var line = input.ReadLineAsync(timeout.Token).AsTask().GetAwaiter().GetResult();
            var result = JsonNode.Parse(line ?? throw new IOException("Console viewer closed without a status"))!.AsObject();
            if (result["attach_error"] is not null) return new JsonObject { ["attach_error"] = result["attach_error"]!.DeepClone() };
            if ((string?)result["error"] is { } error) throw new InvalidOperationException(error);
            if ((bool?)result["ready"] != true) throw new IOException("Console viewer did not confirm startup");
            if (note is not null) throw new IOException(note);
            return new JsonObject { ["pid"] = viewerPid, ["transport"] = relay is null ? "direct" : "relay" };
        }
        catch (OperationCanceledException) { throw new TimeoutException("Console viewer did not start in time"); }
    }

    internal static int Run(string pidText, string startText, string pipeName, string? relay)
    {
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.Out,
            PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
        pipe.Connect(10000);
        using var output = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
        IConsoleReader? reader = null;
        var ready = false;
        try
        {
            if (!int.TryParse(pidText, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) ||
                !long.TryParse(startText, NumberStyles.None, CultureInfo.InvariantCulture, out var startTime))
                throw new ArgumentException("Invalid process identity");
            reader = relay is null ? ConsoleBufferReader.Attach(pid, startTime) : new ConsolePipeReader(relay, pid, startTime);
            var initial = reader.Read();
            Application.EnableVisualStyles();
            using var view = new ConsoleView(reader, pid, initial);
            view.Shown += (_, _) =>
            {
                output.WriteLine(new JsonObject { ["ready"] = true }.ToJsonString());
                ready = true;
            };
            Application.Run(view);
            if (!ready) throw new IOException("Console viewer closed before its window was shown");
            reader = null;
            return 0;
        }
        catch (ConsoleAttachmentException error)
        {
            if (!ready && pipe.IsConnected) output.WriteLine(new JsonObject { ["attach_error"] = error.NativeErrorCode }.ToJsonString());
            return 1;
        }
        catch (Exception error)
        {
            if (!ready && pipe.IsConnected) output.WriteLine(new JsonObject { ["error"] = error.Message }.ToJsonString());
            return 1;
        }
        finally { reader?.Dispose(); }
    }
}

internal sealed class ConsolePipeReader : IConsoleReader
{
    readonly NamedPipeClientStream _pipe;
    readonly StreamReader _input;
    readonly StreamWriter _output;
    readonly int _pid;
    readonly long _start;

    internal ConsolePipeReader(string name, int pid, long start)
    {
        (_pid, _start) = (pid, start);
        _pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
        try { _pipe.Connect(10000); }
        catch { _pipe.Dispose(); throw; }
        _input = new StreamReader(_pipe, new UTF8Encoding(false), leaveOpen: true);
        _output = new StreamWriter(_pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
    }

    public ConsoleSnapshot Read()
    {
        _output.WriteLine("read");
        var line = _input.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
        var response = JsonNode.Parse(line ?? throw new IOException("Console relay disconnected"))!.AsObject();
        if ((string?)response["error"] is { } error) throw new IOException(error);
        if ((int?)response["pid"] != _pid || (long?)response["start_time"] != _start)
            throw new IOException("Console relay returned a different process identity");
        return new ConsoleSnapshot(_pid, _start, (int)response["width"]!, (int)response["height"]!, (string)response["text"]!);
    }

    public void Dispose()
    {
        _output.Dispose();
        _input.Dispose();
        _pipe.Dispose();
    }
}
