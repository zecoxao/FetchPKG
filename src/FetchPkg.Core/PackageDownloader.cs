using Microsoft.Win32.SafeHandles;
using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;

namespace FetchPkg.Core;

public sealed class PackageDownloader
{
    private readonly HttpClient _http;

    public PackageDownloader(HttpClient http)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
    }

    public async Task<DownloadResult> DownloadAsync(
        Uri source,
        string outputPath,
        DownloadOptions options,
        IProgress<DownloadProgress>? progress = null,
        PauseTokenSource? pause = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        ArgumentNullException.ThrowIfNull(options);

        ValidateOptions(options);
        pause ??= new PauseTokenSource();

        var stopwatch = Stopwatch.StartNew();
        progress?.Report(new DownloadProgress(DownloadStage.Preparing, 0, 0, 0, 0, "Loading manifest"));

        var manifest = await new ManifestClient(_http).LoadAsync(source, cancellationToken).ConfigureAwait(false);
        var transferSize = manifest.Pieces.Sum(piece => piece.Length);

        var fullOutputPath = Path.GetFullPath(outputPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullOutputPath)!);

        var resumeCandidate = options.Resume &&
                              File.Exists(fullOutputPath) &&
                              new FileInfo(fullOutputPath).Length == manifest.OriginalFileSize;

        var state = await DownloadStateStore.OpenAsync(
            fullOutputPath,
            manifest,
            resumeCandidate,
            cancellationToken).ConfigureAwait(false);
        var usableExistingFile = resumeCandidate && state.WasResumed;

        using var handle = File.OpenHandle(
            fullOutputPath,
            usableExistingFile ? FileMode.Open : FileMode.Create,
            FileAccess.ReadWrite,
            FileShare.Read,
            FileOptions.Asynchronous | FileOptions.RandomAccess);

        var sparseEnabled = (File.GetAttributes(fullOutputPath) & FileAttributes.SparseFile) != 0;
        if (options.UseSparseFile && !sparseEnabled)
        {
            sparseEnabled = SparseFile.TryEnable(handle, out _);
        }

        RandomAccess.SetLength(handle, manifest.OriginalFileSize);
        // Segments marked done must be on disk before the state says so, or a resume skips lost bytes.
        state.BeforeSave = () => RandomAccess.FlushToDisk(handle);
        if (!usableExistingFile)
        {
            await state.MarkOutputInitializedAsync(cancellationToken).ConfigureAwait(false);
        }

        // A fresh state store has no completed ranges, so this is all zeros unless the download resumes.
        var pending = SegmentQueue.ForPieces(manifest.Pieces, state);
        var pieceBytes = manifest.Pieces.Select(piece => piece.Length - pending.RemainingBytes(piece.Index)).ToArray();

        var reporter = new ProgressReporter(progress, manifest.Pieces, stopwatch, pieceBytes);
        reporter.Report(DownloadStage.Downloading, "Starting", force: true);

        await DownloadSegmentsAsync(
            pending,
            handle,
            state,
            options,
            pause,
            reporter,
            cancellationToken).ConfigureAwait(false);

        if (options.Tuning?.VerifyPieceHashes ?? options.VerifyPieceHashes)
        {
            reporter.Report(DownloadStage.Verifying, "Verifying piece hashes", force: true);
            var parallel = Math.Max(1, options.Tuning?.ParallelPieces ?? options.ParallelPieces);
            var failed = await VerifyPiecesAsync(manifest.Pieces, handle, reporter, pause, parallel, cancellationToken)
                .ConfigureAwait(false);
            if (failed.Count > 0)
            {
                foreach (var piece in failed)
                {
                    await state.ClearPieceAsync(piece.Index, cancellationToken).ConfigureAwait(false);
                    reporter.AdjustCompleted(-piece.Length, piece.Index);
                }

                reporter.Report(DownloadStage.Downloading, $"Retrying {failed.Count} piece(s)", force: true);
                await DownloadSegmentsAsync(
                    SegmentQueue.ForPieces(failed, state),
                    handle,
                    state,
                    options,
                    pause,
                    reporter,
                    cancellationToken).ConfigureAwait(false);

                var stillBad = await VerifyPiecesAsync(failed, handle, reporter, pause, parallel, cancellationToken)
                    .ConfigureAwait(false);
                if (stillBad.Count > 0)
                {
                    throw new InvalidDataException(
                        $"Hash verification failed for piece(s) {string.Join(", ", stillBad.Select(piece => piece.Index + 1))} after a complete retry.");
                }
            }
        }

        RandomAccess.FlushToDisk(handle);
        await state.CompleteAsync().ConfigureAwait(false);
        reporter.SetAllCompleted();
        reporter.Report(DownloadStage.Completed, Path.GetFileName(fullOutputPath), force: true);
        stopwatch.Stop();

        return new DownloadResult(
            fullOutputPath,
            manifest.OriginalFileSize,
            manifest.Pieces.Count,
            stopwatch.Elapsed,
            sparseEnabled,
            state.WasResumed);
    }

    // Connections and segment size are read again whenever a connection becomes free, so a change
    // to options.Tuning applies to the running download: more connections start at once, fewer
    // take effect as running segments finish, and a new size applies to the next segments.
    private async Task DownloadSegmentsAsync(
        SegmentQueue queue,
        SafeFileHandle handle,
        DownloadStateStore state,
        DownloadOptions options,
        PauseTokenSource pause,
        ProgressReporter reporter,
        CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var running = new List<Task>();
        Exception? failure = null;
        try
        {
        while (true)
        {
            for (var i = running.Count - 1; i >= 0; i--)
            {
                if (!running[i].IsCompleted)
                {
                    continue;
                }

                if (running[i].IsFaulted && failure is null)
                {
                    failure = running[i].Exception!.InnerException;
                    linked.Cancel();
                }

                running.RemoveAt(i);
            }

            if (failure is null && !cancellationToken.IsCancellationRequested)
            {
                // Connections count per part file: files at once x connections per file, and all
                // downloads of the app together stay within MaxTotalConnections.
                var perPiece = options.Tuning?.MaxConnections ?? options.MaxConnections;
                var pieces = options.Tuning?.ParallelPieces ?? options.ParallelPieces;
                var size = options.Tuning?.SegmentSizeBytes ?? options.SegmentSizeBytes;
                var limit = Math.Min(MaxTotalConnections, perPiece * pieces);
                while (running.Count < limit && TryTakeConnection())
                {
                    if (!queue.TryTake(size, pieces, perPiece, out var segment))
                    {
                        ReleaseConnection();
                        break;
                    }

                    running.Add(DownloadOneSegmentAsync(segment, queue, handle, state, options, pause, reporter, linked.Token));
                }
            }

            if (running.Count == 0)
            {
                break;
            }

            await Task.WhenAny(running.Append(Task.Delay(250))).ConfigureAwait(false);
        }
        }
        finally
        {
            try
            {
                await state.FlushAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The segments not saved as done are downloaded again on resume; the original error matters more.
            }
        }

        if (failure is not null)
        {
            ExceptionDispatchInfo.Throw(failure);
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    /// <summary>Upper bound on open connections of all downloads in this process together.</summary>
    public const int MaxTotalConnections = 64;

    private static int s_openConnections;

    /// <summary>Open connections of all downloads in this process.</summary>
    public static int OpenConnections => Volatile.Read(ref s_openConnections);

    private static bool TryTakeConnection()
    {
        if (Interlocked.Increment(ref s_openConnections) <= MaxTotalConnections)
        {
            return true;
        }

        Interlocked.Decrement(ref s_openConnections);
        return false;
    }

    private static void ReleaseConnection() => Interlocked.Decrement(ref s_openConnections);

    // A read that gets no byte for this long is a stalled connection: drop it and retry the segment.
    internal static TimeSpan ReadStallTimeout { get; set; } = TimeSpan.FromSeconds(60);

    private async Task DownloadOneSegmentAsync(
        DownloadSegment segment,
        SegmentQueue queue,
        SafeFileHandle handle,
        DownloadStateStore state,
        DownloadOptions options,
        PauseTokenSource pause,
        ProgressReporter reporter,
        CancellationToken token)
    {
        try
        {
            await pause.WaitWhilePausedAsync(token).ConfigureAwait(false);
            reporter.SegmentStarted(segment.Piece.Index);
            try
            {
                await DownloadWithRetryAsync(segment, handle, options, pause, reporter, token).ConfigureAwait(false);
                await state.MarkCompletedAsync(segment, token).ConfigureAwait(false);
            }
            finally
            {
                reporter.SegmentFinished(segment.Piece.Index);
            }
        }
        finally
        {
            queue.Release(segment);
            ReleaseConnection();
        }
    }

    private async Task DownloadWithRetryAsync(
        DownloadSegment segment,
        SafeFileHandle handle,
        DownloadOptions options,
        PauseTokenSource pause,
        ProgressReporter reporter,
        CancellationToken cancellationToken)
    {
        Exception? lastError = null;
        for (var attempt = 1; attempt <= options.RetryCount; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await pause.WaitWhilePausedAsync(cancellationToken).ConfigureAwait(false);

            long attemptBytes = 0;
            try
            {
                await DownloadSegmentOnceAsync(
                    segment,
                    handle,
                    pause,
                    bytes =>
                    {
                        attemptBytes += bytes;
                        reporter.AddBytes(bytes, segment.Piece.Index);
                    },
                    cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or OperationCanceledException)
            {
                // OperationCanceledException without the user's cancel is HttpClient's header timeout.
                lastError = ex;
                reporter.AdjustCompleted(-attemptBytes, segment.Piece.Index);
                if (attempt == options.RetryCount)
                {
                    break;
                }

                // 1, 2, 4 ... 30 s: ten attempts ride out about four minutes of CDN or network trouble.
                var delay = TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, attempt - 1)));
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
        }

        throw new IOException(
            $"Failed to download piece {segment.Piece.Index + 1}, range " +
            $"{segment.SourceStart}-{segment.SourceEnd} after {options.RetryCount} attempts.",
            lastError);
    }

    private async Task DownloadSegmentOnceAsync(
        DownloadSegment segment,
        SafeFileHandle handle,
        PauseTokenSource pause,
        Action<int> onBytes,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, segment.Piece.Url);
        request.Headers.AcceptEncoding.Clear();
        request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));
        var expectPartialContent = segment.Piece.SupportsRanges && !segment.IsWholePiece;

        if (segment.Piece.SupportsRanges)
        {
            request.Headers.Range = new RangeHeaderValue(segment.SourceStart, segment.SourceEnd);
        }
        else if (!segment.IsWholePiece)
        {
            throw new InvalidDataException("A non-range server cannot download a split segment.");
        }

        using var response = await _http.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        await HttpResponseErrors.EnsureSuccessAsync(response, request, cancellationToken)
            .ConfigureAwait(false);

        if (expectPartialContent)
        {
            var contentRange = response.Content.Headers.ContentRange;
            var validRange = contentRange is not null &&
                             contentRange.From == segment.SourceStart &&
                             contentRange.To == segment.SourceEnd &&
                             (contentRange.Length is null || contentRange.Length == segment.Piece.Length);
            if (response.StatusCode != HttpStatusCode.PartialContent || !validRange)
            {
                throw new InvalidDataException(
                    $"The server returned an invalid HTTP Content-Range for {segment.Piece.Url.Host}.");
            }
        }

        if (response.Content.Headers.ContentLength is long contentLength && contentLength != segment.Length)
        {
            if (!(segment.IsWholePiece && !segment.Piece.SupportsRanges && contentLength == segment.Piece.Length))
            {
                throw new InvalidDataException(
                    $"Unexpected response length {contentLength}; expected {segment.Length}.");
            }
        }

        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var buffer = ArrayPool<byte>.Shared.Rent(1024 * 1024);
        try
        {
            long written = 0;
            var ended = false;
            while (written < segment.Length && !ended)
            {
                await pause.WaitWhilePausedAsync(cancellationToken).ConfigureAwait(false);
                // A socket read returns 16-64 KB; writing each one made thousands of small writes a
                // second, which network shares handle badly. Fill up to 1 MiB, then write once.
                var requested = (int)Math.Min(buffer.Length, segment.Length - written);
                var filled = 0;
                while (filled < requested)
                {
                    int read;
                    using (var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                    {
                        stall.CancelAfter(ReadStallTimeout);
                        try
                        {
                            read = await input.ReadAsync(buffer.AsMemory(filled, requested - filled), stall.Token)
                                .ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                        {
                            throw new IOException($"No data from {segment.Piece.Url.Host} for {ReadStallTimeout.TotalSeconds:0} s.");
                        }
                    }

                    if (read == 0)
                    {
                        ended = true;
                        break;
                    }

                    filled += read;
                }

                if (filled == 0)
                {
                    break;
                }

                await RandomAccess.WriteAsync(
                    handle,
                    buffer.AsMemory(0, filled),
                    segment.DestinationOffset + written,
                    cancellationToken).ConfigureAwait(false);
                written += filled;
                onBytes(filled);
            }

            if (written != segment.Length)
            {
                throw new EndOfStreamException(
                    $"Segment ended after {written} bytes; expected {segment.Length}.");
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Checks up to <paramref name="parallel"/> parts at once; returns the ones whose hash did not match.</summary>
    private static async Task<List<PackagePiece>> VerifyPiecesAsync(
        IEnumerable<PackagePiece> pieces,
        SafeFileHandle handle,
        ProgressReporter reporter,
        PauseTokenSource pause,
        int parallel,
        CancellationToken cancellationToken)
    {
        var failed = new ConcurrentBag<PackagePiece>();
        var options = new ParallelOptions { MaxDegreeOfParallelism = parallel, CancellationToken = cancellationToken };
        await Parallel.ForEachAsync(pieces, options, async (piece, token) =>
        {
            await pause.WaitWhilePausedAsync(token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(piece.HashHex) || piece.HashAlgorithm is null)
            {
                reporter.EndCheck(piece.Index, PieceCheck.NoHash);
                return;
            }

            reporter.BeginCheck(piece.Index);
            if (await VerifyPieceAsync(handle, piece, pause, bytes => reporter.AddChecked(bytes, piece.Index), token)
                    .ConfigureAwait(false))
            {
                reporter.EndCheck(piece.Index, PieceCheck.Verified);
            }
            else
            {
                reporter.EndCheck(piece.Index, PieceCheck.Failed);
                failed.Add(piece);
            }
        }).ConfigureAwait(false);
        return failed.OrderBy(piece => piece.Index).ToList();
    }

    private static async Task<bool> VerifyPieceAsync(
        SafeFileHandle handle,
        PackagePiece piece,
        PauseTokenSource pause,
        Action<int> onBytes,
        CancellationToken cancellationToken)
    {
        if (piece.HashAlgorithm is null || string.IsNullOrWhiteSpace(piece.HashHex))
        {
            return true;
        }

        using var hash = IncrementalHash.CreateHash(piece.HashAlgorithm.Value);
        var buffer = ArrayPool<byte>.Shared.Rent(1024 * 1024);
        try
        {
            long readTotal = 0;
            while (readTotal < piece.Length)
            {
                await pause.WaitWhilePausedAsync(cancellationToken).ConfigureAwait(false);
                var requested = (int)Math.Min(buffer.Length, piece.Length - readTotal);
                var read = await RandomAccess.ReadAsync(
                    handle,
                    buffer.AsMemory(0, requested),
                    piece.Offset + readTotal,
                    cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    return false;
                }

                hash.AppendData(buffer, 0, read);
                readTotal += read;
                onBytes(read);
            }

            var actual = Convert.ToHexString(hash.GetHashAndReset());
            return actual.Equals(piece.HashHex, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>The byte ranges still to download, cut into segments of the size asked for at each take.</summary>
    private sealed class SegmentQueue
    {
        private readonly object _gate = new();
        private readonly List<Gap> _gaps = new();
        private readonly Dictionary<int, int> _inFlight = new();
        private int _next;

        private sealed class Gap(PackagePiece piece, long start, long end)
        {
            public PackagePiece Piece { get; } = piece;
            public long Start { get; set; } = start;
            public long End { get; } = end;
        }

        public static SegmentQueue ForPieces(IEnumerable<PackagePiece> pieces, DownloadStateStore state)
        {
            var queue = new SegmentQueue();
            foreach (var piece in pieces)
            {
                // Completed ranges come from segment keys, whatever segment size wrote them.
                var position = 0L;
                foreach (var (start, length) in state.CompletedRanges(piece.Index).OrderBy(range => range.Start))
                {
                    var rangeStart = Math.Clamp(start, 0, piece.Length);
                    var rangeEnd = Math.Clamp(start + length, 0, piece.Length);
                    if (rangeStart > position)
                    {
                        queue.AddGap(piece, position, rangeStart);
                    }

                    position = Math.Max(position, rangeEnd);
                }

                if (position < piece.Length)
                {
                    queue.AddGap(piece, position, piece.Length);
                }
            }

            return queue;
        }

        private void AddGap(PackagePiece piece, long start, long end)
        {
            // A server without ranges can only send the whole piece (a partial key cannot exist for it).
            _gaps.Add(piece.SupportsRanges ? new Gap(piece, start, end) : new Gap(piece, 0, piece.Length));
        }

        public long RemainingBytes(int pieceIndex)
        {
            lock (_gate)
            {
                return _gaps.Where(gap => gap.Piece.Index == pieceIndex).Sum(gap => gap.End - gap.Start);
            }
        }

        // Takes the next segment from one of the first parallelPieces pieces with work left: the one
        // with the fewest segments in flight, if it has fewer than perPiece. So each part file gets
        // up to perPiece connections, and that many files download at once.
        public bool TryTake(long segmentSize, int parallelPieces, int perPiece, out DownloadSegment segment)
        {
            lock (_gate)
            {
                while (_next < _gaps.Count && _gaps[_next].Start >= _gaps[_next].End)
                {
                    _next++;
                }

                if (_next == _gaps.Count)
                {
                    segment = null!;
                    return false;
                }

                var open = new List<Gap>(); // the first open gap of each of the first pieces with work left
                for (var i = _next; i < _gaps.Count && open.Count < parallelPieces; i++)
                {
                    var candidate = _gaps[i];
                    if (candidate.Start < candidate.End && open.All(other => other.Piece.Index != candidate.Piece.Index))
                    {
                        open.Add(candidate);
                    }
                }

                var gap = open.MinBy(InFlight)!;
                if (InFlight(gap) >= perPiece)
                {
                    segment = null!;
                    return false;
                }

                _inFlight[gap.Piece.Index] = InFlight(gap) + 1;
                var length = gap.Piece.SupportsRanges ? Math.Min(segmentSize, gap.End - gap.Start) : gap.End - gap.Start;
                segment = new DownloadSegment(gap.Piece, gap.Start, length);
                gap.Start += length;
                return true;
            }
        }

        private int InFlight(Gap gap) => _inFlight.GetValueOrDefault(gap.Piece.Index);

        public void Release(DownloadSegment segment)
        {
            lock (_gate)
            {
                _inFlight[segment.Piece.Index] = Math.Max(0, _inFlight.GetValueOrDefault(segment.Piece.Index) - 1);
            }
        }
    }

    private static void ValidateOptions(DownloadOptions options)
    {
        if (options.MaxConnections is < 1 or > 64)
        {
            throw new ArgumentOutOfRangeException(nameof(options.MaxConnections), "Connections must be between 1 and 64.");
        }

        if (options.SegmentSizeBytes < 1024 * 1024)
        {
            throw new ArgumentOutOfRangeException(nameof(options.SegmentSizeBytes), "Segment size must be at least 1 MiB.");
        }

        if (options.RetryCount is < 1 or > 10)
        {
            throw new ArgumentOutOfRangeException(nameof(options.RetryCount), "Retry count must be between 1 and 10.");
        }
    }

    private sealed class ProgressReporter
    {
        private readonly IProgress<DownloadProgress>? _progress;
        private readonly IReadOnlyList<PackagePiece> _pieces;
        private readonly string[] _pieceNames;
        private readonly long[] _pieceCompleted;
        private readonly int[] _pieceActive;
        private readonly int[] _pieceCheck;
        private readonly long[] _pieceChecked;
        private DownloadStage _rateStage;
        private readonly long _total;
        private readonly Stopwatch _stopwatch;
        private long _completed;
        private int _activeSegments;
        private long _lastReportTimestamp;
        private readonly Queue<(long Timestamp, long Completed)> _rateSamples = new();

        // Piece.Index is the piece's position in the manifest (ManifestClient numbers them 0..n-1).
        public ProgressReporter(
            IProgress<DownloadProgress>? progress,
            IReadOnlyList<PackagePiece> pieces,
            Stopwatch stopwatch,
            long[] pieceCompleted)
        {
            _progress = progress;
            _pieces = pieces;
            _pieceNames = pieces.Select(piece => Path.GetFileName(piece.Url.AbsolutePath)).ToArray();
            _pieceCompleted = pieceCompleted;
            _pieceActive = new int[pieces.Count];
            _pieceCheck = new int[pieces.Count];
            _pieceChecked = new long[pieces.Count];
            _total = pieces.Sum(piece => piece.Length);
            _stopwatch = stopwatch;
            _completed = pieceCompleted.Sum();
        }

        public void AddBytes(int bytes, int pieceIndex)
        {
            AdjustCompleted(bytes, pieceIndex);
            Report(DownloadStage.Downloading, _pieceNames[pieceIndex], force: false);
        }

        public void AdjustCompleted(long bytes, int pieceIndex)
        {
            Interlocked.Add(ref _pieceCompleted[pieceIndex], bytes);
            Interlocked.Add(ref _completed, bytes);
        }

        public void SetAllCompleted()
        {
            for (var i = 0; i < _pieces.Count; i++)
            {
                Interlocked.Exchange(ref _pieceCompleted[i], _pieces[i].Length);
            }

            Interlocked.Exchange(ref _completed, _total);
        }

        public void BeginCheck(int pieceIndex)
        {
            Interlocked.Exchange(ref _pieceChecked[pieceIndex], 0);
            Volatile.Write(ref _pieceCheck[pieceIndex], (int)PieceCheck.Verifying);
            Report(DownloadStage.Verifying, $"Verifying {_pieceNames[pieceIndex]}", force: true);
        }

        public void AddChecked(int bytes, int pieceIndex)
        {
            Interlocked.Add(ref _pieceChecked[pieceIndex], bytes);
            Report(DownloadStage.Verifying, $"Verifying {_pieceNames[pieceIndex]}", force: false);
        }

        public void EndCheck(int pieceIndex, PieceCheck result)
        {
            // A part without a hash counts as checked, so the check's progress still reaches 100 %.
            Interlocked.Exchange(ref _pieceChecked[pieceIndex], result is PieceCheck.Failed ? 0 : _pieces[pieceIndex].Length);
            Volatile.Write(ref _pieceCheck[pieceIndex], (int)result);
            Report(DownloadStage.Verifying, result is PieceCheck.Failed
                ? $"Hash mismatch in {_pieceNames[pieceIndex]}: downloading it again"
                : $"Verified {_pieceNames[pieceIndex]}", force: true);
        }

        public void SegmentStarted(int pieceIndex)
        {
            Interlocked.Increment(ref _pieceActive[pieceIndex]);
            Interlocked.Increment(ref _activeSegments);
            Report(DownloadStage.Downloading, _pieceNames[pieceIndex], force: true);
        }

        public void SegmentFinished(int pieceIndex)
        {
            Interlocked.Decrement(ref _pieceActive[pieceIndex]);
            Interlocked.Decrement(ref _activeSegments);
        }

        private PieceProgress[] SnapshotPieces()
        {
            var snapshot = new PieceProgress[_pieces.Count];
            for (var i = 0; i < snapshot.Length; i++)
            {
                snapshot[i] = new PieceProgress(
                    i,
                    _pieceNames[i],
                    _pieces[i].Length,
                    Math.Max(0, Interlocked.Read(ref _pieceCompleted[i])),
                    Math.Max(0, Volatile.Read(ref _pieceActive[i])),
                    (PieceCheck)Volatile.Read(ref _pieceCheck[i]),
                    Interlocked.Read(ref _pieceChecked[i]));
            }

            return snapshot;
        }

        public void Report(DownloadStage stage, string? currentItem, bool force)
        {
            if (_progress is null)
            {
                return;
            }

            var now = Stopwatch.GetTimestamp();
            var previous = Interlocked.Read(ref _lastReportTimestamp);
            if (!force && previous != 0 && Stopwatch.GetElapsedTime(previous, now) < TimeSpan.FromMilliseconds(250))
            {
                return;
            }

            Interlocked.Exchange(ref _lastReportTimestamp, now);
            // While verifying, progress, speed and time left are those of the hash check.
            var completed = stage == DownloadStage.Verifying
                ? _pieceChecked.Sum()
                : Math.Max(0, Interlocked.Read(ref _completed));
            double rate;
            lock (_rateSamples)
            {
                if (stage != _rateStage)
                {
                    _rateSamples.Clear();
                    _rateStage = stage;
                }

                _rateSamples.Enqueue((now, completed));
                while (_rateSamples.Count > 2 && Stopwatch.GetElapsedTime(_rateSamples.Peek().Timestamp, now) > TimeSpan.FromSeconds(5))
                {
                    _rateSamples.Dequeue();
                }

                var (oldTimestamp, oldCompleted) = _rateSamples.Peek();
                var seconds = Stopwatch.GetElapsedTime(oldTimestamp, now).TotalSeconds;
                rate = seconds < 0.5 ? 0 : Math.Max(0, completed - oldCompleted) / seconds;
            }

            _progress.Report(new DownloadProgress(
                stage,
                completed,
                _total,
                rate,
                Math.Max(0, Volatile.Read(ref _activeSegments)),
                currentItem,
                SnapshotPieces()));
        }
    }
}
