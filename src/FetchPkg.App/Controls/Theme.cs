using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;

namespace FetchPkg.App.Controls;

/// <summary>
/// The colour palette, in the same two variants as the Windows build. Custom-drawn controls
/// (the progress bars and the part map) read <see cref="Current"/> at render time so they follow
/// the active light/dark theme without per-brush bindings.
/// </summary>
public sealed record Palette(
    Color Back, Color Pane, Color Surface, Color Border, Color Divider, Color Text, Color Muted,
    Color Accent, Color OnAccent, Color Selected, Color SelectedText, Color Hover, Color Done,
    Color DoneText, Color Track, Color WaitTile, Color RowAlt, Color ActiveRow, Color Danger);

public static class AppTheme
{
    public static readonly Palette Light = new(
        Back: C("#FFFFFF"), Pane: C("#FAFAFB"), Surface: C("#FFFFFF"), Border: C("#DDE1E6"),
        Divider: C("#ECEEF1"), Text: C("#1F2329"), Muted: C("#4B5563"), Accent: C("#1D5FD1"),
        OnAccent: Colors.White, Selected: C("#E8F0FE"), SelectedText: C("#123E8C"), Hover: C("#F0F2F5"),
        Done: C("#2FBF71"), DoneText: C("#17663D"), Track: C("#EDEFF2"), WaitTile: C("#D7DBE0"),
        RowAlt: C("#FBFBFC"), ActiveRow: C("#F3F7FE"), Danger: C("#B42318"));

    public static readonly Palette Dark = new(
        Back: C("#0F1319"), Pane: C("#12171E"), Surface: C("#171D26"), Border: C("#2A3441"),
        Divider: C("#1E2530"), Text: C("#E6EAF0"), Muted: C("#9AA4B2"), Accent: C("#4C9BFF"),
        OnAccent: C("#0B0E13"), Selected: C("#16263D"), SelectedText: C("#CFE2FF"), Hover: C("#1B222C"),
        Done: C("#34C38F"), DoneText: C("#7EE2B0"), Track: C("#232C39"), WaitTile: C("#2A3340"),
        RowAlt: C("#131920"), ActiveRow: C("#152033"), Danger: C("#FF9B9B"));

    public static bool IsDark =>
        Application.Current?.ActualThemeVariant == ThemeVariant.Dark;

    public static Palette Current => IsDark ? Dark : Light;

    private static Color C(string hex) => Color.Parse(hex);
}
