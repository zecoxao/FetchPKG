using FetchPkg.Core;

namespace FetchPkg.App.ViewModels;

public enum PieceState { Waiting, Partial, Downloading, Done, Verifying, Verified, Failed, NoHash }

/// <summary>One manifest part, shown as a row in the part list and a tile in the part map.
/// Updated in place each refresh so the list keeps its selection and scroll position.</summary>
public sealed class PieceRowViewModel : ViewModelBase
{
    private long _completed;
    private int _activeSegments;
    private PieceCheck _check;
    private long _checkedBytes;
    private bool _inCheck;

    public PieceRowViewModel(PieceProgress piece)
    {
        Index = piece.Index;
        Name = piece.Name;
        Length = piece.Length;
        Update(piece, inCheck: false);
    }

    public int Index { get; }
    public string Name { get; }
    public long Length { get; }

    public int Number => Index + 1;
    public string SizeText => FormatSize(Length);

    public long Completed
    {
        get => _completed;
        private set { if (SetField(ref _completed, value)) Changed(); }
    }

    public int ActiveSegments
    {
        get => _activeSegments;
        private set { if (SetField(ref _activeSegments, value)) { OnPropertyChanged(nameof(ConnectionsText)); Changed(); } }
    }

    public PieceCheck Check
    {
        get => _check;
        private set { if (SetField(ref _check, value)) Changed(); }
    }

    public long CheckedBytes
    {
        get => _checkedBytes;
        private set { if (SetField(ref _checkedBytes, value)) Changed(); }
    }

    public void Update(PieceProgress piece, bool inCheck)
    {
        _inCheck = inCheck;
        Completed = piece.Completed;
        ActiveSegments = piece.ActiveSegments;
        CheckedBytes = piece.CheckedBytes;
        Check = piece.Check;
        Changed();
    }

    private void Changed()
    {
        OnPropertyChanged(nameof(Percent));
        OnPropertyChanged(nameof(CheckPercent));
        OnPropertyChanged(nameof(DownloadedText));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(State));
        OnPropertyChanged(nameof(BarDone));
        OnPropertyChanged(nameof(BarActive));
    }

    public double Percent => Length <= 0 ? 0 : System.Math.Clamp(100.0 * Completed / Length, 0, 100);
    public double CheckPercent => Length <= 0 ? 0 : System.Math.Clamp(100.0 * CheckedBytes / Length, 0, 100);
    public string DownloadedText => FormatSize(Completed);
    public string ConnectionsText => ActiveSegments > 0 ? ActiveSegments.ToString() : "—";

    public bool IsDone =>
        Check is PieceCheck.Verified or PieceCheck.NoHash ||
        (Check == PieceCheck.None && Completed >= Length);

    public bool IsActive =>
        Check == PieceCheck.Verifying || (ActiveSegments > 0 && !IsDone);

    public PieceState State => Check switch
    {
        PieceCheck.Verifying => PieceState.Verifying,
        PieceCheck.Verified => PieceState.Verified,
        PieceCheck.Failed => PieceState.Failed,
        PieceCheck.NoHash => PieceState.NoHash,
        _ when Completed >= Length => PieceState.Done,
        _ when ActiveSegments > 0 => PieceState.Downloading,
        _ when Completed > 0 => PieceState.Partial,
        _ => PieceState.Waiting
    };

    public string StatusText => State switch
    {
        PieceState.Verifying => "Verifying",
        PieceState.Verified => "Verified",
        PieceState.Failed => "Hash failed",
        PieceState.NoHash => "Done (no hash)",
        PieceState.Done => "Done",
        PieceState.Downloading => "Downloading",
        PieceState.Partial => "Partial",
        _ => "Waiting"
    };

    // Per-part bar: a finished part is all green; otherwise the download (or check) progress is blue.
    private double DisplayPercent => Check == PieceCheck.Verifying ? CheckPercent : Percent;
    public double BarDone => IsDone ? 100 : 0;
    public double BarActive => IsDone ? 0 : DisplayPercent;

    public static string FormatSize(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.00} GiB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.0} MiB",
        _ => $"{bytes / 1024.0:0} KiB"
    };
}
