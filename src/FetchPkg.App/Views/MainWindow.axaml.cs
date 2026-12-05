using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FetchPkg.App.Controls;
using FetchPkg.App.ViewModels;
using FetchPkg.Core;

namespace FetchPkg.App.Views;

public partial class MainWindow : Window
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private int _mapCount = -1;
    private object? _mapJob;
    private bool _allowClose;
    private bool _shutdownInProgress;

    public MainWindow()
    {
        InitializeComponent();

        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);

        _timer.Tick += (_, _) => OnTick();
        Opened += (_, _) => _timer.Start();
        Closing += OnClosing;
        ActualThemeVariantChanged += (_, _) => InvalidateCustomControls();
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

    private MainWindowViewModel Vm => (MainWindowViewModel)DataContext!;

    private void OnTick()
    {
        if (DataContext is not MainWindowViewModel vm)
        {
            return;
        }

        vm.Tick();

        var pieces = vm.SelectedPieces;
        if (!ReferenceEquals(_mapJob, vm.SelectedJob) || pieces.Count != _mapCount)
        {
            _mapJob = vm.SelectedJob;
            _mapCount = pieces.Count;
            PartMap.SetPieces(pieces.ToList());
        }
        else
        {
            PartMap.Refresh();
        }
    }

    private void InvalidateCustomControls()
    {
        foreach (var control in this.GetVisualDescendants().OfType<Avalonia.Controls.Control>())
        {
            if (control is SplitProgressBar or PartMapView)
            {
                control.InvalidateVisual();
            }
        }
    }

    // --- Selection helpers -------------------------------------------------

    private List<DownloadJobViewModel> SelectedJobs() =>
        JobList.SelectedItems?.OfType<DownloadJobViewModel>().ToList() ?? new List<DownloadJobViewModel>();

    private void OnJobSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        // Disabled header rows cannot be selected, so nothing extra is needed here;
        // the view model tracks the primary selection through SelectedListItem.
    }

    // --- Adding ------------------------------------------------------------

    private async void OnUrlKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await AddFromInputAsync();
        }
    }

    private async void OnAdd(object? sender, RoutedEventArgs e) => await AddFromInputAsync();

    private async Task AddFromInputAsync()
    {
        var text = Vm.UrlText?.Trim() ?? string.Empty;
        if (text.Length == 0)
        {
            return;
        }

        if (!Vm.TryParseInput(text, out var uri))
        {
            Vm.StatusText = "Enter a valid HTTP/HTTPS package manifest or PKG URL.";
            return;
        }

        Vm.UrlText = string.Empty;
        if (TitlePatch.IsVersionXml(uri))
        {
            await AddFromVersionXmlAsync(uri);
            return;
        }

        Vm.AddSource(uri);
    }

    private async Task AddFromVersionXmlAsync(Uri xmlUri)
    {
        Vm.StatusText = "Reading the version list…";
        IReadOnlyList<Models.BrowserLink> links;
        try
        {
            links = await Vm.FetchVersionLinksAsync(xmlUri, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Vm.StatusText = "Could not read the version list.";
            await MessageBox.ShowAsync(this, "Version XML", ex.Message);
            return;
        }

        var picker = new LinkPickerWindow(links, "Select the game version and add-ons");
        var selected = await picker.ShowDialog<IReadOnlyList<Models.BrowserLink>?>(this);
        if (selected is null || selected.Count == 0)
        {
            Vm.StatusText = "Nothing added.";
            return;
        }

        foreach (var link in selected)
        {
            Vm.AddSource(new Uri(link.Url));
        }

        Vm.RememberUrl(xmlUri.AbsoluteUri);
    }

    // --- Output folder -----------------------------------------------------

    private async void OnBrowseOutput(object? sender, RoutedEventArgs e)
    {
        var start = Directory.Exists(Vm.OutputDirectory)
            ? await StorageProvider.TryGetFolderFromPathAsync(Vm.OutputDirectory)
            : null;
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Select the folder for downloaded PKG files",
            AllowMultiple = false,
            SuggestedStartLocation = start
        });

        if (folders.Count > 0)
        {
            var path = folders[0].TryGetLocalPath();
            if (!string.IsNullOrEmpty(path))
            {
                Vm.SetOutputDirectory(path);
            }
        }
    }

    // --- PROSPEROPatches ---------------------------------------------------

    private void OnOpenProspero(object? sender, RoutedEventArgs e)
    {
        var browser = new ProsperoBrowserWindow(Vm.Settings.IgnoreSslErrors);
        browser.PackageLinksSelected += links =>
        {
            foreach (var uri in links)
            {
                Vm.AddSource(uri);
            }
        };
        browser.Show(this);
    }

    // --- Command buttons ---------------------------------------------------

    private void OnStart(object? sender, RoutedEventArgs e) => Vm.Start(SelectedJobs());
    private void OnPause(object? sender, RoutedEventArgs e) => Vm.Pause(SelectedJobs());
    private void OnResume(object? sender, RoutedEventArgs e) => Vm.Resume(SelectedJobs());
    private void OnCancel(object? sender, RoutedEventArgs e) => Vm.Cancel(SelectedJobs());
    private void OnRemove(object? sender, RoutedEventArgs e) => Vm.Remove(SelectedJobs());
    private void OnClearCompleted(object? sender, RoutedEventArgs e) => Vm.ClearCompleted();

    private void OnSelectAll(object? sender, RoutedEventArgs e)
    {
        JobList.SelectedItems?.Clear();
        foreach (var job in Vm.Jobs)
        {
            JobList.SelectedItems?.Add(job);
        }
    }

    private void OnViewList(object? sender, RoutedEventArgs e) => Vm.IsPartMapView = false;
    private void OnViewMap(object? sender, RoutedEventArgs e) => Vm.IsPartMapView = true;

    private void OnThemeLight(object? sender, RoutedEventArgs e) { Vm.IsDark = false; InvalidateCustomControls(); }
    private void OnThemeDark(object? sender, RoutedEventArgs e) { Vm.IsDark = true; InvalidateCustomControls(); }

    private void OnMenuExit(object? sender, RoutedEventArgs e) => Close();
    private void OnMenuFocusUrl(object? sender, RoutedEventArgs e) => UrlInput.Focus();

    private void OnOpenSelectedFolder(object? sender, RoutedEventArgs e)
    {
        var job = SelectedJobs().FirstOrDefault() ?? Vm.SelectedJob;
        if (job is not null)
        {
            OpenContainingFolder(job.OutputPath);
        }
    }

    private void OnOpenOutputFolder(object? sender, RoutedEventArgs e) => OpenFolder(Vm.OutputDirectory);

    private void OnJobDoubleTapped(object? sender, TappedEventArgs e)
    {
        var job = SelectedJobs().FirstOrDefault() ?? Vm.SelectedJob;
        if (job is not null)
        {
            OpenContainingFolder(job.OutputPath);
        }
    }

    private void OnOpenProject(object? sender, RoutedEventArgs e) =>
        OpenUrl("https://github.com/drakmor/fetchpkg-gui");

    // --- History flyout ----------------------------------------------------

    private void OnHistoryPicked(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is ListBox { SelectedItem: string url })
        {
            Vm.UrlText = url;
            ((ListBox)sender).SelectedItem = null;
            Vm.StatusText = "Press Enter or Add download to add it.";
        }
    }

    private void OnClearHistory(object? sender, RoutedEventArgs e) => Vm.ClearHistory();

    // --- Drag & drop -------------------------------------------------------

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.Data.Contains(DataFormats.Text) || e.Data.Contains(DataFormats.Files)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        var text = e.Data.GetText();
        if (Uri.TryCreate(text?.Trim(), UriKind.Absolute, out var uri))
        {
            Vm.AddSource(uri);
            return;
        }

        foreach (var item in e.Data.GetFiles() ?? Enumerable.Empty<IStorageItem>())
        {
            var path = item.TryGetLocalPath();
            if (path is null || !path.EndsWith(".url", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var line = File.ReadLines(path).FirstOrDefault(l => l.StartsWith("URL=", StringComparison.OrdinalIgnoreCase));
            if (line is not null && Uri.TryCreate(line[4..], UriKind.Absolute, out var fileUri))
            {
                Vm.AddSource(fileUri);
            }
        }
    }

    // --- Closing -----------------------------------------------------------

    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_allowClose)
        {
            return;
        }

        var active = Vm.RunningJobs;
        if (active.Count == 0)
        {
            return;
        }

        e.Cancel = true;
        if (_shutdownInProgress)
        {
            return;
        }

        var confirm = await MessageBox.ConfirmAsync(this, "Active downloads",
            "Downloads are still active. Cancel them and close? Resume state will be preserved.");
        if (!confirm)
        {
            return;
        }

        _shutdownInProgress = true;
        Vm.StatusText = "Cancelling active downloads…";
        foreach (var job in active)
        {
            job.Cancel();
        }

        await Task.WhenAll(active.Select(job => job.Completion));
        _allowClose = true;
        Close();
    }

    // --- Cross-platform file-manager / browser helpers ---------------------

    private static void OpenContainingFolder(string filePath)
    {
        var full = Path.GetFullPath(filePath);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                if (File.Exists(full))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{full}\"") { UseShellExecute = true });
                    return;
                }
            }
            else if (OperatingSystem.IsMacOS())
            {
                if (File.Exists(full))
                {
                    Process.Start(new ProcessStartInfo("open", $"-R \"{full}\""));
                    return;
                }
            }
        }
        catch
        {
            // fall through to opening the directory
        }

        var folder = Directory.Exists(full) ? full : Path.GetDirectoryName(full);
        if (folder is not null && Directory.Exists(folder))
        {
            OpenFolder(folder);
        }
    }

    private static void OpenFolder(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            return;
        }

        try
        {
            if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
            }
            else if (OperatingSystem.IsMacOS())
            {
                Process.Start("open", $"\"{folder}\"");
            }
            else
            {
                Process.Start("xdg-open", folder);
            }
        }
        catch
        {
            // Opening a file manager is best-effort.
        }
    }

    private static void OpenUrl(string url)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            else if (OperatingSystem.IsMacOS())
            {
                Process.Start("open", url);
            }
            else
            {
                Process.Start("xdg-open", url);
            }
        }
        catch
        {
            // ignore
        }
    }
}
