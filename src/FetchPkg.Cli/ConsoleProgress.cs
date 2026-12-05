using System.Text;
using FetchPkg.Core;

namespace FetchPkg.Cli;

/// <summary>
/// Renders a live, axel-style progress display for a running download: an overall
/// bar plus a bar for each part file currently being fetched. Falls back to plain
/// one-line updates when the output is not an interactive terminal.
/// </summary>
internal sealed class ConsoleProgress : IProgress<DownloadProgress>, IDisposable
{
    private const string Reset = "\u001b[0m";
    private const string Dim = "\u001b[2m";
    private const string Green = "\u001b[32m";
    private const string Cyan = "\u001b[36m";
    private const string Yellow = "\u001b[33m";
    private const string Red = "\u001b[31m";

    private static readonly bool ColorOut =
        !Console.IsOutputRedirected && Environment.GetEnvironmentVariable("NO_COLOR") is null;

    private readonly bool _ansi = !Console.IsOutputRedirected;
    private readonly int _maxPieceLines;
    private readonly object _lock = new();

    private volatile DownloadProgress? _latest;
    private Timer? _timer;
    private int _blockLines;
    private int _slots = -1;
    private bool _finished;
    private long _lastPlainTicks;
    private DownloadStage _lastPlainStage = (DownloadStage)(-1);

    public ConsoleProgress(int maxPieceLines = 8)
    {
        _maxPieceLines = Math.Clamp(maxPieceLines, 1, 12);
    }

    public void Report(DownloadProgress value) => _latest = value;

    public void Start()
    {
        if (_ansi)
        {
            try { Console.OutputEncoding = Encoding.UTF8; } catch { /* redirected */ }
            Write("\u001b[?25l"); // hide cursor
        }

        _timer = new Timer(_ => Render(final: false), null, 120, _ansi ? 120 : 1000);
    }

    public void Finish()
    {
        lock (_lock)
        {
            if (_finished)
            {
                return;
            }

            _finished = true;
        }

        _timer?.Dispose();
        _timer = null;
        Render(final: true);
        if (_ansi)
        {
            Write("\u001b[?25h"); // show cursor
        }
    }

    private void Render(bool final)
    {
        lock (_lock)
        {
            if (_finished && !final)
            {
                return;
            }

            var p = _latest;
            if (p is null || p.Pieces is null || p.TotalBytes <= 0)
            {
                return;
            }

            if (_ansi)
            {
                RenderAnsi(p);
            }
            else
            {
                RenderPlain(p, final);
            }
        }
    }

    // ---- ANSI in-place rendering -----------------------------------------

    private void RenderAnsi(DownloadProgress p)
    {
        if (_slots < 0)
        {
            _slots = Math.Clamp(Math.Min(p.Pieces!.Count, _maxPieceLines), 1, 12);
        }

        var width = Width();
        var lines = BuildBlock(p, width);

        var sb = new StringBuilder();
        if (_blockLines > 0)
        {
            sb.Append($"\u001b[{_blockLines}A");
        }

        foreach (var line in lines)
        {
            sb.Append("\u001b[2K").Append(line).Append('\n');
        }

        for (var k = lines.Count; k < _blockLines; k++)
        {
            sb.Append("\u001b[2K\n");
        }

        if (_blockLines > lines.Count)
        {
            sb.Append($"\u001b[{_blockLines - lines.Count}A");
        }

        _blockLines = lines.Count;
        Write(sb.ToString());
    }

    private List<string> BuildBlock(DownloadProgress p, int width)
    {
        var lines = new List<string>();
        var stage = p.Stage switch
        {
            DownloadStage.Preparing => "preparing",
            DownloadStage.Downloading => "downloading",
            DownloadStage.Verifying => "verifying",
            _ => "done"
        };

        var done = p.Pieces!.Count(x => x.Percent >= 100);

        // Header.
        lines.Add(Compose(new[]
        {
            new Seg("package", Dim),
            new Seg($"  [{stage}]  ", Cyan),
            new Seg($"{done}/{p.Pieces!.Count} parts", null),
        }, width));

        // Overall bar.
        lines.Add(OverallLine(p, width));

        // Active / verifying parts, newest-indexed first, padded to a stable height.
        var interesting = p.Pieces
            .Where(x => (p.Stage == DownloadStage.Verifying ? x.Check == PieceCheck.Verifying : x.ActiveSegments > 0))
            .OrderBy(x => x.Index)
            .Take(_slots)
            .ToList();

        foreach (var piece in interesting)
        {
            lines.Add(PieceLine(piece, p.Stage, width));
        }

        for (var k = interesting.Count; k < _slots; k++)
        {
            lines.Add(string.Empty);
        }

        return lines;
    }

    private string OverallLine(DownloadProgress p, int width)
    {
        var barW = Math.Clamp(width - 48, 10, 40);
        var filled = (int)Math.Round(p.Percent / 100 * barW);
        filled = Math.Clamp(filled, 0, barW);

        var eta = p.EstimatedRemaining is { } r ? Duration(r) : "--:--";
        var stats = p.Stage == DownloadStage.Verifying
            ? $" {p.Percent,5:0.0}%  {Rate(p.BytesPerSecond)}"
            : $" {p.Percent,5:0.0}%  {Size(p.BytesCompleted)}/{Size(p.TotalBytes)}  {Rate(p.BytesPerSecond)}  ETA {eta}  {p.ActiveSegments}/{PackageDownloader.MaxTotalConnections} conn";

        return Compose(new[]
        {
            new Seg("[", Dim),
            new Seg(new string('█', filled), Green),
            new Seg(new string('░', barW - filled), Dim),
            new Seg("]", Dim),
            new Seg(stats, null),
        }, width);
    }

    private string PieceLine(PieceProgress piece, DownloadStage stage, int width)
    {
        var pct = stage == DownloadStage.Verifying ? piece.CheckPercent : piece.Percent;
        var barW = Math.Clamp(width - 40, 8, 28);
        var filled = Math.Clamp((int)Math.Round(pct / 100 * barW), 0, barW);
        var fillColor = stage == DownloadStage.Verifying ? Cyan : Green;

        var tag = piece.Check switch
        {
            PieceCheck.Verified => new Seg("  ok", Green),
            PieceCheck.Failed => new Seg("  FAIL", Red),
            PieceCheck.Verifying => new Seg("  …", Cyan),
            _ => new Seg(piece.ActiveSegments > 0 ? $"  ×{piece.ActiveSegments}" : "", Dim),
        };

        var name = Shorten(piece.Name, 18);
        return Compose(new[]
        {
            new Seg($"  #{piece.Index:D2} ", Dim),
            new Seg(name.PadRight(18), null),
            new Seg(" [", Dim),
            new Seg(new string('█', filled), fillColor),
            new Seg(new string('░', barW - filled), Dim),
            new Seg("] ", Dim),
            new Seg($"{pct,5:0.0}%", null),
            tag,
        }, width);
    }

    // ---- Plain (non-TTY) rendering ---------------------------------------

    private void RenderPlain(DownloadProgress p, bool final)
    {
        var now = Environment.TickCount64;
        var stageChanged = p.Stage != _lastPlainStage;
        if (!final && !stageChanged && now - _lastPlainTicks < 1000)
        {
            return;
        }

        _lastPlainTicks = now;
        _lastPlainStage = p.Stage;

        var eta = p.EstimatedRemaining is { } r ? Duration(r) : "--:--";
        var done = p.Pieces!.Count(x => x.Percent >= 100);
        Console.Out.WriteLine(
            $"[{p.Stage,-11}] {p.Percent,5:0.0}%  {Size(p.BytesCompleted)}/{Size(p.TotalBytes)}  " +
            $"{Rate(p.BytesPerSecond)}  ETA {eta}  {p.ActiveSegments} conn  {done}/{p.Pieces!.Count} parts");
    }

    // ---- helpers ----------------------------------------------------------

    private readonly record struct Seg(string Text, string? Color);

    private static string Compose(IReadOnlyList<Seg> segs, int width)
    {
        var sb = new StringBuilder();
        var visible = 0;
        foreach (var s in segs)
        {
            if (visible >= width)
            {
                break;
            }

            var text = s.Text;
            if (visible + text.Length > width)
            {
                text = text[..(width - visible)];
            }

            if (ColorOut && s.Color is not null && text.Length > 0)
            {
                sb.Append(s.Color).Append(text).Append(Reset);
            }
            else
            {
                sb.Append(text);
            }

            visible += text.Length;
        }

        return sb.ToString();
    }

    private static int Width()
    {
        try
        {
            return Math.Clamp(Console.WindowWidth, 60, 200);
        }
        catch
        {
            return 100;
        }
    }

    private static string Shorten(string name, int max)
    {
        if (name.Length <= max)
        {
            return name;
        }

        return name[..(max - 1)] + "…";
    }

    private static void Write(string text) => Console.Out.Write(text);

    public static string Size(double bytes)
    {
        string[] units = { "B", "KiB", "MiB", "GiB", "TiB" };
        var i = 0;
        while (bytes >= 1024 && i < units.Length - 1)
        {
            bytes /= 1024;
            i++;
        }

        return i == 0 ? $"{bytes:0} {units[i]}" : $"{bytes:0.00} {units[i]}";
    }

    public static string Rate(double bytesPerSecond) => bytesPerSecond <= 0 ? "   —" : $"{Size(bytesPerSecond)}/s";

    public static string Duration(TimeSpan span)
    {
        if (span.TotalHours >= 1)
        {
            return $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}";
        }

        return $"{span.Minutes:00}:{span.Seconds:00}";
    }

    public static string Ok(string text) => ColorOut ? $"{Green}{text}{Reset}" : text;
    public static string Warn(string text) => ColorOut ? $"{Yellow}{text}{Reset}" : text;
    public static string Err(string text) => ColorOut ? $"{Red}{text}{Reset}" : text;

    public void Dispose() => _timer?.Dispose();
}
