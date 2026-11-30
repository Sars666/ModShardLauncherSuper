# MSL-Super

**MSL-Super** is a redesigned, non-blocking desktop workbench fork/patch of **ModShardLauncher (MSL v0.13.2.0 / UTMT v0.6.1.0)** for *Stoneshard*.  
**MSL-Super** 是面向《紫色晶石（Stoneshard）》的 **ModShardLauncher（MSL）** 增强工作台版：重构桌面主界面、将打补丁与写盘彻底迁至后台线程，保留全部既有反编译加速与补丁顺序。

---

## Key Features / 主要特性

- **Unified Single-Window Workbench / 统一单窗口工作台**
  - View **Base Package (Input)**, **Output Location (Target)**, **Mod Library**, **Apply Order Queue**, **Live Progress**, and **Activity Log** in one resizable window with native title bar controls (Minimize / Maximize / Close) and no startup console black box.
  - 一眼看清当前底包、输出位置、已选模组、应用顺序与实时日志；无启动黑框，保留系统原生标题栏按钮。
  - Protects your vanilla base file (`vanilla.win`): automatically backs up untouched `data.win` to `vanilla.win` on first run and blocks overwriting your backup.
- **Responsive Background Patching & Safe Cancellation / 后台非阻塞打包与中途取消**
  - Base loading, decompiler pre-warming, mod patching, and file writing all execute off the UI thread with zero UI freezes.
  - Real-time **Current Stage**, **Active Mod**, **Completed Count (`k / N`)**, **Elapsed Time**, and indeterminate progress (no guessed percentages).
  - Separates one-time **Decompiler Pre-warm** (`GlobalDecompileContext`) into Stage 2 so Mod #1 reports its true patch duration.
  - Supports **safe mid-run cancellation** (stops cleanly after the current step without touching the output file).
- **Clear Separation of "Patched" vs "File Saved" / 明确区分「补丁完成」与「文件写出成功」**
  - 5-step milestone bar (`Base → Prep → Patch Mods → Patched → Saved`) and atomic temp-file replacement (`*temp` → target).
  - On failure, displays the exact **failing stage**, **affected mod**, **error summary**, and **disk log path** with one-click copy/open actions.
- **Color-Coded Live Logs & Expandable Mod Descriptions / 彩色实时日志与模组完整简介**
  - Summary view highlights errors (red), warnings/cancellations (amber), successes (green), and phase starts (blue), auto-scrolling to the latest line.
  - Toggle **Full Log** anytime or open the full raw log file preserved on disk in `logs/`.
  - Each mod card supports **Expand / Collapse** to read the complete unwrapped description and `.sml` metadata.
- **Live Trilingual UI / 三语即时切换**
  - Switch between **中文 / English / Русский** in **Settings** with instant live UI refresh and persistence to `Settings.json`.
- **Preserved Speedups / 保留全部既有加速**
  - Keeps `GlobalDecompileContext` reuse, guarded `DecompileLastGml` cache, and JIT-optimized `UndertaleModLib.dll` (`DebuggableAttribute` flag `2`).

---

## Quick Start / 快速开始

1. Download and extract `MSL-Super-v1.0.0-win-x64.zip` into your Stoneshard directory (e.g. `Stoneshard\MSL-Super\`).
2. Put your `.sml` mods into `MSL-Super\Mods\`.
3. Launch `ModShardLauncherSuper.exe`:
   - On first run, **Base Package** and **Output Location** both auto-detect `data.win`. Clicking **Apply Mods & Save** automatically backs up your untouched `data.win` to **`vanilla.win`**, switches Base to `vanilla.win`, and writes the patched `data.win` safely.
   - Check mods in **Mods** and adjust order in **Apply Order** if needed.
   - Click **Apply Mods & Save / 应用模组并保存**.

---

## Building From `patch-source` / 从源码重新构建

No .NET SDK is required—only Windows built-in `.NET Framework 4.x csc.exe`, PowerShell, and Python 3.

```powershell
powershell -ExecutionPolicy Bypass -File .\patch-source\build-standalone.ps1 `
    -BaseDir "<path-to-base-MSL-fast-or-log-ui-folder>" `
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

## Credits & License / 致谢

- Based on [ModShardLauncher](https://github.com/ModShardTeam/ModShardLauncher) and [UndertaleModTool](https://github.com/UnderminersTeam/UndertaleModTool).
