using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace FetchPkg.App.Models;

/// <summary>
/// User settings and link history, stored as JSON under the per-user config folder
/// (<c>%LOCALAPPDATA%\FetchPkg</c> on Windows, <c>~/.config/FetchPkg</c> on Linux,
/// <c>~/Library/Application Support/FetchPkg</c> on macOS).
/// </summary>
public sealed class AppSettings
{
    public string OutputDirectory { get; set; } = DefaultDownloads();

    public int MaxConnections { get; set; } = 8;
    public int SegmentSizeMiB { get; set; } = 16;
    public int ParallelParts { get; set; } = 4;
    public bool UseSparseFiles { get; set; } = true;
    public bool VerifyHashes { get; set; } = true;
    public bool IgnoreSslErrors { get; set; }
    public string ProxyUrl { get; set; } = string.Empty;
    public bool DarkTheme { get; set; }
    public bool PartMapView { get; set; }

    /// <summary>The links most recently added as downloads, newest first.</summary>
    public List<string> RecentUrls { get; set; } = new();

    public static AppSettings Load()
    {
        try
        {
            if (!File.Exists(SettingsPath))
            {
                return new AppSettings();
            }

            return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath))
                   ?? new AppSettings();
        }
        catch
        {
            return new AppSettings();
        }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            // Temp file, then rename: a crash mid-write must not leave a broken file that Load resets.
            var temp = SettingsPath + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, SettingsPath, overwrite: true);
        }
        catch
        {
            // Settings persistence must never interrupt downloads or application shutdown.
        }
    }

    private static string DefaultDownloads()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var downloads = Path.Combine(home, "Downloads");
        return Directory.Exists(downloads) ? downloads : home;
    }

    private static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FetchPkg",
        "settings.json");
}
