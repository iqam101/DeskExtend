using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace DeskExtend.Core;

sealed record Update(Version Version, string Url, string Sha256, long Size);

/// <summary>Finds new versions in the project's GitHub releases and installs them over the running copy.</summary>
static class Updater
{
    public const string Repo = "iqam101/DeskExtend";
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

    static string Staged(string exe) => Path.ChangeExtension(exe, ".update.exe");

    /// <summary>
    /// Downloads and verifies the update, then starts it so that it can replace this copy. The caller must close the app.
    /// The running exe is never touched: a single-file app keeps loading parts of itself from its own path.
    /// </summary>
    public static async Task InstallAsync(Update update, IProgress<double> progress)
    {
        string exe = Environment.ProcessPath!, fresh = Staged(exe);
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
            var info = new ProcessStartInfo(fresh) { UseShellExecute = false };
            foreach (var a in new[] { "--install", exe, Environment.ProcessId.ToString() }) info.ArgumentList.Add(a);
            Process.Start(info)?.Dispose();
        }
        catch
        {
            try { File.Delete(fresh); } catch (IOException) { }
            throw;
        }
    }

    /// <summary>Runs in the downloaded copy: waits for the old version to close, takes its place and starts from there.</summary>
    public static void FinishInstall(string target, int oldProcess)
    {
        try
        {
            using var old = Process.GetProcessById(oldProcess);
            if (!old.WaitForExit(20000)) throw new TimeoutException("the previous version did not close");
        }
        catch (ArgumentException) { } // already closed

        for (int attempt = 1; ; attempt++)
            try { File.Copy(Environment.ProcessPath!, target, overwrite: true); break; }
            catch (Exception e) when (attempt < 20 && e is IOException or UnauthorizedAccessException) { Thread.Sleep(500); } // a virus scanner may hold it briefly
        Process.Start(new ProcessStartInfo(target, "--updated") { UseShellExecute = false })?.Dispose();
    }

    /// <summary>Removes the downloaded copy once it has done its work.</summary>
    public static async Task CleanUpAsync()
    {
        string fresh = Staged(Environment.ProcessPath!);
        for (int i = 0; i < 10 && File.Exists(fresh); i++)
            try { File.Delete(fresh); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { await Task.Delay(1000); }
    }
}
