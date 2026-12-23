using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DeskExtend.Core;
using Microsoft.Win32;
using QRCoder;
using Frame = DeskExtend.Core.Frame;

namespace DeskExtend;

public partial class MainWindow : Window
{
    readonly Settings _settings = Settings.Load();
    readonly StreamServer _server;
    readonly Tablets _tablets;
    readonly DispatcherTimer _previewTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    readonly DispatcherTimer _statsTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    bool _loading = true, _updating;
    string? _problem, _screens;
    Update? _update;
    Frame? _shown;
    Stats _stats;

    public MainWindow()
    {
        InitializeComponent();
        _server = new StreamServer(_settings);
        _tablets = new Tablets(_server, _settings);
        VersionText.Text = Updater.Current.ToString();
        (_settings.Quality switch { Quality.Smooth => Smooth, Quality.Sharp => Sharp, _ => Balanced }).IsChecked = true;
        SoundSwitch.IsChecked = _settings.Sound;
        AutoSwitch.IsChecked = _settings.AutoOpen;

        _server.ClientsChanged += () => Dispatcher.BeginInvoke(Render);
        _tablets.Changed += () => Dispatcher.BeginInvoke(OnTabletChanged);
        SystemEvents.DisplaySettingsChanged += OnDisplaysChanged;
        _previewTimer.Tick += (_, _) => ShowPreview();
        _statsTimer.Tick += (_, _) => { _stats = _server.TakeStats(); if (_stats.Clients > 0) Render(); };
        Loaded += async (_, _) => await Begin();
    }

    async Task Begin()
    {
        LoadDisplays();
        _loading = false;
        StartServer();
        _tablets.Start();
        _previewTimer.Start();
        _statsTimer.Start();
        Render();
        _ = Task.Run(Updater.CleanUpAsync);
        await CheckForUpdate(quiet: true);
    }

    async void OnTabletChanged()
    {
        _problem = null;
        Render();
        // The first tablet on this PC also gets its own screen. Windows asks for permission, so this happens only once.
        if (_tablets.SettingUp || !_settings.AutoOpen || _settings.OfferedExtraScreen || _tablets.Current?.State != TabletState.Ready) return;
        if (Displays.All().Any(d => d.Virtual)) return;
        _settings.OfferedExtraScreen = true;
        _settings.Save();
        await AddExtraScreen();
    }

    // ---- Status ----------------------------------------------------------------------------------------------

    void StartServer()
    {
        _problem = null;
        try { _server.Start(); }
        catch (SocketException e)
        {
            Log.Write("Could not listen: " + e.Message);
            _problem = "Another program is using DeskExtend's connection. Close any older copy of DeskExtend, then press Start.";
        }
    }

    void Render()
    {
        var t = _tablets.Current;
        bool live = _server.ClientCount > 0;
        string color = "#4B525B", headline, detail, empty = "Your tablet's screen appears here";
        string? button;

        if (_tablets.SettingUp) (headline, detail, button) = ("Setting up " + (t?.Name ?? "the tablet"), "Keep the tablet unlocked. It may ask you to allow the install.", "Working…");
        else if (!_server.Running) (headline, detail, button) = ("Stopped", "Nothing is being shared.", "Start");
        else if (live)
        {
            color = "Live";
            headline = t is { State: TabletState.Ready or TabletState.Outdated } ? "Showing on " + t.Name : "Showing on your device";
            if (_server.ClientCount > 1) headline = $"Showing on {_server.ClientCount} devices";
            detail = _stats.Fps < 2 ? "Connected. Pictures are sent only when the screen changes." : $"{_stats.Fps:0} frames per second"
                + (_stats.DelayMs is { } d ? $", {d:0} ms delay" : "") + $", {_stats.MegabytesPerSecond:0.0} MB/s";
            button = "Stop";
        }
        else if (t != null)
        {
            color = "Warn";
            (headline, detail, button) = t.State switch
            {
                TabletState.NeedsPermission => ("Allow this PC on your tablet", "Unlock the tablet and tap Allow on the USB debugging message.", (string?)null),
                TabletState.NotInstalled => (t.Name + " is plugged in", "The tablet needs the DeskExtend app. This installs it and connects.", "Set up tablet"),
                TabletState.Outdated => (t.Name + " is plugged in", "The app on the tablet needs an update to match this version.", "Update tablet app"),
                _ => (t.Name + " is ready", "Open DeskExtend on the tablet, or start it from here.", "Open on tablet")
            };
            if (t.State == TabletState.NeedsPermission) empty = "Tap Allow on the tablet to continue";
        }
        else
        {
            (headline, detail, button) = ("Plug in your tablet", "Use a USB cable. On the tablet, turn on USB debugging in Settings, Developer options.", null);
            if (_tablets.AppleDevice != null) (headline, detail) = (_tablets.AppleDevice + " is plugged in", "Choose Show connection code to connect it.");
            empty = "Connect a tablet with a USB cable";
            if (_tablets.LockedDevice is { } locked)
            {
                color = "Warn";
                (headline, detail) = (locked + " is plugged in", "Turn on USB debugging once: in Settings, About, tap Build number seven times, then open Developer options.");
                empty = "Turn on USB debugging to continue";
            }
        }
        if ((_problem ?? _tablets.Problem) is { } problem && !live && !_tablets.SettingUp) { detail = problem; color = "Warn"; }

        Dot.Fill = color.StartsWith('#') ? (Brush)new BrushConverter().ConvertFrom(color)! : (Brush)FindResource(color);
        Headline.Text = headline;
        Detail.Text = detail;
        EmptyText.Text = empty;
        MainButton.Visibility = button == null ? Visibility.Collapsed : Visibility.Visible;
        MainButton.Content = button;
        MainButton.IsEnabled = !_tablets.SettingUp;
        MainButton.Style = (Style)FindResource(button == "Stop" ? typeof(Button) : "Primary");
        if (!live) { Preview.Source = null; _shown = null; }
        EmptyState.Visibility = Preview.Source == null ? Visibility.Visible : Visibility.Hidden;
    }

    async void Main_Click(object sender, RoutedEventArgs e)
    {
        if (!_server.Running) StartServer();
        else if (_server.ClientCount > 0) await Task.Run(_server.Stop);
        else if (_tablets.Current is { } t)
        {
            _problem = null;
            await Task.Run(() => _tablets.SetUp(t));
        }
        Render();
    }

    void ShowPreview()
    {
        var frame = _server.Latest;
        if (frame == null || frame == _shown || _server.ClientCount == 0 || WindowState == WindowState.Minimized) return;
        _shown = frame;
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 960;
            image.StreamSource = new MemoryStream(frame.Jpeg);
            image.EndInit();
            image.Freeze();
            Preview.Source = image;
            EmptyState.Visibility = Visibility.Hidden;
        }
        catch (Exception e) { Log.Write("Preview skipped: " + e.Message); }
    }

    // ---- Screens ---------------------------------------------------------------------------------------------

    void OnDisplaysChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(LoadDisplays);

    void LoadDisplays()
    {
        bool was = _loading;
        _loading = true;
        var all = Displays.All();
        var pick = Displays.Pick(all, _settings.Display);
        var screens = "Screens: " + string.Join(", ", all.Select(d => d.Label));
        if (screens != _screens) Log.Write(_screens = screens);
        DisplayBox.ItemsSource = all;
        DisplayBox.SelectedItem = pick;
        _server.Display = pick;
        ModePanel.Visibility = pick is { Virtual: true } ? Visibility.Visible : Visibility.Collapsed;
        if (pick is { Virtual: true })
        {
            var (modes, current) = Displays.Modes(pick.Device);
            ModeBox.ItemsSource = modes;
            ModeBox.SelectedItem = current;
        }

        bool haveExtra = all.Any(d => d.Virtual);
        string? note = pick switch
        {
            { Virtual: true, Bounds.Width: < 1024 } => "This resolution is very low. Pick a larger one for a sharper picture.",
            { Virtual: true } => "Drag windows onto this screen and they appear on the tablet.",
            { Primary: true } => "The tablet mirrors this screen.",
            _ => null
        };
        if (!haveExtra) note = "To use the tablet as its own screen, add an extra screen to Windows. This installs a small display driver once.";
        DisplayNote.Text = note ?? "";
        DisplayNote.Visibility = note == null ? Visibility.Collapsed : Visibility.Visible;
        ExtendButton.Content = haveExtra ? "Extend desktop" : Displays.VirtualDriverInstalled() ? "Turn on extra screen" : "Add extra screen";
        _loading = was;
    }

    void Display_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || DisplayBox.SelectedItem is not DisplayInfo d) return;
        _settings.Display = d.Device;
        _settings.Save();
        LoadDisplays();
    }

    async void Mode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || DisplayBox.SelectedItem is not DisplayInfo d || ModeBox.SelectedItem is not DisplayMode m) return;
        bool ok = await Task.Run(() => Displays.SetMode(d.Device, m));
        LoadDisplays();
        if (!ok) { DisplayNote.Text = "Windows did not accept that resolution. Choose another one."; DisplayNote.Visibility = Visibility.Visible; }
    }

    async void Extend_Click(object sender, RoutedEventArgs e)
    {
        if (Displays.All().Any(d => d.Virtual)) Displays.Extend();
        else await AddExtraScreen();
    }

    async Task AddExtraScreen()
    {
        if (!ExtendButton.IsEnabled) return;
        {
            bool installed = Displays.VirtualDriverInstalled();
            ExtendButton.IsEnabled = false;
            DisplayNote.Text = installed ? "Turning on the extra screen…" : "Adding the extra screen. Choose Yes and Install when Windows asks.";
            bool ok = installed ? await Displays.EnableVirtualAsync() : await ExtraScreen.InstallAsync();
            DisplayInfo? extra = null;
            for (int i = 0; ok && extra == null && i < 10; i++)
            {
                await Task.Delay(1000);
                extra = Displays.All().FirstOrDefault(d => d.Virtual);
                if (extra == null && i == 3) Displays.Extend();
            }
            if (extra != null)
            {
                if (extra.Bounds.Width is < 1024 or > 2560) await Task.Run(() => Displays.SetMode(extra.Device, new(1920, 1080, 60)));
                _settings.Display = extra.Device;
                _settings.Save();
            }
            LoadDisplays();
            if (extra == null) DisplayNote.Text = "The extra screen was not added. Try again and choose Yes and Install when Windows asks.";
            ExtendButton.IsEnabled = true;
        }
    }

    void Arrange_Click(object sender, RoutedEventArgs e) => Open("ms-settings:display");

    // ---- Preferences -----------------------------------------------------------------------------------------

    void Quality_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _settings.Quality = Enum.Parse<Quality>((string)((RadioButton)sender).Tag);
        Apply();
    }

    void Sound_Click(object sender, RoutedEventArgs e) { _settings.Sound = SoundSwitch.IsChecked == true; Apply(); }
    void Auto_Click(object sender, RoutedEventArgs e) { _settings.AutoOpen = AutoSwitch.IsChecked == true; _settings.Save(); }
    void Apply() { _settings.Save(); Task.Run(_server.SettingsChanged); }

    // ---- Browser devices -------------------------------------------------------------------------------------

    void Web_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!_server.Running) StartServer();
            _settings.WebEnabled = true;
            _server.StartWeb();
            _settings.Save();
        }
        catch (SocketException x)
        {
            Log.Write("Browser port unavailable: " + x.Message);
            _problem = "Another program is using the browser connection. Close any older copy of DeskExtend and try again.";
            Render();
            return;
        }
        using var data = new QRCodeGenerator().CreateQrCode(_server.WebAddress(), QRCodeGenerator.ECCLevel.M);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = new MemoryStream(new PngByteQRCode(data).GetGraphic(8, false));
        image.EndInit();
        Qr.Source = image;
        CopyButton.Content = "Copy link";
        WebSheet.Visibility = Visibility.Visible;
        CopyButton.Focus();
        Render();
    }

    void Copy_Click(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(_server.WebAddress()); CopyButton.Content = "Copied"; }
        catch (System.Runtime.InteropServices.ExternalException) { CopyButton.Content = "Try again"; } // another program holds the clipboard
    }

    void WebOff_Click(object sender, RoutedEventArgs e)
    {
        _settings.WebEnabled = false;
        _settings.Save();
        _server.StopWeb();
        WebDone_Click(sender, e);
    }

    void WebDone_Click(object sender, RoutedEventArgs e) { WebSheet.Visibility = Visibility.Collapsed; WebButton.Focus(); }

    // ---- Updates ---------------------------------------------------------------------------------------------

    async Task CheckForUpdate(bool quiet)
    {
        if (!quiet) { UpdateButton.Content = "Checking…"; UpdateButton.IsEnabled = false; }
        try
        {
            _update = await Updater.CheckAsync();
            if (_update != null)
            {
                UpdateButton.Content = "Update to " + _update.Version;
                UpdateButton.Style = (Style)FindResource("Primary");
                UpdateButton.Height = 32;
                UpdateButton.Padding = new Thickness(12, 0, 12, 0);
            }
            else if (!quiet) await Say("You have the latest version");
        }
        catch (Exception e)
        {
            Log.Write("Update check failed: " + e.Message);
            if (!quiet) await Say("Could not reach GitHub");
        }
        UpdateButton.IsEnabled = true;
    }

    async Task Say(string text)
    {
        UpdateButton.Content = text;
        await Task.Delay(3000);
        UpdateButton.Content = "Check for updates";
    }

    async void Update_Click(object sender, RoutedEventArgs e)
    {
        if (_updating) return;
        if (_update == null) { await CheckForUpdate(quiet: false); return; }
        _updating = true;
        UpdateButton.IsEnabled = false;
        try
        {
            var progress = new Progress<double>(p => UpdateButton.Content = $"Downloading {p:P0}");
            await Task.Run(() => Updater.InstallAsync(_update, progress));
            Close();
        }
        catch (Exception x)
        {
            Log.Write("Update failed: " + x);
            _problem = x is UnauthorizedAccessException
                ? "DeskExtend cannot write to its folder. Move it to your Desktop or Documents and update again."
                : "The update did not finish and nothing was changed. Check your internet connection and try again.";
            UpdateButton.Content = "Update to " + _update.Version;
            UpdateButton.IsEnabled = true;
            _updating = false;
            Render();
        }
    }

    // ---- Window ----------------------------------------------------------------------------------------------

    static void Open(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose(); }
        catch (Exception e) { Log.Write($"Could not open {target}: {e.Message}"); }
    }

    void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    void Close_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        Root.Margin = new Thickness(WindowState == WindowState.Maximized ? 7 : 0); // a maximized window overhangs the screen
    }

    protected override void OnClosed(EventArgs e)
    {
        SystemEvents.DisplaySettingsChanged -= OnDisplaysChanged;
        _previewTimer.Stop();
        _statsTimer.Stop();
        _server.Dispose();
        _tablets.Dispose();
        base.OnClosed(e);
    }
}
