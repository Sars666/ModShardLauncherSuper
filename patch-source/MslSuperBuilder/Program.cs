using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace MslSuperBuilder
{
    /// <summary>
    /// Clean, deterministic Mono.Cecil trampoline injector for MSL-Super (.NET 10).
    /// Wires all stability, compatibility, and L1/L2/L3 performance hooks via strongly-typed
    /// 3-instruction IL trampolines directly targeting MslWorkbench.dll (zero Assembly.Load(byte[])).
    /// </summary>
    internal static class Program
    {
        private sealed record TrampolineSpec(
            string TargetAssembly,      // "MSL" or "UTMT"
            string TargetType,
            string TargetMethod,
            string[] TargetParamTypes,  // Exact target parameter FullNames (excluding 'this')
            string HookType,
            string HookMethod,
            bool Required);

        private sealed record PrefixSuffixSpec(
            string TargetAssembly,
            string TargetType,
            string TargetMethod,
            string[] TargetParamTypes,
            string PrefixHookType,
            string PrefixHookMethod,    // bool Prefix(T this, TArg0 arg0) -> true = early return
            string SuffixHookType,
            string SuffixHookMethod,    // void Suffix(T this, TArg0 arg0)
            bool Required);

        private sealed record OverloadSpec(
            string TargetAssembly,
            string TargetType,
            string NewMethodName,
            string HookType,
            string HookMethod,
            string[] HookParamTypes,
            bool Required);

        private static readonly TrampolineSpec[] Trampolines =
        {
            // === 1. Stability & Infrastructure (stability-auditor) ===
            new("MSL", "ModShardLauncher.UserSettings", "LoadSettings", Array.Empty<string>(),
                "MslWorkbench.SafeSettings", "LoadSettings", Required: true),
            new("MSL", "ModShardLauncher.UserSettings", "SaveSettings", Array.Empty<string>(),
                "MslWorkbench.SafeSettings", "SaveSettings", Required: true),
            new("MSL", "ModShardLauncher.HmslInstallationPaths", "get_InstallRoot", Array.Empty<string>(),
                "MslWorkbench.WorkbenchConfig", "GetLauncherDirectory", Required: false),
            new("MSL", "ModShardLauncher.UserSettings", "CheckLog", new[] { "System.Boolean" },
                "MslWorkbench.SafeSettings", "UpdateConsoleLogLevel", Required: true),

            // === 2. Compatibility & Fast Texture Loader (compat-auditor, #22) ===
            new("MSL", "ModShardLauncher.Msl", "AddCode",
                new[] { "System.String", "System.String" },
                "MslWorkbench.MslCompatEngine", "AddCode", Required: true),
            new("MSL", "ModShardLauncher.Msl", "AddFunction",
                new[] { "System.String", "System.String" },
                "MslWorkbench.MslCompatEngine", "AddFunction", Required: true),
            new("MSL", "ModShardLauncher.FileReader", "Read",
                new[] { "System.String" },
                "MslWorkbench.MslCompatEngine", "ReadModFile", Required: true),
            new("MSL", "ModShardLauncher.ModFile", "GetFile",
                new[] { "System.String" },
                "MslWorkbench.MslCompatEngine", "GetFile", Required: true),
            new("MSL", "ModShardLauncher.TextureLoader", "LoadTextures",
                new[] { "ModShardLauncher.ModFile" },
                "MslWorkbench.MslFastTextureLoader", "LoadTextures", Required: true),

            // === 3. UndertaleModLib L1/L2/L3 Performance Engine (perf-engine, #25) ===
            new("UTMT", "UndertaleModLib.UndertaleDataExtensionMethods", "ByName",
                new[] { "System.Collections.Generic.IList`1<T>", "System.String", "System.Boolean" },
                "MslWorkbench.MslFastIndex", "ByName", Required: true),
            new("UTMT", "UndertaleModLib.UndertaleDataExtensionMethods", "For",
                new[] { "System.Collections.Generic.IList`1<UndertaleModLib.Models.UndertaleCodeLocals>", "UndertaleModLib.Models.UndertaleCode" },
                "MslWorkbench.MslFastIndex", "CodeLocalsFor", Required: true),
            new("UTMT", "UndertaleModLib.UndertaleDataExtensionMethods", "MakeString",
                new[] { "System.Collections.Generic.IList`1<UndertaleModLib.Models.UndertaleString>", "System.String", "System.Boolean" },
                "MslWorkbench.MslFastIndex", "MakeString", Required: true),
            new("UTMT", "UndertaleModLib.UndertaleDataExtensionMethods", "MakeString",
                new[] { "System.Collections.Generic.IList`1<UndertaleModLib.Models.UndertaleString>", "System.String", "System.Int32&" },
                "MslWorkbench.MslFastIndex", "MakeString", Required: true),
            new("UTMT", "UndertaleModLib.UndertaleDataExtensionMethods", "EnsureDefined",
                new[] { "System.Collections.Generic.IList`1<UndertaleModLib.Models.UndertaleFunction>", "System.String", "System.Collections.Generic.IList`1<UndertaleModLib.Models.UndertaleString>", "System.Boolean" },
                "MslWorkbench.MslFastIndex", "EnsureDefinedFunction", Required: true),
            new("UTMT", "UndertaleModLib.UndertaleDataExtensionMethods", "EnsureDefined",
                new[] { "System.Collections.Generic.IList`1<UndertaleModLib.Models.UndertaleVariable>", "System.String", "UndertaleModLib.Models.UndertaleInstruction/InstanceType", "System.Boolean", "System.Collections.Generic.IList`1<UndertaleModLib.Models.UndertaleString>", "UndertaleModLib.UndertaleData", "System.Boolean" },
                "MslWorkbench.MslFastIndex", "EnsureDefinedVariable", Required: true),
            new("UTMT", "UndertaleModLib.Models.UndertaleCode", "Append",
                new[] { "System.Collections.Generic.IList`1<UndertaleModLib.Models.UndertaleInstruction>" },
                "MslWorkbench.MslFastIndex", "CodeAppend", Required: true),
            new("UTMT", "UndertaleModLib.Models.UndertaleCode", "Replace",
                new[] { "System.Collections.Generic.IList`1<UndertaleModLib.Models.UndertaleInstruction>" },
                "MslWorkbench.MslFastIndex", "CodeReplace", Required: true),
            new("UTMT", "UndertaleModLib.Decompiler.Decompiler", "BuildSubFunctionCache",
                new[] { "UndertaleModLib.UndertaleData" },
                "MslWorkbench.MslFastDecompile", "BuildSubFunctionCache", Required: true),
            new("UTMT", "UndertaleModLib.Decompiler.Decompiler", "<DecompileFromBlock>g__FindActualNameForAnonymousCodeObject|5_2",
                new[] { "UndertaleModLib.Decompiler.DecompileContext", "UndertaleModLib.Models.UndertaleCode" },
                "MslWorkbench.MslFastDecompile", "FindActualNameForAnonymousCodeObject", Required: true),
            new("UTMT", "UndertaleModLib.Decompiler.Assembler", "ParseVariableReference",
                new[] { "System.String", "System.Collections.Generic.IList`1<UndertaleModLib.Models.UndertaleVariable>", "System.Collections.Generic.Dictionary`2<System.String,UndertaleModLib.Models.UndertaleVariable>", "UndertaleModLib.Models.UndertaleInstruction/InstanceType&", "UndertaleModLib.Models.UndertaleInstruction", "UndertaleModLib.UndertaleData" },
                "MslWorkbench.MslFastIndex", "AssemblerParseVariableReference", Required: true),
            new("UTMT", "UndertaleModLib.Decompiler.Disassembler", "AppendLocalVarDefinitionsToStringBuilder",
                new[] { "System.Text.StringBuilder", "UndertaleModLib.Models.UndertaleCode", "System.Collections.Generic.IList`1<UndertaleModLib.Models.UndertaleVariable>", "UndertaleModLib.Models.UndertaleCodeLocals" },
                "MslWorkbench.MslFastIndex", "DisassemblerAppendLocalVarDefinitions", Required: true),
            new("UTMT", "UndertaleModLib.UndertaleWriter", "Flush",
                new[] { "UndertaleModLib.UndertaleData" },
                "MslWorkbench.MslFastIO", "FastFlush", Required: true),
            new("UTMT", "UndertaleModLib.Models.UndertaleInstruction/Reference`1", "SerializeReferenceChain",
                new[] { "UndertaleModLib.UndertaleWriter", "System.Collections.Generic.IList`1<UndertaleModLib.Models.UndertaleCode>", "System.Collections.Generic.IList`1<T>" },
                "MslWorkbench.MslFastIO", "FastSerializeReferenceChain", Required: true),

            // === 4. ModShardLauncher L1/L2/L3 Performance Engine (perf-engine, #25) ===
            new("MSL", "ModShardLauncher.Msl", "GetUMTCodeFromFile",
                new[] { "System.String" },
                "MslWorkbench.MslFastIndex", "MslGetUMTCodeFromFile", Required: true),
            new("MSL", "ModShardLauncher.Msl", "GetSprite",
                new[] { "System.String" },
                "MslWorkbench.MslFastIndex", "MslGetSprite", Required: true),
            new("MSL", "ModShardLauncher.Msl", "GetObject",
                new[] { "System.String" },
                "MslWorkbench.MslFastIndex", "MslGetObject", Required: true),
            new("MSL", "ModShardLauncher.Msl", "GetRoom",
                new[] { "System.String" },
                "MslWorkbench.MslFastIndex", "MslGetRoom", Required: true),
            new("MSL", "ModShardLauncher.Msl", "GetVariable",
                new[] { "System.String" },
                "MslWorkbench.MslFastIndex", "MslGetVariable", Required: true),
            new("MSL", "ModShardLauncher.Msl", "CheckInstructionsVariables",
                new[] { "UndertaleModLib.Models.UndertaleCode", "System.String" },
                "MslWorkbench.MslFastIndex", "MslCheckInstructionsVariables", Required: true),
            new("MSL", "ModShardLauncher.AssemblyWrapper", "CreateLocalVarAssemblyAsString",
                new[] { "UndertaleModLib.Models.UndertaleCode" },
                "MslWorkbench.MslFastIndex", "AssemblyWrapperCreateLocalVarAssemblyAsString", Required: true),
            new("MSL", "ModShardLauncher.AssemblyWrapper", "GetStringOrCreate",
                new[] { "System.String" },
                "MslWorkbench.MslFastIndex", "AssemblyWrapperGetStringOrCreate", Required: true),
            new("MSL", "ModShardLauncher.AssemblyWrapper", "GetRefVariableOrCreate",
                new[] { "System.String", "UndertaleModLib.Models.UndertaleInstruction/InstanceType" },
                "MslWorkbench.MslFastIndex", "AssemblyWrapperGetRefVariableOrCreate", Required: true),
            new("MSL", "ModShardLauncher.ModLoader", "GetTable",
                new[] { "System.String" },
                "MslWorkbench.MslFastTableEngine", "GetTable", Required: true),
            new("MSL", "ModShardLauncher.ModLoader", "SetTable",
                new[] { "System.Collections.Generic.List`1<System.String>", "System.String" },
                "MslWorkbench.MslFastTableEngine", "SetTable", Required: true),
        };

        private static readonly (string Method, string[] Params, string HookType, string HookMethod)[] OptionalTrampolinesOrAdd =
        {
            ("ClearLastGml", Array.Empty<string>(), "MslWorkbench.MslFastIndex", "MslClearLastGml"),
            ("DecompileLastGml", new[] { "UndertaleModLib.Models.UndertaleCode", "UndertaleModLib.Decompiler.GlobalDecompileContext", "System.Action`1<System.String>" }, "MslWorkbench.MslFastIndex", "MslDecompileLastGml"),
            ("GetFastDecompileContext", Array.Empty<string>(), "MslWorkbench.MslFastDecompile", "GetFastDecompileContext"),
            ("ResetFastDecompileContext", Array.Empty<string>(), "MslWorkbench.MslFastDecompile", "ResetFastDecompileContext"),
        };

        private static readonly PrefixSuffixSpec[] PrefixSuffixHooks =
        {
            new("UTMT", "UndertaleModLib.Models.UndertaleRoom", "Serialize",
                new[] { "UndertaleModLib.UndertaleWriter" },
                "MslWorkbench.MslFastIO", "TryFastSerializeRoom",
                "MslWorkbench.MslFastIO", "OnAfterRoomSerialized",
                Required: true),
        };

        private static readonly OverloadSpec[] AddedOverloads =
        {
            new("MSL", "ModShardLauncher.Msl", "AddFunction",
                "MslWorkbench.MslCompatEngine", "AddFunction",
                new[] { "System.String", "System.String", "System.Boolean" },
                Required: true),
            new("MSL", "ModShardLauncher.Msl", "AddFunctionFromFile",
                "MslWorkbench.MslCompatEngine", "AddFunctionFromFile",
                new[] { "ModShardLauncher.ModFile", "System.String", "System.String" },
                Required: true),
            new("MSL", "ModShardLauncher.Msl", "AddSoundFromBytes",
                "MslWorkbench.MslCompatEngine", "AddSoundFromBytes",
                new[] { "System.String", "System.String", "System.Byte[]", "System.Single", "System.Single", "System.Boolean", "System.String" },
                Required: true),
            new("MSL", "ModShardLauncher.Msl", "AddSoundFromFile",
                "MslWorkbench.MslCompatEngine", "AddSoundFromFile",
                new[] { "System.String", "System.String", "System.Single", "System.Single", "System.Boolean", "System.String" },
                Required: true),
            new("MSL", "ModShardLauncher.Msl", "GetSound",
                "MslWorkbench.MslCompatEngine", "GetSound",
                new[] { "System.String" },
                Required: true),
        };

        public static int Main(string[] args)
        {
            string baseLibsDir = null;
            string workbenchDll = null;
            string outDir = null;
            string msleDll = null;

            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--base-libs" && i + 1 < args.Length) baseLibsDir = args[++i];
                else if (args[i] == "--workbench-dll" && i + 1 < args.Length) workbenchDll = args[++i];
                else if (args[i] == "--out-dir" && i + 1 < args.Length) outDir = args[++i];
                else if (args[i] == "--msle-dll" && i + 1 < args.Length) msleDll = args[++i];
            }

            if (string.IsNullOrEmpty(baseLibsDir) || string.IsNullOrEmpty(workbenchDll) || string.IsNullOrEmpty(outDir))
            {
                Console.Error.WriteLine("Usage: MslSuperBuilder --base-libs <dir> --workbench-dll <path> --out-dir <dir> [--msle-dll <path>]");
                return 2;
            }

            if (string.IsNullOrEmpty(msleDll))
            {
                string defaultMsle = Path.Combine(baseLibsDir, "ModShardLauncher.Enhanced.dll");
                if (File.Exists(defaultMsle)) msleDll = defaultMsle;
            }

            Directory.CreateDirectory(outDir);

            using var resolver = new DefaultAssemblyResolver();
            resolver.AddSearchDirectory(baseLibsDir);
            resolver.AddSearchDirectory(Path.GetDirectoryName(Path.GetFullPath(workbenchDll)));
            var dotnetSharedRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "shared");
            foreach (var fx in new[] { "Microsoft.NETCore.App", "Microsoft.WindowsDesktop.App" })
            {
                var fxDir = Path.Combine(dotnetSharedRoot, fx);
                if (Directory.Exists(fxDir))
                {
                    var latest = Directory.GetDirectories(fxDir).OrderByDescending(d => d).FirstOrDefault();
                    if (latest != null) resolver.AddSearchDirectory(latest);
                }
            }

            var rp = new ReaderParameters { AssemblyResolver = resolver, ReadWrite = false };

            using var wbAsm = AssemblyDefinition.ReadAssembly(workbenchDll, rp);
            using var mslAsm = AssemblyDefinition.ReadAssembly(Path.Combine(baseLibsDir, "ModShardLauncher.dll"), rp);
            using var utmtAsm = AssemblyDefinition.ReadAssembly(Path.Combine(baseLibsDir, "UndertaleModLib.dll"), rp);

            // 1. Strip legacy embedded MslWorkbench.dll / MslLogWindow.dll resources from ModShardLauncher.dll
            //    so ONLY ONE regular MslWorkbench.dll assembly ever exists in the process!
            var oldResources = mslAsm.MainModule.Resources
                .Where(r => r.Name == "MslWorkbench.dll" || r.Name == "MslLogWindow.dll")
                .ToList();
            foreach (var res in oldResources)
            {
                mslAsm.MainModule.Resources.Remove(res);
                Console.WriteLine($"[Builder] Removed legacy embedded resource: {res.Name}");
            }

            var fileReaderType = mslAsm.MainModule.GetType("ModShardLauncher.FileReader");
            if (fileReaderType != null)
            {
                var legacyField = fileReaderType.Fields.FirstOrDefault(f => f.Name == "_mslECompatMethod");
                if (legacyField != null) fileReaderType.Fields.Remove(legacyField);
                var legacyMethod = fileReaderType.Methods.FirstOrDefault(m => m.Name == "InvokeMslECompat");
                if (legacyMethod != null) fileReaderType.Methods.Remove(legacyMethod);
            }

            int installed = 0;

            // 1.5 Transplant MSL-E types/methods into H-MSL before trampolines
            if (!string.IsNullOrEmpty(msleDll) && File.Exists(msleDll))
            {
                Console.WriteLine($"[Builder] Transplanting MSL-E APIs from {Path.GetFileName(msleDll)}...");
                using var msleAsm = AssemblyDefinition.ReadAssembly(msleDll, rp);
                MslECloner.Transplant(mslAsm.MainModule, msleAsm.MainModule, wbAsm.MainModule);
            }

            // 2. Apply method replacement trampolines
            foreach (var spec in Trampolines)
            {
                var targetAsm = spec.TargetAssembly == "MSL" ? mslAsm : utmtAsm;
                var targetType = FindType(targetAsm.MainModule, spec.TargetType);
                if (targetType == null)
                {
                    if (!spec.Required)
                    {
                        Console.WriteLine($"[Builder] Optional   : {spec.TargetType}::{spec.TargetMethod} skipped (type absent in base DLL).");
                        continue;
                    }
                    throw new InvalidOperationException($"Target type not found in {spec.TargetAssembly}: {spec.TargetType}");
                }

                var tm = FindMethodByParams(targetType, spec.TargetMethod, spec.TargetParamTypes);
                if (tm == null)
                {
                    if (!spec.Required)
                    {
                        Console.WriteLine($"[Builder] Optional   : {spec.TargetType}::{spec.TargetMethod} skipped (method absent in base DLL).");
                        continue;
                    }
                    throw new InvalidOperationException($"Target method not found: {spec.TargetType}::{spec.TargetMethod}({string.Join(", ", spec.TargetParamTypes)})");
                }

                // Build expected hook parameter list (prepend declaring type if target is instance method)
                var hookParamTypes = new List<string>();
                if (!tm.IsStatic) hookParamTypes.Add(null); // wildcard match for 'this' (allows base class like Window for Main)
                hookParamTypes.AddRange(spec.TargetParamTypes);

                var hookType = FindType(wbAsm.MainModule, spec.HookType)
                    ?? throw new InvalidOperationException($"Hook type not found: {spec.HookType}");
                var hookMethod = FindHookMethod(hookType, spec.HookMethod, hookParamTypes);
                if (hookMethod == null)
                {
                    throw new InvalidOperationException($"Hook method not found: {spec.HookType}::{spec.HookMethod} (expected {hookParamTypes.Count} params)");
                }

                ReplaceWithTrampoline(targetAsm.MainModule, tm, hookMethod);
                Console.WriteLine($"[Builder] Trampoline #{++installed,2}: {tm.DeclaringType.Name}::{tm.Name} -> {hookMethod.DeclaringType.Name}::{hookMethod.Name}");
            }

            // 3. Apply Prefix + Suffix hooks (UndertaleRoom.Serialize)
            foreach (var spec in PrefixSuffixHooks)
            {
                var targetAsm = spec.TargetAssembly == "MSL" ? mslAsm : utmtAsm;
                var targetType = FindType(targetAsm.MainModule, spec.TargetType)
                    ?? throw new InvalidOperationException($"Target type not found: {spec.TargetType}");
                var tm = FindMethodByParams(targetType, spec.TargetMethod, spec.TargetParamTypes)
                    ?? throw new InvalidOperationException($"Target method not found: {spec.TargetType}::{spec.TargetMethod}");

                var prefixType = FindType(wbAsm.MainModule, spec.PrefixHookType);
                var suffixType = FindType(wbAsm.MainModule, spec.SuffixHookType);
                var prefixHook = prefixType?.Methods.FirstOrDefault(m => m.Name == spec.PrefixHookMethod && m.IsStatic)
                    ?? throw new InvalidOperationException($"Prefix hook not found: {spec.PrefixHookType}::{spec.PrefixHookMethod}");
                var suffixHook = suffixType?.Methods.FirstOrDefault(m => m.Name == spec.SuffixHookMethod && m.IsStatic)
                    ?? throw new InvalidOperationException($"Suffix hook not found: {spec.SuffixHookType}::{spec.SuffixHookMethod}");

                InjectPrefixAndSuffix(targetAsm.MainModule, tm, prefixHook, suffixHook);
                Console.WriteLine($"[Builder] Pre+Suf    #{++installed,2}: {tm.DeclaringType.Name}::{tm.Name} -> {prefixHook.Name} / {suffixHook.Name}");
            }

            // 3.5 Adaptive H-MSL / Vanilla hooks (Main attach, DataLoader I/O, Gml cache helpers, ModFile H-MSL streamless reads)
            HookMainWorkbenchAttach(mslAsm.MainModule, wbAsm.MainModule, ref installed);
            HookDesktopLogPath(mslAsm.MainModule, wbAsm.MainModule, ref installed);
            HookDataLoaderIO(mslAsm.MainModule, wbAsm.MainModule, ref installed);
            HookMslCacheMethods(mslAsm.MainModule, wbAsm.MainModule, ref installed);
            HookModFileHmslMethods(mslAsm.MainModule, wbAsm.MainModule, ref installed);
            RelaxHmslLocalizationFieldCountCheck(mslAsm.MainModule, ref installed);

            // 4. Add forwarding overloads (MSL-E 3-arg AddFunction, AddFunctionFromFile)
            foreach (var spec in AddedOverloads)
            {
                var targetAsm = spec.TargetAssembly == "MSL" ? mslAsm : utmtAsm;
                var targetType = FindType(targetAsm.MainModule, spec.TargetType)
                    ?? throw new InvalidOperationException($"Target type not found: {spec.TargetType}");
                var hookType = FindType(wbAsm.MainModule, spec.HookType)
                    ?? throw new InvalidOperationException($"Hook type not found: {spec.HookType}");
                var hookMethod = FindMethodByParams(hookType, spec.HookMethod, spec.HookParamTypes)
                    ?? throw new InvalidOperationException($"Overload hook not found: {spec.HookType}::{spec.HookMethod}");

                if (AddStaticForwardingMethod(targetAsm.MainModule, targetType, spec.NewMethodName, hookMethod))
                {
                    Console.WriteLine($"[Builder] Added API  #{++installed,2}: {targetType.Name}::{spec.NewMethodName}({hookMethod.Parameters.Count} args) -> {hookMethod.DeclaringType.Name}::{hookMethod.Name}");
                }
            }

            // 5. Write patched assemblies (strip ReadyToRun native flag so Cecil writes clean pure IL for .NET 10 JIT/PGO)
            mslAsm.MainModule.Attributes |= ModuleAttributes.ILOnly;
            utmtAsm.MainModule.Attributes |= ModuleAttributes.ILOnly;
            string outMsl = Path.Combine(outDir, "ModShardLauncher.dll");
            string outUtmt = Path.Combine(outDir, "UndertaleModLib.dll");
            mslAsm.Write(outMsl);
            utmtAsm.Write(outUtmt);

            Console.WriteLine($"[Builder] SUCCESS! Installed {installed} hooks cleanly. Output: {outDir}");
            return 0;
        }

        private static void HookDesktopLogPath(ModuleDefinition mslMod, ModuleDefinition wbMod, ref int installed)
        {
            var mainType = FindType(mslMod, "ModShardLauncher.Main");
            var ctor = FindMethodByParams(mainType, ".ctor", Array.Empty<string>());
            var instructions = ctor.Body.Instructions;
            var format = instructions.FirstOrDefault(i => i.OpCode == OpCodes.Ldstr &&
                Equals(i.Operand, "logs/log_{0}.txt"));
            var logStoreType = FindType(wbMod, "MslWorkbench.LogStore");
            var hook = FindHookMethod(logStoreType, "CreateSessionLogPath", []);
            if (format == null || hook == null)
            {
                throw new InvalidOperationException("Cannot install the desktop session log path.");
            }

            int pathStart = instructions.IndexOf(format);
            var setPath = instructions.FirstOrDefault(i => i.OpCode == OpCodes.Call &&
                i.Operand is MethodReference method && method.Name == "set_CurrentLogPath");
            if (setPath != null)
            {
                int pathEnd = instructions.IndexOf(setPath);
                if (pathEnd <= pathStart)
                {
                    throw new InvalidOperationException("Cannot install the desktop session log path.");
                }

                // Replace the legacy minute-based path expression, keeping Main's logger and path setter.
                format.OpCode = OpCodes.Call;
                format.Operand = mslMod.ImportReference(hook);
                for (int i = pathStart + 1; i < pathEnd; i++)
                {
                    instructions[i].OpCode = OpCodes.Nop;
                    instructions[i].Operand = null;
                }
                Console.WriteLine($"[Builder] CtorInject #{++installed,2}: Main..ctor -> LogStore::CreateSessionLogPath (H-MSL)");
                return;
            }

            // Vanilla 35fec305 passes String.Format("logs/log_{0}.txt", DateTime.Now.ToString("yyyyMMdd_HHmm")) directly to File(...).
            int formatCallIdx = -1;
            for (int i = pathStart + 1; i < Math.Min(instructions.Count, pathStart + 12); i++)
            {
                if (instructions[i].OpCode == OpCodes.Call &&
                    instructions[i].Operand is MethodReference mr &&
                    mr.DeclaringType.FullName == "System.String" &&
                    mr.Name == "Format")
                {
                    formatCallIdx = i;
                    break;
                }
            }
            if (formatCallIdx <= pathStart)
            {
                throw new InvalidOperationException("Cannot locate Vanilla String.Format log path in Main..ctor.");
            }

            format.OpCode = OpCodes.Call;
            format.Operand = mslMod.ImportReference(hook);
            for (int i = pathStart + 1; i <= formatCallIdx; i++)
            {
                instructions[i].OpCode = OpCodes.Nop;
                instructions[i].Operand = null;
            }
            Console.WriteLine($"[Builder] CtorInject #{++installed,2}: Main..ctor -> LogStore::CreateSessionLogPath (Vanilla)");
        }

        private static void HookMainWorkbenchAttach(ModuleDefinition mslMod, ModuleDefinition wbMod, ref int installed)
        {
            var mainType = FindType(mslMod, "ModShardLauncher.Main")
                ?? throw new InvalidOperationException("Target type not found: ModShardLauncher.Main");
            var wbType = FindType(wbMod, "MslWorkbench.WorkbenchApp")
                ?? throw new InvalidOperationException("Hook type not found: MslWorkbench.WorkbenchApp");
            var attachHook = wbType.Methods.FirstOrDefault(m => m.Name == "Attach" && m.IsStatic && m.Parameters.Count == 1)
                ?? throw new InvalidOperationException("Hook method not found: WorkbenchApp::Attach");

            var attachLogViewer = FindMethodByParams(mainType, "AttachLogViewer", Array.Empty<string>());
            if (attachLogViewer != null)
            {
                ReplaceWithTrampoline(mslMod, attachLogViewer, attachHook);
                Console.WriteLine($"[Builder] Trampoline #{++installed,2}: Main::AttachLogViewer -> WorkbenchApp::Attach");
                return;
            }

            var ctor = mainType.Methods.FirstOrDefault(m => m.IsConstructor && !m.IsStatic && m.HasBody)
                ?? throw new InvalidOperationException("Main..ctor not found for WorkbenchApp.Attach injection.");
            ExpandShortBranches(ctor.Body);
            var hookRef = mslMod.ImportReference(attachHook);
            var rets = ctor.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToList();
            var il = ctor.Body.GetILProcessor();
            foreach (var ret in rets)
            {
                il.InsertBefore(ret, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(ret, il.Create(OpCodes.Call, hookRef));
            }
            Console.WriteLine($"[Builder] CtorInject #{++installed,2}: Main..ctor -> WorkbenchApp::Attach");
        }

        private static void HookDataLoaderIO(ModuleDefinition mslMod, ModuleDefinition wbMod, ref int installed)
        {
            var dlType = FindType(mslMod, "ModShardLauncher.DataLoader")
                ?? throw new InvalidOperationException("Target type not found: ModShardLauncher.DataLoader");
            var fastIoType = FindType(wbMod, "MslWorkbench.MslFastIO")
                ?? throw new InvalidOperationException("Hook type not found: MslWorkbench.MslFastIO");

            var load2 = FindMethodByParams(dlType, "LoadUmt", new[] { "System.String", "System.Boolean" });
            if (load2 != null)
            {
                var hook2 = FindHookMethod(fastIoType, "LoadUmt", new List<string> { "System.String", "System.Boolean" })
                    ?? throw new InvalidOperationException("Hook method not found: MslFastIO::LoadUmt(string, bool)");
                ReplaceWithTrampoline(mslMod, load2, hook2);
                Console.WriteLine($"[Builder] Trampoline #{++installed,2}: DataLoader::LoadUmt(2) -> MslFastIO::LoadUmt");
            }
            else
            {
                var load1 = FindMethodByParams(dlType, "LoadUmt", new[] { "System.String" })
                    ?? throw new InvalidOperationException("Target method not found: DataLoader::LoadUmt");
                var hook1 = FindHookMethod(fastIoType, "LoadUmt", new List<string> { "System.String" })
                    ?? throw new InvalidOperationException("Hook method not found: MslFastIO::LoadUmt(string)");
                ReplaceWithTrampoline(mslMod, load1, hook1);
                Console.WriteLine($"[Builder] Trampoline #{++installed,2}: DataLoader::LoadUmt(1) -> MslFastIO::LoadUmt");
            }

            var saveTemp = FindMethodByParams(dlType, "SaveTempWithUmt", new[] { "System.String" });
            if (saveTemp != null && saveTemp.ReturnType.FullName == "System.Void")
            {
                var saveHook = FindHookMethod(fastIoType, "SaveTempWithUmt", new List<string> { "System.String" })
                    ?? throw new InvalidOperationException("Hook method not found: MslFastIO::SaveTempWithUmt");
                ReplaceWithTrampoline(mslMod, saveTemp, saveHook);
                Console.WriteLine($"[Builder] Trampoline #{++installed,2}: DataLoader::SaveTempWithUmt -> MslFastIO::SaveTempWithUmt");
            }
            else if (saveTemp != null)
            {
                Console.WriteLine($"[Builder] Note       : DataLoader::SaveTempWithUmt returns {saveTemp.ReturnType.FullName}; PatchPipeline invokes TryFastWriteDataWin directly.");
            }
        }

        private static void HookMslCacheMethods(ModuleDefinition mslMod, ModuleDefinition wbMod, ref int installed)
        {
            var mslType = FindType(mslMod, "ModShardLauncher.Msl")
                ?? throw new InvalidOperationException("Target type not found: ModShardLauncher.Msl");

            // Hook H-MSL GetCachedGmlText(string, UndertaleCode) -> MslFastIndex.MslGetCachedGmlText if present
            var getCached = FindMethodByParams(mslType, "GetCachedGmlText",
                new[] { "System.String", "UndertaleModLib.Models.UndertaleCode" });
            if (getCached != null)
            {
                var hookType = FindType(wbMod, "MslWorkbench.MslFastIndex")
                    ?? throw new InvalidOperationException("Hook type not found: MslWorkbench.MslFastIndex");
                var hookMethod = FindHookMethod(hookType, "MslGetCachedGmlText",
                    new List<string> { "System.String", "UndertaleModLib.Models.UndertaleCode" })
                    ?? throw new InvalidOperationException("Hook method not found: MslFastIndex::MslGetCachedGmlText");
                ReplaceWithTrampoline(mslMod, getCached, hookMethod);
                Console.WriteLine($"[Builder] Trampoline #{++installed,2}: Msl::GetCachedGmlText -> MslFastIndex::MslGetCachedGmlText");
            }

            foreach (var spec in OptionalTrampolinesOrAdd)
            {
                var hookType = FindType(wbMod, spec.HookType)
                    ?? throw new InvalidOperationException($"Hook type not found: {spec.HookType}");
                var hookMethod = FindHookMethod(hookType, spec.HookMethod, spec.Params.ToList())
                    ?? throw new InvalidOperationException($"Hook method not found: {spec.HookType}::{spec.HookMethod}");

                var existing = FindMethodByParams(mslType, spec.Method, spec.Params);
                if (existing != null)
                {
                    ReplaceWithTrampoline(mslMod, existing, hookMethod);
                    Console.WriteLine($"[Builder] Trampoline #{++installed,2}: Msl::{spec.Method} -> {hookType.Name}::{spec.HookMethod}");
                }
                else if (AddStaticForwardingMethod(mslMod, mslType, spec.Method, hookMethod))
                {
                    Console.WriteLine($"[Builder] Added API  #{++installed,2}: Msl::{spec.Method}({spec.Params.Length} args) -> {hookType.Name}::{spec.HookMethod}");
                }
            }
        }

        private static void HookModFileHmslMethods(ModuleDefinition mslMod, ModuleDefinition wbMod, ref int installed)
        {
            var mfType = FindType(mslMod, "ModShardLauncher.ModFile")
                ?? throw new InvalidOperationException("Target type not found: ModShardLauncher.ModFile");
            var compatType = FindType(wbMod, "MslWorkbench.MslCompatEngine")
                ?? throw new InvalidOperationException("Hook type not found: MslWorkbench.MslCompatEngine");

            var hooks = new (string Method, string[] Params, string HookMethod)[]
            {
                ("GetFileBytes", new[] { "System.String", "System.Boolean" }, "GetFileBytes"),
                ("ReadFileChunkBytes", new[] { "ModShardLauncher.FileChunk", "System.Boolean" }, "ReadFileChunkBytes"),
                ("EnsureChunkRangeReadable", new[] { "ModShardLauncher.FileChunk" }, "EnsureChunkRangeReadable"),
                ("FileExist", new[] { "System.String" }, "FileExist"),
            };

            foreach (var h in hooks)
            {
                var tm = FindMethodByParams(mfType, h.Method, h.Params);
                if (tm == null) continue;

                var expectedHookParams = new List<string> { "ModShardLauncher.ModFile" };
                expectedHookParams.AddRange(h.Params);
                var hookMethod = FindHookMethod(compatType, h.HookMethod, expectedHookParams)
                    ?? throw new InvalidOperationException($"Hook method not found: MslCompatEngine::{h.HookMethod}");

                ReplaceWithTrampoline(mslMod, tm, hookMethod);
                Console.WriteLine($"[Builder] Trampoline #{++installed,2}: ModFile::{h.Method} -> MslCompatEngine::{h.HookMethod}");
            }
        }

        private static void RelaxHmslLocalizationFieldCountCheck(ModuleDefinition mslMod, ref int installed)
        {
            var contractType = FindType(mslMod, "ModShardLauncher.LegacyLocalizationTableContract");
            if (contractType == null) return;

            var normMethod = FindMethodByParams(
                contractType,
                "NormalizeGeneratedLine",
                new[] { "System.String", "ModShardLauncher.LegacyLocalizationAnchorContract", "System.Int32" });
            if (normMethod == null || !normMethod.HasBody) return;

            var ins = normMethod.Body.Instructions;
            for (int i = 0; i < ins.Count - 4; i++)
            {
                if (ins[i].OpCode == OpCodes.Ldloc_0 &&
                    ins[i + 1].OpCode == OpCodes.Ldarg_3 &&
                    (ins[i + 2].OpCode == OpCodes.Bne_Un_S || ins[i + 2].OpCode == OpCodes.Bne_Un) &&
                    ins[i + 3].OpCode == OpCodes.Ldarg_1 &&
                    ins[i + 4].OpCode == OpCodes.Ret)
                {
                    ins[i + 2].OpCode = ins[i + 2].OpCode == OpCodes.Bne_Un_S ? OpCodes.Blt_S : OpCodes.Blt;
                    Console.WriteLine($"[Builder] ILPatch    #{++installed,2}: LegacyLocalizationTableContract::NormalizeGeneratedLine (allow extra ';' in vanilla mod text)");
                    return;
                }
            }

            throw new InvalidOperationException("Expected branch pattern not found in LegacyLocalizationTableContract::NormalizeGeneratedLine.");
        }

        private static TypeDefinition FindType(ModuleDefinition module, string fullName)
        {
            // Handle nested types like "UndertaleModLib.Models.UndertaleInstruction/Reference`1"
            if (fullName.Contains('/'))
            {
                var parts = fullName.Split('/');
                var cur = module.GetType(parts[0]);
                for (int i = 1; i < parts.Length && cur != null; i++)
                {
                    cur = cur.NestedTypes.FirstOrDefault(nt => nt.Name == parts[i]);
                }
                return cur;
            }
            return module.GetType(fullName);
        }

        private static string NormalizeTypeName(TypeReference tr)
        {
            // Normalize generic parameter names (e.g. T, !0, !!0 -> T) so signature matching works cleanly
            if (tr is GenericParameter) return "T";
            if (tr is GenericInstanceType git)
            {
                var args = string.Join(",", git.GenericArguments.Select(NormalizeTypeName));
                return $"{git.ElementType.FullName}<{args}>";
            }
            if (tr is ByReferenceType brt)
            {
                return NormalizeTypeName(brt.ElementType) + "&";
            }
            return tr.FullName;
        }

        private static MethodDefinition FindMethodByParams(TypeDefinition type, string name, string[] paramTypes)
        {
            foreach (var m in type.Methods)
            {
                if (m.Name != name || !m.HasBody) continue;
                if (m.Parameters.Count != paramTypes.Length) continue;
                bool ok = true;
                for (int i = 0; i < paramTypes.Length; i++)
                {
                    if (paramTypes[i] == null) continue;
                    string actual = NormalizeTypeName(m.Parameters[i].ParameterType);
                    if (!string.Equals(actual, paramTypes[i], StringComparison.Ordinal))
                    {
                        ok = false;
                        break;
                    }
                }
                if (ok) return m;
            }
            return null;
        }

        private static MethodDefinition FindHookMethod(TypeDefinition hookType, string name, List<string> expectedParams)
        {
            foreach (var m in hookType.Methods)
            {
                if (m.Name != name || !m.IsStatic || !m.HasBody) continue;
                if (m.Parameters.Count != expectedParams.Count) continue;
                bool ok = true;
                for (int i = 0; i < expectedParams.Count; i++)
                {
                    if (expectedParams[i] == null) continue;
                    string actual = NormalizeTypeName(m.Parameters[i].ParameterType);
                    if (!string.Equals(actual, expectedParams[i], StringComparison.Ordinal))
                    {
                        ok = false;
                        break;
                    }
                }
                if (ok) return m;
            }
            return null;
        }

        private static void ReplaceWithTrampoline(ModuleDefinition targetModule, MethodDefinition target, MethodDefinition hook)
        {
            if (!hook.IsStatic)
            {
                throw new InvalidOperationException($"Hook method must be static: {hook.FullName}");
            }

            MethodReference hookRef = targetModule.ImportReference(hook);

            // Handle both generic methods (e.g. ByName<T>) and static methods inside generic types (e.g. Reference<T>.SerializeReferenceChain)
            if (hook.HasGenericParameters)
            {
                var gim = new GenericInstanceMethod(hookRef);
                if (target.HasGenericParameters)
                {
                    foreach (var gp in target.GenericParameters) gim.GenericArguments.Add(gp);
                }
                else if (target.DeclaringType.HasGenericParameters)
                {
                    foreach (var gp in target.DeclaringType.GenericParameters) gim.GenericArguments.Add(gp);
                }
                else
                {
                    throw new InvalidOperationException($"Hook {hook.FullName} is generic but target {target.FullName} has no generic parameters.");
                }
                hookRef = gim;
            }

            var body = target.Body;
            body.Instructions.Clear();
            body.Variables.Clear();
            body.ExceptionHandlers.Clear();
            body.InitLocals = false;

            var il = body.GetILProcessor();
            int totalArgs = target.Parameters.Count + (target.IsStatic ? 0 : 1);
            for (int i = 0; i < totalArgs; i++)
            {
                il.Emit(OpCodes.Ldarg, i);
            }
            il.Emit(OpCodes.Call, hookRef);
            il.Emit(OpCodes.Ret);
        }

        private static void InjectPrefixAndSuffix(
            ModuleDefinition targetModule,
            MethodDefinition target,
            MethodDefinition prefixHook,
            MethodDefinition suffixHook)
        {
            if (target.IsStatic || target.ReturnType.FullName != "System.Void" || target.Parameters.Count != 1)
            {
                throw new InvalidOperationException($"InjectPrefixAndSuffix expects instance void(TArg0): {target.FullName}");
            }

            var prefixRef = targetModule.ImportReference(prefixHook);
            var suffixRef = targetModule.ImportReference(suffixHook);

            var body = target.Body;
            ExpandShortBranches(body);

            var origFirst = body.Instructions[0];
            var origRets = body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToList();

            var il = body.GetILProcessor();

            // 1. Insert Prefix before origFirst:
            //    ldarg.0; ldarg.1; call bool Prefix(this, writer); brfalse origFirst; ret
            var p0 = Instruction.Create(OpCodes.Ldarg_0);
            var p1 = Instruction.Create(OpCodes.Ldarg_1);
            var p2 = Instruction.Create(OpCodes.Call, prefixRef);
            var p3 = Instruction.Create(OpCodes.Brfalse, origFirst);
            var p4 = Instruction.Create(OpCodes.Ret);

            il.InsertBefore(origFirst, p0);
            il.InsertBefore(origFirst, p1);
            il.InsertBefore(origFirst, p2);
            il.InsertBefore(origFirst, p3);
            il.InsertBefore(origFirst, p4);

            // 2. Append Suffix epilogue and redirect ONLY the original Ret instructions to it
            var epilogueStart = Instruction.Create(OpCodes.Ldarg_0);
            foreach (var r in origRets)
            {
                r.OpCode = OpCodes.Br;
                r.Operand = epilogueStart;
            }

            il.Append(epilogueStart);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, suffixRef);
            il.Emit(OpCodes.Ret);
        }

        private static bool AddStaticForwardingMethod(
            ModuleDefinition targetModule,
            TypeDefinition targetType,
            string newName,
            MethodDefinition hook)
        {
            bool exists = targetType.Methods.Any(m =>
                m.Name == newName &&
                m.Parameters.Count == hook.Parameters.Count &&
                m.Parameters.Select(p => NormalizeTypeName(p.ParameterType))
                    .SequenceEqual(hook.Parameters.Select(p => NormalizeTypeName(p.ParameterType))));
            if (exists) return false;

            var attrs = MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig;
            var newMethod = new MethodDefinition(newName, attrs, targetModule.ImportReference(hook.ReturnType));
            foreach (var p in hook.Parameters)
            {
                var dp = new ParameterDefinition(p.Name, p.Attributes, targetModule.ImportReference(p.ParameterType));
                if (p.HasConstant)
                {
                    dp.HasConstant = true;
                    dp.Constant = p.Constant;
                }
                newMethod.Parameters.Add(dp);
            }

            var il = newMethod.Body.GetILProcessor();
            for (int i = 0; i < newMethod.Parameters.Count; i++)
            {
                il.Emit(OpCodes.Ldarg, i);
            }
            il.Emit(OpCodes.Call, targetModule.ImportReference(hook));
            il.Emit(OpCodes.Ret);

            targetType.Methods.Add(newMethod);
            return true;
        }

        private static void ExpandShortBranches(MethodBody body)
        {
            foreach (var ins in body.Instructions)
            {
                if (ins.OpCode.OperandType != OperandType.ShortInlineBrTarget) continue;
                ins.OpCode = ins.OpCode.Code switch
                {
                    Code.Br_S => OpCodes.Br,
                    Code.Brfalse_S => OpCodes.Brfalse,
                    Code.Brtrue_S => OpCodes.Brtrue,
                    Code.Beq_S => OpCodes.Beq,
                    Code.Bge_S => OpCodes.Bge,
                    Code.Bge_Un_S => OpCodes.Bge_Un,
                    Code.Bgt_S => OpCodes.Bgt,
                    Code.Bgt_Un_S => OpCodes.Bgt_Un,
                    Code.Ble_S => OpCodes.Ble,
                    Code.Ble_Un_S => OpCodes.Ble_Un,
                    Code.Blt_S => OpCodes.Blt,
                    Code.Blt_Un_S => OpCodes.Blt_Un,
                    Code.Bne_Un_S => OpCodes.Bne_Un,
                    Code.Leave_S => OpCodes.Leave,
                    _ => ins.OpCode
                };
            }
        }
    }
}
