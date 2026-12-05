using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace FetchPkg.App.Controls;

/// <summary>A pill-shaped progress bar with two fills: a finished (green) part and an in-flight (blue) part.</summary>
public sealed class SplitProgressBar : Control
{
    public static readonly StyledProperty<double> DoneProperty =
        AvaloniaProperty.Register<SplitProgressBar, double>(nameof(Done));

    public static readonly StyledProperty<double> ActiveProperty =
        AvaloniaProperty.Register<SplitProgressBar, double>(nameof(Active));

    static SplitProgressBar()
    {
        AffectsRender<SplitProgressBar>(DoneProperty, ActiveProperty);
    }

    /// <summary>Percent 0–100 drawn as the finished (green) part.</summary>
    public double Done
    {
        get => GetValue(DoneProperty);
        set => SetValue(DoneProperty, value);
    }

    /// <summary>Percent 0–100 drawn, after the finished part, as the in-flight (blue) part.</summary>
    public double Active
    {
        get => GetValue(ActiveProperty);
        set => SetValue(ActiveProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        var p = AppTheme.Current;
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w <= 0 || h <= 0)
        {
            return;
        }

        var radius = h / 2;
        var track = new RoundedRect(new Rect(0, 0, w, h), radius);
        context.DrawRectangle(new SolidColorBrush(p.Track), null, track);

        var done = Clamp(Done);
        var active = Clamp(Active);
        var doneWidth = w * done / 100.0;
        var activeWidth = w * active / 100.0;

        using (context.PushClip(new RoundedRect(new Rect(0, 0, w, h), radius)))
        {
            if (doneWidth > 0)
            {
                context.FillRectangle(new SolidColorBrush(p.Done), new Rect(0, 0, doneWidth, h));
            }

            if (activeWidth > 0)
            {
                context.FillRectangle(new SolidColorBrush(p.Accent), new Rect(doneWidth, 0, activeWidth, h));
            }
        }
    }

    private static double Clamp(double value) => value < 0 ? 0 : value > 100 ? 100 : value;
}
