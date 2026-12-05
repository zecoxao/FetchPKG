using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace FetchPkg.App.Views;

/// <summary>A tiny modal dialog for information and yes/no confirmation, since Avalonia has no built-in one.</summary>
internal static class MessageBox
{
    public static Task ShowAsync(Window owner, string title, string message) =>
        Build(owner, title, message, confirm: false);

    public static async Task<bool> ConfirmAsync(Window owner, string title, string message) =>
        await Build(owner, title, message, confirm: true) is true;

    private static async Task<bool?> Build(Window owner, string title, string message, bool confirm)
    {
        var result = false;
        var dialog = new Window
        {
            Title = title,
            SizeToContent = SizeToContent.WidthAndHeight,
            MinWidth = 360,
            MaxWidth = 560,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            ShowInTaskbar = false
        };

        var ok = new Button
        {
            Content = confirm ? "Yes" : "OK",
            IsDefault = true,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        ok.Classes.Add("accent");
        ok.Click += (_, _) => { result = true; dialog.Close(); };

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right
        };

        if (confirm)
        {
            var no = new Button { Content = "No", IsCancel = true };
            no.Click += (_, _) => { result = false; dialog.Close(); };
            buttons.Children.Add(no);
        }

        buttons.Children.Add(ok);

        dialog.Content = new StackPanel
        {
            Margin = new Avalonia.Thickness(20),
            Spacing = 16,
            Children =
            {
                new TextBlock
                {
                    Text = message,
                    TextWrapping = TextWrapping.Wrap,
                    MaxWidth = 500
                },
                buttons
            }
        };

        await dialog.ShowDialog(owner);
        return confirm ? result : null;
    }
}
