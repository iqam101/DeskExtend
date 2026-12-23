using System.Runtime.InteropServices;

namespace DeskExtend.Core;

/// <summary>Finds phones and tablets that Windows sees but adb does not, because USB debugging is still off.</summary>
static class UsbDevices
{
    const string PortableDevices = "{eec5ad98-8080-425f-922a-dabf3de3f69a}";
    const uint ByClass = 0x200, Present = 0x100;

    public static string? FindPortable()
    {
        if (CM_Get_Device_ID_List_Size(out uint size, PortableDevices, ByClass | Present) != 0 || size < 2) return null;
        var buffer = new char[size];
        if (CM_Get_Device_ID_List(PortableDevices, buffer, size, ByClass | Present) != 0) return null;
        foreach (var id in new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            // Memory sticks are listed under SWD\, and Apple devices (vendor 05AC) connect through the browser instead.
            if (!id.StartsWith(@"USB\", StringComparison.OrdinalIgnoreCase) || id.Contains("VID_05AC", StringComparison.OrdinalIgnoreCase)) continue;
            return Name(id) ?? "Your device";
        }
        return null;
    }

    static string? Name(string id)
    {
        if (CM_Locate_DevNode(out uint node, id, 0) != 0) return null;
        foreach (uint property in new uint[] { 0x0D, 0x01 }) // friendly name, then description
        {
            var text = new char[256];
            uint bytes = 512;
            if (CM_Get_DevNode_Registry_Property(node, property, 0, text, ref bytes, 0) != 0) continue;
            var name = new string(text).TrimEnd('\0').Trim();
            if (name.Length > 0 && !name.Contains("MTP", StringComparison.OrdinalIgnoreCase)) return name;
        }
        return null;
    }

    [DllImport("cfgmgr32.dll", EntryPoint = "CM_Get_Device_ID_List_SizeW", CharSet = CharSet.Unicode)] static extern int CM_Get_Device_ID_List_Size(out uint size, string filter, uint flags);
    [DllImport("cfgmgr32.dll", EntryPoint = "CM_Get_Device_ID_ListW", CharSet = CharSet.Unicode)] static extern int CM_Get_Device_ID_List(string filter, [Out] char[] buffer, uint size, uint flags);
    [DllImport("cfgmgr32.dll", EntryPoint = "CM_Locate_DevNodeW", CharSet = CharSet.Unicode)] static extern int CM_Locate_DevNode(out uint node, string id, uint flags);
    [DllImport("cfgmgr32.dll", EntryPoint = "CM_Get_DevNode_Registry_PropertyW", CharSet = CharSet.Unicode)] static extern int CM_Get_DevNode_Registry_Property(uint node, uint property, nint type, [Out] char[] buffer, ref uint bytes, uint flags);
}
