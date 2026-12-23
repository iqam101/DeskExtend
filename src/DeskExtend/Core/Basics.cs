using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace DeskExtend.Core;

/// <summary>Where the app keeps its settings, log and unpacked tools.</summary>
static class Paths
{
    public static readonly string Data = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeskExtend");
    public static readonly string Tools = Path.Combine(Data, "tools");
    public static string Adb => Path.Combine(Tools, "adb.exe");
    public static string Apk => Path.Combine(Tools, "DeskExtend-Tablet.apk");

    /// <summary>Unpacks adb and the tablet app, which travel inside the exe.</summary>
    public static void UnpackTools()
    {
        Directory.CreateDirectory(Tools);
        var asm = Assembly.GetExecutingAssembly();
        foreach (var name in asm.GetManifestResourceNames().Where(n => n.StartsWith("tools/")))
        {
            var target = Path.Combine(Tools, name[6..]);
            using var src = asm.GetManifestResourceStream(name)!;
            using var buffer = new MemoryStream();
            src.CopyTo(buffer);
            var bytes = buffer.ToArray();
            try
            {
                if (File.Exists(target) && File.ReadAllBytes(target).AsSpan().SequenceEqual(bytes)) continue;
                File.WriteAllBytes(target, bytes);
            }
            catch (IOException e) when (File.Exists(target))
            {
                Log.Write($"Kept the existing {Path.GetFileName(target)}: {e.Message}"); // adb is still running
            }
        }
    }
}

static class Log
{
    static readonly object Gate = new();
    static readonly string File_ = Path.Combine(Paths.Data, "log.txt");

    public static void Write(string message)
    {
        Debug.WriteLine(message);
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Paths.Data);
                if (File.Exists(File_) && new FileInfo(File_).Length > 512 * 1024) File.Delete(File_);
                File.AppendAllText(File_, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}  {message}{Environment.NewLine}");
            }
        }
        catch (Exception) { /* logging must never break the app */ }
    }
}

enum Quality { Smooth, Balanced, Sharp }

sealed class Settings
{
    public string? Display { get; set; }
    public Quality Quality { get; set; } = Quality.Balanced;
    public bool Sound { get; set; } = true;
    public bool AutoOpen { get; set; } = true;
    public bool OfferedExtraScreen { get; set; }
    public bool WebEnabled { get; set; }
    public string WebKey { get; set; } = "";

    static readonly string File_ = Path.Combine(Paths.Data, "settings.json");

    public static Settings Load()
    {
        Settings s = new();
        try
        {
            if (File.Exists(File_)) s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(File_)) ?? s;
        }
        catch (Exception e) { Log.Write("Settings were unreadable, using defaults: " + e.Message); }
        if (s.WebKey.Length < 16)
            s.WebKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
        return s;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Paths.Data);
            File.WriteAllText(File_, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception e) { Log.Write("Could not save settings: " + e.Message); }
    }
}
