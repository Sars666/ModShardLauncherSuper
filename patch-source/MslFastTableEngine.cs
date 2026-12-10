using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using ModShardLauncher;
using Newtonsoft.Json;
using Serilog;
using UndertaleModLib;
using UndertaleModLib.Decompiler;
using UndertaleModLib.Models;

namespace MslWorkbench
{
    /// <summary>
    /// L1 Direct-Bytecode Table Engine for ModLoader.GetTable / ModLoader.SetTable.
    /// Reads and writes GMS 2.3+ gml_GlobalScript_table_* string arrays directly in bytecode
    /// (~0.06ms - 0.3ms vs 150ms - 600ms decompile+JSON+recompile), with strict structural
    /// validation and automatic fallback to stock decompile/compile for any non-standard table.
    /// </summary>
    public static class MslFastTableEngine
    {
        public static bool EnableDirectBytecode = true;
        public static bool VerboseTableLogging = false;

        private static readonly Regex s_getTableRegex = new Regex(@"return (\[.*\])", RegexOptions.Compiled);
        private static readonly Regex s_setTableRegex = new Regex(@"\[.*\]", RegexOptions.Compiled);

        /// <summary>
        /// Trampoline target for ModShardLauncher.ModLoader.GetTable(string name)
        /// </summary>
        public static List<string> GetTable(string name)
        {
            try
            {
                var data = DataLoader.data;
                var code = MslFastIndex.ByName(data.Code, name, false);
                if (code == null)
                {
                    throw new InvalidOperationException("Sequence contains no matching element: " + name);
                }

                List<string> result;
                if (EnableDirectBytecode &&
                    TryValidateStringArrayTable(code, out int firstPushIdx, out int arrayCallIdx, out _, out int rowCount))
                {
                    result = new List<string>(rowCount);
                    var ins = code.Instructions;
                    // GMS 2.3 pushes array elements onto the stack in REVERSE order (rows[N-1] .. rows[0])
                    // so @@NewGMLArray@@ pops rows[0] first! Therefore we read backwards from arrayCallIdx - 2 down to firstPushIdx.
                    for (int idx = arrayCallIdx - 2; idx >= firstPushIdx; idx -= 2)
                    {
                        var strRef = (UndertaleResourceById<UndertaleString, UndertaleChunkSTRG>)ins[idx].Value;
                        result.Add(strRef.Resource != null ? strRef.Resource.Content : string.Empty);
                    }
                }
                else
                {
                    result = FallbackGetTable(code);
                }

                if (VerboseTableLogging)
                {
                    Log.Information(string.Format("Get table: {0}", name));
                }
                return result;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Something went wrong");
                throw;
            }
        }

        /// <summary>
        /// Trampoline target for ModShardLauncher.ModLoader.SetTable(List&lt;string&gt; table, string name)
        /// </summary>
        public static void SetTable(List<string> table, string name)
        {
            try
            {
                var data = DataLoader.data;
                var code = MslFastIndex.ByName(data.Code, name, false);
                if (code == null)
                {
                    throw new InvalidOperationException("Sequence contains no matching element: " + name);
                }

                if (EnableDirectBytecode &&
                    table != null &&
                    table.Count <= ushort.MaxValue &&
                    TryValidateStringArrayTable(code, out int firstPushIdx, out int arrayCallIdx, out int epilogueIdx, out _))
                {
                    ApplyDirectBytecodeSetTable(data, code, table, firstPushIdx, arrayCallIdx, epilogueIdx, name);
                }
                else
                {
                    FallbackSetTable(data, code, table, name);
                }

                if (VerboseTableLogging)
                {
                    Log.Information(string.Format("Successfully set table: {0}", name));
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Something went wrong");
                throw;
            }
        }

        /// <summary>
        /// Strictly validates that <paramref name="code"/> matches the exact GMS 2.3+ string-array table bytecode pattern:
        ///   [0] b &lt;epilogue&gt;
        ///   [1..firstPushIdx-1] optional push.i + setowner.e (0 or 2 instructions)
        ///   [firstPushIdx..arrayCallIdx-1] N pairs of (push.s &lt;UndertaleString&gt;, conv.s.v)
        ///   [arrayCallIdx] call.i @@NewGMLArray@@(argc=N)
        ///   [arrayCallIdx+1] ret.v
        ///   [arrayCallIdx+2] exit.i
        ///   [epilogueIdx..end] method binding epilogue
        /// </summary>
        public static bool TryValidateStringArrayTable(
            UndertaleCode code,
            out int firstPushIdx,
            out int arrayCallIdx,
            out int epilogueIdx,
            out int rowCount)
        {
            firstPushIdx = 0;
            arrayCallIdx = 0;
            epilogueIdx = 0;
            rowCount = 0;

            if (code == null || code.ParentEntry != null || code.Instructions == null) return false;
            var ins = code.Instructions;
            int total = ins.Count;
            if (total < 6) return false;

            // [0] must be unconditional branch jumping over body to epilogue.
            var branch = ins[0];
            if (branch.Kind != UndertaleInstruction.Opcode.B) return false;

            long targetAddrLong = (long)branch.Address + branch.JumpOffset;
            if (targetAddrLong <= 0) return false;
            uint targetAddr = (uint)targetAddrLong;

            // Locate epilogue instruction matching targetAddr.
            // Typically epilogue is the last ~9 instructions; scan backwards from end for O(1) hit!
            epilogueIdx = -1;
            for (int i = total - 1; i >= 4; i--)
            {
                if (ins[i].Address == targetAddr)
                {
                    epilogueIdx = i;
                    break;
                }
                if (ins[i].Address < targetAddr) break;
            }

            if (epilogueIdx < 4) return false;

            // Check tail of function body right before epilogue:
            // [epilogueIdx - 3] = call.i @@NewGMLArray@@(argc=N)
            // [epilogueIdx - 2] = ret.v
            // [epilogueIdx - 1] = exit.i
            arrayCallIdx = epilogueIdx - 3;
            if (ins[epilogueIdx - 1].Kind != UndertaleInstruction.Opcode.Exit) return false;
            if (ins[epilogueIdx - 2].Kind != UndertaleInstruction.Opcode.Ret) return false;

            var callInst = ins[arrayCallIdx];
            if (callInst.Kind != UndertaleInstruction.Opcode.Call) return false;
            if (callInst.Function?.Target?.Name?.Content != "@@NewGMLArray@@") return false;

            rowCount = callInst.ArgumentsCount;
            firstPushIdx = arrayCallIdx - (rowCount * 2);

            // Allow either no prefix (firstPushIdx == 1) or [1] push.i + [2] setowner (firstPushIdx == 3).
            if (firstPushIdx != 1 && firstPushIdx != 3) return false;
            if (firstPushIdx == 3)
            {
                var p1 = ins[1].Kind;
                var p2 = ins[2].Kind;
                bool p1Ok = p1 == UndertaleInstruction.Opcode.Push || p1 == UndertaleInstruction.Opcode.PushI;
                bool p2Ok = p2 == UndertaleInstruction.Opcode.Break;
                if (!p1Ok || !p2Ok) return false;
            }

            // Validate every single (push.s, conv.s.v) pair.
            for (int idx = firstPushIdx; idx < arrayCallIdx; idx += 2)
            {
                var pushInst = ins[idx];
                var convInst = ins[idx + 1];

                if (pushInst.Kind != UndertaleInstruction.Opcode.Push ||
                    pushInst.Type1 != UndertaleInstruction.DataType.String ||
                    !(pushInst.Value is UndertaleResourceById<UndertaleString, UndertaleChunkSTRG>))
                {
                    return false;
                }

                if (convInst.Kind != UndertaleInstruction.Opcode.Conv ||
                    convInst.Type1 != UndertaleInstruction.DataType.String ||
                    convInst.Type2 != UndertaleInstruction.DataType.Variable)
                {
                    return false;
                }
            }

            return true;
        }

        private static void ApplyDirectBytecodeSetTable(
            UndertaleData data,
            UndertaleCode code,
            List<string> table,
            int firstPushIdx,
            int arrayCallIdx,
            int epilogueIdx,
            string tableName)
        {
            var oldIns = code.Instructions;
            int tailCount = oldIns.Count - arrayCallIdx;
            int newTotal = firstPushIdx + (table.Count * 2) + tailCount;

            var newIns = new List<UndertaleInstruction>(newTotal);

            // 1. Copy header: [0] b <epilogue>, plus optional [1..2] push.i + setowner.e
            for (int i = 0; i < firstPushIdx; i++)
            {
                newIns.Add(oldIns[i]);
            }

            // 2. Emit (push.s, conv.s.v) in REVERSE order (rows[N-1] .. rows[0])!
            var strings = data.Strings;
            for (int i = table.Count - 1; i >= 0; i--)
            {
                string row = table[i] ?? string.Empty;
                var utStr = MslFastIndex.MakeString(strings, row, out int strIdx);

                newIns.Add(new UndertaleInstruction
                {
                    Kind = UndertaleInstruction.Opcode.Push,
                    Type1 = UndertaleInstruction.DataType.String,
                    Value = new UndertaleResourceById<UndertaleString, UndertaleChunkSTRG>(utStr, strIdx)
                });
                newIns.Add(new UndertaleInstruction
                {
                    Kind = UndertaleInstruction.Opcode.Conv,
                    Type1 = UndertaleInstruction.DataType.String,
                    Type2 = UndertaleInstruction.DataType.Variable
                });
            }

            // 3. Update @@NewGMLArray@@ argc and copy ret.v, exit.i, and method epilogue verbatim.
            var arrayCall = oldIns[arrayCallIdx];
            arrayCall.ArgumentsCount = (ushort)table.Count;
            newIns.Add(arrayCall);

            var epilogueHead = oldIns[epilogueIdx];
            for (int i = arrayCallIdx + 1; i < oldIns.Count; i++)
            {
                newIns.Add(oldIns[i]);
            }

            // 4. Commit instructions, recompute addresses & byte length, and fix [0] branch jump offset!
            oldIns.Clear();
            oldIns.AddRange(newIns);
            code.UpdateAddresses();

            // Recompute [0] b JumpOffset (in 32-bit instruction words) to exact new epilogue address.
            oldIns[0].JumpOffset = (int)((long)epilogueHead.Address - (long)oldIns[0].Address);

            // Sync child entries' Length to match parent (preserving Offset=4).
            if (code.ChildEntries != null && code.ChildEntries.Count > 0)
            {
                for (int i = 0; i < code.ChildEntries.Count; i++)
                {
                    var child = code.ChildEntries[i];
                    if (child != null)
                    {
                        child.Length = code.Length;
                    }
                }
            }

            // Mark dirty & invalidate decompile caches for this table code.
            MslFastIndex.MarkCodeDirty(data, code);
            MslFastIndex.MarkTableDirty(data, tableName);
            MslFastDecompile.OnCodeModified(data, code);
        }

        private static List<string> FallbackGetTable(UndertaleCode code)
        {
            var ctx = MslFastDecompile.GetFastDecompileContext();
            string gml = Decompiler.Decompile(code, ctx, null);
            string json = s_getTableRegex.Match(gml).Groups[1].Value;
            return JsonConvert.DeserializeObject<List<string>>(json);
        }

        private static void FallbackSetTable(UndertaleData data, UndertaleCode code, List<string> table, string tableName)
        {
            string json = JsonConvert.SerializeObject(table).Replace("\n", "");
            var ctx = MslFastDecompile.GetFastDecompileContext();
            string gml = Decompiler.Decompile(code, ctx, null);
            // Use MatchEvaluator so '$' characters in table rows are never interpreted as regex backreferences.
            string replaced = s_setTableRegex.Replace(gml, _ => json);
            code.ReplaceGML(replaced, data);
            MslFastIndex.MarkCodeDirty(data, code);
            MslFastIndex.MarkTableDirty(data, tableName);
            MslFastDecompile.OnCodeModified(data, code);
        }
    }
}
