using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace DeskExtend.Core;

sealed record DisplayInfo(string Device, Rectangle Bounds, bool Primary, bool Virtual, int Number)
{
    public string Label => $"{(Virtual ? "Extra screen" : Primary ? "Main screen" : "Monitor " + Number)}  ·  {Bounds.Width} × {Bounds.Height}";
    public override string ToString() => Label;
}

sealed record DisplayMode(int Width, int Height, int Hz)
{
    public override string ToString() => $"{Width} × {Height}, {Hz} Hz";
}

static class Displays
{
    const string VirtualDriverId = "MttVDD";

    public static List<DisplayInfo> All()
    {
        var list = new List<DisplayInfo>();
        for (uint i = 0; ; i++)
        {
            var d = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
            if (!EnumDisplayDevices(null, i, ref d, 0)) break;
            if ((d.StateFlags & 1) == 0) continue; // not part of the desktop
            var m = NewMode();
            if (!EnumDisplaySettings(d.DeviceName, -1, ref m)) continue;
            bool isVirtual = d.DeviceID.Contains(VirtualDriverId, StringComparison.OrdinalIgnoreCase)
                || d.DeviceString.Contains("virtual", StringComparison.OrdinalIgnoreCase)
                || d.DeviceString.Contains("spacedesk", StringComparison.OrdinalIgnoreCase);
            list.Add(new DisplayInfo(d.DeviceName,
                new Rectangle(m.dmPositionX, m.dmPositionY, (int)m.dmPelsWidth, (int)m.dmPelsHeight),
                (d.StateFlags & 4) != 0, isVirtual, list.Count + 1));
        }
        return list;
    }

    /// <summary>The saved choice if it is still there, else an extra screen, else any second screen.</summary>
    public static DisplayInfo? Pick(List<DisplayInfo> all, string? saved) =>
        all.FirstOrDefault(d => d.Device == saved) ?? all.FirstOrDefault(d => d.Virtual)
        ?? all.FirstOrDefault(d => !d.Primary) ?? all.FirstOrDefault();

    public static (List<DisplayMode> Modes, DisplayMode Current) Modes(string device)
    {
        var modes = new List<DisplayMode>();
        var m = NewMode();
        for (int i = 0; EnumDisplaySettings(device, i, ref m); i++)
            if (m.dmPelsWidth >= 1024 && m.dmPelsWidth <= 2560 && m.dmDisplayFrequency <= 60)
                modes.Add(new((int)m.dmPelsWidth, (int)m.dmPelsHeight, (int)m.dmDisplayFrequency));
        m = NewMode();
        EnumDisplaySettings(device, -1, ref m);
        var current = new DisplayMode((int)m.dmPelsWidth, (int)m.dmPelsHeight, (int)m.dmDisplayFrequency);
        var best = modes.GroupBy(x => (x.Width, x.Height)).Select(g => g.MaxBy(x => x.Hz)!).Append(current)
            .Distinct().OrderByDescending(x => x.Width * x.Height).ThenByDescending(x => x.Hz).ToList();
        return (best, current);
    }

    public static bool SetMode(string device, DisplayMode mode)
    {
        var m = NewMode();
        if (!EnumDisplaySettings(device, -1, ref m)) return false;
        m.dmPelsWidth = (uint)mode.Width;
        m.dmPelsHeight = (uint)mode.Height;
        m.dmDisplayFrequency = (uint)mode.Hz;
        m.dmFields = 0x80000 | 0x100000 | 0x400000;
        int result = ChangeDisplaySettingsEx(device, ref m, 0, 1, 0);
        if (result != 0) Log.Write($"Changing {device} to {mode} failed with code {result}");
        return result == 0;
    }

    public static void Extend() => Run("DisplaySwitch.exe", "/extend");

    public static bool VirtualDriverInstalled()
    {
        try
        {
            using var root = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\ROOT\DISPLAY");
            return root != null && root.GetSubKeyNames().Any(n =>
            {
                using var k = root.OpenSubKey(n);
                return k?.GetValue("HardwareID") is string[] ids && ids.Any(id => id.Contains(VirtualDriverId, StringComparison.OrdinalIgnoreCase));
            });
        }
        catch (Exception e) { Log.Write("Could not look for the virtual display driver: " + e.Message); return false; }
    }

    /// <summary>Switches the installed virtual display on. Windows asks for permission first.</summary>
    public static async Task<bool> EnableVirtualAsync()
    {
        try
        {
            const string cmd = "Get-PnpDevice -Class Display | Where-Object { $_.HardwareID -contains 'Root\\MttVDD' } | Enable-PnpDevice -Confirm:$false";
            using var p = Process.Start(new ProcessStartInfo("powershell.exe",
                "-NoProfile -WindowStyle Hidden -EncodedCommand " + Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(cmd)))
            { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden });
            if (p != null) await p.WaitForExitAsync();
            await Task.Delay(1500);
            Extend();
            return true;
        }
        catch (Exception e) { Log.Write("Extra screen was not turned on: " + e.Message); return false; }
    }

    static void Run(string file, string args)
    {
        try { Process.Start(new ProcessStartInfo(file, args) { UseShellExecute = true })?.Dispose(); }
        catch (Exception e) { Log.Write($"{file} did not start: {e.Message}"); }
    }

    static DEVMODE NewMode() => new() { dmDeviceName = "", dmFormName = "", dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DISPLAY_DEVICE
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public ushort dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public uint dmFields;
        public int dmPositionX, dmPositionY;
        public uint dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public uint dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool EnumDisplayDevices(string? device, uint index, ref DISPLAY_DEVICE info, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool EnumDisplaySettings(string device, int mode, ref DEVMODE info);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int ChangeDisplaySettingsEx(string device, ref DEVMODE info, nint hwnd, uint flags, nint param);
}
