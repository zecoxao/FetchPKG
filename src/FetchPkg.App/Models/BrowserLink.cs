using System;
using System.IO;

namespace FetchPkg.App.Models;

/// <summary>A download link offered to the user: a description and the Sony URL behind it.</summary>
public sealed record BrowserLink(string Text, string Url)
{
    /// <summary>The file name of the URL, shown in the picker's second column.</summary>
    public string FileName =>
        Uri.TryCreate(Url, UriKind.Absolute, out var uri) ? Path.GetFileName(uri.AbsolutePath) : Url;
}
