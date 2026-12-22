# FancyShare

Share part of your screen in Teams, Discord, or any app that offers "share a window".

You draw zones on your monitors in a FancyZones-style editor. The active zone is mirrored into a window called **FancyShare – <zone name>**. Pick that window in the share dialog, then switch zones with hotkeys while you're sharing. The call stays on the same window, so you never have to re-share.

## Install

Requires Windows 10 2004 (build 19041) or later. No .NET install needed.

**PowerShell one-liner** (per-user install, no admin prompt):

```powershell
irm https://raw.githubusercontent.com/ctvw/FancyShare/main/install.ps1 | iex
```

**winget** (once the package is accepted):

```powershell
winget install ctvw.FancyShare
```

**Manual:** download `FancyShare-Setup-x.y.z.exe` (installer) or `FancyShare-x.y.z-portable.exe` (single exe, nothing installed) from [Releases](https://github.com/ctvw/FancyShare/releases).

The app isn't code-signed, so Windows SmartScreen may show "Windows protected your PC" the first time. Click **More info → Run anyway**.

To uninstall, use Settings → Apps, or run:

```powershell
& ([scriptblock]::Create((irm https://raw.githubusercontent.com/ctvw/FancyShare/main/install.ps1))) -Uninstall
```

Your settings are kept in `%AppData%\FancyShare`.

## Build and run

Requires Windows 10 2004 (19041) or later and the .NET 10 SDK.

```
dotnet build
dotnet run --project FancyShare
```

Single-file release build (needs the .NET 10 Desktop Runtime on the target machine):

```
dotnet publish FancyShare/FancyShare.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish
```

Add `--self-contained true` if the target machine doesn't have the runtime.

## Usage

| Action | Default hotkey |
|---|---|
| Share zone N | Ctrl+Alt+Shift+1 … 9 |
| Next / previous zone | Ctrl+Alt+Shift+→ / ← |
| Pause / resume (window shows black) | Ctrl+Alt+Shift+0 |
| Open zone editor | Ctrl+Alt+Shift+Z |

All hotkeys can be changed: zone hotkeys on the Zones page, the rest under Settings (gear button). If a hotkey is already taken by another app, the status line says so. The defaults use Ctrl+Alt+Shift because Ctrl+Alt alone is AltGr on many keyboard layouts and is used by some graphics drivers (Ctrl+Alt+arrows rotates the screen).

**Default zones** (primary monitor): **Centered**, a full-height 16:9 zone in the middle of the screen (2560×1440 on a 5120×1440 monitor), plus Left half and Right half. Zones can overlap.

**Zone editor:** one dimmed overlay per monitor.
- Templates: Columns, Rows, Grid, Priority. They fill that monitor's work area. The active template is highlighted, and changing **Zones** or **Spacing** re-applies it live. Editing a zone by hand detaches the layout from the template.
- **16:9 + 8:9 sides** (for 32:9 monitors) creates a centered full-height 16:9 zone with an 8:9 zone on each side. On 5120×1440 that's 1280 | 2560 | 1280. It uses exact pixel sizes with no spacing.
- **Add centered** adds a full-height 16:9 zone centered on that monitor. It can overlap other zones.
- Applying a template renames that monitor's zones to Zone 1…N, and they keep their hotkeys.
- Each zone gets its own color, and bigger zones are drawn underneath, so overlapping zones stay readable.
- Drag on empty space to draw a zone. Drag a zone to move it, and drag its edges to resize it.
- Zones snap to monitor edges and to other zones. Hold Alt to turn snapping off.
- Double-click a zone to rename it. Right-click a zone to split, fill, rename or delete it, or choose **Set size…** to type an exact width, height and X/Y position (in pixels, measured from the monitor's top-left). Set size also has **Center on monitor**, and Enter applies.
- Ctrl+S saves and Esc cancels. You can drag the toolbar out of the way.

Closing the main window sends the app to the tray, and sharing and hotkeys keep working. To quit, right-click the tray icon and choose Exit.

## Share window placement (Settings)

- **Off-screen** (default): the window is parked behind all other windows, with only 1 pixel at the right edge of the screen. Discord's picker skips windows that are completely off-screen, and that pixel is enough to keep it listed. You won't see it.
- **Behind windows**: the window stays on screen at the bottom of the Z-order. Use this if some app shows the off-screen window as black.
- **Preview window**: a normal window you can move around, showing a live preview. It's placed next to the zone, and you need to keep it outside the zone. A preview inside its own zone mirrors itself.

**Hide share window from taskbar** (Settings, on by default) removes the window's taskbar button with `ITaskbarList.DeleteTab`. The window itself is untouched, so pickers still list it. (Making it a tool window or giving it a hidden owner would hide it from pickers too.) The button is hidden again if Explorer restarts. Confirmed working with Discord.

## How it works

- `Capture/ShareOutput.cs` captures the zone's monitor with `Windows.Graphics.Capture`. It crops the zone on the GPU (`CopySubresourceRegion`) and presents the result to a flip-model DXGI swap chain on a plain Win32 window. When you switch zones, it restarts the capture session and resizes the swap chain. The window handle stays the same.
- The zone highlight and the editor overlays use `WDA_EXCLUDEFROMCAPTURE`, so they never show up in the share. For debugging or screenshots, set `FANCYSHARE_SHOW_OVERLAYS=1` to make them capturable.
- Settings are saved to `%AppData%\FancyShare\settings.json`. Zone coordinates are stored in physical pixels in virtual-screen space.
- UI: WPF + [WPF-UI](https://github.com/lepoco/wpfui) (Fluent/Mica, follows the Windows light/dark setting) and H.NotifyIcon for the tray icon.

## Releasing

1. Bump `<Version>` in `FancyShare/FancyShare.csproj` (optional; the tag sets the version).
2. Tag and push: `git tag v1.0.0 && git push origin v1.0.0`.
3. `.github/workflows/release.yml` builds a self-contained exe and the Inno Setup installer (`installer/FancyShare.iss`), then publishes a GitHub Release with both.

**winget, first time (manual):**

```powershell
winget install Microsoft.WingetCreate
wingetcreate new https://github.com/ctvw/FancyShare/releases/download/v1.0.0/FancyShare-Setup-1.0.0.exe
```

Use the package identifier `ctvw.FancyShare` and license `MIT`, then let wingetcreate submit the pull request to `microsoft/winget-pkgs`. Review takes a few days.

**winget, later versions (automatic):** `.github/workflows/winget.yml` opens the update pull request after each release. One-time setup: fork `microsoft/winget-pkgs` to the `ctvw` account, then add a classic token with the `public_repo` scope as the repo secret `WINGET_TOKEN`.

## License

MIT, see [LICENSE](LICENSE).
