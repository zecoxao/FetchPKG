using System.Security.Cryptography;

namespace FetchPkg.Core;

public sealed record PackageManifest(
    Uri Source,
    long OriginalFileSize,
    IReadOnlyList<PackagePiece> Pieces);

public sealed record PackagePiece(
    int Index,
    Uri Url,
    long Offset,
    long Length,
    string? HashHex,
    HashAlgorithmName? HashAlgorithm,
    bool SupportsRanges);

public sealed record DownloadOptions
{
    public int MaxConnections { get; init; } = 8;
    public long SegmentSizeBytes { get; init; } = 16L * 1024 * 1024;
    public int RetryCount { get; init; } = 10;
    public bool UseSparseFile { get; init; } = true;
    public bool Resume { get; init; } = true;
    public bool VerifyPieceHashes { get; init; } = true;
    public bool IgnoreSslErrors { get; init; }
    public string? ProxyUrl { get; init; }
    // Covers the response headers only (downloads read with ResponseHeadersRead); body stalls have their own limit.
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromMinutes(1);
    public int ParallelPieces { get; init; } = 1;

    /// <summary>When set, connections and segment size are read from it while the download runs.</summary>
    public DownloadTuning? Tuning { get; init; }
}

/// <summary>Connections and segment size that can be changed while downloads run.</summary>
public sealed class DownloadTuning
{
    private int _maxConnections;
    private long _segmentSizeBytes;
    private int _parallelPieces = 1;
    private volatile bool _verifyPieceHashes = true;

    public DownloadTuning(int maxConnections, long segmentSizeBytes)
    {
        MaxConnections = maxConnections;
        SegmentSizeBytes = segmentSizeBytes;
    }

    public int MaxConnections
    {
        get => Volatile.Read(ref _maxConnections);
        set => Volatile.Write(ref _maxConnections, Math.Clamp(value, 1, 64));
    }

    /// <summary>Whether the part hashes are checked when the download's bytes are all in.</summary>
    public bool VerifyPieceHashes
    {
        get => _verifyPieceHashes;
        set => _verifyPieceHashes = value;
    }

    /// <summary>How many part files of one download get connections at the same time.</summary>
    public int ParallelPieces
    {
        get => Volatile.Read(ref _parallelPieces);
        set => Volatile.Write(ref _parallelPieces, Math.Clamp(value, 1, 64));
    }

    public long SegmentSizeBytes
    {
        get => Interlocked.Read(ref _segmentSizeBytes);
        set => Interlocked.Exchange(ref _segmentSizeBytes, Math.Max(1024 * 1024, value));
    }
}

public enum DownloadStage
{
    Preparing,
    Downloading,
    Verifying,
    Completed
}

public sealed record DownloadProgress(
    DownloadStage Stage,
    long BytesCompleted,
    long TotalBytes,
    double BytesPerSecond,
    int ActiveSegments,
    string? CurrentItem,
    IReadOnlyList<PieceProgress>? Pieces = null)
{
    public double Percent => TotalBytes <= 0 ? 0 : Math.Clamp(100.0 * BytesCompleted / TotalBytes, 0, 100);

    public TimeSpan? EstimatedRemaining =>
        BytesPerSecond <= 0 || TotalBytes <= BytesCompleted
            ? null
            : TimeSpan.FromSeconds((TotalBytes - BytesCompleted) / BytesPerSecond);
}

public sealed record PieceProgress(
    int Index,
    string Name,
    long Length,
    long Completed,
    int ActiveSegments,
    PieceCheck Check = PieceCheck.None,
    long CheckedBytes = 0)
{
    public double Percent => Length <= 0 ? 0 : Math.Clamp(100.0 * Completed / Length, 0, 100);
    public double CheckPercent => Length <= 0 ? 0 : Math.Clamp(100.0 * CheckedBytes / Length, 0, 100);
}

/// <summary>Where a part is in the hash check that follows the download.</summary>
public enum PieceCheck
{
    None,
    Verifying,
    Verified,
    Failed,
    NoHash
}

public sealed record DownloadResult(
    string OutputPath,
    long LogicalSize,
    int PieceCount,
    TimeSpan Elapsed,
    bool SparseFileEnabled,
    bool Resumed);
