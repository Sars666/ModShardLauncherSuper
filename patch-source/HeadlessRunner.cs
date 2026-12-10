using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using ModShardLauncher;
using ModShardLauncher.Mods;
using Newtonsoft.Json;
using Serilog;

namespace MslWorkbench
{
    /// <summary>
    /// CLI runner for automated benchmarking, equivalence testing, and CI validation:
    ///   ModShardLauncherSuper.exe --headless-bench --base <vanilla.win> --out <out.win>
    ///       --mods "ModA,ModB,..." [--runs 2] [--cold] [--no-l2] [--no-l3] [--mods-dir <dir>]
    /// </summary>
    public static class HeadlessRunner
    {
        public static int Run(string[] args)
        {
            string launcherDir = WorkbenchConfig.GetLauncherDirectory();
            Directory.SetCurrentDirectory(launcherDir);

            // Configure lightweight Serilog file + console sink for headless diagnostics
            string logsDir = Path.Combine(launcherDir, "logs");
            Directory.CreateDirectory(logsDir);
            string logPath = Path.Combine(logsDir, $"headless_{DateTime.Now:yyyyMMdd_HHmmss}.txt");
            Log.Logger = new LoggerConfiguration()
                .MinimumLevel.Information()
                .WriteTo.File(logPath)
                .CreateLogger();

            string basePath = null;
            string outPath = null;
            string modsDir = Path.Combine(launcherDir, "Mods");
            string modsArg = null;
            int runs = 1;
            bool forceCold = false;
            bool enableL2 = true;
            bool enableL3 = true;
            bool runValidatorOnly = false;
            bool verifyEquiv = false;
            bool allMods = false;

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a == "--base" && i + 1 < args.Length) basePath = args[++i];
                else if (a == "--out" && i + 1 < args.Length) outPath = args[++i];
                else if (a == "--mods" && i + 1 < args.Length) modsArg = args[++i];
                else if (a == "--mods-dir" && i + 1 < args.Length) modsDir = args[++i];
                else if (a == "--runs" && i + 1 < args.Length) int.TryParse(args[++i], out runs);
                else if (a == "--cold") forceCold = true;
                else if (a == "--no-l2") enableL2 = false;
                else if (a == "--no-l3") enableL3 = false;
                else if (a == "--all-mods") allMods = true;
                else if (a == "--validate-only") runValidatorOnly = true;
                else if (a == "--verify-equiv") verifyEquiv = true;
            }

            if (runValidatorOnly)
            {
                if (string.IsNullOrEmpty(basePath))
                {
                    Console.Error.WriteLine("ERROR: --validate-only requires --base <data.win>");
                    return 2;
                }
                var binRep = PostPatchValidator.ValidateWrittenBinary(basePath);
                Console.WriteLine(binRep.BuildSummary());
                return binRep.Passed ? 0 : 1;
            }

            if (string.IsNullOrEmpty(basePath) || !File.Exists(basePath))
            {
                Console.Error.WriteLine("ERROR: Missing or invalid --base <vanilla.win>: " + basePath);
                return 2;
            }
            if (string.IsNullOrEmpty(outPath))
            {
                outPath = Path.Combine(launcherDir, "output", "headless_out.win");
            }

            try
            {
                // Load requested .sml mods using FileReader.Read (which routes via Cecil trampoline to MslCompatEngine.ReadModFile)
                var smlPaths = ResolveRequestedSmlPaths(modsDir, modsArg, allMods);
                if (smlPaths.Count == 0)
                {
                    Console.Error.WriteLine("ERROR: No matching .sml files found in " + modsDir);
                    return 3;
                }

                var loadModsSw = Stopwatch.StartNew();
                var workItems = new List<ModWorkItem>();
                foreach (var sml in smlPaths)
                {
                    var mf = FileReader.Read(sml);
                    if (mf == null) throw new InvalidDataException("FileReader.Read returned null for " + sml);
                    if (mf.instance == null && mf.Assembly != null)
                    {
                        var modType = Array.Find(mf.Assembly.GetTypes(), t => !t.IsAbstract && t.IsSubclassOf(typeof(Mod)));
                        if (modType == null) throw new InvalidDataException("No Mod subclass in " + sml);
                        var inst = (Mod)Activator.CreateInstance(modType);
                        inst.LoadAssembly();
                        inst.ModFiles = mf;
                        mf.instance = inst;
                    }
                    mf.isEnabled = true;
                    workItems.Add(new ModWorkItem
                    {
                        RawModFile = mf,
                        Name = mf.Name,
                        BuildMslVersion = mf.Version,
                        SmlPath = sml
                    });
                }
                loadModsSw.Stop();

                var bridge = MslBridge.CreateHeadless();
                var pipeline = new PatchPipeline(bridge);
                var runResults = new List<object>();

                for (int r = 0; r < runs; r++)
                {
                    bool coldThisRun = forceCold && r == 0;
                    var req = new PipelineRequest
                    {
                        RunGeneration = r + 1,
                        BaseDataPath = Path.GetFullPath(basePath),
                        OutputDataPath = Path.GetFullPath(outPath),
                        MslVersion = bridge.MslVersion,
                        NeedReloadBase = true,
                        ForceColdRebuild = coldThisRun,
                        EnableL2FastIO = enableL2,
                        EnableL3PrefixCache = enableL3,
                        SkipGameRunningCheck = true,
                        OrderedMods = workItems,
                        ResolveCurrentLogPath = () => logPath,
                        CancellationToken = CancellationToken.None
                    };

                    var res = pipeline.RunPatchAndSaveCore(req, null);
                    string equivReport = null;
                    bool? equivOk = null;
                    if (verifyEquiv && res.Succeeded && DataLoader.data != null)
                    {
                        equivOk = MslFastIO.VerifyEquivalence(DataLoader.data, out equivReport);
                    }
                    runResults.Add(new
                    {
                        run = r + 1,
                        cold = coldThisRun,
                        succeeded = res.Succeeded,
                        appliedMods = res.AppliedModCount,
                        loadBaseMs = res.LoadBaseElapsedMs,
                        patchMs = res.PatchElapsedMs,
                        validateMs = res.ValidateElapsedMs,
                        writeMs = res.WriteElapsedMs,
                        totalMs = res.TotalElapsedMs,
                        outputBytes = res.OutputFileSize,
                        stageAHealed = res.StageAReport?.AutoHealedCodeEntries ?? 0,
                        stageAWarnings = res.StageAReport?.Warnings?.Count ?? 0,
                        stageBPassed = res.StageBReport?.Passed ?? true,
                        equivOk,
                        equivReport,
                        error = res.Failure?.ErrorSummary
                    });

                    if (!res.Succeeded)
                    {
                        Console.WriteLine(JsonConvert.SerializeObject(new
                        {
                            ok = false,
                            loadModsMs = loadModsSw.ElapsedMilliseconds,
                            runs = runResults,
                            logPath
                        }, Formatting.Indented));
                        return 1;
                    }
                }

                Console.WriteLine(JsonConvert.SerializeObject(new
                {
                    ok = true,
                    mods = workItems.Select(w => w.Name).ToArray(),
                    loadModsMs = loadModsSw.ElapsedMilliseconds,
                    enableL2,
                    enableL3,
                    runs = runResults,
                    outputPath = Path.GetFullPath(outPath),
                    logPath
                }, Formatting.Indented));
                return 0;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Headless benchmark failed");
                Console.Error.WriteLine("FATAL: " + ex);
                return 1;
            }
            finally
            {
                Log.CloseAndFlush();
            }
        }

        private static List<string> ResolveRequestedSmlPaths(string modsDir, string modsArg, bool allMods)
        {
            var result = new List<string>();
            if (!Directory.Exists(modsDir)) return result;

            var allFiles = Directory.GetFiles(modsDir, "*.sml").OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
            if (allMods || string.IsNullOrWhiteSpace(modsArg))
            {
                return allFiles;
            }

            var byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in allFiles)
            {
                byName[Path.GetFileNameWithoutExtension(f)] = f;
                byName[Path.GetFileName(f)] = f;
            }

            foreach (var rawToken in modsArg.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var token = rawToken.Trim();
                if (string.IsNullOrEmpty(token)) continue;
                if (File.Exists(token))
                {
                    result.Add(Path.GetFullPath(token));
                }
                else if (byName.TryGetValue(token, out var matched))
                {
                    result.Add(matched);
                }
                else
                {
                    throw new FileNotFoundException($"Requested mod '{token}' not found in '{modsDir}'.");
                }
            }
            return result;
        }
    }
}
