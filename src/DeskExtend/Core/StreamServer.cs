using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace DeskExtend.Core;

readonly record struct Stats(int Clients, double Fps, double MegabytesPerSecond, double? DelayMs);

/// <summary>Accepts devices, captures the chosen screen while anyone is watching, and hands out the frames.</summary>
sealed class StreamServer : IDisposable
{
    public const int TabletPort = 59150, WebPort = 59151;

    readonly Settings _settings;
    readonly List<Client> _clients = [];
    readonly AutoResetEvent _wake = new(false);
    readonly SoundCapture _sound;
    CancellationTokenSource? _stop, _webStop;
    Thread? _thread;
    volatile DisplayInfo? _display;
    volatile Frame? _latest;
    volatile bool _force;
    int _sequence, _frames;
    long _bytes, _statsAt = Stopwatch.GetTimestamp();
    readonly object _delayGate = new();
    double _delaySum; int _delayCount;

    public Pointer Pointer { get; }
    public event Action? ClientsChanged;
    public bool Running => _stop != null;
    public Frame? Latest => _latest;
    public int ClientCount { get { lock (_clients) return _clients.Count; } }
    public DisplayInfo? Display { get => _display; set { _display = value; _force = true; _wake.Set(); } }

    public StreamServer(Settings settings)
    {
        _settings = settings;
        Pointer = new Pointer(() => _display?.Bounds ?? Rectangle.Empty);
        _sound = new SoundCapture(pcm => { lock (_clients) foreach (var c in _clients) c.OfferSound(pcm); });
    }

    /// <summary>Starts listening. Throws a SocketException if another program holds the port.</summary>
    public void Start()
    {
        if (Running) return;
        // Loopback only: the tablet arrives through the USB tunnel, so nothing on the network can reach this port.
        var listener = Listen(IPAddress.Loopback, TabletPort);
        _stop = new CancellationTokenSource();
        var ct = _stop.Token;
        _ = Accept(listener, tcp => Serve(new TabletClient(this, tcp), ct), ct);
        _thread = new Thread(() => CaptureLoop(ct)) { IsBackground = true, Name = "Capture", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
        if (_settings.WebEnabled)
            try { StartWeb(); } catch (SocketException e) { Log.Write("Browser port unavailable: " + e.Message); }
    }

    public void StartWeb()
    {
        if (_stop == null || _webStop != null) return;
        var listener = Listen(IPAddress.Any, WebPort);
        _webStop = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        var ct = _webStop.Token;
        _ = Accept(listener, tcp => HandleWeb(tcp, ct), ct);
    }

    public void StopWeb() { _webStop?.Cancel(); _webStop = null; }

    public void Stop()
    {
        if (_stop == null) return;
        StopWeb();
        _stop.Cancel();
        _stop = null;
        _wake.Set();
        _thread?.Join(1500);
        _sound.Stop();
        Pointer.Release();
        _latest = null;
    }

    static TcpListener Listen(IPAddress address, int port)
    {
        var l = new TcpListener(address, port) { ExclusiveAddressUse = true };
        l.Start();
        return l;
    }

    static async Task Accept(TcpListener listener, Func<TcpClient, Task> serve, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                TcpClient tcp;
                try { tcp = await listener.AcceptTcpClientAsync(ct); }
                catch (SocketException e) { Log.Write("Accept failed: " + e.Message); await Task.Delay(100, ct); continue; }
                tcp.NoDelay = true;
                tcp.SendBufferSize = 64 * 1024;
                _ = Task.Run(async () =>
                {
                    using (tcp)
                        try { await serve(tcp); }
                        catch (Exception e) { Log.Write("Connection ended: " + e.Message); }
                }, CancellationToken.None);
            }
        }
        catch (OperationCanceledException) { }
        finally { listener.Stop(); }
    }

    async Task Serve(Client client, CancellationToken ct)
    {
        using (client)
        {
            if (_latest is { } f) client.Offer(f);
            lock (_clients) _clients.Add(client);
            _force = true;
            _wake.Set();
            if (_settings.Sound) _sound.Start();
            ClientsChanged?.Invoke();
            try { await client.RunAsync(ct); }
            finally
            {
                int left;
                lock (_clients) { _clients.Remove(client); left = _clients.Count; }
                Pointer.Release();
                if (left == 0) _sound.Stop();
                ClientsChanged?.Invoke();
            }
        }
    }

    public void SettingsChanged()
    {
        if (_settings.Sound && ClientCount > 0) _sound.Start(); else _sound.Stop();
        _force = true;
        _wake.Set();
    }

    // ---- Browser clients -------------------------------------------------------------------------------------

    async Task HandleWeb(TcpClient tcp, CancellationToken ct)
    {
        var stream = tcp.GetStream();
        string request;
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            limit.CancelAfter(5000);
            request = await ReadRequest(stream, limit.Token);
        }
        var lines = request.Split("\r\n");
        var target = lines[0].Split(' ') is { Length: >= 2 } parts ? parts[1] : "/";
        string? Header(string name) => lines.Skip(1).FirstOrDefault(l => l.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase))?[(name.Length + 1)..].Trim();

        // The key is in the QR code. Without it nobody on the network, and no web page, can see or control the PC.
        int k = target.IndexOf("k=", StringComparison.Ordinal);
        bool allowed = k > 0 && CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(target[(k + 2)..].Split('&')[0]), Encoding.UTF8.GetBytes(_settings.WebKey));

        if (!allowed)
        {
            await Respond(stream, target.StartsWith("/favicon") ? "404 Not Found" : "403 Forbidden",
                "<!doctype html><meta name=viewport content='width=device-width'><body style='font:18px system-ui;padding:2em'>Scan the QR code in DeskExtend on your PC to connect.", ct);
            return;
        }
        if (Header("Sec-WebSocket-Key") is { } key && target.StartsWith("/ws"))
        {
            var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"), ct);
            var ws = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions { IsServer = true, KeepAliveInterval = TimeSpan.FromSeconds(5) });
            await Serve(new WebClient(this, tcp, ws), ct);
            return;
        }
        using var page = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream("receiver.html")!);
        await Respond(stream, "200 OK", await page.ReadToEndAsync(ct), ct);
    }

    static async Task<string> ReadRequest(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        int n = 0;
        while (n < buffer.Length)
        {
            int r = await stream.ReadAsync(buffer.AsMemory(n), ct);
            if (r == 0) throw new IOException("closed before a request arrived");
            n += r;
            if (buffer.AsSpan(0, n).IndexOf("\r\n\r\n"u8) >= 0) return Encoding.ASCII.GetString(buffer, 0, n);
        }
        throw new IOException("request too large");
    }

    static async Task Respond(NetworkStream stream, string status, string html, CancellationToken ct)
    {
        var body = Encoding.UTF8.GetBytes(html);
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\n" +
            "Cache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nConnection: close\r\n\r\n"), ct);
        await stream.WriteAsync(body, ct);
    }

    /// <summary>The address a phone should open: the iPhone USB hotspot first, then the network with internet.</summary>
    public string WebAddress()
    {
        string ip = "127.0.0.1"; int best = -1;
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            var p = nic.GetIPProperties();
            bool gateway = p.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
            bool unreal = nic.Description.Contains("Virtual", StringComparison.OrdinalIgnoreCase);
            foreach (var a in p.UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork))
            {
                var s = a.Address.ToString();
                int score = s.StartsWith("172.20.10.") ? 9 : s.StartsWith("169.254.") ? 0 : (gateway ? 4 : 1) - (unreal ? 1 : 0);
                if (score > best) { best = score; ip = s; }
            }
        }
        return $"http://{ip}:{WebPort}/?k={_settings.WebKey}";
    }

    // ---- Capture ---------------------------------------------------------------------------------------------

    static (int Side, int Quality) Profile(Quality q) => q switch
    {
        Quality.Smooth => (1280, 60),
        Quality.Balanced => (1600, 72),
        _ => (2560, 82)
    };

    void CaptureLoop(CancellationToken ct)
    {
        ScreenCapture? capture = null;
        (DisplayInfo?, Quality) current = default;
        bool dirty = false, refined = true;
        long lastChange = 0, lastSent = 0;
        string? lastError = null;
        timeBeginPeriod(1);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var display = _display;
                if (display == null || ClientCount == 0)
                {
                    capture?.Dispose();
                    capture = null;
                    _wake.WaitOne(500);
                    continue;
                }
                try
                {
                    var wanted = (display, _settings.Quality);
                    var (side, quality) = Profile(wanted.Quality);
                    if (capture == null || current != wanted)
                    {
                        capture?.Dispose();
                        capture = null;
                        capture = new ScreenCapture(display, side);
                        current = wanted;
                        Log.Write($"Capturing {display.Label} at {capture.Width}x{capture.Height}, {(capture.UsesGpu ? "GPU" : "GDI")}");
                    }
                    long now = Environment.TickCount64;
                    if (capture.WaitForChange(dirty ? 0 : 50)) { dirty = true; refined = false; lastChange = now; }
                    if (_force) { _force = false; dirty = true; }

                    if (dirty)
                    {
                        if (!AnyReady()) { _wake.WaitOne(4); continue; }
                        double since = Stopwatch.GetElapsedTime(lastSent).TotalMilliseconds;
                        if (since < 15) { Thread.Sleep(Math.Max(1, (int)(15 - since))); continue; }
                        lastSent = Stopwatch.GetTimestamp();
                        dirty = false;
                        Publish(capture, quality);
                    }
                    else if (!refined && now - lastChange > 250 && capture.UsesGpu && AnyReady())
                    {
                        refined = true; // the picture came to rest: send it once more, crisp enough for small text
                        Publish(capture, 92);
                    }
                    lastError = null;
                }
                catch (Exception e)
                {
                    // Normal when a resolution changes, a full-screen game starts or Windows shows its secure desktop.
                    if (e.Message != lastError) Log.Write("Capture restarts: " + e.Message);
                    lastError = e.Message;
                    capture?.Dispose();
                    capture = null;
                    dirty = true;
                    ct.WaitHandle.WaitOne(150);
                }
            }
        }
        finally { capture?.Dispose(); timeEndPeriod(1); }
    }

    bool AnyReady() { lock (_clients) return _clients.Any(c => c.Ready); }

    void Publish(ScreenCapture capture, int quality)
    {
        var jpeg = capture.Encode(quality);
        var frame = new Frame(jpeg.ToArray(), capture.Width, capture.Height, ++_sequence);
        _latest = frame;
        lock (_clients) foreach (var c in _clients) c.Offer(frame);
    }

    // ---- Numbers ---------------------------------------------------------------------------------------------

    public void ClientReady() => _wake.Set();
    public void CountBytes(int n) => Interlocked.Add(ref _bytes, n);
    public void CountFrame(int n) { Interlocked.Increment(ref _frames); CountBytes(n); }
    public void CountDelay(double ms) { lock (_delayGate) { _delaySum += ms; _delayCount++; } }

    /// <summary>Averages since the previous call.</summary>
    public Stats TakeStats()
    {
        double seconds = Math.Max(0.001, Stopwatch.GetElapsedTime(_statsAt).TotalSeconds);
        _statsAt = Stopwatch.GetTimestamp();
        double? delay;
        lock (_delayGate) { delay = _delayCount > 0 ? _delaySum / _delayCount : null; _delaySum = 0; _delayCount = 0; }
        int clients = Math.Max(1, ClientCount);
        return new(ClientCount, Interlocked.Exchange(ref _frames, 0) / seconds / clients,
            Interlocked.Exchange(ref _bytes, 0) / seconds / 1048576, delay);
    }

    public void Dispose() { Stop(); _sound.Dispose(); }

    [System.Runtime.InteropServices.DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint ms);
    [System.Runtime.InteropServices.DllImport("winmm.dll")] static extern uint timeEndPeriod(uint ms);
}
