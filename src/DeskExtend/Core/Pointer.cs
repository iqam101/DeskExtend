using System.Drawing;
using System.Runtime.InteropServices;

namespace DeskExtend.Core;

/// <summary>Turns touches from the tablet into mouse input on the shared screen.</summary>
sealed class Pointer(Func<Rectangle> screen)
{
    bool _down;

    public void Touch(int action, float x, float y)
    {
        if (!float.IsFinite(x) || !float.IsFinite(y)) return;
        var b = screen();
        if (b.IsEmpty) return;
        SetCursorPos(b.Left + (int)(Math.Clamp(x, 0, 1) * (b.Width - 1)), b.Top + (int)(Math.Clamp(y, 0, 1) * (b.Height - 1)));
        if (action == 2 && !_down) { _down = true; mouse_event(0x0002, 0, 0, 0, 0); }
        else if (action == 3) Release();
    }

    /// <summary>Lets go of the button, also when a tablet disconnects in the middle of a drag.</summary>
    public void Release()
    {
        if (!_down) return;
        _down = false;
        mouse_event(0x0004, 0, 0, 0, 0);
    }

    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern void mouse_event(uint flags, uint dx, uint dy, uint data, nuint extra);
}
