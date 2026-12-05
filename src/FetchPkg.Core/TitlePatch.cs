using System.Xml.Linq;

namespace FetchPkg.Core;

/// <summary>One package listed in a title's version XML: a game version or an add-on, with its JSON manifest.</summary>
public sealed record PatchPackage(bool IsGame, string ContentId, string ContentVersion, Uri ManifestUrl, string? Note);

/// <summary>
/// Sony's title version XML (…/np/&lt;TITLE&gt;/&lt;guid&gt;-version.xml): every game version (app_tag) and add-on
/// (ac_tag) it lists, each with a manifest_url.
/// </summary>
public static class TitlePatch
{
    public static bool IsVersionXml(Uri uri) =>
        uri.AbsolutePath.EndsWith(".xml", StringComparison.OrdinalIgnoreCase);

    /// <summary>Game versions newest first, then add-ons; packages without a manifest_url are left out.</summary>
    public static IReadOnlyList<PatchPackage> Parse(string xml)
    {
        var root = XDocument.Parse(xml).Root ?? throw new InvalidDataException("The version XML is empty.");
        var packages = new List<PatchPackage>();
        foreach (var tag in root.Elements())
        {
            var isGame = tag.Name.LocalName == "app_tag";
            if (!isGame && tag.Name.LocalName != "ac_tag")
            {
                continue;
            }

            foreach (var package in tag.Elements("package"))
            {
                if (!Uri.TryCreate((string?)package.Attribute("manifest_url"), UriKind.Absolute, out var manifest))
                {
                    continue;
                }

                var note = (string?)package.Descendants("installable_date").FirstOrDefault()?.Attribute("date");
                packages.Add(new PatchPackage(
                    isGame,
                    (string?)tag.Attribute("content_id") ?? string.Empty,
                    (string?)package.Attribute("content_ver") ?? "?",
                    manifest,
                    note is null ? null
                        : DateTimeOffset.TryParse(note, out var date) ? $"installable from {date.ToLocalTime():yyyy-MM-dd HH:mm}"
                        : $"installable from {note}"));
            }
        }

        return packages
            .OrderByDescending(p => p.IsGame)
            .ThenByDescending(p => p.IsGame ? p.ContentVersion : string.Empty, StringComparer.Ordinal)
            .ToList();
    }

    public static async Task<IReadOnlyList<PatchPackage>> FetchAsync(HttpClient http, Uri uri, CancellationToken cancellationToken)
    {
        var xml = await http.GetStringAsync(uri, cancellationToken).ConfigureAwait(false);
        var packages = Parse(xml);
        return packages.Count > 0 ? packages : throw new InvalidDataException("The version XML lists no packages.");
    }
}
