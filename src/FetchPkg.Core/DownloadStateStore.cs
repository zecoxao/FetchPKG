using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FetchPkg.Core;

internal sealed class DownloadStateStore
{
    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DownloadStateDocument _document;
    private long _lastSave;
    private bool _dirty;

    // Rewriting the whole state (hundreds of KB on a big package) after every segment held up the
    // connections, worst on network shares. Marks are saved at most this often; a crash loses at
    // most this much resume progress, and those segments are downloaded again.
    private static readonly TimeSpan SaveInterval = TimeSpan.FromSeconds(2);

    private DownloadStateStore(string path, DownloadStateDocument document)
    {
        _path = path;
        _document = document;
    }

    public bool WasResumed { get; private init; }

    /// <summary>Runs before each save, after the marks to save are taken: flushes the output file.</summary>
    public Action? BeforeSave { get; set; }

    public static async Task<DownloadStateStore> OpenAsync(
        string outputPath,
        PackageManifest manifest,
        bool resume,
        CancellationToken cancellationToken)
    {
        var statePath = outputPath + ".fetchpkg.state.json";
        var fingerprint = ComputeManifestFingerprint(manifest);
        if (resume && File.Exists(statePath))
        {
            try
            {
                await using var stream = File.OpenRead(statePath);
                var existing = await JsonSerializer.DeserializeAsync<DownloadStateDocument>(
                    stream,
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                if (existing is not null &&
                    existing.Version == DownloadStateDocument.CurrentVersion &&
                    string.Equals(existing.ManifestUrl, manifest.Source.AbsoluteUri, StringComparison.Ordinal) &&
                    existing.TotalSize == manifest.OriginalFileSize &&
                    existing.OutputInitialized &&
                    existing.CompletedSegments is not null &&
                    string.Equals(existing.ManifestFingerprint, fingerprint, StringComparison.Ordinal))
                {
                    return new DownloadStateStore(statePath, existing) { WasResumed = true };
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // Invalid or stale state is replaced below.
            }
        }

        var document = new DownloadStateDocument
        {
            Version = DownloadStateDocument.CurrentVersion,
            ManifestUrl = manifest.Source.AbsoluteUri,
            ManifestFingerprint = fingerprint,
            TotalSize = manifest.OriginalFileSize,
            OutputInitialized = false,
            CompletedSegments = new HashSet<string>(StringComparer.Ordinal)
        };
        var store = new DownloadStateStore(statePath, document);
        await store.SaveAsync(cancellationToken).ConfigureAwait(false);
        return store;
    }

    /// <summary>The ranges of a piece marked completed, from keys "piece:offset:length".</summary>
    public List<(long Start, long Length)> CompletedRanges(int pieceIndex)
    {
        var prefix = pieceIndex + ":";
        var ranges = new List<(long Start, long Length)>();
        lock (_document.CompletedSegments)
        {
            foreach (var key in _document.CompletedSegments)
            {
                var parts = key.Split(':');
                if (key.StartsWith(prefix, StringComparison.Ordinal) &&
                    parts.Length == 3 &&
                    long.TryParse(parts[1], out var start) &&
                    long.TryParse(parts[2], out var length) &&
                    start >= 0 && length > 0)
                {
                    ranges.Add((start, length));
                }
            }
        }

        return ranges;
    }

    public async Task MarkOutputInitializedAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _document.OutputInitialized = true;
            await SaveCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task MarkCompletedAsync(DownloadSegment segment, CancellationToken cancellationToken)
    {
        lock (_document.CompletedSegments)
        {
            _document.CompletedSegments.Add(segment.Key);
            _dirty = true;
        }

        // Skip when saved recently or when another save is running: a later mark or FlushAsync saves it.
        if (Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastSave)) < SaveInterval || !_gate.Wait(0))
        {
            return;
        }

        try
        {
            await SaveCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Saves marks not yet written. Called when a batch of segments ends, also on cancel or error.</summary>
    public async Task FlushAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_dirty)
            {
                await SaveCoreAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ClearPieceAsync(int pieceIndex, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_document.CompletedSegments)
            {
                _document.CompletedSegments.RemoveWhere(key => key.StartsWith(pieceIndex + ":", StringComparison.Ordinal));
            }

            await SaveCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task CompleteAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (File.Exists(_path))
            {
                await RetryOnShareAsync(() => File.Delete(_path), CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static string ComputeManifestFingerprint(PackageManifest manifest)
    {
        var text = new StringBuilder();
        text.Append(manifest.Source.AbsoluteUri).Append('\n')
            .Append(manifest.OriginalFileSize).Append('\n');

        foreach (var piece in manifest.Pieces.OrderBy(piece => piece.Index))
        {
            text.Append(piece.Index).Append('|')
                .Append(piece.Url.AbsoluteUri).Append('|')
                .Append(piece.Offset).Append('|')
                .Append(piece.Length).Append('|')
                .Append(piece.HashHex ?? string.Empty).Append('\n');
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    private async Task SaveAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await SaveCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task SaveCoreAsync(CancellationToken cancellationToken)
    {
        var tempPath = _path + ".tmp";
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
        await using (var stream = new FileStream(
                         tempPath,
                         FileMode.Create,
                         FileAccess.Write,
                         FileShare.None,
                         16 * 1024,
                         FileOptions.Asynchronous | FileOptions.WriteThrough))
        {
            // Marks are added without the gate, so serialize a copy taken under the set's lock.
            DownloadStateDocument snapshot;
            lock (_document.CompletedSegments)
            {
                snapshot = new DownloadStateDocument
                {
                    Version = _document.Version,
                    ManifestUrl = _document.ManifestUrl,
                    ManifestFingerprint = _document.ManifestFingerprint,
                    TotalSize = _document.TotalSize,
                    OutputInitialized = _document.OutputInitialized,
                    CompletedSegments = new HashSet<string>(_document.CompletedSegments, StringComparer.Ordinal)
                };
                _dirty = false;
            }

            if (BeforeSave is { } beforeSave)
            {
                await Task.Run(beforeSave, cancellationToken).ConfigureAwait(false);
            }

            await JsonSerializer.SerializeAsync(stream, snapshot, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        await RetryOnShareAsync(() => File.Move(tempPath, _path, overwrite: true), cancellationToken)
            .ConfigureAwait(false);
        Interlocked.Exchange(ref _lastSave, Stopwatch.GetTimestamp());
    }

    // SMB shares briefly deny a rename over, or delete of, a file whose last handle just closed
    // (about 6 % of state saves on a NAS); without a retry that one failure ends the download.
    private static async Task RetryOnShareAsync(Action action, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                action();
                return;
            }
            catch (Exception ex) when (attempt < 10 && ex is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(50 * attempt, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private sealed class DownloadStateDocument
    {
        public const int CurrentVersion = 2;

        public int Version { get; set; }
        public string ManifestUrl { get; set; } = string.Empty;
        public string ManifestFingerprint { get; set; } = string.Empty;
        public long TotalSize { get; set; }
        public bool OutputInitialized { get; set; }
        public HashSet<string> CompletedSegments { get; set; } = new(StringComparer.Ordinal);
    }
}
