# MacBar — development notes

A running log of how MacBar was built and why things are the way they are.

## Goal
Replace the Windows 11 taskbar with a macOS-style layout:
- **Dock** (bottom): centered, icons only, translucent, grows/shrinks with the number of apps.
- **Menu bar** (top): system menu + bold active-app name on the left; tray icons, weather,
  Wi‑Fi, sound, battery, date and time on the right.

## Toolchain decision
- No .NET SDK was installed on the dev machine, but every Windows 10/11 PC ships the
  .NET Framework 4.8 C# compiler (`C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe`)
  and WPF. MacBar is built with that, so **building needs no extra installs** and the app
  runs on any Windows 10/11 machine without a runtime download.
- Consequence: the code is limited to **C# 5** (no string interpolation, `?.`, `nameof`,
  expression-bodied members, auto-property initializers) and **no XAML compilation**:
  all UI is built in code; menu/tooltip styles are parsed from a XAML string at runtime.
- Built as x64 so P/Invoke pointer sizes are predictable.

## Architecture (src/)
| File | Purpose |
|---|---|
| `Native.cs` | All Win32 / shell / DWM / WLAN P/Invoke declarations and small helpers. |
| `Settings.cs` | Settings model, JSON load/save to `%APPDATA%\MacBar\settings.json`. |
| `Shell.cs` | Window enumeration (taskbar-eligible windows), app names, icon loading, launching, `.lnk` resolving. |
| `Theme.cs` | Colors, light/dark detection, blur (accent policy), window regions, menu styles; `AppBar` registration; `TaskbarHider`. |
| `TrayHost.cs` | Captures notification-area icons (see below). |
| `Status.cs` | Core Audio volume/mute, Wi‑Fi (wlanapi) + Ethernet state, battery. |
| `Weather.cs` | Open-Meteo weather + geocoding, caching, unit conversion, condition glyphs. |
| `Glyphs.cs` | Vector icons (Wi‑Fi, speaker, battery, Ethernet, system logo). |
| `Flyouts.cs` | Drop-down panels: volume slider, weather forecast. |
| `TopBar.cs` | Shared `BarWindow` base + the top menu bar. |
| `Dock.cs` | The bottom dock. |
| `SettingsWindow.cs` | Settings UI. |
| `App.cs` | Entry point, lifecycle, cleanup. |

## Key techniques
### Hiding the Windows taskbar
- Set the taskbar to auto-hide (`SHAppBarMessage(ABM_SETSTATE)`) so it stops reserving
  screen space, then `ShowWindow(SW_HIDE)` on `Shell_TrayWnd` / `Shell_SecondaryTrayWnd`.
- A 400 ms timer re-hides it if Explorer shows it again (e.g. when Start opens).
- The original auto-hide state is saved to settings **before** changing it, so it can be
  restored on exit, after a crash (next launch), or with `MacBar.exe --restore`.

### Reserving screen space
Both bars register as Windows **app bars** (`ABM_NEW` / `ABM_QUERYPOS` / `ABM_SETPOS`), so
maximized windows stop below the menu bar and above the dock (dock reservation is optional).
`SetPos` skips `ABM_SETPOS` when the rectangle hasn't changed, to avoid notification loops
between our two app bars. `ABN_FULLSCREENAPP` hides both bars for full-screen apps/games.

### Tray icons
Windows 11 draws its tray in XAML with no public API to enumerate icons. MacBar uses the
approach alternative shells use:
1. Register a window class named `Shell_TrayWnd` in our process and create a hidden,
   topmost window with it. `Shell_NotifyIcon` sends `WM_COPYDATA` to the *first* window of
   that class in Z-order, which is now ours.
2. Parse the `NOTIFYICONDATA` (32-bit handle layout) to track add/modify/delete/version.
3. **Forward every `WM_COPYDATA` unchanged to Explorer's real taskbar**, so Explorer and
   the apps behave exactly as before (this also covers `SHAppBarMessage`, which uses the
   same channel).
4. Broadcast `TaskbarCreated` so already-running apps re-add their icons.
5. Clicks are delivered to the owning app via its callback message, matching Explorer's
   format for `NOTIFYICON_VERSION_4` vs older apps, after `AllowSetForegroundWindow`.
A 3 s timer re-claims the top Z-order spot if Explorer restarts, and prunes icons whose
owner window died.

### Blur and transparency
- Tint is drawn by WPF (`AllowsTransparency`), opacity 0–100 % (default 20 %).
- Blur uses the undocumented `SetWindowCompositionAttribute` accent policy:
  None / Light (`ACCENT_ENABLE_BLURBEHIND`) / Strong (`ACCENT_ENABLE_ACRYLICBLURBEHIND`).
- Readability on any wallpaper: a soft drop-shadow "halo" in the contrasting color behind
  text and icons, plus a faint border on the dock.

### Status items
- **Wi‑Fi**: `WlanQueryInterface(wlan_intf_opcode_current_connection)` → SSID + signal
  quality (offset 576 in `WLAN_CONNECTION_ATTRIBUTES`). Falls back to an Ethernet glyph.
  Click → `ms-availablenetworks:` (Windows network flyout).
- **Sound**: Core Audio `IAudioEndpointVolume` via hand-written COM interop. Click → custom
  volume flyout with slider/mute; mouse wheel changes volume ±2 % per notch.
- **Battery**: `GetSystemPowerStatus`; hidden when `BatteryFlag == 128` (no battery).
  Click → `ms-settings:batterysaver`.
- **Date/time**: formats come from the user's Windows region settings (`MonthDayPattern`
  with abbreviated month + `ShortTimePattern`), refreshed when the locale changes.
  Click → Win+N (calendar + notifications).
- **Weather**: [Open-Meteo](https://open-meteo.com) — free, no API key. Location is chosen
  manually in Settings via Open-Meteo geocoding (no Windows location access). Stored in °C,
  displayed in °F (default) or °C. Refreshes every 30 min, cached to
  `%APPDATA%\MacBar\weather.json`; when offline the last data is shown and marked offline;
  hidden if nothing has ever loaded.

### Full-screen hiding
macOS hides the menu bar and dock for full-screen apps. Windows' `ABN_FULLSCREENAPP`
notification proved unreliable on Windows 11, so `App.CheckFullscreen` polls every 500 ms:
if the foreground window is on the primary monitor, covers the whole screen and has **no
caption** (F11 browsers, video players, games), both bars hide. Maximized windows have a
caption, so they don't trigger it.

### Installer
`installer/Setup.cs` is a small WinForms program with `MacBar.exe` embedded as a resource
(`/resource:` at compile time), so the installer is one self-contained `.exe`.
- Per-user install to `%LOCALAPPDATA%\Programs\MacBar`, `asInvoker` manifest → no UAC prompt
  (the manifest also stops Windows' "setup.exe needs admin" heuristic).
- Start menu: MacBar, Restore Windows Taskbar, Uninstall MacBar.
- `HKCU\...\Uninstall\MacBar` entry so it shows in Apps & Features; optional `HKCU\...\Run` entry.
- The installer copies itself as `Uninstall MacBar.exe`; `/uninstall` stops MacBar, runs
  `MacBar.exe --restore`, removes everything, and deletes itself via a delayed `cmd` call.
- Before replacing files it kills any running MacBar and restores the taskbar first.

## Log
- **2026-11-02** — Project started. Wrote Native, Settings, Shell, Theme (+AppBar,
  TaskbarHider), TrayHost, Status, Weather, Glyphs, Flyouts, TopBar, Dock, SettingsWindow, App.
  Compiled first try with the built-in `csc.exe`.
- First run: both bars, tray capture, dock grouping and icons all worked.
  - Bug: File Explorer pinned twice. Windows 11's Explorer taskbar pin is a shell shortcut
    with no target path (only AUMID `Microsoft.Windows.Explorer`), so the "is Explorer already
    pinned?" check missed it. Fixed the import + a one-time cleanup of existing settings.
- Feedback round 1:
  - *Icons too tight* → dock spacing now scales with icon size (~7 px at 48 px), more bar
    padding, slightly wider tray icon hit areas.
  - *Windows should use the whole screen (FancyZones)* → the dock no longer reserves space by
    default. Both bars still register as app bars but with **zero thickness** when not reserving,
    so Windows still treats them as app bars.
  - *Desktop icons hidden under the top bar* → the menu bar reserves its 28 px strip by default
    (like macOS, where windows never go under the menu bar). Both behaviors are toggles in Settings.
  - *Sound panel opened on the other monitor* → the flyout measured its width before it existed
    (width 0), so the right-edge clamp failed. Now it is shown off-screen, laid out, then clamped
    to the primary screen.
- Bug: `MacBar.exe --restore` hung forever on a multi-monitor PC. Showing a taskbar window
  while iterating with `FindWindowEx(..., after, ...)` reorders the Z-order, so the walk never
  ended. Now all taskbar windows are collected first, then shown/hidden with `ShowWindowAsync`.
  Found because the uninstaller's restore step never returned.
- Feedback round 2:
  - *Hide on full screen like macOS* → custom full-screen detection (see above).
  - *Redesign Wi‑Fi, notifications and calendar (macOS + Linux inspired)*:
    - Wi‑Fi panel (macOS Control Center style): on/off switch, connected network in a blue badge,
      Known / Other Networks sections, lock icons, connect via saved profile (`WlanConnect`),
      disconnect, background scan (`WlanScan`), refreshes every 3 s. New networks hand off to the
      Windows panel for the password.
    - Calendar panel (GNOME date-menu style): weekday + long date header, month grid that follows
      the region's first day of week, today in an accent circle, month navigation + Today.
    - Notifications: Windows only lets packaged apps read notifications (`UserNotificationListener`
      needs package identity), so the panel has a Notifications card with "Show Notifications"
      (Win+N) and "Do Not Disturb…" buttons instead of a list.
- Installer built and tested with `/quiet` install + uninstall (files, shortcuts, registry
  entries all created and removed).
- Published v1.0.0 to GitHub.

### 2026-11-03 — feedback round 3 (v1.1.0)
- *Icons look a little blown up* → default dock icon size 48 → 44 px (existing settings migrated
  via a new `SettingsVersion` field), menu-bar glyphs scaled to 92 %.
- *Icon quality* → the dock used to ask the shell for 96 px icons and let WPF shrink them, i.e. two
  resampling passes. Now `IconLoader.LoadSharp` takes the 256 px icon and downsamples it **once**
  with GDI+ high-quality bicubic to the exact on-screen pixel size, so WPF draws it 1:1. Old apps
  that only have small icons come back as a small image in the corner of a 256 canvas; those are
  detected (content ≤ 1/3 of the canvas) and cropped first.
- *Sound has no output switcher* → the sound panel lists active playback devices
  (`IMMDeviceEnumerator.EnumAudioEndpoints`) with the current one highlighted. Switching uses
  `IPolicyConfig.SetDefaultEndpoint` for all three roles. It's undocumented, but it's what Windows'
  own sound settings use and has been stable since Windows 7.
- *Date and time should be one button* → merged into a single item ("Tue Nov 3  12:05 AM").
- *Clicking an icon again should close its panel* → clicking the bar doesn't activate MacBar, so an
  open panel never lost focus and the click opened a fresh copy. `Flyout.ToggleOff(key)` closes
  the open panel instead.
- *Taskbar not automatically hiding* → the dock now auto-hides like macOS by default: it slides
  below the screen edge (~180 ms smoothstep) and comes back when the cursor touches the bottom
  edge of the primary screen. It stays up while hovered, while a dock menu is open, or while
  dragging. Settings → "Hide the dock": Never / Always (macOS) / When a window overlaps it
  (Ubuntu-style "intellihide": hides only when the focused window covers the dock area).
- Bug: open File Explorer windows showed up as a separate dock icon because the Windows 11
  Explorer pin has only an AUMID and Explorer windows have none. Special-cased in `DockItem.Matches`.
- Repo: removed the Claude co-author trailer from history at the user's request (amended the
  first commit, force-pushed, re-pointed the v1.0.0 tag).
- Process bug: patching files with PowerShell 5.1 `Get-Content -Raw` reads UTF-8 (no BOM) as
  Windows-1252, which garbled "…", "→", "‑" (e.g. menu text "Settings…"). Repaired by reversing
  the mis-decoding; all edits now go through an encoding-safe editor.

### 2026-11-03 — feedback round 4: Control Center, Now Playing, sharper icons
- **WinRT from the built-in compiler.** Bluetooth/airplane/media need WinRT APIs. `csc` can reference
  the `.winmd` files in `C:\Windows\System32\WinMetadata`, but `await` on WinRT operations normally
  needs `System.Runtime.WindowsRuntime`, which expects the SDK's merged `Windows.winmd` (not on
  normal PCs). Solution: our own `GetAwaiter` extension for `IAsyncOperation<T>` (`WinRt.cs`) that
  completes a `TaskCompletionSource` from the operation's `Completed` callback.
- **Control Center** (`ControlCenter.cs`), modeled on macOS:
  - Connectivity module: Wi‑Fi and Bluetooth via `Windows.Devices.Radios` (`Radio.SetStateAsync`);
    Airplane Mode via the RadioManagement COM API (`IRadioManager`, CLSID 581333F6…), the same one
    Quick Settings uses. Circle = toggle; clicking "Wi‑Fi" opens the network list.
  - Tiles: Do Not Disturb (no public API to toggle it → opens notification settings) and Screen
    Mirroring (Win+K cast flyout).
  - Display brightness: laptop panels via WMI `WmiMonitorBrightnessMethods`, external monitors via
    DDC/CI (`dxva2` `SetMonitorBrightness`, ~60 ms per call → background writer that only sends the
    latest value). Hidden if the monitor doesn't support either.
  - Sound slider and a Now Playing card.
- **Now Playing "island"** (`NowPlaying.cs`): black pill centered in the menu bar (the empty middle of
  the ultrawide), à la Dynamic Island: album art, title, animated green equalizer bars while playing;
  hover widens it to show artist + prev/play/next; click drops a player card with the album art
  blurred (60 px Gaussian) and darkened as the backdrop, big art, "Playing from Spotify", a seekable
  progress bar (position is extrapolated between the app's sparse timeline updates) and transport
  controls. Uses `GlobalSystemMediaTransportControlsSessionManager`; album art read through
  `DataReader` because `AsStreamForRead` isn't available without the SDK.
- **Blurry icons, round 2:**
  - Menu bar: the hand-drawn vector glyphs sat on fractional pixels. Replaced with Windows 11's
    **Segoe Fluent Icons** font (hinted for 16 px), layered like the real taskbar (faint full glyph +
    signal/volume level on top), with `TextFormattingMode.Display` on all bars and panels. Removed
    the 0.92 scale transform, which itself was blurring things.
  - Dock: shrinking 256 → 44 px loses edge contrast; added a light 3×3 unsharp mask after the
    bicubic downsample (color clamped to alpha because the pixels are premultiplied).
- Published v1.1.0.

### 2026-11-03 — feedback round 5: app page + dock Apps button (v1.2.0)
(The user clarified they did *not* want a new app switcher; Windows' Alt+Tab stays.)
- **App page** (`Launchpad.cs`), modeled on macOS Launchpad:
  - App list = the shell's `shell:AppsFolder` (same source as Start → All apps, covers Store and
    desktop apps), read through `Shell.Application` COM on a background STA thread. Uninstallers,
    readmes, help files and web links are filtered out; duplicates by name dropped; sorted A–Z.
  - Icons load on that thread too (the icon cache got a lock), and the list is pre-warmed 6 s after
    startup so the page opens instantly. Only the resized 72 px icons are cached; caching the 256 px
    originals for ~300 apps would cost ~75 MB.
  - Full-screen window with acrylic blur + dark tint, search pill (live filter ranked: starts-with →
    word-starts-with → contains; Enter opens the top hit), paged grid that fills the screen (9 columns
    on ultrawide, 7 otherwise, up to 5 rows), page dots above the dock, wheel/arrow/PgUp/PgDn paging
    with a slide animation, zoom/fade in and out, Esc clears search then closes, clicking empty space
    closes (checked by walking up from the clicked element, because the search box is made of Grids
    too). Right-click an app → Open / Keep in Dock (desktop apps' `{KnownFolder}\path.exe` is expanded
    via `SHGetKnownFolderPath` so the new pin matches running windows).
- **Apps button**: first item in the dock, a vector tile with a 3×3 grid of colored squares; toggles
  the app page.
- **Icon fix (also fixes a dark square in the dock):** for apps that only ship small icons, asking the
  shell for 256 px returns either a solid plate or (Bambu Studio, Cisco Packet Tracer, ASUS DriverHub…)
  a *faint white outline frame* around an empty square with the icon tiny in the middle. `Padding()`
  detects both; framed → always use the 48 px icon, plated → use 48 px only if it isn't the same plate
  (some real icons are solid squares). Icons with no alpha channel now treat pure black as transparent.

## Round 6 – app page performance (1.2.1)
- Feedback: the app page was choppy and dropped frames when opening and paging.
- Cause: it was a full-screen `AllowsTransparency=true` window. WPF draws those as per-pixel-alpha
  layered windows, copying the whole 3440×1440 frame back to system memory on every frame. On top of
  that, every icon *and* every label had its own `DropShadowEffect` (~90 shaders per page, plus the
  off-screen pages).
- Fix:
  - Normal (non-layered) window. Transparency comes from DWM: the frame is extended over the whole
    client area (`DwmExtendFrameIntoClientArea(-1)`) with a transparent `CompositionTarget`, and
    acrylic stays on top.
  - `Window.Opacity` doesn't work without layering, so open/close fade the content root instead.
    `WS_EX_LAYERED` + `SetLayeredWindowAttributes` was tried and rejected: WPF's hardware output never
    shows up in such a window, so the page was invisible.
  - Each page is a `BitmapCache` (at device DPI), so sliding and zooming move textures.
  - Removed the label shadows; the dark tint already makes the labels readable.
- Measured with `MACBAR_DEBUG=1` (the log records frames per slide). After the fix, page slides run
  at ~70 fps, with at most one skipped frame.
- Control Center: the Screen Mirroring tile touched the Display card. Only the connectivity card had
  a bottom margin, and the stacked icon-over-label tiles made the right column the taller one. Moved
  the gap to the row, and the tiles now put the icon beside the label (macOS layout).
- Dock: NoMachine showed a blank page. Its windows belong to `nxplayer.bin`, and the shell only uses
  a program's own icon for `.exe` files, so a `.bin` gets the generic file icon. For a non-.exe (or
  an .exe with no icons), the dock now looks for a Start menu shortcut to the same exe or the same
  folder (`ShellUtil.ShortcutForIconless`). It uses that shortcut's icon, its name ("NoMachine"
  instead of "NoMachine Player Process"), and launches through it.

## Round 7 – Windows key, local search, 1.3.0
- Feedback: the GitHub download had no app page (the newest *release* was still 1.1.0; 1.2.x were
  only pushed as commits). Fixed by publishing 1.3.0 as a release.
- **Windows key → app page (and dock):** `WinKey.cs` installs a low-level keyboard hook on its own
  thread, so a busy UI thread can't make Windows skip it. A lone Win press/release (nothing else in
  between) opens or closes the app page. To keep the Windows Start menu closed, the hook swallows
  that Win *release* and replays it after an unassigned key (VK 0xE8); Windows only opens Start
  when Win comes up with nothing pressed in between. Our own injected keys carry a marker in
  `dwExtraInfo` and pass straight through. Win+R, Win+E, Win+Shift+S etc. are untouched. Tested:
  Win toggles the page, Start never appears, Win+R opens Run.
  - The page is activated right after our own injected input, so Windows lets it take focus.
  - The dock is held up (`DockWindow.HoldShown`) and raised above the page while it's open.
- **Search: apps, Settings and files, with nothing from the web.** While typing, the pages are
  replaced by sections:
  - Applications (up to two rows).
  - Settings (`SettingsCatalog`: ~75 `ms-settings:` pages matched by name and keywords, e.g.
    "blue" → Bluetooth & devices and Night light).
  - Files & Folders, from the local Windows Search index (`Search.CollatorDSO` over OLE DB, scoped
    to the user profile; AppData, dot-folders and node_modules are skipped). Queries run on a
    background thread with a short debounce, and only the newest query's results are shown.
  - Enter opens the top result. Right-click a file → Show in File Explorer.
- **Empty pages 2+ on the app page:** the page strip (a horizontal StackPanel several screens wide)
  was inside a Grid, which "layout clips" a child to the space it was given, so every page past the
  first was cut off before the slide moved it into view. The strip now sits on a Canvas, which
  doesn't clip its children.
- **Square box around the rounded dock:** on this Windows 11 build (26200) the system blur
  (`SetWindowCompositionAttribute` accent) is painted over the whole window rectangle and ignores the
  rounded `SetWindowRgn`. Tried and rejected:
  - Non-layered DWM window: same result.
  - `DwmEnableBlurBehindWindow` with a rounded blur region: same result.
  - `DWMWA_WINDOW_CORNER_PREFERENCE`: only rounds to a fixed ~8 px, plus a system shadow.
  The dock now skips the system blur and draws only its rounded tint, 15 points denser when blur is
  on. The menu bar is a full-width rectangle, so it keeps its blur.
- **Desktop icons under the menu bar again:** the desktop work area had no strip for the menu bar,
  even though MacBar's app bar was registered and positioned. The 1.2.0 build behaved the same, so
  it wasn't a code regression. With its taskbar hidden, Explorer recalculates the work area lazily
  and on this build leaves our top app bar out.
  - Every time anything announced a work-area change system-wide, Explorer recalculated and wiped
    the strip again, within about 2 s.
  - Fix: `App.EnsureWorkArea()` runs every 2 s and after settings changes. If the work area doesn't
    match (menu bar strip on top, dock strip at the bottom when reserved), it sets it with
    `SPI_SETWORKAREA` *without* a broadcast and sends `WM_SETTINGCHANGE` only to the desktop window,
    so the icons move.
  - Tested from a wiped work area: corrected once at startup, then stable.
  - On quit the full screen is given back before the Windows taskbar returns.

## Round 8 – tidier menu bar, hideable tray icons, demo screenshots
- **Duplicate tray icons removed:** Windows' own sound ("Realtek Digital Output: 100%"), microphone
  in use, and Bluetooth Devices icons (plus network and power, if they ever appear) are skipped,
  matched by their fixed shell GUIDs and the Bluetooth window class. The menu bar and Control Center
  already show these. Safely Remove Hardware stays.
- **Hide any tray icon:** Settings → Menu bar lists the current tray icons with checkboxes.
  Unchecking one stores its key (program file name + icon GUID or id, stable across restarts) in
  `HiddenTrayIcons`. Tested by hiding Windows Security.
- **Demo mode (`--demo`) for README screenshots:** the real UI with placeholder content:
  - Generated gradient app tiles in the dock and app page, and no real running apps.
  - No tray icons and no file search results.
  - Wi‑Fi shown as "Home Wi-Fi".
  - A fake song (with art, progress and play/pause) and fake San Francisco weather.
  - A gradient wallpaper window over the real desktop.
  - Settings are never saved in demo mode.
  - Shots are in `docs/screenshots/`; the ultrawide ones are cropped and scaled to 1600 px.


## Round 9: Shut Down, Restart and Log Out
- `ShellUtil.Open` treats its whole argument as a file name, so `shutdown.exe /s /t 0` failed with
  "The system cannot find the file specified" after the confirmation dialog. The bug affected all three items.
- New `ShellUtil.Power(args)` passes the arguments separately, with no console window. It does nothing in
  demo mode.
- **1.3.1 still didn't shut down:** clicking OK did nothing, and Windows logged no shutdown request.
  `ShellUtil.Power` now works like the Start menu: it turns on `SeShutdownPrivilege` (users have it,
  but it starts disabled) and calls `ExitWindowsEx`. If that fails, it falls back to `shutdown.exe` and
  shows the Windows error instead of failing silently. Confirmed on the real PC: event 1074 says
  "MacBar.exe has initiated the power off". Released as 1.3.2.

## Round 10: OpenRGB lighting menu
- New palette icon left of the weather. It opens a "Lighting" panel listing OpenRGB's saved profiles;
  click one to load it.
- Uses OpenRGB's SDK server on `127.0.0.1:6742` (`src/OpenRgb.cs`). Each request opens a short
  connection, sets the client name, negotiates protocol 4 (profiles need 2+), then sends packet 150
  (profile list) or 152 (load profile, name with a trailing NUL like OpenRGB's own client).
- Checks for the server at startup and every 15 s. The icon shows only while the server answers.
  Settings → Menu bar has a checkbox to turn it off.
- OpenRGB can't report the active profile, so the check mark is the last profile loaded from MacBar
  (`OpenRgbProfile` in settings).
- Dot colors come from the profile name ("Lavender", "Orange", "mint", ...). "off" shows a power
  ring, and unknown names show a rainbow.

## Round 11: Workspaces (replacement for PowerToys Workspaces)
- `src/Workspaces.cs` is the engine and `src/WorkspacesWindow.cs` is the editor and result notice.
  Open it from System menu → Workspaces. The menu style gained submenu support (arrow + popup) for this.
- **Window identity:** program file name, plus `|profile:<dir>` / `|app:<id>` from the window's
  `System.AppUserModel.RelaunchCommand`. Chrome writes `--profile-directory` there, so each Chrome
  window maps to its profile. A saved key without a profile matches any profile (PowerToys imports).
  - UWP frames use `uwp:<aumid>`.
  - Steam's windows belong to steamwebhelper.exe, but their relaunch command is steam.exe, so the key
    is steam.exe.
  - Windows on other virtual desktops (cloaked by the shell) still count as open.
- **Launch commands:**
  - The window's relaunch command, if it has one.
  - Store apps: the package app ID (`GetApplicationUserModelId` on the process, falling back to
    AppxManifest; Spotify.exe isn't a declared entry point).
  - Squirrel apps (Discord): `Update.exe --processStart`, because the `app-x.y.z` folder changes with
    every update.
  - Otherwise the exe.
- **Arranging** (background thread, per-monitor DPI aware):
  - Match open windows to apps: same key first, then title, then distance to the target.
  - Open only unmatched apps that are checked, once per key.
  - Wait for new windows, preferring windows that weren't there before. Skip tiny splash windows, and
    re-match if a window disappears.
  - Placement: `SetWindowPos` with the invisible-border delta (`DWMWA_EXTENDED_FRAME_BOUNDS` vs
    `GetWindowRect`), done twice for DPI changes. Then maximize or minimize if saved that way.
  - Re-check at 0.6, 1.5, 3 and 6 s and re-place anything that moved itself.
  - Windows already in place aren't touched.
  - The result notice appears once everything is placed; re-checks continue after.
- **Monitor resolution:** same position and size, else same device name, else same size, else primary.
  Positions scale if a monitor's resolution changed.
- **Sign-in:** one workspace can run at sign-in, either opening missing apps or only arranging. It runs
  only when Windows has been up less than 10 minutes, and watches for 90 s.
- **Tested with Notepad:**
  - Opened once and placed exactly (frame 1300,320 840×560).
  - A second run opened nothing.
  - Moved to the left monitor, "arrange only" brought it back.
  - Maximized onto the middle monitor, then minimized, then back to normal all worked.
- Imported the PowerToys workspace (8 apps). Its rects include invisible borders; a ≤8 px overhang
  past a monitor edge is treated as border.

## Round 12: FancyZones, microphone, full-screen games

- **FancyZones zones under the menu bar.** FancyZones sizes its zones from the monitor work area and
  re-reads it on `WM_SETTINGCHANGE(SPI_SETWORKAREA)`. MacBar sets the work area quietly (a broadcast
  makes Explorer drop our strip), so FancyZones kept the full-screen 3440x1440 it read while the
  Windows taskbar was being hidden. Its log showed `work area rect = 3440x1440`.
  - `EnsureWorkArea` now also sends `WM_SETTINGCHANGE(SPI_SETWORKAREA)` to every top-level window
    outside Explorer, from a background thread with `SMTO_ABORTIFHUNG`, 200 ms each.
  - It has to be sent, not posted: `PostMessage` fails with error 1159 (ERROR_MESSAGE_SYNC_ONLY).
  - Verified: FancyZones then logged 3440x1412.
- **Microphone.** `AudioController.Inputs()` (capture endpoints; default = console role) and
  `MicMuted()` / `SetMicMute()` on the default capture endpoint. The sound panel has an Input list
  (`SetDefault` works for capture devices too) and an on/off switch in its header.
- **Full-screen games.**
  - While a full-screen window hides the bars, opening the app page (Windows key) shows both bars
    again and raises them above the game.
  - Holding the mouse at the top edge for 250 ms slides the menu bar down. It stays while the mouse
    is on the bar, on any MacBar window (menus, panels) or a MacBar panel has focus, and hides 500 ms
    after the mouse leaves.
  - No peek while the game clips the cursor (`GetClipCursor` smaller than the virtual screen), so
    in-game mouse movement doesn't trigger it.
  - True exclusive full-screen (old DirectX) can't be drawn over; borderless/flip-model games can.
  - `BringToFront` moved from Dock to BarWindow.


## Round 13: settings redesign, dock magnification

- **Settings window** rebuilt in the style of the Ubuntu version's libadwaita preferences.
  - Tabs: Menu bar, Dock, Weather, General.
  - Grouped rounded cards, one setting per row (title, subtitle, control on the right).
  - Controls: switches, MacBar-styled dropdowns (a ContextMenu), MiniSliders, pill buttons and a
    slim scrollbar.
  - Follows the MacBar theme, including a dark title bar via DWMWA_USE_IMMERSIVE_DARK_MODE.
  - Changing the theme rebuilds the window in the new colors.
  - The General tab links to the Workspaces editor and shows the version.
- **Dock magnification** (`DockMagnify`, default 140%, set under Settings → Dock): the hovered icon
  grows to 1.4× and its neighbors to ~1.18× / 1.06×, anchored at the bottom. This replaces the old 1.1×
  single-icon hover.
  - The dock window now has transparent headroom above the bar (`Bar.Margin` top =
    `Headroom()`), so big and bouncing icons aren't clipped. The old rounded window region is removed.
  - Transparent pixels of a layered window pass clicks through, so the headroom doesn't block clicks.
  - Reserve-space thickness, the auto-hide "over the dock" test and intellihide overlap now use the
    bar's top (`baseY + pxHead`), not the window's.
- Pitfall: XAML in a C# verbatim string inserted through a single-quoted shell command lost all its
  `'` quotes. XamlReader then threw inside `ShowSettings`, and the window silently never opened.

## Round 14 — Ubuntu version moved into this repo (2026-11-13)
- The Ubuntu port (GNOME Shell extension) now lives in `ubuntu/`; its own dev log is `ubuntu/NOTES.md`.
  It was briefly published as a separate repo, ernest-it/MacBar-Ubuntu.
- Shipped as a .deb (`MacBar-Ubuntu.deb`, package `macbar`) instead of install.sh/uninstall.sh:
  - Installs the extension system-wide to `/usr/share/gnome-shell/extensions/` and the schema to
    `/usr/share/glib-2.0/schemas` (dpkg's glib trigger compiles it).
  - `postinst` runs `/usr/libexec/macbar/macbar-setup --enable` as each signed-in user (found via
    `/run/user/*/bus`): MacBar on, Ubuntu Dock / Dash to Dock added to `disabled-extensions`.
  - `/etc/xdg/autostart/macbar-setup.desktop` does the same once for other users at sign-in. A marker
    file (`~/.config/macbar/.setup-done`) stops it re-enabling MacBar after the user turns it off.
  - `prerm` runs `--remove`: MacBar off, the docks taken back out of `disabled-extensions`.
  - Built with `test/build-deb.sh`; `test/deb-test.sh` installs it with apt while a session bus is
    running, checks the shell loads it (State ACTIVE) and removes it. Passed on 24.04, 25.04 and 25.10.
- **Every release must carry `MacBar-Ubuntu.deb`** next to `MacBar-Setup.exe`, so the latest release
  always has both.

## Round 15 — dock hiding setting, smoother animations, Ubuntu Dock hand-off (2026-11-13)
- Settings → Dock has a "Hiding" card: a **Hide the dock automatically** switch, then "When to hide"
  (Always like macOS / When a window overlaps it) while it's on, or "Keep maximized windows above
  the dock" while it's off. New installs default to a dock that never hides (and reserves its space).
  Same on Ubuntu (an Adw.ExpanderRow with an enable switch; schema default `never`).
- Smoothness (Windows):
  - The dock slide ran one fixed step per 16 ms DispatcherTimer tick, but the timer really fires on the
    ~15.6 ms system tick and unevenly, so the slide stuttered. The timer now only decides shown/hidden;
    the slide runs on `CompositionTarget.Rendering` (once per frame) and advances by elapsed time (200 ms).
  - Removed the halo DropShadowEffect from the dock panel (the dock has its own tint). With it, every
    frame of the hover magnification re-rendered an effect over the whole panel.
  - The app page (Windows key) rebuilt every page of tiles on each open. It now reuses them unless the
    app list or layout changed.
- Smoothness (Ubuntu): the dock checks the pointer every 40 ms instead of 100 ms, so it starts to slide
  up as soon as the mouse reaches the edge.
- Ubuntu bug from the first real install (24.04.4): the .deb's postinst turned Ubuntu Dock off right away,
  but GNOME only loads a newly installed extension at the next sign-in, so until then there was no dock
  and the plain GNOME top bar. Now MacBar itself turns Ubuntu Dock / Dash to Dock off in `enable()`
  (after `startup-complete` at sign-in: Ubuntu Dock throws if it's disabled before its startup animation)
  and back on in `disable()` unless the screen is just locking. `macbar-setup --enable` only enables
  MacBar. `test/deb-test.sh` now installs the real Ubuntu Dock and checks the hand-off both ways.

## Round 16 — Ubuntu: windows open from / minimize to the dock (2026-11-13)
- Minimize/unminimize flew to the top-left corner: GNOME animates toward the window's *icon geometry*,
  which Ubuntu Dock sets and MacBar's dock didn't. The dock now calls `set_icon_geometry()` (Mtk.Rectangle)
  for every window of every dock app, using the icon's resting position (ignoring auto-hide translation and
  magnification). Re-synced on allocation changes, show/hide, window-created and **map** (GNOME 49 maps a
  window ~1 s after creating it, and geometry set before that didn't stick).
- New windows grow out of their app's dock icon (or the middle of the dock if the app has no icon yet):
  on `global.window_manager` 'map' (connected after GNOME's own handler) we `remove_all_transitions()`,
  which makes GNOME's onStopped run `_mapWindowDone` (resets the actor and completes the map), then ease
  translation/scale from the icon (320 ms, EASE_OUT_EXPO) with a quick fade-in. Skipped for non-normal,
  transient, full-screen and non-primary-monitor windows, in the overview, and when animations are off.
  Setting: Dock → "Windows open from the dock" (`open-from-dock`, default on).
- Test gotcha: GNOME inhibits animations on software rendering (`St.Settings.enable_animations` is false
  in the Docker shell), so the self-test uninhibits them around the launch check.
- Self-test now 29 checks (open-from-dock, open animation settles, minimize goes to the dock icon); passes
  on 24.04 and 25.10.

## Round 17: music controls always shown (Windows + Ubuntu)

- New setting "Always show music controls" (Menu bar → Items): the Now Playing island keeps the artist and
  back / play-pause / skip visible instead of only on hover. Windows: `Settings.NowPlayingExpanded`;
  `NowPlayingIsland.SyncExpanded()` (hover OR setting) runs on enter/leave, on track change and from
  `TopBar.Rebuild()` after settings are applied. Ubuntu: `now-playing-expanded` key.
- Ubuntu's island had no inline controls at all before (only the click-open player): added an artist
  label and three small St.Buttons, shown on hover / while the player is open / with the setting.
- GNOME 49 gotcha: a press on an St.Button inside a PanelMenu.Button still reaches the panel button's
  `vfunc_event`, which toggles the menu (and its grab cancels the button's click). The island overrides
  `vfunc_event` and skips the toggle when the press lands inside its controls (`stage.get_event_actor`).
- Test: `test/fake-player.js` is a gjs MPRIS player run by run.sh; the self-test checks the island shows
  the track, hides controls until hover, shows them with the setting, that clicking skip in the bar
  changes the track without opening the player, and that they hide again. 35/35 on 24.04 and 25.10.

## Round 18: admin (UAC) prompts reachable from the dock (Windows + Ubuntu)

- Report: an admin prompt that stayed in the taskbar couldn't be opened from MacBar; the only way was to
  quit MacBar and click it on the Windows taskbar.
- Cause (Windows): when the app asking for admin rights isn't in the foreground, Windows holds the prompt
  back and shows a flashing taskbar button instead. It's a window from `consent.exe` (SYSTEM) with class
  `$$$Secure UAP Dummy Window Class For Interim Dialog`, and clicking the button is what opens the prompt.
  MacBar hides the taskbar and didn't listen for flashes, so nothing pointed at it.
- Fix (Windows):
  - The dock registers as a shell hook window (`RegisterShellHookWindow`, the "SHELLHOOK" message Explorer's
    taskbar gets). `HSHELL_FLASH` marks a window as wanting attention until `HSHELL_WINDOWACTIVATED`; its
    icon bounces (again every 3 s while it waits) and an auto-hidden dock comes up for 3 s. Flashing windows
    are listed even if the taskbar rules would skip them, and a click goes to them first.
  - consent.exe windows are always listed, as "User Account Control" with the imageres.dll shield (-78).
  - `WindowTracker.Activate` now works like the taskbar: it focuses `GetLastActivePopup()`, falls back to
    `SwitchToThisWindow`, and returns whether the window got the foreground.
  - Activating the button window may not open the prompt (unverified against a real held-back prompt:
    Windows wouldn't produce one on demand). So 1.2 s after the click, if the button is still there, no secure desktop took
    over (the foreground window would be NULL) and no prompt dialog is in front, `TaskbarHider.Reveal()`
    brings the real taskbar back (auto-hide off) and hides the dock until the button goes away (2 min at
    most). `EnsureWorkArea` leaves the work area alone meanwhile. Right-click → Show Windows Taskbar does
    the same by hand.
- Test: a stand-in window with the same class name, shown minimized without focus and flashing. The dock
  listed and bounced it at once; the click activated it; the taskbar came back, its button opened the
  window, and the taskbar hid again when the window closed. A real held-back prompt couldn't be produced
  on demand (Windows showed the full prompt each time).
- Ubuntu: the dock left out every `skip_taskbar` window, which includes an app's own dialogs (password
  prompts among them). Windows that demand attention or are urgent are now listed, sorted first, opened
  by a click, and make the dock bounce the app (`window-demands-attention`, `window-marked-urgent`).
- Ubuntu: the full-screen peek raised `panelBox` to the top of `uiGroup` and never put it back, so after
  one peek the menu bar sat above GNOME's dialogs (the polkit password prompt) and the lock screen. It now
  goes just below `modalDialogGroup` during the peek and back to its old place after. New checks for both:
  39/39 on 24.04, 25.04 and 25.10.

## Round 19: Windows key shows open windows, double tap opens the app page (Windows + Ubuntu)

- Request: like Ubuntu, one press of the Windows key should show all open windows with the apps (dock) at
  the bottom; a double press should open the app page as before.
- Windows: new `OverviewWindow` (src/Overview.cs).
  - Same window setup as the app page: full screen on the primary monitor, not layered, DWM frame extended,
    acrylic accent. It has to be non-layered: DWM thumbnails don't draw on layered windows.
  - Every window `WindowTracker.GetAppWindows()` lists (minus UAC entries) gets a DWM thumbnail
    (`DwmRegisterThumbnail`), so they stay live. Window rects are read with the thread switched to
    per-monitor-v2 so they're physical pixels, and `rcSource` is the extended frame bounds so the invisible
    resize borders aren't drawn.
  - Layout: the row count that gives the largest total thumbnail area (scale capped at 0.6, 0.7 for a single
    window), rows centered, title and app icon under each thumbnail. The area runs from below the menu bar
    to above the dock.
  - Opening animates each thumbnail from its window's real position to its grid spot (ease-out, 230 ms,
    stepped per rendered frame with `DwmUpdateThumbnailProperties`); closing reverses it. Minimized
    windows have no usable thumbnail, so they get a card with the app icon (dock-style icon lookup,
    so Store apps like Settings have theirs).
  - Click switches to the window (activated while the overview still covers the screen, then hidden),
    middle-click sends WM_CLOSE and re-lays out once it's gone, arrows/Tab + Enter, Esc. Typing hands the
    text to the app page's search (`LaunchpadWindow.Open(query)`). Losing focus closes it.
  - `App.OnWinKey`: tap = overview; a second tap within the double-click time (+50 ms, at least 350 ms)
    while the overview is open = app page; a tap while either is open closes it. The app page is opened
    *before* the overview is hidden: hiding first let Windows give focus to another window, whose
    activation then closed the app page right away.
  - If `Activate()` doesn't get the foreground, the overview taps Alt and retries (same trick as
    `WindowTracker.Activate`).
  - The dock is held up and the bars come back over full-screen apps for the overview too.
- Test (on the real desktop, 3440x1440, 18 windows): one tap showed the overview with the dock and had focus;
  Esc and a second tap closed it; a double tap opened the app page and it stayed open; a click on a
  thumbnail switched to that window.
- Ubuntu: GNOME already does this (overviewControls.js: a second overlay-key press while the overview is
  still opening shifts to the app grid). MacBar's Super→app grid override is now off by default
  (`super-opens-apps` false, still in Settings as "Super key goes straight to the app grid"). New checks:
  one press = window picker with the dock, two quick presses = app grid. 42/42 (MacBar/ubuntu) and 33/33
  (MacBar-Ubuntu) on 24.04, 25.04 and 25.10; one 25.10 run had the second press land after the opening
  animation (which closes the overview, by GNOME's design) and passed on two reruns.
- Workspaces editor (Windows): the name looked like a heading, so renaming was hard to find. It's now a
  bordered text field under a "Name" label with a **Rename** button (focuses it with the name selected);
  double-clicking a workspace in the list does the same, Esc puts the old name back. The name used to be
  saved only on LostFocus, which doesn't fire when the window closes; it's now also saved on close and
  when switching to another workspace (deferred, since saving refreshes the list).

## Round 20: admin windows, Sound Settings, Bluetooth in the sound menu (Windows)

- Report: Task Manager and Rufus, once minimized, didn't come back from the dock and couldn't be quit there.
  - Cause: both run as administrator and MacBar doesn't. Windows (UIPI) refuses `ShowWindow` and `WM_CLOSE`
    from a normal program with error 5. `SetForegroundWindow` did work, on the still minimized window, so
    `Activate` took that for success and never reached `SwitchToThisWindow`.
  - Fix: `WM_SYSCOMMAND` is let through, so `WindowTracker.Minimize/Close/Restore` fall back to
    SC_MINIMIZE / SC_CLOSE / SC_RESTORE. Used by the dock and the overview.
- Report: Sound Settings… didn't bring up the settings. When Settings is already running in the background,
  its window can come back behind the others without focus. `ShellUtil.Open` now waits up to 5 s for the
  Settings window (by AUMID) and activates it, for every `ms-settings:` link.
- Request: connect known Bluetooth devices from the sound menu. `BluetoothAudio` lists paired audio devices
  (endpoints Windows keeps as "unplugged", grouped by container id) and connects one with
  KSPROPERTY_ONESHOT_RECONNECT on its driver filter, waits for the output and makes it the default.
  With Bluetooth off, Windows may not list them.
- Test: MacBar's own code from a small test program at normal rights. Task Manager and msconfig minimized
  and came back, msconfig closed; Settings came to the front on the Sound page; both paired headsets were
  listed and their drivers report support for the connect request. Not tested: Rufus, and an actual connect.

## Round 21: Explorer ran out of GDI objects (white blocks, "System call failed") (Windows, 1.4.7, 2026-12-25)

- Report: File Explorer glitching, white blocks all over the desktop, "System call failed" when opening
  Explorer, PC slow. Twice in a week; an Explorer restart cleared it each time.
- Found: explorer.exe at exactly 10,000 GDI objects (the per-process cap), 9.9 GB of memory, 255,000 leaked
  section handles and 280 `Shell_SecondaryTrayWnd` windows instead of 2. After a restart it was back at
  10,000 in 2.5 hours.
- Trigger: the side monitors drop and reconnect many times an hour (60 s screen-off timeout). On every
  display change Explorer puts its own `Shell_TrayWnd` back in front of our stand-in tray window. The 3 s
  timer in `TrayHost` then reclaimed the spot *and* broadcast `TaskbarCreated`, so every app registered
  its tray icon with Explorer again, and Explorer leaks GDI objects on each of those rounds.
- Measured with `DisplaySwitch /internal` then `/extend`, four rounds each, GDI objects gained in Explorer:
  MacBar closed 0; before the fix 45; tray capture off 0; only the re-add broadcast off 0; taskbar hiding off made no
  clear difference.
- Fix: the timer only reclaims the front spot now. `TaskbarCreated` is still broadcast at startup and
  when Explorer restarts (the watchdog in App.cs). An icon an app adds while Explorer's window is in front
  is picked up at its next update (`HandleNotify` creates the entry on NIM_MODIFY too).
- Test: same four rounds with the fix: +3 GDI objects, twice. debug.log shows the re-add request only at
  startup.
- Unrelated but seen: Smart App Control (enforcing) blocked the unsigned MacBar.exe when it was started
  again during the test; the owner turned Smart App Control off.

## Round 22: Zones, MacBar's own FancyZones (Windows, 1.5.0, 2027-01-01)

- Asked for: windows that snap like a tiling desktop, with zones preset per monitor.
- `src/Zones.cs` is the engine, `src/ZonesWindow.cs` the editor. Open it from System menu → Zones or
  Settings → General → Zones. Layouts are saved in `%APPDATA%\MacBar\zones.json`.
- **Layout model:** a tree per monitor. A leaf is a zone; any other node splits its area in two, side by
  side (`cols`) or stacked (`rows`), with `Ratio` going to the first half. Three equal columns are a 1/3
  split followed by a 1/2 split. Monitors are matched by position and size, then by name and size.
  A monitor with no saved layout gets a default: 3 × 2 on an ultrawide, 2 columns on other landscape
  screens, 3 rows on a portrait one.
- **Dragging:** `SetWinEventHook(EVENT_SYSTEM_MOVESIZESTART..END)`. At the start a `WM_NCHITTEST` at the
  mouse tells a move from a resize (edge and corner codes 10 to 17 are ignored). A 16 ms timer then shows
  a click-through overlay of the zones on the monitor under the mouse and lights the nearest one. On drop
  the window is placed with the invisible-border delta, the same way Workspaces does it, after Windows
  finishes its own drop.
  - Only windows with a sizing frame are snapped, so fixed-size dialogs keep their size.
  - The size a window had before its first snap is remembered and given back when it is dropped outside
    the zones.
  - Setting: always snap (Shift skips one drag) or snap only with Shift.
- **Keyboard:** Win + arrow moves the focused window to the next zone in that direction, across monitors;
  a window not in a zone goes into the one it covers most. Handled in the `WinKey` hook, which swallows
  the arrow and sends the dummy key so releasing Win doesn't open Start. Win+Shift+arrow and
  Win+Ctrl+arrow are left to Windows. Can be turned off.
- **Gap:** one setting, 0 to 32 px, applied between zones and around the screen edge.
- **Editor:** monitors drawn to scale as a picker; presets (2/3 columns, 2/3 rows, 2 × 2, 3 × 2, wide
  middle, one zone); click a zone to split it across its longer side (Shift: the other way), drag a
  dividing line to resize (settles on 1/4, 1/3, 1/2, 2/3, 3/4), right-click to remove a zone.
- Tested: Notepad dragged to the top-left of the main monitor landed at 8,36 1136×694, exactly the first
  zone of 3 × 2 with an 8 px gap on the 3440×1412 work area. Not yet tested by hand: Shift to skip, the
  size give-back, Win + arrows, the editor.
- **First feedback: dragging stuttered badly, and one window landed behind the menu bar.**
  - The overlay was one transparent WPF window over the whole work area (`AllowsTransparency`), which
    WPF draws in software: about 5 million pixels re-blended on every highlight change. It is now one
    plain Win32 layered window per zone (`WS_EX_LAYERED` + `SetLayeredWindowAttributes` alpha, a solid
    accent brush, DWM rounded corners). Lighting a zone is one alpha change and the GPU does the blending.
  - The monitor list is read once per drag, not every tick, and the overlay compares the cached zone
    list by reference instead of building a key string each tick.
  - The drop no longer waits in the dispatcher's background queue: the window is placed at once, then
    looked at again after 120 and 240 ms and put back if Windows or the app moved it.
  - Behind the menu bar: right after MacBar starts, Windows still reports the whole screen as the work
    area until `EnsureWorkArea` runs. On the primary monitor the zones now always stay clear of
    `top.ReservedPx` and `dock.ReservedPx`, whatever the reported work area is.
  - Confirmed by the owner afterwards: dragging is snappy, no lag.
- PowerToys FancyZones can stay on while its own drag needs Shift: with "always snap", Shift makes MacBar
  stand aside, so the two don't both act on one drag.
## Round 23: zone editor, columns and rows (Windows, 1.5.1, 2027-01-01)

- Asked for: set the rows and columns directly instead of one button per grid size.
- The six fixed grid presets (2/3 columns, 2/3 rows, 2 x 2, 3 x 2) are replaced by two steppers, Columns
  (1 to 8) and Rows (1 to 6). Each click rebuilds the monitor as an even grid with `Zones.Grid`.
- The numbers are read back from the layout (distinct zone left edges and top edges), so they also show
  the size of a hand-shaped layout; stepping from one replaces it with an even grid.
- "Wide middle" and "One zone" stay as presets. Splitting, dragging lines and removing are unchanged.
- Builds and starts; the steppers have not been looked at on screen yet.
