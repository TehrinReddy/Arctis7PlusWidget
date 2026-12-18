# Arctis 7+ Control Widget

A native Windows desktop widget for monitoring and controlling a SteelSeries Arctis 7+ headset. It combines direct USB HID telemetry with Windows CoreAudio controls in a compact, dark WPF interface.

The widget does not use the SteelSeries GG application API or require any third-party NuGet packages. It communicates with supported HID devices directly through Win32 APIs and reads/changes Windows audio endpoints through CoreAudio COM interfaces.

## Features

- **Wireless and battery status**
  - Dongle and headset connection state
  - Estimated battery percentage and charge level
  - Charging state
  - Estimated remaining runtime
  - Firmware and USB location information
- **Wireless link telemetry**
  - Link reliability
  - Round-trip time, minimum/average/maximum RTT, and jitter
  - Sent, received, and dropped HID packet counts
  - HID transfer bandwidth
  - Live B0 status report bytes
- **Windows audio telemetry**
  - Stereo left/right and microphone peak meters
  - Sample rate, bit depth, and channel count
  - Active-stream throughput, peak throughput, and session data totals
  - Endpoint volume and mute state
- **Per-app audio mixer**
  - Lists active Windows audio sessions
  - Adjusts application volume and mute state
  - Identifies sessions by process and display name
- **Audio controls**
  - Output volume and mute
  - Microphone volume and mute
  - Game/chat mix status and balance display through headset HID data
- **Hardware equalizer**
  - Ten frequency bands from 32 Hz to 16 kHz
  - Flat, Bass Boost, Smiley, and Focus presets
  - Direct read and write of the headset equalizer
  - `-12 dB` to `+12 dB` adjustment in 0.5 dB increments
- **Headset settings**
  - Sidetone: Off, Low, Medium, or High
  - Automatic inactivity timer from Never to 90 minutes
- **Custom profiles**
  - Save and load a local 10-band equalizer profile
- **Widget controls**
  - Always-on-top toggle
  - Compact/full view toggle
  - System tray mode
  - Adjustable window opacity
  - Draggable, borderless interface

## Supported Hardware

Direct HID discovery currently targets:

| Vendor | Product IDs |
| --- | --- |
| SteelSeries (`0x1038`) | `0x220E`, `0x2212`, `0x2216`, `0x2236` |

These IDs correspond to reported SteelSeries Arctis 7+ dongle variants. Additional Arctis models or variants may not expose the same reports and are not officially supported.

> [!WARNING]
> Headset control packets are implemented through reverse-engineered HID report formats. USB vendor reports can differ between firmware, dongle revisions, and product variants. Test changes carefully and do not assume another SteelSeries headset is compatible.

## Requirements

- Windows with WPF support
- .NET 11 SDK
- An Arctis 7+ headset and USB wireless dongle
- A supported HID product ID as listed above
- Windows CoreAudio endpoints for the Arctis device and/or SteelSeries Sonar

No package restore is normally required because the project has no external NuGet dependencies.

## Getting Started

### Run from Visual Studio

1. Open `Arctis7PlusWidget.csproj` in Visual Studio.
2. Select a Debug configuration.
3. Run the project.

### Run from the command line

```powershell
dotnet run --project .\Arctis7PlusWidget.csproj
```

To start directly in Release mode:

```powershell
dotnet run --project .\Arctis7PlusWidget.csproj --configuration Release
```

The project is currently configured for:

```xml
<TargetFramework>net11.0-windows</TargetFramework>
<UseWPF>true</UseWPF>
<UseWindowsForms>true</UseWindowsForms>
```

## Build

Build the WPF project:

```powershell
dotnet build .\Arctis7PlusWidget.csproj
```

Build a Release configuration:

```powershell
dotnet build .\Arctis7PlusWidget.csproj -c Release
```

Release output is written below `bin\Release\net11.0-windows\`.

### Publish a Windows x64 executable

Framework-dependent publish:

```powershell
dotnet publish .\Arctis7PlusWidget.csproj -c Release -r win-x64 --self-contained false
```

Self-contained publish:

```powershell
dotnet publish .\Arctis7PlusWidget.csproj -c Release -r win-x64 --self-contained true
```

The resulting publish directory includes the executable and runtime files. A framework-dependent build requires a compatible .NET 11 Windows runtime on the destination PC.

## Usage

### Tabs

- **Telemetry** - battery, link quality, stereo/microphone meters, throughput, HID diagnostics, and audio format details
- **Mixer & Apps** - output/microphone controls and per-process audio session mixing
- **Equalizer** - 10-band hardware EQ, presets, and custom profile controls
- **Raw HID** - raw B0 and 20 report data, HID interface path, and widget opacity

### Window controls

- Drag the title/header area to move the window.
- Use the pin icon to toggle always-on-top.
- Use the collapse icon to show or hide the detailed body.
- Use the minimize icon to hide the window.
- Double-click the system tray icon or use **Show Widget** in the tray menu to restore it.
- Use **Exit** in the tray menu to close the application.

### Equalizer workflow

1. Open the **Equalizer** tab.
2. Adjust the 10 vertical sliders or select a preset.
3. Use **Apply** to write the settings to the headset.
4. Use **Sync** to read the current headset settings back into the widget.
5. Use **Save Custom** or **Load Custom** to keep a profile locally.

Custom profiles are stored as JSON at:

```text
%APPDATA%\Arctis7PlusWidget\custom-eq.json
```

## How It Works

### HID service

`Services/ArctisHidService.cs` owns the direct headset communication:

- Enumerates Windows HID devices using SetupAPI
- Matches the configured vendor ID and usage page
- Opens the matching HID interface for reading and writing
- Sends and receives 65-byte HID reports
- Tracks packet counts, RTT, jitter, and transfer throughput
- Reads and writes equalizer, sidetone, and inactivity settings
- Provides raw status/report data for diagnostics

Status polling is performed approximately once per second. HID operations are serialized with a lock and run outside the UI thread.
HID report formatting uses reusable allocation-reduced paths for the raw diagnostic views.

### Audio telemetry service

`Services/AudioTelemetryService.cs` uses Windows CoreAudio COM interfaces:

- Enumerates active render and capture endpoints
- Prefers an endpoint whose name contains `Arctis 7+`
- Falls back to a SteelSeries Sonar endpoint or the default endpoint
- Reads peak meters, format properties, volume, mute state, and audio sessions
- Enumerates per-process audio sessions for mixer controls

The sample loop runs every 100 ms while the Telemetry or Mixer tab is visible. Equalizer and Raw HID views do not sample audio.
CoreAudio endpoint discovery is refreshed every two seconds instead of recreated for every UI update, and per-app session enumeration is refreshed every 500 ms only while the Mixer tab is active.

### Main window

`MainWindow.xaml` contains the WPF interface and `MainWindow.xaml.cs` coordinates:

- HID polling
- CoreAudio telemetry
- Tab and window state
- Device controls
- Equalizer controls
- System tray integration

## Project Structure

```text
Arctis7PlusWidget/
├── App.xaml                 # WPF application resources and startup
├── App.xaml.cs
├── MainWindow.xaml          # Widget layout and control styles
├── MainWindow.xaml.cs       # UI, polling, and control coordination
├── AssemblyInfo.cs
├── Arctis7PlusWidget.csproj
└── Services/
    ├── ArctisHidService.cs  # Direct HID discovery and device reports
    └── AudioTelemetryService.cs
                              # Windows CoreAudio telemetry and mixer
```

## Troubleshooting

### Dongle is reported missing

- Confirm that the wireless dongle is connected directly or through a working USB port.
- Verify that the headset is powered on.
- Check Windows Device Manager for HID/USB device conflicts.
- Try a different USB port and reconnect the dongle.
- Confirm that the dongle's vendor/product ID is in the supported list.

### Device is found but settings do not update

- Close another application that may have exclusive or conflicting HID access.
- Restart the widget after connecting or waking the headset.
- Reconnect the dongle and relaunch the application.
- Use the **Raw HID** tab to verify that report reads are returning data.

### No Arctis audio endpoint is shown

- Select the headset or SteelSeries Sonar endpoint as the Windows default.
- Make sure the endpoint is active and enabled.
- Check Windows Sound Settings for microphone and output device names.
- Reconnect the device and relaunch the widget.

### A custom equalizer does not sound right

- Use **Sync** to read the headset's current values.
- Confirm that Windows or SteelSeries software is not overwriting the hardware EQ.
- Reapply a preset or the Flat preset.

### Build targets .NET 11

Install the matching .NET 11 SDK and verify it is available:

```powershell
dotnet --list-sdks
dotnet --version
```

Then restore and build:

```powershell
dotnet restore .\Arctis7PlusWidget.csproj
dotnet build .\Arctis7PlusWidget.csproj
```

## Privacy and Security

- The application does not send telemetry or device data to a network service.
- It does not store battery, HID, or audio telemetry in a database.
- The only explicit profile file is the local custom EQ JSON under `%APPDATA%`.
- Raw HID bytes are displayed locally only.
- HID and CoreAudio access is local to the Windows session.

## Limitations

- The current implementation targets the Arctis 7+ HID variants listed above.
- Battery percentage is derived from a four-level report; it is shown as 0%, 25%, 50%, 75%, or 100%.
- Estimated runtime is based on a 30-hour rated estimate and the current battery step.
- Audio throughput and peak estimates are Windows-side values and may differ from measurements taken at the hardware or network level.
- Firmware and HID report layouts are not guaranteed to remain stable.
- The equalizer and settings writes use undocumented/raw HID reports.

## Contributing

Contributions should preserve the existing Win32 HID, CoreAudio COM, and WPF architecture. Useful contributions include:

- Additional verified Arctis 7+ product IDs
- Safer and more complete HID report parsing
- Audio endpoint discovery improvements
- Tests for report decoding and clamping behavior
- Build and packaging automation

When adding support for another device, include the USB vendor/product ID, HID usage page/usage, and tested firmware behavior.

## Repository

<https://github.com/TehrinReddy/Arctis7PlusWidget>
