# MSL-Super

English | [中文](README.zh-CN.md)

**MSL-Super** is a much faster, non-blocking desktop workbench for **Stoneshard** built on [ModShardLauncher](https://github.com/ModShardTeam/ModShardLauncher) (`v0.13.2.0` / UTMT `v0.6.1.0`).

It dramatically accelerates mod patching through `GlobalDecompileContext` reuse, guarded `DecompileLastGml` caching, and JIT-optimized `UndertaleModLib.dll`—and replaces the legacy freezing launcher with a responsive single-window workflow that backs up `vanilla.win` automatically and keeps every step clear at a glance.

- **GitHub Releases**: https://github.com/Sars666/ModShardLauncherSuper/releases
- **Nexus Mods**: https://www.nexusmods.com/stoneshard/mods/468

---

## Why MSL-Super?

| Pain Point in Original MSL | How MSL-Super Solves It |
| --- | --- |
| Very slow multi-mod patching (re-scans scripts on every GML read) | **Massive patching speedup**: reuses `GlobalDecompileContext`, caches `DecompileLastGml`, and enables JIT optimization in `UndertaleModLib.dll` |
| Window freezes ("Not Responding") during patching | Runs loading, patching, and saving off the UI thread—scroll logs, read mod info, resize, or cancel anytime |
| Easy to accidentally re-patch a modded `data.win` | Auto-detects `data.win`, backs it up to `vanilla.win` on first run, and blocks overwriting your backup |
| Save dialog only pops up after waiting for patching to finish | Shows input base file, apply order, and output target upfront—one click on **Apply Mods & Save** |
| Hard to tell if patching failed or file writing failed | 5-step milestone bar clearly separates **Patched** from **File Saved**, with exact stage/mod/log diagnostics on error |
| Startup console black box & buried logs | Console-free GUI launch with a built-in color-coded live summary log and one-click Full Log toggle |

---

## Key Features

- **Dramatically Faster Mod Patching**  
  Eliminates repeated global script scans during GML decompilation via `GlobalDecompileContext` reuse, bytecode-verified `DecompileLastGml` caching, and JIT-optimized `UndertaleModLib.dll`. One-time decompiler warm-up is separated into the Prep stage so Mod #1 reports its true patch duration while producing byte-identical patched game data.
- **Zero-Freeze Background Patching & Safe Cancellation**  
  Base loading, decompiler pre-warming, mod patching, and file writing all run in the background. Track the active stage, current mod, completed count (`k / N`), elapsed timer, and real UTMT chunk messages without fake percentages—and click **Cancel** anytime to stop safely after the current step without touching your output file.
- **One-Screen Workbench**  
  Manage your base file, output path, searchable mod library (with **Expand / Collapse** for full unwrapped descriptions), numbered **Apply Order** queue (`Up / Down / Remove`), progress tracker, and resizable log drawer in one dark-slate window with native title bar controls.
- **Automatic `vanilla.win` Backup & Atomic Saving**  
  On first run, MSL-Super copies your untouched `data.win` to `vanilla.win` (verified by file size) before patching, then switches your base input to `vanilla.win` automatically. Output writes to a temporary file first and swaps atomically so a failed write or cancellation never corrupts your game file.
- **Color-Coded Live Logs**  
  Errors (red), warnings/cancellations (amber), completed milestones (green), and stage starts (blue) stream live and auto-scroll to the latest line. Switch to **Full Log**, copy, or open `logs/` anytime—complete raw logs remain untouched on disk.
- **Live Trilingual Interface (中文 / English / Русский)**  
  Click the gear icon at the top-right to switch languages instantaneously without restarting.

---

## Quick Start

1. Download the latest **`MSL-Super-v1.1.0-win-x64.zip`** from [Releases](https://github.com/Sars666/ModShardLauncherSuper/releases) and extract it into your Stoneshard folder (e.g. `Stoneshard\MSL-Super\`).
2. Place your `.sml` mods into `MSL-Super\Mods\`.
3. Launch **`ModShardLauncherSuper.exe`**:
   - Click the gear icon (**⚙**) at the top-right if you want to switch to **English** or **Русский**.
   - On first run, both **Base Package** and **Output Location** auto-detect `data.win` and will automatically back up your original file to **`vanilla.win`**.
   - Check the mods you want, adjust **Apply Order** if needed, and click **Apply Mods & Save**.

---

## Building From Source

No .NET SDK is required—only Windows built-in `.NET Framework 4.x csc.exe`, PowerShell, and Python 3.

```powershell
powershell -ExecutionPolicy Bypass -File .\patch-source\build-standalone.ps1 `
    -BaseDir "<path-to-upstream-MSL-folder>" `
    -OutDir "<path-to-output-folder>"
```

Source files in `patch-source/`:
- `Loc.cs` — Trilingual localization table (`zh` / `en` / `ru`)
- `MslBridge.cs` — Reflection bridge to MSL / UTMT / Serilog
- `WorkbenchModels.cs` — View models & `WorkbenchSettings.json` persistence
- `PatchPipeline.cs` — Thread-safe background load, pre-warm, patch, cancel, and atomic save pipeline
- `LogStore.cs` — Live `FileStream.Length` disk log reader & milestone summarizer
- `WorkbenchWindow.cs` — Unified WPF workbench, Mod Sources, and Settings views
- `patch-workbench.ps1` — Mono.Cecil IL patcher (embeds `MslWorkbench.dll` & fixes worker-thread error paths in `ModFile.GetFile`/`GetCode`)
- `bundle.py` — .NET single-file bundle extractor/re-embedder (`--windows-gui`)

---

## Credits

- Built on [ModShardLauncher](https://github.com/ModShardTeam/ModShardLauncher) by ModShardTeam and [UndertaleModTool](https://github.com/UnderminersTeam/UndertaleModTool) by UnderminersTeam.
