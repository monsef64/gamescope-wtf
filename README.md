# Nest

**A small native Win32 C app for hosting Windows games and desktop apps.** Nest uses ordinary Windows controls—no custom skin, themed dashboard, display driver, shell replacement, or custom compositor.

> **Window containment is not a security sandbox.** Hosted apps still run as ordinary processes in your Windows user session. Nest does not isolate files, memory, privileges, network access, or input from the rest of Windows.

## How it works

- The control window lists visible app processes (one suitable main window per process). Select a process to attach, or launch an `.exe` and let Nest look for its window.
- Each attached game gets a **separate top-level Nest host window**, apart from the process list and controls. Resize that window to resize the game; detach or close the host to restore the game's original parent, styles, owner, and placement.
- Nest follows visible windows linked to the game's root through owner relationships, plus unowned popup-style windows from the same process. This keeps many native dialogs and CEF-style login/browser popups inside the game's host window.
- Host activation and mouse clicks trigger a focus handoff to the embedded app, including temporary input-queue attachment when needed. `Ctrl+Shift+F` toggles host fullscreen; `Ctrl+Shift+Q` returns to windowed Nest controls.

Nest hosts one process at a time. It reparents HWNDs and relies on Windows Desktop Window Manager; it is not a GPU compositor. An unrelated helper-process window without an owner link cannot reliably be associated with the game.

## Compatibility

Use windowed or borderless-windowed mode. Exclusive-fullscreen, elevated, packaged/UWP, anti-cheat-protected, and other restricted apps may refuse to nest or may not render or accept input correctly. Nest does not bypass UAC or anti-cheat; run Nest and the game at the same privilege level. Reparenting can also conflict with apps that take exclusive/raw mouse input, so mouse behavior is not guaranteed for every game.

## Build from source

Requirements: Windows 10/11 x64 and the Visual Studio C/C++ Build Tools (MSVC) with a native x64 developer command prompt.

```bat
cl.exe /nologo /TC /std:c11 /O2 /W4 /utf-8 /MT /GS /DUNICODE /D_UNICODE /DWINVER=0x0A00 /D_WIN32_WINNT=0x0A00 /Fe:Nest.exe src\nest.c user32.lib gdi32.lib shell32.lib comdlg32.lib /link /SUBSYSTEM:WINDOWS
```

The repository's [Windows workflow](.github/workflows/release.yml) builds the native C app on pushes, pull requests, and manual dispatch. Each run uploads `Nest-win-x64.zip` and `SHA256SUMS.txt`; a `v*` tag publishes those files as a GitHub Release.

The existing `v0.1.0` release predates this rewrite and contains the previous C# build. A release built from this code will be native C.
