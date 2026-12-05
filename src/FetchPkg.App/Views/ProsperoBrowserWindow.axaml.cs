using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using FetchPkg.App.Models;
using FetchPkg.Core;
using WebViewCore.Enums;
using WebViewCore.Events;

namespace FetchPkg.App.Views;

public partial class ProsperoBrowserWindow : Window
{
    private static readonly Regex TitleIdRegex = new(@"\bPPSA\d{5}\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Uri Home = new("https://www.prosperopatches.com/");

    private readonly bool _ignoreSslErrors;
    private string? _pendingSearch;

    public ProsperoBrowserWindow() : this(false) { }

    public ProsperoBrowserWindow(bool ignoreSslErrors)
    {
        _ignoreSslErrors = ignoreSslErrors;
        InitializeComponent();

        Browser.NavigationStarting += OnNavigationStarting;
        Browser.NavigationCompleted += OnNavigationCompleted;
        Browser.WebViewNewWindowRequested += OnNewWindowRequested;

        Opened += (_, _) => Navigate(Home);
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

    /// <summary>Raised when the user chooses one or more Sony package links to add to the queue.</summary>
    public event Action<IReadOnlyList<Uri>>? PackageLinksSelected;

    private void Navigate(Uri uri) => Browser.Url = uri;

    private void OnHome(object? sender, RoutedEventArgs e) => Navigate(Home);
    private void OnClose(object? sender, RoutedEventArgs e) => Close();

    private async void OnSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await SearchAsync();
        }
    }

    private async void OnSearch(object? sender, RoutedEventArgs e) => await SearchAsync();
    private async void OnCollect(object? sender, RoutedEventArgs e) => await CollectLinksAsync();

    private async Task SearchAsync()
    {
        var query = SearchBox.Text?.Trim() ?? string.Empty;
        if (query.Length == 0)
        {
            return;
        }

        var id = TitleIdRegex.Match(query);
        if (id.Success)
        {
            Navigate(new Uri("https://www.prosperopatches.com/" + id.Value.ToUpperInvariant()));
            return;
        }

        _pendingSearch = query;
        var current = Browser.Url;
        if (current is null ||
            !current.Host.EndsWith("prosperopatches.com", StringComparison.OrdinalIgnoreCase) ||
            current.AbsolutePath != "/")
        {
            Navigate(Home);
            return;
        }

        await InjectSearchAsync(query);
    }

    private async void OnNavigationCompleted(object? sender, WebViewUrlLoadedEventArg e)
    {
        if (!e.IsSuccess || string.IsNullOrWhiteSpace(_pendingSearch))
        {
            return;
        }

        var query = _pendingSearch;
        _pendingSearch = null;
        await InjectSearchAsync(query);
    }

    private async Task InjectSearchAsync(string query)
    {
        var literal = JsonSerializer.Serialize(query);
        var script = $$"""
            (() => {
              const q = {{literal}};
              const inputs = [...document.querySelectorAll('input')];
              const input = inputs.find(x => /title name|title id|search database/i.test(
                  `${x.placeholder || ''} ${x.getAttribute('aria-label') || ''}`))
                  || inputs.find(x => x.type === 'search')
                  || inputs.find(x => x.type === 'text');
              if (!input) return 'input-not-found';
              input.focus();
              const setter = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')?.set;
              if (setter) setter.call(input, q); else input.value = q;
              input.dispatchEvent(new Event('input', { bubbles: true }));
              input.dispatchEvent(new Event('change', { bubbles: true }));
              input.dispatchEvent(new KeyboardEvent('keydown', {
                key: 'Enter', code: 'Enter', keyCode: 13, which: 13, bubbles: true
              }));
              input.dispatchEvent(new KeyboardEvent('keyup', {
                key: 'Enter', code: 'Enter', keyCode: 13, which: 13, bubbles: true
              }));
              return 'ok';
            })();
            """;

        await TryExecuteScriptAsync(script);
    }

    private async Task CollectLinksAsync()
    {
        const string script = """
            (() => {
              const good = u => /(^|\.)playstation\.net$/i.test(new URL(u).hostname)
                                && /\.(pkg|json)(?:$|\?)/i.test(u);
              const map = new Map();
              for (const a of document.querySelectorAll('a[href]')) {
                let url;
                try { url = new URL(a.href, document.baseURI).href; } catch { continue; }
                if (!good(url)) continue;
                const parent = a.closest('tr, article, li, section, .card, div');
                const text = (a.innerText || parent?.innerText || url)
                    .replace(/\s+/g, ' ').trim().slice(0, 300);
                if (!map.has(url)) map.set(url, { text, url });
              }
              return JSON.stringify([...map.values()]);
            })();
            """;

        var raw = await TryExecuteScriptAsync(script);
        var json = Unwrap(raw) ?? "[]";
        List<BrowserLink> rawLinks;
        try
        {
            rawLinks = JsonSerializer.Deserialize<List<BrowserLink>>(json,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new List<BrowserLink>();
        }
        catch (JsonException)
        {
            rawLinks = new List<BrowserLink>();
        }

        var links = rawLinks
            .Select(CanonicalizeBrowserLink)
            .Where(link => link is not null)
            .Cast<BrowserLink>()
            .GroupBy(link => link.Url, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();

        if (links.Count == 0)
        {
            await MessageBox.ShowAsync(this, "No links",
                "No direct Sony PKG/JSON links were found on the current page. Open an update or DLC entry first, then try again.");
            return;
        }

        var picker = new LinkPickerWindow(links);
        var selected = await picker.ShowDialog<IReadOnlyList<BrowserLink>?>(this);
        if (selected is null || selected.Count == 0)
        {
            return;
        }

        var uris = selected
            .Select(link => Uri.TryCreate(link.Url, UriKind.Absolute, out var uri) ? uri : null)
            .Where(uri => uri is not null)
            .Cast<Uri>()
            .ToArray();
        if (uris.Length > 0)
        {
            PackageLinksSelected?.Invoke(uris);
        }
    }

    private void OnNavigationStarting(object? sender, WebViewUrlLoadingEventArg e)
    {
        if (e.Url is not null && TryGetPackageUri(e.Url.AbsoluteUri, out var uri))
        {
            e.Cancel = true;
            RaiseSelected(uri);
        }
    }

    private void OnNewWindowRequested(object? sender, WebViewNewWindowEventArgs e)
    {
        if (e.Url is not null && TryGetPackageUri(e.Url.AbsoluteUri, out var uri))
        {
            e.UrlLoadingStrategy = UrlRequestStrategy.CancelLoad;
            RaiseSelected(uri);
            return;
        }

        // Keep new-window links inside this browser rather than spawning OS windows.
        e.UrlLoadingStrategy = UrlRequestStrategy.OpenInWebView;
    }

    private async void RaiseSelected(Uri uri)
    {
        if (ManifestUrl.TryGetManifestUri(uri, out var manifestUri))
        {
            uri = manifestUri;
        }
        else if (ManifestUrl.IsPs5ApplicationPackage(uri) &&
                 !uri.AbsolutePath.EndsWith("-DP.pkg", StringComparison.OrdinalIgnoreCase))
        {
            await MessageBox.ShowAsync(this, "Select the manifest link",
                "This link is a PS5 application PKG piece under /app/pkg/. The matching JSON uses a different " +
                "/app/info/ revision and hash, so it cannot be generated by renaming the URL. Choose the JSON or SC link instead.");
            return;
        }
        else if (ManifestUrl.IsNumberedPackagePiece(uri))
        {
            await MessageBox.ShowAsync(this, "Select the manifest link",
                "This is only one numbered PKG piece. Choose the JSON manifest so FetchPkg can download and merge every piece.");
            return;
        }

        PackageLinksSelected?.Invoke(new[] { uri });
    }

    private static BrowserLink? CanonicalizeBrowserLink(BrowserLink link)
    {
        if (!Uri.TryCreate(link.Url, UriKind.Absolute, out var uri))
        {
            return null;
        }

        if (ManifestUrl.TryGetManifestUri(uri, out var manifestUri))
        {
            var text = link.Text;
            if (!uri.AbsolutePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                text = string.IsNullOrWhiteSpace(text) ? "JSON manifest" : text + " [JSON manifest]";
            }

            return new BrowserLink(text, manifestUri.AbsoluteUri);
        }

        if (ManifestUrl.IsPs5ApplicationPackage(uri) &&
            !uri.AbsolutePath.EndsWith("-DP.pkg", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (ManifestUrl.IsNumberedPackagePiece(uri))
        {
            return null;
        }

        return link;
    }

    private static bool TryGetPackageUri(string? value, out Uri uri)
    {
        uri = null!;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var parsed))
        {
            return false;
        }

        uri = parsed;
        var host = uri.IdnHost;
        if (!host.Equals("playstation.net", StringComparison.OrdinalIgnoreCase) &&
            !host.EndsWith(".playstation.net", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return uri.AbsolutePath.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase) ||
               uri.AbsolutePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<string?> TryExecuteScriptAsync(string script)
    {
        try
        {
            return await Browser.ExecuteScriptAsync(script);
        }
        catch
        {
            return null;
        }
    }

    // Native engines return the script's value JSON-encoded (a quoted string); unwrap one level if present.
    private static string? Unwrap(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return raw;
        }

        if (raw.Length >= 2 && raw[0] == '"')
        {
            try
            {
                return JsonSerializer.Deserialize<string>(raw);
            }
            catch (JsonException)
            {
                return raw;
            }
        }

        return raw;
    }
}
