using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;

namespace DeskExtend.Core;

sealed record Frame(byte[] Jpeg, int Width, int Height, int Sequence);

/// <summary>
/// One connected device. A single loop does all the writing, so sound and pictures can never be mixed up on the
/// wire. Only the newest picture waits; older ones are dropped. The device confirms each picture it has shown,
/// and at most two may be unconfirmed, which keeps the delay short on any cable.
/// </summary>
abstract class Client : IDisposable
{
    const int MaxInFlight = 2, MaxQueuedSound = 12;
    static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(5);

    readonly ConcurrentQueue<byte[]> _sound = new();
    readonly SemaphoreSlim _wake = new(0, 1);
    readonly ConcurrentQueue<long> _sentAt = new();
    readonly StreamServer _server;
    Frame? _next;
    volatile bool _confirms;
    long _lastConfirm;

    protected Client(StreamServer server) => _server = server;

    /// <summary>True when a new picture would be sent right away.</summary>
    public bool Ready
    {
        get
        {
            if (Volatile.Read(ref _next) != null) return false;
            if (!_confirms || _sentAt.Count < MaxInFlight) return true;
            if (Environment.TickCount64 - Interlocked.Read(ref _lastConfirm) < 2000) return false;
            _sentAt.Clear(); // a confirmation went missing: carry on rather than freeze
            return true;
        }
    }

    public void Offer(Frame frame) { Interlocked.Exchange(ref _next, frame); Wake(); }

    public void OfferSound(byte[] pcm)
    {
        while (_sound.Count >= MaxQueuedSound) _sound.TryDequeue(out _);
        _sound.Enqueue(pcm);
        Wake();
    }

    void Wake() { try { _wake.Release(); } catch (SemaphoreFullException) { } catch (ObjectDisposedException) { } }

    public async Task RunAsync(CancellationToken stop)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(stop);
        try
        {
            var done = await Task.WhenAny(SendLoop(cts.Token), ReceiveLoop(cts.Token));
            cts.Cancel();
            await done;
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or WebSocketException or ObjectDisposedException or EndOfStreamException)
        {
            if (!stop.IsCancellationRequested) Log.Write("Device disconnected: " + e.Message);
        }
    }

    async Task SendLoop(CancellationToken ct)
    {
        while (true)
        {
            bool signalled = await _wake.WaitAsync(2000, ct);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(WriteTimeout);
            if (!signalled) { await SendSound([], limit.Token); continue; } // lets both ends notice a dead link
            while (_sound.TryDequeue(out var pcm))
            {
                await SendSound(pcm, limit.Token);
                _server.CountBytes(pcm.Length);
            }
            if (Interlocked.Exchange(ref _next, null) is { } frame)
            {
                _sentAt.Enqueue(Stopwatch.GetTimestamp());
                if (!_confirms) while (_sentAt.Count > 64) _sentAt.TryDequeue(out _);
                await SendFrame(frame, limit.Token);
                _server.CountFrame(frame.Jpeg.Length);
                _server.ClientReady();
            }
        }
    }

    protected void Handle(int action, float x, float y)
    {
        if (action != 9) { _server.Pointer.Touch(action, x, y); return; }
        _confirms = true;
        Interlocked.Exchange(ref _lastConfirm, Environment.TickCount64);
        if (_sentAt.TryDequeue(out var sent)) _server.CountDelay(Stopwatch.GetElapsedTime(sent).TotalMilliseconds);
        _server.ClientReady();
    }

    protected abstract Task SendFrame(Frame f, CancellationToken ct);
    protected abstract Task SendSound(byte[] pcm, CancellationToken ct);
    protected abstract Task ReceiveLoop(CancellationToken ct);
    public virtual void Dispose() => _wake.Dispose();
}

/// <summary>The Android app: "SCRN" and "AUDI" packets over the USB tunnel, big-endian numbers.</summary>
sealed class TabletClient(StreamServer server, TcpClient tcp) : Client(server)
{
    readonly NetworkStream _stream = tcp.GetStream();

    protected override async Task SendFrame(Frame f, CancellationToken ct)
    {
        var head = new byte[16];
        "SCRN"u8.CopyTo(head);
        BinaryPrimitives.WriteInt32BigEndian(head.AsSpan(4), f.Jpeg.Length);
        BinaryPrimitives.WriteInt32BigEndian(head.AsSpan(8), f.Width);
        BinaryPrimitives.WriteInt32BigEndian(head.AsSpan(12), f.Height);
        await _stream.WriteAsync(head, ct);
        await _stream.WriteAsync(f.Jpeg, ct);
    }

    protected override async Task SendSound(byte[] pcm, CancellationToken ct)
    {
        var packet = new byte[8 + pcm.Length];
        "AUDI"u8.CopyTo(packet);
        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(4), pcm.Length);
        pcm.CopyTo(packet, 8);
        await _stream.WriteAsync(packet, ct);
    }

    protected override async Task ReceiveLoop(CancellationToken ct)
    {
        var p = new byte[13];
        while (true)
        {
            await _stream.ReadExactlyAsync(p, ct);
            Handle(p[0], BinaryPrimitives.ReadSingleBigEndian(p.AsSpan(1)), BinaryPrimitives.ReadSingleBigEndian(p.AsSpan(5)));
        }
    }

    public override void Dispose() { base.Dispose(); tcp.Dispose(); }
}

/// <summary>iPhone, iPad or any browser: a WebSocket whose messages start with 0 (alive), 1 (picture) or 2 (sound).</summary>
sealed class WebClient(StreamServer server, TcpClient tcp, WebSocket socket) : Client(server)
{
    static readonly byte[] Picture = [1], Sound = [2], Alive = [0];

    protected override async Task SendFrame(Frame f, CancellationToken ct)
    {
        await socket.SendAsync(Picture, WebSocketMessageType.Binary, false, ct);
        await socket.SendAsync(f.Jpeg, WebSocketMessageType.Binary, true, ct);
    }

    protected override async Task SendSound(byte[] pcm, CancellationToken ct)
    {
        if (pcm.Length == 0) { await socket.SendAsync(Alive, WebSocketMessageType.Binary, true, ct); return; }
        await socket.SendAsync(Sound, WebSocketMessageType.Binary, false, ct);
        await socket.SendAsync(pcm, WebSocketMessageType.Binary, true, ct);
    }

    protected override async Task ReceiveLoop(CancellationToken ct)
    {
        var buffer = new byte[256];
        while (true)
        {
            var r = await socket.ReceiveAsync(buffer.AsMemory(), ct);
            if (r.MessageType == WebSocketMessageType.Close) return;
            if (!r.EndOfMessage) throw new IOException("oversized message");
            try
            {
                using var j = JsonDocument.Parse(buffer.AsMemory(0, r.Count));
                var e = j.RootElement;
                Handle(e.GetProperty("a").GetInt32(), e.GetProperty("x").GetSingle(), e.GetProperty("y").GetSingle());
            }
            catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException) { }
        }
    }

    public override void Dispose() { base.Dispose(); socket.Dispose(); tcp.Dispose(); }
}
