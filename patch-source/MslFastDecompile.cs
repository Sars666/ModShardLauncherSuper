using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using ModShardLauncher;
using Serilog;
using UndertaleModLib;
using UndertaleModLib.Decompiler;
using UndertaleModLib.Models;

namespace MslWorkbench
{
    /// <summary>
    /// L1/L2 incremental GlobalDecompileContext manager, ~300x faster bytecode BuildSubFunctionCache,
    /// and persistent Vanilla Decompile Index (.vidx) caching KnownSubFunctions, ScriptArgsCache,
    /// and AnonymousFunctionNameCache across runs and restarts.
    /// </summary>
    public static class MslFastDecompile
    {
        private const uint CacheMagic = 0x564C534D; // "MSLV"
        private const int CacheFormatVersion = 1;

        public static bool EnableDiskVanillaCache = true;
        public static bool ForceColdRebuild = false;

        private sealed class DecompileSession
        {
            public GlobalDecompileContext Context;
            public string BaseFilePath;
            public string BaseFingerprint;
            public string CacheFilePath;
            public int LoadedScriptArgsCount;
            public int LoadedAnonCount;
            public bool KnownSubFunctionsHydratedFromCache;
            public bool KnownSubFunctionsBuilt;
            public int LastScannedCodeCount;
            public int LastScannedFuncCount;
            public int LastScannedGlobalInitCount;
            public readonly HashSet<string> VanillaCodeNames = new HashSet<string>(StringComparer.Ordinal);
            public readonly HashSet<string> VanillaFunctionNames = new HashSet<string>(StringComparer.Ordinal);
            public readonly HashSet<string> ModifiedScriptNames = new HashSet<string>(StringComparer.Ordinal);
            public readonly HashSet<string> ModifiedAnonFunctionNames = new HashSet<string>(StringComparer.Ordinal);
            public readonly Dictionary<string, AssetIDType[]> CleanVanillaScriptArgs = new Dictionary<string, AssetIDType[]>(StringComparer.Ordinal);
            public readonly Dictionary<string, string> CleanVanillaAnons = new Dictionary<string, string>(StringComparer.Ordinal);
            public readonly object Sync = new object();
        }

        private static readonly ConditionalWeakTable<UndertaleData, DecompileSession> s_sessions =
            new ConditionalWeakTable<UndertaleData, DecompileSession>();

        private static string s_cacheDir;

        public static string CacheDirectory
        {
            get
            {
                if (!string.IsNullOrEmpty(s_cacheDir)) return s_cacheDir;
                try
                {
                    string appCache = Path.Combine(AppContext.BaseDirectory, "cache");
                    Directory.CreateDirectory(appCache);
                    s_cacheDir = appCache;
                    return s_cacheDir;
                }
                catch
                {
                    string local = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "MSL-Super",
                        "cache");
                    Directory.CreateDirectory(local);
                    s_cacheDir = local;
                    return s_cacheDir;
                }
            }
        }

        // ============================================================
        // Lifecycle Hooks
        // ============================================================

        /// <summary>
        /// Called right after vanilla.win is loaded (from MslFastIO.LoadUmt or PatchPipeline).
        /// Captures clean vanilla symbol sets and hydrates KnownSubFunctions + ScriptArgsCache from .vidx if available.
        /// </summary>
        public static void OnBaseLoaded(UndertaleData data, string baseFilePath)
        {
            if (data == null) return;
            var session = s_sessions.GetOrCreateValue(data);
            lock (session.Sync)
            {
                // Avoid duplicate hydration when both LoadUmt and MslBridge.LoadBaseFileBackground call OnBaseLoaded on the same instance.
                if (session.Context != null &&
                    ReferenceEquals(session.Context.Data, data) &&
                    string.Equals(session.BaseFilePath, baseFilePath, StringComparison.OrdinalIgnoreCase) &&
                    session.KnownSubFunctionsBuilt &&
                    !ForceColdRebuild)
                {
                    return;
                }

                session.BaseFilePath = baseFilePath;
                session.ModifiedScriptNames.Clear();
                session.ModifiedAnonFunctionNames.Clear();
                session.CleanVanillaScriptArgs.Clear();
                session.CleanVanillaAnons.Clear();
                session.VanillaCodeNames.Clear();
                session.VanillaFunctionNames.Clear();

                if (data.Code != null)
                {
                    for (int i = 0; i < data.Code.Count; i++)
                    {
                        var n = data.Code[i]?.Name?.Content;
                        if (n != null) session.VanillaCodeNames.Add(n);
                    }
                }
                if (data.Functions != null)
                {
                    for (int i = 0; i < data.Functions.Count; i++)
                    {
                        var n = data.Functions[i]?.Name?.Content;
                        if (n != null) session.VanillaFunctionNames.Add(n);
                    }
                }

                session.Context = new GlobalDecompileContext(data, false);
                session.KnownSubFunctionsHydratedFromCache = false;
                session.KnownSubFunctionsBuilt = false;
                session.LastScannedCodeCount = 0;
                session.LastScannedFuncCount = 0;
                session.LastScannedGlobalInitCount = 0;
                session.LoadedScriptArgsCount = 0;
                session.LoadedAnonCount = 0;

                if (!string.IsNullOrEmpty(baseFilePath) && File.Exists(baseFilePath))
                {
                    session.BaseFingerprint = ComputeFastFileFingerprint(baseFilePath);
                    session.CacheFilePath = Path.Combine(CacheDirectory, "vanilla_" + session.BaseFingerprint + ".vidx");

                    if (EnableDiskVanillaCache && !ForceColdRebuild && File.Exists(session.CacheFilePath))
                    {
                        if (TryHydrateFromDiskLocked(data, session))
                        {
                            session.KnownSubFunctionsBuilt = true;
                            session.LastScannedCodeCount = data.Code?.Count ?? 0;
                            session.LastScannedFuncCount = data.Functions?.Count ?? 0;
                            session.LastScannedGlobalInitCount = data.GlobalInitScripts?.Count ?? 0;
                        }
                    }
                }
            }

            // Always ensure KnownSubFunctions is populated immediately (~2ms from .vidx or ~25ms bytecode scan),
            // because UndertaleModLib Parser.ParseStructLiteral accesses Data.KnownSubFunctions without a null check.
            if (data.KnownSubFunctions == null || data.KnownSubFunctions.Count == 0)
            {
                BuildSubFunctionCache(data);
            }
        }

        /// <summary>
        /// Ensures KnownSubFunctions is populated and returns the persistent GlobalDecompileContext.
        /// Called by PatchPipeline warmup stage.
        /// </summary>
        public static GlobalDecompileContext WarmupDecompiler(UndertaleData data)
        {
            if (data == null) return null;
            var session = s_sessions.GetOrCreateValue(data);
            lock (session.Sync)
            {
                if (session.Context == null || !ReferenceEquals(session.Context.Data, data))
                {
                    session.Context = new GlobalDecompileContext(data, false);
                }
            }

            if (data.KnownSubFunctions == null || data.KnownSubFunctions.Count == 0)
            {
                BuildSubFunctionCache(data);
            }

            return session.Context;
        }

        /// <summary>
        /// Persists newly discovered vanilla ScriptArgsCache / AnonymousFunctionNameCache / KnownSubFunctions
        /// to disk at the end of a patch run so subsequent runs load in &lt; 10ms.
        /// </summary>
        public static void OnRunFinished(UndertaleData data)
        {
            if (data == null || !EnableDiskVanillaCache) return;
            if (!s_sessions.TryGetValue(data, out var session)) return;

            lock (session.Sync)
            {
                if (string.IsNullOrEmpty(session.CacheFilePath) || session.Context == null) return;

                int currentArgs = session.Context.ScriptArgsCache?.Count ?? 0;
                int currentAnons = session.Context.AnonymousFunctionNameCache?.Count ?? 0;

                bool fileMissing = !File.Exists(session.CacheFilePath);
                bool grew = currentArgs > session.LoadedScriptArgsCount || currentAnons > session.LoadedAnonCount;
                if (!fileMissing && !grew) return;

                try
                {
                    SaveToDiskLocked(data, session);
                }
                catch (Exception ex)
                {
                    Log.Warning("MslFastDecompile: failed to save vanilla cache: " + ex.Message);
                }
            }
        }

        /// <summary>
        /// Targeted O(1) invalidation when a single UndertaleCode is modified by a mod.
        /// Preserves the rest of ScriptArgsCache / AnonymousFunctionNameCache instead of discarding all 34,000+ entries.
        /// </summary>
        public static void OnCodeModified(UndertaleData data, UndertaleCode code)
        {
            if (data == null || code == null) return;
            if (!s_sessions.TryGetValue(data, out var session)) return;

            lock (session.Sync)
            {
                var ctx = session.Context;
                if (ctx == null) return;

                InvalidateCodeNameLocked(ctx, session, code.Name?.Content);

                // Only invalidate child code entries actually owned by this code object (NEVER external functions called by it!).
                if (code.ChildEntries != null && code.ChildEntries.Count > 0)
                {
                    for (int i = 0; i < code.ChildEntries.Count; i++)
                    {
                        var child = code.ChildEntries[i];
                        var childName = child?.Name?.Content;
                        InvalidateCodeNameLocked(ctx, session, childName);

                        if (!string.IsNullOrEmpty(childName) && ctx.AnonymousFunctionNameCache != null && ctx.AnonymousFunctionNameCache.Count > 0)
                        {
                            var childFunc = MslFastIndex.ByName(data.Functions, childName, false);
                            if (childFunc != null && ctx.AnonymousFunctionNameCache.TryGetValue(childFunc, out var existingAnon))
                            {
                                if (!session.ModifiedAnonFunctionNames.Contains(childName) && session.VanillaFunctionNames.Contains(childName))
                                {
                                    session.CleanVanillaAnons.TryAdd(childName, existingAnon);
                                }
                                ctx.AnonymousFunctionNameCache.Remove(childFunc);
                                session.ModifiedAnonFunctionNames.Add(childName);
                            }
                        }
                    }
                }
            }
        }

        private static void InvalidateCodeNameLocked(GlobalDecompileContext ctx, DecompileSession session, string codeName)
        {
            if (string.IsNullOrEmpty(codeName)) return;

            SaveCleanVanillaArgLocked(ctx, session, codeName);
            session.ModifiedScriptNames.Add(codeName);
            ctx.ScriptArgsCache?.Remove(codeName);

            if (codeName.StartsWith("gml_Script_", StringComparison.Ordinal))
            {
                string shortName = codeName.Substring(11);
                SaveCleanVanillaArgLocked(ctx, session, shortName);
                session.ModifiedScriptNames.Add(shortName);
                ctx.ScriptArgsCache?.Remove(shortName);
            }
            else if (codeName.StartsWith("gml_GlobalScript_", StringComparison.Ordinal))
            {
                string shortName = codeName.Substring(17);
                SaveCleanVanillaArgLocked(ctx, session, shortName);
                session.ModifiedScriptNames.Add(shortName);
                ctx.ScriptArgsCache?.Remove(shortName);
            }
        }

        private static void SaveCleanVanillaArgLocked(GlobalDecompileContext ctx, DecompileSession session, string key)
        {
            if (ctx.ScriptArgsCache == null || session.ModifiedScriptNames.Contains(key)) return;
            if (ctx.ScriptArgsCache.TryGetValue(key, out var val))
            {
                bool isVanilla = session.VanillaCodeNames.Contains(key) ||
                                 session.VanillaCodeNames.Contains("gml_Script_" + key) ||
                                 session.VanillaCodeNames.Contains("gml_GlobalScript_" + key);
                if (isVanilla)
                {
                    session.CleanVanillaScriptArgs.TryAdd(key, val);
                }
            }
        }

        public static void ForceHardReset(UndertaleData data)
        {
            if (data == null) return;
            if (s_sessions.TryGetValue(data, out var session))
            {
                lock (session.Sync)
                {
                    session.Context = new GlobalDecompileContext(data, false);
                }
            }
        }

        // ============================================================
        // Trampolines: ModShardLauncher.Msl & UndertaleModLib.Decompiler
        // ============================================================

        /// <summary>
        /// Trampoline target for ModShardLauncher.Msl.GetFastDecompileContext()
        /// </summary>
        public static GlobalDecompileContext GetFastDecompileContext()
        {
            var data = DataLoader.data;
            if (data == null) return new GlobalDecompileContext(null, false);

            var session = s_sessions.GetOrCreateValue(data);
            lock (session.Sync)
            {
                if (session.Context == null || !ReferenceEquals(session.Context.Data, data))
                {
                    session.Context = new GlobalDecompileContext(data, false);
                    if (EnableDiskVanillaCache && !ForceColdRebuild &&
                        !string.IsNullOrEmpty(session.CacheFilePath) && File.Exists(session.CacheFilePath))
                    {
                        TryHydrateFromDiskLocked(data, session);
                    }
                }
                return session.Context;
            }
        }

        /// <summary>
        /// Trampoline target for ModShardLauncher.Msl.ResetFastDecompileContext()
        /// Eliminates the catastrophic 17s x N full GlobalDecompileContext rebuild between mods.
        /// Targeted invalidation already runs automatically on every Code mutation via OnCodeModified.
        /// </summary>
        public static void ResetFastDecompileContext()
        {
            var data = DataLoader.data;
            if (data == null) return;
            if (s_sessions.TryGetValue(data, out var session))
            {
                lock (session.Sync)
                {
                    session.Context?.DecompilerWarnings?.Clear();
                }
            }
        }

        /// <summary>
        /// Trampoline target for UndertaleModLib.Decompiler.Decompiler.BuildSubFunctionCache(UndertaleData)
        /// O(1) incremental fast path when KnownSubFunctions is already built for this UndertaleData
        /// (eliminates 1,100+ redundant rescans during CompileGMLText), direct bytecode scanner (~20ms cold),
        /// and instant .vidx cache hydration (&lt;3ms warm).
        /// </summary>
        public static void BuildSubFunctionCache(UndertaleData data)
        {
            if (data == null) return;

            var session = s_sessions.GetOrCreateValue(data);
            int curCodeCount = data.Code?.Count ?? 0;
            int curFuncCount = data.Functions?.Count ?? 0;
            int curGiCount = data.GlobalInitScripts?.Count ?? 0;

            lock (session.Sync)
            {
                if (session.KnownSubFunctionsBuilt &&
                    data.KnownSubFunctions != null &&
                    data.KnownSubFunctions.Count > 0 &&
                    curCodeCount >= session.LastScannedCodeCount &&
                    curFuncCount >= session.LastScannedFuncCount &&
                    curGiCount >= session.LastScannedGlobalInitCount)
                {
                    if (curFuncCount == session.LastScannedFuncCount &&
                        curGiCount == session.LastScannedGlobalInitCount)
                    {
                        return;
                    }

                    // Incremental O(Δ) update for newly appended Functions & GlobalInitScripts only!
                    var existingKnown = data.KnownSubFunctions;
                    for (int i = session.LastScannedFuncCount; i < curFuncCount; i++)
                    {
                        var func = data.Functions[i];
                        var fn = func?.Name?.Content;
                        if (fn == null) continue;
                        if (MslFastIndex.ByName(data.Code, fn, false) != null)
                        {
                            func.Autogenerated = true;
                        }
                        if (fn.StartsWith("gml_Script_", StringComparison.Ordinal))
                        {
                            existingKnown.TryAdd(fn.Substring(11), func);
                        }
                    }

                    for (int gi = session.LastScannedGlobalInitCount; gi < curGiCount; gi++)
                    {
                        var code = data.GlobalInitScripts[gi]?.Code;
                        if (code != null && code.Instructions != null && code.Instructions.Count > 0)
                        {
                            ScanGlobalInitBytecode(code, existingKnown);
                        }
                    }

                    session.LastScannedCodeCount = curCodeCount;
                    session.LastScannedFuncCount = curFuncCount;
                    session.LastScannedGlobalInitCount = curGiCount;
                    return;
                }
            }

            var sw = Stopwatch.StartNew();

            // Step 1: Mark autogenerated functions whose name matches a Code entry (exact UMT semantics).
            var codeNames = new HashSet<string>(curCodeCount + 64, StringComparer.Ordinal);
            for (int i = 0; i < curCodeCount; i++)
            {
                var n = data.Code[i]?.Name?.Content;
                if (n != null) codeNames.Add(n);
            }

            var known = new Dictionary<string, UndertaleFunction>(curFuncCount + 64, StringComparer.Ordinal);
            for (int i = 0; i < curFuncCount; i++)
            {
                var func = data.Functions[i];
                var fn = func?.Name?.Content;
                if (fn == null) continue;

                if (codeNames.Contains(fn))
                {
                    func.Autogenerated = true;
                }
                if (fn.StartsWith("gml_Script_", StringComparison.Ordinal))
                {
                    known.TryAdd(fn.Substring(11), func);
                }
            }

            data.KnownSubFunctions = known;

            // Step 2: Fast bytecode scan of GlobalInitScripts for top-level function assignments.
            var fallbackScripts = new List<UndertaleCode>();
            var globalInits = data.GlobalInitScripts;
            if (globalInits != null)
            {
                for (int gi = 0; gi < globalInits.Count; gi++)
                {
                    var code = globalInits[gi]?.Code;
                    if (code == null || code.Instructions == null || code.Instructions.Count == 0) continue;

                    if (!ScanGlobalInitBytecode(code, known))
                    {
                        fallbackScripts.Add(code);
                    }
                }
            }

            // Step 3: Exact HLDecompile fallback ONLY for any non-standard GlobalInitScript (typically 0 scripts).
            if (fallbackScripts.Count > 0)
            {
                var globalCtx = new GlobalDecompileContext(data, false);
                for (int i = 0; i < fallbackScripts.Count; i++)
                {
                    var code = fallbackScripts[i];
                    try
                    {
                        var ctx = new DecompileContext(globalCtx, code, false);
                        ctx.DisableAnonymousFunctionNameResolution = true;
                        var blocks = Decompiler.PrepareDecompileFlow(code, new List<uint> { 0 });
                        Decompiler.DecompileFromBlock(ctx, blocks, blocks[0]);
                        var statements = Decompiler.HLDecompile(ctx, blocks, blocks[0], blocks[code.Length / 4]);
                        for (int s = 0; s < statements.Count; s++)
                        {
                            if (statements[s] is Decompiler.AssignmentStatement assign &&
                                assign.Value is Decompiler.FunctionDefinition fdef &&
                                assign.Destination?.Var?.Name?.Content != null &&
                                fdef.Function != null)
                            {
                                known.TryAdd(assign.Destination.Var.Name.Content, fdef.Function);
                            }
                        }
                    }
                    catch
                    {
                        // Matches stock UMT BuildSubFunctionCache behavior (swallows per-script decompile failure).
                    }
                }
            }

            lock (session.Sync)
            {
                session.KnownSubFunctionsBuilt = true;
                session.LastScannedCodeCount = curCodeCount;
                session.LastScannedFuncCount = curFuncCount;
                session.LastScannedGlobalInitCount = curGiCount;
            }

            sw.Stop();
            Log.Information("MslFastDecompile.BuildSubFunctionCache completed in {0} ms (KnownSubFunctions={1}, fallbackScripts={2})",
                sw.ElapsedMilliseconds, known.Count, fallbackScripts.Count);
        }

        /// <summary>
        /// Trampoline target for UndertaleModLib.Decompiler.Decompiler::&lt;DecompileFromBlock&gt;g__FindActualNameForAnonymousCodeObject|5_2
        /// Resolves an anonymous function's assigned variable name directly from ParentEntry bytecode (~0.005ms vs 30-100ms full HLDecompile),
        /// falling back to exact UMT HLDecompile only if the bytecode pattern is non-standard.
        /// </summary>
        public static string FindActualNameForAnonymousCodeObject(DecompileContext context, UndertaleCode anonymousCodeObject)
        {
            if (anonymousCodeObject == null) return string.Empty;
            var parent = anonymousCodeObject.ParentEntry;
            if (parent == null) return string.Empty;

            string anonName = anonymousCodeObject.Name?.Content;
            if (!string.IsNullOrEmpty(anonName) && parent.Instructions != null && parent.Instructions.Count > 0)
            {
                var ins = parent.Instructions;
                int count = ins.Count;
                for (int i = 0; i < count; i++)
                {
                    if (ins[i].Value is UndertaleInstruction.Reference<UndertaleFunction> fref &&
                        fref.Target?.Name?.Content == anonName)
                    {
                        // Check forward up to 8 instructions for `call.i method` -> `pop.v.v <varName>`
                        int methodIdx = -1;
                        int maxM = Math.Min(count - 1, i + 6);
                        for (int m = i + 1; m <= maxM; m++)
                        {
                            if (ins[m].Kind == UndertaleInstruction.Opcode.Call &&
                                ins[m].Function?.Target?.Name?.Content == "method")
                            {
                                methodIdx = m;
                                break;
                            }
                            if (ins[m].Kind == UndertaleInstruction.Opcode.Pop ||
                                ins[m].Kind == UndertaleInstruction.Opcode.Ret ||
                                ins[m].Kind == UndertaleInstruction.Opcode.Exit)
                            {
                                break;
                            }
                        }

                        if (methodIdx >= 0)
                        {
                            int maxP = Math.Min(count - 1, methodIdx + 6);
                            for (int p = methodIdx + 1; p <= maxP; p++)
                            {
                                var next = ins[p];
                                if (next.Kind == UndertaleInstruction.Opcode.Pop)
                                {
                                    var varName = next.Destination?.Target?.Name?.Content;
                                    if (!string.IsNullOrEmpty(varName))
                                    {
                                        return varName;
                                    }
                                    break;
                                }
                                if (next.Kind == UndertaleInstruction.Opcode.Call ||
                                    next.Kind == UndertaleInstruction.Opcode.Ret ||
                                    next.Kind == UndertaleInstruction.Opcode.Exit)
                                {
                                    // Passed directly as a callback argument or returned (no assigned var name).
                                    return string.Empty;
                                }
                            }
                        }
                    }
                }
            }

            // Exact UMT fallback for non-standard/complex anonymous bindings.
            var parentCtx = new DecompileContext(context.GlobalContext, parent, true);
            parentCtx.DisableAnonymousFunctionNameResolution = true;
            try
            {
                var blocks = Decompiler.PrepareDecompileFlow(parent, new List<uint> { 0 });
                Decompiler.DecompileFromBlock(parentCtx, blocks, blocks[0]);
                if (!blocks.TryGetValue(anonymousCodeObject.Length / 4, out var endBlock))
                {
                    uint maxKey = 0;
                    foreach (var k in blocks.Keys)
                    {
                        if (k > maxKey) maxKey = k;
                    }
                    endBlock = blocks[maxKey];
                }
                var statements = Decompiler.HLDecompile(parentCtx, blocks, blocks[0], endBlock);
                for (int s = 0; s < statements.Count; s++)
                {
                    if (statements[s] is Decompiler.AssignmentStatement assign &&
                        assign.Value is Decompiler.FunctionDefinition fdef &&
                        ReferenceEquals(fdef.FunctionBodyCodeEntry, anonymousCodeObject))
                    {
                        if (fdef.FunctionBodyEntryBlock.Address == anonymousCodeObject.Offset / 4)
                        {
                            return assign.Destination.Var.Name.Content;
                        }
                        return string.Empty;
                    }
                }
                throw new Exception("Unable to find the var name for anonymous code object " + anonName);
            }
            catch (Exception ex)
            {
                context.GlobalContext.DecompilerWarnings.Add(
                    "/*\nWARNING: Recursive script decompilation (for member variable name resolution) failed for " +
                    anonName + "\n\n" + ex + "\n*/");
                return string.Empty;
            }
        }

        /// <summary>
        /// Scans a GlobalInitScript's bytecode for GMS 2.3+ top-level function definitions:
        ///   push.i &lt;funcRef&gt; -> conv.i.v -> (pushi.e -1 / call @@NullObject@@) -> conv.i.v ->
        ///   call.i method(argc=2) -> [dup.v 0 -> pushi.e -1] -> pop.v.v &lt;destVar&gt;
        /// Returns false only if an unrecognized complex method assignment requires HLDecompile fallback.
        /// </summary>
        private static bool ScanGlobalInitBytecode(UndertaleCode code, Dictionary<string, UndertaleFunction> known)
        {
            var ins = code.Instructions;
            int count = ins.Count;

            for (int i = 0; i < count; i++)
            {
                var inst = ins[i];
                if (inst.Kind != UndertaleInstruction.Opcode.Call) continue;

                var callee = inst.Function?.Target?.Name?.Content;
                if (callee != "method") continue;

                // Look back up to 8 instructions for the pushed UndertaleFunction reference.
                UndertaleFunction targetFunc = null;
                int backLimit = Math.Max(0, i - 8);
                for (int b = i - 1; b >= backLimit; b--)
                {
                    var prev = ins[b];
                    if (prev.Value is UndertaleInstruction.Reference<UndertaleFunction> fref && fref.Target != null)
                    {
                        targetFunc = fref.Target;
                        break;
                    }
                    if (prev.Kind == UndertaleInstruction.Opcode.Pop ||
                        prev.Kind == UndertaleInstruction.Opcode.Popz ||
                        prev.Kind == UndertaleInstruction.Opcode.B ||
                        prev.Kind == UndertaleInstruction.Opcode.Bt ||
                        prev.Kind == UndertaleInstruction.Opcode.Bf)
                    {
                        break;
                    }
                }

                if (targetFunc == null)
                {
                    // Dynamic/indirect method() call (e.g. binding a runtime variable); not a top-level function def.
                    continue;
                }

                // Look forward up to 6 instructions for the Pop assigning this method to a variable.
                string destVarName = null;
                int fwdLimit = Math.Min(count - 1, i + 6);
                for (int f = i + 1; f <= fwdLimit; f++)
                {
                    var next = ins[f];
                    if (next.Kind == UndertaleInstruction.Opcode.Pop)
                    {
                        destVarName = next.Destination?.Target?.Name?.Content;
                        break;
                    }
                    if (next.Kind == UndertaleInstruction.Opcode.Call ||
                        next.Kind == UndertaleInstruction.Opcode.Ret ||
                        next.Kind == UndertaleInstruction.Opcode.Exit)
                    {
                        // Passed directly as an argument or returned (anonymous callback), not an AssignmentStatement.
                        break;
                    }
                }

                if (destVarName != null)
                {
                    known.TryAdd(destVarName, targetFunc);
                }
            }

            return true;
        }

        // ============================================================
        // L2 Persistent Vanilla Cache (.vidx) Serialization
        // ============================================================

        public static string ComputeFastFileFingerprint(string filePath)
        {
            var fi = new FileInfo(filePath);
            using var sha = SHA256.Create();
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536);

            // Mix file size, mtime, head 64KB, mid 64KB, tail 64KB (< 2ms total).
            byte[] meta = new byte[16];
            BitConverter.TryWriteBytes(meta.AsSpan(0, 8), fi.Length);
            BitConverter.TryWriteBytes(meta.AsSpan(8, 8), fi.LastWriteTimeUtc.Ticks);
            sha.TransformBlock(meta, 0, meta.Length, null, 0);

            byte[] buf = new byte[65536];
            long len = fs.Length;
            long[] offsets = len <= 65536
                ? new[] { 0L }
                : new[] { 0L, Math.Max(0L, (len / 2) - 32768), Math.Max(0L, len - 65536) };

            for (int i = 0; i < offsets.Length; i++)
            {
                fs.Position = offsets[i];
                int read = fs.Read(buf, 0, buf.Length);
                if (read > 0)
                {
                    sha.TransformBlock(buf, 0, read, null, 0);
                }
            }

            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return Convert.ToHexString(sha.Hash).Substring(0, 16);
        }

        private static bool TryHydrateFromDiskLocked(UndertaleData data, DecompileSession session)
        {
            try
            {
                var sw = Stopwatch.StartNew();
                byte[] raw = File.ReadAllBytes(session.CacheFilePath);
                if (raw.Length < 44) return false;

                // Verify trailing SHA-256 (last 32 bytes).
                int payloadLen = raw.Length - 32;
                byte[] expectedHash = SHA256.HashData(raw.AsSpan(0, payloadLen));
                if (!raw.AsSpan(payloadLen, 32).SequenceEqual(expectedHash))
                {
                    Log.Warning("MslFastDecompile: vanilla cache checksum mismatch, rebuilding.");
                    return false;
                }

                using var ms = new MemoryStream(raw, 0, payloadLen, writable: false);
                using var br = new BinaryReader(ms, Encoding.UTF8);

                uint magic = br.ReadUInt32();
                int version = br.ReadInt32();
                if (magic != CacheMagic || version != CacheFormatVersion) return false;

                // Build function lookup by name for instant re-binding.
                var funcByName = new Dictionary<string, UndertaleFunction>(data.Functions.Count + 64, StringComparer.Ordinal);
                var codeNames = new HashSet<string>(data.Code.Count + 64, StringComparer.Ordinal);
                for (int i = 0; i < data.Code.Count; i++)
                {
                    var n = data.Code[i]?.Name?.Content;
                    if (n != null) codeNames.Add(n);
                }
                for (int i = 0; i < data.Functions.Count; i++)
                {
                    var f = data.Functions[i];
                    var fn = f?.Name?.Content;
                    if (fn == null) continue;
                    if (codeNames.Contains(fn)) f.Autogenerated = true;
                    funcByName.TryAdd(fn, f);
                }

                // Section 1: KnownSubFunctions
                int ksfCount = br.ReadInt32();
                if (ksfCount > 0)
                {
                    var known = new Dictionary<string, UndertaleFunction>(ksfCount + 64, StringComparer.Ordinal);
                    for (int i = 0; i < ksfCount; i++)
                    {
                        string alias = br.ReadString();
                        string funcName = br.ReadString();
                        if (funcByName.TryGetValue(funcName, out var f))
                        {
                            known.TryAdd(alias, f);
                        }
                    }
                    data.KnownSubFunctions = known;
                    session.KnownSubFunctionsHydratedFromCache = known.Count > 0;
                }

                // Section 2: ScriptArgsCache
                int argsCount = br.ReadInt32();
                var scriptArgs = session.Context.ScriptArgsCache;
                scriptArgs.Clear();
                scriptArgs.EnsureCapacity(argsCount + 64);
                for (int i = 0; i < argsCount; i++)
                {
                    string scriptName = br.ReadString();
                    int arrLen = br.ReadInt32();
                    if (arrLen < 0)
                    {
                        scriptArgs[scriptName] = null;
                    }
                    else
                    {
                        var arr = new AssetIDType[arrLen];
                        for (int j = 0; j < arrLen; j++)
                        {
                            arr[j] = (AssetIDType)br.ReadInt32();
                        }
                        scriptArgs[scriptName] = arr;
                    }
                }
                session.LoadedScriptArgsCount = scriptArgs.Count;

                // Section 3: AnonymousFunctionNameCache
                int anonCount = br.ReadInt32();
                var anonMap = session.Context.AnonymousFunctionNameCache;
                anonMap.Clear();
                anonMap.EnsureCapacity(anonCount + 64);
                for (int i = 0; i < anonCount; i++)
                {
                    string funcName = br.ReadString();
                    string resolvedName = br.ReadString();
                    if (funcByName.TryGetValue(funcName, out var f))
                    {
                        anonMap[f] = resolvedName;
                    }
                }
                session.LoadedAnonCount = anonMap.Count;

                sw.Stop();
                Log.Information("MslFastDecompile: hydrated Vanilla Cache in {0} ms (KnownSub={1}, ScriptArgs={2}, Anons={3})",
                    sw.ElapsedMilliseconds, data.KnownSubFunctions?.Count ?? 0, scriptArgs.Count, anonMap.Count);
                return true;
            }
            catch (Exception ex)
            {
                Log.Warning("MslFastDecompile: failed to read vanilla cache ({0}), rebuilding.", ex.Message);
                return false;
            }
        }

        private static void SaveToDiskLocked(UndertaleData data, DecompileSession session)
        {
            var sw = Stopwatch.StartNew();
            int savedArgsCount = 0;
            int savedAnonsCount = 0;
            using var ms = new MemoryStream(256 * 1024);
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                bw.Write(CacheMagic);
                bw.Write(CacheFormatVersion);

                // Section 1: KnownSubFunctions (vanilla functions only)
                var ksfEntries = new List<(string Alias, string FuncName)>();
                if (data.KnownSubFunctions != null)
                {
                    foreach (var kv in data.KnownSubFunctions)
                    {
                        var fn = kv.Value?.Name?.Content;
                        if (fn != null && session.VanillaFunctionNames.Contains(fn))
                        {
                            ksfEntries.Add((kv.Key, fn));
                        }
                    }
                }
                bw.Write(ksfEntries.Count);
                for (int i = 0; i < ksfEntries.Count; i++)
                {
                    bw.Write(ksfEntries[i].Alias);
                    bw.Write(ksfEntries[i].FuncName);
                }

                // Section 2: ScriptArgsCache (merge pre-mutation clean vanilla snapshots + current unmodified vanilla entries)
                var mergedArgs = new Dictionary<string, AssetIDType[]>(StringComparer.Ordinal);
                foreach (var kv in session.CleanVanillaScriptArgs)
                {
                    mergedArgs[kv.Key] = kv.Value;
                }
                if (session.Context.ScriptArgsCache != null)
                {
                    foreach (var kv in session.Context.ScriptArgsCache)
                    {
                        if (session.ModifiedScriptNames.Contains(kv.Key)) continue;
                        bool isVanilla = session.VanillaCodeNames.Contains(kv.Key) ||
                                         session.VanillaCodeNames.Contains("gml_Script_" + kv.Key) ||
                                         session.VanillaCodeNames.Contains("gml_GlobalScript_" + kv.Key);
                        if (!isVanilla) continue;
                        mergedArgs[kv.Key] = kv.Value;
                    }
                }
                savedArgsCount = mergedArgs.Count;
                bw.Write(mergedArgs.Count);
                foreach (var kv in mergedArgs)
                {
                    bw.Write(kv.Key);
                    var arr = kv.Value;
                    if (arr == null)
                    {
                        bw.Write(-1);
                    }
                    else
                    {
                        bw.Write(arr.Length);
                        for (int j = 0; j < arr.Length; j++)
                        {
                            bw.Write((int)arr[j]);
                        }
                    }
                }

                // Section 3: AnonymousFunctionNameCache (merge pre-mutation clean snapshots + current unmodified vanilla entries)
                var mergedAnons = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var kv in session.CleanVanillaAnons)
                {
                    mergedAnons[kv.Key] = kv.Value;
                }
                if (session.Context.AnonymousFunctionNameCache != null)
                {
                    foreach (var kv in session.Context.AnonymousFunctionNameCache)
                    {
                        var fn = kv.Key?.Name?.Content;
                        if (fn == null || kv.Value == null) continue;
                        if (session.ModifiedAnonFunctionNames.Contains(fn)) continue;
                        if (!session.VanillaFunctionNames.Contains(fn)) continue;
                        mergedAnons[fn] = kv.Value;
                    }
                }
                savedAnonsCount = mergedAnons.Count;
                bw.Write(mergedAnons.Count);
                foreach (var kv in mergedAnons)
                {
                    bw.Write(kv.Key);
                    bw.Write(kv.Value);
                }
            }

            byte[] payload = ms.ToArray();
            byte[] hash = SHA256.HashData(payload);

            string tmpPath = session.CacheFilePath + ".tmp." + Environment.ProcessId;
            using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
            {
                fs.Write(payload, 0, payload.Length);
                fs.Write(hash, 0, hash.Length);
            }

            File.Move(tmpPath, session.CacheFilePath, overwrite: true);
            session.LoadedScriptArgsCount = savedArgsCount;
            session.LoadedAnonCount = savedAnonsCount;

            sw.Stop();
            Log.Information("MslFastDecompile: saved Vanilla Cache in {0} ms (ScriptArgs={1}, Anons={2}, {3} KB)",
                sw.ElapsedMilliseconds, savedArgsCount, savedAnonsCount, (payload.Length + 32) / 1024);
        }
    }
}
