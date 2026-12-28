using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using SidMe.Text;

namespace SidMe.Hvsc;

/// <summary>A release of the High Voltage SID Collection, as its site announces it.</summary>
internal sealed partial record HvscRelease(int Version, Uri Archive)
{
    /// <summary>The site's own answer to which release is current and where it is.</summary>
    internal static readonly Uri Announcement = new("https://www.hvsc.c64.org/api/v1/version/7z");

    /// <summary>How long a server may say nothing before the download gives up.</summary>
    private static readonly TimeSpan Silence = TimeSpan.FromSeconds(30);

    public static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("SidMe", null));
        return http;
    }

    public static async Task<HvscRelease> LatestAsync(HttpClient http, CancellationToken cancel)
    {
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        patience.CancelAfter(Silence);
        string answer;
        try
        {
            answer = await http.GetStringAsync(Announcement, patience.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            throw new TimeoutException("The HVSC site does not answer.");
        }
        return Parse(answer);
    }

    internal static HvscRelease Parse(string answer)
    {
        try
        {
            using JsonDocument json = JsonDocument.Parse(answer);
            int version = json.RootElement.GetProperty("version").GetInt32();
            var archive = new Uri(json.RootElement.GetProperty("complete").GetProperty("url").GetString()!);
            if (version > 0 && archive.Scheme == Uri.UriSchemeHttps && archive.AbsolutePath.EndsWith(".7z", StringComparison.OrdinalIgnoreCase))
                return new HvscRelease(version, archive);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or ArgumentNullException)
        {
        }
        throw new InvalidDataException("The HVSC site's answer names no release SidMe can download.");
    }

    /// <summary>Downloads the archive. <paramref name="progress"/> hears the bytes so far and in all, 0 when the server does not say.</summary>
    public async Task DownloadAsync(HttpClient http, string file, Action<long, long> progress, CancellationToken cancel)
    {
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        try
        {
            patience.CancelAfter(Silence);
            using HttpResponseMessage response = await http.GetAsync(Archive, HttpCompletionOption.ResponseHeadersRead, patience.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            long total = response.Content.Headers.ContentLength ?? 0, done = 0;

            await using Stream source = await response.Content.ReadAsStreamAsync(patience.Token).ConfigureAwait(false);
            await using var target = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 0, useAsync: true);
            byte[] buffer = new byte[1 << 17];
            int read;
            while ((read = await source.ReadAsync(buffer, patience.Token).ConfigureAwait(false)) > 0)
            {
                patience.CancelAfter(Silence);
                await target.WriteAsync(buffer.AsMemory(0, read), cancel).ConfigureAwait(false);
                progress(done += read, total);
            }
            if (total > 0 && done != total)
                throw new IOException("The download broke off.");
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            throw new TimeoutException("The download has stopped; the server sends nothing more.");
        }
    }

    /// <summary>The release of a collection on disk, from the head of its DOCUMENTS/HVSC.txt; null when it does not say.</summary>
    public static int? Installed(string root)
    {
        try
        {
            using var reader = new StreamReader(Path.Combine(root, "DOCUMENTS", "HVSC.txt"), SidCharset.HvscDocuments);
            return ReadVersion(reader);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    internal static int? ReadVersion(TextReader reader)
    {
        for (int i = 0; i < 20 && reader.ReadLine() is string line; i++)
        {
            if (ReleaseLine().Match(line) is { Success: true } match)
                return int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        }
        return null;
    }

    [GeneratedRegex(@"^\s*Release\s+(\d{1,4})\b")]
    private static partial Regex ReleaseLine();
}
