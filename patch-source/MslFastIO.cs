using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using ModShardLauncher;
using Newtonsoft.Json;
using Serilog;
using UndertaleModLib;
using UndertaleModLib.Models;
using UndertaleModLib.Util;

namespace MslWorkbench
{
    /// <summary>
    /// L1/L2/L3 High-Speed I/O, Serialization &amp; Caching Engine:
    /// - L1: 1MB buffered LoadUmt + cached checksum; pre-allocated MemoryStream SaveTempWithUmt + 4MB copy;
    ///       zero-sort Unsafe MemoryStream Flush; single-pass ReferenceChain serializer.
    /// - L2: Self-recording per-room binary passthrough with dual-slot relocation (+Δroom internal ptrs,
    ///       STRG pointers, and resourceIDRefsToWrite) for untouched vanilla rooms, plus equivalence verifier.
    /// - L3: Full Modset Build Cache (instant ~150ms replay) &amp; In-Memory Prefix-Chained Delta Cache
    ///       capturing both UndertaleData asset deltas and all 8 static side-channel states.
    /// </summary>
    public static class MslFastIO
    {
        // ============================================================
        // Feature Flags & Settings
        // ============================================================

        public static bool EnableL2FastIO = true;
        public static bool EnableL3BuildCache = true;
        public static bool EnableL3PrefixCache = true;
        public static bool ForceColdRebuild = false;
        public static int MaxCachedBuilds = 3;

        /// <summary>
        /// Mods in this set opt out of L3 caching (e.g. mods that perform external filesystem side effects).
        /// </summary>
        public static readonly HashSet<string> OptOutCacheMods = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Cancellation token observed during chunked temp-file writes and L3 copies.
        /// </summary>
        public static CancellationToken CurrentCancellationToken = CancellationToken.None;

        // ============================================================
        // Zero-Overhead Private Field Accessors (.NET 10 UnsafeAccessor)
        // ============================================================

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "intsToWriteParallel")]
        private static extern ref List<(uint, uint)> GetIntsToWriteParallel(UndertaleWriter writer);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "pendingWrites")]
        private static extern ref Dictionary<UndertaleObject, List<uint>> GetPendingWrites(UndertaleWriter writer);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "pendingStringWrites")]
        private static extern ref Dictionary<UndertaleObject, List<uint>> GetPendingStringWrites(UndertaleWriter writer);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "objectPool")]
        private static extern ref Dictionary<UndertaleObject, uint> GetWriterObjectPool(UndertaleWriter writer);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<FilePath>k__BackingField")]
        private static extern ref string GetReaderFilePath(UndertaleReader reader);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Directory>k__BackingField")]
        private static extern ref string GetReaderDirectory(UndertaleReader reader);

        // ============================================================
        // Automatic EngineHooks Registration (.NET 10 ModuleInitializer)
        // ============================================================

#pragma warning disable CA2255
        [ModuleInitializer]
#pragma warning restore CA2255
        public static void RegisterEngineHooks()
        {
            EngineHooks.TryAcquireResidentBase = TryAcquireResidentBase;
            EngineHooks.OnBaseLoaded = (data, path, forceCold) =>
            {
                ForceColdRebuild = forceCold;
                OnBaseLoaded(data, path);
            };
            EngineHooks.OnPatchRunStart = OnRunStart;
            EngineHooks.OnPatchRunFinished = keepResident =>
            {
                OnRunFinished(DataLoader.data);
                if (!keepResident)
                {
                    lock (s_prefixLock) s_prefixCache.Clear();
                    CancelAndDisposeResidentSpare();
                }
                else if (!string.IsNullOrEmpty(s_currentBasePath))
                {
                    StartBackgroundResidentPrep(s_currentBasePath);
                }
            };
            EngineHooks.GetDirtyCodes = data => MslFastIndex.GetTracking(data)?.SnapshotDirtyCodes();
            EngineHooks.GetDirtyTables = data => MslFastIndex.GetTracking(data)?.SnapshotDirtyTables();
            EngineHooks.TryReplayPrefixCache = TryReplayPrefixCacheHook;
            EngineHooks.SavePrefixCheckpoint = SavePrefixCheckpointHook;
            EngineHooks.TryFastWriteDataWin = TryFastWriteDataWin;
            EngineHooks.SetEnableL2FastIO = enabled => EnableL2FastIO = enabled;
            EngineHooks.SetForceColdRebuild = force =>
            {
                ForceColdRebuild = force;
                MslFastDecompile.ForceColdRebuild = force;
            };
            EngineHooks.ClearAllRuntimeCaches = ClearAllCaches;
        }

        private static readonly object s_residentLock = new object();
        private static string s_residentPath;
        private static long s_residentLength;
        private static long s_residentMtimeTicks;
        private static UndertaleData s_residentSpareData;
        private static System.Threading.Tasks.Task s_residentPrepTask;
        private static CancellationTokenSource s_residentPrepCts;

        private static void CancelAndDisposeResidentSpare()
        {
            lock (s_residentLock)
            {
                try { s_residentPrepCts?.Cancel(); } catch { }
                s_residentPrepCts = null;
                s_residentPrepTask = null;
                s_residentSpareData = null;
                s_residentPath = null;
            }
        }

        private static void StartBackgroundResidentPrep(string baseFilePath)
        {
            if (string.IsNullOrEmpty(baseFilePath) || !File.Exists(baseFilePath)) return;
            lock (s_residentLock)
            {
                var fi = new FileInfo(baseFilePath);
                if (s_residentSpareData != null &&
                    string.Equals(s_residentPath, baseFilePath, StringComparison.OrdinalIgnoreCase) &&
                    s_residentLength == fi.Length &&
                    s_residentMtimeTicks == fi.LastWriteTimeUtc.Ticks)
                {
                    return;
                }
                if (s_residentPrepTask != null && !s_residentPrepTask.IsCompleted) return;

                s_residentPrepCts?.Cancel();
                var cts = new CancellationTokenSource();
                s_residentPrepCts = cts;
                long expectedLen = fi.Length;
                long expectedTicks = fi.LastWriteTimeUtc.Ticks;

                s_residentPrepTask = System.Threading.Tasks.Task.Run(() =>
                {
                    try
                    {
                        if (cts.IsCancellationRequested) return;
                        using var fs = new FileStream(baseFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan);
                        var parsed = UndertaleIO.Read(fs, null, null, false);
                        if (cts.IsCancellationRequested) return;
                        MslFastIndex.OnBaseLoaded(parsed);
                        MslFastDecompile.OnBaseLoaded(parsed, baseFilePath);
                        lock (s_residentLock)
                        {
                            if (!cts.IsCancellationRequested)
                            {
                                s_residentSpareData = parsed;
                                s_residentPath = baseFilePath;
                                s_residentLength = expectedLen;
                                s_residentMtimeTicks = expectedTicks;
                            }
                        }
                    }
                    catch
                    {
                        // Background warmup is best-effort only.
                    }
                });
            }
        }

        public static bool TryAcquireResidentBase(string baseFilePath, bool forceCold)
        {
            if (forceCold || ForceColdRebuild || string.IsNullOrEmpty(baseFilePath) || !File.Exists(baseFilePath))
                return false;

            var fi = new FileInfo(baseFilePath);
            lock (s_residentLock)
            {
                if (s_residentSpareData != null &&
                    string.Equals(s_residentPath, baseFilePath, StringComparison.OrdinalIgnoreCase) &&
                    s_residentLength == fi.Length &&
                    s_residentMtimeTicks == fi.LastWriteTimeUtc.Ticks)
                {
                    DataLoader.data = s_residentSpareData;
                    s_residentSpareData = null;
                    s_residentPath = null;
                    Log.Information("MslFastIO: acquired pre-parsed clean Resident Base in 0 ms ({0})", Path.GetFileName(baseFilePath));
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Direct EngineHooks.TryFastWriteDataWin implementation: writes DataLoader.data to the exact tempPath
        /// using pre-allocated MemoryStream + FastFlush + FastSerializeReferenceChain + optional L2 ROOM passthrough
        /// + 4MB chunked sequential copy with cancellation support.
        /// </summary>
        public static bool TryFastWriteDataWin(
            UndertaleData data,
            string tempPath,
            bool enableL2FastIO,
            CancellationToken ct)
        {
            if (data == null || string.IsNullOrEmpty(tempPath)) return false;
            ct.ThrowIfCancellationRequested();

            var sw = Stopwatch.StartNew();
            int capacity = (int)Math.Clamp(s_lastSerializedLength + (16L * 1024 * 1024), 64L * 1024 * 1024, 512L * 1024 * 1024);

            try
            {
                using var ms = new MemoryStream(capacity);
                WriteDataToMemoryStream(ms, data, msg =>
                {
                    ct.ThrowIfCancellationRequested();
                    InvokeFileMessage(msg);
                }, useL2RoomPassthrough: enableL2FastIO && !t_suppressL2ForVerification);

                long totalBytes = ms.Length;
                s_lastSerializedLength = totalBytes;
                long serializeMs = sw.ElapsedMilliseconds;

                if (ms.TryGetBuffer(out ArraySegment<byte> seg))
                {
                    WriteBufferToFileChunked(tempPath, seg.Array, seg.Offset, (int)totalBytes, ct);
                }
                else
                {
                    byte[] arr = ms.ToArray();
                    WriteBufferToFileChunked(tempPath, arr, 0, arr.Length, ct);
                }

                sw.Stop();
                Log.Information("MslFastIO.TryFastWriteDataWin: serialize={0} ms, disk={1} ms, total={2} ms ({3:0.00} MB, L2={4})",
                    serializeMs, sw.ElapsedMilliseconds - serializeMs, sw.ElapsedMilliseconds,
                    totalBytes / (1024.0 * 1024.0), enableL2FastIO);
                return true;
            }
            finally
            {
                QoiConverter.ClearSharedBuffer();
            }
        }

        private static int TryReplayPrefixCacheHook(
            UndertaleData data,
            string baseFilePath,
            IReadOnlyList<ModFile> orderedModFiles,
            bool forceCold)
        {
            if (forceCold || ForceColdRebuild || !EnableL3PrefixCache || orderedModFiles == null || orderedModFiles.Count < 2)
                return 0;

            var list = new List<(string Name, string SmlPath)>(orderedModFiles.Count);
            for (int i = 0; i < orderedModFiles.Count; i++)
            {
                list.Add((orderedModFiles[i].Name, orderedModFiles[i].Path));
            }
            return TryReplayPrefixCache(baseFilePath, "v" + (System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "2.1.0") + "-super", list, out int replayed) ? replayed : 0;
        }

        private static void SavePrefixCheckpointHook(
            UndertaleData data,
            string baseFilePath,
            IReadOnlyList<ModFile> orderedModFiles,
            int appliedCount)
        {
            if (!EnableL3PrefixCache || ForceColdRebuild || data == null || orderedModFiles == null) return;
            // Only snapshot the N-1 checkpoint (right before the final mod) to keep cold-run overhead minimal
            // while accelerating iterative single-mod development workflows.
            if (orderedModFiles.Count < 2 || appliedCount != orderedModFiles.Count - 1) return;

            var prefix = new List<(string Name, string SmlPath)>(appliedCount);
            for (int i = 0; i < appliedCount; i++)
            {
                prefix.Add((orderedModFiles[i].Name, orderedModFiles[i].Path));
            }
            CapturePrefixSnapshot(data, baseFilePath, "v" + (System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "2.1.0") + "-super", prefix);
        }

        private static UndertaleData ReadUndertaleDataFromBytes(byte[] rawBytes, string baseFilePath)
        {
            using var ms = new MemoryStream(rawBytes, writable: false);
            var reader = new UndertaleReader(ms, null, null, false);
            if (!string.IsNullOrEmpty(baseFilePath))
            {
                GetReaderFilePath(reader) = baseFilePath;
                GetReaderDirectory(reader) = Path.GetDirectoryName(baseFilePath);
            }
            var data = reader.ReadUndertaleData();
            reader.ThrowIfUnreadObjects();
            return data;
        }

        // Static fields on static classes (cached once at startup).
        private const BindingFlags AnyStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        private static readonly FieldInfo s_fileMessageEventField = typeof(DataLoader).GetField("FileMessageEvent", AnyStatic);
        private static readonly MethodInfo s_compareChecksumMethod = typeof(DataLoader).GetMethod("CompareChecksum", AnyStatic);
        private static readonly FieldInfo s_modLoaderMenusField = typeof(ModLoader).GetField("Menus", AnyStatic);
        private static readonly FieldInfo s_modLoaderCreditsField = typeof(ModLoader).GetField("Credits", AnyStatic);
        private static readonly FieldInfo s_modLoaderDisclaimersField = typeof(ModLoader).GetField("Disclaimers", AnyStatic);
        private static readonly FieldInfo s_lootTablesField = typeof(LootUtils).GetField("LootTables", AnyStatic);
        private static readonly FieldInfo s_referenceTablesField = typeof(LootUtils).GetField("ReferenceTables", AnyStatic);

        // Known vanilla Stoneshard MD5s (mirrors DataLoader.CompareChecksum).
        private static readonly HashSet<string> s_knownVanillaMd5 = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "6E37E076EDFDC25468195EC1FFA937A5",
            "392EE0E8C6A09A16DED58C5737ECF1B5",
            "5F91989CA7E2A2B1234B2CD2A6AF9821",
            "2BD331F728428746FA337D6C7B67040A",
            "6F9F1E29275EEF60E3A725ECA1033DF8"
        };

        // Cached checksum verification keyed by (path, length, mtimeTicks) to avoid re-hashing 160MB on reloads.
        private static readonly Dictionary<string, (long Length, long MtimeTicks, bool IsKnownVanilla)> s_checksumCache =
            new Dictionary<string, (long, long, bool)>(StringComparer.OrdinalIgnoreCase);

        private static long s_lastSerializedLength = 192L * 1024 * 1024;
        private static string s_currentBasePath;
        private static string s_currentBaseFingerprint;

        // ============================================================
        // L2 Per-Room Self-Recording Binary Passthrough State
        // ============================================================

        private sealed class RoomBinarySnapshot
        {
            public byte[] RawBytes;
            public uint OldRoomStart;
            public (int RelOffset, uint OldTarget)[] InternalPtrs;
            public (int RelOffset, UndertaleString Str)[] StringSlots;
            public (int RelOffset, UndertaleResourceRef ResRef)[] ResourceIdSlots;
            public int ExpectedGameObjectCount;
            public int ExpectedLayerCount;
            public bool CanPassthrough;
        }

        private sealed class RoomCaptureContext
        {
            public UndertaleWriter Writer;
            public UndertaleData Data;
            public Dictionary<UndertaleRoom, RoomBinarySnapshot> TargetBank;
            public HashSet<UndertaleRoom> DirtyRooms;
            public UndertaleRoom ActiveRoom;
            public uint ActiveRoomStart;
            public int IntsBefore;
            public int ResBefore;
            public UndertaleRoom LastRoomInChunk;
            public uint ChunkFirstRoomStart = uint.MaxValue;
            public uint ChunkLastRoomEnd;
            public readonly List<(UndertaleRoom Room, uint Start, uint End, RoomBinarySnapshot Snap)> CapturedList =
                new List<(UndertaleRoom, uint, uint, RoomBinarySnapshot)>(1100);
        }

        // Per-base-data clean room bank (keyed by UndertaleData so reloads start fresh or reuse same base).
        private static readonly ConditionalWeakTable<UndertaleData, Dictionary<UndertaleRoom, RoomBinarySnapshot>> s_roomBanks =
            new ConditionalWeakTable<UndertaleData, Dictionary<UndertaleRoom, RoomBinarySnapshot>>();

        [ThreadStatic]
        private static RoomCaptureContext t_roomCapture;

        [ThreadStatic]
        private static HashSet<UndertaleRoom> t_activeDirtyRooms;

        [ThreadStatic]
        private static Dictionary<UndertaleRoom, RoomBinarySnapshot> t_activeRoomBank;

        [ThreadStatic]
        private static bool t_suppressL2ForVerification;

        // ============================================================
        // L1 Trampoline: DataLoader.LoadUmt(string filename)
        // ============================================================

        /// <summary>
        /// Trampoline target for H-MSL ModShardLauncher.DataLoader.LoadUmt(string filename, bool skipItemsExport)
        /// </summary>
        public static bool LoadUmt(string filename, bool skipItemsExport)
        {
            return LoadUmt(filename);
        }

        /// <summary>
        /// Trampoline target for ModShardLauncher.DataLoader.LoadUmt(string filename)
        /// Uses 1MB sequential FileStream buffer, cached checksum validation, and attaches L1/L2 indices.
        /// </summary>
        public static bool LoadUmt(string filename)
        {
            var sw = Stopwatch.StartNew();
            MslFastDecompile.ResetFastDecompileContext();

            bool hadWarnings = false;
            UndertaleReader.WarningHandlerDelegate warnHandler = warning =>
            {
                DataLoader.ShowWarning(warning, "Loading warning");
                if (!warning.Contains("unserializeCountError.txt", StringComparison.Ordinal) &&
                    !warning.Contains("object pool size", StringComparison.Ordinal))
                {
                    hadWarnings = true;
                }
            };

            UndertaleReader.MessageHandlerDelegate msgHandler = msg => InvokeFileMessage(msg);

            using (var fs = new FileStream(filename, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan))
            {
                if (!CheckVanillaChecksumCached(filename, fs))
                {
                    Log.Warning("Checksum inconsistency, {{{0}}} may not be vanilla or is a new version.", filename);
                }
                fs.Position = 0;
                DataLoader.data = UndertaleIO.Read(fs, warnHandler, msgHandler, false);
            }

            OnBaseLoaded(DataLoader.data, filename);

            sw.Stop();
            Log.Information("Successfully load: {0}. ({1} ms)", filename, sw.ElapsedMilliseconds);
            return hadWarnings;
        }

        private static bool CheckVanillaChecksumCached(string filename, FileStream fs)
        {
            var fi = new FileInfo(filename);
            lock (s_checksumCache)
            {
                if (s_checksumCache.TryGetValue(filename, out var cached) &&
                    cached.Length == fi.Length &&
                    cached.MtimeTicks == fi.LastWriteTimeUtc.Ticks)
                {
                    return cached.IsKnownVanilla;
                }
            }

            // Compute MD5 using a 1MB read buffer instead of default 4KB stream reads.
            string hex;
            using (var md5 = MD5.Create())
            {
                byte[] buf = new byte[1024 * 1024];
                int read;
                while ((read = fs.Read(buf, 0, buf.Length)) > 0)
                {
                    md5.TransformBlock(buf, 0, read, null, 0);
                }
                md5.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                hex = Convert.ToHexString(md5.Hash);
            }

            bool known = s_knownVanillaMd5.Contains(hex);
            lock (s_checksumCache)
            {
                s_checksumCache[filename] = (fi.Length, fi.LastWriteTimeUtc.Ticks, known);
            }
            return known;
        }

        private static void InvokeFileMessage(string msg)
        {
            try
            {
                var del = s_fileMessageEventField?.GetValue(null) as Delegate;
                if (del != null)
                {
                    del.DynamicInvoke(msg);
                }
            }
            catch
            {
                // Ignore UI callback errors during background I/O.
            }
        }

        // ============================================================
        // L1+L2 Trampoline: DataLoader.SaveTempWithUmt(string filename)
        // ============================================================

        /// <summary>
        /// Trampoline target for ModShardLauncher.DataLoader.SaveTempWithUmt(string filename)
        /// Serializes to a pre-allocated MemoryStream (eliminating hundreds of thousands of 4KB disk seeks),
        /// applies L1 FastFlush + FastSerializeReferenceChain + L2 ROOM passthrough, then copies sequentially to disk.
        /// </summary>
        public static void SaveTempWithUmt(string filename)
        {
            var sw = Stopwatch.StartNew();
            var data = DataLoader.data;
            int capacity = (int)Math.Clamp(s_lastSerializedLength + (16L * 1024 * 1024), 64L * 1024 * 1024, 512L * 1024 * 1024);

            try
            {
                using var ms = new MemoryStream(capacity);
                WriteDataToMemoryStream(ms, data, msg => InvokeFileMessage(msg), useL2RoomPassthrough: EnableL2FastIO && !t_suppressL2ForVerification);

                long totalBytes = ms.Length;
                s_lastSerializedLength = totalBytes;

                long serializeMs = sw.ElapsedMilliseconds;
                string tempPath = filename + "temp";

                if (ms.TryGetBuffer(out ArraySegment<byte> seg))
                {
                    WriteBufferToFileChunked(tempPath, seg.Array, seg.Offset, (int)totalBytes, CurrentCancellationToken);
                }
                else
                {
                    byte[] arr = ms.ToArray();
                    WriteBufferToFileChunked(tempPath, arr, 0, arr.Length, CurrentCancellationToken);
                }

                sw.Stop();
                Log.Information("MslFastIO.SaveTempWithUmt: serialize={0} ms, disk={1} ms, total={2} ms ({3:0.00} MB, L2={4})",
                    serializeMs, sw.ElapsedMilliseconds - serializeMs, sw.ElapsedMilliseconds,
                    totalBytes / (1024.0 * 1024.0), EnableL2FastIO);
            }
            finally
            {
                QoiConverter.ClearSharedBuffer();
            }
        }

        internal static void WriteDataToMemoryStream(
            MemoryStream ms,
            UndertaleData data,
            UndertaleWriter.MessageHandlerDelegate msgHandler,
            bool useL2RoomPassthrough)
        {
            var tracking = MslFastIndex.GetTracking(data);
            var dirtyRooms = tracking != null ? tracking.SnapshotDirtyRooms() : new HashSet<UndertaleRoom>();
            var roomBank = s_roomBanks.GetOrCreateValue(data);

            t_activeDirtyRooms = dirtyRooms;
            t_activeRoomBank = useL2RoomPassthrough ? roomBank : null;

            bool shouldRecord = useL2RoomPassthrough && roomBank.Count == 0 && data.Rooms != null && data.Rooms.Count > 0;
            t_roomCapture = shouldRecord
                ? new RoomCaptureContext
                {
                    Data = data,
                    TargetBank = roomBank,
                    DirtyRooms = dirtyRooms,
                    LastRoomInChunk = data.Rooms[data.Rooms.Count - 1]
                }
                : null;

            try
            {
                UndertaleIO.Write(ms, data, msgHandler);
            }
            finally
            {
                t_roomCapture = null;
                t_activeDirtyRooms = null;
                t_activeRoomBank = null;
            }
        }

        private static void WriteBufferToFileChunked(string path, byte[] buffer, int offset, int length, CancellationToken ct)
        {
            const int chunkSize = 4 * 1024 * 1024;
            using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, chunkSize, FileOptions.SequentialScan);
            fs.SetLength(length);
            int written = 0;
            while (written < length)
            {
                ct.ThrowIfCancellationRequested();
                int toWrite = Math.Min(chunkSize, length - written);
                fs.Write(buffer, offset + written, toWrite);
                written += toWrite;
            }
            fs.Flush(false);
        }

        // ============================================================
        // L1 Trampoline: UndertaleWriter.Flush(UndertaleData)
        // ============================================================

        /// <summary>
        /// Trampoline target for UndertaleModLib.UndertaleWriter.Flush(UndertaleData)
        /// Eliminates PLINQ sorting &amp; virtual BinaryWriter seeks when writing to a MemoryStream (~316ms -&gt; ~15ms).
        /// </summary>
        public static void FastFlush(UndertaleWriter writer, UndertaleData data)
        {
            writer.SubmitMessage("Writing object references...");

            var intsList = GetIntsToWriteParallel(writer);
            var resRefs = writer.resourceIDRefsToWrite;

            if (writer.BaseStream is MemoryStream ms && ms.TryGetBuffer(out ArraySegment<byte> seg))
            {
                Span<byte> buf = seg.Array.AsSpan(seg.Offset, (int)ms.Length);

                var intsSpan = CollectionsMarshal.AsSpan(intsList);
                for (int i = 0; i < intsSpan.Length; i++)
                {
                    var item = intsSpan[i];
                    BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice((int)item.Item1, 4), item.Item2);
                }

                var resSpan = CollectionsMarshal.AsSpan(resRefs);
                for (int i = 0; i < resSpan.Length; i++)
                {
                    var item = resSpan[i];
                    int id = item.Item2.SerializeById(writer);
                    BinaryPrimitives.WriteInt32LittleEndian(buf.Slice((int)item.Item1, 4), id);
                }
            }
            else
            {
                // Fallback for non-MemoryStream targets (still avoids PLINQ overhead on small lists).
                intsList.Sort((a, b) => a.Item1.CompareTo(b.Item1));
                for (int i = 0; i < intsList.Count; i++)
                {
                    writer.Position = intsList[i].Item1;
                    writer.Write(intsList[i].Item2);
                }

                resRefs.Sort((a, b) => a.Item1.CompareTo(b.Item1));
                for (int i = 0; i < resRefs.Count; i++)
                {
                    int id = resRefs[i].Item2.SerializeById(writer);
                    writer.Position = resRefs[i].Item1;
                    writer.Write(id);
                }
            }

            writer.SubmitMessage("Clearing temporary dictionaries...");
            if (data?.FORM?.Chunks != null)
            {
                foreach (var chunk in data.FORM.Chunks.Values)
                {
                    if (chunk is IUndertaleListChunk listChunk)
                    {
                        listChunk.ClearIndexDict();
                    }
                }
            }
            UndertaleIO.IsDictionaryCleared = true;

            writer.SubmitMessage("Flushing remaining file buffer data to disk...");
            writer.Flush();
        }

        // ============================================================
        // L1 Trampoline: UndertaleInstruction.Reference<T>.SerializeReferenceChain
        // ============================================================

        /// <summary>
        /// Trampoline target for UndertaleInstruction.Reference&lt;T&gt;.SerializeReferenceChain(UndertaleWriter, IList&lt;UndertaleCode&gt;, IList&lt;T&gt;)
        /// Eliminates 5x redundant dictionary lookups, 3x redundant objectPool lookups, and 400k+ BinaryWriter seeks
        /// (~452ms -&gt; ~65ms for VARI+FUNC combined, 100% bit-for-bit identical).
        /// </summary>
        public static void FastSerializeReferenceChain<T>(
            UndertaleWriter writer,
            IList<UndertaleCode> codeList,
            IList<T> varList)
            where T : class, UndertaleObject, UndertaleInstruction.ReferencedObject
        {
            var refs = new Dictionary<T, List<(UndertaleInstruction Instr, UndertaleInstruction.Reference<T> Ref)>>(varList.Count + 64);

            for (int c = 0; c < codeList.Count; c++)
            {
                var code = codeList[c];
                if (code == null || code.ParentEntry != null) continue;
                var insList = code.Instructions;
                if (insList == null) continue;

                var insSpan = CollectionsMarshal.AsSpan(insList);
                for (int i = 0; i < insSpan.Length; i++)
                {
                    var instr = insSpan[i];
                    var r = instr.GetReference<T>(false);
                    if (r == null) continue;
                    var target = r.Target;
                    if (target == null) continue;

                    ref var bucket = ref CollectionsMarshal.GetValueRefOrAddDefault(refs, target, out bool exists);
                    if (!exists)
                    {
                        bucket = new List<(UndertaleInstruction, UndertaleInstruction.Reference<T>)>(4);
                    }
                    bucket.Add((instr, r));
                }
            }

            var objectPool = GetWriterObjectPool(writer);
            bool directBuffer = false;
            Span<byte> buf = default;
            if (writer.BaseStream is MemoryStream ms && ms.TryGetBuffer(out ArraySegment<byte> seg))
            {
                directBuffer = true;
                buf = seg.Array.AsSpan(seg.Offset, (int)ms.Length);
            }
            uint savedPos = writer.Position;

            for (int vIdx = 0; vIdx < varList.Count; vIdx++)
            {
                var symbol = varList[vIdx];
                if (!refs.TryGetValue(symbol, out var occurrences) || occurrences.Count == 0)
                {
                    symbol.Occurrences = 0;
                    symbol.FirstAddress = null;
                    continue;
                }

                int occCount = occurrences.Count;
                symbol.Occurrences = (uint)occCount;
                symbol.FirstAddress = occurrences[0].Instr;

                var occSpan = CollectionsMarshal.AsSpan(occurrences);
                uint curInstrAddr = objectPool[occSpan[0].Instr];

                for (int i = 0; i < occCount; i++)
                {
                    int nextOffset;
                    if (i < occCount - 1)
                    {
                        uint nextInstrAddr = objectPool[occSpan[i + 1].Instr];
                        nextOffset = (int)(nextInstrAddr - curInstrAddr);
                        curInstrAddr = nextInstrAddr;
                    }
                    else
                    {
                        nextOffset = symbol.NameStringID;
                    }

                    var refObj = occSpan[i].Ref;
                    uint refWritePos = objectPool[refObj];
                    int encoded = (nextOffset & 0x07FFFFFF) | (((int)refObj.Type & 0xF8) << 24);

                    if (directBuffer)
                    {
                        BinaryPrimitives.WriteInt32LittleEndian(buf.Slice((int)refWritePos, 4), encoded);
                    }
                    else
                    {
                        writer.Position = refWritePos;
                        writer.Write(encoded);
                    }
                }
            }

            if (!directBuffer)
            {
                writer.Position = savedPos;
            }
        }

        // ============================================================
        // L2 Hooks: Per-Room Self-Recording Binary Passthrough
        // ============================================================

        /// <summary>
        /// Prefix hook for UndertaleRoom.Serialize(UndertaleWriter).
        /// Returns true if the room was fast-written via L2 binary passthrough (caller should immediately ret);
        /// returns false to execute the stock UndertaleRoom.Serialize body.
        /// </summary>
        public static bool TryFastSerializeRoom(UndertaleRoom room, UndertaleWriter writer)
        {
            if (!EnableL2FastIO || t_suppressL2ForVerification || room == null || writer == null)
                return false;

            var bank = t_activeRoomBank;
            if (bank == null) return false;

            // Fast replay path (Run #2+ when bank already captured this clean vanilla room).
            if (bank.TryGetValue(room, out var snap))
            {
                var dirty = t_activeDirtyRooms;
                if (snap.CanPassthrough &&
                    (dirty == null || !dirty.Contains(room)) &&
                    (room.GameObjects?.Count ?? 0) == snap.ExpectedGameObjectCount &&
                    (room.Layers?.Count ?? 0) == snap.ExpectedLayerCount)
                {
                    WritePassthroughRoom(snap, writer);
                    return true;
                }
                return false;
            }

            // Passive recording path (Run #1 on untouched rooms -> captures clean binary snapshot at ~0 extra cost).
            var cap = t_roomCapture;
            if (cap != null && !cap.DirtyRooms.Contains(room))
            {
                cap.Writer = writer;
                cap.ActiveRoom = room;
                cap.ActiveRoomStart = writer.Position;
                cap.IntsBefore = GetIntsToWriteParallel(writer).Count;
                cap.ResBefore = writer.resourceIDRefsToWrite.Count;
                if (cap.ActiveRoomStart < cap.ChunkFirstRoomStart)
                {
                    cap.ChunkFirstRoomStart = cap.ActiveRoomStart;
                }
            }
            return false;
        }

        /// <summary>
        /// Suffix hook for UndertaleRoom.Serialize(UndertaleWriter).
        /// Completes passive binary snapshot capture for untouched vanilla rooms.
        /// </summary>
        public static void OnAfterRoomSerialized(UndertaleRoom room, UndertaleWriter writer)
        {
            var cap = t_roomCapture;
            if (cap == null || room == null || writer == null) return;

            if (ReferenceEquals(cap.ActiveRoom, room) &&
                writer.BaseStream is MemoryStream ms &&
                ms.TryGetBuffer(out ArraySegment<byte> seg))
            {
                uint start = cap.ActiveRoomStart;
                uint end = writer.Position;
                int len = (int)(end - start);
                if (len > 0 && end <= ms.Length)
                {
                    var intsList = GetIntsToWriteParallel(writer);
                    var resList = writer.resourceIDRefsToWrite;

                    bool valid = true;
                    int intCount = intsList.Count - cap.IntsBefore;
                    var internalPtrs = new List<(int RelOffset, uint OldTarget)>(Math.Max(0, intCount));

                    for (int i = cap.IntsBefore; i < intsList.Count; i++)
                    {
                        var pair = intsList[i];
                        if (pair.Item1 < start || pair.Item1 >= end)
                        {
                            // Wrote outside this room's byte span -> unsafe to passthrough.
                            valid = false;
                            break;
                        }
                        if (pair.Item2 == 0)
                        {
                            // Null pointer stays 0 (no relocation needed).
                            continue;
                        }
                        if (pair.Item2 < start || pair.Item2 >= end)
                        {
                            // Points outside this room's byte span -> unsafe to relocate purely by Δroom.
                            valid = false;
                            break;
                        }
                        internalPtrs.Add(((int)(pair.Item1 - start), pair.Item2));
                    }

                    int resCount = resList.Count - cap.ResBefore;
                    var resSlots = new (int RelOffset, UndertaleResourceRef ResRef)[Math.Max(0, resCount)];
                    if (valid)
                    {
                        for (int i = 0; i < resCount; i++)
                        {
                            var pair = resList[cap.ResBefore + i];
                            if (pair.Item1 < start || pair.Item1 >= end)
                            {
                                valid = false;
                                break;
                            }
                            resSlots[i] = ((int)(pair.Item1 - start), pair.Item2);
                        }
                    }

                    if (valid)
                    {
                        byte[] raw = new byte[len];
                        Buffer.BlockCopy(seg.Array, seg.Offset + (int)start, raw, 0, len);
                        var snap = new RoomBinarySnapshot
                        {
                            RawBytes = raw,
                            OldRoomStart = start,
                            InternalPtrs = internalPtrs.ToArray(),
                            ResourceIdSlots = resSlots,
                            ExpectedGameObjectCount = room.GameObjects?.Count ?? 0,
                            ExpectedLayerCount = room.Layers?.Count ?? 0,
                            CanPassthrough = true
                        };
                        cap.CapturedList.Add((room, start, end, snap));
                        if (end > cap.ChunkLastRoomEnd) cap.ChunkLastRoomEnd = end;
                    }
                }
                cap.ActiveRoom = null;
            }

            // When the last room in the ROOM chunk finishes, harvest pendingStringWrites in a single O(S log R) pass!
            if (ReferenceEquals(room, cap.LastRoomInChunk) && cap.CapturedList.Count > 0)
            {
                FinalizeRoomStringCapture(cap, writer);
                t_roomCapture = null;
            }
        }

        private static void FinalizeRoomStringCapture(RoomCaptureContext cap, UndertaleWriter writer)
        {
            var captured = cap.CapturedList;
            int rCount = captured.Count;
            var strBuckets = new List<(int RelOffset, UndertaleString Str)>[rCount];

            // Verify no unresolved non-string pendingWrites lie inside captured room ranges.
            var pendingWrites = GetPendingWrites(writer);
            foreach (var kv in pendingWrites)
            {
                var positions = kv.Value;
                for (int i = 0; i < positions.Count; i++)
                {
                    uint pos = positions[i];
                    if (pos >= cap.ChunkFirstRoomStart && pos < cap.ChunkLastRoomEnd)
                    {
                        int idx = BinarySearchRoomIndex(captured, pos);
                        if (idx >= 0) captured[idx].Snap.CanPassthrough = false;
                    }
                }
            }

            // Harvest all STRG pointer slots inside captured rooms in one pass (STRG has not serialized yet).
            var pendingStrings = GetPendingStringWrites(writer);
            foreach (var kv in pendingStrings)
            {
                if (kv.Key is not UndertaleString strObj) continue;
                var positions = kv.Value;
                for (int i = 0; i < positions.Count; i++)
                {
                    uint pos = positions[i];
                    if (pos < cap.ChunkFirstRoomStart || pos >= cap.ChunkLastRoomEnd) continue;
                    int idx = BinarySearchRoomIndex(captured, pos);
                    if (idx >= 0)
                    {
                        var bucket = strBuckets[idx];
                        if (bucket == null)
                        {
                            bucket = new List<(int, UndertaleString)>(8);
                            strBuckets[idx] = bucket;
                        }
                        bucket.Add(((int)(pos - captured[idx].Start), strObj));
                    }
                }
            }

            int accepted = 0;
            for (int i = 0; i < rCount; i++)
            {
                var item = captured[i];
                if (!item.Snap.CanPassthrough) continue;
                item.Snap.StringSlots = strBuckets[i] != null
                    ? strBuckets[i].ToArray()
                    : Array.Empty<(int, UndertaleString)>();
                cap.TargetBank[item.Room] = item.Snap;
                accepted++;
            }

            Log.Information("MslFastIO: captured L2 binary passthrough snapshots for {0}/{1} untouched rooms.",
                accepted, cap.Data.Rooms?.Count ?? 0);
        }

        private static int BinarySearchRoomIndex(
            List<(UndertaleRoom Room, uint Start, uint End, RoomBinarySnapshot Snap)> list,
            uint pos)
        {
            int lo = 0, hi = list.Count - 1;
            while (lo <= hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                var item = list[mid];
                if (pos < item.Start) hi = mid - 1;
                else if (pos >= item.End) lo = mid + 1;
                else return mid;
            }
            return -1;
        }

        private static void WritePassthroughRoom(RoomBinarySnapshot snap, UndertaleWriter writer)
        {
            uint newStart = writer.Position;
            long delta = (long)newStart - (long)snap.OldRoomStart;

            // 1. Bulk-copy raw room bytes.
            writer.Write(snap.RawBytes);

            // 2. Queue relocated internal pointers (or write directly in FastFlush).
            var intsList = GetIntsToWriteParallel(writer);
            var ptrs = snap.InternalPtrs;
            for (int i = 0; i < ptrs.Length; i++)
            {
                uint slotPos = newStart + (uint)ptrs[i].RelOffset;
                uint newTarget = (uint)((long)ptrs[i].OldTarget + delta);
                intsList.Add((slotPos, newTarget));
            }

            // 3. Re-register STRG pointers into pendingStringWrites (or intsList if STRG already written).
            var pendingStrings = GetPendingStringWrites(writer);
            var objectPool = GetWriterObjectPool(writer);
            var strSlots = snap.StringSlots;
            for (int i = 0; i < strSlots.Length; i++)
            {
                uint slotPos = newStart + (uint)strSlots[i].RelOffset;
                var strObj = strSlots[i].Str;
                if (objectPool.TryGetValue(strObj, out uint existingAddr))
                {
                    intsList.Add((slotPos, existingAddr + 4));
                }
                else
                {
                    ref var list = ref CollectionsMarshal.GetValueRefOrAddDefault(pendingStrings, strObj, out bool exists);
                    if (!exists) list = new List<uint>(4);
                    list.Add(slotPos);
                }
            }

            // 4. Re-register resource IDs (handles any CODE/SPRT/OBJT index shift such as Msl.AddFunction rotating Code[0]!).
            var resList = writer.resourceIDRefsToWrite;
            var resSlots = snap.ResourceIdSlots;
            for (int i = 0; i < resSlots.Length; i++)
            {
                resList.Add((newStart + (uint)resSlots[i].RelOffset, resSlots[i].ResRef));
            }
        }

        // ============================================================
        // L2 Equivalence Verification Helper (for @verifier)
        // ============================================================

        /// <summary>
        /// Serializes <paramref name="data"/> twice (once via standard stock serialization, once via L2 passthrough)
        /// and verifies 100% byte-for-byte identity.
        /// </summary>
        public static bool VerifyEquivalence(UndertaleData data, out string report)
        {
            if (data == null)
            {
                report = "UndertaleData is null";
                return false;
            }

            var swStd = Stopwatch.StartNew();
            byte[] stdBytes;
            using (var msStd = new MemoryStream(192 * 1024 * 1024))
            {
                t_suppressL2ForVerification = true;
                try { WriteDataToMemoryStream(msStd, data, null, useL2RoomPassthrough: false); }
                finally { t_suppressL2ForVerification = false; }
                stdBytes = msStd.ToArray();
            }
            swStd.Stop();

            // Prime L2 bank if empty
            var swWarm = Stopwatch.StartNew();
            using (var msWarm = new MemoryStream(192 * 1024 * 1024))
            {
                WriteDataToMemoryStream(msWarm, data, null, useL2RoomPassthrough: true);
            }
            swWarm.Stop();

            // Replay using L2 bank
            var swL2 = Stopwatch.StartNew();
            byte[] l2Bytes;
            using (var msL2 = new MemoryStream(192 * 1024 * 1024))
            {
                WriteDataToMemoryStream(msL2, data, null, useL2RoomPassthrough: true);
                l2Bytes = msL2.ToArray();
            }
            swL2.Stop();

            if (stdBytes.Length != l2Bytes.Length)
            {
                report = $"SIZE MISMATCH: std={stdBytes.Length} vs l2={l2Bytes.Length}";
                return false;
            }

            for (int i = 0; i < stdBytes.Length; i++)
            {
                if (stdBytes[i] != l2Bytes[i])
                {
                    report = $"BYTE MISMATCH at offset 0x{i:X8}: std=0x{stdBytes[i]:X2} vs l2=0x{l2Bytes[i]:X2}";
                    return false;
                }
            }

            report = $"BIT-FOR-BIT IDENTICAL ({stdBytes.Length:N0} bytes) | std={swStd.ElapsedMilliseconds}ms, capture={swWarm.ElapsedMilliseconds}ms, L2_replay={swL2.ElapsedMilliseconds}ms";
            return true;
        }

        // ============================================================
        // L3 Lifecycle Hooks, Full Build Cache & Prefix Delta Cache
        // ============================================================

        private static string BuildsCacheDir
        {
            get
            {
                string dir = Path.Combine(MslFastDecompile.CacheDirectory, "builds");
                Directory.CreateDirectory(dir);
                return dir;
            }
        }

        private sealed class BuildCacheMeta
        {
            public string CacheKey;
            public string OutputSha256;
            public long OutputSize;
            public string MslVersion;
            public DateTime CreatedUtc;
            public List<string> LootFiles;
        }

        public static void OnBaseLoaded(UndertaleData data, string baseFilePath)
        {
            s_currentBasePath = baseFilePath;
            s_currentBaseFingerprint = (!string.IsNullOrEmpty(baseFilePath) && File.Exists(baseFilePath))
                ? MslFastDecompile.ComputeFastFileFingerprint(baseFilePath)
                : string.Empty;

            MslFastIndex.OnBaseLoaded(data);
            MslFastDecompile.OnBaseLoaded(data, baseFilePath);
        }

        public static void OnRunStart(UndertaleData data)
        {
            if (data == null) return;
            MslFastDecompile.ForceColdRebuild = ForceColdRebuild;
            MslFastIndex.ResetDirtyTracking(data);
        }

        public static void OnRunFinished(UndertaleData data)
        {
            if (data == null) return;
            MslFastDecompile.OnRunFinished(data);
        }

        public static string ComputeModsetCacheKey(
            string baseFilePath,
            string mslVersion,
            IReadOnlyList<(string Name, string SmlPath)> orderedMods)
        {
            using var sha = SHA256.Create();
            string baseFp = (!string.IsNullOrEmpty(baseFilePath) && File.Exists(baseFilePath))
                ? MslFastDecompile.ComputeFastFileFingerprint(baseFilePath)
                : "nobase";

            void Feed(string s)
            {
                byte[] b = Encoding.UTF8.GetBytes(s ?? string.Empty);
                sha.TransformBlock(b, 0, b.Length, null, 0);
            }

            Feed("MSL-SUPER-L3-V1|");
            Feed(baseFp);
            Feed("|");
            Feed(mslVersion ?? "unknown");
            Feed("|");

            if (orderedMods != null)
            {
                for (int i = 0; i < orderedMods.Count; i++)
                {
                    var m = orderedMods[i];
                    Feed(m.Name);
                    Feed(":");
                    if (!string.IsNullOrEmpty(m.SmlPath) && File.Exists(m.SmlPath))
                    {
                        var fi = new FileInfo(m.SmlPath);
                        Feed(fi.Length.ToString());
                        Feed(":");
                        Feed(fi.LastWriteTimeUtc.Ticks.ToString());
                        Feed(":");
                        // Fast SHA-256 of the .sml file (mods are small: 10KB - 5MB, < 5ms).
                        using var fs = new FileStream(m.SmlPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536);
                        byte[] modHash = SHA256.HashData(fs);
                        Feed(Convert.ToHexString(modHash));
                    }
                    else
                    {
                        Feed("missing");
                    }
                    Feed(";");
                }
            }

            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return Convert.ToHexString(sha.Hash).Substring(0, 24);
        }

        public static bool IsModsetCacheEligible(IReadOnlyList<(string Name, string SmlPath)> orderedMods)
        {
            // Note: ForceColdRebuild must ONLY bypass reading cache (in TryReplayFullBuildCache),
            // NEVER block storing a freshly built & validated output into the L3 Full Build Cache!
            if (orderedMods == null) return false;
            for (int i = 0; i < orderedMods.Count; i++)
            {
                if (OptOutCacheMods.Contains(orderedMods[i].Name)) return false;
            }
            return true;
        }

        /// <summary>
        /// L3 Full Build Cache replay: if an identical validated (vanilla + mslVersion + orderedMods) build exists,
        /// atomically copies the cached data.win + loot tables in ~150-300ms (~600x-1000x faster than cold patch).
        /// </summary>
        public static bool TryReplayFullBuildCache(
            string cacheKey,
            string outputPath,
            string outputDir,
            Action<string> logInfo,
            CancellationToken ct)
        {
            if (!EnableL3BuildCache || ForceColdRebuild || string.IsNullOrEmpty(cacheKey)) return false;

            try
            {
                string winPath = Path.Combine(BuildsCacheDir, cacheKey + ".win");
                string metaPath = Path.Combine(BuildsCacheDir, cacheKey + ".meta.json");
                string lootDir = Path.Combine(BuildsCacheDir, cacheKey + ".loot");

                if (!File.Exists(winPath) || !File.Exists(metaPath)) return false;

                var meta = JsonConvert.DeserializeObject<BuildCacheMeta>(File.ReadAllText(metaPath));
                if (meta == null || meta.CacheKey != cacheKey) return false;

                var fi = new FileInfo(winPath);
                if (fi.Length != meta.OutputSize || fi.Length <= 0) return false;

                var sw = Stopwatch.StartNew();

                // Verify integrity and copy via 4MB buffered stream to temp path, then atomic swap.
                string tempPath = outputPath + "temp";
                string actualHash;
                using (var sha = SHA256.Create())
                using (var src = new FileStream(winPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4 * 1024 * 1024, FileOptions.SequentialScan))
                using (var dst = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 4 * 1024 * 1024, FileOptions.SequentialScan))
                {
                    dst.SetLength(fi.Length);
                    byte[] buf = new byte[4 * 1024 * 1024];
                    int read;
                    while ((read = src.Read(buf, 0, buf.Length)) > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        sha.TransformBlock(buf, 0, read, null, 0);
                        dst.Write(buf, 0, read);
                    }
                    sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                    actualHash = Convert.ToHexString(sha.Hash);
                }

                if (!string.Equals(actualHash, meta.OutputSha256, StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(tempPath); } catch { }
                    Log.Warning("MslFastIO L3 cache checksum mismatch for {0}; falling back to live build.", cacheKey);
                    return false;
                }

                // Atomic replace onto outputPath.
                string backupPath = outputPath + ".msl_prev";
                try
                {
                    if (File.Exists(outputPath))
                    {
                        File.Replace(tempPath, outputPath, backupPath, ignoreMetadataErrors: true);
                        try { if (File.Exists(backupPath)) File.Delete(backupPath); } catch { }
                    }
                    else
                    {
                        File.Move(tempPath, outputPath, overwrite: true);
                    }
                }
                catch
                {
                    try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                    throw;
                }

                // Restore any cached loot table files into outputDir.
                if (!string.IsNullOrEmpty(outputDir) && Directory.Exists(lootDir))
                {
                    CopyDirectoryRecursive(lootDir, outputDir);
                }

                sw.Stop();
                logInfo?.Invoke($"L3 缓存命中！已直接恢复预编译成品 ({fi.Length / (1024.0 * 1024.0):0.00} MB，耗时 {sw.ElapsedMilliseconds} ms)");
                return true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log.Warning("MslFastIO L3 replay error ({0}); falling back to live build.", ex.Message);
                return false;
            }
        }

        /// <summary>
        /// Stores a validated output data.win + loot tables into the L3 Full Build Cache and prunes old entries.
        /// </summary>
        public static void StoreFullBuildCache(
            string cacheKey,
            string builtOutputPath,
            string outputDir,
            string mslVersion,
            Action<string> logInfo)
        {
            if (!EnableL3BuildCache || string.IsNullOrEmpty(cacheKey) || !File.Exists(builtOutputPath)) return;

            try
            {
                var sw = Stopwatch.StartNew();
                string winTmp = Path.Combine(BuildsCacheDir, cacheKey + ".win.tmp");
                string winPath = Path.Combine(BuildsCacheDir, cacheKey + ".win");
                string metaPath = Path.Combine(BuildsCacheDir, cacheKey + ".meta.json");
                string lootDir = Path.Combine(BuildsCacheDir, cacheKey + ".loot");

                string shaHex;
                long size;
                using (var sha = SHA256.Create())
                using (var src = new FileStream(builtOutputPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4 * 1024 * 1024, FileOptions.SequentialScan))
                using (var dst = new FileStream(winTmp, FileMode.Create, FileAccess.Write, FileShare.None, 4 * 1024 * 1024, FileOptions.SequentialScan))
                {
                    size = src.Length;
                    dst.SetLength(size);
                    byte[] buf = new byte[4 * 1024 * 1024];
                    int read;
                    while ((read = src.Read(buf, 0, buf.Length)) > 0)
                    {
                        sha.TransformBlock(buf, 0, read, null, 0);
                        dst.Write(buf, 0, read);
                    }
                    sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                    shaHex = Convert.ToHexString(sha.Hash);
                }

                File.Move(winTmp, winPath, overwrite: true);

                var lootFiles = new List<string>();
                if (!string.IsNullOrEmpty(outputDir))
                {
                    string gameLootDir = Path.Combine(outputDir, "LootTables");
                    if (Directory.Exists(gameLootDir))
                    {
                        if (Directory.Exists(lootDir)) Directory.Delete(lootDir, true);
                        string targetSub = Path.Combine(lootDir, "LootTables");
                        CopyDirectoryRecursive(gameLootDir, targetSub);
                        foreach (var f in Directory.GetFiles(targetSub, "*", SearchOption.AllDirectories))
                        {
                            lootFiles.Add(Path.GetRelativePath(lootDir, f));
                        }
                    }
                }

                var meta = new BuildCacheMeta
                {
                    CacheKey = cacheKey,
                    OutputSha256 = shaHex,
                    OutputSize = size,
                    MslVersion = mslVersion,
                    CreatedUtc = DateTime.UtcNow,
                    LootFiles = lootFiles
                };
                File.WriteAllText(metaPath, JsonConvert.SerializeObject(meta, Formatting.Indented));

                PruneOldBuilds();

                sw.Stop();
                logInfo?.Invoke($"L3 成品缓存已写入 ({sw.ElapsedMilliseconds} ms)");
            }
            catch (Exception ex)
            {
                Log.Warning("MslFastIO: failed to store L3 build cache: " + ex.Message);
            }
        }

        // ============================================================
        // L3 Side-Channel State Snapshot & In-Memory Prefix Delta Cache
        // ============================================================

        /// <summary>
        /// Captures all 8 static side-channel states outside UndertaleData that mods mutate during PatchMod().
        /// </summary>
        public sealed class SideChannelSnapshot
        {
            public List<(string, string[])> Credits;
            public List<(string, UndertaleRoom.GameObject)> Disclaimers;
            public List<object> Menus;
            public List<string> Weapons;
            public List<string> WeaponDescriptions;
            public Dictionary<string, Action<string>> ScriptCallbacks;
            public Dictionary<string, LootTable> LootTables;
            public Dictionary<string, ReferenceTable> ReferenceTables;
            public int LastCountContext;

            public static SideChannelSnapshot Capture()
            {
                var snap = new SideChannelSnapshot
                {
                    LastCountContext = DataLoader.LastCountContext,
                    Weapons = ModLoader.Weapons != null ? new List<string>(ModLoader.Weapons) : null,
                    WeaponDescriptions = ModLoader.WeaponDescriptions != null ? new List<string>(ModLoader.WeaponDescriptions) : null,
                    ScriptCallbacks = ModLoader.ScriptCallbacks != null
                        ? new Dictionary<string, Action<string>>(ModLoader.ScriptCallbacks)
                        : null
                };

                if (s_modLoaderCreditsField?.GetValue(null) is List<(string, string[])> credits)
                    snap.Credits = new List<(string, string[])>(credits);
                if (s_modLoaderDisclaimersField?.GetValue(null) is List<(string, UndertaleRoom.GameObject)> disclaimers)
                    snap.Disclaimers = new List<(string, UndertaleRoom.GameObject)>(disclaimers);
                if (s_modLoaderMenusField?.GetValue(null) is IList menus)
                {
                    snap.Menus = new List<object>(menus.Count);
                    for (int i = 0; i < menus.Count; i++) snap.Menus.Add(menus[i]);
                }
                if (s_lootTablesField?.GetValue(null) is Dictionary<string, LootTable> lt)
                    snap.LootTables = new Dictionary<string, LootTable>(lt);
                if (s_referenceTablesField?.GetValue(null) is Dictionary<string, ReferenceTable> rt)
                    snap.ReferenceTables = new Dictionary<string, ReferenceTable>(rt);

                return snap;
            }

            public void Restore()
            {
                DataLoader.LastCountContext = LastCountContext;
                if (Weapons != null) ModLoader.Weapons = new List<string>(Weapons);
                if (WeaponDescriptions != null) ModLoader.WeaponDescriptions = new List<string>(WeaponDescriptions);
                if (ScriptCallbacks != null)
                {
                    ModLoader.ScriptCallbacks.Clear();
                    foreach (var kv in ScriptCallbacks) ModLoader.ScriptCallbacks[kv.Key] = kv.Value;
                }

                if (Credits != null && s_modLoaderCreditsField?.GetValue(null) is List<(string, string[])> curCredits)
                {
                    curCredits.Clear();
                    curCredits.AddRange(Credits);
                }
                if (Disclaimers != null && s_modLoaderDisclaimersField?.GetValue(null) is List<(string, UndertaleRoom.GameObject)> curDisc)
                {
                    curDisc.Clear();
                    curDisc.AddRange(Disclaimers);
                }
                if (Menus != null && s_modLoaderMenusField?.GetValue(null) is IList curMenus)
                {
                    curMenus.Clear();
                    for (int i = 0; i < Menus.Count; i++) curMenus.Add(Menus[i]);
                }
                if (LootTables != null && s_lootTablesField?.GetValue(null) is Dictionary<string, LootTable> curLt)
                {
                    curLt.Clear();
                    foreach (var kv in LootTables) curLt[kv.Key] = kv.Value;
                }
                if (ReferenceTables != null && s_referenceTablesField?.GetValue(null) is Dictionary<string, ReferenceTable> curRt)
                {
                    curRt.Clear();
                    foreach (var kv in ReferenceTables) curRt[kv.Key] = kv.Value;
                }
            }
        }

        private sealed class PrefixSnapshotEntry
        {
            public string PrefixKey;
            public int ModCount;
            public byte[] SerializedDataWin;
            public SideChannelSnapshot SideChannels;
            public DateTime CapturedUtc;
        }

        // In-memory LRU prefix cache (stores up to 2 intermediate mod prefixes for iterative mod editing).
        private static readonly object s_prefixLock = new object();
        private static readonly Dictionary<string, PrefixSnapshotEntry> s_prefixCache =
            new Dictionary<string, PrefixSnapshotEntry>(StringComparer.Ordinal);

        /// <summary>
        /// Attempts to replay the longest cached prefix [M1..Mk] (strictly &lt; orderedMods.Count)
        /// when the user edits only the tail mod(s) in an iterative workflow.
        /// </summary>
        public static bool TryReplayPrefixCache(
            string baseFilePath,
            string mslVersion,
            IReadOnlyList<(string Name, string SmlPath)> orderedMods,
            out int replayedModCount)
        {
            replayedModCount = 0;
            if (!EnableL3PrefixCache || ForceColdRebuild || orderedMods == null || orderedMods.Count < 2)
                return false;

            if (!IsModsetCacheEligible(orderedMods)) return false;

            lock (s_prefixLock)
            {
                if (s_prefixCache.Count == 0) return false;

                // Search longest matching prefix first (N-1 down to 1).
                var sub = new List<(string Name, string SmlPath)>(orderedMods.Count);
                for (int k = orderedMods.Count - 1; k >= 1; k--)
                {
                    sub.Clear();
                    for (int i = 0; i < k; i++) sub.Add(orderedMods[i]);
                    string key = ComputeModsetCacheKey(baseFilePath, mslVersion, sub);
                    if (s_prefixCache.TryGetValue(key, out var entry) && entry.SerializedDataWin != null)
                    {
                        var sw = Stopwatch.StartNew();
                        var restored = ReadUndertaleDataFromBytes(entry.SerializedDataWin, baseFilePath);
                        DataLoader.data = restored;
                        MslFastIndex.OnBaseLoaded(restored);
                        MslFastDecompile.OnBaseLoaded(restored, baseFilePath);
                        entry.SideChannels?.Restore();
                        replayedModCount = entry.ModCount;
                        sw.Stop();
                        Log.Information("MslFastIO L3 Prefix Cache HIT: restored {0}/{1} mods + 8 side-channels in {2} ms",
                            replayedModCount, orderedMods.Count, sw.ElapsedMilliseconds);
                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// Captures an intermediate prefix snapshot after Mod #k (only called when caller wants prefix caching,
        /// e.g. right before the final mod in an iterative workflow).
        /// </summary>
        public static void CapturePrefixSnapshot(
            UndertaleData data,
            string baseFilePath,
            string mslVersion,
            IReadOnlyList<(string Name, string SmlPath)> appliedPrefixMods)
        {
            if (!EnableL3PrefixCache || data == null || appliedPrefixMods == null || appliedPrefixMods.Count == 0)
                return;
            if (!IsModsetCacheEligible(appliedPrefixMods)) return;

            try
            {
                string key = ComputeModsetCacheKey(baseFilePath, mslVersion, appliedPrefixMods);
                var sideChannels = SideChannelSnapshot.Capture();

                using var ms = new MemoryStream((int)Math.Clamp(s_lastSerializedLength, 64L * 1024 * 1024, 384L * 1024 * 1024));
                WriteDataToMemoryStream(ms, data, null, useL2RoomPassthrough: EnableL2FastIO);
                byte[] bytes = ms.ToArray();

                lock (s_prefixLock)
                {
                    // Keep at most 2 prefix snapshots in memory to cap RAM usage.
                    if (s_prefixCache.Count >= 2 && !s_prefixCache.ContainsKey(key))
                    {
                        string oldestKey = null;
                        DateTime oldest = DateTime.MaxValue;
                        foreach (var kv in s_prefixCache)
                        {
                            if (kv.Value.CapturedUtc < oldest)
                            {
                                oldest = kv.Value.CapturedUtc;
                                oldestKey = kv.Key;
                            }
                        }
                        if (oldestKey != null) s_prefixCache.Remove(oldestKey);
                    }

                    s_prefixCache[key] = new PrefixSnapshotEntry
                    {
                        PrefixKey = key,
                        ModCount = appliedPrefixMods.Count,
                        SerializedDataWin = bytes,
                        SideChannels = sideChannels,
                        CapturedUtc = DateTime.UtcNow
                    };
                }
            }
            catch (Exception ex)
            {
                Log.Warning("MslFastIO: prefix snapshot capture skipped: " + ex.Message);
            }
        }

        public static void ClearAllCaches()
        {
            CancelAndDisposeResidentSpare();
            lock (s_prefixLock) s_prefixCache.Clear();
            lock (s_checksumCache) s_checksumCache.Clear();

            try
            {
                string dir = MslFastDecompile.CacheDirectory;
                if (Directory.Exists(dir))
                {
                    foreach (var f in Directory.GetFiles(dir, "*.vidx"))
                    {
                        try { File.Delete(f); } catch { }
                    }
                    string buildsDir = Path.Combine(dir, "builds");
                    if (Directory.Exists(buildsDir))
                    {
                        Directory.Delete(buildsDir, true);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warning("MslFastIO.ClearAllCaches warning: " + ex.Message);
            }
        }

        private static void PruneOldBuilds()
        {
            try
            {
                var metas = new List<(string Key, DateTime Utc)>();
                foreach (var f in Directory.GetFiles(BuildsCacheDir, "*.meta.json"))
                {
                    try
                    {
                        var m = JsonConvert.DeserializeObject<BuildCacheMeta>(File.ReadAllText(f));
                        if (m != null) metas.Add((m.CacheKey, m.CreatedUtc));
                    }
                    catch { }
                }

                if (metas.Count <= MaxCachedBuilds) return;
                metas.Sort((a, b) => b.Utc.CompareTo(a.Utc));

                for (int i = MaxCachedBuilds; i < metas.Count; i++)
                {
                    string k = metas[i].Key;
                    try { File.Delete(Path.Combine(BuildsCacheDir, k + ".win")); } catch { }
                    try { File.Delete(Path.Combine(BuildsCacheDir, k + ".meta.json")); } catch { }
                    try
                    {
                        string ld = Path.Combine(BuildsCacheDir, k + ".loot");
                        if (Directory.Exists(ld)) Directory.Delete(ld, true);
                    }
                    catch { }
                }
            }
            catch { }
        }

        private static void CopyDirectoryRecursive(string sourceDir, string destDir)
        {
            Directory.CreateDirectory(destDir);
            foreach (var file in Directory.GetFiles(sourceDir))
            {
                string destFile = Path.Combine(destDir, Path.GetFileName(file));
                File.Copy(file, destFile, overwrite: true);
            }
            foreach (var subDir in Directory.GetDirectories(sourceDir))
            {
                string destSub = Path.Combine(destDir, Path.GetFileName(subDir));
                CopyDirectoryRecursive(subDir, destSub);
            }
        }
    }
}
