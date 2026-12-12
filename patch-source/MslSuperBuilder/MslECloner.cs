using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace MslSuperBuilder
{
    /// <summary>
    /// Transplants MSL-E (ModShardLauncher-Enhanced) public APIs, helper types, enum members,
    /// UserSettings flags, Weapon fields, ModFile properties, and synthetic asset loaders
    /// into the H-MSL base assembly so all 4 MSL dialects are supported simultaneously.
    /// </summary>
    internal static class MslECloner
    {
        private sealed class ClonerContext
        {
            public readonly ModuleDefinition HMod;
            public readonly ModuleDefinition EMod;
            public readonly ModuleDefinition WbMod;
            public readonly TypeDefinition HMsl;
            public readonly TypeDefinition EMsl;
            public readonly TypeDefinition HUserSettings;
            public readonly TypeDefinition HModFile;

            // Source -> Target mappings for cloned items inside EMod
            public readonly Dictionary<TypeDefinition, TypeDefinition> ClonedTypes = new();
            public readonly Dictionary<MethodDefinition, MethodDefinition> ClonedMethods = new();
            public readonly Dictionary<FieldDefinition, FieldDefinition> ClonedFields = new();

            // Worklist of methods/types to clone
            public readonly HashSet<TypeDefinition> WholeTypesToClone = new();
            public readonly HashSet<TypeDefinition> EMslNestedTypesToClone = new();
            public readonly List<MethodDefinition> EMslMethodsToClone = new();
            public readonly HashSet<MethodDefinition> EMslMethodsQueued = new();
            public readonly List<FieldDefinition> EMslFieldsToClone = new();
            public readonly HashSet<FieldDefinition> EMslFieldsQueued = new();
            public readonly Dictionary<MethodDefinition, string> RenamedMethodNames = new();
            public readonly List<TypeDefinition> DynamicTopLevelTypesToClone = new();
            public readonly List<(TypeDefinition TargetType, FieldDefinition Field)> ExtraFieldsToAdd = new();
            public readonly List<(TypeDefinition TargetType, MethodDefinition Method)> ExtraMethodsToAdd = new();
            public readonly List<(TypeDefinition TargetType, PropertyDefinition Prop)> ExtraPropsToAdd = new();
            public readonly List<(TypeDefinition TargetParent, TypeDefinition SourceNested)> ExtraNestedTypesToClone = new();

            public ClonerContext(ModuleDefinition hMod, ModuleDefinition eMod, ModuleDefinition wbMod)
            {
                HMod = hMod;
                EMod = eMod;
                WbMod = wbMod;
                HMsl = hMod.GetType("ModShardLauncher.Msl")
                    ?? throw new InvalidOperationException("H-MSL ModShardLauncher.Msl not found.");
                EMsl = eMod.GetType("ModShardLauncher.Msl")
                    ?? throw new InvalidOperationException("MSL-E ModShardLauncher.Msl not found.");
                HUserSettings = hMod.GetType("ModShardLauncher.UserSettings")
                    ?? throw new InvalidOperationException("H-MSL ModShardLauncher.UserSettings not found.");
                HModFile = hMod.GetType("ModShardLauncher.ModFile")
                    ?? throw new InvalidOperationException("H-MSL ModShardLauncher.ModFile not found.");
            }
        }

        private static readonly string[] MsleTopLevelTypesToClone =
        {
            "ModShardLauncher.ModDependencyAttribute",
            "ModShardLauncher.FileConflict",
            "ModShardLauncher.GMLConflict",
            "ModShardLauncher.ConflictAnalyzer",
            "ModShardLauncher.LocalizationDialog",
        };

        private static readonly string[] MsleUserSettingsBoolFields =
        {
            "EnableColorReplacement",
            "EnableGMS23SyntaxFixes",
            "EnableVariableWarnings",
            "EnableWithBlockFixes",
            "VerbosePreprocessingLogs",
        };

        public static void Transplant(ModuleDefinition hMod, ModuleDefinition eMod, ModuleDefinition wbMod)
        {
            var ctx = new ClonerContext(hMod, eMod, wbMod);

            Console.WriteLine("[MslECloner] Patching UserSettings, Weapon, ModFile, and Msl/* enums...");
            PatchUserSettings(ctx);
            PatchWeaponFields(ctx);
            PatchModFile(ctx);
            SynthesizeAssetLoaders(ctx);

            Console.WriteLine("[MslECloner] Discovering transitive MSL-E types & methods...");
            DiscoverClosure(ctx);

            Console.WriteLine("[MslECloner] Creating type, field, and method skeletons...");
            PatchCollidingEnums(ctx);
            CreateSkeletons(ctx);
            PatchDropsEqCompat(ctx);

            Console.WriteLine("[MslECloner] Copying IL method bodies & custom attributes...");
            CopyBodiesAndMetadata(ctx);
            PatchOnMenuDrawCctor(ctx);

            Console.WriteLine(
                $"[MslECloner] Transplanted {ctx.ClonedTypes.Count} types, {ctx.ClonedMethods.Count} methods, {ctx.ClonedFields.Count} fields.");
        }

        private static void PatchUserSettings(ClonerContext ctx)
        {
            var boolRef = ctx.HMod.TypeSystem.Boolean;
            foreach (string fieldName in MsleUserSettingsBoolFields)
            {
                if (ctx.HUserSettings.Fields.All(f => f.Name != fieldName))
                {
                    ctx.HUserSettings.Fields.Add(new FieldDefinition(fieldName, FieldAttributes.Public, boolRef));
                }
            }
        }

        private static void PatchWeaponFields(ClonerContext ctx)
        {
            var hWeapon = ctx.HMod.GetType("ModShardLauncher.Mods.Weapon")
                ?? throw new InvalidOperationException("H-MSL ModShardLauncher.Mods.Weapon not found.");
            var eWeapon = ctx.EMod.GetType("ModShardLauncher.Mods.Weapon")
                ?? throw new InvalidOperationException("MSL-E ModShardLauncher.Mods.Weapon not found.");

            var existing = new HashSet<string>(hWeapon.Fields.Select(f => f.Name), StringComparer.Ordinal);
            foreach (var ef in eWeapon.Fields)
            {
                if (!existing.Contains(ef.Name))
                {
                    var cloned = new FieldDefinition(ef.Name, ef.Attributes, MapType(ctx, ef.FieldType, null));
                    if (ef.HasConstant)
                    {
                        cloned.HasConstant = true;
                        cloned.Constant = ef.Constant;
                    }
                    hWeapon.Fields.Add(cloned);
                    existing.Add(ef.Name);
                }
            }
        }

        private static void PatchModFile(ClonerContext ctx)
        {
            var modFile = ctx.HModFile;

            // 1. Add AudioFiles / FontFiles / ShaderFiles fields expected by ConflictAnalyzer and MSL-E mods
            var listOfFileChunk = modFile.Fields.First(f => f.Name == "Files").FieldType;
            var listCtorDef = ((GenericInstanceType)listOfFileChunk).ElementType.Resolve().Methods
                .First(m => m.IsConstructor && !m.IsStatic && m.Parameters.Count == 0);
            var openListCtor = ctx.HMod.ImportReference(listCtorDef);
            var listCtor = new MethodReference(
                ".ctor",
                ctx.HMod.TypeSystem.Void,
                listOfFileChunk) { HasThis = true };
            _ = openListCtor;

            var addedListFields = new List<FieldDefinition>();
            foreach (string listFieldName in new[] { "AudioFiles", "FontFiles", "ShaderFiles" })
            {
                if (modFile.Fields.All(f => f.Name != listFieldName))
                {
                    var fd = new FieldDefinition(listFieldName, FieldAttributes.Public, listOfFileChunk);
                    modFile.Fields.Add(fd);
                    addedListFields.Add(fd);
                }
            }

            if (addedListFields.Count > 0)
            {
                foreach (var ctor in modFile.Methods.Where(m => m.IsConstructor && !m.IsStatic && m.HasBody))
                {
                    ExpandShortBranches(ctor.Body);
                    var rets = ctor.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToList();
                    var il = ctor.Body.GetILProcessor();
                    foreach (var ret in rets)
                    {
                        foreach (var fd in addedListFields)
                        {
                            il.InsertBefore(ret, il.Create(OpCodes.Ldarg_0));
                            il.InsertBefore(ret, il.Create(OpCodes.Newobj, listCtor));
                            il.InsertBefore(ret, il.Create(OpCodes.Stfld, fd));
                        }
                    }
                }
            }

            // 2. Add TextureFiles property forwarding to MslCompatEngine.GetTextureFiles(ModFile)
            if (modFile.Methods.All(m => m.Name != "get_TextureFiles"))
            {
                var compatType = ctx.WbMod.GetType("MslWorkbench.MslCompatEngine")
                    ?? throw new InvalidOperationException("MslWorkbench.MslCompatEngine not found.");
                var getTexHook = compatType.Methods.FirstOrDefault(m => m.Name == "GetTextureFiles" && m.Parameters.Count == 1)
                    ?? throw new InvalidOperationException("MslCompatEngine.GetTextureFiles not found.");

                var getter = new MethodDefinition(
                    "get_TextureFiles",
                    MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName,
                    listOfFileChunk);
                var il = getter.Body.GetILProcessor();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Call, ctx.HMod.ImportReference(getTexHook));
                il.Emit(OpCodes.Ret);
                modFile.Methods.Add(getter);

                var prop = new PropertyDefinition("TextureFiles", PropertyAttributes.None, listOfFileChunk)
                {
                    GetMethod = getter
                };
                modFile.Properties.Add(prop);
            }

            // 3. Implement INotifyPropertyChanged on ModFile if missing
            var inpcRef = ctx.HMod.ImportReference(typeof(System.ComponentModel.INotifyPropertyChanged));
            if (modFile.Interfaces.All(i => i.InterfaceType.FullName != inpcRef.FullName))
            {
                modFile.Interfaces.Add(new InterfaceImplementation(inpcRef));
            }

            if (modFile.Methods.All(m => m.Name != "add_PropertyChanged"))
            {
                var handlerType = ctx.HMod.ImportReference(typeof(System.ComponentModel.PropertyChangedEventHandler));
                var backingField = new FieldDefinition("PropertyChanged", FieldAttributes.Private, handlerType);
                modFile.Fields.Add(backingField);

                var combineRef = ctx.HMod.ImportReference(typeof(Delegate).GetMethod("Combine", new[] { typeof(Delegate), typeof(Delegate) }));
                var removeRef = ctx.HMod.ImportReference(typeof(Delegate).GetMethod("Remove", new[] { typeof(Delegate), typeof(Delegate) }));

                var addMethod = MakeEventAccessor("add_PropertyChanged", backingField, handlerType, combineRef);
                var removeMethod = MakeEventAccessor("remove_PropertyChanged", backingField, handlerType, removeRef);
                modFile.Methods.Add(addMethod);
                modFile.Methods.Add(removeMethod);

                var evt = new EventDefinition("PropertyChanged", EventAttributes.None, handlerType)
                {
                    AddMethod = addMethod,
                    RemoveMethod = removeMethod
                };
                modFile.Events.Add(evt);
            }
        }

        private static MethodDefinition MakeEventAccessor(
            string methodName,
            FieldDefinition backingField,
            TypeReference handlerType,
            MethodReference delegateOpRef)
        {
            const MethodAttributes attrs =
                MethodAttributes.Public | MethodAttributes.Final | MethodAttributes.HideBySig |
                MethodAttributes.SpecialName | MethodAttributes.NewSlot | MethodAttributes.Virtual;
            var m = new MethodDefinition(methodName, attrs, backingField.Module.TypeSystem.Void);
            m.Parameters.Add(new ParameterDefinition("value", ParameterAttributes.None, handlerType));
            var il = m.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, backingField);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, delegateOpRef);
            il.Emit(OpCodes.Castclass, handlerType);
            il.Emit(OpCodes.Stfld, backingField);
            il.Emit(OpCodes.Ret);
            return m;
        }

        private static void SynthesizeAssetLoaders(ClonerContext ctx)
        {
            var compatType = ctx.WbMod.GetType("MslWorkbench.MslCompatEngine")
                ?? throw new InvalidOperationException("MslWorkbench.MslCompatEngine not found.");
            var fastTexType = ctx.WbMod.GetType("MslWorkbench.MslFastTextureLoader")
                ?? throw new InvalidOperationException("MslWorkbench.MslFastTextureLoader not found.");

            var specs = new (string TypeName, string MethodName, TypeDefinition HookType, string HookMethod)[]
            {
                ("AudioLoader", "LoadAudio", compatType, "MslELoadAudio"),
                ("FontLoader", "LoadFonts", compatType, "MslELoadFonts"),
                ("ShaderLoader", "LoadShaders", compatType, "MslELoadShaders"),
                ("NewTextureLoader", "LoadTextures", fastTexType, "LoadTextures"),
            };

            foreach (var spec in specs)
            {
                if (ctx.HMod.GetType("ModShardLauncher." + spec.TypeName) != null) continue;

                var td = new TypeDefinition(
                    "ModShardLauncher",
                    spec.TypeName,
                    TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed |
                    TypeAttributes.AutoLayout | TypeAttributes.AnsiClass | TypeAttributes.BeforeFieldInit,
                    ctx.HMod.TypeSystem.Object);

                var hook = spec.HookType.Methods.FirstOrDefault(m => m.Name == spec.HookMethod && m.Parameters.Count == 1)
                    ?? throw new InvalidOperationException($"Hook {spec.HookType.FullName}::{spec.HookMethod} not found.");

                var m = new MethodDefinition(
                    spec.MethodName,
                    MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
                    ctx.HMod.TypeSystem.Void);
                m.Parameters.Add(new ParameterDefinition("modFile", ParameterAttributes.None, ctx.HModFile));

                var il = m.Body.GetILProcessor();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Call, ctx.HMod.ImportReference(hook));
                il.Emit(OpCodes.Ret);

                td.Methods.Add(m);
                ctx.HMod.Types.Add(td);
            }
        }

        private static void PatchCollidingEnums(ClonerContext ctx)
        {
            foreach (var eNt in ctx.EMsl.NestedTypes.Where(t => t.IsEnum))
            {
                var hNt = ctx.HMsl.NestedTypes.FirstOrDefault(t => t.Name == eNt.Name);
                if (hNt == null || !hNt.IsEnum) continue;

                var existing = new HashSet<string>(hNt.Fields.Select(f => f.Name), StringComparer.Ordinal);
                foreach (var ef in eNt.Fields)
                {
                    if (!ef.HasConstant || existing.Contains(ef.Name)) continue;
                    var cf = new FieldDefinition(ef.Name, ef.Attributes, hNt)
                    {
                        HasConstant = true,
                        Constant = ef.Constant
                    };
                    hNt.Fields.Add(cf);
                }
            }
        }

        private static void DiscoverClosure(ClonerContext ctx)
        {
            var queue = new Queue<MethodDefinition>();

            // 1. Seed wholesale top-level MSL-E types
            foreach (string typeName in MsleTopLevelTypesToClone)
            {
                if (ctx.HMod.GetType(typeName) != null) continue;
                var et = ctx.EMod.GetType(typeName)
                    ?? throw new InvalidOperationException($"MSL-E type not found: {typeName}");
                EnqueueWholeType(ctx, et, queue);
            }

            var eModLoader = ctx.EMod.GetType("ModShardLauncher.ModLoader");
            var eDepChecker = eModLoader?.NestedTypes.FirstOrDefault(t => t.Name == "DependencyChecker");
            if (eDepChecker != null)
            {
                EnqueueWholeType(ctx, eDepChecker, queue);
            }

            // 1.5 Seed missing fields/methods/properties on existing Vanilla types (LocalizationSentence, LocalizationItem)
            foreach (string extTypeName in new[] { "ModShardLauncher.LocalizationSentence", "ModShardLauncher.LocalizationItem" })
            {
                var et = ctx.EMod.GetType(extTypeName);
                var ht = ctx.HMod.GetType(extTypeName);
                if (et == null || ht == null) continue;

                var existingFields = new HashSet<string>(ht.Fields.Select(f => f.Name), StringComparer.Ordinal);
                foreach (var ef in et.Fields)
                {
                    if (!existingFields.Contains(ef.Name))
                    {
                        ctx.ExtraFieldsToAdd.Add((ht, ef));
                    }
                }

                var existingMethodSigs = new HashSet<string>(ht.Methods.Select(GetMethodSig), StringComparer.Ordinal);
                var queuedMethods = new HashSet<MethodDefinition>();
                foreach (var em in et.Methods)
                {
                    if (!existingMethodSigs.Contains(GetMethodSig(em)))
                    {
                        ctx.ExtraMethodsToAdd.Add((ht, em));
                        queuedMethods.Add(em);
                        queue.Enqueue(em);
                    }
                }

                var existingProps = new HashSet<string>(ht.Properties.Select(p => p.Name), StringComparer.Ordinal);
                foreach (var ep in et.Properties)
                {
                    if (!existingProps.Contains(ep.Name))
                    {
                        ctx.ExtraPropsToAdd.Add((ht, ep));
                    }
                }
            }

            // 2. Seed missing public nested types on Msl + DialogueLineNode
            var hMslNestedNames = new HashSet<string>(ctx.HMsl.NestedTypes.Select(t => t.Name), StringComparer.Ordinal);
            foreach (var eNt in ctx.EMsl.NestedTypes)
            {
                if ((!hMslNestedNames.Contains(eNt.Name) && (eNt.IsNestedPublic || eNt.Name == "DialogueLineNode"))
                    && !IsCompilerGeneratedName(eNt.Name))
                {
                    EnqueueEMslNestedType(ctx, eNt, queue);
                }
            }

            // 3. Seed missing public Msl methods (except AddFunctionFromFile which forwards to MslCompatEngine)
            var hMslSigs = new HashSet<string>(ctx.HMsl.Methods.Select(GetMethodSig), StringComparer.Ordinal);
            foreach (var em in ctx.EMsl.Methods)
            {
                if (!em.IsPublic || em.Name == "AddFunctionFromFile") continue;
                if (!hMslSigs.Contains(GetMethodSig(em)))
                {
                    EnqueueEMslMethod(ctx, em, queue, allowRenameOnCollision: false);
                }
            }

            // 4. Seed OnMenuDraw field & .cctor lambda if OnMenuDraw is absent on H-MSL
            var onMenuDraw = ctx.EMsl.Fields.FirstOrDefault(f => f.Name == "OnMenuDraw");
            if (onMenuDraw != null && ctx.HMsl.Fields.All(f => f.Name != "OnMenuDraw"))
            {
                EnqueueEMslField(ctx, onMenuDraw);
                var eCctor = ctx.EMsl.Methods.FirstOrDefault(m => m.Name == ".cctor");
                if (eCctor != null) ScanMethodReferences(ctx, eCctor, hMslSigs, queue);
            }

            // 5. BFS transitive dependencies inside EMod
            while (queue.Count > 0)
            {
                var m = queue.Dequeue();
                ScanMethodReferences(ctx, m, hMslSigs, queue);
            }
        }

        private static void ScanMethodReferences(
            ClonerContext ctx,
            MethodDefinition m,
            HashSet<string> hMslSigs,
            Queue<MethodDefinition> queue)
        {
            void TouchTypeRef(TypeReference tr)
            {
                if (tr == null) return;
                if (tr is GenericInstanceType git)
                {
                    TouchTypeRef(git.ElementType);
                    foreach (var ga in git.GenericArguments) TouchTypeRef(ga);
                    return;
                }
                if (tr is TypeSpecification ts)
                {
                    TouchTypeRef(ts.ElementType);
                    return;
                }
                var td = SafeResolve(tr);
                if (td == null || td.Module != ctx.EMod) return;

                if (td.DeclaringType == null && IsCompilerGeneratedName(td.Name) && ctx.HMod.GetType(td.FullName) == null)
                {
                    if (ctx.WholeTypesToClone.Add(td))
                    {
                        ctx.DynamicTopLevelTypesToClone.Add(td);
                        foreach (var tm in td.Methods) queue.Enqueue(tm);
                        foreach (var tnt in td.NestedTypes) EnqueueWholeType(ctx, tnt, queue);
                    }
                }
                else if (td.DeclaringType == ctx.EMsl && IsCompilerGeneratedName(td.Name))
                {
                    EnqueueEMslNestedType(ctx, td, queue);
                }
                else if (td.DeclaringType != null && td.DeclaringType.Module == ctx.EMod && IsUnderClonedParent(ctx, td))
                {
                    EnqueueEMslNestedType(ctx, td, queue);
                }
                else if (td.DeclaringType != null && td.DeclaringType.Module == ctx.EMod && IsCompilerGeneratedName(td.Name))
                {
                    var targetParent = FindType(ctx.HMod, MapUserSettingsName(td.DeclaringType.FullName));
                    if (targetParent != null && ctx.EMslNestedTypesToClone.Add(td))
                    {
                        ctx.ExtraNestedTypesToClone.Add((targetParent, td));
                        foreach (var tm in td.Methods) queue.Enqueue(tm);
                        foreach (var child in td.NestedTypes) EnqueueEMslNestedType(ctx, child, queue);
                    }
                }
            }

            TouchTypeRef(m.ReturnType);
            foreach (var p in m.Parameters) TouchTypeRef(p.ParameterType);
            if (m.HasBody)
            {
                foreach (var v in m.Body.Variables) TouchTypeRef(v.VariableType);
                foreach (var eh in m.Body.ExceptionHandlers) TouchTypeRef(eh.CatchType);

                foreach (var ins in m.Body.Instructions)
                {
                    switch (ins.Operand)
                    {
                        case TypeReference tr:
                            TouchTypeRef(tr);
                            break;
                        case MethodReference mr:
                            TouchTypeRef(mr.DeclaringType);
                            if (mr is GenericInstanceMethod gim)
                            {
                                foreach (var ga in gim.GenericArguments) TouchTypeRef(ga);
                            }
                            var md = SafeResolve(mr);
                            if (md != null && md.Module == ctx.EMod)
                            {
                                if (md.DeclaringType == ctx.EMsl)
                                {
                                    // Reuse existing public methods in H-MSL; clone private/internal or missing ones
                                    if (!md.IsPublic || !hMslSigs.Contains(GetMethodSig(md)))
                                    {
                                        EnqueueEMslMethod(ctx, md, queue, allowRenameOnCollision: true);
                                    }
                                }
                                else if (md.DeclaringType.DeclaringType == ctx.EMsl && IsCompilerGeneratedName(md.DeclaringType.Name))
                                {
                                    EnqueueEMslNestedType(ctx, md.DeclaringType, queue);
                                }
                            }
                            break;
                        case FieldReference fr:
                            TouchTypeRef(fr.DeclaringType);
                            var fd = SafeResolve(fr);
                            if (fd != null && fd.Module == ctx.EMod && fd.DeclaringType == ctx.EMsl)
                            {
                                if (ctx.HMsl.Fields.All(hf => hf.Name != fd.Name))
                                {
                                    EnqueueEMslField(ctx, fd);
                                }
                            }
                            break;
                    }
                }
            }
        }

        private static bool IsUnderClonedParent(ClonerContext ctx, TypeDefinition td)
        {
            var cur = td.DeclaringType;
            while (cur != null)
            {
                if (ctx.WholeTypesToClone.Contains(cur) || ctx.EMslNestedTypesToClone.Contains(cur))
                    return true;
                cur = cur.DeclaringType;
            }
            return false;
        }

        private static void EnqueueWholeType(ClonerContext ctx, TypeDefinition et, Queue<MethodDefinition> queue)
        {
            if (!ctx.WholeTypesToClone.Add(et)) return;
            foreach (var m in et.Methods) queue.Enqueue(m);
            foreach (var nt in et.NestedTypes) EnqueueWholeType(ctx, nt, queue);
        }

        private static void EnqueueEMslNestedType(ClonerContext ctx, TypeDefinition nt, Queue<MethodDefinition> queue)
        {
            if (!ctx.EMslNestedTypesToClone.Add(nt)) return;
            foreach (var m in nt.Methods) queue.Enqueue(m);
            foreach (var child in nt.NestedTypes) EnqueueEMslNestedType(ctx, child, queue);
        }

        private static void EnqueueEMslMethod(
            ClonerContext ctx,
            MethodDefinition em,
            Queue<MethodDefinition> queue,
            bool allowRenameOnCollision)
        {
            if (em.Name == ".cctor") return;
            if (!ctx.EMslMethodsQueued.Add(em)) return;

            ctx.EMslMethodsToClone.Add(em);
            queue.Enqueue(em);

            if (allowRenameOnCollision)
            {
                string sig = GetMethodSig(em);
                bool collides = ctx.HMsl.Methods.Any(hm => GetMethodSig(hm) == sig);
                if (collides)
                {
                    ctx.RenamedMethodNames[em] = "__msle_" + em.Name;
                }
            }
        }

        private static void EnqueueEMslField(ClonerContext ctx, FieldDefinition ef)
        {
            if (ctx.EMslFieldsQueued.Add(ef))
            {
                ctx.EMslFieldsToClone.Add(ef);
            }
        }

        private static void CreateSkeletons(ClonerContext ctx)
        {
            // 1. Create type skeletons (top-level + nested, preserving nesting hierarchy)
            foreach (string typeName in MsleTopLevelTypesToClone)
            {
                if (ctx.HMod.GetType(typeName) != null) continue;
                var et = ctx.EMod.GetType(typeName);
                var cloned = CreateTypeSkeletonTree(ctx, et, declaringTarget: null, overrideName: null);
                ctx.HMod.Types.Add(cloned);
            }

            foreach (var dynType in ctx.DynamicTopLevelTypesToClone)
            {
                if (ctx.HMod.GetType(dynType.FullName) != null) continue;
                var cloned = CreateTypeSkeletonTree(ctx, dynType, declaringTarget: null, overrideName: null);
                ctx.HMod.Types.Add(cloned);
            }

            var eDepChecker = ctx.EMod.GetType("ModShardLauncher.ModLoader")?.NestedTypes.FirstOrDefault(t => t.Name == "DependencyChecker");
            var hModLoader = ctx.HMod.GetType("ModShardLauncher.ModLoader");
            if (eDepChecker != null && hModLoader != null && hModLoader.NestedTypes.All(t => t.Name != "DependencyChecker"))
            {
                var clonedDep = CreateTypeSkeletonTree(ctx, eDepChecker, declaringTarget: hModLoader, overrideName: null);
                hModLoader.NestedTypes.Add(clonedDep);
            }

            // 2. Create missing / compiler-generated nested types under HMsl
            var hMslNestedNames = new HashSet<string>(ctx.HMsl.NestedTypes.Select(t => t.Name), StringComparer.Ordinal);
            foreach (var eNt in ctx.EMslNestedTypesToClone)
            {
                // Only create direct children of EMsl here; deeper descendants are created recursively
                if (eNt.DeclaringType != ctx.EMsl) continue;
                string targetName = hMslNestedNames.Contains(eNt.Name)
                    ? "__msle_" + eNt.Name
                    : eNt.Name;
                var clonedNt = CreateTypeSkeletonTree(ctx, eNt, declaringTarget: ctx.HMsl, overrideName: targetName);
                ctx.HMsl.NestedTypes.Add(clonedNt);
            }

            foreach (var (targetParent, srcNested) in ctx.ExtraNestedTypesToClone)
            {
                string targetName = targetParent.NestedTypes.Any(t => t.Name == srcNested.Name)
                    ? "__msle_" + srcNested.Name
                    : srcNested.Name;
                var clonedNt = CreateTypeSkeletonTree(ctx, srcNested, declaringTarget: targetParent, overrideName: targetName);
                targetParent.NestedTypes.Add(clonedNt);
            }

            // 3. Populate BaseType & GenericParameters & Interfaces across all cloned types
            foreach (var kv in ctx.ClonedTypes)
            {
                var src = kv.Key;
                var dst = kv.Value;
                if (src.BaseType != null)
                {
                    dst.BaseType = MapType(ctx, src.BaseType, null);
                }
                foreach (var iface in src.Interfaces)
                {
                    dst.Interfaces.Add(new InterfaceImplementation(MapType(ctx, iface.InterfaceType, null)));
                }
            }

            // 4. Populate Fields, Methods, Properties, Events on cloned types
            foreach (var kv in ctx.ClonedTypes)
            {
                var src = kv.Key;
                var dst = kv.Value;

                foreach (var ef in src.Fields)
                {
                    var df = CloneFieldSkeleton(ctx, ef);
                    dst.Fields.Add(df);
                    ctx.ClonedFields[ef] = df;
                }

                foreach (var em in src.Methods)
                {
                    var dm = CloneMethodSkeleton(ctx, em, em.Name);
                    dst.Methods.Add(dm);
                    ctx.ClonedMethods[em] = dm;
                }

                foreach (var ep in src.Properties)
                {
                    var dp = new PropertyDefinition(ep.Name, ep.Attributes, MapType(ctx, ep.PropertyType, null));
                    if (ep.GetMethod != null && ctx.ClonedMethods.TryGetValue(ep.GetMethod, out var g)) dp.GetMethod = g;
                    if (ep.SetMethod != null && ctx.ClonedMethods.TryGetValue(ep.SetMethod, out var s)) dp.SetMethod = s;
                    dst.Properties.Add(dp);
                }

                foreach (var ee in src.Events)
                {
                    var de = new EventDefinition(ee.Name, ee.Attributes, MapType(ctx, ee.EventType, null));
                    if (ee.AddMethod != null && ctx.ClonedMethods.TryGetValue(ee.AddMethod, out var a)) de.AddMethod = a;
                    if (ee.RemoveMethod != null && ctx.ClonedMethods.TryGetValue(ee.RemoveMethod, out var r)) de.RemoveMethod = r;
                    dst.Events.Add(de);
                }
            }

            // 5. Add cloned fields and methods directly onto HMsl
            foreach (var ef in ctx.EMslFieldsToClone)
            {
                var df = CloneFieldSkeleton(ctx, ef);
                ctx.HMsl.Fields.Add(df);
                ctx.ClonedFields[ef] = df;
            }

            foreach (var em in ctx.EMslMethodsToClone)
            {
                string name = ctx.RenamedMethodNames.TryGetValue(em, out var r) ? r : em.Name;
                var dm = CloneMethodSkeleton(ctx, em, name);
                ctx.HMsl.Methods.Add(dm);
                ctx.ClonedMethods[em] = dm;
            }

            // 6. Add extra fields, methods, and properties onto existing Vanilla types (LocalizationSentence, LocalizationItem)
            foreach (var (targetType, ef) in ctx.ExtraFieldsToAdd)
            {
                var df = CloneFieldSkeleton(ctx, ef);
                targetType.Fields.Add(df);
                ctx.ClonedFields[ef] = df;
            }

            foreach (var (targetType, em) in ctx.ExtraMethodsToAdd)
            {
                var dm = CloneMethodSkeleton(ctx, em, em.Name);
                targetType.Methods.Add(dm);
                ctx.ClonedMethods[em] = dm;
            }

            foreach (var (targetType, ep) in ctx.ExtraPropsToAdd)
            {
                var dp = new PropertyDefinition(ep.Name, ep.Attributes, MapType(ctx, ep.PropertyType, null));
                if (ep.GetMethod != null && ctx.ClonedMethods.TryGetValue(ep.GetMethod, out var g)) dp.GetMethod = g;
                if (ep.SetMethod != null && ctx.ClonedMethods.TryGetValue(ep.SetMethod, out var s)) dp.SetMethod = s;
                targetType.Properties.Add(dp);
            }
        }

        private static TypeDefinition CreateTypeSkeletonTree(
            ClonerContext ctx,
            TypeDefinition src,
            TypeDefinition declaringTarget,
            string overrideName)
        {
            var dst = new TypeDefinition(
                declaringTarget == null ? src.Namespace : string.Empty,
                overrideName ?? src.Name,
                src.Attributes)
            {
                PackingSize = src.PackingSize,
                ClassSize = src.ClassSize
            };

            foreach (var gp in src.GenericParameters)
            {
                var newGp = new GenericParameter(gp.Name, dst) { Attributes = gp.Attributes };
                dst.GenericParameters.Add(newGp);
            }

            ctx.ClonedTypes[src] = dst;

            foreach (var child in src.NestedTypes)
            {
                if (ctx.WholeTypesToClone.Contains(child) || ctx.EMslNestedTypesToClone.Contains(child))
                {
                    var clonedChild = CreateTypeSkeletonTree(ctx, child, dst, overrideName: null);
                    dst.NestedTypes.Add(clonedChild);
                }
            }

            return dst;
        }

        private static FieldDefinition CloneFieldSkeleton(ClonerContext ctx, FieldDefinition ef)
        {
            var df = new FieldDefinition(ef.Name, ef.Attributes, MapType(ctx, ef.FieldType, null));
            if (ef.HasConstant)
            {
                df.HasConstant = true;
                df.Constant = ef.Constant;
            }
            if (ef.InitialValue != null && ef.InitialValue.Length > 0)
            {
                df.InitialValue = (byte[])ef.InitialValue.Clone();
            }
            return df;
        }

        private static MethodDefinition CloneMethodSkeleton(ClonerContext ctx, MethodDefinition em, string name)
        {
            var dm = new MethodDefinition(name, em.Attributes, ctx.HMod.TypeSystem.Void)
            {
                ImplAttributes = em.ImplAttributes,
                CallingConvention = em.CallingConvention,
                HasThis = em.HasThis,
                ExplicitThis = em.ExplicitThis
            };

            foreach (var gp in em.GenericParameters)
            {
                dm.GenericParameters.Add(new GenericParameter(gp.Name, dm) { Attributes = gp.Attributes });
            }

            // Copy generic constraints after generic parameters exist on dm
            for (int i = 0; i < em.GenericParameters.Count; i++)
            {
                foreach (var c in em.GenericParameters[i].Constraints)
                {
                    dm.GenericParameters[i].Constraints.Add(
                        new GenericParameterConstraint(MapType(ctx, c.ConstraintType, dm)));
                }
            }

            dm.ReturnType = MapType(ctx, em.ReturnType, dm);

            foreach (var ep in em.Parameters)
            {
                var dp = new ParameterDefinition(ep.Name, ep.Attributes, MapType(ctx, ep.ParameterType, dm));
                if (ep.HasConstant)
                {
                    dp.HasConstant = true;
                    dp.Constant = ep.Constant;
                }
                dm.Parameters.Add(dp);
            }

            return dm;
        }

        private static void PatchDropsEqCompat(ClonerContext ctx)
        {
            var hDropsEq = ctx.HMsl.NestedTypes.FirstOrDefault(t => t.Name == "DropsEq");
            if (hDropsEq == null) return;

            var tagsEnum = ctx.HMsl.NestedTypes.FirstOrDefault(t => t.Name == "DropsEqTags");
            var typeEnum = ctx.HMsl.NestedTypes.FirstOrDefault(t => t.Name == "DropsEqType");
            if (tagsEnum == null || typeEnum == null) return;

            var primaryCtor = hDropsEq.Methods.FirstOrDefault(m =>
                m.IsConstructor && m.Parameters.Count == 5 &&
                m.Parameters[1].ParameterType.FullName == tagsEnum.FullName);
            if (primaryCtor == null) return;

            var hashSetOfTypes = primaryCtor.Parameters[0].ParameterType;
            var nullableRarity = (GenericInstanceType)primaryCtor.Parameters[2].ParameterType;
            var nullableOpenRef = nullableRarity.ElementType;

            var nullableTags = new GenericInstanceType(nullableOpenRef);
            nullableTags.GenericArguments.Add(tagsEnum);

            bool hasNullableCtor = hDropsEq.Methods.Any(m =>
                m.IsConstructor && m.Parameters.Count == 5 &&
                m.Parameters[1].ParameterType.FullName == nullableTags.FullName);

            if (!hasNullableCtor)
            {
                var getValDef = nullableOpenRef.Resolve().Methods
                    .First(m => m.Name == "GetValueOrDefault" && m.Parameters.Count == 0);
                var openGetVal = ctx.HMod.ImportReference(getValDef);
                var getValueOrDefault = new MethodReference(
                    openGetVal.Name,
                    openGetVal.ReturnType,
                    nullableTags) { HasThis = true };

                var compatCtor = new MethodDefinition(
                    ".ctor",
                    MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
                    ctx.HMod.TypeSystem.Void);
                compatCtor.Parameters.Add(new ParameterDefinition("types", ParameterAttributes.None, hashSetOfTypes));
                compatCtor.Parameters.Add(new ParameterDefinition("tags", ParameterAttributes.None, nullableTags));
                compatCtor.Parameters.Add(new ParameterDefinition("rarity", ParameterAttributes.None, nullableRarity));
                compatCtor.Parameters.Add(new ParameterDefinition("dur", ParameterAttributes.None, ctx.HMod.TypeSystem.String));
                compatCtor.Parameters.Add(new ParameterDefinition("chance", ParameterAttributes.None, ctx.HMod.TypeSystem.Byte));

                var il = compatCtor.Body.GetILProcessor();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldarga_S, compatCtor.Parameters[1]);
                il.Emit(OpCodes.Call, getValueOrDefault);
                il.Emit(OpCodes.Ldarg_3);
                il.Emit(OpCodes.Ldarg_S, compatCtor.Parameters[3]);
                il.Emit(OpCodes.Ldarg_S, compatCtor.Parameters[4]);
                il.Emit(OpCodes.Call, primaryCtor);
                il.Emit(OpCodes.Ret);

                hDropsEq.Methods.Add(compatCtor);
            }

            // Overload set_tags(Nullable<DropsEqTags>)
            var tagsField = hDropsEq.Fields.FirstOrDefault(f => f.Name == "<tags>k__BackingField");
            var getValDef2 = nullableOpenRef.Resolve().Methods
                .First(m => m.Name == "GetValueOrDefault" && m.Parameters.Count == 0);
            var openGetVal2 = ctx.HMod.ImportReference(getValDef2);
            var getValueOrDefault2 = new MethodReference(
                openGetVal2.Name,
                openGetVal2.ReturnType,
                nullableTags) { HasThis = true };
            if (tagsField != null && !hDropsEq.Methods.Any(m =>
                m.Name == "set_tags" && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.FullName == nullableTags.FullName))
            {
                var setTags = new MethodDefinition(
                    "set_tags",
                    MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName,
                    ctx.HMod.TypeSystem.Void);
                setTags.Parameters.Add(new ParameterDefinition("value", ParameterAttributes.None, nullableTags));
                var il = setTags.Body.GetILProcessor();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarga_S, setTags.Parameters[0]);
                il.Emit(OpCodes.Call, getValueOrDefault2);
                il.Emit(OpCodes.Stfld, tagsField);
                il.Emit(OpCodes.Ret);
                hDropsEq.Methods.Add(setTags);
            }

            // Overload Deconstruct(out HashSet<DropsEqType>, out Nullable<DropsEqTags>, out Nullable<DropsEqRarity>, out string, out byte)
            var nullableTagsByRef = new ByReferenceType(nullableTags);
            bool hasNullableDeconstruct = hDropsEq.Methods.Any(m =>
                m.Name == "Deconstruct" && m.Parameters.Count == 5 &&
                m.Parameters[1].ParameterType.FullName == nullableTagsByRef.FullName);
            var primaryDeconstruct = hDropsEq.Methods.FirstOrDefault(m =>
                m.Name == "Deconstruct" && m.Parameters.Count == 5);
            if (!hasNullableDeconstruct && primaryDeconstruct != null && tagsField != null)
            {
                var nullableTagsCtorDef = nullableOpenRef.Resolve().Methods
                    .First(m => m.IsConstructor && m.Parameters.Count == 1);
                var openNullableCtor = ctx.HMod.ImportReference(nullableTagsCtorDef);
                var nullableTagsCtor = new MethodReference(
                    ".ctor",
                    ctx.HMod.TypeSystem.Void,
                    nullableTags) { HasThis = true };
                nullableTagsCtor.Parameters.Add(new ParameterDefinition("value", ParameterAttributes.None, openNullableCtor.Parameters[0].ParameterType));

                var getTypes = hDropsEq.Methods.First(m => m.Name == "get_types");
                var getTags = hDropsEq.Methods.First(m => m.Name == "get_tags");
                var getRarity = hDropsEq.Methods.First(m => m.Name == "get_rarity");
                var getDur = hDropsEq.Methods.First(m => m.Name == "get_dur");
                var getChance = hDropsEq.Methods.First(m => m.Name == "get_chance");

                var deconstruct = new MethodDefinition(
                    "Deconstruct",
                    MethodAttributes.Public | MethodAttributes.HideBySig,
                    ctx.HMod.TypeSystem.Void);
                deconstruct.Parameters.Add(new ParameterDefinition("types", ParameterAttributes.Out, primaryDeconstruct.Parameters[0].ParameterType));
                deconstruct.Parameters.Add(new ParameterDefinition("tags", ParameterAttributes.Out, nullableTagsByRef));
                deconstruct.Parameters.Add(new ParameterDefinition("rarity", ParameterAttributes.Out, primaryDeconstruct.Parameters[2].ParameterType));
                deconstruct.Parameters.Add(new ParameterDefinition("dur", ParameterAttributes.Out, primaryDeconstruct.Parameters[3].ParameterType));
                deconstruct.Parameters.Add(new ParameterDefinition("chance", ParameterAttributes.Out, primaryDeconstruct.Parameters[4].ParameterType));

                var il = deconstruct.Body.GetILProcessor();
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Call, getTypes);
                il.Emit(OpCodes.Stind_Ref);

                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Call, getTags);
                il.Emit(OpCodes.Newobj, nullableTagsCtor);
                il.Emit(OpCodes.Stobj, nullableTags);

                il.Emit(OpCodes.Ldarg_3);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Call, getRarity);
                il.Emit(OpCodes.Stobj, nullableRarity);

                il.Emit(OpCodes.Ldarg_S, deconstruct.Parameters[3]);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Call, getDur);
                il.Emit(OpCodes.Stind_Ref);

                il.Emit(OpCodes.Ldarg_S, deconstruct.Parameters[4]);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Call, getChance);
                il.Emit(OpCodes.Stind_I1);

                il.Emit(OpCodes.Ret);
                hDropsEq.Methods.Add(deconstruct);
            }
        }

        private static void CopyBodiesAndMetadata(ClonerContext ctx)
        {
            foreach (var kv in ctx.ClonedMethods)
            {
                var src = kv.Key;
                var dst = kv.Value;

                foreach (var ov in src.Overrides)
                {
                    dst.Overrides.Add(MapMethod(ctx, ov, dst));
                }

                CloneCustomAttributes(ctx, src.CustomAttributes, dst.CustomAttributes);
                for (int i = 0; i < src.Parameters.Count; i++)
                {
                    CloneCustomAttributes(ctx, src.Parameters[i].CustomAttributes, dst.Parameters[i].CustomAttributes);
                }

                if (src.HasBody)
                {
                    CloneMethodBody(ctx, src, dst);
                }
            }

            foreach (var kv in ctx.ClonedTypes)
            {
                CloneCustomAttributes(ctx, kv.Key.CustomAttributes, kv.Value.CustomAttributes);
            }
            foreach (var kv in ctx.ClonedFields)
            {
                CloneCustomAttributes(ctx, kv.Key.CustomAttributes, kv.Value.CustomAttributes);
            }
        }

        private static void PatchOnMenuDrawCctor(ClonerContext ctx)
        {
            if (!ctx.ClonedFields.Any(kv => kv.Key.Name == "OnMenuDraw")) return;
            var eCctor = ctx.EMsl.Methods.FirstOrDefault(m => m.Name == ".cctor");
            if (eCctor == null || !eCctor.HasBody) return;

            var hCctor = ctx.HMsl.Methods.FirstOrDefault(m => m.Name == ".cctor");
            if (hCctor == null)
            {
                hCctor = new MethodDefinition(
                    ".cctor",
                    MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig |
                    MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
                    ctx.HMod.TypeSystem.Void);
                hCctor.Body.GetILProcessor().Emit(OpCodes.Ret);
                ctx.HMsl.Methods.Add(hCctor);
            }

            ExpandShortBranches(hCctor.Body);
            var ret = hCctor.Body.Instructions.Last(i => i.OpCode == OpCodes.Ret);
            var il = hCctor.Body.GetILProcessor();

            var map = new Dictionary<Instruction, Instruction>();
            var inserted = new List<Instruction>();
            foreach (var srcIns in eCctor.Body.Instructions)
            {
                if (srcIns.OpCode == OpCodes.Ret) break;
                var dstIns = CloneInstructionSkeleton(ctx, srcIns, eCctor, hCctor);
                map[srcIns] = dstIns;
                inserted.Add(dstIns);
                il.InsertBefore(ret, dstIns);
            }
            foreach (var srcIns in eCctor.Body.Instructions)
            {
                if (!map.TryGetValue(srcIns, out var dstIns)) continue;
                FixBranchOperand(srcIns, dstIns, map);
            }
        }

        private static void CloneMethodBody(ClonerContext ctx, MethodDefinition src, MethodDefinition dst)
        {
            var sb = src.Body;
            var db = dst.Body;
            db.InitLocals = sb.InitLocals;
            db.MaxStackSize = sb.MaxStackSize;

            foreach (var v in sb.Variables)
            {
                db.Variables.Add(new VariableDefinition(MapType(ctx, v.VariableType, dst)));
            }

            var insMap = new Dictionary<Instruction, Instruction>(sb.Instructions.Count);
            foreach (var si in sb.Instructions)
            {
                var di = CloneInstructionSkeleton(ctx, si, src, dst);
                insMap[si] = di;
                db.Instructions.Add(di);
            }

            foreach (var si in sb.Instructions)
            {
                FixBranchOperand(si, insMap[si], insMap);
            }

            foreach (var seh in sb.ExceptionHandlers)
            {
                var deh = new ExceptionHandler(seh.HandlerType)
                {
                    TryStart = seh.TryStart != null ? insMap[seh.TryStart] : null,
                    TryEnd = seh.TryEnd != null ? insMap[seh.TryEnd] : null,
                    FilterStart = seh.FilterStart != null ? insMap[seh.FilterStart] : null,
                    HandlerStart = seh.HandlerStart != null ? insMap[seh.HandlerStart] : null,
                    HandlerEnd = seh.HandlerEnd != null ? insMap[seh.HandlerEnd] : null,
                    CatchType = seh.CatchType != null ? MapType(ctx, seh.CatchType, dst) : null
                };
                db.ExceptionHandlers.Add(deh);
            }

            ExpandShortBranches(db);
        }

        private static Instruction CloneInstructionSkeleton(
            ClonerContext ctx,
            Instruction si,
            MethodDefinition src,
            MethodDefinition dst)
        {
            var op = si.OpCode;
            return si.Operand switch
            {
                null => Instruction.Create(op),
                ParameterDefinition pd =>
                    pd.Index == -1
                        ? Instruction.Create(op, dst.Body.ThisParameter)
                        : Instruction.Create(op, dst.Parameters[pd.Index]),
                VariableDefinition vd => Instruction.Create(op, dst.Body.Variables[vd.Index]),
                TypeReference tr => Instruction.Create(op, MapType(ctx, tr, dst)),
                MethodReference mr => Instruction.Create(op, MapMethod(ctx, mr, dst)),
                FieldReference fr => Instruction.Create(op, MapField(ctx, fr, dst)),
                CallSite cs => throw new NotSupportedException($"CallSite not supported in {src.FullName}"),
                string s => Instruction.Create(op, s),
                sbyte sb => Instruction.Create(op, sb),
                byte b => Instruction.Create(op, b),
                int i32 => Instruction.Create(op, i32),
                long i64 => Instruction.Create(op, i64),
                float f32 => Instruction.Create(op, f32),
                double f64 => Instruction.Create(op, f64),
                Instruction => Instruction.Create(op, Instruction.Create(OpCodes.Nop)), // fixed in pass 2
                Instruction[] arr => Instruction.Create(op, new Instruction[arr.Length]), // fixed in pass 2
                _ => throw new NotSupportedException($"Unsupported operand {si.Operand.GetType()} in {src.FullName}")
            };
        }

        private static void FixBranchOperand(Instruction si, Instruction di, Dictionary<Instruction, Instruction> map)
        {
            if (si.Operand is Instruction target)
            {
                di.Operand = map[target];
            }
            else if (si.Operand is Instruction[] targets)
            {
                var mapped = new Instruction[targets.Length];
                for (int i = 0; i < targets.Length; i++) mapped[i] = map[targets[i]];
                di.Operand = mapped;
            }
        }

        private static TypeReference MapType(ClonerContext ctx, TypeReference tr, MethodReference methodCtx)
        {
            if (tr == null) return null;

            switch (tr)
            {
                case GenericParameter gp:
                    if (gp.Type == GenericParameterType.Method)
                    {
                        if (methodCtx == null)
                            throw new InvalidOperationException($"Method generic param {gp.Name} without methodCtx");
                        return methodCtx.GenericParameters[gp.Position];
                    }
                    else
                    {
                        var ownerType = gp.Owner as TypeReference
                            ?? throw new InvalidOperationException($"Type generic param {gp.Name} has non-type owner");
                        var mappedOwner = MapType(ctx, ownerType, methodCtx);
                        return mappedOwner is TypeDefinition mtd
                            ? mtd.GenericParameters[gp.Position]
                            : mappedOwner.GetElementType().Resolve().GenericParameters[gp.Position];
                    }

                case GenericInstanceType git:
                {
                    var elem = MapType(ctx, git.ElementType, methodCtx);
                    var res = new GenericInstanceType(elem);
                    foreach (var ga in git.GenericArguments)
                    {
                        res.GenericArguments.Add(MapType(ctx, ga, methodCtx));
                    }
                    return res;
                }

                case ArrayType at:
                    return at.Rank == 1 && at.IsVector
                        ? new ArrayType(MapType(ctx, at.ElementType, methodCtx))
                        : new ArrayType(MapType(ctx, at.ElementType, methodCtx), at.Rank);

                case ByReferenceType brt:
                    return new ByReferenceType(MapType(ctx, brt.ElementType, methodCtx));

                case PointerType pt:
                    return new PointerType(MapType(ctx, pt.ElementType, methodCtx));

                case PinnedType pin:
                    return new PinnedType(MapType(ctx, pin.ElementType, methodCtx));

                case RequiredModifierType req:
                    return new RequiredModifierType(
                        MapType(ctx, req.ModifierType, methodCtx),
                        MapType(ctx, req.ElementType, methodCtx));

                case OptionalModifierType opt:
                    return new OptionalModifierType(
                        MapType(ctx, opt.ModifierType, methodCtx),
                        MapType(ctx, opt.ElementType, methodCtx));
            }

            if (tr.FullName == "ModShardLauncher.Main/UserSettings")
            {
                return ctx.HUserSettings;
            }

            var td = SafeResolve(tr);
            if (td != null && td.Module == ctx.EMod)
            {
                if (ctx.ClonedTypes.TryGetValue(td, out var clonedTd))
                {
                    return clonedTd;
                }

                var existingTd = FindType(ctx.HMod, td.FullName);
                if (existingTd != null) return existingTd;

                throw new InvalidOperationException($"Unmapped internal MSL-E type: {td.FullName}");
            }

            return ctx.HMod.ImportReference(tr);
        }

        private static MethodReference MapMethod(ClonerContext ctx, MethodReference mr, MethodReference callerCtx)
        {
            if (mr is GenericInstanceMethod gim)
            {
                var elem = MapMethod(ctx, gim.ElementMethod, callerCtx);
                var res = new GenericInstanceMethod(elem);
                foreach (var ga in gim.GenericArguments)
                {
                    res.GenericArguments.Add(MapType(ctx, ga, callerCtx));
                }
                return res;
            }

            if (mr.DeclaringType is ArrayType)
            {
                var mappedArr = MapType(ctx, mr.DeclaringType, callerCtx);
                var arrMr = new MethodReference(mr.Name, MapType(ctx, mr.ReturnType, callerCtx), mappedArr)
                {
                    HasThis = mr.HasThis,
                    ExplicitThis = mr.ExplicitThis,
                    CallingConvention = mr.CallingConvention
                };
                foreach (var p in mr.Parameters)
                {
                    arrMr.Parameters.Add(new ParameterDefinition(p.Name, p.Attributes, MapType(ctx, p.ParameterType, callerCtx)));
                }
                return arrMr;
            }

            var md = SafeResolve(mr);
            if (md != null && md.Module == ctx.EMod)
            {
                MethodDefinition targetDef = null;
                if (ctx.ClonedMethods.TryGetValue(md, out var clonedDef))
                {
                    targetDef = clonedDef;
                }
                else
                {
                    var mappedDeclDef = MapType(ctx, md.DeclaringType, callerCtx).GetElementType().Resolve();
                    string sig = GetMethodSig(md);
                    targetDef = mappedDeclDef.Methods.FirstOrDefault(hm => GetMethodSig(hm) == sig);

                    // Fallback for generic methods where method generic param names differ
                    if (targetDef == null)
                    {
                        string normSig = GetNormalizedSig(md);
                        targetDef = mappedDeclDef.Methods.FirstOrDefault(hm => GetNormalizedSig(hm) == normSig);
                    }
                }

                if (targetDef == null)
                {
                    throw new InvalidOperationException($"Unmapped internal MSL-E method: {mr.FullName}");
                }

                if (mr.DeclaringType is GenericInstanceType gitDecl)
                {
                    var mappedDecl = MapType(ctx, gitDecl, callerCtx);
                    return RebindMethodToDeclaringType(targetDef, mappedDecl);
                }

                return targetDef;
            }

            // External method reference
            if (mr.DeclaringType is GenericInstanceType extGit && ContainsEModType(ctx, extGit))
            {
                if (md == null)
                    throw new InvalidOperationException($"Failed to resolve external generic method: {mr.FullName}");
                var importedOpen = ctx.HMod.ImportReference(md);
                var mappedDecl = MapType(ctx, extGit, callerCtx);
                return RebindMethodToDeclaringType(importedOpen, mappedDecl);
            }

            if (ContainsEModType(ctx, mr.ReturnType) || mr.Parameters.Any(p => ContainsEModType(ctx, p.ParameterType)))
            {
                if (md != null)
                {
                    var importedOpen = ctx.HMod.ImportReference(md);
                    var mappedDecl = MapType(ctx, mr.DeclaringType, callerCtx);
                    return RebindMethodToDeclaringType(importedOpen, mappedDecl);
                }
            }

            return ctx.HMod.ImportReference(mr);
        }

        private static MethodReference RebindMethodToDeclaringType(MethodReference openMethod, TypeReference mappedDecl)
        {
            var mr = new MethodReference(openMethod.Name, openMethod.ReturnType, mappedDecl)
            {
                HasThis = openMethod.HasThis,
                ExplicitThis = openMethod.ExplicitThis,
                CallingConvention = openMethod.CallingConvention
            };
            foreach (var gp in openMethod.GenericParameters)
            {
                mr.GenericParameters.Add(new GenericParameter(gp.Name, mr) { Attributes = gp.Attributes });
            }
            foreach (var p in openMethod.Parameters)
            {
                mr.Parameters.Add(new ParameterDefinition(p.Name, p.Attributes, p.ParameterType));
            }
            return mr;
        }

        private static FieldReference MapField(ClonerContext ctx, FieldReference fr, MethodReference callerCtx)
        {
            var fd = SafeResolve(fr);
            if (fd != null && fd.Module == ctx.EMod)
            {
                if (!ctx.ClonedFields.TryGetValue(fd, out var targetDef))
                {
                    var mappedDeclDef = MapType(ctx, fd.DeclaringType, callerCtx).GetElementType().Resolve();
                    targetDef = mappedDeclDef.Fields.FirstOrDefault(hf => hf.Name == fd.Name);
                }
                if (targetDef == null)
                {
                    throw new InvalidOperationException($"Unmapped internal MSL-E field: {fr.FullName}");
                }

                if (fr.DeclaringType is GenericInstanceType gitDecl)
                {
                    var mappedDecl = MapType(ctx, gitDecl, callerCtx);
                    return new FieldReference(targetDef.Name, targetDef.FieldType, mappedDecl);
                }
                return targetDef;
            }

            if (fr.DeclaringType is GenericInstanceType extGit && ContainsEModType(ctx, extGit) && fd != null)
            {
                var importedOpen = ctx.HMod.ImportReference(fd);
                var mappedDecl = MapType(ctx, extGit, callerCtx);
                return new FieldReference(importedOpen.Name, importedOpen.FieldType, mappedDecl);
            }

            return ctx.HMod.ImportReference(fr);
        }

        private static void CloneCustomAttributes(
            ClonerContext ctx,
            Mono.Collections.Generic.Collection<CustomAttribute> src,
            Mono.Collections.Generic.Collection<CustomAttribute> dst)
        {
            foreach (var ca in src)
            {
                // Skip compiler/nullable attributes pointing only to embedded internal attribute classes unless needed
                var attrType = SafeResolve(ca.AttributeType);
                if (attrType != null && attrType.Module == ctx.EMod &&
                    !ctx.ClonedTypes.ContainsKey(attrType) &&
                    FindType(ctx.HMod, attrType.FullName) == null)
                {
                    continue;
                }

                var newCa = new CustomAttribute(MapMethod(ctx, ca.Constructor, null));
                foreach (var arg in ca.ConstructorArguments)
                {
                    object val = arg.Value is TypeReference tr ? MapType(ctx, tr, null) : arg.Value;
                    newCa.ConstructorArguments.Add(new CustomAttributeArgument(MapType(ctx, arg.Type, null), val));
                }
                foreach (var named in ca.Fields)
                {
                    object val = named.Argument.Value is TypeReference tr ? MapType(ctx, tr, null) : named.Argument.Value;
                    newCa.Fields.Add(new CustomAttributeNamedArgument(
                        named.Name,
                        new CustomAttributeArgument(MapType(ctx, named.Argument.Type, null), val)));
                }
                foreach (var named in ca.Properties)
                {
                    object val = named.Argument.Value is TypeReference tr ? MapType(ctx, tr, null) : named.Argument.Value;
                    newCa.Properties.Add(new CustomAttributeNamedArgument(
                        named.Name,
                        new CustomAttributeArgument(MapType(ctx, named.Argument.Type, null), val)));
                }
                dst.Add(newCa);
            }
        }

        private static bool ContainsEModType(ClonerContext ctx, TypeReference tr)
        {
            if (tr == null) return false;
            if (tr is GenericInstanceType git)
                return ContainsEModType(ctx, git.ElementType) || git.GenericArguments.Any(a => ContainsEModType(ctx, a));
            if (tr is TypeSpecification ts)
                return ContainsEModType(ctx, ts.ElementType);
            if (tr is GenericParameter) return false;
            var td = SafeResolve(tr);
            return td != null && td.Module == ctx.EMod;
        }

        private static TypeDefinition SafeResolve(TypeReference tr)
        {
            try { return tr?.Resolve(); }
            catch { return null; }
        }

        private static MethodDefinition SafeResolve(MethodReference mr)
        {
            try { return mr?.Resolve(); }
            catch { return null; }
        }

        private static FieldDefinition SafeResolve(FieldReference fr)
        {
            try { return fr?.Resolve(); }
            catch { return null; }
        }

        private static TypeDefinition FindType(ModuleDefinition module, string fullName)
        {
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

        private static bool IsCompilerGeneratedName(string name)
            => !string.IsNullOrEmpty(name) && name[0] == '<';

        private static string GetMethodSig(MethodDefinition m)
        {
            string gp = m.HasGenericParameters ? "`" + m.GenericParameters.Count : string.Empty;
            string ps = string.Join(",", m.Parameters.Select(p => MapUserSettingsName(p.ParameterType.FullName)));
            return $"{m.Name}{gp}({ps})";
        }

        private static string GetNormalizedSig(MethodDefinition m)
        {
            string gp = m.HasGenericParameters ? "`" + m.GenericParameters.Count : string.Empty;
            string ps = string.Join(",", m.Parameters.Select(p => NormalizeType(p.ParameterType)));
            return $"{m.Name}{gp}({ps})";
        }

        private static string NormalizeType(TypeReference tr)
        {
            if (tr is GenericParameter) return "T";
            if (tr is GenericInstanceType git)
                return $"{git.ElementType.FullName}<{string.Join(",", git.GenericArguments.Select(NormalizeType))}>";
            if (tr is ByReferenceType brt) return NormalizeType(brt.ElementType) + "&";
            return MapUserSettingsName(tr.FullName);
        }

        private static string MapUserSettingsName(string fullName)
            => fullName == "ModShardLauncher.Main/UserSettings" ? "ModShardLauncher.UserSettings" : fullName;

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
