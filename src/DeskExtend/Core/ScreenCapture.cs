using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace DeskExtend.Core;

/// <summary>
/// Reads one screen, scales it and compresses it. Uses the graphics card (desktop duplication), which also
/// reports whether anything changed. Falls back to plain GDI where duplication is unavailable.
/// Used from a single thread.
/// </summary>
sealed class ScreenCapture : IDisposable
{
    readonly DisplayInfo _display;
    readonly int _w, _h;
    readonly nint _dc, _dib, _oldBitmap, _bits;
    readonly Bitmap _bitmap;
    readonly MemoryStream _jpeg = new(512 * 1024);
    readonly ImageCodecInfo _codec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
    Gpu? _gpu;
    long _nextGdi;

    public int Width => _w;
    public int Height => _h;
    public bool UsesGpu => _gpu != null;

    public ScreenCapture(DisplayInfo display, int longestSide)
    {
        _display = display;
        double scale = Math.Min(1.0, longestSide / (double)Math.Max(display.Bounds.Width, display.Bounds.Height));
        _w = Math.Max(2, (int)(display.Bounds.Width * scale) & ~1);
        _h = Math.Max(2, (int)(display.Bounds.Height * scale) & ~1);

        var info = new BITMAPINFOHEADER { biSize = 40, biWidth = _w, biHeight = -_h, biPlanes = 1, biBitCount = 32 };
        _dc = CreateCompatibleDC(0);
        _dib = CreateDIBSection(_dc, ref info, 0, out _bits, 0, 0);
        if (_dib == 0) { DeleteDC(_dc); throw new InvalidOperationException("Windows could not create the frame buffer."); }
        _oldBitmap = SelectObject(_dc, _dib);
        _bitmap = new Bitmap(_w, _h, _w * 4, PixelFormat.Format32bppRgb, _bits);

        try { _gpu = new Gpu(display.Device, _w, _h); }
        catch (Exception e) { Log.Write($"GPU capture unavailable for {display.Device}, using GDI: {e.Message}"); }
    }

    /// <summary>Waits up to <paramref name="timeoutMs"/> for the screen to change. Throws if the capture was lost.</summary>
    public bool WaitForChange(int timeoutMs)
    {
        if (_gpu != null) return _gpu.Acquire(timeoutMs);
        long wait = _nextGdi - Environment.TickCount64;
        if (wait > 0) Thread.Sleep((int)Math.Min(wait, 33));
        _nextGdi = Environment.TickCount64 + 33;
        return true;
    }

    /// <summary>Compresses the most recent picture, with the mouse pointer drawn in.</summary>
    public ArraySegment<byte> Encode(int quality)
    {
        var b = _display.Bounds;
        if (_gpu != null) _gpu.ReadInto(_bits, _w * 4);
        else
        {
            nint screen = GetDC(0);
            SetStretchBltMode(_dc, 4);
            bool ok = StretchBlt(_dc, 0, 0, _w, _h, screen, b.Left, b.Top, b.Width, b.Height, 0x00CC0020 | 0x40000000);
            ReleaseDC(0, screen);
            if (!ok) throw new InvalidOperationException("Windows refused to copy the screen.");
        }
        DrawPointer();
        GdiFlush();

        _jpeg.SetLength(0);
        using var p = new EncoderParameters(1);
        p.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)quality);
        _bitmap.Save(_jpeg, _codec, p);
        return new ArraySegment<byte>(_jpeg.GetBuffer(), 0, (int)_jpeg.Length);
    }

    void DrawPointer()
    {
        var ci = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
        if (!GetCursorInfo(ref ci) || (ci.flags & 1) == 0 || !_display.Bounds.Contains(ci.x, ci.y)) return;
        if (!GetIconInfo(ci.hCursor, out var icon)) return;
        if (icon.hbmMask != 0) DeleteObject(icon.hbmMask);
        if (icon.hbmColor != 0) DeleteObject(icon.hbmColor);
        double s = _w / (double)_display.Bounds.Width;
        DrawIconEx(_dc, (int)((ci.x - _display.Bounds.Left) * s) - icon.xHotspot, (int)((ci.y - _display.Bounds.Top) * s) - icon.yHotspot,
            ci.hCursor, 0, 0, 0, 0, 3);
    }

    public void Dispose()
    {
        _gpu?.Dispose();
        _gpu = null;
        _bitmap.Dispose();
        SelectObject(_dc, _oldBitmap);
        DeleteObject(_dib);
        DeleteDC(_dc);
    }

    sealed class Gpu : IDisposable
    {
        const string Shader = """
            Texture2D t : register(t0); SamplerState s : register(s0);
            struct V { float4 p : SV_Position; float2 uv : TEXCOORD; };
            V vs(uint i : SV_VertexID) { V o; o.uv = float2((i << 1) & 2, i & 2); o.p = float4(o.uv * float2(2, -2) + float2(-1, 1), 0, 1); return o; }
            float4 ps(V v) : SV_Target { return float4(t.Sample(s, v.uv).rgb, 1); }
            """;

        readonly List<IDisposable> _owned = [];
        readonly ID3D11DeviceContext _ctx;
        readonly IDXGIOutputDuplication _dup;
        readonly ID3D11Texture2D _source, _target, _staging;
        readonly int _h;
        bool _hasPicture;

        public Gpu(string deviceName, int w, int h)
        {
            _h = h;
            try
            {
                var (adapter, output) = Find(deviceName);
                Own(adapter); Own(output);
                if (output.Description.Rotation is not (ModeRotation.Identity or ModeRotation.Unspecified))
                    throw new NotSupportedException("rotated screen");

                D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport,
                    [FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0], out ID3D11Device? device, out ID3D11DeviceContext? ctx).CheckError();
                Own(device!); _ctx = Own(ctx!);
                _dup = Own(output.DuplicateOutput(device!));

                var mode = _dup.Description.ModeDescription;
                _source = Own(device!.CreateTexture2D(Desc((int)mode.Width, (int)mode.Height, BindFlags.ShaderResource)));
                _target = Own(device.CreateTexture2D(Desc(w, h, BindFlags.RenderTarget)));
                var sd = Desc(w, h, BindFlags.None);
                sd.Usage = ResourceUsage.Staging;
                sd.CPUAccessFlags = CpuAccessFlags.Read;
                _staging = Own(device.CreateTexture2D(sd));

                var vs = Compiler.Compile(Shader, "vs", "", "vs_4_0");
                var ps = Compiler.Compile(Shader, "ps", "", "ps_4_0");
                _ctx.VSSetShader(Own(device.CreateVertexShader(vs.Span)));
                _ctx.PSSetShader(Own(device.CreatePixelShader(ps.Span)));
                _ctx.PSSetShaderResource(0, Own(device.CreateShaderResourceView(_source)));
                _ctx.PSSetSampler(0, Own(device.CreateSamplerState(new SamplerDescription(Filter.MinMagMipLinear,
                    TextureAddressMode.Clamp, TextureAddressMode.Clamp, TextureAddressMode.Clamp))));
                _ctx.OMSetRenderTargets(Own(device.CreateRenderTargetView(_target)));
                _ctx.RSSetViewport(new Viewport(0, 0, w, h));
                _ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            }
            catch { Dispose(); throw; }
        }

        static Texture2DDescription Desc(int w, int h, BindFlags bind) => new()
        {
            Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1, Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default, BindFlags = bind
        };

        static (IDXGIAdapter1, IDXGIOutput1) Find(string deviceName)
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (uint a = 0; factory.EnumAdapters1(a, out var adapter).Success; a++)
            {
                for (uint o = 0; adapter.EnumOutputs(o, out var output).Success; o++)
                    using (output)
                        if (output.Description.DeviceName == deviceName) return (adapter, output.QueryInterface<IDXGIOutput1>());
                adapter.Dispose();
            }
            throw new InvalidOperationException("screen not found on any graphics card");
        }

        public bool Acquire(int timeoutMs)
        {
            var r = _dup.AcquireNextFrame((uint)timeoutMs, out var info, out var resource);
            if (r == Vortice.DXGI.ResultCode.WaitTimeout) return false;
            r.CheckError(); // access lost: the caller makes a new capture
            try
            {
                if (info.LastPresentTime != 0 || !_hasPicture)
                {
                    using var tex = resource.QueryInterface<ID3D11Texture2D>();
                    _ctx.CopyResource(_source, tex);
                    _hasPicture = true;
                    return true;
                }
                return info.LastMouseUpdateTime != 0;
            }
            finally
            {
                resource.Dispose();
                _dup.ReleaseFrame();
            }
        }

        public unsafe void ReadInto(nint destination, int stride)
        {
            _ctx.Draw(3, 0);
            _ctx.CopyResource(_staging, _target);
            var map = _ctx.Map(_staging, 0, MapMode.Read);
            try
            {
                for (int y = 0; y < _h; y++)
                    Buffer.MemoryCopy((byte*)map.DataPointer + (long)y * map.RowPitch, (byte*)destination + (long)y * stride, stride, stride);
            }
            finally { _ctx.Unmap(_staging, 0); }
        }

        T Own<T>(T item) where T : IDisposable { _owned.Add(item); return item; }

        public void Dispose()
        {
            for (int i = _owned.Count - 1; i >= 0; i--) _owned[i].Dispose();
            _owned.Clear();
        }
    }

    [StructLayout(LayoutKind.Sequential)] struct BITMAPINFOHEADER { public int biSize, biWidth, biHeight; public short biPlanes, biBitCount; public int biCompression, biSizeImage, biXPels, biYPels, biClrUsed, biClrImportant; int _pad; }
    [StructLayout(LayoutKind.Sequential)] struct CURSORINFO { public int cbSize, flags; public nint hCursor; public int x, y; }
    [StructLayout(LayoutKind.Sequential)] struct ICONINFO { public int fIcon, xHotspot, yHotspot; public nint hbmMask, hbmColor; }

    [DllImport("gdi32.dll")] static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] static extern nint CreateDIBSection(nint dc, ref BITMAPINFOHEADER info, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll")] static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] static extern bool GdiFlush();
    [DllImport("gdi32.dll")] static extern int SetStretchBltMode(nint dc, int mode);
    [DllImport("gdi32.dll")] static extern bool StretchBlt(nint dst, int x, int y, int w, int h, nint src, int sx, int sy, int sw, int sh, uint rop);
    [DllImport("user32.dll")] static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(nint hwnd, nint dc);
    [DllImport("user32.dll")] static extern bool GetCursorInfo(ref CURSORINFO info);
    [DllImport("user32.dll")] static extern bool GetIconInfo(nint icon, out ICONINFO info);
    [DllImport("user32.dll")] static extern bool DrawIconEx(nint dc, int x, int y, nint icon, int w, int h, uint step, nint brush, uint flags);
}
