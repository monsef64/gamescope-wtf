# Nest

**A small nested-window compositor for Windows.** Nest hosts one ordinary desktop app window inside its own fullscreen-capable surface. It is deliberately limited to window containment: it does not replace the Windows shell or change display modes.

> **Containment is not a security sandbox.** The app continues to run as a normal Windows process in your user session. Nest does not isolate files, memory, privileges, network access, or input from the rest of Windows.

## What it does

- Find a visible, running desktop window and host it inside Nest, or launch an `.exe` and attach its window when it appears.
- Let Windows Desktop Window Manager (DWM) composite that nested window inside Nest's surface.
- Track visible popups owned by the attached app (including newly created same-process popup-style windows) and nest them in the same surface, as with many native login/browser dialogs.
- Expand the surface to the current monitor without changing the desktop resolution or replacing the shell.
- Restore the target and tracked popups' original parents, styles, owners, and placements when you detach or close Nest.

Nest uses native Windows window parenting; it is not a custom Direct3D capture/composition engine. The first version hosts one window at a time and has no game patches, overlays, upscaling, input remapping, per-game profiles, recording, or display-mode management.

## Compatibility notes

Use a normal windowed or borderless-windowed app where possible. Exclusive-fullscreen games, packaged/UWP apps, elevated apps, and apps protected by anti-cheat or other window restrictions may refuse to nest or may not render/input correctly. Owned popups and new same-process popup windows are tracked; an unrelated helper-process window with no owner link cannot be associated reliably. Nest runs as the current user (`asInvoker`); it does not bypass UAC or anti-cheat. If a window cannot be attached, switch it to windowed mode and make sure both processes run at the same privilege level.

## Run from source

Requirements: Windows 10/11 x64 and the .NET 8 SDK.

```powershell
dotnet run --project src/Nest/Nest.csproj
```

The **Open Windows** list attaches an already-running window. **Launch an app** starts a selected executable and tries to attach its first visible window. Use **Detach** to return the window to its previous placement.

### Keyboard shortcuts

- `Ctrl + Shift + F` — toggle the fullscreen surface.
- `Ctrl + Shift + Q` — return from fullscreen to the Nest controls.

These shortcuts are registered only while Nest is running. If another app has claimed one, use the on-screen fullscreen controls instead.

## Build a portable Windows release

Build locally:

```powershell
dotnet publish src/Nest/Nest.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -o publish/win-x64
```

The repository includes [`.github/workflows/release.yml`](.github/workflows/release.yml). It builds a self-contained `win-x64` ZIP on pushes, pull requests, and manual dispatch. Pushing a `v*` tag also attaches the ZIP and SHA-256 checksum to a GitHub Release; a manual **Run workflow** dispatch uploads the build artifact without creating a release.
