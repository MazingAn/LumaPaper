# LumaPaper

When you check a printed page against a PDF at night, the screen can still look too bright and too blue at 20% brightness. LumaPaper lets you match the screen's brightness and warmth to the paper under your desk lamp, then save that setting for the next evening. [Watch the comparison with English captions](https://mazingan.github.io/LumaPaper/).

LumaPaper runs in the Windows tray and adjusts each display individually. It also supports a sunrise and sunset schedule and works without a light sensor or camera. The interface is available in English and Simplified Chinese.

<img src="docs/images/tray-panel-en.png" width="320" alt="English tray panel with separate brightness mode and white balance controls">

## Install and run

1. Download the free [Windows x64 installer for Intel or AMD](https://github.com/MazingAn/LumaPaper/releases/download/v0.2.0/LumaPaper-0.2.0-windows-x64-setup.exe) or the [Windows ARM64 installer](https://github.com/MazingAn/LumaPaper/releases/download/v0.2.0/LumaPaper-0.2.0-windows-arm64-setup.exe). If an earlier portable copy is running, right-click its tray icon and choose **Exit**. [All releases](https://github.com/MazingAn/LumaPaper/releases)
2. Run the installer. It installs LumaPaper for your Windows account and starts it in the notification area each time you sign in. Use **Settings → Apps → Startup** in Windows to change this later.
3. Open **LumaPaper** from Start or click its tray icon. The language button in the upper-right corner switches between English and Simplified Chinese.

To update, right-click the tray icon, choose **Exit**, and run the newer installer. To remove the app, use **Settings → Apps → Installed apps**. Your display profiles stay in your account. For a portable setup, download the ZIP, extract the entire archive into a folder, and run `LumaPaper.App.exe`. The ZIP includes the runtimes. Running it directly leaves Windows startup registration alone.

## Adjust a display

| Task | Steps |
| --- | --- |
| Hold a brightness | Select a display, then choose **Manual brightness** to keep its current level. Moving the brightness slider, choosing a preset, pressing a brightness shortcut or restoring the default also puts that display in manual mode. It stays there until you select **Auto brightness**. |
| Follow a schedule | Choose **Auto brightness** for the selected display. Sunrise and sunset times are shared. The schedule changes brightness only. Other displays keep their own mode. |
| Adjust white balance | Use the white balance switch and temperature slider on the same display. Lower Kelvin values produce a warmer white. Switching white balance off restores the original white point while keeping the brightness setting. |
| Match paper | Place a sheet beside the screen under the light you normally use. Match how bright it looks with the brightness slider, then match its warmth with white balance. The calibration dialog saves a named color temperature. |
| Check how brightness is applied | In **Hardware inspector**, select the display and check its control method. External monitors can use DDC/CI. Supported built-in panels can use Windows WMI. If a hardware write fails verification, LumaPaper can use software dimming on SDR displays. |

Paper matching is a visual adjustment. The default brightness marker is an estimate. Warmer white reduces the blue channel, which can change perceived brightness even while the brightness setting and backlight stay fixed. On upgrade, saved paper presets keep their Kelvin values. Their old luminance factors no longer dim the screen. While HDR is active, Windows retains control of the color ramp.

A newly connected display starts in manual mode. Upgrading from 0.1.x keeps the saved schedule choice for previously recognized displays. Software dimming covers 15–100%. Supported hardware backlights can use the full 0–100% range.

Some drivers reject a color ramp that combines a warm white point with deep dimming. On an independent SDR display, LumaPaper can apply the white point through the graphics driver and supply the remaining dimming through a click-through black layer on that display. It removes the layer when the driver can apply the full adjustment or when you exit the app. The monitor's physical backlight can stay at its previous setting.

### Keyboard shortcuts

Shortcuts act on the display selected in the tray panel. **Hardware inspector → Settings → Global shortcuts** shows the actual combination registered for each action on your PC.

| Action | Preferred shortcut | First alternate | Second alternate |
| --- | --- | --- | --- |
| Raise brightness by 5 percentage points | Win + Alt + ↑ | Ctrl + Alt + Shift + ↑ | Ctrl + Alt + Shift + F6 |
| Lower brightness by 5 percentage points | Win + Alt + ↓ | Ctrl + Alt + Shift + ↓ | Ctrl + Alt + Shift + F7 |
| Toggle the saved paper-white adjustment | Win + Alt + P | Ctrl + Alt + Shift + P | Ctrl + Alt + Shift + F8 |
| Return brightness to the display's baseline | Win + Alt + R | Ctrl + Alt + Shift + R | Ctrl + Alt + Shift + F9 |

At startup, LumaPaper tries each row from left to right. If Windows declines every combination for an action, Settings marks that action as unregistered. You can still use its control in the tray panel.

## Build and test

Use Windows with a .NET SDK that can build .NET 8 projects. To publish the Native AOT tray host, install the Visual Studio **Desktop development with C++** workload and Windows SDK, including the ARM64 build tools for an ARM64 release. Run these commands in PowerShell from the repository root.

```powershell
dotnet build LumaPaper.sln -c Release -p:Platform=x64
dotnet test LumaPaper.sln -c Release -p:Platform=x64 --no-build
```

To produce a portable build, publish the UI and tray host to the same empty directory. For an ARM64 build, change both `win-x64` and `x64` to `win-arm64` and `ARM64`, respectively.

```powershell
dotnet publish src/LumaPaper.App/LumaPaper.App.csproj -c Release -r win-x64 -p:Platform=x64 --self-contained true -o artifacts/windows-x64
dotnet publish src/LumaPaper.Tray/LumaPaper.Tray.csproj -c Release -r win-x64 -p:Platform=x64 --self-contained true -o artifacts/windows-x64
```

With Inno Setup 7 installed, the following command publishes both architectures and builds their per-user installers in the `release` directory.

```powershell
.\installer\Build-Installers.ps1
```

The tray host (`LumaPaper.App.exe`) owns the notification icon, global shortcuts, scheduler, profiles and connection to the display drivers. It starts the WinUI process (`LumaPaper.UI.exe`) when you open a window. Closing the last window finishes pending changes and exits the UI process. Screen settings and scheduled adjustments continue to work from the tray.

## Settings and hardware checks

LumaPaper stores settings under `%APPDATA%\LumaPaper`. To back them up, exit the app and copy `AppConfig.json`, `DisplayProfile.json` and `PaperWhiteProfile.json` when present.

If a monitor reports success but the backlight does not change, check whether DDC/CI is enabled in the monitor's own menu, then check the control method in the inspector. Software dimming changes pixel output while the physical backlight stays at its current setting.

If a portable copy closes unexpectedly from a deeply nested folder, use a short extraction path such as `C:\LumaPaper` or use the installer's default folder. We observed the same binaries run successfully from a short path. [Related WinUI resource-loading issue](https://github.com/microsoft/microsoft-ui-xaml/issues/9902)

This release was checked on Windows 11 x64 with an ASUS PA348CGV on HDMI. Independent two-display behavior was exercised with simulated displays in the actual WinUI windows. The ARM64 build was cross-compiled and its native binaries were checked. Physical Windows on Arm, HDR and laptop backlight hardware still need device testing.

### Tray memory on Windows 11 x64

On the same PC and monitor, we measured the installed releases during sign-in startup and after opening the tray panel, calibration window and hardware inspector. The table gives total process working set in MiB (1,048,576 bytes), including shared resident pages. After closing all windows, version 0.1.2 had one running LumaPaper process.

| Resident state | 0.1.1 | 0.1.2 |
| --- | ---: | ---: |
| Tray only before opening the test windows | 138.68 | 21.46 |
| Ten seconds after closing all three windows | 176.09 | 28.18 |
| Sixty seconds after closing all three windows | — | 28.13 |

At sixty seconds, the new host's private working set was 5.79 MiB and its private committed memory was 8.15 MiB.

With every window closed, two automatic solar updates arrived 60.01 seconds apart. After the updates the tray host used 28.20 MiB.

The older process kept its WinUI windows alive while hidden. After all three windows had been used, WinUI, the Windows App SDK and related messaging modules accounted for 24.56 MiB of resident image pages, graphics and composition modules for 15.84 MiB, and the graphics driver for 11.30 MiB. Other pages included Windows libraries, the CLR, private allocations and mapped data. The profiler cannot assign anonymous allocations to a specific library.

With 0.1.2, the panel, calibration and inspector still load WinUI when open. In the inspector test the UI used 166.55 MiB of working set and the tray host used 28.04 MiB. Each figure includes that process's shared pages. Closing the last window releases the UI process.

To reproduce the tray measurement, close every LumaPaper window, then run the following in PowerShell with 64-bit Python. The profiler reads the process from outside and does not trim its working set.

```powershell
$tray = Get-Process -Name LumaPaper.App
py -3 scripts/measure_memory.py $tray.Id --scenario tray-idle --seconds 60 --output tray-idle.json
```

The 0.1.3 Release build passed 93 automated tests. They cover interrupted and ordered settings changes, per-action shortcut registration and release, dimming-layer cleanup, and restoring the original calibration. A bilingual WinUI test checked that each action's displayed shortcut matched the host's registration.

### Low-brightness and shortcut checks in 0.1.3

We tested the installed x64 release on the PA348CGV using the saved 4900 K paper profile at a luminance scale of 0.73. We sampled known desktop color patches and read all three channels of the graphics driver's lookup table. The values below give the resulting digital output for a white patch on a 0–255 scale.

| Setting | Red | Green | Blue |
| --- | ---: | ---: | ---: |
| 20% brightness, paper white off | 51 | 51 | 51 |
| 20% brightness, paper white on | 37 | 33 | 29 |
| 90% brightness, paper white on | 168 | 148 | 133 |

In an earlier run, the output differed from the requested state. We could not reproduce that discrepancy in the subsequent tests. Two consecutive repeat runs checked the host state before and after each sample and produced the values above. The same 20% paper output persisted across a solar update after a fresh sign-in launch. The monitor's own backlight remained at 50/100. At 20% with paper white on, mouse hit-testing reached the underlying test window and the tray host used about 29 MiB with the UI closed. Exiting restored the original lookup table, desktop sample values and backlight reading.

All four first-alternate shortcuts registered successfully on this PC. Using the Windows keyboard input system, we raised the selected display from 20% to 25%, lowered it back to 20%, toggled paper white and restored the 54% baseline. We verified each change against the desktop samples and driver lookup table.
