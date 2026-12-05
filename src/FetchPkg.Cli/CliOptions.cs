using System.Text.Json;
using FetchPkg.Core;

namespace FetchPkg.Cli;

/// <summary>Parsed command-line options and the helpers that turn them into a download.</summary>
internal sealed class CliOptions
{
    public string? Json { get; private set; }
    public int Connections { get; private set; } = 8;
    public int Downloads { get; private set; } = 4;
    public string? Output { get; private set; }
    public int SegmentMiB { get; private set; } = 16;
    public bool NoVerify { get; private set; }
    public bool Insecure { get; private set; }
    public string? Proxy { get; private set; }

    /// <summary>Returns the parsed options, or null when help/version was shown or an argument was wrong.</summary>
    public static CliOptions? Parse(string[] args)
    {
        var o = new CliOptions();

        string? Next(ref int i, string flag)
        {
            if (i + 1 >= args.Length)
            {
                Console.Error.WriteLine($"fetchpkg: {flag} needs a value.");
                return null;
            }

            return args[++i];
        }

        int? Int(string flag, string? value)
        {
            if (int.TryParse(value, out var n) && n > 0)
            {
                return n;
            }

            Console.Error.WriteLine($"fetchpkg: {flag} needs a positive whole number.");
            return null;
        }

        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            switch (a)
            {
                case "-h" or "--help":
                    PrintHelp();
                    return null;
                case "--version":
                    Console.WriteLine($"fetchpkg {typeof(CliOptions).Assembly.GetName().Version?.ToString(3) ?? "1.0"}");
                    return null;
                case "-j" or "--json":
                    o.Json = Next(ref i, a);
                    if (o.Json is null) return null;
                    break;
                case "-c" or "--connections":
                    if (Int(a, Next(ref i, a)) is not { } c) return null;
                    o.Connections = c;
                    break;
                case "-d" or "--downloads":
                    if (Int(a, Next(ref i, a)) is not { } d) return null;
                    o.Downloads = d;
                    break;
                case "-o" or "--output":
                    o.Output = Next(ref i, a);
                    if (o.Output is null) return null;
                    break;
                case "--segment":
                    if (Int(a, Next(ref i, a)) is not { } s) return null;
                    o.SegmentMiB = s;
                    break;
                case "--no-verify":
                    o.NoVerify = true;
                    break;
                case "-k" or "--insecure":
                    o.Insecure = true;
                    break;
                case "--proxy":
                    o.Proxy = Next(ref i, a);
                    if (o.Proxy is null) return null;
                    break;
                default:
                    if (a.StartsWith('-'))
                    {
                        Console.Error.WriteLine($"fetchpkg: unknown option '{a}'. Try --help.");
                        return null;
                    }

                    // A bare argument is the JSON manifest URL, same as -j.
                    if (o.Json is not null)
                    {
                        Console.Error.WriteLine($"fetchpkg: more than one URL given ('{o.Json}' and '{a}').");
                        return null;
                    }

                    o.Json = a;
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(o.Json))
        {
            PrintHelp();
            return null;
        }

        return o;
    }

    public static void PrintHelp()
    {
        Console.WriteLine(
"""
fetchpkg — download a multi-part PS5 package from its Sony JSON manifest,
           merging the parts into one .pkg, with a live progress display.

USAGE
  fetchpkg -j <manifest-url> [options]
  fetchpkg <manifest-url> [options]

OPTIONS
  -j, --json <url>       Sony JSON manifest URL (also accepts an _sc.pkg or a
                         direct standalone .pkg URL). May be given positionally.
  -c, --connections <n>  Concurrent connections per part file.        (default 8)
  -d, --downloads <n>    Part files downloaded at the same time.       (default 4)
  -o, --output <path>    Output file, or a directory to save into.
                         (default: the manifest's name, in the current folder)
      --segment <MiB>    Range size each connection pulls at a time.  (default 16)
      --no-verify        Skip the SHA hash check after downloading.
  -k, --insecure         Ignore TLS certificate errors (unsafe).
      --proxy <url>      Route requests through this HTTP/HTTPS proxy.
  -h, --help             Show this help.
      --version          Show the version.

NOTES
  connections × downloads is capped at 64 across the whole run.
  Interrupt with Ctrl+C at any time; re-run the same command to resume.
""");
    }

    /// <summary>Picks the output path, resuming an existing file whose resume state matches this source.</summary>
    public static string ResolveOutput(string? outputArg, Uri source)
    {
        var name = ManifestUrl.SuggestFileName(source);
        string preferred;
        if (string.IsNullOrWhiteSpace(outputArg))
        {
            preferred = Path.Combine(Directory.GetCurrentDirectory(), name);
        }
        else if (Directory.Exists(outputArg) ||
                 outputArg.EndsWith(Path.DirectorySeparatorChar) ||
                 outputArg.EndsWith(Path.AltDirectorySeparatorChar))
        {
            preferred = Path.Combine(outputArg, name);
        }
        else
        {
            preferred = outputArg;
        }

        preferred = Path.GetFullPath(preferred);
        Directory.CreateDirectory(Path.GetDirectoryName(preferred)!);

        if (!File.Exists(preferred) || HasMatchingResumeState(preferred, source))
        {
            return preferred;
        }

        var dir = Path.GetDirectoryName(preferred)!;
        var stem = Path.GetFileNameWithoutExtension(preferred);
        var ext = Path.GetExtension(preferred);
        for (var index = 2; ; index++)
        {
            var candidate = Path.Combine(dir, $"{stem} ({index}){ext}");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }
    }

    private static bool HasMatchingResumeState(string outputPath, Uri source)
    {
        var statePath = outputPath + ".fetchpkg.state.json";
        if (!File.Exists(statePath))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(statePath));
            if (!document.RootElement.TryGetProperty("ManifestUrl", out var value) ||
                value.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            var saved = value.GetString();
            return string.Equals(saved, source.AbsoluteUri, StringComparison.Ordinal) ||
                   string.Equals(saved, ManifestUrl.Normalize(source).AbsoluteUri, StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }
}
