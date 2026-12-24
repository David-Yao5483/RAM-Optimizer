| **English** | [简体中文](./README.zh-CN.md) |
| :---: | :---: |

# RAM Optimizer

RAM Optimizer is a portable Windows app for monitoring physical memory and system commit usage. The app appears as **Memory Assistant** in English. It offers three optimization modes and runs offline with the interface resources embedded in the executable.

**Requirements** — Windows 10 or 11 (x64) with .NET Framework 4.8.

## Get started

Download **RAMOptimizer.exe** from [GitHub Releases](https://github.com/David-Yao5483/RAM-Optimizer/releases/latest) and double-click it. No installation or administrator privileges are needed to open the app. On first launch, it only monitors memory, updating once a second.

If you downloaded the source code, open Windows PowerShell or PowerShell 7 in the repository root and run these commands.

```powershell
.\build.ps1
.\dist\RAMOptimizer.exe
```

### Language and window controls

The app follows the Windows display language by default. It uses Simplified Chinese for Chinese locales and English for other locales. Open the gear menu, go to **Settings → Display language**, choose **System**, **简体中文**, or **English**, then select **Save**. The app remembers your choice. Recent history entries follow the display language, while older plain-text entries keep their original text.

The window opens in the center of the current work area at 416 × 668 device-independent pixels. It scales down on smaller screens. You can drag the title bar, minimize the window, or close it. Resizing and maximizing are disabled.

Click the taskbar icon while the window is active to minimize it, or use the minimize button. Click the taskbar icon again to restore it. Windows controls these animations according to your system settings.

Hover highlights clear when the pointer leaves a control. Closing a dialog returns keyboard focus to the previous control. Use Tab and the arrow keys to navigate. The threshold slider follows the pointer while you drag and snaps to the nearest five percentage points on release.

## Optimization modes

Click a mode or use the left and right arrow keys. Select **Configure** to review the options, then **Optimize now** to run them. The history icon opens the last 30 results. The gear menu lets you adjust the automatic threshold and exclude processes. Press Esc to cancel a dialog.

| Mode | What it does | What to consider |
| --- | --- | --- |
| Smart | Requests managed memory collection and trims the app’s own working set. By default, it also tries to trim apps in your Windows account and session whose visible windows are all minimized. | You can turn off **Include minimized apps**. The app skips foreground, critical, protected, excluded, and inaccessible processes. |
| Gaming | Trims eligible minimized apps and can clear low-priority standby memory across the system. | Java, Minecraft, and several gaming platforms are protected from per-process trimming. Add other process names in Settings. Clearing standby memory requires confirmation. |
| Deep | By default, trims working sets system-wide, writes modified pages to disk, then clears all standby memory. You can limit standby clearing to low-priority pages. Other options include clearing the system file cache, combining identical pages, flushing the registry cache, and flushing fixed drive caches. | Review the selected actions before each run. Process exclusions cannot protect apps from system-wide actions. Writes and cache eviction may briefly pause apps or increase later disk reads. |

System-wide actions run in a short-lived elevated process. Declining the Windows permission prompt cancels the operation. Some native Windows interfaces depend on the OS version and policy. The results identify failed or unsupported steps.

The app leaves other processes running and does not change memory compression, the paging file, or game JVM settings. Each application manages its own heap, caches, and allocator.

## Automatic optimization

**Off by default.** When enabled, automatic optimization uses Smart mode only. The default threshold is 85%, adjustable from 60% to 95%. Usage must stay at or above the threshold for 15 seconds. Before another run, at least five minutes must pass and usage must have dropped at least five percentage points below the threshold.

Monitoring continues while the window is minimized and stops when you exit. Settings and history are stored in `%LOCALAPPDATA%\RAMOptimizer\`.

## Reading the results

The app uses units based on powers of 1024. The signed result is the change in available physical memory across the whole system, including activity from other apps. Windows already counts standby pages as available, so clearing them can produce a small or negative change. To assess gaming performance, also compare load times, frame times, and hard page faults.

## Build and test

The build script uses the 64-bit .NET Framework compiler included with Windows. No NuGet packages are required. The default build copies the executable to `dist\`. To run checks before copying it, use the following command from the repository root.

```powershell
.\build.ps1 -Test
```

The checks generate offscreen previews in `build\` and cover live readings, pressure thresholds, process exclusions, mode switching, settings, history, and optimization of the test process itself. If the published executable is running, use `.\build.ps1 -Test -NoPublish` to keep the outputs in `build\`.

After a test build, you can run two additional checks on an interactive Windows desktop.

- `.\build\Checks.exe --window` briefly shows a window to verify placement, native window styles, minimize and restore behavior, slider reversals, and dialog transitions. UI settings stay in memory. File-based tests use `build\test-data\`. The checks require no elevation and leave other processes and system caches untouched.
- `.\build\Checks.exe --profile` records private memory and working set size at idle and after three rounds of mode and language switching. It estimates managed allocations over 1,000 dashboard updates and measures WPF rendering callback intervals during six transitions. These intervals can differ from actual display frame times. Use the same device, display scale, and power mode when comparing builds. Profiling does not force garbage collection or trim working sets.

## Source guide

- [Main window and Material 3 controls](src/Main.xaml) · [Pointer and keyboard feedback](src/InputCue.cs) · [Interaction, configuration, and results](src/App.cs)
- [Windows APIs, process filtering, and automatic optimization](src/Memory.cs) · [Settings and history](src/Preferences.cs)
- [Localization and result formatting](src/UiText.cs) · [English and Chinese strings](src/Strings.txt)
- [Tests](tests/Checks.cs) · [Build script](build.ps1)

## Research references

The working set and cache management research drew on [Mem Reduct](https://github.com/henrypp/memreduct), [WinMemoryCleaner](https://github.com/IgorMundstein/WinMemoryCleaner), and [mimalloc](https://github.com/microsoft/mimalloc). Local research notes and third-party source snapshots are excluded from this repository. Neither building nor testing requires them.
