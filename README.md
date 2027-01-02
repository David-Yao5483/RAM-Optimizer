| **English** | [简体中文](./README.zh-CN.md) |
| :---: | :---: |

# RAM Optimizer

RAM Optimizer is a portable Windows app for monitoring physical memory and system commit usage. The app appears as **Memory Assistant** in English. It offers three optimization modes and runs offline with the interface resources embedded in the executable.

**Requirements** — Windows 10 or 11 (x64) with .NET Framework 4.8.

## Get started

Download **RAMOptimizer.exe** from [GitHub Releases](https://github.com/David-Yao5483/RAM-Optimizer/releases/latest) and double-click it. No installation or administrator privileges are needed to open the app. On first launch, it only monitors memory, updating once a second.

If you downloaded the source code, open a 64-bit session of Windows PowerShell or PowerShell 7 in the repository root and run these commands.

```powershell
.\build.ps1
.\dist\RAMOptimizer.exe
```

### Language and window controls

The app follows the Windows display language by default. It uses Simplified Chinese for Chinese locales and English for other locales. Open the gear menu, go to **Settings → Display language**, choose **System**, **简体中文**, or **English**, then select **Save**. The app remembers your choice. Recent history entries follow the display language, while older plain-text entries keep their original text.

The window opens in the center of the current work area at 416 × 668 device-independent pixels. It scales down on smaller screens. You can drag the title bar, minimize the window, or close it. Resizing and maximizing are disabled.

Click the taskbar icon while the window is active to minimize it, or use the minimize button. Click the taskbar icon again to restore it. Windows controls these animations according to your system settings.

By default, selecting **Close** or pressing Alt+F4 minimizes Memory Assistant to the system tray. If automatic optimization is off, select **Turn on** or **Not now** to continue, or **Cancel** to keep the window open. **Not now** pauses monitoring until you restore the window.

Select the system tray icon or launch the app again to restore the window. To exit, right-click the icon and select **Exit**. To exit whenever you close the window, go to **Settings**, turn off **Minimize to the system tray on close**, and select **Save**.

Hover highlights clear when the pointer leaves a control. Closing a dialog returns keyboard focus to the previous control. Use Tab and the arrow keys to navigate. The threshold slider follows the pointer while you drag and snaps to the nearest five percentage points on release.

## Optimization modes

Click a mode or use the left and right arrow keys. Select **Configure** to save your preferences. Each time you select **Optimize now**, you can review your choices. Select **Optimize now** again to save and run them, or **Cancel** to discard your changes. The history icon opens the last 30 results. The gear menu lets you adjust the automatic threshold and exclude processes. Press Esc to cancel a dialog.

| Mode | What it does | What to consider |
| --- | --- | --- |
| Smart | Optimizes minimized apps, idle background apps and their child processes in batches. Priorities reflect memory use, CPU and I/O activity, recent use and previous results. | No administrator access is required. Visible, foreground, critical, protected and excluded processes are skipped. Apps may respond more slowly when you return. |
| Gaming | Trims eligible minimized apps and can clear low-priority standby memory across the system. | Java, Minecraft, and several gaming platforms are protected from per-process trimming. Add other process names in Settings. Clearing standby memory requires confirmation. |
| Deep | By default, trims working sets system-wide, writes modified pages to disk, then clears all standby memory. You can limit standby clearing to low-priority pages. Other options include clearing the system file cache, combining identical pages, flushing the registry cache, and flushing fixed drive caches. | Review the selected actions before each run. Process exclusions cannot protect apps from system-wide actions. Writes and cache eviction may briefly pause apps or increase later disk reads. |

System-wide actions run in a short-lived elevated process. Declining the Windows permission prompt cancels the operation. Some native Windows interfaces depend on the OS version and policy. The results identify failed or unsupported steps.

The app leaves other processes running and does not change memory compression, the paging file, or game JVM settings. Each application manages its own heap, caches, and allocator.

## Smart mode settings

**Balanced** is the default. Choose **Light** to limit how many processes are included, or **Strong** to include more. Turn off both minimized and idle background apps to optimize Memory Assistant only. Upgrading preserves an existing self-only preference.

- Only apps in your account and session are eligible. Background apps need a hidden top-level window. Windowless helpers must belong to an eligible app and share its folder.
- **Protect recently used apps** extends idle times and tightens CPU and I/O limits. Busy processes are always skipped. Activity samples can miss some workloads. Exclude important apps in Settings.
- **Adjust for memory usage** checks available memory after each batch of three processes and stops early when the target is met.
- Each optimized process is skipped for at least 5 minutes. With **Check if memory usage rises again** enabled, the app samples working sets again after about 1.5 seconds. If more than half the reduction is lost, the wait increases to 15 minutes. Activity and feedback data are cleared on exit.

## Automatic optimization

**Automatic optimization is off by default.** Turn it on in the main window. When memory usage stays at or above the threshold for 15 seconds, the app asks before running Smart mode. The threshold defaults to 85% and can be set from 60% to 95%. Automatic runs always use Smart mode, even if you selected Gaming or Deep for manual runs.

| When prompted | How to respond |
| --- | --- |
| The window is active | Review your Smart settings in the app, then choose **Optimize now** or **Cancel**. |
| The window is inactive, minimized, or in the system tray | In the Windows notification, choose **Yes** to use your saved Smart settings or **Cancel** to skip this run. Select the notification body to review the settings in the app. |

**To skip confirmation for automatic runs**, open **Settings**, turn on **Run Smart optimization silently**, and select **Save**. This option is off when upgrading from v1.1.1. Turning off automatic optimization also resets it. Manual runs still ask for confirmation.

Before another trigger, at least 5 minutes must pass and usage must drop at least 5 percentage points below the threshold. For example, at the default 85% threshold, usage must first fall to 80% or less. Exiting stops monitoring. The app stores settings, history, and the notification icon in `%LOCALAPPDATA%\RAMOptimizer\`.

## Reading the results

If the window is in the background when a run finishes, the app sends a Windows result notification for any mode, including silent runs. Select it to restore the window. Windows notification settings control whether you see the alert.

Silent runs and runs approved with **Yes** skip the in-app result dialog. Use the history icon to see the last 30 results, even if you missed a notification.

The app uses units based on powers of 1024. The signed result is the change in available physical memory across the whole system, including activity from other apps. Windows already counts standby pages as available, so clearing them can produce a small or negative change. To assess gaming performance, also compare load times, frame times, and hard page faults.

## Build and test

The build script uses the 64-bit .NET Framework compiler and Windows Runtime metadata in `%WINDIR%\System32\WinMetadata`. No NuGet packages are required. The default build copies the executable to `dist\`. To run checks before copying it, use the following command from the repository root.

```powershell
.\build.ps1 -Test
```

The checks cover live readings, pressure thresholds, process exclusions, mode switching, settings, history, and optimization of the test process itself. Use `.\build.ps1 -Test -NoPublish` to test without creating or updating `dist\`.

| Directory | Contents |
| --- | --- |
| `build\` | Local executables and generated app and notification icons |
| `build\previews\` | Offscreen PNG previews generated by the tests |
| `build\test-data\` | Test preferences and history |
| `dist\` | Standalone `RAMOptimizer.exe` and its checksum file `SHA256SUMS.txt` |

Run `.\build.ps1 -Clean` separately to remove the local build executables, icons, test preferences, test history, and all PNGs in `build\previews\`. It leaves `dist\` and your application settings intact.

After a test build, you can run additional checks on an interactive Windows desktop.

- `.\build\Checks.exe --window` briefly shows a window to verify placement, native window styles, minimize and restore behavior, slider reversals, and dialog transitions. UI settings stay in memory. File-based tests use `build\test-data\`. The checks require no elevation and leave other processes and system caches untouched.
- `.\build\Checks.exe --profile` records private memory and working set size at idle and after three rounds of mode and language switching. It estimates managed allocations over 1,000 dashboard updates and measures WPF rendering callback intervals during six transitions. These intervals can differ from actual display frame times. Use the same device, display scale, and power mode when comparing builds. Profiling does not force garbage collection or trim working sets.
- `.\build\Checks.exe --tray` checks window focus, the system tray, reminders, and silent optimization using a test notification service.
- `.\build\Checks.exe --toast` sends a temporary Windows notification and verifies the buttons and cross-process callback. Run it on an interactive desktop with notifications enabled.
- `.\build\Checks.exe --smart-test` checks exclusions, idle process optimization and cooldown. Use `.\build\Checks.exe --smart-stress` to also test a previously trimmed working set, transient and persistent foreground lookup failures, and a target moving into the foreground before trimming. Both tests only trim their own child process.

## Source guide

- [System tray](src/TrayIcon.cs) · [Windows notifications](src/Notifications.cs)
- [Main window and Material 3 controls](src/Main.xaml) · [Pointer and keyboard feedback](src/InputCue.cs) · [Interaction, configuration, and results](src/App.cs)
- [Smart mode](src/Smart.cs) · [Windows APIs, process filtering, and automatic optimization](src/Memory.cs) · [Settings and history](src/Preferences.cs)
- [Localization and result formatting](src/UiText.cs) · [English and Chinese strings](src/Strings.txt)
- [Tests](tests/Checks.cs) · [Build script](build.ps1)

## Research references

The working set and cache management research drew on [Mem Reduct](https://github.com/henrypp/memreduct), [WinMemoryCleaner](https://github.com/IgorMundstein/WinMemoryCleaner), and [mimalloc](https://github.com/microsoft/mimalloc). Local research notes and third-party source snapshots are excluded from this repository. Neither building nor testing requires them.
