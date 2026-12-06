using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace OmarchyArmInstaller.Core;

/// Omarchy's Snapdragon ISO for one release, and where its SHA-256 is.
public sealed record ReleasedImage(string Version, string IsoName, string Url, long Size, string ChecksumUrl);

/// Finds and downloads Omarchy's official Snapdragon ISO. Each Omarchy
/// release (github.com/omacom/omarchy) publishes omarchy-<version>-snapdragon.iso
/// on iso.omarchy.org, with a .sha256 beside it.
public static class ImageSource
{
    /// Where this app lives: its releases and issues.
    public const string Repository = "turbineBMW/omarchy-arm-installer";
    /// Omarchy's releases, whose latest version names the ISO.
    const string ReleaseRepository = "omacom/omarchy";
    public const string IsoHost = "https://iso.omarchy.org/";

    static readonly HttpClient Http = CreateClient();

    static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("OmarchyArmInstaller",
            Log.Version.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-') ? Log.Version : "0"));
        return client;
    }

    /// How many releases back to look for one with a Snapdragon ISO: a new
    /// release can be tagged before its ISO is uploaded.
    const int ReleasesToTry = 5;

    /// The newest stable release's Snapdragon ISO, or null when none of the
    /// last few releases has one.
    public static async Task<ReleasedImage?> FindLatestAsync(CancellationToken ct)
    {
        var versions = new List<string>();
        using (var response = await Http.GetAsync($"https://api.github.com/repos/{ReleaseRepository}/releases?per_page=30", ct))
        {
            response.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            foreach (var release in document.RootElement.EnumerateArray())
            {
                if (release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean()) continue;
                var version = (release.GetProperty("tag_name").GetString() ?? "").TrimStart('v');
                if (version.Length > 0) versions.Add(version);
            }
        }

        foreach (var version in versions.Take(ReleasesToTry))
        {
            var name = $"omarchy-{version}-snapdragon.iso";
            var url = IsoHost + name;
            using var head = await Http.SendAsync(new HttpRequestMessage(HttpMethod.Head, url), ct);
            if (head.IsSuccessStatusCode && head.Content.Headers.ContentLength is { } size)
                return new ReleasedImage(version, name, url, size, url + ".sha256");
            Log.Info($"No Snapdragon ISO for Omarchy {version} ({(int)head.StatusCode})");
        }
        return null;
    }

    /// Whether a file name is one of Omarchy's Snapdragon ISOs.
    public static bool IsSnapdragonIso(string path) =>
        System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(path), @"^omarchy-.+-snapdragon\.iso$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// Downloads the ISO to <destination> and checks it against the published
    /// SHA-256. A finished, matching file is reused.
    public static async Task DownloadAsync(ReleasedImage image, string destination, IProgress<double> progress, CancellationToken ct)
    {
        var expected = await ReadExpectedChecksumAsync(image.ChecksumUrl, ct);
        if (File.Exists(destination) && new FileInfo(destination).Length == image.Size &&
            await Sha256Async(destination, progress, ct) == expected)
        {
            return;
        }

        var partial = destination + ".download";
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long done = 0;
        var buffer = new byte[1 << 20];
        await using (var output = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, true))
        {
            using var response = await Http.GetAsync(image.Url, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            await using var input = await response.Content.ReadAsStreamAsync(ct);
            int read;
            while ((read = await input.ReadAsync(buffer, ct)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read), ct);
                hash.AppendData(buffer, 0, read);
                done += read;
                progress.Report((double)done / image.Size);
            }
        }
        var actual = Convert.ToHexStringLower(hash.GetHashAndReset());
        if (actual != expected)
        {
            File.Delete(partial);
            throw new InvalidDataException($"The download is damaged (SHA-256 {actual}, expected {expected}). Try again.");
        }
        File.Move(partial, destination, overwrite: true);
    }

    static async Task<string> ReadExpectedChecksumAsync(string url, CancellationToken ct)
    {
        var text = await Http.GetStringAsync(url, ct);
        var value = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        if (value.Length != 64) throw new InvalidDataException("The published checksum file is not a SHA-256.");
        return value.ToLowerInvariant();
    }

    public static async Task<string> Sha256Async(string path, IProgress<double> progress, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, true);
        var buffer = new byte[1 << 20];
        long done = 0, size = input.Length;
        int read;
        while ((read = await input.ReadAsync(buffer, ct)) > 0)
        {
            hash.AppendData(buffer, 0, read);
            done += read;
            progress.Report(size == 0 ? 1 : (double)done / size);
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}
