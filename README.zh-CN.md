# MSL-Super

[English](README.md) | 中文

**MSL-Super (v2.1.0 Beta)** 是面向《紫色晶石（Stoneshard）》的新一代 **.NET 10** 自包含单文件 **ModShardLauncher** 极速增强工作台（基于官方 [ModShardLauncher](https://github.com/ModShardTeam/ModShardLauncher) `v0.13.2.0` / UTMT `v0.6.1.0`）。

工作台会记住勾选状态和加载顺序。勾选「智能排序」可优先恢复同一底包上次打包成功的顺序。手动移动模组会关闭智能排序。

如果失败信息指向先前被其他模组修改的脚本，智能排序会调整顺序，从底包重试一次。如果两次失败都指向同一对模组，工作台会显示两次错误。你可以取消并保留原队列，或禁用其中一个模组并继续打包。禁用会保存到配置中。打包校验通过后，仍需在游戏内确认功能。

- **GitHub Releases 下载**：https://github.com/Sars666/ModShardLauncherSuper/releases
- **Nexus Mods 页面**：https://www.nexusmods.com/stoneshard/mods/468

---

## 相比原版 MSL 解决了什么？

| 原版 MSL 痛点 | MSL-Super v2.1.0 Beta 改进 |
| --- | --- |
| 多模组打包极慢，反复重扫全库 | **L1/L2/L3 多层引擎**：O(1) 哈希索引、增量反编译上下文、字节码直扫、表格直读写、WIC 并行贴图与 `.vidx`/`.mtex`/L3 缓存（全量实打提速 **4–6x+**，缓存复用 **< 1s / 最高 ~390x**） |
| 需另装 .NET 运行时、体积臃肿 (~218 MB) | **自包含 .NET 10 单文件 (~77.6 MB)**：免装 .NET 开箱即用，原生同时兼容 `.NET 6` 与 `.NET 10` 模组 |
| 含 struct / lambda 的模组（如 *HorseRiding*）损坏 `data.win` | 修复 `Msl.AddCode`/`AddFunction`/`AddNewEvent` 顺序缺陷，补全 `GlobalInitScripts` 注册，写前强制严格父子邻接重排 |
| 点保存后窗口卡死（未响应） | 读取底包、补丁、校验、写盘全在后台执行，随时可滚动日志、看简介、拖窗口或取消 |
| 容易误把已打补丁的 `data.win` 当底包备份 | 自动备份 `vanilla.win` 前执行 MSL 补丁哨兵扫描；写入前后两阶段自检闸门拦截损坏文件 |
| 启动自带控制台黑框，排错不便 | 无黑框图形启动，内嵌彩色实时摘要日志，支持一键切换完整日志与复制 |

---

## 主要特性

- **.NET 10 自包含单文件（~77.6 MB，免装 .NET）**  
  内置完整 .NET 10 Desktop 运行时，任何 Windows x64 电脑双击即用；统一原生兼容 `.NET 6` 与 `.NET 10` / MSL-E 模组，消除双重程序集加载导致的静态状态分裂。
- **L1 / L2 / L3 多层极速补丁引擎**  
  用 O(1) 哈希索引接管 `ByName`/`MakeString`/`Variables` 线性扫描，取消模组间全量反编译重置，支持字节码直扫 `KnownSubFunctions` 与表格直读写、WIC 并行贴图解码与 `.mtex` 图集缓存、预分配内存流高速写盘（写盘提速 ~5x）以及持久化 `.vidx`/L3 缓存。
- **全面 Mod 与 MSL-E 兼容性修复**  
  根治 GML 2.3 struct/lambda 导致的 `CODE` 块指针损坏；原生识别标准 4 段与 MSL-E 6 段 `.sml`（支持音频/字体/着色器加载），自动过滤设计源图等非游戏废图，并使用只读共享文件句柄彻底消除 `.sml` 占锁报错。
- **两阶段毫秒级 Post-Patch Validator 与安全 `vanilla.win` 备份**  
  首次备份 `vanilla.win` 前先扫描正向补丁哨兵，防止将已补丁文件误备为原版；写入前（Stage A）校验并自动修复 `CODE` 严格父子邻接、跳转/符号引用、贴图边界与表格列数，写入后（Stage B）对临时文件执行二进制 `FORM`/Chunk/`CODE` 快检，全绿后才原子替换 `data.win`。
- **单窗口统一工作台与三语即时切换（中文 / English / Русский）**  
  集成底包/输出状态栏、可搜索模组库、编号应用队列、五步进度里程碑、可调高度彩色日志与中途安全取消；右上角 **⚙** 即时切换语言，并在 **设置 → 引擎与诊断** 中提供 **「强制冷重建（跳过缓存）」** 排错开关。

---

## 快速开始

1. 前往 [Releases](https://github.com/Sars666/ModShardLauncherSuper/releases/tag/v2.1.0-beta) 下载预发布版 **`MSL-Super-v2.1.0-beta-win-x64.zip`**，解压到 Stoneshard 游戏目录下（例如 `Stoneshard\MSL-Super\`）。
2. 将 `.sml` 模组文件放入 `MSL-Super\Mods\`。
3. 双击运行 **`ModShardLauncherSuper.exe`**（无需额外安装 .NET）：
   - 首次运行时，顶部会自动探测游戏目录的 `data.win` 作为底包和输出目标，并安全备份为 **`vanilla.win`**。
   - 在左侧勾选模组、在右上确认应用顺序，点击 **「应用模组并保存」** 即可。

---

## 从源码构建

请先自行准备 `patch-source/.base-libs/` 中的底座 DLL。构建需要 Windows x64 环境下的 **.NET 10 SDK** 与 PowerShell：

```powershell
powershell -ExecutionPolicy Bypass -File .\patch-source\build-super.ps1
```

`patch-source/` 核心模块：
- `MslSuperHost/` — `.NET 10` 自包含 WPF 入口宿主与单文件发布工程
- `MslSuperBuilder/` — `Mono.Cecil` 跳板与钩子注入器
- `MslCompatEngine.cs` / `MslECompat.cs` — `AddCode`/`AddFunction` 修复、`GlobalInitScripts` 注册与 4/6 段 `.sml` 解析
- `MslFastTextureLoader.cs` — WIC 并行贴图解码、MaxRects 打包与 `.mtex` 缓存
- `MslFastIndex.cs` / `MslFastDecompile.cs` / `MslFastTableEngine.cs` / `MslFastIO.cs` — L1/L2/L3 极速核心引擎
- `PostPatchValidator.cs` — Stage A 内存校验/自愈与 Stage B 二进制完整性闸门
- `PatchPipeline.cs` / `WorkbenchWindow.cs` / `WorkbenchModels.cs` / `LogStore.cs` / `Loc.cs` — 非阻塞后台工作台、日志与三语本地化

---

## 致谢

- 基于 ModShardTeam 的 [ModShardLauncher](https://github.com/ModShardTeam/ModShardLauncher) 与 UnderminersTeam 的 [UndertaleModTool](https://github.com/UnderminersTeam/UndertaleModTool)。
