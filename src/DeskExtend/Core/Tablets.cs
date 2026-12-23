using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace DeskExtend.Core;

enum TabletState { None, NeedsPermission, NotInstalled, Outdated, Ready }

sealed record Tablet(string Serial, string Name, TabletState State);

/// <summary>Watches the USB port for Android devices and keeps the tunnel to each of them open.</summary>
sealed class Tablets(StreamServer server, Settings settings) : IDisposable
{
    public const int AppVersion = 2; // versionCode of the bundled APK
    const string Package = "com.deskextend.app";

    readonly CancellationTokenSource _stop = new();
    readonly Dictionary<string, Tablet> _known = [];
    readonly SemaphoreSlim _refresh = new(0, 1);
    bool _ownServer;
    int _busy;
    readonly HashSet<string> _tried = []; // set up automatically once per connection
    volatile string? _recheck;

    public Tablet? Current { get; private set; }
    public string? AppleDevice { get; private set; }
    /// <summary>A phone or tablet that is plugged in but has USB debugging turned off.</summary>
    public string? LockedDevice { get; private set; }
    public bool SettingUp => Volatile.Read(ref _busy) != 0;
    public string? Problem { get; private set; }
    public event Action? Changed;

    public void Start() => _ = Task.Run(Watch);

    async Task Watch()
    {
        var ct = _stop.Token;
        try { Paths.UnpackTools(); }
        catch (Exception e) { Log.Write("Could not unpack the USB tools: " + e); }

        for (int tick = 0; !ct.IsCancellationRequested; tick++)
        {
            try
            {
                if (Volatile.Read(ref _busy) == 0) await Poll(tick, ct);
                if (tick % 4 == 0) SetOthers(await FindApple(), UsbDevices.FindPortable());
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception e) { Log.Write("USB check failed: " + e.Message); }
            try { await _refresh.WaitAsync(1500, ct); } catch (OperationCanceledException) { return; }
        }
    }

    async Task Poll(int tick, CancellationToken ct)
    {
        string? list = await Ask("host:devices", ct);
        if (list == null)
        {
            // No redirected output here: the adb background process would keep the pipe open and block us.
            _ownServer = true;
            using var p = Process.Start(new ProcessStartInfo(Paths.Adb, "start-server") { CreateNoWindow = true, UseShellExecute = false });
            if (p != null) await p.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(15), ct);
            list = await Ask("host:devices", ct) ?? "";
        }

        var devices = list.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split('\t')).Where(p => p.Length == 2)
            .Select(p => (Serial: p[0], State: p[1].Trim())).ToList();
        if (_recheck is { } again) { _known.Remove(again); _recheck = null; }
        _tried.IntersectWith(devices.Select(d => d.Serial));
        foreach (var gone in _known.Keys.Except(devices.Select(d => d.Serial)).ToList()) _known.Remove(gone);

        foreach (var (serial, state) in devices)
        {
            _known.TryGetValue(serial, out var before);
            if (state == "unauthorized") _known[serial] = new(serial, "Android tablet", TabletState.NeedsPermission);
            else if (state != "device") _known.Remove(serial); // offline or still starting
            else if (before == null || before.State == TabletState.NeedsPermission)
            {
                if (await Inspect(serial, ct) is not { } tablet) continue; // still starting up
                _known[serial] = tablet;
                await Tunnel(serial, ct);
                if (tablet.State == TabletState.Ready && settings.AutoOpen && server.Running) await OpenApp(serial, ct);
            }
            else if (tick % 3 == 0 && server.ClientCount == 0) await Tunnel(serial, ct); // survives an adb restart
        }

        var now = _known.Values.OrderByDescending(t => t.State).FirstOrDefault();
        if (now != Current)
        {
            if (now?.Serial != Current?.Serial) Problem = null;
            Current = now;
            Changed?.Invoke();
        }

        if (settings.AutoOpen && server.Running && now is { State: TabletState.NotInstalled or TabletState.Outdated } && _tried.Add(now.Serial))
            await SetUp(now);
    }

    async Task<Tablet?> Inspect(string serial, CancellationToken ct)
    {
        var (_, text) = await Adb(ct, 8, "-s", serial, "shell",
            $"echo boot=$(getprop sys.boot_completed); getprop ro.product.manufacturer; getprop ro.product.model; dumpsys package {Package} | grep versionCode");
        if (!text.Contains("boot=1")) return null;
        text = text[(text.IndexOf("boot=1") + 6)..];
        var lines = text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        string maker = lines.ElementAtOrDefault(0) ?? "", model = lines.ElementAtOrDefault(1) ?? "Android tablet";
        string name = maker.Length == 0 || model.StartsWith(maker, StringComparison.OrdinalIgnoreCase) ? model
            : CultureInfo.InvariantCulture.TextInfo.ToTitleCase(maker.ToLowerInvariant()) + " " + model;
        var version = Regex.Match(text, @"versionCode=(\d+)");
        return new(serial, name, !version.Success ? TabletState.NotInstalled
            : int.Parse(version.Groups[1].Value) < AppVersion ? TabletState.Outdated : TabletState.Ready);
    }

    static Task Tunnel(string serial, CancellationToken ct) =>
        Adb(ct, 5, "-s", serial, "reverse", $"tcp:{StreamServer.TabletPort}", $"tcp:{StreamServer.TabletPort}");

    static Task OpenApp(string serial, CancellationToken ct) =>
        Adb(ct, 8, "-s", serial, "shell", "am", "start", "-n", $"{Package}/.MainActivity");

    /// <summary>Installs or updates the tablet app if needed, then opens it. Sets Problem if it went wrong.</summary>
    public async Task SetUp(Tablet tablet)
    {
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return;
        Problem = null;
        Changed?.Invoke();
        try { Problem = await InstallAndOpen(tablet); }
        finally
        {
            _recheck = tablet.Serial;
            Volatile.Write(ref _busy, 0);
            Changed?.Invoke();
            try { _refresh.Release(); } catch (SemaphoreFullException) { }
        }
    }

    async Task<string?> InstallAndOpen(Tablet tablet)
    {
        try
        {
            var ct = _stop.Token;
            if (tablet.State != TabletState.Ready)
            {
                Log.Write("Installing the tablet app on " + tablet.Name);
                var (code, text) = await Adb(ct, 120, "-s", tablet.Serial, "install", "-r", Paths.Apk);
                if (text.Contains("UPDATE_INCOMPATIBLE"))
                {
                    await Adb(ct, 30, "-s", tablet.Serial, "uninstall", Package); // an older copy signed with another key
                    (code, text) = await Adb(ct, 120, "-s", tablet.Serial, "install", Paths.Apk);
                }
                if (code != 0 || !text.Contains("Success"))
                {
                    Log.Write("Install failed: " + text);
                    return text.Contains("USER_RESTRICTED") || text.Contains("ABORTED")
                        ? "The tablet blocked the install. Allow installs over USB in Developer options, then try again."
                        : "The tablet app could not be installed. Unlock the tablet, check the cable and try again.";
                }
                Log.Write("Tablet app installed");
            }
            await Tunnel(tablet.Serial, ct);
            await OpenApp(tablet.Serial, ct);
            return null;
        }
        catch (Exception e)
        {
            Log.Write("Setting up the tablet failed: " + e);
            return "The tablet stopped responding. Unplug it, plug it back in and try again.";
        }
    }

    /// <summary>Talks to the adb server directly, which is far cheaper than starting adb.exe every time.</summary>
    static async Task<string?> Ask(string request, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(3000);
        try
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, 5037, limit.Token);
            var s = tcp.GetStream();
            await s.WriteAsync(Encoding.ASCII.GetBytes($"{request.Length:x4}{request}"), limit.Token);
            var head = new byte[8];
            await s.ReadExactlyAsync(head, limit.Token);
            if (Encoding.ASCII.GetString(head, 0, 4) != "OKAY") return "";
            var body = new byte[System.Convert.ToInt32(Encoding.ASCII.GetString(head, 4, 4), 16)];
            await s.ReadExactlyAsync(body, limit.Token);
            return Encoding.UTF8.GetString(body);
        }
        catch (Exception e) when (e is SocketException or IOException || (e is OperationCanceledException && !ct.IsCancellationRequested)) { return null; }
    }

    static async Task<(int Code, string Text)> Adb(CancellationToken ct, int seconds, params string[] args)
    {
        var info = new ProcessStartInfo(Paths.Adb) { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) info.ArgumentList.Add(a);
        using var p = Process.Start(info) ?? throw new InvalidOperationException("adb did not start");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(seconds));
        try
        {
            var output = p.StandardOutput.ReadToEndAsync(limit.Token);
            var error = p.StandardError.ReadToEndAsync(limit.Token);
            await p.WaitForExitAsync(limit.Token);
            return (p.ExitCode, await output + await error);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(); } catch (InvalidOperationException) { }
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException($"adb {args.ElementAtOrDefault(2)} took too long");
        }
    }

    void SetOthers(string? apple, string? locked)
    {
        if (apple == AppleDevice && locked == LockedDevice) return;
        (AppleDevice, LockedDevice) = (apple, locked);
        Changed?.Invoke();
    }

    /// <summary>Asks Apple's own USB service, if iTunes or Apple Devices is installed, whether an iPhone or iPad is plugged in.</summary>
    static async Task<string?> FindApple()
    {
        if (Process.GetProcessesByName("AppleMobileDeviceService").Length + Process.GetProcessesByName("AppleMobileDeviceProcess").Length == 0) return null;
        using var limit = new CancellationTokenSource(1500);
        try
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, 27015, limit.Token);
            var s = tcp.GetStream();
            var body = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?><plist version=\"1.0\"><dict><key>MessageType</key><string>ListDevices</string>" +
                "<key>ClientVersionString</key><string>DeskExtend</string><key>ProgName</key><string>DeskExtend</string></dict></plist>");
            var head = new byte[16];
            BitConverter.TryWriteBytes(head.AsSpan(0), 16 + body.Length);
            BitConverter.TryWriteBytes(head.AsSpan(4), 1);
            BitConverter.TryWriteBytes(head.AsSpan(8), 8);
            BitConverter.TryWriteBytes(head.AsSpan(12), 1);
            await s.WriteAsync(head, limit.Token);
            await s.WriteAsync(body, limit.Token);
            await s.ReadExactlyAsync(head, limit.Token);
            var reply = new byte[Math.Clamp(BitConverter.ToInt32(head) - 16, 0, 262144)];
            await s.ReadExactlyAsync(reply, limit.Token);
            return Encoding.UTF8.GetString(reply).Contains("<key>SerialNumber</key>") ? "iPhone or iPad" : null;
        }
        catch (Exception e) when (e is SocketException or IOException or OperationCanceledException) { return null; }
    }

    public void Dispose()
    {
        _stop.Cancel();
        if (!_ownServer) return;
        try
        {
            using var p = Process.Start(new ProcessStartInfo(Paths.Adb, "kill-server") { CreateNoWindow = true, UseShellExecute = false });
            p?.WaitForExit(3000);
        }
        catch (Exception e) { Log.Write("Could not stop adb: " + e.Message); }
    }
}
