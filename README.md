# DeskExtend

Use an Android tablet as a second screen for Windows over a USB cable, with sound and touch. iPhones, iPads and other devices can connect through their browser.

**[Download DeskExtend.exe](https://github.com/iqam101/DeskExtend/releases/latest/download/DeskExtend.exe)**. It is one file with everything inside, including the tablet app and the display driver. Copy it to any PC and open it (Windows 10 or 11, 64-bit).

## Android tablet

1. On the tablet, turn on **USB debugging** in Settings, Developer options. (No Developer options? Tap Build number seven times in About tablet.)
2. Open DeskExtend and plug in the tablet. Tap **Allow** on the tablet.
DeskExtend then installs its app on the tablet, opens it and connects. The first time on a PC, it also adds the extra screen: choose Yes and Install when Windows asks.

From then on, plugging in the tablet is enough. To stop this happening by itself, turn off **Set up and open when plugged in**.

## iPhone, iPad or a browser

Press **Show connection code** and scan it. The device must be on the same Wi-Fi, or connected by cable with Personal Hotspot on. Windows may ask to let DeskExtend through the firewall the first time.

## Use the tablet as its own screen

This is set up with the first tablet. You can also press **Add extra screen** and choose Yes and Install when Windows asks. It installs the bundled [Virtual Display Driver](https://github.com/VirtualDrivers/Virtual-Display-Driver) (MIT License). Then drag windows onto the extra screen. Without it, the tablet mirrors a screen you already have.

To remove it, open Device Manager, Display adapters, right-click Virtual Display Driver and choose Uninstall device.

## Picture settings

| Setting | Best for |
| --- | --- |
| Smooth | Video and slower tablets, up to 1280 pixels wide |
| Balanced | Everyday use, up to 1600 pixels wide |
| Sharp | Text and detail, up to 2560 pixels wide |

## Privacy

The tablet connection only accepts devices plugged into this PC. The browser connection is off until you turn it on, and needs the key inside the code. It is not encrypted, so use it on networks you trust. DeskExtend contacts GitHub to look for updates and nothing else.

## Problems

Settings and `log.txt` are in `%LOCALAPPDATA%\DeskExtend`.

## Development

```powershell
dotnet run --project src/DeskExtend      # run
.\android\build.ps1                      # rebuild the tablet app (Android SDK, JDK and signing key needed)
.\release.ps1 2.1.0                      # publish a new version
```

`release.ps1` commits your changes and pushes a version tag. GitHub Actions then builds the exe and publishes the release, and the app offers it through its update button. When the tablet app changes, raise `versionCode` in `android/AndroidManifest.xml` and `AppVersion` in `src/DeskExtend/Core/Tablets.cs` together.

DeskExtend includes [adb](https://developer.android.com/tools/adb) from the Android Open Source Project (Apache License 2.0).
