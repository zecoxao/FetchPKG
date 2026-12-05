using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using FetchPkg.App.Models;

namespace FetchPkg.App.Views;

public partial class LinkPickerWindow : Window
{
    public LinkPickerWindow() => InitializeComponent();

    public LinkPickerWindow(IReadOnlyList<BrowserLink> links, string title = "Select update or additional content")
        : this()
    {
        Title = title;
        TitleText.Text = title;
        Grid.ItemsSource = links.ToList();
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

    private void OnAdd(object? sender, RoutedEventArgs e) => AddSelected();

    private void OnRowDoubleTapped(object? sender, Avalonia.Input.TappedEventArgs e) => AddSelected();

    private void AddSelected()
    {
        var selected = Grid.SelectedItems?.OfType<BrowserLink>()
            .GroupBy(link => link.Url, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList() ?? new List<BrowserLink>();
        Close(selected.Count > 0 ? (IReadOnlyList<BrowserLink>)selected : null);
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(null);
}
