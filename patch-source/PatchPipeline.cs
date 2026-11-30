using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace MslWorkbench
{
    public sealed class ModWorkItem
    {
        public object RawModFile;
        public string Name;
        public string BuildMslVersion;
        public string SmlPath;
    }

    public sealed class PipelineRequest
    {
        public string BaseDataPath;
        public string OutputDataPath;
        public string MslVersion;
        public bool NeedReloadBase;
        public List<ModWorkItem> OrderedMods;
        public Func<string> ResolveCurrentLogPath;
        public CancellationToken CancellationToken;
    }

    public sealed class PatchPipeline
    {
        private readonly MslBridge _bridge;

        public PatchPipeline(MslBridge bridge)
        {
            _bridge = bridge;
        }

        public Task<bool> LoadBaseAsync(string basePath, Action<string> onMessage)
        {
            return Task.Run(delegate
            {
                using (_bridge.SubscribeFileMessages(msg =>
                {
                    if (onMessage != null && !string.IsNullOrWhiteSpace(msg))
                    {
                        onMessage(msg);
                    }
                }))
                {
                    return _bridge.LoadBaseFileBackground(basePath);
                }
            });
        }

        public Task<PipelineRunResult> RunPatchAndSaveAsync(PipelineRequest request, Action<PatchProgressSnapshot> onProgress)
        {
            return Task.Run(delegate
            {
                var totalWatch = Stopwatch.StartNew();
                var patchWatch = new Stopwatch();
                var writeWatch = new Stopwatch();
                bool patchCompleted = false;
                string currentStageName = "读取底包";
                string currentModName = null;
                int completedMods = 0;
                int totalMods = request.OrderedMods != null ? request.OrderedMods.Count : 0;
                var ct = request.CancellationToken;

                Action<PatchProgressSnapshot> report = delegate(PatchProgressSnapshot snap)
                {
                    if (onProgress != null) onProgress(snap);
                };

                try
                {
                    ct.ThrowIfCancellationRequested();

                    // Stage 1: Ensure a clean base data.win/vanilla.win is loaded.
                    if (request.NeedReloadBase || !_bridge.IsDataLoaded() ||
                        !string.Equals(_bridge.LoadedDataPath, request.BaseDataPath, StringComparison.OrdinalIgnoreCase))
                    {
                        currentStageName = "读取底包";
                        report(new PatchProgressSnapshot
                        {
                            Stage = PipelineStage.LoadingBase,
                            StageTitle = Loc.Get("stage_loading_base"),
                            CompletedMods = 0,
                            TotalMods = totalMods,
                            DetailMessage = Path.GetFileName(request.BaseDataPath)
                        });

                        using (_bridge.SubscribeFileMessages(msg =>
                        {
                            report(new PatchProgressSnapshot
                            {
                                Stage = PipelineStage.LoadingBase,
                                StageTitle = Loc.Get("stage_loading_base"),
                                CompletedMods = 0,
                                TotalMods = totalMods,
                                DetailMessage = msg
                            });
                        }))
                        {
                            _bridge.LoadBaseFileBackground(request.BaseDataPath);
                        }
                    }

                    ct.ThrowIfCancellationRequested();

                    // Stage 2: Prepare inner MSL hooks & pre-warm decompiler context (separated from Mod #1 timing).
                    currentStageName = Loc.Get("stage_preparing");
                    patchWatch.Start();
                    report(new PatchProgressSnapshot
                    {
                        Stage = PipelineStage.PreparingPatch,
                        StageTitle = Loc.Get("stage_preparing"),
                        CompletedMods = 0,
                        TotalMods = totalMods,
                        DetailMessage = "InjectLog / PatchInnerFile..."
                    });
                    _bridge.PreparePatchEnvironmentBackground();
                    ct.ThrowIfCancellationRequested();

                    bool prewarmedForFirstMod = false;
                    if (totalMods > 0 && _bridge.HasFastDecompileCache)
                    {
                        currentStageName = Loc.Get("stage_prewarming");
                        report(new PatchProgressSnapshot
                        {
                            Stage = PipelineStage.PreparingPatch,
                            StageTitle = Loc.Get("stage_prewarming"),
                            CompletedMods = 0,
                            TotalMods = totalMods,
                            DetailMessage = "GlobalDecompileContext..."
                        });
                        var warmWatch = Stopwatch.StartNew();
                        _bridge.WarmupDecompilerBackground();
                        warmWatch.Stop();
                        prewarmedForFirstMod = true;
                        _bridge.LogInfo(string.Format("预热反编译引擎完成，耗时 {0} ms", warmWatch.ElapsedMilliseconds));
                        ct.ThrowIfCancellationRequested();
                    }

                    // Stage 3: Apply mods sequentially in the exact snapshotted order.
                    currentStageName = Loc.Get("stage_patching");
                    for (int i = 0; i < totalMods; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        var mod = request.OrderedMods[i];
                        currentModName = mod.Name;

                        if (!File.Exists(mod.SmlPath))
                        {
                            throw new FileNotFoundException("Mod file missing: " + mod.SmlPath, mod.SmlPath);
                        }

                        report(new PatchProgressSnapshot
                        {
                            Stage = PipelineStage.PatchingMods,
                            StageTitle = Loc.Get("stage_patching"),
                            CurrentModName = mod.Name,
                            CurrentModIndex = i,
                            CompletedMods = completedMods,
                            TotalMods = totalMods,
                            DetailMessage = string.Format("{0}/{1}: {2}", i + 1, totalMods, mod.Name)
                        });

                        _bridge.SetModPatchStatus(mod.RawModFile, 1); // PatchStatus.Patching
                        if (!string.IsNullOrEmpty(mod.BuildMslVersion) && mod.BuildMslVersion != request.MslVersion)
                        {
                            _bridge.LogWarning(string.Format(
                                "Mod {{{0}}} was built with msl {{{1}}} which is different from the current msl {{{2}}}",
                                mod.Name, mod.BuildMslVersion, request.MslVersion));
                        }

                        _bridge.LogInfo("开始应用 " + mod.Name);
                        var modWatch = Stopwatch.StartNew();

                        // Mod #1 reuses the freshly pre-warmed context; Mod #2..N reset to observe prior mods' changes.
                        bool resetBeforeThisMod = !(i == 0 && prewarmedForFirstMod);
                        _bridge.ApplySingleModBackground(mod.RawModFile, resetBeforeThisMod);

                        modWatch.Stop();
                        _bridge.SetModPatchStatus(mod.RawModFile, 2); // PatchStatus.Success
                        _bridge.LogInfo(string.Format("已应用 {0}，耗时 {1} ms", mod.Name, modWatch.ElapsedMilliseconds));

                        completedMods = i + 1;
                        report(new PatchProgressSnapshot
                        {
                            Stage = PipelineStage.PatchingMods,
                            StageTitle = Loc.Get("stage_patching"),
                            CurrentModName = mod.Name,
                            CurrentModIndex = i,
                            CompletedMods = completedMods,
                            TotalMods = totalMods,
                            LastModElapsedMs = modWatch.ElapsedMilliseconds,
                            DetailMessage = string.Format("{0} ({1:0.0}s)", mod.Name, modWatch.ElapsedMilliseconds / 1000.0)
                        });

                        ct.ThrowIfCancellationRequested();
                    }

                    // Stage 4: Finalize disclaimer rooms, mod menus, helper functions, and loot scripts.
                    currentModName = null;
                    currentStageName = Loc.Get("stage_finalizing");
                    ct.ThrowIfCancellationRequested();
                    report(new PatchProgressSnapshot
                    {
                        Stage = PipelineStage.FinalizingPatch,
                        StageTitle = Loc.Get("stage_finalizing"),
                        CompletedMods = completedMods,
                        TotalMods = totalMods,
                        DetailMessage = "Menus / Disclaimers / LootScripts..."
                    });

                    _bridge.FinalizeModPatchesBackground();
                    patchWatch.Stop();
                    _bridge.LogInfo(string.Format("Patching lasts {{{0}}} ms", patchWatch.ElapsedMilliseconds));
                    _bridge.LogInfo("Successfully patch vanilla");

                    patchCompleted = true;
                    report(new PatchProgressSnapshot
                    {
                        Stage = PipelineStage.PatchCompleted,
                        StageTitle = Loc.Get("stage_patched"),
                        CompletedMods = completedMods,
                        TotalMods = totalMods,
                        PatchCompleted = true,
                        DetailMessage = string.Format("{0} ({1:0.0}s)", Loc.Get("stage_patched"), patchWatch.ElapsedMilliseconds / 1000.0)
                    });

                    ct.ThrowIfCancellationRequested();

                    // Stage 5: Write patched data to temp file, then atomically replace target output path.
                    currentStageName = Loc.Get("stage_writing");
                    writeWatch.Start();
                    string outputPath = request.OutputDataPath;
                    string outputDir = Path.GetDirectoryName(outputPath);
                    if (!string.IsNullOrEmpty(outputDir) && !Directory.Exists(outputDir))
                    {
                        Directory.CreateDirectory(outputDir);
                    }

                    _bridge.LogInfo("Writing patched game data: " + outputPath);
                    report(new PatchProgressSnapshot
                    {
                        Stage = PipelineStage.WritingFile,
                        StageTitle = Loc.Get("stage_writing"),
                        CompletedMods = completedMods,
                        TotalMods = totalMods,
                        PatchCompleted = true,
                        OutputPath = outputPath,
                        DetailMessage = Path.GetFileName(outputPath)
                    });

                    string tempPath = outputPath + "temp";
                    try
                    {
                        using (_bridge.SubscribeFileMessages(msg =>
                        {
                            report(new PatchProgressSnapshot
                            {
                                Stage = PipelineStage.WritingFile,
                                StageTitle = Loc.Get("stage_writing"),
                                CompletedMods = completedMods,
                                TotalMods = totalMods,
                                PatchCompleted = true,
                                OutputPath = outputPath,
                                DetailMessage = msg
                            });
                        }))
                        {
                            _bridge.SaveTempWithUmtBackground(outputPath);
                        }
                    }
                    catch
                    {
                        _bridge.ClearFailedSaveDictionariesBackground();
                        SafeDeleteFile(tempPath);
                        throw;
                    }

                    if (ct.IsCancellationRequested)
                    {
                        SafeDeleteFile(tempPath);
                        ct.ThrowIfCancellationRequested();
                    }

                    if (!File.Exists(tempPath))
                    {
                        throw new IOException("临时输出文件未生成: " + tempPath);
                    }

                    // Safe replacement: keep backup during swap so an I/O lock never destroys an existing target file.
                    string backupPath = outputPath + ".msl_prev";
                    bool movedBackup = false;
                    try
                    {
                        SafeDeleteFile(backupPath);
                        if (File.Exists(outputPath))
                        {
                            File.Move(outputPath, backupPath);
                            movedBackup = true;
                        }
                        File.Move(tempPath, outputPath);
                        if (movedBackup)
                        {
                            SafeDeleteFile(backupPath);
                        }
                    }
                    catch
                    {
                        if (movedBackup && !File.Exists(outputPath) && File.Exists(backupPath))
                        {
                            try { File.Move(backupPath, outputPath); } catch { }
                        }
                        SafeDeleteFile(tempPath);
                        throw;
                    }

                    _bridge.SavedDataPath = outputPath;

                    currentStageName = "保存战利品表";
                    if (!string.IsNullOrEmpty(outputDir))
                    {
                        _bridge.SaveLootTablesBackground(outputDir);
                    }

                    var finalInfo = new FileInfo(outputPath);
                    if (!finalInfo.Exists || finalInfo.Length <= 0)
                    {
                        throw new IOException("输出文件校验失败（文件不存在或大小为 0）: " + outputPath);
                    }

                    writeWatch.Stop();
                    totalWatch.Stop();

                    _bridge.LogInfo(string.Format("文件写出成功: {0} ({1:0.00} MB，写出耗时 {2} ms)",
                        outputPath, finalInfo.Length / (1024.0 * 1024.0), writeWatch.ElapsedMilliseconds));

                    report(new PatchProgressSnapshot
                    {
                        Stage = PipelineStage.WriteSucceeded,
                        StageTitle = "文件写出成功",
                        CompletedMods = completedMods,
                        TotalMods = totalMods,
                        PatchCompleted = true,
                        WriteSucceeded = true,
                        OutputPath = outputPath,
                        OutputFileSize = finalInfo.Length,
                        DetailMessage = string.Format("已写出 {0} ({1:0.00} MB)", Path.GetFileName(outputPath), finalInfo.Length / (1024.0 * 1024.0))
                    });

                    return new PipelineRunResult
                    {
                        Succeeded = true,
                        PatchCompleted = true,
                        WriteSucceeded = true,
                        AppliedModCount = completedMods,
                        PatchElapsedMs = patchWatch.ElapsedMilliseconds,
                        WriteElapsedMs = writeWatch.ElapsedMilliseconds,
                        TotalElapsedMs = totalWatch.ElapsedMilliseconds,
                        OutputPath = outputPath,
                        OutputFileSize = finalInfo.Length
                    };
                }
                catch (OperationCanceledException)
                {
                    totalWatch.Stop();
                    patchWatch.Stop();
                    writeWatch.Stop();

                    _bridge.LogWarning(string.Format("用户已取消操作（停止阶段：{0}，已完成 {1}/{2} 个模组，输出文件未改动）",
                        currentStageName, completedMods, totalMods));

                    report(new PatchProgressSnapshot
                    {
                        Stage = PipelineStage.Cancelled,
                        StageTitle = "已取消",
                        CurrentModName = null,
                        CompletedMods = completedMods,
                        TotalMods = totalMods,
                        PatchCompleted = patchCompleted,
                        WriteSucceeded = false,
                        DetailMessage = string.Format("已在「{0}」阶段安全取消，未改动输出文件。", currentStageName)
                    });

                    return new PipelineRunResult
                    {
                        Succeeded = false,
                        Cancelled = true,
                        PatchCompleted = patchCompleted,
                        WriteSucceeded = false,
                        AppliedModCount = completedMods,
                        PatchElapsedMs = patchWatch.ElapsedMilliseconds,
                        WriteElapsedMs = writeWatch.ElapsedMilliseconds,
                        TotalElapsedMs = totalWatch.ElapsedMilliseconds,
                        OutputPath = request.OutputDataPath,
                        CancelledAtStage = currentStageName
                    };
                }
                catch (Exception ex)
                {
                    totalWatch.Stop();
                    patchWatch.Stop();
                    writeWatch.Stop();

                    if (patchCompleted)
                    {
                        _bridge.LogError(ex, "补丁已完成，但文件写出阶段失败 (" + currentStageName + ")");
                    }
                    else
                    {
                        _bridge.LogError(ex, "补丁失败，步骤=" + currentStageName + (string.IsNullOrEmpty(currentModName) ? "" : "，模组=" + currentModName));
                        _bridge.LogInfo("Failed patching vanilla");
                    }

                    string logPath = request.ResolveCurrentLogPath != null ? request.ResolveCurrentLogPath() : Path.GetFullPath("logs");
                    var failure = new PipelineFailureInfo
                    {
                        StageName = currentStageName,
                        ModName = currentModName,
                        PatchWasCompleted = patchCompleted,
                        ErrorSummary = ex.Message,
                        ExceptionDetail = ex.ToString(),
                        LogFilePath = logPath
                    };

                    report(new PatchProgressSnapshot
                    {
                        Stage = PipelineStage.Failed,
                        StageTitle = patchCompleted ? "补丁已完成，但文件写出失败" : "补丁阶段失败",
                        CurrentModName = currentModName,
                        CompletedMods = completedMods,
                        TotalMods = totalMods,
                        PatchCompleted = patchCompleted,
                        WriteSucceeded = false,
                        DetailMessage = ex.Message
                    });

                    return new PipelineRunResult
                    {
                        Succeeded = false,
                        PatchCompleted = patchCompleted,
                        WriteSucceeded = false,
                        AppliedModCount = completedMods,
                        PatchElapsedMs = patchWatch.ElapsedMilliseconds,
                        WriteElapsedMs = writeWatch.ElapsedMilliseconds,
                        TotalElapsedMs = totalWatch.ElapsedMilliseconds,
                        OutputPath = request.OutputDataPath,
                        Failure = failure
                    };
                }
            });
        }

        private static void SafeDeleteFile(string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
                // Ignore cleanup failure.
            }
        }
    }
}
