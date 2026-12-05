using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using FetchPkg.App.ViewModels;

namespace FetchPkg.App.Controls;

/// <summary>Every manifest part as a tile: green when done, blue filling while downloading, grey waiting.</summary>
public sealed class PartMapView : Control
{
    private const double TileW = 64, TileH = 42, Gap = 6, Pad = 16;
    private IReadOnlyList<PieceRowViewModel> _pieces = Array.Empty<PieceRowViewModel>();
    private int _columns = 1;
    private int _hover = -1;

    public PartMapView()
    {
        ClipToBounds = true;
    }

    public void SetPieces(IReadOnlyList<PieceRowViewModel> pieces)
    {
        _pieces = pieces;
        InvalidateMeasure();
        InvalidateVisual();
    }

    /// <summary>Repaint after the piece values changed in place (same list instance).</summary>
    public void Refresh() => InvalidateVisual();

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsInfinity(availableSize.Width) ? 600 : availableSize.Width;
        _columns = Math.Max(1, (int)((width - 2 * Pad + Gap) / (TileW + Gap)));
        var rows = (_pieces.Count + _columns - 1) / Math.Max(1, _columns);
        var height = 2 * Pad + rows * (TileH + Gap);
        return new Size(width, Math.Max(height, 0));
    }

    private Rect TileRect(int index)
    {
        var col = index % _columns;
        var row = index / _columns;
        return new Rect(Pad + col * (TileW + Gap), Pad + row * (TileH + Gap), TileW, TileH);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var at = e.GetPosition(this);
        var found = -1;
        for (var i = 0; i < _pieces.Count; i++)
        {
            if (TileRect(i).Contains(at)) { found = i; break; }
        }

        if (found == _hover)
        {
            return;
        }

        _hover = found;
        if (found < 0)
        {
            ToolTip.SetTip(this, null);
            return;
        }

        var piece = _pieces[found];
        var tip = $"Part {piece.Number}: {piece.Name}\n" +
                  $"{PieceRowViewModel.FormatSize(piece.Completed)} of {piece.SizeText} ({piece.Percent:0.0}%)" +
                  (piece.ActiveSegments > 0 ? $"\n{piece.ActiveSegments} connection(s)" : string.Empty) +
                  piece.State switch
                  {
                      PieceState.Verifying => $"\nVerifying hash: {piece.CheckPercent:0}%",
                      PieceState.Verified => "\nHash verified",
                      PieceState.Failed => "\nHash mismatch: downloading again",
                      PieceState.NoHash => "\nNo hash in the manifest",
                      _ => string.Empty
                  };
        ToolTip.SetTip(this, tip);
    }

    public override void Render(DrawingContext context)
    {
        var p = AppTheme.Current;
        for (var i = 0; i < _pieces.Count; i++)
        {
            var piece = _pieces[i];
            var r = TileRect(i);
            const double radius = 7;
            var baseColor = piece.State == PieceState.Failed ? p.Danger : piece.IsDone ? p.Done : p.WaitTile;
            context.DrawRectangle(new SolidColorBrush(baseColor), null, new RoundedRect(r, radius));

            var partial = piece.State == PieceState.Verifying ? piece.CheckPercent
                : piece.IsDone ? 0 : piece.Percent;
            Color fore;
            if (!piece.IsDone && partial > 0)
            {
                using (context.PushClip(new RoundedRect(r, radius)))
                {
                    var fillWidth = r.Width * partial / 100.0;
                    context.FillRectangle(new SolidColorBrush(p.Accent), new Rect(r.X, r.Y, fillWidth, r.Height));
                }

                fore = partial > 50 ? p.OnAccent : p.Text;
            }
            else
            {
                fore = piece.State == PieceState.Failed ? Colors.White
                    : piece.IsDone ? Color.FromRgb(6, 40, 31) : p.Muted;
            }

            if (piece.IsActive)
            {
                var pen = new Pen(new SolidColorBrush(p.Accent), 2);
                context.DrawRectangle(null, pen, new RoundedRect(r.Deflate(1), radius));
            }

            var text = new FormattedText(
                piece.Number.ToString(), CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.Bold), 12, new SolidColorBrush(fore));
            context.DrawText(text, new Point(
                r.X + (r.Width - text.Width) / 2,
                r.Y + (r.Height - text.Height) / 2));
        }
    }
}
