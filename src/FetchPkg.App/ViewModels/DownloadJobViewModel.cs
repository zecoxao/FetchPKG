using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using FetchPkg.Core;

namespace FetchPkg.App.ViewModels;

/// <summary>One queued download. Mirrors the Windows DownloadJob, but marshals to the
/// Avalonia UI thread through the Dispatcher instead of a WinForms SynchronizationContext.</summary>
public sealed class DownloadJobViewModel : ViewModelBase
{
    private CancellationTokenSource? _cancellation;
    private PauseTokenSource? _pause;
    private Task? _runTask;

    private string _status = "Queued";
    private double _progress;
    private string _speed = "—";
    private string _eta = "—";
    private string _details = string.Empty;
    private IReadOnlyList<PieceProgress> _pieces = Array.Empty<PieceProgress>();

    public DownloadJobViewModel(Uri source, string outputPath)
    {
        Source = source;
        OutputPath = outputPath;
        Name = System.IO.Path.GetFileName(outputPath);
    }

    public Uri Source { get; }
    public string SourceUrl => Source.AbsoluteUri;
    public string OutputPath { get; }
    public string Name { get; }

    public string Status
    {
        get => _status;
        private set
        {
            if (SetField(ref _status, value))
            {
                OnPropertyChanged(nameof(InfoLine));
                OnPropertyChanged(nameof(IsError));
                OnPropertyChanged(nameof(GroupName));
            }
        }
    }

    public double Progress
    {
        get => _progress;
        private set
        {
            if (SetField(ref _progress, value))
            {
                OnPropertyChanged(nameof(ProgressText));
                OnPropertyChanged(nameof(InfoLine));
            }
        }
    }

    public string ProgressText => $"{Progress:0.00}%";

    public string Speed
    {
        get => _speed;
        private set { if (SetField(ref _speed, value)) OnPropertyChanged(nameof(InfoLine)); }
    }

    public string Eta
    {
        get => _eta;
        private set { if (SetField(ref _eta, value)) OnPropertyChanged(nameof(InfoLine)); }
    }

    public string Details
    {
        get => _details;
        private set { if (SetField(ref _details, value)) OnPropertyChanged(nameof(InfoLine)); }
    }

    public IReadOnlyList<PieceProgress> Pieces
    {
        get => _pieces;
        private set
        {
            _pieces = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DonePercent));
            OnPropertyChanged(nameof(ActivePercent));
        }
    }

    public bool IsRunning => _runTask is { IsCompleted: false };
    public bool IsPaused => _pause?.IsPaused == true;
    public bool IsError => Status == "Error";
    public Task Completion => _runTask ?? Task.CompletedTask;

    /// <summary>The group this job belongs to in the left pane.</summary>
    public string GroupName => Status switch
    {
        "Queued" => "Queued",
        "Completed" => "Completed",
        "Cancelled" or "Error" => "Stopped",
        _ => "Active"
    };

    public bool IsSelectable => true;

    /// <summary>One line under the name in the job row.</summary>
    public string InfoLine => Status switch
    {
        "Downloading" => $"{ProgressText} · {Speed} · {Eta} left",
        "Verifying" => $"Verifying hashes · {ProgressText} · {Speed} · {Eta} left",
        "Completed" => $"Completed · {Details}",
        "Queued" => "Queued · press Start",
        _ => string.IsNullOrEmpty(Details) ? $"{Status} · {ProgressText}" : $"{Status} · {Details}"
    };

    // Split progress: percent finished (green) and percent still in flight (blue). Mirrors JobListView.SplitProgress.
    public double DonePercent => SplitProgress().Done;
    public double ActivePercent => SplitProgress().Active;

    private (double Done, double Active) SplitProgress()
    {
        var pieces = _pieces;
        if (pieces.Count == 0)
        {
            return Status == "Completed" ? (100, 0) : (0, Progress);
        }

        var total = (double)pieces.Sum(piece => piece.Length);
        if (total <= 0)
        {
            return (0, 0);
        }

        if (InCheck(pieces))
        {
            var verified = pieces.Where(p => p.Check is PieceCheck.Verified or PieceCheck.NoHash).Sum(p => p.Length);
            var checking = pieces.Where(p => p.Check == PieceCheck.Verifying).Sum(p => p.CheckedBytes);
            return (100 * verified / total, 100 * checking / total);
        }

        var done = pieces.Where(p => p.Completed >= p.Length).Sum(p => p.Length);
        var partial = pieces.Where(p => p.Completed < p.Length).Sum(p => p.Completed);
        return (100 * done / total, 100 * partial / total);
    }

    public static bool InCheck(IReadOnlyList<PieceProgress> pieces) =>
        pieces.Any(piece => piece.Check != PieceCheck.None);

    public Task StartAsync(DownloadOptions options)
    {
        if (IsRunning)
        {
            return _runTask!;
        }

        _cancellation = new CancellationTokenSource();
        _pause = new PauseTokenSource();
        _runTask = RunAsync(options, _cancellation.Token);
        OnPropertyChanged(nameof(IsRunning));
        return _runTask;
    }

    public void Pause()
    {
        if (!IsRunning || _pause is null) return;
        _pause.Pause();
        Status = "Paused";
    }

    public void Resume()
    {
        if (!IsRunning || _pause is null) return;
        _pause.Resume();
        Status = "Downloading";
    }

    public void Cancel()
    {
        _pause?.Resume();
        _cancellation?.Cancel();
    }

    private async Task RunAsync(DownloadOptions options, CancellationToken cancellationToken)
    {
        Post(() =>
        {
            Status = "Preparing";
            Details = Source.Host;
            Speed = "—";
            Eta = "—";
        });

        try
        {
            using var http = HttpClientBuilder.Create(options);
            var downloader = new PackageDownloader(http);
            var progress = new Progress<DownloadProgress>(OnProgress);
            var result = await downloader.DownloadAsync(
                Source, OutputPath, options, progress, _pause, cancellationToken);

            Post(() =>
            {
                Progress = 100;
                Status = "Completed";
                Speed = FormatRate(result.LogicalSize / Math.Max(0.001, result.Elapsed.TotalSeconds));
                Eta = "Done";
                var storage = result.SparseFileEnabled ? "sparse" : "regular";
                Details = result.Resumed
                    ? $"Resumed; {result.PieceCount} piece(s); {storage} file"
                    : $"{result.PieceCount} piece(s); {storage} file";
            });
        }
        catch (OperationCanceledException)
        {
            Post(() =>
            {
                Status = "Cancelled";
                Eta = "—";
                Details = "Partial data and resume state were preserved.";
            });
        }
        catch (Exception ex)
        {
            Post(() =>
            {
                Status = "Error";
                Eta = "—";
                Details = ex.Message;
            });
        }
        finally
        {
            _pause?.Resume();
            Post(() => OnPropertyChanged(nameof(IsRunning)));
        }
    }

    private void OnProgress(DownloadProgress value)
    {
        Status = value.Stage switch
        {
            DownloadStage.Preparing => "Preparing",
            DownloadStage.Downloading when IsPaused => "Paused",
            DownloadStage.Downloading => "Downloading",
            DownloadStage.Verifying => "Verifying",
            DownloadStage.Completed => "Completed",
            _ => Status
        };
        Progress = value.Percent;
        Speed = value.BytesPerSecond > 0 ? FormatRate(value.BytesPerSecond) : "—";
        Eta = value.EstimatedRemaining is { } eta ? FormatDuration(eta) : "—";
        Details = value.CurrentItem ?? string.Empty;
        if (value.Pieces is not null)
        {
            Pieces = value.Pieces;
        }
    }

    public static string FormatRate(double bytesPerSecond)
    {
        if (bytesPerSecond >= 1024d * 1024 * 1024)
        {
            return $"{bytesPerSecond / (1024d * 1024 * 1024):0.00} GiB/s";
        }

        if (bytesPerSecond >= 1024d * 1024)
        {
            return $"{bytesPerSecond / (1024d * 1024):0.00} MiB/s";
        }

        return $"{bytesPerSecond / 1024:0.00} KiB/s";
    }

    public static string FormatDuration(TimeSpan value)
    {
        if (value.TotalHours >= 1)
        {
            return $"{(int)value.TotalHours}h {value.Minutes}m";
        }

        if (value.TotalMinutes >= 1)
        {
            return $"{value.Minutes}m {value.Seconds}s";
        }

        return $"{Math.Max(0, value.Seconds)}s";
    }

    private static void Post(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
        }
        else
        {
            Dispatcher.UIThread.Post(action);
        }
    }
}
