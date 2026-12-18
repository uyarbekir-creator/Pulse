# Pulse

A lightweight desktop monitor for **Windows 11** (C# / WPF / .NET 8) showing live **Network, CPU, RAM, GPU, Disk, and Weather** in three switchable modes: **Normal**, **Mini**, and **Tiny**.

<p align="center">
  <img src="screenshot.png" alt="Pulse Normal mode" width="290">
  &nbsp;&nbsp;&nbsp;
  <img src="screenshot-mini.png" alt="Pulse Mini mode" width="250">
</p>

<p align="center">
  <img src="screenshot-tiny.png" alt="Pulse Tiny single-line mode" width="640">
</p>

## Download

Grab the standalone single-file `Pulse.exe` from **[Releases](https://github.com/uyarbekir-creator/Pulse/releases)** — no installer required.
*(SmartScreen may warn for an unsigned exe: **More info → Run anyway**.)*

## Features

- **3 view modes (`Normal ▾`):** Switch between full cards (**Normal**), compact cards (**Mini**), and a single horizontal strip (**Tiny**) while staying anchored to your screen corner.
- **Modular layout:** Drag any frame's corner grip onto another to swap slots.
- **Network:** Live ↓ / ↑ speeds, ping, daily/monthly usage, 24h history, and built-in speed test *(double-click to open)*.
- **CPU / RAM / GPU:** Usage %, live CPU GHz, top process, optional sparklines, automatic discrete-first multi-GPU selection, plus **temperature & VRAM** on NVIDIA GPUs *(double-click to open Task Manager)*.
- **Disk & Weather:** Read/Write speeds, drive capacities *(double-click for This PC)*, and IP-based Weather with `°F / °C` switching.
- **Extras:** Tray live speed, `Ctrl+Alt+S` toggle, fullscreen auto-hide, GitHub update check, and optional Geiger counter traffic sound, pin-to-desktop, click-through, outage log, and per-app talker.

## Settings

Open from the **☰** menu or tray icon. All changes apply instantly and save to `%APPDATA%\Pulse\`.

<p align="center">
  <img src="screenshot-settings.png" alt="Pulse Settings" width="500">
</p>

## Build

Requires **.NET 8 SDK**:

```powershell
dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true
```

## Feedback & Credits

- Issues & suggestions: **[GitHub Issues](https://github.com/uyarbekir-creator/Pulse/issues)**
- Geiger audio: [Jon5515](https://freesound.org/people/Jon5515/sounds/870330/) ([CC BY 4.0](https://creativecommons.org/licenses/by/4.0/))
