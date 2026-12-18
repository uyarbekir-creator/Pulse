# Pulse AIO

A lightweight, modular desktop monitor for **Windows 11** (C# / WPF / .NET 8) showing live **Network, CPU, RAM, GPU, Disk, and Weather** in a compact transparent overlay.

<p align="center">
  <img src="screenshot.png" alt="Pulse AIO desktop widget" width="320">
</p>

## Download

Get the single-file exe from **[Releases](https://github.com/uyarbekir-creator/Pulse/releases)** — no installer needed.
*(If SmartScreen prompts for an unsigned exe, click **More info → Run anyway**.)*

## Highlights

- **Modular & reorderable:** Drag any frame's corner grip onto another to swap slots, or click **Mini** in the title bar to collapse every box into a single line.
- **Network:** Live ↓ / ↑ speeds, ping, daily/monthly usage, 24h history, and built-in speed test *(double-click box to open)*.
- **CPU / RAM / GPU:** Usage %, top process, optional per-box sparklines, automatic discrete-first multi-GPU selection, plus live **temperature & VRAM** on NVIDIA GPUs *(double-click to open Task Manager)*.
- **Disk & Weather:** Live Read / Write throughput, per-drive capacity *(double-click to open This PC)*, and IP-based Weather with in-frame `°F / °C` switch.
- **Extras:** System tray live speed, `Ctrl+Alt+S` toggle, fullscreen auto-hide, GitHub update check, and experimental **Geiger counter** traffic sound, pin-to-desktop, click-through, outage log, and per-app talker.

## Settings

Click **⚙** or **☰** on the title bar (or use the tray icon). Settings apply instantly and live in `%APPDATA%\Pulse\`.

<p align="center">
  <img src="screenshot-settings.png" alt="Pulse AIO settings window" width="520">
</p>

## Build

Requires the **.NET 8 SDK**:

```powershell
dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true
```

## Feedback & Credits

- Bug reports & suggestions: **[GitHub Issues](https://github.com/uyarbekir-creator/Pulse/issues)**
- Geiger counter audio: [Jon5515](https://freesound.org/people/Jon5515/sounds/870330/) ([CC BY 4.0](https://creativecommons.org/licenses/by/4.0/))
