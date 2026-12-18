# Pulse AIO

A lightweight, modular all-in-one desktop monitor for **Windows 11** built with C# / WPF (.NET 8).
Monitor live **Network**, **CPU**, **RAM**, **GPU**, **Disk**, and **Weather** at a glance in a compact, customizable **Nocturne** overlay that uses virtually zero GPU when idle.

<p align="center">
  <img src="screenshot.png" alt="Pulse AIO desktop widget showing Network, CPU, RAM, GPU, Disk, and Weather" width="320">
</p>

## Download

Grab the standalone executable from **[Releases](https://github.com/uyarbekir-creator/Pulse/releases)** — no installer required, just download and run.
*(Windows SmartScreen may show a prompt because the exe is unsigned: click **More info → Run anyway**.)*

## Features

### Modular Frames & Layout
- **Color-coded framed modules:** Network (White), CPU (Red), RAM (Blue), GPU (Green), Disk (Orange), and Weather (Purple).
- **Slot swapping:** Drag any module by the dotted grip in its bottom-left corner onto another module to reorder your layout without overlaps.
- **Nocturne look & transparency:** Smooth opacity slider all the way down to fully transparent while keeping text and borders crisp.
- **Header bar:** Drag the **Pulse AIO** title bar to move the widget, open **Settings (⚙)** directly, or use the **Menu (☰)** button for quick actions.
- **Optional sparkline graphs:** Enable or disable mini history graphs individually for Network, CPU, RAM, and GPU (all off by default for a clean look).

### Live Telemetry
- **Network:** Real-time download ↓ / upload ↑ speeds (`Mbps`, `MB/s`, or auto-scale), live ping, daily & monthly data usage, 24-hour history chart, and built-in speed test.
- **CPU:** Total utilization %, top-using process, and automatic temperature readout on systems exposing ACPI thermal zones.
- **RAM:** Utilization %, used/total GB, and top memory-consuming process.
- **GPU (Multi-GPU aware):** Automatic DXGI detection that prioritizes discrete GPUs (falls back to integrated GPUs automatically), selectable GPU adapter in Settings, model badge (e.g. `RTX 5080`), top 3D process, plus live **temperature (°C)** and **VRAM usage** on NVIDIA GPUs.
- **Disk:** Fixed-column live Read / Write throughput and per-drive capacity (`GB` and `%`).
- **Weather:** IP-based location with current temperature, daily High / Low, and one-click `°F` / `°C` switching inside the widget.

### Desktop Integration & Extras
- Live speed numbers in the system tray icon, global show/hide hotkey (`Ctrl+Alt+S`), corner docking, fullscreen auto-hide, and Start with Windows.
- **Experimental extras** *(Settings → Experimental, all opt-in)*:
  - **Geiger counter mode:** Real recorded Geiger-Müller clicks scaled to live network traffic via a real-time Poisson audio stream, with adjustable volume.
  - **Pin to desktop:** Glues the widget behind all other windows on the wallpaper layer.
  - **Click-through mode**, **traffic particle animation**, **internet outage logger**, and **per-app top network talker** (ETW, with one-click *Restart as administrator*).

## Settings

Click the **⚙** icon in the top-right corner of the widget (or use the **☰** menu / system tray). Every change applies instantly and is saved to `%APPDATA%\Pulse\`.

<p align="center">
  <img src="screenshot-settings.png" alt="Pulse AIO tabbed settings window" width="540">
</p>

## Build from Source

Requires the **.NET 8 SDK** on Windows:

```powershell
# Build
dotnet build -c Release

# Publish single-file executable
dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true
```

## Feedback & Issues

Found a bug or have a feature idea? Open a ticket on **[GitHub Issues](https://github.com/uyarbekir-creator/Pulse/issues)** (also accessible directly via **Feedback / Suggest…** inside Settings).

## Credits

- Geiger counter click samples derived from [File:Geiger_counter.ogg](https://commons.wikimedia.org/wiki/File:Geiger_counter.ogg) by *jo0ls* ([CC BY 3.0](https://creativecommons.org/licenses/by/3.0/)).
