using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using ModShardLauncher;
using Serilog;
using UndertaleModLib;
using UndertaleModLib.Models;

namespace MslWorkbench
{
    public static class MslCompatEngine
    {
        private sealed class ModAssemblyLoadContext : AssemblyLoadContext
        {
            public ModAssemblyLoadContext(string name)
                : base($"MSLMod:{name}", isCollectible: true)
            {
            }

            protected override Assembly Load(AssemblyName assemblyName)
            {
                // Always delegate host/framework/shared assemblies to AssemblyLoadContext.Default
                // so ModShardLauncher.Mods.Mod and UndertaleModLib types keep exact identity.
                return null;
            }
        }

        private sealed class CachedModAssembly
        {
            public string Fingerprint;
            public Assembly Assembly;
            public ModAssemblyLoadContext Context;
        }

        internal sealed class ModFileExtras
        {
            public byte[] RawBytes;
            public string Fingerprint;
            public bool IsEnhanced6Section;
            public List<FileChunk> AudioFiles = new List<FileChunk>();
            public List<FileChunk> FontFiles = new List<FileChunk>();
            public List<FileChunk> ShaderFiles = new List<FileChunk>();
            public Dictionary<string, FileChunk> ExactPathMap = new Dictionary<string, FileChunk>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, FileChunk> RankedFileNameMap = new Dictionary<string, FileChunk>(StringComparer.OrdinalIgnoreCase);
        }

        private static readonly Regex VersionZeroStripRegex = new Regex("0([0-9])", RegexOptions.Compiled);

        private static readonly ConditionalWeakTable<ModFile, ModFileExtras> ExtrasTable =
            new ConditionalWeakTable<ModFile, ModFileExtras>();

        private static readonly ConditionalWeakTable<UndertaleData, HashSet<string>> GlobalInitNameCache =
            new ConditionalWeakTable<UndertaleData, HashSet<string>>();

        private static readonly ConditionalWeakTable<UndertaleData, HashSet<string>> LoadedExtraResourcesCache =
            new ConditionalWeakTable<UndertaleData, HashSet<string>>();

        private static readonly ConcurrentDictionary<string, CachedModAssembly> AssemblyCache =
            new ConcurrentDictionary<string, CachedModAssembly>(StringComparer.OrdinalIgnoreCase);

        private static readonly FieldInfo DataLoaderDataPathField =
            typeof(DataLoader).GetField("dataPath", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);

        private static readonly string[] PreferredDirectoryMarkers =
        {
            "\\sprites\\",
            "\\textures\\",
            "\\sprite\\",
            "\\spr\\",
            "\\codes\\"
        };

        private static readonly string[] DeprioritizedDirectoryMarkers =
        {
            "\\visuels_sources\\",
            "\\originaux\\",
            "\\source_art\\",
            "\\raw_assets\\"
        };

        private static readonly string[] MainGameFontFiles =
        {
            "StoneshardFont_CH.ttf",
            "StoneshardFont_JP.ttf",
            "CustomGameFont.ttf"
        };

        // =========================================================================
        // 1. CODE / FUNCTION INJECTION & STRICT PARENT-CHILD ADJACENCY NORMALIZER
        // =========================================================================

        /// <summary>
        /// Trampoline target for ModShardLauncher.Msl::AddCode(string, string).
        /// Fixes the fatal CODE chunk corruption by adding the parent UndertaleCode to Data.Code
        /// BEFORE calling ReplaceGML, with full rollback on compilation failure.
        /// </summary>
        public static UndertaleCode AddCode(string codeAsString, string name)
        {
            MslFastIndex.MslClearLastGml();

            UndertaleData data = DataLoader.data;
            if (data == null)
                throw new InvalidOperationException("DataLoader.data is null when calling AddCode.");

            // Defensive guard: UndertaleModLib's Parser.ParseStructLiteral dereferences
            // Data.KnownSubFunctions.ContainsKey(...) directly without a null check.
            if (data.KnownSubFunctions == null)
                data.KnownSubFunctions = new Dictionary<string, UndertaleFunction>();

            UndertaleCode code = new UndertaleCode
            {
                Name = data.Strings.MakeString(name)
            };

            UndertaleCodeLocals locals = new UndertaleCodeLocals
            {
                Name = code.Name
            };
            locals.Locals.Add(new UndertaleCodeLocals.LocalVar
            {
                Name = data.Strings.MakeString("arguments"),
                Index = 0
            });
            code.LocalsCount = 1;

            int prevLocalsCount = data.CodeLocals.Count;
            int prevScriptsCount = data.Scripts.Count;

            data.CodeLocals.Add(locals);
            // CRITICAL: Parent MUST be in Data.Code BEFORE ReplaceGML so CodeWriter.<Finish>b__1
            // computes Data.Code.IndexOf(OriginalCode) >= 0 and inserts all child structs/lambdas
            // immediately after their ParentEntry instead of at CODE[0..k-1].
            data.Code.Add(code);

            try
            {
                code.ReplaceGML(codeAsString, data);
            }
            catch
            {
                RollbackAddedCode(data, code, locals, prevLocalsCount, prevScriptsCount);
                throw;
            }

            EnsureCodeChildrenContiguous(data, code);
            return code;
        }

        /// <summary>
        /// Binary-compatible 2-argument trampoline target for ModShardLauncher.Msl::AddFunction(string, string).
        /// Kept as a separate 2-parameter overload (NOT default-parameter) to preserve exact IL signature for existing .sml mods.
        /// </summary>
        public static UndertaleCode AddFunction(string codeAsString, string name)
        {
            return AddFunction(codeAsString, name, addToGlobalInit: true);
        }

        /// <summary>
        /// 3-argument overload supporting duplicate replacement in place, strict parent-child adjacency,
        /// and deduplicated registration in Data.GlobalInitScripts (GLOB).
        /// </summary>
        public static UndertaleCode AddFunction(string codeAsString, string name, bool addToGlobalInit)
        {
            MslFastIndex.MslClearLastGml();
            Log.Information("Trying to add the function : {0}", name);

            UndertaleData data = DataLoader.data;
            if (data == null)
                throw new InvalidOperationException("DataLoader.data is null when calling AddFunction.");

            if (data.KnownSubFunctions == null)
                data.KnownSubFunctions = new Dictionary<string, UndertaleFunction>();

            UndertaleCode existing = FindParentCodeByName(data, name);
            UndertaleCode scriptCode;

            if (existing != null)
            {
                Log.Information("Function {FunctionName} already exists. Replacing its GML instead of adding a duplicate.", name);
                EnsureCodeChildrenContiguous(data, existing);
                existing.ReplaceGML(codeAsString, data);
                EnsureCodeChildrenContiguous(data, existing);
                scriptCode = existing;
            }
            else
            {
                // No legacy Code.Add(Code[0]); Code.RemoveAt(0) hack!
                scriptCode = AddCode(codeAsString, name);
            }

            if (addToGlobalInit)
            {
                EnsureRegisteredInGlobalInit(data, scriptCode, name);
            }

            Log.Information("Successfully added the function : {0}", name);
            return scriptCode;
        }

        /// <summary>
        /// MSL-E helper parity: loads a GML file from ModFile and adds it as a function.
        /// </summary>
        public static UndertaleCode AddFunctionFromFile(ModFile modFile, string fileName, string name)
        {
            if (modFile == null) throw new ArgumentNullException(nameof(modFile));
            string code = modFile.GetCode(fileName);
            return AddFunction(code, name, addToGlobalInit: true);
        }

        /// <summary>
        /// O(N) stable normalizer enforcing UndertaleCode.SerializeBlobBefore's strict parent-child adjacency invariant:
        /// every child entry (ParentEntry != null) must immediately follow its ParentEntry or a sibling of the same ParentEntry.
        /// Returns the number of relocated child entries (0 if already valid).
        /// </summary>
        public static int NormalizeCodeParentChildOrder(UndertaleData data)
        {
            if (data?.Code == null || data.Code.Count == 0)
                return 0;

            var codeList = data.Code;
            int count = codeList.Count;

            // Fast O(N) verification pass with zero allocations when already valid.
            UndertaleCode currentParent = null;
            bool needsReorder = false;
            for (int i = 0; i < count; i++)
            {
                UndertaleCode c = codeList[i];
                if (c == null) continue;
                if (c.ParentEntry == null)
                {
                    currentParent = c;
                }
                else if (!ReferenceEquals(c.ParentEntry, currentParent))
                {
                    needsReorder = true;
                    break;
                }
            }

            if (!needsReorder)
                return 0;

            var parents = new List<UndertaleCode>(count);
            var parentSet = new HashSet<UndertaleCode>();
            var childrenByParent = new Dictionary<UndertaleCode, List<UndertaleCode>>();
            var orphans = new List<UndertaleCode>();

            for (int i = 0; i < count; i++)
            {
                UndertaleCode c = codeList[i];
                if (c == null) continue;
                if (c.ParentEntry == null)
                {
                    if (parentSet.Add(c))
                        parents.Add(c);
                }
            }

            for (int i = 0; i < count; i++)
            {
                UndertaleCode c = codeList[i];
                if (c == null || c.ParentEntry == null) continue;

                UndertaleCode p = c.ParentEntry;
                if (parentSet.Contains(p))
                {
                    if (!childrenByParent.TryGetValue(p, out List<UndertaleCode> list))
                    {
                        list = new List<UndertaleCode>();
                        childrenByParent[p] = list;
                    }
                    list.Add(c);
                }
                else
                {
                    orphans.Add(c);
                }
            }

            var ordered = new List<UndertaleCode>(count);
            for (int i = 0; i < parents.Count; i++)
            {
                UndertaleCode p = parents[i];
                ordered.Add(p);
                if (childrenByParent.TryGetValue(p, out List<UndertaleCode> kids))
                {
                    for (int k = 0; k < kids.Count; k++)
                    {
                        UndertaleCode kid = kids[k];
                        ordered.Add(kid);
                        if (p.ChildEntries != null && !p.ChildEntries.Contains(kid))
                            p.ChildEntries.Add(kid);
                    }
                }
            }

            for (int i = 0; i < orphans.Count; i++)
            {
                UndertaleCode orphan = orphans[i];
                Log.Warning("NormalizeCodeParentChildOrder: orphan child code '{0}' whose ParentEntry '{1}' is not in Data.Code.",
                    orphan.Name?.Content ?? "<null>", orphan.ParentEntry?.Name?.Content ?? "<null>");
                ordered.Add(orphan);
            }

            int moved = 0;
            int minCount = Math.Min(count, ordered.Count);
            for (int i = 0; i < minCount; i++)
            {
                if (!ReferenceEquals(codeList[i], ordered[i]))
                {
                    codeList[i] = ordered[i];
                    moved++;
                }
            }

            if (moved > 0)
            {
                Log.Information("NormalizeCodeParentChildOrder: repaired {0} out-of-order CODE slots to enforce strict parent-child adjacency.", moved);
            }

            return moved;
        }

        private static UndertaleCode FindParentCodeByName(UndertaleData data, string name)
        {
            if (string.IsNullOrEmpty(name)) return null;

            UndertaleCode candidate = data.Code.ByName(name);
            if (candidate != null && candidate.ParentEntry == null)
                return candidate;

            // Only scan if ByName hit a child entry with the same name or missed.
            if (candidate != null)
            {
                var list = data.Code;
                for (int i = 0; i < list.Count; i++)
                {
                    UndertaleCode c = list[i];
                    if (c != null && c.ParentEntry == null && string.Equals(c.Name?.Content, name, StringComparison.Ordinal))
                        return c;
                }
            }

            return null;
        }

        private static void EnsureRegisteredInGlobalInit(UndertaleData data, UndertaleCode scriptCode, string name)
        {
            if (data == null || scriptCode == null) return;

            HashSet<string> known = GlobalInitNameCache.GetValue(data, d =>
            {
                var set = new HashSet<string>(StringComparer.Ordinal);
                if (d.GlobalInitScripts != null)
                {
                    for (int i = 0; i < d.GlobalInitScripts.Count; i++)
                    {
                        string existingName = d.GlobalInitScripts[i]?.Code?.Name?.Content;
                        if (!string.IsNullOrEmpty(existingName))
                            set.Add(existingName);
                    }
                }
                return set;
            });

            string key = scriptCode.Name?.Content ?? name;
            if (!string.IsNullOrEmpty(key) && !known.Add(key))
                return;

            // Double-check object reference in case a script was added without a name.
            for (int i = data.GlobalInitScripts.Count - 1; i >= 0; i--)
            {
                UndertaleCode c = data.GlobalInitScripts[i]?.Code;
                if (ReferenceEquals(c, scriptCode) ||
                    (!string.IsNullOrEmpty(key) && string.Equals(c?.Name?.Content, key, StringComparison.Ordinal)))
                {
                    return;
                }
            }

            data.GlobalInitScripts.Add(new UndertaleGlobalInit { Code = scriptCode });
        }

        private static void EnsureCodeChildrenContiguous(UndertaleData data, UndertaleCode parent)
        {
            if (data?.Code == null || parent == null) return;
            if (parent.ChildEntries == null || parent.ChildEntries.Count == 0) return;

            var codeList = data.Code;
            int parentIdx = codeList.IndexOf(parent);
            if (parentIdx < 0) return;

            int childCount = parent.ChildEntries.Count;
            bool contiguous = true;
            if (parentIdx + childCount >= codeList.Count)
            {
                contiguous = false;
            }
            else
            {
                for (int i = 1; i <= childCount; i++)
                {
                    if (!ReferenceEquals(codeList[parentIdx + i]?.ParentEntry, parent))
                    {
                        contiguous = false;
                        break;
                    }
                }
            }

            if (contiguous) return;

            var relocated = new List<UndertaleCode>(childCount);
            for (int i = codeList.Count - 1; i >= 0; i--)
            {
                UndertaleCode c = codeList[i];
                if (c != null && ReferenceEquals(c.ParentEntry, parent))
                {
                    relocated.Add(c);
                    codeList.RemoveAt(i);
                }
            }

            if (relocated.Count == 0) return;
            relocated.Reverse();

            parentIdx = codeList.IndexOf(parent);
            if (parentIdx < 0) return;

            for (int i = 0; i < relocated.Count; i++)
            {
                codeList.Insert(parentIdx + 1 + i, relocated[i]);
            }
        }

        private static void RollbackAddedCode(
            UndertaleData data,
            UndertaleCode code,
            UndertaleCodeLocals locals,
            int prevLocalsCount,
            int prevScriptsCount)
        {
            try
            {
                var removedCodes = new HashSet<UndertaleCode>();
                var removedNames = new HashSet<string>(StringComparer.Ordinal);

                for (int i = data.Code.Count - 1; i >= 0; i--)
                {
                    UndertaleCode entry = data.Code[i];
                    if (ReferenceEquals(entry, code) || ReferenceEquals(entry?.ParentEntry, code))
                    {
                        removedCodes.Add(entry);
                        if (!string.IsNullOrEmpty(entry?.Name?.Content))
                            removedNames.Add(entry.Name.Content);
                        data.Code.RemoveAt(i);
                    }
                }

                data.CodeLocals.Remove(locals);
                for (int i = data.CodeLocals.Count - 1; i >= prevLocalsCount && i >= 0; i--)
                {
                    string ln = data.CodeLocals[i]?.Name?.Content;
                    if (!string.IsNullOrEmpty(ln) && removedNames.Contains(ln))
                        data.CodeLocals.RemoveAt(i);
                }

                for (int i = data.Scripts.Count - 1; i >= prevScriptsCount && i >= 0; i--)
                {
                    UndertaleCode sc = data.Scripts[i]?.Code;
                    if (sc != null && removedCodes.Contains(sc))
                        data.Scripts.RemoveAt(i);
                }
            }
            catch (Exception rollbackEx)
            {
                Log.Warning(rollbackEx, "Failed partial rollback after AddCode error for '{0}'.", code?.Name?.Content ?? "<null>");
            }
        }

        // =========================================================================
        // 2. UNIFIED 4/6-SECTION .SML READER, FINGERPRINT ALC CACHE & O(1) GETFILE
        // =========================================================================

        /// <summary>
        /// Trampoline target for ModShardLauncher.FileReader::Read(string).
        /// Reads 4-section (vanilla) and 6-section (MSL-E) .sml archives using shared read-only I/O,
        /// long max(offset+length) + PE "MZ" tail validation, separate Audio/Font/Shader slots,
        /// in-memory raw-byte caching, and collectible AssemblyLoadContext fingerprint caching.
        /// </summary>
        public static ModFile ReadModFile(string path)
        {
            MslECompat.EnsureAssemblyRedirect();

            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return null;

            byte[] rawBytes;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                long fileLen = fs.Length;
                if (fileLen < 8 || fileLen > int.MaxValue)
                    return null;

                rawBytes = new byte[(int)fileLen];
                fs.ReadExactly(rawBytes, 0, rawBytes.Length);
            }

            // Verify "MSLM" magic
            if (rawBytes[0] != (byte)'M' || rawBytes[1] != (byte)'S' || rawBytes[2] != (byte)'L' || rawBytes[3] != (byte)'M')
                return null;

            string modName = Path.GetFileNameWithoutExtension(path);

            // Parse ASCII version string identically to vanilla FileReader.
            int verStart = 4;
            int maxScan = Math.Min(24, rawBytes.Length - verStart);
            int verLen = maxScan;
            for (int i = 1; i < maxScan; i++)
            {
                byte b = rawBytes[verStart + i];
                if (b != 46 && (b < 48 || b > 57))
                {
                    verLen = i;
                    break;
                }
            }
            if (verLen == 24)
            {
                Log.Warning("Version number seems ill formed");
            }

            string rawVer = Encoding.UTF8.GetString(rawBytes, verStart, verLen);
            string normalizedVer = VersionZeroStripRegex.Replace(rawVer, "$1");
            Log.Information("Reading {{{0}}} built with version {{{1}}}", modName, normalizedVer);

            int cursor = verStart + verLen;

            // Parse initial 4 sections (s0..s3).
            if (!TryReadSection(rawBytes, ref cursor, out List<FileChunk> s0) ||
                !TryReadSection(rawBytes, ref cursor, out List<FileChunk> s1) ||
                !TryReadSection(rawBytes, ref cursor, out List<FileChunk> s2) ||
                !TryReadSection(rawBytes, ref cursor, out List<FileChunk> s3))
            {
                throw new InvalidDataException($"Corrupt .sml section header in '{modName}'.");
            }

            long posAfter4 = cursor;
            long maxEnd4 = ComputeMaxEnd(s0, s1, s2, s3);

            bool isEnhanced6 = false;
            int fileOffset;
            int dllOffset;
            int dllLen;
            List<FileChunk> s4 = null;
            List<FileChunk> s5 = null;

            if (MatchesTail(rawBytes, posAfter4, maxEnd4, requireMZ: true, out dllOffset, out dllLen))
            {
                fileOffset = (int)posAfter4;
            }
            else
            {
                int cursor6 = cursor;
                bool readExtra =
                    TryReadSection(rawBytes, ref cursor6, out s4) &&
                    TryReadSection(rawBytes, ref cursor6, out s5);

                long posAfter6 = cursor6;
                long maxEnd6 = readExtra ? ComputeMaxEnd(s0, s1, s2, s3, s4, s5) : -1;

                if (readExtra && MatchesTail(rawBytes, posAfter6, maxEnd6, requireMZ: true, out dllOffset, out dllLen))
                {
                    isEnhanced6 = true;
                    fileOffset = (int)posAfter6;
                }
                else if (MatchesTail(rawBytes, posAfter4, maxEnd4, requireMZ: false, out dllOffset, out dllLen))
                {
                    Log.Warning("Mod '{0}' matched 4-section layout without PE MZ header.", modName);
                    fileOffset = (int)posAfter4;
                }
                else if (readExtra && MatchesTail(rawBytes, posAfter6, maxEnd6, requireMZ: false, out dllOffset, out dllLen))
                {
                    Log.Warning("Mod '{0}' matched 6-section layout without PE MZ header.", modName);
                    isEnhanced6 = true;
                    fileOffset = (int)posAfter6;
                }
                else
                {
                    throw new InvalidDataException($"Unable to determine 4/6-section layout or DLL tail in '{modName}'.");
                }
            }

            // Validate every chunk range fits within [fileOffset, dllOffset - 4].
            long maxPayload = (dllOffset - 4L) - fileOffset;
            ValidateChunkRanges(s0, maxPayload, modName);
            ValidateChunkRanges(s1, maxPayload, modName);
            ValidateChunkRanges(s2, maxPayload, modName);
            ValidateChunkRanges(s3, maxPayload, modName);
            if (isEnhanced6)
            {
                ValidateChunkRanges(s4, maxPayload, modName);
                ValidateChunkRanges(s5, maxPayload, modName);
            }

            ModFile modFile = new ModFile
            {
                Name = modName,
                Path = path,
                Version = normalizedVer,
                FileOffset = fileOffset,
                Stream = null // Never keep open FileStream handles.
            };

            ModFileExtras extras = new ModFileExtras
            {
                RawBytes = rawBytes,
                IsEnhanced6Section = isEnhanced6
            };

            // Populate ModFile.Files and separate MSL-E resource slots cleanly.
            modFile.Files.AddRange(s0);
            modFile.Files.AddRange(s1);
            modFile.Files.AddRange(s2);

            if (isEnhanced6)
            {
                extras.AudioFiles.AddRange(s3);
                extras.FontFiles.AddRange(s4);
                extras.ShaderFiles.AddRange(s5);
            }
            else
            {
                // Vanilla 4-section: keep s3 in Files (e.g. Katana stores .asm in s3).
                modFile.Files.AddRange(s3);
            }

            BuildLookupMaps(modFile.Files, extras);

            // Compute SHA-256 fingerprint for assembly & texture/delta caching.
            string fingerprint = Convert.ToHexString(SHA256.HashData(rawBytes));
            extras.Fingerprint = fingerprint;

            // Load or reuse assembly in collectible AssemblyLoadContext keyed by path + fingerprint.
            modFile.Assembly = LoadOrReuseModAssembly(path, modName, fingerprint, rawBytes, dllOffset, dllLen);

            ExtrasTable.AddOrUpdate(modFile, extras);

            // Load UI icon without throwing noisy exceptions.
            byte[] iconBytes = TryLoadIconBytes(modFile, extras);
            if (iconBytes != null)
            {
                modFile.Icon = iconBytes;
            }
            else
            {
                Log.Information("Cannot find the icon.png associated to {0}", Path.GetFileName(path));
            }

            return modFile;
        }

        /// <summary>
        /// Trampoline target for ModShardLauncher.ModFile::GetFile(string).
        /// Uses O(1) dictionary resolution (exact relative path first, then priority-ranked filename)
        /// and direct in-memory slicing (zero disk I/O, zero file locks, zero O(N^2) discard reads).
        /// </summary>
        public static byte[] GetFile(ModFile modFile, string name)
        {
            if (modFile == null)
                throw new ArgumentNullException(nameof(modFile));

            if (string.IsNullOrEmpty(name))
                throw new FileNotFoundException("File  not found in the packed sml.");

            if (ExtrasTable.TryGetValue(modFile, out ModFileExtras extras) && extras.RawBytes != null)
            {
                FileChunk chunk = ResolveChunkFast(extras, name);
                if (chunk == null)
                    throw new FileNotFoundException($"File {name} not found in the packed sml.");

                int srcPos = modFile.FileOffset + chunk.offset;
                if (srcPos < 0 || chunk.length < 0 || srcPos + chunk.length > extras.RawBytes.Length)
                    throw new InvalidDataException($"Chunk '{chunk.name}' range out of bounds in '{modFile.Name}'.");

                byte[] slice = new byte[chunk.length];
                Buffer.BlockCopy(extras.RawBytes, srcPos, slice, 0, chunk.length);
                return slice;
            }

            // Fallback path for any ModFile not created by ReadModFile.
            if (!modFile.isExisted)
                throw new FileNotFoundException("Mod file missing on disk: " + modFile.Path);

            FileChunk fallbackChunk = ResolveChunkLinear(modFile.Files, name);
            if (fallbackChunk == null)
                throw new FileNotFoundException($"File {name} not found in the packed sml.");

            using (var fs = new FileStream(modFile.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                long pos = (long)modFile.FileOffset + fallbackChunk.offset;
                if (pos < 0 || fallbackChunk.length < 0 || pos + fallbackChunk.length > fs.Length)
                    throw new InvalidDataException($"Chunk '{fallbackChunk.name}' range out of bounds in '{modFile.Name}'.");

                fs.Seek(pos, SeekOrigin.Begin);
                byte[] buf = new byte[fallbackChunk.length];
                fs.ReadExactly(buf, 0, buf.Length);
                return buf;
            }
        }

        public static byte[] GetFileBytes(ModFile modFile, string name, bool returnCopy)
        {
            return GetFile(modFile, name);
        }

        public static byte[] ReadFileChunkBytes(ModFile modFile, FileChunk chunk, bool returnCopy)
        {
            if (modFile == null) throw new ArgumentNullException(nameof(modFile));
            if (chunk == null) throw new ArgumentNullException(nameof(chunk));

            if (ExtrasTable.TryGetValue(modFile, out ModFileExtras extras) && extras.RawBytes != null)
            {
                int srcPos = modFile.FileOffset + chunk.offset;
                if (srcPos < 0 || chunk.length < 0 || srcPos + chunk.length > extras.RawBytes.Length)
                    throw new InvalidDataException($"Chunk '{chunk.name}' range out of bounds in '{modFile.Name}'.");

                byte[] slice = new byte[chunk.length];
                Buffer.BlockCopy(extras.RawBytes, srcPos, slice, 0, chunk.length);
                return slice;
            }

            if (!modFile.isExisted)
                throw new FileNotFoundException("Mod file missing on disk: " + modFile.Path);

            using (var fs = new FileStream(modFile.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                long pos = (long)modFile.FileOffset + chunk.offset;
                if (pos < 0 || chunk.length < 0 || pos + chunk.length > fs.Length)
                    throw new InvalidDataException($"Chunk '{chunk.name}' range out of bounds in '{modFile.Name}'.");

                fs.Seek(pos, SeekOrigin.Begin);
                byte[] buf = new byte[chunk.length];
                fs.ReadExactly(buf, 0, buf.Length);
                return buf;
            }
        }

        public static void EnsureChunkRangeReadable(ModFile modFile, FileChunk chunk)
        {
            if (modFile == null) throw new ArgumentNullException(nameof(modFile));
            if (chunk == null) throw new ArgumentNullException(nameof(chunk));

            if (ExtrasTable.TryGetValue(modFile, out ModFileExtras extras) && extras.RawBytes != null)
            {
                long pos = (long)modFile.FileOffset + chunk.offset;
                if (pos < 0 || chunk.length < 0 || pos + chunk.length > extras.RawBytes.Length)
                    throw new InvalidDataException($"Chunk '{chunk.name}' range out of bounds in '{modFile.Name}'.");
                return;
            }

            if (string.IsNullOrEmpty(modFile.Path) || !File.Exists(modFile.Path))
                throw new FileNotFoundException("Mod file missing on disk: " + modFile.Path);

            long fileLen = new FileInfo(modFile.Path).Length;
            long diskPos = (long)modFile.FileOffset + chunk.offset;
            if (diskPos < 0 || chunk.length < 0 || diskPos + chunk.length > fileLen)
                throw new InvalidDataException($"Chunk '{chunk.name}' range out of bounds in '{modFile.Name}'.");
        }

        public static bool FileExist(ModFile modFile, string name)
        {
            if (modFile == null || string.IsNullOrEmpty(name)) return false;
            if (ExtrasTable.TryGetValue(modFile, out ModFileExtras extras) && extras.RawBytes != null)
            {
                FileChunk chunk = ResolveChunkFast(extras, name);
                return chunk != null && chunk.length > 0;
            }

            FileChunk fallback = ResolveChunkLinear(modFile.Files, name);
            return fallback != null && fallback.length > 0;
        }

        public static string GetModFingerprint(ModFile modFile)
        {
            if (modFile == null) return string.Empty;
            if (ExtrasTable.TryGetValue(modFile, out ModFileExtras extras) && !string.IsNullOrEmpty(extras.Fingerprint))
                return extras.Fingerprint;

            if (!string.IsNullOrEmpty(modFile.Path) && File.Exists(modFile.Path))
            {
                using (var fs = new FileStream(modFile.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    return Convert.ToHexString(SHA256.HashData(fs));
                }
            }
            return modFile.Name ?? string.Empty;
        }

        public static IReadOnlyList<FileChunk> GetAudioFiles(ModFile modFile)
        {
            if (modFile != null && ExtrasTable.TryGetValue(modFile, out ModFileExtras extras))
                return extras.AudioFiles;
            return Array.Empty<FileChunk>();
        }

        public static IReadOnlyList<FileChunk> GetFontFiles(ModFile modFile)
        {
            if (modFile != null && ExtrasTable.TryGetValue(modFile, out ModFileExtras extras))
                return extras.FontFiles;
            return Array.Empty<FileChunk>();
        }

        public static IReadOnlyList<FileChunk> GetShaderFiles(ModFile modFile)
        {
            if (modFile != null && ExtrasTable.TryGetValue(modFile, out ModFileExtras extras))
                return extras.ShaderFiles;
            return Array.Empty<FileChunk>();
        }

        public static bool IsEnhanced6SectionMod(ModFile modFile)
        {
            return modFile != null && ExtrasTable.TryGetValue(modFile, out ModFileExtras extras) && extras.IsEnhanced6Section;
        }

        internal static bool TryGetRawBytes(ModFile modFile, out byte[] rawBytes)
        {
            if (modFile != null && ExtrasTable.TryGetValue(modFile, out ModFileExtras extras) && extras.RawBytes != null)
            {
                rawBytes = extras.RawBytes;
                return true;
            }
            rawBytes = null;
            return false;
        }

        private static Assembly LoadOrReuseModAssembly(
            string path,
            string modName,
            string fingerprint,
            byte[] rawBytes,
            int dllOffset,
            int dllLen)
        {
            string fullPath = Path.GetFullPath(path);
            if (AssemblyCache.TryGetValue(fullPath, out CachedModAssembly cached) &&
                string.Equals(cached.Fingerprint, fingerprint, StringComparison.Ordinal) &&
                cached.Assembly != null)
            {
                return cached.Assembly;
            }

            var newContext = new ModAssemblyLoadContext(modName);
            Assembly loaded;
            using (var ms = new MemoryStream(rawBytes, dllOffset, dllLen, writable: false))
            {
                loaded = newContext.LoadFromStream(ms);
            }

            var newEntry = new CachedModAssembly
            {
                Fingerprint = fingerprint,
                Assembly = loaded,
                Context = newContext
            };

            CachedModAssembly previous = null;
            AssemblyCache.AddOrUpdate(
                fullPath,
                newEntry,
                (_, old) =>
                {
                    previous = old;
                    return newEntry;
                });

            if (previous?.Context != null && !ReferenceEquals(previous.Context, newContext))
            {
                try
                {
                    previous.Context.Unload();
                }
                catch
                {
                    // Best-effort unload of superseded collectible ALC.
                }
            }

            return loaded;
        }

        private static bool TryReadSection(byte[] data, ref int cursor, out List<FileChunk> list)
        {
            list = null;
            if (cursor < 0 || cursor + 4 > data.Length)
                return false;

            int count = BitConverter.ToInt32(data, cursor);
            cursor += 4;
            if (count < 0 || count > 200000)
                return false;

            var result = new List<FileChunk>(count);
            for (int i = 0; i < count; i++)
            {
                if (cursor + 4 > data.Length)
                    return false;

                int nameLen = BitConverter.ToInt32(data, cursor);
                cursor += 4;
                if (nameLen < 0 || nameLen > 8192 || cursor + nameLen + 8 > data.Length)
                    return false;

                string name = Encoding.UTF8.GetString(data, cursor, nameLen);
                cursor += nameLen;

                int off = BitConverter.ToInt32(data, cursor);
                int len = BitConverter.ToInt32(data, cursor + 4);
                cursor += 8;

                if (off < 0 || len < 0)
                    return false;

                result.Add(new FileChunk
                {
                    name = name,
                    offset = off,
                    length = len
                });
            }

            list = result;
            return true;
        }

        private static long ComputeMaxEnd(params List<FileChunk>[] sections)
        {
            long maxEnd = 0;
            for (int s = 0; s < sections.Length; s++)
            {
                List<FileChunk> sec = sections[s];
                if (sec == null) continue;
                for (int i = 0; i < sec.Count; i++)
                {
                    FileChunk c = sec[i];
                    long end = (long)c.offset + c.length;
                    if (end > maxEnd) maxEnd = end;
                }
            }
            return maxEnd;
        }

        private static bool MatchesTail(
            byte[] data,
            long dataStart,
            long dataLen,
            bool requireMZ,
            out int dllOffset,
            out int dllLen)
        {
            dllOffset = 0;
            dllLen = 0;

            long tailPos = dataStart + dataLen;
            if (tailPos < dataStart || tailPos + 4L > data.Length)
                return false;

            int len = BitConverter.ToInt32(data, (int)tailPos);
            if (len <= 0)
                return false;

            if (tailPos + 4L + len != data.Length)
                return false;

            int off = (int)(tailPos + 4L);
            if (requireMZ)
            {
                if (len < 64) return false;
                if (data[off] != 0x4D || data[off + 1] != 0x5A)
                    return false;
            }

            dllOffset = off;
            dllLen = len;
            return true;
        }

        private static void ValidateChunkRanges(List<FileChunk> chunks, long maxPayload, string modName)
        {
            if (chunks == null) return;
            for (int i = 0; i < chunks.Count; i++)
            {
                FileChunk c = chunks[i];
                if (c.offset < 0 || c.length < 0 || (long)c.offset + c.length > maxPayload)
                {
                    throw new InvalidDataException(
                        $"Invalid chunk bounds '{c.name}' (offset={c.offset}, len={c.length}, payload={maxPayload}) in '{modName}'.");
                }
            }
        }

        private static string NormalizePath(string p)
        {
            return (p ?? string.Empty).Replace('/', '\\').TrimStart('\\');
        }

        private static int GetPathPriority(string normalizedPath, bool isExtraSection)
        {
            if (isExtraSection)
                return 3;

            string padded = "\\" + normalizedPath + "\\";
            for (int i = 0; i < PreferredDirectoryMarkers.Length; i++)
            {
                if (padded.IndexOf(PreferredDirectoryMarkers[i], StringComparison.OrdinalIgnoreCase) >= 0)
                    return 0;
            }

            for (int i = 0; i < DeprioritizedDirectoryMarkers.Length; i++)
            {
                if (padded.IndexOf(DeprioritizedDirectoryMarkers[i], StringComparison.OrdinalIgnoreCase) >= 0)
                    return 2;
            }

            return 1;
        }

        private static void BuildLookupMaps(List<FileChunk> files, ModFileExtras extras)
        {
            var rankByFileName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            void IndexList(List<FileChunk> list, bool isExtra)
            {
                if (list == null) return;
                for (int i = 0; i < list.Count; i++)
                {
                    FileChunk c = list[i];
                    if (c == null || string.IsNullOrEmpty(c.name)) continue;

                    string norm = NormalizePath(c.name);
                    if (!extras.ExactPathMap.ContainsKey(norm))
                        extras.ExactPathMap[norm] = c;

                    string fileName = Path.GetFileName(norm);
                    if (string.IsNullOrEmpty(fileName)) continue;

                    int rank = GetPathPriority(norm, isExtra);
                    if (!rankByFileName.TryGetValue(fileName, out int existingRank) || rank < existingRank)
                    {
                        rankByFileName[fileName] = rank;
                        extras.RankedFileNameMap[fileName] = c;
                    }
                }
            }

            IndexList(files, isExtra: false);
            IndexList(extras.AudioFiles, isExtra: true);
            IndexList(extras.FontFiles, isExtra: true);
            IndexList(extras.ShaderFiles, isExtra: true);
        }

        private static FileChunk ResolveChunkFast(ModFileExtras extras, string requestedName)
        {
            string norm = NormalizePath(requestedName);
            if (extras.ExactPathMap.TryGetValue(norm, out FileChunk exact))
                return exact;

            string fileName = Path.GetFileName(norm);
            if (!string.IsNullOrEmpty(fileName) && extras.RankedFileNameMap.TryGetValue(fileName, out FileChunk byName))
                return byName;

            return null;
        }

        private static FileChunk ResolveChunkLinear(List<FileChunk> files, string requestedName)
        {
            if (files == null) return null;

            string normReq = NormalizePath(requestedName);
            string reqFileName = Path.GetFileName(normReq);

            FileChunk bestFallback = null;
            int bestRank = int.MaxValue;

            for (int i = 0; i < files.Count; i++)
            {
                FileChunk c = files[i];
                if (c == null || string.IsNullOrEmpty(c.name)) continue;

                string norm = NormalizePath(c.name);
                if (string.Equals(norm, normReq, StringComparison.OrdinalIgnoreCase))
                    return c;

                if (!string.IsNullOrEmpty(reqFileName) &&
                    string.Equals(Path.GetFileName(norm), reqFileName, StringComparison.OrdinalIgnoreCase))
                {
                    int rank = GetPathPriority(norm, isExtraSection: false);
                    if (rank < bestRank)
                    {
                        bestRank = rank;
                        bestFallback = c;
                    }
                }
            }

            return bestFallback;
        }

        private static byte[] TryLoadIconBytes(ModFile modFile, ModFileExtras extras)
        {
            FileChunk iconChunk = null;
            string expected = NormalizePath(modFile.Name + "\\icon.png");
            if (!extras.ExactPathMap.TryGetValue(expected, out iconChunk))
            {
                for (int i = 0; i < modFile.Files.Count; i++)
                {
                    FileChunk c = modFile.Files[i];
                    if (c == null || string.IsNullOrEmpty(c.name)) continue;
                    string norm = NormalizePath(c.name);
                    if (string.Equals(Path.GetFileName(norm), "icon.png", StringComparison.OrdinalIgnoreCase))
                    {
                        int slashIdx = norm.IndexOf('\\');
                        int lastSlashIdx = norm.LastIndexOf('\\');
                        // Top-level "icon.png" or "<ModFolder>\icon.png"
                        if (slashIdx < 0 || slashIdx == lastSlashIdx)
                        {
                            iconChunk = c;
                            break;
                        }
                    }
                }
            }

            if (iconChunk == null || iconChunk.length <= 0)
                return null;

            int srcPos = modFile.FileOffset + iconChunk.offset;
            if (srcPos < 0 || srcPos + iconChunk.length > extras.RawBytes.Length)
                return null;

            byte[] result = new byte[iconChunk.length];
            Buffer.BlockCopy(extras.RawBytes, srcPos, result, 0, iconChunk.length);
            return result;
        }

        // =========================================================================
        // 3. LIGHTWEIGHT MSL-E RESOURCE LOADERS (AUDIO / FONT / SHADER)
        // =========================================================================

        /// <summary>
        /// Returns all .png FileChunks inside modFile.Files (MSL-E ModFile.TextureFiles parity).
        /// </summary>
        public static List<FileChunk> GetTextureFiles(ModFile modFile)
        {
            var result = new List<FileChunk>();
            if (modFile?.Files == null) return result;
            for (int i = 0; i < modFile.Files.Count; i++)
            {
                FileChunk c = modFile.Files[i];
                if (c != null && !string.IsNullOrEmpty(c.name) &&
                    c.name.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                {
                    result.Add(c);
                }
            }
            return result;
        }

        public static void MslELoadAudio(ModFile modFile) => LoadModExtraResources(modFile);
        public static void MslELoadFonts(ModFile modFile) => LoadModExtraResources(modFile);
        public static void MslELoadShaders(ModFile modFile) => LoadModExtraResources(modFile);

        /// <summary>
        /// Loads MSL-E 6-section Audio (s3), Font (s4), and Shader (s5) resources for a mod.
        /// O(1) zero-cost exit for mods without these sections, and idempotent per (UndertaleData, ModFile).
        /// </summary>
        public static void LoadModExtraResources(ModFile modFile)
        {
            if (modFile == null) return;
            if (!ExtrasTable.TryGetValue(modFile, out ModFileExtras extras))
                return;

            if (extras.AudioFiles.Count == 0 && extras.FontFiles.Count == 0 && extras.ShaderFiles.Count == 0)
                return;

            UndertaleData data = DataLoader.data;
            if (data != null)
            {
                HashSet<string> applied = LoadedExtraResourcesCache.GetValue(data, _ => new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                string key = $"{modFile.Name}:{extras.Fingerprint}";
                if (!applied.Add(key))
                    return;
            }

            if (extras.AudioFiles.Count > 0)
                LoadAudioFiles(modFile, extras.AudioFiles);

            if (extras.FontFiles.Count > 0)
                LoadFontFiles(modFile, extras.FontFiles);

            if (extras.ShaderFiles.Count > 0)
                LoadShaderFiles(modFile, extras.ShaderFiles);
        }

        private static void LoadAudioFiles(ModFile modFile, List<FileChunk> audioFiles)
        {
            UndertaleData data = DataLoader.data;
            if (data == null) return;

            Log.Information("Loading {0} audio files for mod {1}", audioFiles.Count, modFile.Name);
            foreach (FileChunk chunk in audioFiles)
            {
                try
                {
                    byte[] audioData = GetFile(modFile, chunk.name);
                    AddAudioToGame(data, chunk.name, audioData, modFile.Name);
                    Log.Information("Successfully loaded audio: {0}", chunk.name);
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Failed to load audio: {0}", chunk.name);
                }
            }
        }

        private static void AddAudioToGame(UndertaleData data, string audioPath, byte[] audioData, string modName)
        {
            string soundName = $"snd_{modName}_{Path.GetFileNameWithoutExtension(audioPath)}";
            string fileName = Path.GetFileName(audioPath);

            for (int i = 0; i < data.Sounds.Count; i++)
            {
                if (string.Equals(data.Sounds[i]?.Name?.Content, soundName, StringComparison.Ordinal))
                {
                    Log.Warning("Sound {0} already exists, skipping", soundName);
                    return;
                }
            }

            bool isOgg = string.Equals(Path.GetExtension(audioPath), ".ogg", StringComparison.OrdinalIgnoreCase);
            UndertaleSound.AudioEntryFlags flags = isOgg
                ? (UndertaleSound.AudioEntryFlags)102
                : (UndertaleSound.AudioEntryFlags)101;

            string targetGroupName = DetermineAudioGroupFromPath(audioPath);
            UndertaleAudioGroup targetGroup = null;
            int groupId = 0;
            int audioId = 0;
            UndertaleEmbeddedAudio embedded = new UndertaleEmbeddedAudio { Data = audioData };

            if (data.AudioGroups != null && data.AudioGroups.Count > 0)
            {
                for (int i = 0; i < data.AudioGroups.Count; i++)
                {
                    if (string.Equals(data.AudioGroups[i]?.Name?.Content, targetGroupName, StringComparison.Ordinal))
                    {
                        targetGroup = data.AudioGroups[i];
                        groupId = i;
                        break;
                    }
                }

                if (targetGroup == null)
                {
                    Log.Warning("Audio group '{0}' not found for '{1}', falling back to audiogroup_default.", targetGroupName, audioPath);
                    targetGroup = data.AudioGroups[0];
                    groupId = 0;
                }

                if (string.Equals(targetGroup.Name?.Content, "audiogroup_default", StringComparison.Ordinal))
                {
                    audioId = FindOrAddEmbeddedAudio(data, audioData, ref embedded);
                }
                else
                {
                    string dataPath = DataLoaderDataPathField?.GetValue(null) as string;
                    string gameDir = !string.IsNullOrEmpty(dataPath) ? Path.GetDirectoryName(dataPath) : null;
                    string groupFile = !string.IsNullOrEmpty(gameDir) ? Path.Combine(gameDir, $"audiogroup{groupId}.dat") : null;

                    if (!string.IsNullOrEmpty(groupFile) && File.Exists(groupFile))
                    {
                        UndertaleData groupData;
                        using (var rfs = new FileStream(groupFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                        {
                            groupData = UndertaleIO.Read(rfs);
                        }

                        int existingIdx = FindEmbeddedAudioIndex(groupData, audioData);
                        if (existingIdx >= 0)
                        {
                            audioId = existingIdx;
                            embedded = groupData.EmbeddedAudio[existingIdx];
                        }
                        else
                        {
                            groupData.EmbeddedAudio.Add(embedded);
                            audioId = groupData.EmbeddedAudio.Count - 1;
                            string tmpPath = groupFile + ".tmp";
                            using (var wfs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
                            {
                                UndertaleIO.Write(wfs, groupData);
                            }
                            File.Move(tmpPath, groupFile, overwrite: true);
                        }
                    }
                    else
                    {
                        Log.Warning("External audio group file '{0}' not found; embedding '{1}' in default group.", groupFile ?? "<null>", soundName);
                        targetGroup = data.AudioGroups[0];
                        groupId = 0;
                        audioId = FindOrAddEmbeddedAudio(data, audioData, ref embedded);
                    }
                }
            }
            else
            {
                audioId = FindOrAddEmbeddedAudio(data, audioData, ref embedded);
            }

            var sound = new UndertaleSound
            {
                Name = data.Strings.MakeString(soundName),
                Flags = flags,
                Type = data.Strings.MakeString(isOgg ? ".ogg" : ".wav"),
                File = data.Strings.MakeString(fileName),
                Effects = 0,
                Volume = 1.0f,
                Pitch = 1.0f,
                AudioID = audioId,
                AudioFile = embedded,
                AudioGroup = targetGroup,
                GroupID = groupId
            };
            data.Sounds.Add(sound);
        }

        private static int FindOrAddEmbeddedAudio(UndertaleData data, byte[] audioData, ref UndertaleEmbeddedAudio embedded)
        {
            int idx = FindEmbeddedAudioIndex(data, audioData);
            if (idx >= 0)
            {
                embedded = data.EmbeddedAudio[idx];
                return idx;
            }

            idx = data.EmbeddedAudio.Count;
            data.EmbeddedAudio.Add(embedded);
            return idx;
        }

        private static int FindEmbeddedAudioIndex(UndertaleData data, byte[] audioData)
        {
            if (data?.EmbeddedAudio == null || audioData == null) return -1;
            ReadOnlySpan<byte> target = audioData;
            for (int i = 0; i < data.EmbeddedAudio.Count; i++)
            {
                byte[] existing = data.EmbeddedAudio[i]?.Data;
                if (existing != null && existing.AsSpan().SequenceEqual(target))
                    return i;
            }
            return -1;
        }

        private static string DetermineAudioGroupFromPath(string path)
        {
            string lower = (path ?? string.Empty).ToLowerInvariant().Replace('\\', '/');
            if (lower.Contains("/voice/")) return "Voice";
            if (lower.Contains("/sfx/")) return "SFX";
            if (lower.Contains("/music/")) return "Back_music";
            if (lower.Contains("/ambience/")) return "Ambience";
            if (lower.Contains("/foley/")) return "Foley";
            if (lower.Contains("/special/")) return "Special";
            if (lower.Contains("/specialmusic/")) return "SpecialMusic";
            return "Voice";
        }

        private static void LoadFontFiles(ModFile modFile, List<FileChunk> fontFiles)
        {
            Log.Information("Loading {0} font files for mod {1}", fontFiles.Count, modFile.Name);
            string fontDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "StoneShard",
                "fonts");

            try
            {
                Directory.CreateDirectory(fontDir);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Failed to create StoneShard fonts directory '{0}'.", fontDir);
                return;
            }

            foreach (FileChunk chunk in fontFiles)
            {
                try
                {
                    byte[] bytes = GetFile(modFile, chunk.name);
                    string fileName = Path.GetFileName(chunk.name);
                    if (string.IsNullOrEmpty(fileName)) continue;

                    string dst = Path.Combine(fontDir, fileName);
                    bool isMainFont = false;
                    for (int i = 0; i < MainGameFontFiles.Length; i++)
                    {
                        if (string.Equals(MainGameFontFiles[i], fileName, StringComparison.OrdinalIgnoreCase))
                        {
                            isMainFont = true;
                            break;
                        }
                    }

                    if (isMainFont && File.Exists(dst))
                    {
                        string backup = dst + ".backup";
                        if (!File.Exists(backup))
                            File.Copy(dst, backup);
                    }

                    File.WriteAllBytes(dst, bytes);
                    Log.Information("Successfully processed font: {0}", fileName);
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Failed to load font: {0}", chunk.name);
                }
            }
        }

        private static void LoadShaderFiles(ModFile modFile, List<FileChunk> shaderFiles)
        {
            UndertaleData data = DataLoader.data;
            if (data == null) return;

            Log.Information("Loading {0} shader files from mod {1}", shaderFiles.Count, modFile.Name);

            var groups = new Dictionary<string, Dictionary<string, FileChunk>>(StringComparer.OrdinalIgnoreCase);
            foreach (FileChunk chunk in shaderFiles)
            {
                string[] parts = (chunk.name ?? string.Empty).Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2) continue;

                string shaderName = parts[parts.Length - 2];
                string fileName = parts[parts.Length - 1];
                if (!groups.TryGetValue(shaderName, out var filesMap))
                {
                    filesMap = new Dictionary<string, FileChunk>(StringComparer.OrdinalIgnoreCase);
                    groups[shaderName] = filesMap;
                }
                filesMap[fileName] = chunk;
            }

            foreach (var kv in groups)
            {
                string shaderName = kv.Key;
                var files = kv.Value;
                try
                {
                    string fullShaderName = shaderName.StartsWith("shd_", StringComparison.OrdinalIgnoreCase)
                        ? shaderName
                        : "shd_" + shaderName;

                    UndertaleShader shader = null;
                    for (int i = 0; i < data.Shaders.Count; i++)
                    {
                        if (string.Equals(data.Shaders[i]?.Name?.Content, fullShaderName, StringComparison.Ordinal))
                        {
                            shader = data.Shaders[i];
                            break;
                        }
                    }

                    bool isNew = shader == null;
                    if (isNew)
                    {
                        shader = new UndertaleShader
                        {
                            Name = data.Strings.MakeString(fullShaderName),
                            Type = UndertaleShader.ShaderType.GLSL_ES
                        };
                    }

                    if (TryReadShaderText(modFile, files, "Type.txt", out string typeText) &&
                        Enum.TryParse(typeText.Trim(), ignoreCase: true, out UndertaleShader.ShaderType parsedType))
                    {
                        shader.Type = parsedType;
                    }

                    string glslEsFrag = TryReadShaderText(modFile, files, "GLSL_ES_Fragment.txt", out string t1) ? t1 : string.Empty;
                    string glslEsVert = TryReadShaderText(modFile, files, "GLSL_ES_Vertex.txt", out string t2) ? t2 : string.Empty;
                    shader.GLSL_ES_Fragment = data.Strings.MakeString(glslEsFrag);
                    shader.GLSL_ES_Vertex = data.Strings.MakeString(glslEsVert);
                    shader.GLSL_Fragment = TryReadShaderText(modFile, files, "GLSL_Fragment.txt", out string t3)
                        ? data.Strings.MakeString(t3) : shader.GLSL_ES_Fragment;
                    shader.GLSL_Vertex = TryReadShaderText(modFile, files, "GLSL_Vertex.txt", out string t4)
                        ? data.Strings.MakeString(t4) : shader.GLSL_ES_Vertex;
                    if (TryReadShaderText(modFile, files, "HLSL9_Fragment.txt", out string t5))
                        shader.HLSL9_Fragment = data.Strings.MakeString(t5);
                    else if (isNew)
                        shader.HLSL9_Fragment = data.Strings.MakeString(string.Empty);
                    if (TryReadShaderText(modFile, files, "HLSL9_Vertex.txt", out string t6))
                        shader.HLSL9_Vertex = data.Strings.MakeString(t6);
                    else if (isNew)
                        shader.HLSL9_Vertex = data.Strings.MakeString(string.Empty);

                    ApplyRawShaderBin(modFile, files, "HLSL11_VertexData.bin", ref shader.HLSL11_VertexData);
                    ApplyRawShaderBin(modFile, files, "HLSL11_PixelData.bin", ref shader.HLSL11_PixelData);
                    ApplyRawShaderBin(modFile, files, "PSSL_VertexData.bin", ref shader.PSSL_VertexData);
                    ApplyRawShaderBin(modFile, files, "PSSL_PixelData.bin", ref shader.PSSL_PixelData);
                    ApplyRawShaderBin(modFile, files, "Cg_PSVita_VertexData.bin", ref shader.Cg_PSVita_VertexData);
                    ApplyRawShaderBin(modFile, files, "Cg_PSVita_PixelData.bin", ref shader.Cg_PSVita_PixelData);

                    if (TryReadShaderText(modFile, files, "VertexShaderAttributes.txt", out string attrsText))
                    {
                        shader.VertexShaderAttributes.Clear();
                        foreach (string rawLine in attrsText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            string attr = rawLine.Trim();
                            if (!string.IsNullOrEmpty(attr))
                            {
                                shader.VertexShaderAttributes.Add(new UndertaleShader.VertexShaderAttribute
                                {
                                    Name = data.Strings.MakeString(attr)
                                });
                            }
                        }
                    }

                    if (isNew)
                        data.Shaders.Add(shader);

                    Log.Information("Successfully processed shader: {0}", fullShaderName);
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Failed to load shader: {0}", shaderName);
                }
            }
        }

        private static bool TryReadShaderText(ModFile modFile, Dictionary<string, FileChunk> files, string key, out string text)
        {
            if (files.TryGetValue(key, out FileChunk chunk))
            {
                text = Encoding.UTF8.GetString(GetFile(modFile, chunk.name));
                return true;
            }
            text = null;
            return false;
        }

        private static void ApplyRawShaderBin(
            ModFile modFile,
            Dictionary<string, FileChunk> files,
            string key,
            ref UndertaleShader.UndertaleRawShaderData target)
        {
            if (!files.TryGetValue(key, out FileChunk chunk)) return;
            byte[] bin = GetFile(modFile, chunk.name);
            if (target == null) target = new UndertaleShader.UndertaleRawShaderData();
            target.Data = bin;
            target.IsNull = false;
        }

        public static UndertaleSound AddSoundFromBytes(
            string soundName,
            string audioFileName,
            byte[] audioData,
            float volume = 1f,
            float pitch = 1f,
            bool preload = false,
            string audioGroupName = "audiogroup_default")
        {
            if (string.IsNullOrWhiteSpace(soundName))
                throw new ArgumentException("Sound name cannot be empty.", nameof(soundName));
            if (string.IsNullOrWhiteSpace(audioFileName))
                throw new ArgumentException("Audio file name cannot be empty.", nameof(audioFileName));
            if (audioData == null || audioData.Length == 0)
                throw new ArgumentException("Audio data cannot be empty.", nameof(audioData));

            UndertaleData data = DataLoader.data
                ?? throw new InvalidOperationException("DataLoader.data is null when calling AddSoundFromBytes.");

            string groupName = string.IsNullOrWhiteSpace(audioGroupName) ? "audiogroup_default" : audioGroupName;
            UndertaleAudioGroup group = null;
            int groupId = -1;
            for (int i = 0; i < data.AudioGroups.Count; i++)
            {
                if (string.Equals(data.AudioGroups[i]?.Name?.Content, groupName, StringComparison.Ordinal))
                {
                    group = data.AudioGroups[i];
                    groupId = i;
                    break;
                }
            }
            if (group == null)
            {
                group = new UndertaleAudioGroup { Name = data.Strings.MakeString(groupName) };
                groupId = data.AudioGroups.Count;
                data.AudioGroups.Add(group);
            }

            byte[] copy = new byte[audioData.Length];
            Buffer.BlockCopy(audioData, 0, copy, 0, audioData.Length);

            var embedded = new UndertaleEmbeddedAudio
            {
                Name = data.Strings.MakeString(audioFileName),
                Data = copy
            };
            int audioId = data.EmbeddedAudio.Count;
            data.EmbeddedAudio.Add(embedded);

            string ext = Path.GetExtension(audioFileName);
            if (string.IsNullOrEmpty(ext)) ext = ".wav";
            ext = ext.ToLowerInvariant();

            var flags = ext == ".ogg"
                ? (UndertaleSound.AudioEntryFlags.IsEmbedded | UndertaleSound.AudioEntryFlags.IsCompressed | UndertaleSound.AudioEntryFlags.Regular)
                : (UndertaleSound.AudioEntryFlags.IsEmbedded | UndertaleSound.AudioEntryFlags.Regular);

            var sound = new UndertaleSound
            {
                Name = data.Strings.MakeString(soundName),
                Flags = flags,
                Type = data.Strings.MakeString(ext),
                File = data.Strings.MakeString(audioFileName),
                Effects = 0,
                Volume = volume,
                Preload = preload,
                Pitch = pitch,
                AudioGroup = group,
                AudioFile = embedded,
                AudioID = audioId,
                GroupID = groupId,
                AudioLength = 0f
            };
            data.Sounds.Add(sound);

            Log.Information("Successfully added sound {0} from embedded audio {1}", soundName, audioFileName);
            return sound;
        }

        public static UndertaleSound AddSoundFromFile(
            string soundName,
            string filePath,
            float volume = 1f,
            float pitch = 1f,
            bool preload = false,
            string audioGroupName = "audiogroup_default")
        {
            if (string.IsNullOrWhiteSpace(filePath))
                throw new ArgumentException("Audio file path cannot be empty.", nameof(filePath));
            byte[] bytes = File.ReadAllBytes(filePath);
            return AddSoundFromBytes(soundName, Path.GetFileName(filePath), bytes, volume, pitch, preload, audioGroupName);
        }

        public static UndertaleSound GetSound(string name)
        {
            UndertaleData data = DataLoader.data
                ?? throw new InvalidOperationException("DataLoader.data is null when calling GetSound.");
            UndertaleSound sound = MslFastIndex.ByName(data.Sounds, name, false);
            if (sound == null)
                throw new InvalidOperationException("Sequence contains no matching element: " + name);
            return sound;
        }
    }
}
