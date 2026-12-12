using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ModShardLauncher;

namespace MslWorkbench
{
    public sealed class ModWorkItem
    {
        public ModFile RawModFile;
        public string Name;
        public string BuildMslVersion;
        public string SmlPath;
    }

    public sealed class PipelineRequest
    {
        public long RunGeneration;
        public string BaseDataPath;
        public string OutputDataPath;
        public string MslVersion;
        public bool NeedReloadBase;
        public bool ForceColdRebuild;
        public bool EnableL2FastIO = true;
        public bool EnableL3PrefixCache = true;
        public bool SkipGameRunningCheck;
        public List<ModWorkItem> OrderedMods;
        public Func<string> ResolveCurrentLogPath;
        public CancellationToken CancellationToken;
        internal ScriptChanges Changes = new ScriptChanges();
    }

    // Track actual writes per attempt. Reading a script alone is not a conflict.
    internal sealed class ScriptChanges
    {
        private sealed class ModChanges
        {
            public readonly ConcurrentDictionary<string, byte> Writes = new();
            public readonly ConcurrentDictionary<string, byte> Missing = new();
        }

        private static readonly AsyncLocal<ModChanges> Active = new();
        private readonly Dictionary<string, string> _lastWriter = new(StringComparer.Ordinal);
        public string PreviousMod { get; private set; }
        public string Script { get; private set; }
        public string FailedMod { get; private set; }

        public static void RecordWrite(string name)
        {
            if (!string.IsNullOrEmpty(name)) Active.Value?.Writes.TryAdd(name, 0);
        }

        public static void RecordMissing(string name)
        {
            if (!string.IsNullOrEmpty(name)) Active.Value?.Missing.TryAdd(name, 0);
        }

        public void Apply(MslBridge bridge, ModWorkItem mod)
        {
            var changes = new ModChanges();
            var parent = Active.Value;
            Active.Value = changes;
            try
            {
                bridge.ApplySingleModBackground(mod.RawModFile);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                foreach (System.Text.RegularExpressions.Match match in Regex.Matches(ex.GetBaseException().Message, @"\bgml_[\w$]+"))
                {
                    if (!_lastWriter.TryGetValue(match.Value, out var previous)) continue;
                    PreviousMod = previous;
                    FailedMod = mod.Name;
                    Script = match.Value;
                    bridge.LogWarning(Loc.Fmt("conflict_script", mod.Name, previous, Script));
                    break;
                }
                throw;
            }
            finally
            {
                Active.Value = parent;
            }

            if (!changes.Missing.IsEmpty)
                bridge.LogWarning(Loc.Fmt("missing_probe", mod.Name, changes.Missing.Count,
                    string.Join(", ", changes.Missing.Keys.OrderBy(name => name).Take(6))));

            foreach (string name in changes.Writes.Keys)
            {
                if (_lastWriter.TryGetValue(name, out var previous))
                    Serilog.Log.Debug("[Shared script] {Script}: {First} -> {Second}", name, previous, mod.Name);
                _lastWriter[name] = mod.Name;
            }
        }
    }

    public sealed class PatchPipeline
    {
        private readonly MslBridge _bridge;

        public PatchPipeline(MslBridge bridge)
        {
            _bridge = bridge;
        }

        public Task<bool> LoadBaseAsync(string basePath, Action<string> onMessage, bool forceCold = false)
        {
            return Task.Run(() =>
            {
                using (_bridge.SubscribeFileMessages(msg =>
                {
                    if (onMessage != null && !string.IsNullOrWhiteSpace(msg))
                    {
                        onMessage(msg);
                    }
                }))
                {
                    return _bridge.LoadBaseFileBackground(basePath, forceCold);
                }
            });
        }

        public Task<PipelineRunResult> RunPatchAndSaveAsync(PipelineRequest request, Action<PatchProgressSnapshot> onProgress)
        {
            return Task.Run(() => RunPatchAndSaveCore(request, onProgress));
        }

        public PipelineRunResult RunPatchAndSaveCore(PipelineRequest request, Action<PatchProgressSnapshot> onProgress)
        {
            request.Changes = new ScriptChanges();
            var totalWatch = Stopwatch.StartNew();
            var loadBaseWatch = new Stopwatch();
            var patchWatch = new Stopwatch();
            var validateWatch = new Stopwatch();
            var writeWatch = new Stopwatch();

            bool patchCompleted = false;
            string currentStageName = Loc.Get("stage_loading_base");
            string currentModName = null;
            int completedMods = 0;
            int totalMods = request.OrderedMods != null ? request.OrderedMods.Count : 0;
            var ct = request.CancellationToken;
            string tempPath = null;
            ValidationReport stageAReport = null;
            ValidationReport stageBReport = null;

            void Report(PatchProgressSnapshot snap)
            {
                snap.RunGeneration = request.RunGeneration;
                onProgress?.Invoke(snap);
            }

            try
            {
                ct.ThrowIfCancellationRequested();

                // Pre-flight checks: target disk space & game running lock check.
                EngineHooks.SetEnableL2FastIO?.Invoke(request.EnableL2FastIO);
                EngineHooks.SetForceColdRebuild?.Invoke(request.ForceColdRebuild);

                ValidateTargetDiskSpace(request.BaseDataPath, request.OutputDataPath);
                if (!request.SkipGameRunningCheck)
                {
                    EnsureGameNotRunningInOutputDir(request.OutputDataPath);
                }

                // L3 Full Build Cache shortcut: always compute cacheKey when EnableL3PrefixCache is on
                // (so even a --cold run stores its freshly built output for subsequent runs!).
                string l3BuildCacheKey = null;
                var modSpecs = request.OrderedMods != null
                    ? request.OrderedMods.Select(m => (m.Name, m.SmlPath)).ToList()
                    : new List<(string Name, string SmlPath)>();
                string outDirEarly = Path.GetDirectoryName(request.OutputDataPath);
                if (request.EnableL3PrefixCache && MslFastIO.IsModsetCacheEligible(modSpecs))
                {
                    l3BuildCacheKey = MslFastIO.ComputeModsetCacheKey(request.BaseDataPath, request.MslVersion, modSpecs);
                    if (!request.ForceColdRebuild)
                    {
                        if (!string.IsNullOrEmpty(outDirEarly) && !Directory.Exists(outDirEarly))
                        {
                            Directory.CreateDirectory(outDirEarly);
                        }
                        if (MslFastIO.TryReplayFullBuildCache(l3BuildCacheKey, request.OutputDataPath, outDirEarly, _bridge.LogInfo, ct))
                        {
                            totalWatch.Stop();
                            var cachedInfo = new FileInfo(request.OutputDataPath);
                            for (int r = 0; r < totalMods; r++)
                            {
                                _bridge.SetModPatchStatus(request.OrderedMods[r].RawModFile, 2);
                            }
                            _bridge.SavedDataPath = request.OutputDataPath;
                            _bridge.LogInfo(string.Format("文件写出成功: {0} ({1:0.00} MB，L3 缓存复用耗时 {2} ms)",
                                request.OutputDataPath,
                                (cachedInfo.Exists ? cachedInfo.Length : 0) / (1024.0 * 1024.0),
                                totalWatch.ElapsedMilliseconds));
                            Report(new PatchProgressSnapshot
                            {
                                Stage = PipelineStage.WriteSucceeded,
                                StageTitle = Loc.Get("stage_saved"),
                                CompletedMods = totalMods,
                                TotalMods = totalMods,
                                PatchCompleted = true,
                                WriteSucceeded = true,
                                OutputPath = request.OutputDataPath,
                                OutputFileSize = cachedInfo.Exists ? cachedInfo.Length : 0,
                                DetailMessage = Loc.Fmt("detail_saved_mb", Path.GetFileName(request.OutputDataPath), (cachedInfo.Exists ? cachedInfo.Length : 0) / (1024.0 * 1024.0))
                            });
                            return new PipelineRunResult
                            {
                                Succeeded = true,
                                PatchCompleted = true,
                                WriteSucceeded = true,
                                AppliedModCount = totalMods,
                                LoadBaseElapsedMs = 0,
                                PatchElapsedMs = 0,
                                ValidateElapsedMs = 0,
                                WriteElapsedMs = totalWatch.ElapsedMilliseconds,
                                TotalElapsedMs = totalWatch.ElapsedMilliseconds,
                                OutputPath = request.OutputDataPath,
                                OutputFileSize = cachedInfo.Exists ? cachedInfo.Length : 0
                            };
                        }
                    }
                }

                // Kick off parallel read-only texture pre-decode while base loads / prepares.
                var orderedModFiles = request.OrderedMods != null
                    ? request.OrderedMods.Select(m => m.RawModFile).Where(mf => mf != null).ToList()
                    : new List<ModFile>();
                if (orderedModFiles.Count > 0)
                {
                    EngineHooks.StartTexturePreload?.Invoke(orderedModFiles, ct);
                }

                // Stage 1: Ensure a clean base data.win/vanilla.win is loaded.
                if (request.ForceColdRebuild || request.NeedReloadBase || !_bridge.IsDataLoaded() ||
                    !string.Equals(_bridge.LoadedDataPath, request.BaseDataPath, StringComparison.OrdinalIgnoreCase))
                {
                    currentStageName = Loc.Get("stage_loading_base");
                    loadBaseWatch.Start();
                    Report(new PatchProgressSnapshot
                    {
                        Stage = PipelineStage.LoadingBase,
                        StageTitle = Loc.Get("stage_loading_base"),
                        CompletedMods = 0,
                        TotalMods = totalMods,
                        DetailMessage = Path.GetFileName(request.BaseDataPath)
                    });

                    using (_bridge.SubscribeFileMessages(msg =>
                    {
                        Report(new PatchProgressSnapshot
                        {
                            Stage = PipelineStage.LoadingBase,
                            StageTitle = Loc.Get("stage_loading_base"),
                            CompletedMods = 0,
                            TotalMods = totalMods,
                            DetailMessage = msg
                        });
                    }))
                    {
                        _bridge.LoadBaseFileBackground(request.BaseDataPath, request.ForceColdRebuild);
                    }
                    loadBaseWatch.Stop();
                }

                ct.ThrowIfCancellationRequested();
                var baseline = _bridge.GetOrCaptureBaseline(request.BaseDataPath, _bridge.CurrentData, request.ForceColdRebuild);

                // Stage 2: Prepare clean static state & inner MSL hooks (NO 17s warmup, NO mod-to-mod decompiler resets!).
                currentStageName = Loc.Get("stage_preparing");
                patchWatch.Start();
                Report(new PatchProgressSnapshot
                {
                    Stage = PipelineStage.PreparingPatch,
                    StageTitle = Loc.Get("stage_preparing"),
                    CompletedMods = 0,
                    TotalMods = totalMods,
                    DetailMessage = "InjectLog / PatchInnerFile..."
                });
                _bridge.PreparePatchEnvironmentBackground();
                ct.ThrowIfCancellationRequested();

                // Optional L3 Prefix-Chained Delta Cache replay
                int startModIndex = 0;
                if (request.EnableL3PrefixCache && !request.ForceColdRebuild && totalMods > 0 && EngineHooks.TryReplayPrefixCache != null)
                {
                    int replayed = EngineHooks.TryReplayPrefixCache(_bridge.CurrentData, request.BaseDataPath, orderedModFiles, false);
                    if (replayed > 0 && replayed <= totalMods)
                    {
                        startModIndex = replayed;
                        completedMods = replayed;
                        for (int r = 0; r < replayed; r++)
                        {
                            _bridge.SetModPatchStatus(request.OrderedMods[r].RawModFile, 2);
                        }
                        _bridge.LogInfo($"[L3] Prefix cache hit: replayed {replayed}/{totalMods} mods.");
                        Report(new PatchProgressSnapshot
                        {
                            Stage = PipelineStage.PatchingMods,
                            StageTitle = Loc.Get("stage_patching"),
                            CurrentModName = request.OrderedMods[replayed - 1].Name,
                            CurrentModIndex = replayed - 1,
                            CompletedMods = completedMods,
                            TotalMods = totalMods,
                            DetailMessage = $"[L3 Cache] {replayed}/{totalMods}"
                        });
                    }
                }

                // Stage 3: Apply remaining mods sequentially in exact snapshotted order.
                currentStageName = Loc.Get("stage_patching");
                for (int i = startModIndex; i < totalMods; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var mod = request.OrderedMods[i];
                    currentModName = mod.Name;

                    if (!File.Exists(mod.SmlPath))
                    {
                        throw new FileNotFoundException("Mod file missing: " + mod.SmlPath, mod.SmlPath);
                    }

                    Report(new PatchProgressSnapshot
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

                    request.Changes.Apply(_bridge, mod);

                    modWatch.Stop();
                    _bridge.SetModPatchStatus(mod.RawModFile, 2); // PatchStatus.Success
                    _bridge.LogInfo(string.Format("已应用 {0}，耗时 {1} ms", mod.Name, modWatch.ElapsedMilliseconds));

                    if (request.EnableL3PrefixCache && EngineHooks.SavePrefixCheckpoint != null)
                    {
                        EngineHooks.SavePrefixCheckpoint(_bridge.CurrentData, request.BaseDataPath, orderedModFiles, i + 1);
                    }

                    completedMods = i + 1;
                    Report(new PatchProgressSnapshot
                    {
                        Stage = PipelineStage.PatchingMods,
                        StageTitle = Loc.Get("stage_patching"),
                        CurrentModName = mod.Name,
                        CurrentModIndex = i,
                        CompletedMods = completedMods,
                        TotalMods = totalMods,
                        LastModElapsedMs = modWatch.ElapsedMilliseconds,
                        DetailMessage = string.Format("{0} ({1:0.00}s)", mod.Name, modWatch.ElapsedMilliseconds / 1000.0)
                    });

                    ct.ThrowIfCancellationRequested();
                }

                // Stage 4: Finalize disclaimer rooms, mod menus, helper functions, and loot scripts.
                currentModName = null;
                currentStageName = Loc.Get("stage_finalizing");
                ct.ThrowIfCancellationRequested();
                Report(new PatchProgressSnapshot
                {
                    Stage = PipelineStage.FinalizingPatch,
                    StageTitle = Loc.Get("stage_finalizing"),
                    CompletedMods = completedMods,
                    TotalMods = totalMods,
                    DetailMessage = "Menus / Disclaimers / LootScripts..."
                });

                _bridge.FinalizeModPatchesBackground();
                patchWatch.Stop();

                // Stage 4.5: Post-Patch Validator Stage A (Pre-Write In-Memory Integrity Check & Auto-Healer)
                currentStageName = Loc.Get("stage_validating");
                validateWatch.Start();
                var dirtyCodes = EngineHooks.GetDirtyCodes?.Invoke(_bridge.CurrentData);
                var dirtyTables = EngineHooks.GetDirtyTables?.Invoke(_bridge.CurrentData);
                stageAReport = PostPatchValidator.ValidateInMemory(_bridge.CurrentData, baseline, dirtyCodes, dirtyTables, autoHeal: true);
                validateWatch.Stop();

                if (stageAReport.AutoHealedCodeEntries > 0)
                {
                    _bridge.LogWarning($"[Validator] Stage A auto-healed {stageAReport.AutoHealedCodeEntries} CODE parent-child adjacency violations ({stageAReport.ElapsedMs} ms).");
                }
                foreach (var w in stageAReport.Warnings)
                {
                    _bridge.LogWarning("[Validator] " + w);
                }
                if (!stageAReport.Passed)
                {
                    throw new InvalidDataException("Post-Patch Validator Stage A blocked write:\n" + stageAReport.BuildSummary());
                }
                _bridge.LogInfo($"[Validator] Stage A passed in {stageAReport.ElapsedMs} ms.");

                _bridge.LogInfo(string.Format("Patching lasts {{{0}}} ms", patchWatch.ElapsedMilliseconds));
                _bridge.LogInfo("Successfully patch vanilla");

                patchCompleted = true;
                Report(new PatchProgressSnapshot
                {
                    Stage = PipelineStage.PatchCompleted,
                    StageTitle = Loc.Get("stage_patched"),
                    CompletedMods = completedMods,
                    TotalMods = totalMods,
                    PatchCompleted = true,
                    DetailMessage = string.Format("{0} ({1:0.00}s)", Loc.Get("stage_patched"), patchWatch.ElapsedMilliseconds / 1000.0)
                });

                ct.ThrowIfCancellationRequested();

                // Stage 5: Write patched data to a unique temp file, run Stage B binary smoke check, then atomically replace.
                currentStageName = Loc.Get("stage_writing");
                writeWatch.Start();
                string outputPath = request.OutputDataPath;
                string outputDir = Path.GetDirectoryName(outputPath);
                if (!string.IsNullOrEmpty(outputDir) && !Directory.Exists(outputDir))
                {
                    Directory.CreateDirectory(outputDir);
                }

                _bridge.LogInfo("Writing patched game data: " + outputPath);
                Report(new PatchProgressSnapshot
                {
                    Stage = PipelineStage.WritingFile,
                    StageTitle = Loc.Get("stage_writing"),
                    CompletedMods = completedMods,
                    TotalMods = totalMods,
                    PatchCompleted = true,
                    OutputPath = outputPath,
                    DetailMessage = Path.GetFileName(outputPath)
                });

                tempPath = outputPath + $".{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
                try
                {
                    using (_bridge.SubscribeFileMessages(msg =>
                    {
                        Report(new PatchProgressSnapshot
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
                        _bridge.WriteDataWinToTempBackground(tempPath, request.EnableL2FastIO, ct);
                    }
                }
                catch
                {
                    _bridge.ClearFailedSaveDictionariesBackground();
                    SafeFileIO.SafeDelete(tempPath);
                    throw;
                }

                if (ct.IsCancellationRequested)
                {
                    SafeFileIO.SafeDelete(tempPath);
                    ct.ThrowIfCancellationRequested();
                }

                if (!File.Exists(tempPath))
                {
                    throw new IOException("Temporary output file was not generated: " + tempPath);
                }

                // Stage 5.5: Post-Patch Validator Stage B (Binary Smoke Check BEFORE touching outputPath!)
                currentStageName = Loc.Get("stage_validating");
                validateWatch.Start();
                stageBReport = PostPatchValidator.ValidateWrittenBinary(tempPath);
                validateWatch.Stop();
                if (!stageBReport.Passed)
                {
                    SafeFileIO.SafeDelete(tempPath);
                    throw new InvalidDataException("Post-Patch Validator Stage B blocked atomic swap (original data.win untouched):\n" + stageBReport.BuildSummary());
                }
                _bridge.LogInfo($"[Validator] Stage B binary check passed in {stageBReport.ElapsedMs} ms.");

                // Save loot tables BEFORE atomic swap so a loot-table write failure never leaves a half-committed data.win.
                currentStageName = Loc.Get("stage_saving_loot");
                if (!string.IsNullOrEmpty(outputDir))
                {
                    _bridge.SaveLootTablesBackground(outputDir);
                }

                // Atomic replacement with Defender-lock retry
                currentStageName = Loc.Get("stage_writing");
                string backupPath = outputPath + ".msl_prev";
                SafeFileIO.ReplaceWithRetry(tempPath, outputPath, backupPath);
                tempPath = null; // Successfully moved

                _bridge.SavedDataPath = outputPath;

                var finalInfo = new FileInfo(outputPath);
                if (!finalInfo.Exists || finalInfo.Length <= 0)
                {
                    throw new IOException("Output file verification failed (missing or 0 bytes): " + outputPath);
                }

                // Store validated build in L3 Full Build Cache for near-instant future replays
                if (request.EnableL3PrefixCache && !string.IsNullOrEmpty(l3BuildCacheKey))
                {
                    MslFastIO.StoreFullBuildCache(l3BuildCacheKey, outputPath, outputDir, request.MslVersion, _bridge.LogInfo);
                }

                writeWatch.Stop();
                totalWatch.Stop();

                _bridge.LogInfo(string.Format("文件写出成功: {0} ({1:0.00} MB，写出耗时 {2} ms，总耗时 {3} ms)",
                    outputPath, finalInfo.Length / (1024.0 * 1024.0), writeWatch.ElapsedMilliseconds, totalWatch.ElapsedMilliseconds));

                Report(new PatchProgressSnapshot
                {
                    Stage = PipelineStage.WriteSucceeded,
                    StageTitle = Loc.Get("stage_saved"),
                    CompletedMods = completedMods,
                    TotalMods = totalMods,
                    PatchCompleted = true,
                    WriteSucceeded = true,
                    OutputPath = outputPath,
                    OutputFileSize = finalInfo.Length,
                    DetailMessage = Loc.Fmt("detail_saved_mb", Path.GetFileName(outputPath), finalInfo.Length / (1024.0 * 1024.0))
                });

                return new PipelineRunResult
                {
                    Succeeded = true,
                    PatchCompleted = true,
                    WriteSucceeded = true,
                    AppliedModCount = completedMods,
                    LoadBaseElapsedMs = loadBaseWatch.ElapsedMilliseconds,
                    PatchElapsedMs = patchWatch.ElapsedMilliseconds,
                    ValidateElapsedMs = validateWatch.ElapsedMilliseconds,
                    WriteElapsedMs = writeWatch.ElapsedMilliseconds,
                    TotalElapsedMs = totalWatch.ElapsedMilliseconds,
                    OutputPath = outputPath,
                    OutputFileSize = finalInfo.Length,
                    StageAReport = stageAReport,
                    StageBReport = stageBReport
                };
            }
            catch (OperationCanceledException)
            {
                totalWatch.Stop();
                patchWatch.Stop();
                writeWatch.Stop();
                SafeFileIO.SafeDelete(tempPath);

                _bridge.LogWarning(string.Format("用户已取消操作（停止阶段：{0}，已完成 {1}/{2} 个模组，输出文件未改动）",
                    currentStageName, completedMods, totalMods));

                Report(new PatchProgressSnapshot
                {
                    Stage = PipelineStage.Cancelled,
                    StageTitle = Loc.Get("stage_cancelled"),
                    CurrentModName = null,
                    CompletedMods = completedMods,
                    TotalMods = totalMods,
                    PatchCompleted = patchCompleted,
                    WriteSucceeded = false,
                    DetailMessage = Loc.Fmt("detail_cancelled", currentStageName)
                });

                return new PipelineRunResult
                {
                    Succeeded = false,
                    Cancelled = true,
                    PatchCompleted = patchCompleted,
                    WriteSucceeded = false,
                    AppliedModCount = completedMods,
                    LoadBaseElapsedMs = loadBaseWatch.ElapsedMilliseconds,
                    PatchElapsedMs = patchWatch.ElapsedMilliseconds,
                    ValidateElapsedMs = validateWatch.ElapsedMilliseconds,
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
                SafeFileIO.SafeDelete(tempPath);

                if (patchCompleted)
                {
                    _bridge.LogError(ex, "补丁已完成，但文件写出或校验失败 (" + currentStageName + ")");
                }
                else
                {
                    _bridge.LogError(ex, "补丁失败，步骤=" + currentStageName + (string.IsNullOrEmpty(currentModName) ? "" : "，模组=" + currentModName));
                    _bridge.LogInfo("Failed patching vanilla");
                }

                string logPath = request.ResolveCurrentLogPath != null
                    ? request.ResolveCurrentLogPath()
                    : Path.Combine(WorkbenchConfig.GetLauncherDirectory(), "logs");

                var failure = new PipelineFailureInfo
                {
                    StageName = currentStageName,
                    ModName = currentModName,
                    PatchWasCompleted = patchCompleted,
                    ErrorSummary = ex.Message,
                    ExceptionDetail = ex.ToString(),
                    LogFilePath = logPath
                };

                Report(new PatchProgressSnapshot
                {
                    Stage = PipelineStage.Failed,
                    StageTitle = patchCompleted ? Loc.Get("stage_failed_write") : Loc.Get("stage_failed_patch"),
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
                    LoadBaseElapsedMs = loadBaseWatch.ElapsedMilliseconds,
                    PatchElapsedMs = patchWatch.ElapsedMilliseconds,
                    ValidateElapsedMs = validateWatch.ElapsedMilliseconds,
                    WriteElapsedMs = writeWatch.ElapsedMilliseconds,
                    TotalElapsedMs = totalWatch.ElapsedMilliseconds,
                    OutputPath = request.OutputDataPath,
                    StageAReport = stageAReport,
                    StageBReport = stageBReport,
                    Failure = failure
                };
            }
            finally
            {
                SafeFileIO.SafeDelete(tempPath);
                // A conflict can immediately trigger a fresh read. UndertaleIO's reader
                // uses shared state, so do not race it with background base preparation.
                _bridge.CleanupAfterRun(keepResidentBase: request.Changes.PreviousMod == null);
            }
        }

        private static void ValidateTargetDiskSpace(string basePath, string outputPath)
        {
            if (string.IsNullOrWhiteSpace(outputPath)) return;
            try
            {
                string fullOut = Path.GetFullPath(outputPath);
                string root = Path.GetPathRoot(fullOut);
                if (string.IsNullOrEmpty(root)) return;

                var drive = new DriveInfo(root);
                if (!drive.IsReady) return;

                long baseBytes = (!string.IsNullOrWhiteSpace(basePath) && File.Exists(basePath))
                    ? new FileInfo(basePath).Length
                    : 180L * 1024 * 1024;
                long requiredBytes = (long)(baseBytes * 1.5) + (100L * 1024 * 1024);

                if (drive.AvailableFreeSpace < requiredBytes)
                {
                    throw new IOException(Loc.Fmt("err_disk_space",
                        requiredBytes / (1024.0 * 1024.0),
                        drive.AvailableFreeSpace / (1024.0 * 1024.0)));
                }
            }
            catch (IOException)
            {
                throw;
            }
            catch
            {
                // Ignore non-standard/UNC drive info errors.
            }
        }

        private static void EnsureGameNotRunningInOutputDir(string outputPath)
        {
            if (string.IsNullOrWhiteSpace(outputPath)) return;
            try
            {
                string outDir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
                if (string.IsNullOrEmpty(outDir)) return;

                var procs = Process.GetProcessesByName("StoneShard");
                try
                {
                    for (int i = 0; i < procs.Length; i++)
                    {
                        var p = procs[i];
                        try
                        {
                            string exePath = p.MainModule?.FileName;
                            string exeDir = !string.IsNullOrEmpty(exePath) ? Path.GetDirectoryName(Path.GetFullPath(exePath)) : null;
                            if (string.IsNullOrEmpty(exeDir) ||
                                string.Equals(exeDir.TrimEnd('\\', '/'), outDir.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
                            {
                                throw new IOException(Loc.Get("err_game_running"));
                            }
                        }
                        catch (IOException)
                        {
                            throw;
                        }
                        catch
                        {
                            // Access denied inspecting MainModule -> still warn/block if output file is locked.
                        }
                    }
                }
                finally
                {
                    for (int i = 0; i < procs.Length; i++) procs[i].Dispose();
                }
            }
            catch (IOException)
            {
                throw;
            }
            catch
            {
            }
        }
    }
}
