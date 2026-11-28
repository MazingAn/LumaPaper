# LumaPaper

LumaPaper is a Windows tray app for adjusting the brightness and white point of individual displays. It works without a light sensor or camera. Use the tray panel for a quick adjustment, follow a sunrise and sunset schedule, or match the screen to a sheet of paper under your desk lamp. The interface is available in English and Simplified Chinese.

<img src="docs/images/tray-panel-en.png" width="320" alt="English tray panel showing a test display at 70 percent brightness, four presets and the paper white controls">

## Install and run

1. Download the **x64 setup EXE** for an Intel or AMD PC, or the **ARM64 setup EXE** for Windows on Arm. If an earlier portable copy is running, right-click its tray icon and choose **Exit**. [Download a release](https://github.com/MazingAn/LumaPaper/releases/latest)
2. Run the installer. It installs LumaPaper for your Windows account and starts it in the notification area each time you sign in. Use **Settings → Apps → Startup** in Windows to change this later.
3. Open **LumaPaper** from Start or click its tray icon. The language button in the upper-right corner switches between English and Simplified Chinese.

To update, right-click the tray icon, choose **Exit**, and run the newer installer. To remove the app, use **Settings → Apps → Installed apps**. Your display profiles stay in your account. For a portable setup, download the ZIP, extract the entire archive into a folder, and run `LumaPaper.App.exe`. The ZIP includes the runtimes. Running it directly leaves Windows startup registration alone.

## Adjust a display

| Task | Steps |
| --- | --- |
| Set brightness | Select a display at the top of the tray panel. Drag the slider, use the **−** and **+** buttons, or choose a preset. Night, Paper reading, Indoor and Bright set the target to 15%, 40%, 65% and 90%. |
| Match a sheet of paper | Put the paper beside the selected screen in the light you normally use. Choose **Calibrate to Paper**, adjust warmth and relative luminance, then select **Save and apply**. **Cancel** discards the edits. |
| Schedule a change | Open **Hardware inspector** from the panel menu. Choose **Sun schedule** under **Light source & fallback**. Set sunrise, sunset and how long a manual change should hold under **Comfort & timing**. |
| Check how brightness is applied | In **Hardware inspector**, select the display and check its control method. External monitors can use DDC/CI. Supported built-in panels can use Windows WMI. If a hardware write fails verification, LumaPaper can dim an SDR display through its graphics driver. |

Paper matching is a visual adjustment. The target luminance is relative, and the default brightness marker is an estimate based on the display's capabilities. While HDR is active, Windows retains control of the color ramp.

### Keyboard shortcuts

Shortcuts act on the display selected in the tray panel.

| Shortcut | Action |
| --- | --- |
| `Win + Alt + ↑` | Raise brightness by 5 percentage points |
| `Win + Alt + ↓` | Lower brightness by 5 percentage points |
| `Win + Alt + P` | Toggle the saved paper-white adjustment |
| `Win + Alt + R` | Return brightness to the display's baseline |

If a shortcut is already in use, check the shortcut status in the inspector's **Settings** section. The same controls are available in the tray panel.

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

The Release build passed 83 automated tests, including ordered IPC writes, cancellation, reconnecting the UI, and hotkey delivery. Separate WinUI checks exercised language switching, pending brightness updates and reopening windows during shutdown. The installed x64 app also passed physical mouse checks on the Explorer notification icon and its menu.

On the test PC, Windows could not register all the default shortcuts in either release. The tray panel's buttons remained available. With the PA348CGV at a 20% target and the saved paper-white profile active, hardware brightness stayed at 50% and the graphics driver rejected the requested color ramp in both releases. At a 90% target in 0.1.2, graphics-driver readback confirmed both neutral dimming and the saved paper-white adjustment. The inspector reports when a requested change fails verification.
