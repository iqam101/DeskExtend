using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace DeskExtend.Core;

/// <summary>Installs the bundled Virtual Display Driver, which gives Windows one more screen to extend onto.</summary>
static class ExtraScreen
{
    public const string InstallArgument = "--install-extra-screen";
    const string HardwareId = @"Root\MttVDD";
    const string ConfigFolder = @"C:\VirtualDisplayDriver"; // fixed by the driver

    /// <summary>Starts this app again as administrator to do the work. False if it failed or the user said no.</summary>
    public static async Task<bool> InstallAsync()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, InstallArgument) { UseShellExecute = true, Verb = "runas" });
            if (p == null) return false;
            await p.WaitForExitAsync();
            if (p.ExitCode != 0) { Log.Write($"Extra screen setup ended with code {p.ExitCode}"); return false; }
            return true;
        }
        catch (Win32Exception e) { Log.Write("Extra screen setup did not start: " + e.Message); return false; }
    }

    /// <summary>Runs as administrator.</summary>
    public static void Install()
    {
        var folder = Directory.CreateTempSubdirectory("DeskExtend-driver").FullName;
        try
        {
            foreach (var name in new[] { "MttVDD.inf", "MttVDD.cat", "MttVDD.dll" }) Unpack(name, Path.Combine(folder, name));
            Directory.CreateDirectory(ConfigFolder);
            var config = Path.Combine(ConfigFolder, "vdd_settings.xml");
            if (!File.Exists(config)) Unpack("vdd_settings.xml", config);

            if (Displays.VirtualDriverInstalled()) UpdateDriver(folder);
            else AddDevice(() => UpdateDriver(folder));
            Log.Write("Extra screen installed");
        }
        finally { try { Directory.Delete(folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    static void Unpack(string name, string target)
    {
        using var source = Assembly.GetExecutingAssembly().GetManifestResourceStream("driver/" + name)!;
        using var file = File.Create(target);
        source.CopyTo(file);
    }

    static void UpdateDriver(string folder)
    {
        if (!UpdateDriverForPlugAndPlayDevices(0, HardwareId, Path.Combine(folder, "MttVDD.inf"), 1, out _))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    /// <summary>Registers the virtual device, and removes it again if the driver cannot be installed for it.</summary>
    static void AddDevice(Action installDriver)
    {
        var display = new Guid("4d36e968-e325-11ce-bfc1-08002be10318");
        nint set = SetupDiCreateDeviceInfoList(ref display, 0);
        if (set == -1) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var device = new SP_DEVINFO_DATA { cbSize = Marshal.SizeOf<SP_DEVINFO_DATA>() };
            var id = Encoding.Unicode.GetBytes(HardwareId + "\0\0");
            Check(SetupDiCreateDeviceInfo(set, "Display", ref display, null, 0, 1, ref device));
            Check(SetupDiSetDeviceRegistryProperty(set, ref device, 1, id, id.Length));
            Check(SetupDiCallClassInstaller(0x19, set, ref device)); // register
            try { installDriver(); }
            catch { SetupDiCallClassInstaller(0x05, set, ref device); throw; } // remove
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
    }

    static void Check(bool ok) { if (!ok) throw new Win32Exception(Marshal.GetLastWin32Error()); }

    [StructLayout(LayoutKind.Sequential)] struct SP_DEVINFO_DATA { public int cbSize; public Guid ClassGuid; public uint DevInst; public nint Reserved; }
    [DllImport("setupapi.dll", SetLastError = true)] static extern nint SetupDiCreateDeviceInfoList(ref Guid cls, nint hwnd);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool SetupDiCreateDeviceInfo(nint set, string name, ref Guid cls, string? description, nint hwnd, uint flags, ref SP_DEVINFO_DATA device);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool SetupDiSetDeviceRegistryProperty(nint set, ref SP_DEVINFO_DATA device, uint property, byte[] value, int size);
    [DllImport("setupapi.dll", SetLastError = true)] static extern bool SetupDiCallClassInstaller(uint function, nint set, ref SP_DEVINFO_DATA device);
    [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(nint set);
    [DllImport("newdev.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool UpdateDriverForPlugAndPlayDevices(nint hwnd, string hardwareId, string inf, uint flags, out bool reboot);
}
