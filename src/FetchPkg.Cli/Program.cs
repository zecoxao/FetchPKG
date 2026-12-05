using System.Text.Json;
using FetchPkg.Cli;
using FetchPkg.Core;

// fetchpkg — a terminal front-end to the FetchPkg download engine, with a live
// axel-style progress display for multi-part PS5 packages.

var parsed = CliOptions.Parse(args);
if (parsed is null)
{
    return 2; // Parse already printed help or an error.
}

var opts = parsed;

Uri source;
try
{
    source = ManifestUrl.Normalize(opts.Json!);
}
catch (UriFormatException)
{
    Console.Error.WriteLine($"fetchpkg: '{opts.Json}' is not a valid URL. Pass the Sony JSON manifest (or _sc.pkg / direct .pkg) URL with -j.");
    return 2;
}

if (source.Scheme != Uri.UriSchemeHttp && source.Scheme != Uri.UriSchemeHttps)
{
    Console.Error.WriteLine($"fetchpkg: only http/https URLs are supported, got '{source.Scheme}'.");
    return 2;
}

var effectiveTotal = opts.Connections * opts.Downloads;
if (effectiveTotal > PackageDownloader.MaxTotalConnections)
{
    Console.Error.WriteLine(
        $"note: connections ({opts.Connections}) × downloads ({opts.Downloads}) = {effectiveTotal} exceeds the " +
        $"{PackageDownloader.MaxTotalConnections}-connection cap; the engine will use at most {PackageDownloader.MaxTotalConnections}.");
}

string outputPath;
try
{
    outputPath = CliOptions.ResolveOutput(opts.Output, source);
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
{
    Console.Error.WriteLine($"fetchpkg: cannot use the output location: {ex.Message}");
    return 1;
}

var options = new DownloadOptions
{
    MaxConnections = opts.Connections,
    ParallelPieces = opts.Downloads,
    SegmentSizeBytes = opts.SegmentMiB * 1024L * 1024,
    VerifyPieceHashes = !opts.NoVerify,
    IgnoreSslErrors = opts.Insecure,
    ProxyUrl = opts.Proxy,
    UseSparseFile = true,
    Resume = true,
};

using var cts = new CancellationTokenSource();
var interrupted = false;
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true; // Let the engine stop cleanly and save resume state.
    interrupted = true;
    cts.Cancel();
};

Console.WriteLine($"fetchpkg  →  {outputPath}");
Console.WriteLine($"source:   {source.AbsoluteUri}");
var verifyNote = options.VerifyPieceHashes ? "" : "  ·  hash check off";
var sslNote = options.IgnoreSslErrors ? "  ·  SSL errors ignored" : "";
Console.WriteLine($"tuning:   {opts.Downloads} part(s) at once × {opts.Connections} connection(s) each{verifyNote}{sslNote}\n");

using var http = HttpClientBuilder.Create(options);
var downloader = new PackageDownloader(http);
using var renderer = new ConsoleProgress();
renderer.Start();

try
{
    var result = await downloader.DownloadAsync(source, outputPath, options, renderer, pause: null, cts.Token);
    renderer.Finish();
    Console.WriteLine();
    Console.WriteLine(ConsoleProgress.Ok($"Done — {result.PieceCount} part(s), {ConsoleProgress.Size(result.LogicalSize)} " +
                      $"in {ConsoleProgress.Duration(result.Elapsed)}{(result.Resumed ? " (resumed)" : "")}."));
    Console.WriteLine($"Saved to {result.OutputPath}");
    return 0;
}
catch (OperationCanceledException) when (interrupted)
{
    renderer.Finish();
    Console.WriteLine();
    Console.WriteLine(ConsoleProgress.Warn("Interrupted. Re-run the same command to resume where it stopped."));
    return 130;
}
catch (Exception ex)
{
    renderer.Finish();
    Console.WriteLine();
    Console.Error.WriteLine(ConsoleProgress.Err($"Error: {ex.Message}"));
    return 1;
}
