using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace DeskExtend.Core;

/// <summary>Records what the PC is playing and delivers it as 48 kHz stereo 16-bit, whatever the sound card uses.</summary>
sealed class SoundCapture(Action<byte[]> deliver) : IDisposable
{
    sealed class Loopback(MMDevice device) : WasapiCapture(device, false, 20)
    {
        protected override AudioClientStreamFlags GetAudioClientStreamFlags() => AudioClientStreamFlags.Loopback | base.GetAudioClientStreamFlags();
    }

    readonly object _gate = new();
    Loopback? _capture;
    string? _deviceId;
    Timer? _watch;
    double _position;
    float _lastL, _lastR;

    public void Start()
    {
        lock (_gate)
        {
            _watch ??= new Timer(_ => Check(), null, 2000, 2000);
            if (_capture == null) Open();
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            _watch?.Dispose();
            _watch = null;
            Close();
        }
    }

    /// <summary>Follows the user from speakers to headphones, and recovers when a device disappears.</summary>
    void Check()
    {
        lock (_gate)
        {
            if (_watch == null) return;
            try
            {
                using var devices = new MMDeviceEnumerator();
                string? id = null;
                if (devices.HasDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia))
                    using (var d = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)) id = d.ID;
                if (_capture != null && id == _deviceId && _capture.CaptureState != CaptureState.Stopped) return;
                Close();
                if (id != null) Open();
            }
            catch (Exception e) { Log.Write("Sound check failed: " + e.Message); }
        }
    }

    void Open()
    {
        try
        {
            using var devices = new MMDeviceEnumerator();
            var device = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            _deviceId = device.ID;
            _capture = new Loopback(device);
            _capture.DataAvailable += OnData;
            _position = 0;
            _capture.StartRecording();
        }
        catch (Exception e)
        {
            Log.Write("No sound to share: " + e.Message);
            Close();
        }
    }

    void Close()
    {
        var c = _capture;
        _capture = null;
        _deviceId = null;
        if (c == null) return;
        c.DataAvailable -= OnData;
        try { c.StopRecording(); c.Dispose(); } catch (Exception e) { Log.Write("Closing sound: " + e.Message); }
    }

    void OnData(object? sender, WaveInEventArgs e)
    {
        if (sender is not Loopback c || e.BytesRecorded == 0) return;
        var pcm = Convert(e.Buffer.AsSpan(0, e.BytesRecorded), c.WaveFormat);
        if (pcm.Length > 0) deliver(pcm);
    }

    byte[] Convert(ReadOnlySpan<byte> data, WaveFormat f)
    {
        int count = data.Length / f.BlockAlign, channels = f.Channels, bytes = f.BitsPerSample / 8;
        if (count == 0) return [];
        static float Sample(ReadOnlySpan<byte> d, int bytes) => bytes switch
        {
            4 => MemoryMarshal.Read<float>(d), // shared-mode sound is always float at 32 bits
            3 => ((d[0] << 8 | d[1] << 16 | d[2] << 24) >> 8) / 8388608f,
            _ => MemoryMarshal.Read<short>(d) / 32768f
        };
        double step = f.SampleRate / 48000.0;
        var output = new List<short>((int)(count / step + 2) * 2);
        for (int i = 0; i < count; i++)
        {
            var frame = data[(i * f.BlockAlign)..];
            float l = Sample(frame, bytes), r = channels > 1 ? Sample(frame[bytes..], bytes) : l;
            for (; _position < 1; _position += step)
            {
                output.Add(Short(_lastL + (l - _lastL) * (float)_position));
                output.Add(Short(_lastR + (r - _lastR) * (float)_position));
            }
            _position -= 1;
            _lastL = l; _lastR = r;
        }
        return MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(output)).ToArray();
        static short Short(float v) => (short)(Math.Clamp(v, -1f, 1f) * 32767);
    }

    public void Dispose() => Stop();
}
