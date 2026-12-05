using System.Drawing.Drawing2D;
using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;

namespace BgDesk;

// Viewer-only overlay: it is not drawn into the background Windows session.
sealed class AreaOverlay : Form
{
    readonly System.Windows.Forms.Timer _refresh = new() { Interval = 1000 };
    readonly Func<(double Zoom, Point Scroll)> _view;
    List<(Rectangle Tile, string Label)> _areas = [];
    bool _reading;

    public AreaOverlay(Func<(double Zoom, Point Scroll)> view)
    {
        _view = view;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        BackColor = Color.Magenta;
        TransparencyKey = Color.Magenta;
        DoubleBuffered = true;
        _refresh.Tick += async (_, _) => await RefreshAreas();
    }
    protected override bool ShowWithoutActivation => true;
    protected override CreateParams CreateParams
    {
        get { var p = base.CreateParams; p.ExStyle |= 0x20 | 0x80 | 0x08000000; return p; }
    }
    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x84) { m.Result = new IntPtr(-1); return; } // HTTRANSPARENT
        base.WndProc(ref m);
    }
    public void Start() { _refresh.Start(); _ = RefreshAreas(); }
    public void Stop() { _refresh.Stop(); Hide(); }

    async Task RefreshAreas()
    {
        if (_reading || IsDisposed || !Visible) return;
        _reading = true;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            using var pipe = new NamedPipeClientStream(".", Common.AgentPipe, PipeDirection.InOut, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
            await pipe.ConnectAsync(timeout.Token);
            using var reader = new StreamReader(pipe, new UTF8Encoding(false), leaveOpen: true);
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
            await writer.WriteLineAsync("{\"op\":\"workplace.layers\"}".AsMemory(), timeout.Token);
            var response = JsonNode.Parse(await reader.ReadLineAsync(timeout.Token) ?? "")?.AsObject();
            if ((bool?)response?["ok"] != true || response?["layers"] is not JsonArray layers) throw new IOException("Work areas are unavailable.");
            var areas = new List<(Rectangle, string)>();
            foreach (var node in layers)
            {
                if (node?["tile"] is not JsonArray t || t.Count != 4) continue;
                var label = (string?)node["label"];
                if (string.IsNullOrWhiteSpace(label)) label = $"Agent {((int?)node["slot"] ?? 0) + 1}";
                areas.Add((new Rectangle((int)t[0]!, (int)t[1]!, (int)t[2]!, (int)t[3]!), label));
            }
            _areas = areas;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or System.Text.Json.JsonException or InvalidOperationException or ObjectDisposedException) { _areas = []; }
        finally { _reading = false; if (!IsDisposed) Invalidate(); }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var (zoom, scroll) = _view();
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var pen = new Pen(Color.DeepSkyBlue, 2);
        using var bg = new SolidBrush(Color.FromArgb(35, 52, 71));
        foreach (var (tile, label) in _areas)
        {
            var r = new RectangleF((float)(tile.X * zoom + scroll.X), (float)(tile.Y * zoom + scroll.Y), (float)(tile.Width * zoom), (float)(tile.Height * zoom));
            if (!e.ClipRectangle.IntersectsWith(Rectangle.Ceiling(r))) continue;
            e.Graphics.DrawRectangle(pen, r.X, r.Y, Math.Max(0, r.Width - 1), Math.Max(0, r.Height - 1));
            var text = label.Length > 48 ? label[..48] + "…" : label;
            var size = e.Graphics.MeasureString(text, Font);
            e.Graphics.FillRectangle(bg, r.X + 2, r.Y + 2, Math.Min(r.Width - 4, size.Width + 12), size.Height + 4);
            e.Graphics.DrawString(text, Font, Brushes.White, r.X + 8, r.Y + 4);
        }
    }
    protected override void Dispose(bool disposing) { if (disposing) _refresh.Dispose(); base.Dispose(disposing); }
}
