using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FetchPkg.App.Models;
using FetchPkg.Core;

namespace FetchPkg.App.ViewModels;

public sealed class MainWindowViewModel : ViewModelBase
{
    private static readonly string[] Groups = { "Active", "Queued", "Completed", "Stopped" };
    private const int RecentUrlCount = 5;

    private readonly AppSettings _settings;
    private readonly DownloadTuning _tuning;

    private string _urlText = string.Empty;
    private string _statusText = "Ready";
    private string _summaryText = string.Empty;
    private string _activeCountText = "0 active";
    private string _outputButtonText = "Save to…";
    private string _partsSummaryText = "Select a download on the left, or paste a URL above to add one.";
    private DownloadJobViewModel? _selectedJob;
    private object? _selectedListItem;
    private string _listSignature = string.Empty;
    private bool _isPartMapView;

    public MainWindowViewModel(AppSettings settings)
    {
        _settings = settings;
        KeepWithinConnectionCap(keepFiles: true); // saved values over the cap are lowered on load
        _tuning = new DownloadTuning(settings.MaxConnections, settings.SegmentSizeMiB * 1024L * 1024)
        {
            ParallelPieces = settings.ParallelParts,
            VerifyPieceHashes = settings.VerifyHashes
        };
        _isPartMapView = settings.PartMapView;
        UpdateOutputButton();
        RebuildList(force: true);
    }

    public ObservableCollection<DownloadJobViewModel> Jobs { get; } = new();
    public ObservableCollection<object> ListRows { get; } = new();
    public ObservableCollection<PieceRowViewModel> SelectedPieces { get; } = new();

    public AppSettings Settings => _settings;

    // --- Bound display -----------------------------------------------------

    public string UrlText
    {
        get => _urlText;
        set => SetField(ref _urlText, value);
    }

    public string StatusText
    {
        get => _statusText;
        set => SetField(ref _statusText, value);
    }

    public string SummaryText
    {
        get => _summaryText;
        private set => SetField(ref _summaryText, value);
    }

    public string ActiveCountText
    {
        get => _activeCountText;
        private set => SetField(ref _activeCountText, value);
    }

    public string OutputButtonText
    {
        get => _outputButtonText;
        private set => SetField(ref _outputButtonText, value);
    }

    public string PartsSummaryText
    {
        get => _partsSummaryText;
        private set => SetField(ref _partsSummaryText, value);
    }

    public string VersionText { get; } =
        "By Senaxx · FetchPKG " +
        (Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.1.0");

    public IReadOnlyList<string> RecentUrls => _settings.RecentUrls;

    // --- Selection ---------------------------------------------------------

    public object? SelectedListItem
    {
        get => _selectedListItem;
        set
        {
            if (!SetField(ref _selectedListItem, value))
            {
                return;
            }

            if (value is DownloadJobViewModel job)
            {
                SelectedJob = job;
            }
            else if (value is null)
            {
                SelectedJob = null;
            }
        }
    }

    public DownloadJobViewModel? SelectedJob
    {
        get => _selectedJob;
        private set
        {
            if (SetField(ref _selectedJob, value))
            {
                RebuildSelectedPieces();
            }
        }
    }

    // --- View toggle -------------------------------------------------------

    public bool IsPartMapView
    {
        get => _isPartMapView;
        set
        {
            if (SetField(ref _isPartMapView, value))
            {
                _settings.PartMapView = value;
                _settings.Save();
                OnPropertyChanged(nameof(IsListView));
            }
        }
    }

    public bool IsListView => !_isPartMapView;

    public bool IsDark
    {
        get => _settings.DarkTheme;
        set
        {
            if (value == _settings.DarkTheme) return;
            _settings.DarkTheme = value;
            _settings.Save();
            if (Avalonia.Application.Current is { } app)
            {
                app.RequestedThemeVariant = value
                    ? Avalonia.Styling.ThemeVariant.Dark
                    : Avalonia.Styling.ThemeVariant.Light;
            }

            OnPropertyChanged();
        }
    }

    // --- Tuning (live) -----------------------------------------------------

    public decimal FilesAtOnce
    {
        get => _settings.ParallelParts;
        set
        {
            var v = Math.Clamp((int)value, 1, 16);
            if (v == _settings.ParallelParts) return;
            _settings.ParallelParts = v;
            KeepWithinConnectionCap(keepFiles: true);
            ApplyTuning();
            OnPropertyChanged();
        }
    }

    public decimal ConnectionsPerFile
    {
        get => _settings.MaxConnections;
        set
        {
            var v = Math.Clamp((int)value, 1, 32);
            if (v == _settings.MaxConnections) return;
            _settings.MaxConnections = v;
            KeepWithinConnectionCap(keepFiles: false);
            ApplyTuning();
            OnPropertyChanged();
        }
    }

    /// <summary>
    /// When "files at once" × "connections per file" would pass the process-wide connection cap,
    /// lowers the other box (not the one the user just changed) so the product stays within it.
    /// </summary>
    private void KeepWithinConnectionCap(bool keepFiles)
    {
        var files = _settings.ParallelParts;
        var conns = _settings.MaxConnections;
        if (files * conns <= PackageDownloader.MaxTotalConnections)
        {
            return;
        }

        if (keepFiles)
        {
            _settings.MaxConnections = Math.Max(1, PackageDownloader.MaxTotalConnections / Math.Max(1, files));
            OnPropertyChanged(nameof(ConnectionsPerFile));
        }
        else
        {
            _settings.ParallelParts = Math.Max(1, PackageDownloader.MaxTotalConnections / Math.Max(1, conns));
            OnPropertyChanged(nameof(FilesAtOnce));
        }
    }

    public bool VerifyHashes
    {
        get => _settings.VerifyHashes;
        set
        {
            if (value == _settings.VerifyHashes) return;
            _settings.VerifyHashes = value;
            ApplyTuning();
            OnPropertyChanged();
        }
    }

    public bool IgnoreSsl
    {
        get => _settings.IgnoreSslErrors;
        set
        {
            if (value == _settings.IgnoreSslErrors) return;
            _settings.IgnoreSslErrors = value;
            _settings.Save();
            OnPropertyChanged();
        }
    }

    private void ApplyTuning()
    {
        _settings.Save();
        _tuning.MaxConnections = _settings.MaxConnections;
        _tuning.SegmentSizeBytes = _settings.SegmentSizeMiB * 1024L * 1024;
        _tuning.ParallelPieces = _settings.ParallelParts;
        _tuning.VerifyPieceHashes = _settings.VerifyHashes;
    }

    // --- Output folder -----------------------------------------------------

    public string OutputDirectory => _settings.OutputDirectory;

    public void SetOutputDirectory(string path)
    {
        _settings.OutputDirectory = path;
        _settings.Save();
        UpdateOutputButton();
    }

    private void UpdateOutputButton()
    {
        var folder = _settings.OutputDirectory;
        if (string.IsNullOrWhiteSpace(folder))
        {
            OutputButtonText = "Save to…";
            return;
        }

        var name = Path.GetFileName(folder.TrimEnd('\\', '/'));
        OutputButtonText = name.Length > 0 ? name : folder;
    }

    // --- Adding downloads --------------------------------------------------

    public DownloadOptions BuildDownloadOptions() => new()
    {
        MaxConnections = Math.Clamp(_settings.MaxConnections, 1, 64),
        SegmentSizeBytes = Math.Clamp(_settings.SegmentSizeMiB, 1, 1024) * 1024L * 1024,
        UseSparseFile = _settings.UseSparseFiles,
        Resume = true,
        VerifyPieceHashes = _settings.VerifyHashes,
        IgnoreSslErrors = _settings.IgnoreSslErrors,
        ProxyUrl = string.IsNullOrWhiteSpace(_settings.ProxyUrl) ? null : _settings.ProxyUrl.Trim(),
        ParallelPieces = Math.Clamp(_settings.ParallelParts, 1, 64),
        Tuning = _tuning
    };

    /// <summary>Reads a title's version XML and turns its packages into pickable links.</summary>
    public async Task<IReadOnlyList<BrowserLink>> FetchVersionLinksAsync(Uri xmlUri, CancellationToken token)
    {
        using var http = HttpClientBuilder.Create(BuildDownloadOptions());
        var packages = await TitlePatch.FetchAsync(http, xmlUri, token).ConfigureAwait(false);
        var newest = packages.FirstOrDefault(p => p.IsGame)?.ContentVersion;
        return packages.Select(p => new BrowserLink(
            p.IsGame
                ? $"Game version {p.ContentVersion}{(p.ContentVersion == newest ? " (newest)" : "")}{(p.Note is null ? "" : $" · {p.Note}")}"
                : $"Add-on {p.ContentId} · {p.ContentVersion}",
            p.ManifestUrl.AbsoluteUri)).ToList();
    }

    public bool TryParseInput(string text, out Uri uri)
    {
        if (Uri.TryCreate(text.Trim(), UriKind.Absolute, out var parsed) &&
            (parsed.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
             parsed.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            uri = parsed;
            return true;
        }

        uri = null!;
        return false;
    }

    public void AddSource(Uri source)
    {
        if (ManifestUrl.TryGetManifestUri(source, out var manifestUri))
        {
            source = manifestUri;
        }
        else if (ManifestUrl.IsPs5ApplicationPackage(source) &&
                 !source.AbsolutePath.EndsWith("-DP.pkg", StringComparison.OrdinalIgnoreCase))
        {
            StatusText = "This PS5 /app/pkg/ link is one package piece. Add its JSON or _sc.pkg manifest link instead.";
            return;
        }
        else if (ManifestUrl.IsNumberedPackagePiece(source))
        {
            StatusText = "This URL is only one numbered PKG piece. Add the JSON manifest instead.";
            return;
        }

        var outputDirectory = _settings.OutputDirectory.Trim();
        if (outputDirectory.Length == 0)
        {
            StatusText = "Choose an output folder first.";
            return;
        }

        if (Jobs.Any(job => job.Source == source))
        {
            StatusText = "That package is already in the queue.";
            return;
        }

        var preferredPath = Path.Combine(outputDirectory, ManifestUrl.SuggestFileName(source));
        var outputPath = ResolveOutputPath(preferredPath, source);
        var job = new DownloadJobViewModel(source, outputPath);
        Jobs.Add(job);
        RebuildList(force: true);
        SelectedJob = job;
        SelectedListItem = job;
        StatusText = $"Added {job.Name}";
        RememberUrl(source.AbsoluteUri);
    }

    public void RememberUrl(string url)
    {
        _settings.RecentUrls.Remove(url);
        _settings.RecentUrls.Insert(0, url);
        if (_settings.RecentUrls.Count > RecentUrlCount)
        {
            _settings.RecentUrls.RemoveRange(RecentUrlCount, _settings.RecentUrls.Count - RecentUrlCount);
        }

        _settings.Save();
        OnPropertyChanged(nameof(RecentUrls));
    }

    public void ClearHistory()
    {
        _settings.RecentUrls.Clear();
        _settings.Save();
        OnPropertyChanged(nameof(RecentUrls));
        StatusText = "History cleared.";
    }

    private string ResolveOutputPath(string preferredPath, Uri source)
    {
        var pathConflict = Jobs.Any(job => job.OutputPath.Equals(preferredPath, StringComparison.OrdinalIgnoreCase));
        var existingFileCanResume = File.Exists(preferredPath) && HasMatchingResumeState(preferredPath, source);
        if (!pathConflict && (!File.Exists(preferredPath) || existingFileCanResume))
        {
            return preferredPath;
        }

        var directory = Path.GetDirectoryName(preferredPath)!;
        var stem = Path.GetFileNameWithoutExtension(preferredPath);
        var extension = Path.GetExtension(preferredPath);
        for (var index = 2; ; index++)
        {
            var candidate = Path.Combine(directory, $"{stem} ({index}){extension}");
            if (!File.Exists(candidate) &&
                !Jobs.Any(job => job.OutputPath.Equals(candidate, StringComparison.OrdinalIgnoreCase)))
            {
                return candidate;
            }
        }
    }

    private static bool HasMatchingResumeState(string outputPath, Uri source)
    {
        var statePath = outputPath + ".fetchpkg.state.json";
        if (!File.Exists(statePath))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(statePath));
            if (!document.RootElement.TryGetProperty("ManifestUrl", out var value) ||
                value.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            var saved = value.GetString();
            return string.Equals(saved, source.AbsoluteUri, StringComparison.Ordinal) ||
                   string.Equals(saved, ManifestUrl.Normalize(source).AbsoluteUri, StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    // --- Commands over the selection --------------------------------------

    public void Start(IReadOnlyList<DownloadJobViewModel> selected)
    {
        var jobs = selected.Count > 0 ? selected.ToList() : Jobs.ToList();
        jobs = jobs.Where(job => !job.IsRunning && job.Status != "Completed").ToList();
        if (jobs.Count == 0)
        {
            StatusText = "No queued jobs to start.";
            return;
        }

        foreach (var job in jobs)
        {
            _ = RunJobAsync(job);
        }
    }

    private async Task RunJobAsync(DownloadJobViewModel job)
    {
        StatusText = $"Running {job.Name}";
        await job.StartAsync(BuildDownloadOptions());
        if (!Jobs.Any(other => other.IsRunning))
        {
            StatusText = "All downloads finished.";
        }
    }

    public void Pause(IReadOnlyList<DownloadJobViewModel> selected)
    {
        foreach (var job in selected) job.Pause();
    }

    public void Resume(IReadOnlyList<DownloadJobViewModel> selected)
    {
        foreach (var job in selected) job.Resume();
    }

    public void Cancel(IReadOnlyList<DownloadJobViewModel> selected)
    {
        foreach (var job in selected) job.Cancel();
    }

    public void Remove(IReadOnlyList<DownloadJobViewModel> selected)
    {
        foreach (var job in selected.Where(job => !job.IsRunning).ToList())
        {
            Jobs.Remove(job);
            if (ReferenceEquals(job, SelectedJob))
            {
                SelectedJob = null;
            }
        }

        RebuildList(force: true);
    }

    public void ClearCompleted()
    {
        foreach (var job in Jobs.Where(job => job.Status == "Completed").ToList())
        {
            Jobs.Remove(job);
        }

        RebuildList(force: true);
    }

    public IReadOnlyList<DownloadJobViewModel> RunningJobs => Jobs.Where(job => job.IsRunning).ToList();

    // --- Periodic refresh (called from the view's timer) -------------------

    public void Tick()
    {
        RebuildList(force: false);
        RefreshSelectedPieces();
        UpdateSummary();
        UpdatePartsSummary();
    }

    private void UpdatePartsSummary()
    {
        var job = SelectedJob;
        if (job is null)
        {
            PartsSummaryText = "Select a download on the left, or paste a URL above to add one.";
            return;
        }

        var pieces = job.Pieces;
        if (pieces.Count == 0)
        {
            PartsSummaryText = job.Status == "Queued"
                ? "Queued. Press Start to load the manifest and its parts."
                : $"{job.Status} · {job.Details}";
            return;
        }

        var inCheck = DownloadJobViewModel.InCheck(pieces);
        var doneCount = inCheck
            ? pieces.Count(p => p.Check is PieceCheck.Verified or PieceCheck.NoHash)
            : pieces.Count(p => p.Completed >= p.Length);
        var activeCount = inCheck
            ? pieces.Count(p => p.Check == PieceCheck.Verifying)
            : pieces.Count(p => p.ActiveSegments > 0 && p.Completed < p.Length);
        var failedCount = pieces.Count(p => p.Check == PieceCheck.Failed);
        var waitCount = pieces.Count - doneCount - activeCount - failedCount;
        var bytes = inCheck
            ? $"Verified {PieceRowViewModel.FormatSize(pieces.Sum(p => p.CheckedBytes))} / {PieceRowViewModel.FormatSize(pieces.Sum(p => p.Length))}"
            : $"{PieceRowViewModel.FormatSize(pieces.Sum(p => p.Completed))} / {PieceRowViewModel.FormatSize(pieces.Sum(p => p.Length))}";
        var label = inCheck ? "Verified" : "Done";
        var activeLabel = inCheck ? "Verifying" : "Downloading";
        var countText = pieces.Count == 1 ? "1 part" : $"{pieces.Count} parts";
        var failText = failedCount > 0 ? $" · Hash failed {failedCount}" : string.Empty;
        PartsSummaryText =
            $"{countText} · {bytes} · {label} {doneCount} · {activeLabel} {activeCount} · Waiting {waitCount}{failText}";
    }

    private void RebuildList(bool force)
    {
        var signature = string.Join("|", Jobs.Select(job => job.GroupName + ":" + job.GetHashCode()));
        if (!force && signature == _listSignature)
        {
            return;
        }

        _listSignature = signature;
        var keepSelected = SelectedJob;

        ListRows.Clear();
        foreach (var group in Groups)
        {
            var members = Jobs.Where(job => job.GroupName == group).ToList();
            if (members.Count == 0)
            {
                continue;
            }

            ListRows.Add(new GroupHeaderRow(group, members.Count));
            foreach (var job in members)
            {
                ListRows.Add(job);
            }
        }

        if (keepSelected is not null && Jobs.Contains(keepSelected))
        {
            SelectedListItem = keepSelected;
        }
        else if (SelectedJob is null && Jobs.Count > 0)
        {
            SelectedListItem = Jobs[0];
        }
    }

    private void RebuildSelectedPieces()
    {
        SelectedPieces.Clear();
        var pieces = SelectedJob?.Pieces ?? Array.Empty<PieceProgress>();
        foreach (var piece in pieces)
        {
            SelectedPieces.Add(new PieceRowViewModel(piece));
        }
    }

    private void RefreshSelectedPieces()
    {
        var pieces = SelectedJob?.Pieces ?? Array.Empty<PieceProgress>();
        if (pieces.Count != SelectedPieces.Count)
        {
            RebuildSelectedPieces();
            return;
        }

        var inCheck = DownloadJobViewModel.InCheck(pieces);
        for (var i = 0; i < pieces.Count; i++)
        {
            SelectedPieces[i].Update(pieces[i], inCheck);
        }
    }

    private void UpdateSummary()
    {
        var running = Jobs.Count(job => job.IsRunning);
        ActiveCountText = running == 1 ? "1 active" : $"{running} active";
        if (running == 0)
        {
            SummaryText = $"{Jobs.Count} in list";
            return;
        }

        var connections = Jobs.Where(job => job.IsRunning).Sum(job => job.Pieces.Sum(piece => piece.ActiveSegments));
        var speed = Jobs.FirstOrDefault(job => job.Status == "Downloading")?.Speed ?? "—";
        SummaryText = $"{running} running · {connections} of {PackageDownloader.MaxTotalConnections} connections · {speed}";
    }
}
