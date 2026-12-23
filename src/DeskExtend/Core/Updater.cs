using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace DeskExtend.Core;

sealed record Update(Version Version, string Url, string Sha256, long Size);

/// <summary>Finds new versions in the project's GitHub releases and swaps the exe in place.</summary>
static class Updater
{
    public const string Repo = "Iqam101/DeskExtend";
    const string AssetName = "DeskExtend.exe";

    public static Version Current { get; } = Normal(Assembly.GetExecutingAssembly().GetName().Version!);

    static readonly HttpClient Http = Create();
    static HttpClient Create()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("DeskExtend/" + Current);
        return h;
    }

    static Version Normal(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));

    /// <summary>Returns the newer version, or null when this is the latest. Throws when GitHub cannot be reached.</summary>
    public static async Task<Update?> CheckAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var response = await Http.GetAsync($"https://api.github.com/repos/{Repo}/releases/latest", limit.Token);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null; // nothing released yet
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(limit.Token));
        if (!Version.TryParse(json.RootElement.GetProperty("tag_name").GetString()?.TrimStart('v'), out var v) || Normal(v) <= Current) return null;

        foreach (var a in json.RootElement.GetProperty("assets").EnumerateArray())
        {
            if (a.GetProperty("name").GetString() != AssetName) continue;
            var url = a.GetProperty("browser_download_url").GetString() ?? "";
            var digest = a.TryGetProperty("digest", out var d) ? d.GetString() ?? "" : "";
            if (!url.StartsWith($"https://github.com/{Repo}/", StringComparison.OrdinalIgnoreCase) || !digest.StartsWith("sha256:"))
                throw new InvalidDataException("The release has no verifiable download.");
            return new(Normal(v), url, digest[7..], a.GetProperty("size").GetInt64());
        }
        return null; // the release is still being built
    }

    /// <summary>Downloads, verifies and installs the update, then starts it. The caller closes this copy.</summary>
    public static async Task InstallAsync(Update update, IProgress<double> progress)
    {
        string exe = Environment.ProcessPath!, fresh = exe + ".new", old = exe + ".old";
        try
        {
            using (var response = await Http.GetAsync(update.Url, HttpCompletionOption.ResponseHeadersRead))
            {
                response.EnsureSuccessStatusCode();
                await using var source = await response.Content.ReadAsStreamAsync();
                await using var file = File.Create(fresh);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[128 * 1024];
                long done = 0;
                while (true)
                {
                    using var stall = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    int n = await source.ReadAsync(buffer, stall.Token);
                    if (n == 0) break;
                    await file.WriteAsync(buffer.AsMemory(0, n));
                    hash.AppendData(buffer, 0, n);
                    progress.Report((done += n) / (double)update.Size);
                }
                if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(update.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The download was damaged.");
            }
            File.Delete(old);
            File.Move(exe, old); // Windows lets a running program be renamed, not overwritten
            try { File.Move(fresh, exe); }
            catch { File.Move(old, exe); throw; }
            Process.Start(new ProcessStartInfo(exe, "--updated") { UseShellExecute = false })?.Dispose();
        }
        finally { try { File.Delete(fresh); } catch (IOException) { } }
    }

    /// <summary>Removes the previous version once it has closed.</summary>
    public static async Task CleanUpAsync()
    {
        string old = Environment.ProcessPath + ".old";
        for (int i = 0; i < 10 && File.Exists(old); i++)
            try { File.Delete(old); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { await Task.Delay(1000); }
    }
}
