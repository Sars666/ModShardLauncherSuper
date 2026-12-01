# MSL-Super

[English](README.md) | 中文

**MSL-Super** 是面向《紫色晶石（Stoneshard）》的 **ModShardLauncher** 极速增强工作台版（基于官方 [ModShardLauncher](https://github.com/ModShardTeam/ModShardLauncher) `v0.13.2.0` / UTMT `v0.6.1.0`）。

它从底层与界面两方面大幅改造了原版启动器：**通过反编译上下文复用、末次 GML 缓存与开启 `UndertaleModLib` JIT 优化，大幅提升模组打补丁与加载速度**；同时将原本多页切换、打补丁即卡死的旧界面重构为单窗口后台工作台，打包全程流畅响应，首次运行自动备份原版 `vanilla.win`，每一步都清晰可控。

- **GitHub Releases 下载**：https://github.com/Sars666/ModShardLauncherSuper/releases
- **Nexus Mods 页面**：https://www.nexusmods.com/stoneshard/mods/468

---

## 相比原版 MSL 解决了什么？

| 原版 MSL 痛点 | MSL-Super 改进 |
| --- | --- |
| 多模组打包速度极慢，每次反编译重复扫描全库 | **大幅提速**：复用 `GlobalDecompileContext` + `DecompileLastGml` 缓存 + `UndertaleModLib` JIT 优化，显著缩短补丁耗时 |
| 点保存后窗口卡死（未响应），日志停止刷新 | 读取底包、打补丁、写盘全在后台执行，随时可滚动日志、看简介、拖窗口或取消 |
| 容易误把已打补丁的 `data.win` 当底包导致解析报错 | 自动探测 `data.win`，首次运行自动备份为 `vanilla.win`，并禁止覆盖原版备份 |
| 等半天补丁跑完才弹保存框 | 顶部一眼看清底包、应用顺序与输出位置，点一次 **「应用模组并保存」** 一气呵成 |
| 出错时分不清是补丁失败还是写出失败 | 五步里程碑明确区分 **「补丁完成」** 与 **「写出成功」**，失败直接标出步骤、模组与日志路径 |
| 启动自带控制台黑框，排错翻日志不便 | 无黑框图形启动，底部内嵌彩色实时摘要日志，支持一键切换完整日志与复制 |

---

## 主要特性

- **模组打补丁大幅提速**  
  修复原版每读一次 GML 就重建反编译上下文的瓶颈，启用 `GlobalDecompileContext` 复用、带字节码校验的 `DecompileLastGml` 缓存，以及开启 JIT 优化的 `UndertaleModLib.dll`；同时将首次反编译预热独立拆分到准备阶段，在保证输出与原版完全一致的前提下，多模组加载与补丁速度提升非常明显。
- **后台非阻塞与中途安全取消**  
  底包读取、反编译预热、模组应用与文件写出全部在后台顺序执行，主窗口始终响应。实时显示当前阶段、正在处理的模组、已完成数量（`k / N`）、已用时间与 UTMT 真实分块进度（绝不显示猜测百分比）；运行中随时可点 **「取消」**，在当前步骤安全结束后停止且不改动输出文件。
- **单窗口统一工作台**  
  同一窗口集成底包与输出状态栏、可搜索模组列表（每张卡片支持 **「展开 / 收起」** 查看完整介绍）、带序号的 **「应用顺序」** 队列（支持上移/下移/移出）、进度面板与可拖拽高度的日志区，保留系统原生最小化/最大化/关闭按钮。
- **自动备份 `vanilla.win` 与安全写出**  
  全新玩家首次运行时，程序会自动把未打补丁的 `data.win` 复制备份为 `vanilla.win`（校验字节数一致）并自动切换底包；写出时先写入临时文件再原子替换目标文件，无论取消还是写盘失败都不会损坏现有游戏文件。
- **彩色实时日志与完整留盘**  
  默认展示简洁摘要（红=错误、黄=警告/取消、绿=完成、蓝=开始）并自动滚动到最新行；可随时切换 **「完整日志」**、复制当前内容或打开 `logs/` 文件夹，完整原始日志原样保留在磁盘。
- **三语即时切换（中文 / English / Русский）**  
  点击右上角齿轮图标（**⚙**）进入设置即可实时切换语言，无需重启，配置自动写入 `Settings.json`。

---

## 快速开始

1. 前往 [Releases](https://github.com/Sars666/ModShardLauncherSuper/releases) 下载最新版 **`MSL-Super-v1.1.0-win-x64.zip`**，解压到 Stoneshard 游戏目录下（例如 `Stoneshard\MSL-Super\`）。
2. 将 `.sml` 模组文件放入 `MSL-Super\Mods\`。
3. 双击运行 **`ModShardLauncherSuper.exe`**：
   - 首次运行时，顶部会自动探测游戏目录的 `data.win` 作为底包和输出目标，点保存前会自动备份为 **`vanilla.win`**。
   - 在左侧勾选模组、在右上确认应用顺序，点击 **「应用模组并保存」** 即可。

---

## 从源码构建

无需安装 .NET SDK，仅需 Windows 自带的 `.NET Framework 4.x csc.exe`、PowerShell 与 Python 3：

```powershell
powershell -ExecutionPolicy Bypass -File .\patch-source\build-standalone.ps1 `
    -BaseDir "<原版或加速版 MSL 目录>" `
    -OutDir "<输出目录>"
```

`patch-source/` 源码说明：
- `Loc.cs` — 中/英/俄三语本地化词表
- `MslBridge.cs` — MSL / UTMT / Serilog 反射桥接层
- `WorkbenchModels.cs` — 视图模型与 `WorkbenchSettings.json` 持久化
- `PatchPipeline.cs` — 线程安全的后台读取、预热、补丁、取消与安全写出管线
- `LogStore.cs` — 基于 `FileStream.Length` 的磁盘日志实时读取与摘要过滤
- `WorkbenchWindow.cs` — 统一工作台、「模组源码」与「设置」原生 WPF 界面
- `patch-workbench.ps1` — Mono.Cecil IL 注入脚本（内嵌 `MslWorkbench.dll` 并修复 `ModFile.GetFile`/`GetCode` 后台线程异常路径）
- `bundle.py` — .NET 单文件解包与回写工具（`--windows-gui`）

---

## 致谢

- 基于 ModShardTeam 的 [ModShardLauncher](https://github.com/ModShardTeam/ModShardLauncher) 与 UnderminersTeam 的 [UndertaleModTool](https://github.com/UnderminersTeam/UndertaleModTool)。
