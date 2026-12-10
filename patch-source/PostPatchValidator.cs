using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using UndertaleModLib;
using UndertaleModLib.Models;

namespace MslWorkbench
{
    public sealed class ValidationBaseline
    {
        public int OriginalCodeCount;
        public int OriginalScriptCount;
        public int OriginalObjectCount;
        public int OriginalSpriteCount;
        public int OriginalTextureCount;
        public int OriginalTpagCount;
        public int OriginalRoomCount;
        public HashSet<string> BaselineCodeNames = new HashSet<string>(StringComparer.Ordinal);
        public HashSet<string> BaselineScriptNames = new HashSet<string>(StringComparer.Ordinal);
        public HashSet<string> BaselineObjectNames = new HashSet<string>(StringComparer.Ordinal);
        public Dictionary<string, TableColumnProfile> TableProfiles = new Dictionary<string, TableColumnProfile>(StringComparer.Ordinal);

        public static ValidationBaseline Capture(UndertaleData data)
        {
            var b = new ValidationBaseline();
            if (data == null) return b;
            b.OriginalCodeCount = data.Code != null ? data.Code.Count : 0;
            b.OriginalScriptCount = data.Scripts != null ? data.Scripts.Count : 0;
            b.OriginalObjectCount = data.GameObjects != null ? data.GameObjects.Count : 0;
            b.OriginalSpriteCount = data.Sprites != null ? data.Sprites.Count : 0;
            b.OriginalTextureCount = data.EmbeddedTextures != null ? data.EmbeddedTextures.Count : 0;
            b.OriginalTpagCount = data.TexturePageItems != null ? data.TexturePageItems.Count : 0;
            b.OriginalRoomCount = data.Rooms != null ? data.Rooms.Count : 0;

            if (data.Code != null)
            {
                for (int i = 0; i < data.Code.Count; i++)
                {
                    var name = data.Code[i]?.Name?.Content;
                    if (name != null) b.BaselineCodeNames.Add(name);
                }
            }
            if (data.Scripts != null)
            {
                for (int i = 0; i < data.Scripts.Count; i++)
                {
                    var name = data.Scripts[i]?.Name?.Content;
                    if (name != null) b.BaselineScriptNames.Add(name);
                }
            }
            if (data.GameObjects != null)
            {
                for (int i = 0; i < data.GameObjects.Count; i++)
                {
                    var name = data.GameObjects[i]?.Name?.Content;
                    if (name != null) b.BaselineObjectNames.Add(name);
                }
            }
            return b;
        }
    }

    public sealed class TableColumnProfile
    {
        public string TableName;
        public bool IsLocalizationTable;
        public int ExpectedColumns;
    }

    public sealed class ValidationReport
    {
        public bool Passed => Errors.Count == 0;
        public long ElapsedMs;
        public int AutoHealedCodeEntries;
        public List<string> Errors = new List<string>();
        public List<string> Warnings = new List<string>();

        public string BuildSummary()
        {
            var sb = new StringBuilder();
            sb.AppendFormat("Passed={0}, Errors={1}, Warnings={2}, AutoHealed={3}, Elapsed={4}ms",
                Passed, Errors.Count, Warnings.Count, AutoHealedCodeEntries, ElapsedMs);
            for (int i = 0; i < Math.Min(Errors.Count, 10); i++)
            {
                sb.AppendLine().Append("  [ERR] ").Append(Errors[i]);
            }
            if (Errors.Count > 10)
            {
                sb.AppendLine().AppendFormat("  ... (+{0} more errors)", Errors.Count - 10);
            }
            for (int i = 0; i < Math.Min(Warnings.Count, 5); i++)
            {
                sb.AppendLine().Append("  [WRN] ").Append(Warnings[i]);
            }
            return sb.ToString();
        }
    }

    public static class PostPatchValidator
    {
        private static readonly byte[][] MslSentinelBytes =
        {
            Encoding.ASCII.GetBytes("o_msl_log\0"),
            Encoding.ASCII.GetBytes("o_msl_timer\0"),
            Encoding.ASCII.GetBytes("o_ScriptEngine\0"),
            Encoding.ASCII.GetBytes("msl_always_true\0")
        };

        private static readonly string[] MslSentinelNames =
        {
            "o_msl_log",
            "o_msl_timer",
            "o_ScriptEngine",
            "msl_always_true"
        };

        private static readonly string[] RequiredChunks =
        {
            "GEN8", "STRG", "CODE", "VARI", "FUNC", "SCPT", "OBJT", "SPRT", "TPAG", "TXTR", "ROOM"
        };

        /// <summary>
        /// Fast (~5-15ms) positive sentinel scan of a data.win file's STRG chunk.
        /// Returns true if any known MSL injection marker is present (proving the file is already patched).
        /// Does NOT rely on outdated MD5 checksums, so newly updated official vanilla game files pass cleanly.
        /// </summary>
        public static bool ScanFileForMslSentinels(string dataWinPath, out List<string> foundSentinels)
        {
            foundSentinels = new List<string>();
            if (string.IsNullOrEmpty(dataWinPath) || !File.Exists(dataWinPath)) return false;

            using (var fs = new FileStream(dataWinPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var br = new BinaryReader(fs, Encoding.ASCII, leaveOpen: true))
            {
                if (fs.Length < 16) return false;
                var magic = br.ReadBytes(4);
                if (magic[0] != 'F' || magic[1] != 'O' || magic[2] != 'R' || magic[3] != 'M') return false;
                uint formSize = br.ReadUInt32();
                long formEnd = Math.Min(fs.Length, 8L + formSize);

                while (fs.Position + 8 <= formEnd)
                {
                    var tag = br.ReadBytes(4);
                    uint chunkSize = br.ReadUInt32();
                    long bodyStart = fs.Position;
                    long bodyEnd = bodyStart + chunkSize;
                    if (bodyEnd > formEnd) break;

                    if (tag[0] == 'S' && tag[1] == 'T' && tag[2] == 'R' && tag[3] == 'G')
                    {
                        // Stream-scan STRG chunk in 4MB overlapping windows so memory stays minimal.
                        const int chunkBufSize = 4 * 1024 * 1024;
                        const int overlap = 64;
                        byte[] buf = new byte[chunkBufSize + overlap];
                        int carry = 0;
                        long remaining = chunkSize;
                        bool[] matched = new bool[MslSentinelBytes.Length];

                        while (remaining > 0)
                        {
                            int toRead = (int)Math.Min(chunkBufSize, remaining);
                            int n = fs.Read(buf, carry, toRead);
                            if (n <= 0) break;
                            remaining -= n;
                            int total = carry + n;
                            var span = new ReadOnlySpan<byte>(buf, 0, total);

                            for (int s = 0; s < MslSentinelBytes.Length; s++)
                            {
                                if (!matched[s] && span.IndexOf(MslSentinelBytes[s]) >= 0)
                                {
                                    matched[s] = true;
                                    foundSentinels.Add(MslSentinelNames[s]);
                                }
                            }

                            if (foundSentinels.Count == MslSentinelBytes.Length) break;

                            if (total > overlap)
                            {
                                Buffer.BlockCopy(buf, total - overlap, buf, 0, overlap);
                                carry = overlap;
                            }
                            else
                            {
                                carry = total;
                            }
                        }
                        break;
                    }

                    fs.Position = bodyEnd;
                }
            }

            return foundSentinels.Count > 0;
        }

        /// <summary>
        /// Stage A: Pre-Write In-Memory Integrity Validator & Auto-Healer (target < 40ms).
        /// Enforces strict CODE parent-child contiguous adjacency (per UndertaleCode.SerializeBlobBefore
        /// which binds child entries to writer.LastBytecodeAddress), bytecode jump & symbol closure,
        /// asset reference closure, texture/UV integrity, and modified table column validation.
        /// </summary>
        public static ValidationReport ValidateInMemory(
            UndertaleData data,
            ValidationBaseline baseline = null,
            ISet<UndertaleCode> dirtyCodes = null,
            ISet<string> dirtyTables = null,
            bool autoHeal = true)
        {
            var sw = Stopwatch.StartNew();
            var report = new ValidationReport();

            if (data == null || data.FORM == null)
            {
                report.Errors.Add("UndertaleData or FORM chunk is null.");
                sw.Stop();
                report.ElapsedMs = sw.ElapsedMilliseconds;
                return report;
            }

            // A1: Strict CODE parent-child contiguous adjacency + auto-healer
            ValidateAndHealCodeAdjacency(data, report, autoHeal);

            // Build reference lookup sets once (O(N))
            var codeSet = new HashSet<UndertaleCode>(ReferenceEqualityComparer.Instance);
            if (data.Code != null)
            {
                for (int i = 0; i < data.Code.Count; i++)
                {
                    var c = data.Code[i];
                    if (c != null) codeSet.Add(c);
                }
            }

            // A2: Incremental bytecode jump boundary, symbol reference & duplicate name validation
            ValidateNewAndModifiedCode(data, baseline, dirtyCodes, report);

            // A3: Asset reference closure (Scripts, GlobalInitScripts, GameObjects, Rooms)
            ValidateAssetReferences(data, baseline, codeSet, report);

            // A4: EmbeddedTextures (TexData.Image) & TexturePageItems UV bounds
            ValidateTexturesAndTpag(data, baseline, report);

            // A5: Modified Stoneshard data/localization table column validation
            ValidateModifiedTables(data, baseline, dirtyTables, dirtyCodes, report);

            sw.Stop();
            report.ElapsedMs = sw.ElapsedMilliseconds;
            return report;
        }

        /// <summary>
        /// Enforces strict contiguous grouping: every child (ParentEntry != null) must immediately follow
        /// its own ParentEntry with NO intervening root entry (because UndertaleCode.SerializeBlobBefore
        /// sets child._bytecodeAbsoluteAddress = writer.LastBytecodeAddress!).
        /// </summary>
        public static int ValidateAndHealCodeAdjacency(UndertaleData data, ValidationReport report, bool autoHeal)
        {
            var codes = data.Code;
            if (codes == null || codes.Count == 0) return 0;

            var rootSet = new HashSet<UndertaleCode>(ReferenceEqualityComparer.Instance);
            for (int i = 0; i < codes.Count; i++)
            {
                var c = codes[i];
                if (c == null)
                {
                    report.Errors.Add($"CODE[{i}] is null.");
                    continue;
                }
                if (c.Name == null || string.IsNullOrEmpty(c.Name.Content))
                {
                    report.Errors.Add($"CODE[{i}] has null or empty Name.");
                }
                if (c.ParentEntry == null)
                {
                    rootSet.Add(c);
                }
            }

            bool needsReorder = false;
            int violationCount = 0;
            UndertaleCode lastRoot = null;

            for (int i = 0; i < codes.Count; i++)
            {
                var c = codes[i];
                if (c == null) continue;

                if (c.ParentEntry == null)
                {
                    lastRoot = c;
                    continue;
                }

                // Child entry checks
                if (c.ParentEntry.ParentEntry != null)
                {
                    report.Errors.Add($"CODE[{i}] '{c.Name?.Content}' has non-root ParentEntry '{c.ParentEntry.Name?.Content}' (nested parent chain).");
                    continue;
                }
                if (!rootSet.Contains(c.ParentEntry))
                {
                    report.Errors.Add($"CODE[{i}] '{c.Name?.Content}' has dangling ParentEntry '{c.ParentEntry.Name?.Content}' not present in data.Code.");
                    continue;
                }
                if (c.ParentEntry.Length > 0 && c.Offset > c.ParentEntry.Length)
                {
                    report.Errors.Add($"CODE[{i}] '{c.Name?.Content}' Offset ({c.Offset}) exceeds ParentEntry '{c.ParentEntry.Name?.Content}' Length ({c.ParentEntry.Length}).");
                }

                if (!ReferenceEquals(lastRoot, c.ParentEntry))
                {
                    needsReorder = true;
                    violationCount++;
                }
            }

            if (!needsReorder) return 0;

            if (!autoHeal)
            {
                report.Errors.Add($"CODE chunk has {violationCount} child entries violating strict ParentEntry adjacency (would corrupt LastBytecodeAddress on write).");
                return 0;
            }

            if (report.Errors.Count > 0)
            {
                // Do not hide dangling parent errors behind reorder.
                return 0;
            }

            // O(N) stable contiguous regrouping: preserve relative order of all roots,
            // and place each root's children immediately after it in their original relative order.
            var roots = new List<UndertaleCode>(rootSet.Count);
            var childrenByParent = new Dictionary<UndertaleCode, List<UndertaleCode>>(ReferenceEqualityComparer.Instance);

            for (int i = 0; i < codes.Count; i++)
            {
                var c = codes[i];
                if (c == null) continue;
                if (c.ParentEntry == null)
                {
                    roots.Add(c);
                }
                else
                {
                    if (!childrenByParent.TryGetValue(c.ParentEntry, out var list))
                    {
                        list = new List<UndertaleCode>();
                        childrenByParent[c.ParentEntry] = list;
                    }
                    list.Add(c);
                }
            }

            var reordered = new List<UndertaleCode>(codes.Count);
            for (int i = 0; i < roots.Count; i++)
            {
                var r = roots[i];
                reordered.Add(r);
                if (childrenByParent.TryGetValue(r, out var kids))
                {
                    if (r.ChildEntries != null)
                    {
                        r.ChildEntries.Clear();
                        for (int k = 0; k < kids.Count; k++)
                        {
                            r.ChildEntries.Add(kids[k]);
                        }
                    }
                    for (int k = 0; k < kids.Count; k++)
                    {
                        reordered.Add(kids[k]);
                    }
                }
            }

            codes.Clear();
            for (int i = 0; i < reordered.Count; i++)
            {
                codes.Add(reordered[i]);
            }

            report.AutoHealedCodeEntries = violationCount;
            report.Warnings.Add($"Auto-reordered {violationCount} CODE child entries to enforce strict ParentEntry adjacency.");
            return violationCount;
        }

        private static void ValidateNewAndModifiedCode(
            UndertaleData data,
            ValidationBaseline baseline,
            ISet<UndertaleCode> dirtyCodes,
            ValidationReport report)
        {
            var codes = data.Code;
            if (codes == null) return;

            // Check duplicate names among newly introduced entries (tolerant of any vanilla duplicates).
            var seenNewNames = new HashSet<string>(StringComparer.Ordinal);
            int origCount = baseline != null ? baseline.OriginalCodeCount : 0;
            for (int i = 0; i < codes.Count; i++)
            {
                var name = codes[i]?.Name?.Content;
                if (string.IsNullOrEmpty(name)) continue;
                if (baseline != null && baseline.BaselineCodeNames.Contains(name)) continue;
                if (!seenNewNames.Add(name))
                {
                    report.Warnings.Add($"Duplicate newly added CODE name detected: '{name}'.");
                }
            }

            // Collect candidate codes to deep-check bytecode (dirty set + tail new entries).
            var toCheck = new HashSet<UndertaleCode>(ReferenceEqualityComparer.Instance);
            if (dirtyCodes != null)
            {
                foreach (var c in dirtyCodes)
                {
                    if (c != null) toCheck.Add(c);
                }
            }
            if (baseline != null && codes.Count > origCount)
            {
                for (int i = origCount; i < codes.Count; i++)
                {
                    var c = codes[i];
                    if (c != null) toCheck.Add(c);
                }
            }

            if (toCheck.Count == 0) return;

            // Build symbol sets only when we actually have modified/new codes to inspect.
            var varSet = new HashSet<UndertaleVariable>(ReferenceEqualityComparer.Instance);
            if (data.Variables != null)
                for (int i = 0; i < data.Variables.Count; i++) varSet.Add(data.Variables[i]);

            var funcSet = new HashSet<UndertaleFunction>(ReferenceEqualityComparer.Instance);
            if (data.Functions != null)
                for (int i = 0; i < data.Functions.Count; i++) funcSet.Add(data.Functions[i]);

            var strSet = new HashSet<UndertaleString>(ReferenceEqualityComparer.Instance);
            if (data.Strings != null)
                for (int i = 0; i < data.Strings.Count; i++) strSet.Add(data.Strings[i]);

            var offsets = new HashSet<uint>();
            foreach (var code in toCheck)
            {
                if (code.ParentEntry != null) continue; // Bytecode lives on root entry
                var insList = code.Instructions;
                if (insList == null || insList.Count == 0) continue;

                offsets.Clear();
                uint pc = 0;
                for (int i = 0; i < insList.Count; i++)
                {
                    offsets.Add(pc);
                    pc += insList[i].CalculateInstructionSize() * 4u;
                }
                offsets.Add(pc); // Jump to exact end-of-code is valid in GML VM

                uint curPc = 0;
                for (int i = 0; i < insList.Count; i++)
                {
                    var ins = insList[i];
                    var kind = ins.Kind;
                    if (kind == UndertaleInstruction.Opcode.B ||
                        kind == UndertaleInstruction.Opcode.Bt ||
                        kind == UndertaleInstruction.Opcode.Bf ||
                        kind == UndertaleInstruction.Opcode.PushEnv)
                    {
                        long target = (long)curPc + (long)ins.JumpOffset * 4L;
                        if (target < 0 || target > pc || !offsets.Contains((uint)target))
                        {
                            report.Errors.Add($"CODE '{code.Name?.Content}' instruction #{i} ({kind}) has invalid JumpOffset {ins.JumpOffset} -> target byte {target} (codeLen={pc}).");
                            break;
                        }
                    }
                    else if (kind == UndertaleInstruction.Opcode.PopEnv && !ins.JumpOffsetPopenvExitMagic)
                    {
                        long target = (long)curPc + (long)ins.JumpOffset * 4L;
                        if (target < 0 || target > pc || !offsets.Contains((uint)target))
                        {
                            report.Errors.Add($"CODE '{code.Name?.Content}' instruction #{i} (PopEnv) has invalid JumpOffset {ins.JumpOffset} -> target byte {target} (codeLen={pc}).");
                            break;
                        }
                    }

                    // Validate resource pointers embedded in instruction (UndertaleModLib 0.6.1 API)
                    if (ins.Destination?.Target != null && !varSet.Contains(ins.Destination.Target))
                    {
                        report.Errors.Add($"CODE '{code.Name?.Content}' instruction #{i} Destination references unregistered UndertaleVariable '{ins.Destination.Target.Name?.Content}'.");
                        break;
                    }
                    if (ins.Function?.Target != null && !funcSet.Contains(ins.Function.Target))
                    {
                        report.Errors.Add($"CODE '{code.Name?.Content}' instruction #{i} Function references unregistered UndertaleFunction '{ins.Function.Target.Name?.Content}'.");
                        break;
                    }
                    if (ins.Value is UndertaleInstruction.Reference<UndertaleVariable> varRef && varRef.Target != null && !varSet.Contains(varRef.Target))
                    {
                        report.Errors.Add($"CODE '{code.Name?.Content}' instruction #{i} Value references unregistered UndertaleVariable '{varRef.Target.Name?.Content}'.");
                        break;
                    }
                    if (ins.Value is UndertaleInstruction.Reference<UndertaleFunction> funcRef && funcRef.Target != null && !funcSet.Contains(funcRef.Target))
                    {
                        report.Errors.Add($"CODE '{code.Name?.Content}' instruction #{i} Value references unregistered UndertaleFunction '{funcRef.Target.Name?.Content}'.");
                        break;
                    }
                    if (ins.Value is UndertaleResourceById<UndertaleString, UndertaleChunkSTRG> strRef && strRef.Resource != null && !strSet.Contains(strRef.Resource))
                    {
                        report.Errors.Add($"CODE '{code.Name?.Content}' instruction #{i} Value references unregistered UndertaleString.");
                        break;
                    }

                    curPc += ins.CalculateInstructionSize() * 4u;
                }
            }
        }

        private static void ValidateAssetReferences(
            UndertaleData data,
            ValidationBaseline baseline,
            HashSet<UndertaleCode> codeSet,
            ValidationReport report)
        {
            if (data.Scripts != null)
            {
                for (int i = 0; i < data.Scripts.Count; i++)
                {
                    var s = data.Scripts[i];
                    if (s == null)
                    {
                        report.Errors.Add($"SCPT[{i}] is null.");
                        continue;
                    }
                    if (s.Code != null && !codeSet.Contains(s.Code))
                    {
                        report.Errors.Add($"Script '{s.Name?.Content}' references dangling UndertaleCode '{s.Code.Name?.Content}'.");
                    }
                }
            }

            var globalInitSet = new HashSet<UndertaleCode>(ReferenceEqualityComparer.Instance);
            if (data.GlobalInitScripts != null)
            {
                for (int i = 0; i < data.GlobalInitScripts.Count; i++)
                {
                    var g = data.GlobalInitScripts[i];
                    if (g == null || g.Code == null)
                    {
                        report.Errors.Add($"GLOB[{i}] has null Code.");
                        continue;
                    }
                    if (!codeSet.Contains(g.Code))
                    {
                        report.Errors.Add($"GLOB[{i}] references dangling UndertaleCode '{g.Code.Name?.Content}'.");
                        continue;
                    }
                    globalInitSet.Add(g.Code);
                }
            }

            // Warn if any newly added top-level gml_GlobalScript_* is missing from GlobalInitScripts
            if (baseline != null && data.Code != null)
            {
                for (int i = 0; i < data.Code.Count; i++)
                {
                    var c = data.Code[i];
                    var name = c?.Name?.Content;
                    if (c == null || c.ParentEntry != null || name == null) continue;
                    if (name.StartsWith("gml_GlobalScript_", StringComparison.Ordinal) &&
                        !baseline.BaselineCodeNames.Contains(name) &&
                        !globalInitSet.Contains(c))
                    {
                        report.Warnings.Add($"Newly added global script '{name}' is not registered in GlobalInitScripts.");
                    }
                }
            }

            var spriteSet = new HashSet<UndertaleSprite>(ReferenceEqualityComparer.Instance);
            if (data.Sprites != null)
                for (int i = 0; i < data.Sprites.Count; i++) spriteSet.Add(data.Sprites[i]);

            var objSet = new HashSet<UndertaleGameObject>(ReferenceEqualityComparer.Instance);
            if (data.GameObjects != null)
            {
                for (int i = 0; i < data.GameObjects.Count; i++)
                {
                    var obj = data.GameObjects[i];
                    if (obj == null)
                    {
                        report.Errors.Add($"OBJT[{i}] is null.");
                        continue;
                    }
                    objSet.Add(obj);
                    if (obj.Sprite != null && !spriteSet.Contains(obj.Sprite))
                    {
                        report.Errors.Add($"GameObject '{obj.Name?.Content}' references dangling Sprite '{obj.Sprite.Name?.Content}'.");
                    }
                    if (obj.Events != null)
                    {
                        for (int e = 0; e < obj.Events.Count; e++)
                        {
                            var evList = obj.Events[e];
                            if (evList == null) continue;
                            for (int j = 0; j < evList.Count; j++)
                            {
                                var acts = evList[j]?.Actions;
                                if (acts == null) continue;
                                for (int a = 0; a < acts.Count; a++)
                                {
                                    var cid = acts[a]?.CodeId;
                                    if (cid != null && !codeSet.Contains(cid))
                                    {
                                        report.Errors.Add($"GameObject '{obj.Name?.Content}' event[{e}] references dangling UndertaleCode '{cid.Name?.Content}'.");
                                    }
                                }
                            }
                        }
                    }
                }
            }

            if (data.Rooms != null)
            {
                int origRooms = baseline != null ? baseline.OriginalRoomCount : 0;
                var seenNewInstanceIds = new HashSet<uint>();
                for (int r = 0; r < data.Rooms.Count; r++)
                {
                    var room = data.Rooms[r];
                    if (room?.GameObjects == null) continue;
                    bool isNewRoom = r >= origRooms;
                    for (int i = 0; i < room.GameObjects.Count; i++)
                    {
                        var inst = room.GameObjects[i];
                        if (inst == null) continue;
                        if (inst.ObjectDefinition != null && !objSet.Contains(inst.ObjectDefinition))
                        {
                            report.Errors.Add($"Room '{room.Name?.Content}' instance {inst.InstanceID} references dangling ObjectDefinition '{inst.ObjectDefinition.Name?.Content}'.");
                        }
                        if (isNewRoom && inst.InstanceID != 0 && !seenNewInstanceIds.Add(inst.InstanceID))
                        {
                            report.Warnings.Add($"Duplicate Room GameObject InstanceID {inst.InstanceID} in newly added room '{room.Name?.Content}'.");
                        }
                    }
                }
            }
        }

        private static void ValidateTexturesAndTpag(
            UndertaleData data,
            ValidationBaseline baseline,
            ValidationReport report)
        {
            var texSet = new HashSet<UndertaleEmbeddedTexture>(ReferenceEqualityComparer.Instance);
            if (data.EmbeddedTextures != null)
            {
                for (int i = 0; i < data.EmbeddedTextures.Count; i++)
                {
                    var tex = data.EmbeddedTextures[i];
                    if (tex == null)
                    {
                        report.Errors.Add($"TXTR[{i}] is null.");
                        continue;
                    }
                    texSet.Add(tex);
                    var td = tex.TextureData;
                    if (td == null || td.Image == null || td.Width <= 0 || td.Height <= 0)
                    {
                        report.Errors.Add($"TXTR[{i}] '{tex.Name?.Content}' has empty or invalid TextureData.Image (W={td?.Width ?? 0}, H={td?.Height ?? 0}).");
                    }
                }
            }

            if (data.TexturePageItems != null)
            {
                int startIdx = baseline != null ? baseline.OriginalTpagCount : 0;
                // Only validate newly added TPAG entries (avoids scanning 155,117 vanilla TPAGs every run, cutting Stage A by ~120ms!)
                for (int i = startIdx; i < data.TexturePageItems.Count; i++)
                {
                    var item = data.TexturePageItems[i];
                    if (item == null)
                    {
                        report.Errors.Add($"TPAG[{i}] is null.");
                        continue;
                    }
                    if (item.TexturePage == null || !texSet.Contains(item.TexturePage))
                    {
                        report.Errors.Add($"TPAG[{i}] '{item.Name?.Content}' has null or dangling TexturePage.");
                        continue;
                    }
                    var td = item.TexturePage.TextureData;
                    if (item.SourceWidth == 0 || item.SourceHeight == 0 || item.TargetWidth == 0 || item.TargetHeight == 0)
                    {
                        report.Errors.Add($"Newly added TPAG[{i}] '{item.Name?.Content}' has zero dimension (src={item.SourceWidth}x{item.SourceHeight}, tgt={item.TargetWidth}x{item.TargetHeight}).");
                    }
                    else if (td != null && (item.SourceX + item.SourceWidth > td.Width || item.SourceY + item.SourceHeight > td.Height))
                    {
                        report.Errors.Add($"Newly added TPAG[{i}] '{item.Name?.Content}' UV rect ({item.SourceX},{item.SourceY} {item.SourceWidth}x{item.SourceHeight}) exceeds page bounds ({td.Width}x{td.Height}).");
                    }
                }
            }
        }

        private static void ValidateModifiedTables(
            UndertaleData data,
            ValidationBaseline baseline,
            ISet<string> dirtyTables,
            ISet<UndertaleCode> dirtyCodes,
            ValidationReport report)
        {
            var tableCodes = new List<UndertaleCode>();
            if (dirtyTables != null && dirtyTables.Count > 0 && data.Code != null)
            {
                for (int i = 0; i < data.Code.Count; i++)
                {
                    var c = data.Code[i];
                    var name = c?.Name?.Content;
                    if (name != null && dirtyTables.Contains(name))
                    {
                        tableCodes.Add(c);
                    }
                }
            }
            else if (dirtyCodes != null && dirtyCodes.Count > 0)
            {
                foreach (var c in dirtyCodes)
                {
                    var name = c?.Name?.Content;
                    if (name != null && name.StartsWith("gml_GlobalScript_table_", StringComparison.Ordinal))
                    {
                        tableCodes.Add(c);
                    }
                }
            }

            if (tableCodes.Count == 0) return;

            for (int t = 0; t < tableCodes.Count; t++)
            {
                var code = tableCodes[t];
                var tableName = code.Name?.Content ?? "";
                var rows = ExtractStringTableRowsFromBytecode(code);
                if (rows == null || rows.Count == 0) continue;

                // Determine column count distribution (ignore blank/comment lines).
                var colHistogram = new Dictionary<int, int>();
                int maxCols = 0;
                for (int r = 0; r < rows.Count; r++)
                {
                    var line = rows[r];
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    int cols = CountSemicolons(line) + 1;
                    if (cols < 2) continue;
                    colHistogram[cols] = colHistogram.TryGetValue(cols, out int cnt) ? cnt + 1 : 1;
                    if (cols > maxCols) maxCols = cols;
                }
                if (colHistogram.Count == 0) continue;

                int modalCols = 0;
                int modalFreq = -1;
                foreach (var kv in colHistogram)
                {
                    if (kv.Value > modalFreq)
                    {
                        modalFreq = kv.Value;
                        modalCols = kv.Key;
                    }
                }

                bool isLocTable = tableName.IndexOf("_text", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                  tableName.IndexOf("_lines", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                  tableName.IndexOf("equipment", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                  tableName.IndexOf("items", StringComparison.OrdinalIgnoreCase) >= 0 &&
                                  tableName.IndexOf("stats", StringComparison.OrdinalIgnoreCase) < 0 &&
                                  modalCols >= 13 && modalCols <= 15;

                int mismatched = 0;
                string firstSample = null;
                for (int r = 0; r < rows.Count; r++)
                {
                    var line = rows[r];
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    int cols = CountSemicolons(line) + 1;
                    if (cols == 1) continue; // section marker / single-column sentinel

                    if (isLocTable)
                    {
                        // Localization tables in Stoneshard require at least 13 columns (id + 12 languages).
                        if (cols < 13)
                        {
                            mismatched++;
                            if (firstSample == null)
                                firstSample = $"row #{r} has {cols} cols (expected >=13): \"{Truncate(line, 60)}\"";
                        }
                    }
                    else if (modalCols >= 4 && cols != modalCols)
                    {
                        // Structural table: allow pure section-header rows whose only non-empty cell is col 0
                        if (IsPureSectionHeaderRow(line)) continue;
                        mismatched++;
                        if (firstSample == null)
                            firstSample = $"row #{r} has {cols} cols (expected {modalCols}): \"{Truncate(line, 60)}\"";
                    }
                }

                if (mismatched > 0)
                {
                    report.Warnings.Add($"Table '{tableName}' has {mismatched} column-count anomalies ({firstSample}).");
                }
            }
        }

        private static List<string> ExtractStringTableRowsFromBytecode(UndertaleCode code)
        {
            if (code?.Instructions == null || code.Instructions.Count == 0) return null;
            var result = new List<string>();
            for (int i = 0; i < code.Instructions.Count; i++)
            {
                var ins = code.Instructions[i];
                if (ins.Kind == UndertaleInstruction.Opcode.Push &&
                    ins.Type1 == UndertaleInstruction.DataType.String &&
                    ins.Value is UndertaleResourceById<UndertaleString, UndertaleChunkSTRG> strRef &&
                    strRef.Resource?.Content != null)
                {
                    result.Add(strRef.Resource.Content);
                }
            }
            return result;
        }

        private static int CountSemicolons(string s)
        {
            int c = 0;
            for (int i = 0; i < s.Length; i++) if (s[i] == ';') c++;
            return c;
        }

        private static bool IsPureSectionHeaderRow(string line)
        {
            int firstSemi = line.IndexOf(';');
            if (firstSemi < 0) return true;
            for (int i = firstSemi + 1; i < line.Length; i++)
            {
                char ch = line[i];
                if (ch != ';' && ch != ' ' && ch != '\t' && ch != '\r' && ch != '\n') return false;
            }
            return true;
        }

        private static string Truncate(string s, int maxLen)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var clean = s.Replace("\r", "\\r").Replace("\n", "\\n");
            return clean.Length <= maxLen ? clean : clean.Substring(0, maxLen) + "...";
        }

        /// <summary>
        /// Stage B: Post-Write Binary Smoke Validator (target < 15ms) executed on tempPath BEFORE File.Replace.
        /// Validates IFF FORM header, all required chunk boundaries, and deep-scans the entire CODE directory
        /// table (~34,000 x 20B) to guarantee zero bcAbs=0 / out-of-range bytecode pointers or truncated writes.
        /// </summary>
        public static ValidationReport ValidateWrittenBinary(string tempDataWinPath)
        {
            var sw = Stopwatch.StartNew();
            var report = new ValidationReport();

            if (string.IsNullOrEmpty(tempDataWinPath) || !File.Exists(tempDataWinPath))
            {
                report.Errors.Add("Temporary output file does not exist: " + tempDataWinPath);
                sw.Stop();
                report.ElapsedMs = sw.ElapsedMilliseconds;
                return report;
            }

            try
            {
                using (var fs = new FileStream(tempDataWinPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536))
                using (var br = new BinaryReader(fs, Encoding.ASCII, leaveOpen: true))
                {
                    long fileLen = fs.Length;
                    if (fileLen < 16)
                    {
                        report.Errors.Add($"Output file too small ({fileLen} bytes).");
                        sw.Stop();
                        report.ElapsedMs = sw.ElapsedMilliseconds;
                        return report;
                    }

                    string formMagic = Encoding.ASCII.GetString(br.ReadBytes(4));
                    if (formMagic != "FORM")
                    {
                        report.Errors.Add($"Invalid IFF magic '{formMagic}' (expected 'FORM').");
                        sw.Stop();
                        report.ElapsedMs = sw.ElapsedMilliseconds;
                        return report;
                    }

                    uint formSize = br.ReadUInt32();
                    if (8L + formSize != fileLen)
                    {
                        report.Errors.Add($"FORM size mismatch: header says {8L + formSize} bytes, actual file is {fileLen} bytes.");
                    }

                    var chunks = new Dictionary<string, (long BodyStart, long BodyEnd)>(StringComparer.Ordinal);
                    long formEnd = Math.Min(fileLen, 8L + formSize);
                    while (fs.Position + 8 <= formEnd)
                    {
                        string tag = Encoding.ASCII.GetString(br.ReadBytes(4));
                        uint chunkSize = br.ReadUInt32();
                        long bodyStart = fs.Position;
                        long bodyEnd = bodyStart + chunkSize;
                        if (bodyEnd > formEnd)
                        {
                            report.Errors.Add($"Chunk '{tag}' overruns FORM boundary (end={bodyEnd}, formEnd={formEnd}).");
                            break;
                        }
                        chunks[tag] = (bodyStart, bodyEnd);
                        fs.Position = bodyEnd;
                    }

                    for (int i = 0; i < RequiredChunks.Length; i++)
                    {
                        if (!chunks.ContainsKey(RequiredChunks[i]))
                        {
                            report.Errors.Add($"Required IFF chunk '{RequiredChunks[i]}' is missing.");
                        }
                    }

                    if (report.Errors.Count == 0 &&
                        chunks.TryGetValue("CODE", out var codeRange) &&
                        chunks.TryGetValue("STRG", out var strgRange))
                    {
                        // Deep-scan CODE directory table in binary
                        fs.Position = codeRange.BodyStart;
                        uint codeCount = br.ReadUInt32();
                        long ptrTableBytes = (long)codeCount * 4L;
                        if (codeRange.BodyStart + 4L + ptrTableBytes > codeRange.BodyEnd)
                        {
                            report.Errors.Add($"CODE count ({codeCount}) pointer table exceeds CODE chunk size.");
                        }
                        else
                        {
                            byte[] ptrBuf = br.ReadBytes((int)ptrTableBytes);
                            int badEntries = 0;

                            // Buffer read for contiguous 20-byte headers when entries are sequential
                            // Fall back to direct seek for safety (still < 5ms for 34k entries via 64KB FileStream buffer).
                            for (int i = 0; i < codeCount; i++)
                            {
                                uint entryPos = BitConverter.ToUInt32(ptrBuf, i * 4);
                                if (entryPos < codeRange.BodyStart || (long)entryPos + 20L > codeRange.BodyEnd)
                                {
                                    report.Errors.Add($"CODE[{i}] entry pointer 0x{entryPos:X8} outside CODE chunk [0x{codeRange.BodyStart:X8}, 0x{codeRange.BodyEnd:X8}).");
                                    if (++badEntries >= 10) break;
                                    continue;
                                }

                                if (fs.Position != entryPos) fs.Position = entryPos;
                                uint namePtr = br.ReadUInt32();
                                uint length = br.ReadUInt32();
                                ushort localsCount = br.ReadUInt16();
                                ushort argsAndFlags = br.ReadUInt16();
                                int relOffset = br.ReadInt32();
                                uint offset = br.ReadUInt32();

                                if (namePtr < strgRange.BodyStart || namePtr >= strgRange.BodyEnd)
                                {
                                    report.Errors.Add($"CODE[{i}] namePtr 0x{namePtr:X8} outside STRG chunk [0x{strgRange.BodyStart:X8}, 0x{strgRange.BodyEnd:X8}).");
                                    if (++badEntries >= 10) break;
                                    continue;
                                }

                                long bcAbs = (long)entryPos + 12L + (long)relOffset;
                                if (bcAbs <= 0 || bcAbs < codeRange.BodyStart || bcAbs > codeRange.BodyEnd)
                                {
                                    report.Errors.Add($"CODE[{i}] corrupted bytecode absolute address 0x{bcAbs:X8} (rel={relOffset}, len={length}, off={offset}) outside CODE chunk!");
                                    if (++badEntries >= 10) break;
                                    continue;
                                }

                                if (length > (ulong)(codeRange.BodyEnd - bcAbs))
                                {
                                    report.Errors.Add($"CODE[{i}] bytecode length {length} at 0x{bcAbs:X8} overruns CODE chunk end 0x{codeRange.BodyEnd:X8}!");
                                    if (++badEntries >= 10) break;
                                    continue;
                                }

                                if (offset > length)
                                {
                                    report.Errors.Add($"CODE[{i}] child bytecode offset {offset} exceeds length {length}!");
                                    if (++badEntries >= 10) break;
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                report.Errors.Add("Binary validation exception: " + ex.Message);
            }

            sw.Stop();
            report.ElapsedMs = sw.ElapsedMilliseconds;
            return report;
        }
    }
}
