# MSL-Super

English | [中文](README.zh-CN.md)

**MSL-Super (v2.1.0 Beta)** is a next-generation, self-contained **.NET 10** desktop workbench for **Stoneshard**, built on [ModShardLauncher](https://github.com/ModShardTeam/ModShardLauncher) (`v0.13.2.0` / UTMT `v0.6.1.0`).

The workbench remembers your selection and load order. Enable **Smart sort** to prioritize the last successful order for the same base file. Moving a mod manually turns Smart sort off.

If an error identifies a script previously changed by another mod, Smart sort adjusts the order and retries once from the base file. If both failures point to the same pair, you can inspect both errors, cancel to keep your original queue, or disable either mod and rebuild. Disabling a mod saves your choice. Check gameplay separately after validation.

- **GitHub Releases**: https://github.com/Sars666/ModShardLauncherSuper/releases
- **Nexus Mods**: https://www.nexusmods.com/stoneshard/mods/468

---

## Why MSL-Super v2.1.0 Beta?

| Pain Point in Original MSL | How MSL-Super v2.1.0 Beta Solves It |
| --- | --- |
| Very slow multi-mod patching & O(N) linear scans | **Multi-layer L1/L2/L3 engine**: O(1) hash indexing, incremental `GlobalDecompileContext`, bytecode scanners, direct table read/write, WIC parallel texture pipeline, `.vidx`/`.mtex`/L3 caches (**4x–6x+** warm rebuilds, **< 1s / up to 390x** cached replays) |
| Requires external .NET runtime & bloated ~218 MB bundle | **Self-contained .NET 10 single-file EXE (~77.6 MB)**: zero external .NET installation needed; runs `.NET 6` and `.NET 10` mods natively |
| GML 2.3 struct / lambda mods (e.g. *HorseRiding*) corrupt `data.win` | Fixes `Msl.AddCode` / `Msl.AddFunction` / `Msl.AddNewEvent` ordering bugs, registers `GlobalInitScripts`, enforces strict parent-child `CODE` adjacency |
| Window freezes ("Not Responding") during patching | Runs loading, patching, and saving off the UI thread—scroll logs, read mod info, resize, or cancel anytime |
| Easy to accidentally re-patch or overwrite `vanilla.win` | Scans for MSL patch sentinels before asynchronous `vanilla.win` backup; pre/post-write integrity validator blocks broken `data.win` writes |
| Startup console black box & buried logs | Console-free GUI launch with a built-in color-coded live summary log and one-click Full Log toggle |

---

## Key Features

- **Self-Contained .NET 10 Single-File Executable (~77.6 MB)**  
  No separate .NET runtime required. Bundles everything into one compressed Windows x64 executable and natively supports both `.NET 6` and `.NET 10` / MSL-E `.sml` mods without dual-assembly loading bugs.
- **Multi-Layer High-Speed Patching Engine**  
  Replaces O(N) `ByName`/`MakeString`/`Variables` scans with O(1) indexes, removes inter-mod `GlobalDecompileContext` wipes, scans `GlobalInitScripts` and GML tables directly at bytecode level, packs textures in parallel with WIC + MaxRects + `.mtex` disk caching, and writes `data.win` via pre-allocated memory buffering (~5x faster disk output) plus persistent `.vidx` and L3 build caches.
- **Broad Mod & MSL-E Compatibility Fixes**  
  Fixes GML 2.3 struct/lambda `CODE` corruption, natively supports 4-section and 6-section (MSL-E) `.sml` archives (audio/font/shader), filters non-game source artwork (such as design sheets and `icon.png`), and uses read-shared file handles to prevent `.sml` locking errors.
- **Two-Stage Post-Patch Integrity Validator & Safe `vanilla.win` Backup**  
  Scans `data.win` for MSL patch sentinels before backing it up to `vanilla.win`. Before swapping `data.win`, Stage A validates and auto-heals `CODE` parent-child adjacency, checks branch targets, symbol references, texture bounds, and tables, and Stage B performs a fast binary `FORM`/chunk/`CODE` directory verification on the temp output.
- **Zero-Freeze Single-Window Workbench & Live Trilingual UI (English / 中文 / Русский)**  
  Searchable mod library, numbered **Apply Order** queue (`Up / Down / Remove`), 5-step milestone progress bar, resizable color-coded log drawer, safe **Cancel**, instantaneous language switching via **⚙**, and a **Force Cold Rebuild (Skip Cache)** option in **Settings → Engine & Diagnostics**.

---

## Quick Start

1. Download **`MSL-Super-v2.1.0-beta-win-x64.zip`** from [Releases](https://github.com/Sars666/ModShardLauncherSuper/releases/tag/v2.1.0-beta) and extract it into your Stoneshard folder (e.g. `Stoneshard\MSL-Super\`).
2. Place your `.sml` mods into `MSL-Super\Mods\`.
3. Double-click **`ModShardLauncherSuper.exe`** (no separate .NET runtime needed):
   - Click the gear icon (**⚙**) at the top-right to switch between **English**, **中文**, and **Русский**.
   - On first run, both **Base Package** and **Output Location** auto-detect `data.win` and safely back up your clean original file to **`vanilla.win`**.
   - Check the mods you want, adjust **Apply Order** if needed, and click **Apply Mods & Save**.

---

## Building From Source

Source builds require the base DLLs in `patch-source/.base-libs/` (excluded from the ZIP) and **.NET 10 SDK** (`net10.0-windows`) and PowerShell on Windows x64:

```powershell
powershell -ExecutionPolicy Bypass -File .\patch-source\build-super.ps1
```

Key modules in `patch-source/`:
- `MslSuperHost/` — `.NET 10` self-contained WPF entry host & single-file packager
- `MslSuperBuilder/` — `Mono.Cecil` trampoline & hook injector
- `MslCompatEngine.cs` / `MslECompat.cs` — `AddCode`/`AddFunction` fixes, `GlobalInitScripts` registration, native 4/6-section `.sml` reader
- `MslFastTextureLoader.cs` — Parallel WIC texture decoder, MaxRects packer & `.mtex` cache
- `MslFastIndex.cs` / `MslFastDecompile.cs` / `MslFastTableEngine.cs` / `MslFastIO.cs` — L1/L2/L3 performance engine
- `PostPatchValidator.cs` — Stage A in-memory validator/healer & Stage B binary integrity gate
- `PatchPipeline.cs` / `WorkbenchWindow.cs` / `WorkbenchModels.cs` / `LogStore.cs` / `Loc.cs` — Non-blocking workbench UI, logging & localization

---

## Credits

- Built on [ModShardLauncher](https://github.com/ModShardTeam/ModShardLauncher) by ModShardTeam and [UndertaleModTool](https://github.com/UnderminersTeam/UndertaleModTool) by UnderminersTeam.
