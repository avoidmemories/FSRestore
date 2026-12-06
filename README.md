# FSRestore

Restores fullscreen apps (browsers, Discord, etc.) after a game with a custom resolution minimizes. Fixes the "window is technically maximized but visually shrunk" bug that happens when a stretched-resolution game alt-tabs out.
https://youtu.be/Jsb9qZlPKUY

<p align="center">
  <a href="https://youtu.be/Jsb9qZlPKUY">
    <img src="https://i.imgur.com/rIJyBb1.png" alt="Preview" width="600">
  </a>
</p>

## How it works

- You pick **games** (triggers) and **apps** (targets) in the UI.
- When a tracked game loses foreground, minimizes, closes, or changes display mode, the guardian restores selected target windows via `SetWindowPos` — no `SW_MAXIMIZE` animation and no focus stealing.
- It handles Alt+Tab, in-game minimize actions, an unexpected game exit, and the asynchronous return of a custom NVIDIA resolution. Win+D is treated as an explicit request for an empty desktop and is left alone.
- Remembers which apps were fullscreen before, so it only restores the ones that actually need it.
- Runs in the system tray; optionally starts with Windows.

## Restore methods

Choose a method with the gear button in the upper-left corner of the main window. The choice is saved and takes effect immediately.

### Stable — recommended

The original and most tested method. FSRestore checks the selected windows every 400 ms. When a tracked game stops being the foreground app, a damaged selected window is restored to the **current work area of its monitor**. Use this as the default for normal fullscreen games and ordinary resolution switches.

### Saved layout — experimental

Before a game becomes active, FSRestore saves the exact position and size of every selected fullscreen window. After the game loses foreground, it restores the saved rectangle instead of asking Windows for the current work area. This is intended for a rare driver failure where Windows temporarily reports the game's smaller resolution after the desktop should have returned. It can be less suitable if you intentionally move a window between monitors or change its size while preparing to play.

### Event-driven — no idle polling

FSRestore does not enumerate windows while the desktop is idle. It reacts to Windows foreground, minimize, destroy, and display-change events. Once a game exits the foreground it repairs immediately, then performs up to 12 short retries every 100 ms (at most 1.2 seconds) while NVIDIA/Windows completes the resolution transition. Choose it when minimizing background work is more important than using the long-tested 400 ms polling loop. A slow display driver can still delay the final correct restore until it reports the desktop resolution.

## Tech

.NET 8, WPF, Win32 P/Invoke (`SetWinEventHook`, `SetWindowPos`, `MonitorFromWindow`, `GetMonitorInfo`, `QueryFullProcessImageName`, `ExtractIconEx`, `DwmSetWindowAttribute`). No third-party UI libraries.

## Build

Requires .NET 8 SDK.
