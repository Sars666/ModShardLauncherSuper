using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using ModShardLauncher;
using Serilog;
using UndertaleModLib;
using UndertaleModLib.Decompiler;
using UndertaleModLib.Models;

namespace MslWorkbench
{
    /// <summary>
    /// L1 O(1) hash indexing, dirty/revision tracking, and revision-keyed GML decompile cache
    /// for UndertaleModLib and ModShardLauncher hot lookup paths.
    /// </summary>
    public static class MslFastIndex
    {
        public static bool VerboseLookupLogging = false;

        private sealed class NamedListIndex<T> where T : UndertaleNamedResource
        {
            private readonly object _sync = new object();
            private readonly Dictionary<string, T> _byNameOrdinal = new Dictionary<string, T>(StringComparer.Ordinal);
            private Dictionary<string, T> _byNameIgnoreCase;
            private readonly List<T> _unnamedPending = new List<T>();
            private int _indexedCount;
            private object _firstItemRef;
            private object _lastItemRef;
            private volatile bool _dirty;
            private bool _subscribed;

            public T Lookup(IList<T> list, string name, bool ignoreCase)
            {
                if (list == null || name == null) return default(T);

                lock (_sync)
                {
                    SyncLocked(list);

                    if (!ignoreCase)
                    {
                        if (_byNameOrdinal.TryGetValue(name, out var hit))
                        {
                            if (hit != null && hit.Name != null && string.Equals(hit.Name.Content, name, StringComparison.Ordinal))
                            {
                                return hit;
                            }
                            RebuildLocked(list);
                            if (_byNameOrdinal.TryGetValue(name, out hit))
                            {
                                return hit;
                            }
                        }
                        if (_unnamedPending.Count > 0 && TryResolvePendingLocked(name, false, out var pendingHit))
                        {
                            return pendingHit;
                        }
                        return default(T);
                    }
                    else
                    {
                        if (_byNameIgnoreCase == null)
                        {
                            BuildIgnoreCaseLocked(list);
                        }
                        if (_byNameIgnoreCase.TryGetValue(name, out var hit))
                        {
                            if (hit != null && hit.Name != null && string.Equals(hit.Name.Content, name, StringComparison.OrdinalIgnoreCase))
                            {
                                return hit;
                            }
                            RebuildLocked(list);
                            BuildIgnoreCaseLocked(list);
                            if (_byNameIgnoreCase.TryGetValue(name, out hit))
                            {
                                return hit;
                            }
                        }
                        if (_unnamedPending.Count > 0 && TryResolvePendingLocked(name, true, out var pendingHit))
                        {
                            return pendingHit;
                        }
                        return default(T);
                    }
                }
            }

            public void NotifyAdded(IList<T> list, T item)
            {
                if (list == null || item == null) return;
                lock (_sync)
                {
                    if (!_dirty && list.Count == _indexedCount + 1 && ReferenceEquals(list[_indexedCount], item))
                    {
                        IndexItemLocked(item);
                        _indexedCount = list.Count;
                        if (_indexedCount == 1) _firstItemRef = item;
                        _lastItemRef = item;
                    }
                    else
                    {
                        SyncLocked(list);
                    }
                }
            }

            private void EnsureSubscribedLocked(IList<T> list)
            {
                if (_subscribed) return;
                if (list is INotifyCollectionChanged ncc)
                {
                    ncc.CollectionChanged += (_, e) =>
                    {
                        if (e.Action != NotifyCollectionChangedAction.Add ||
                            (e.NewStartingIndex >= 0 && e.NewStartingIndex < _indexedCount))
                        {
                            _dirty = true;
                        }
                    };
                }
                _subscribed = true;
            }

            private void SyncLocked(IList<T> list)
            {
                EnsureSubscribedLocked(list);
                int count = list.Count;
                if (count == 0)
                {
                    if (_indexedCount != 0 || _dirty)
                    {
                        _byNameOrdinal.Clear();
                        _byNameIgnoreCase = null;
                        _unnamedPending.Clear();
                        _indexedCount = 0;
                        _firstItemRef = null;
                        _lastItemRef = null;
                        _dirty = false;
                    }
                    return;
                }

                if (_dirty || _indexedCount == 0 || count < _indexedCount ||
                    !ReferenceEquals(list[0], _firstItemRef) ||
                    !ReferenceEquals(list[_indexedCount - 1], _lastItemRef))
                {
                    RebuildLocked(list);
                    return;
                }

                if (count > _indexedCount)
                {
                    for (int i = _indexedCount; i < count; i++)
                    {
                        IndexItemLocked(list[i]);
                    }
                    _indexedCount = count;
                    _lastItemRef = list[count - 1];
                }
            }

            private void RebuildLocked(IList<T> list)
            {
                int count = list.Count;
                _byNameOrdinal.Clear();
                _byNameIgnoreCase = null;
                _unnamedPending.Clear();
                _byNameOrdinal.EnsureCapacity(count + 64);

                for (int i = 0; i < count; i++)
                {
                    IndexItemLocked(list[i]);
                }

                _indexedCount = count;
                _firstItemRef = count > 0 ? (object)list[0] : null;
                _lastItemRef = count > 0 ? (object)list[count - 1] : null;
                _dirty = false;
            }

            private void BuildIgnoreCaseLocked(IList<T> list)
            {
                _byNameIgnoreCase = new Dictionary<string, T>(list.Count + 64, StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < list.Count; i++)
                {
                    var item = list[i];
                    var key = item?.Name?.Content;
                    if (key != null)
                    {
                        _byNameIgnoreCase.TryAdd(key, item);
                    }
                }
            }

            private void IndexItemLocked(T item)
            {
                if (item == null) return;
                var key = item.Name?.Content;
                if (key != null)
                {
                    _byNameOrdinal.TryAdd(key, item);
                    _byNameIgnoreCase?.TryAdd(key, item);
                }
                else
                {
                    _unnamedPending.Add(item);
                }
            }

            private bool TryResolvePendingLocked(string name, bool ignoreCase, out T found)
            {
                found = default(T);
                var cmp = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                for (int i = _unnamedPending.Count - 1; i >= 0; i--)
                {
                    var item = _unnamedPending[i];
                    var key = item?.Name?.Content;
                    if (key != null)
                    {
                        _unnamedPending.RemoveAt(i);
                        _byNameOrdinal.TryAdd(key, item);
                        _byNameIgnoreCase?.TryAdd(key, item);
                        if (string.Equals(key, name, cmp))
                        {
                            found = item;
                            return true;
                        }
                    }
                }
                return false;
            }
        }

        private sealed class StringListIndex
        {
            private readonly object _sync = new object();
            private readonly Dictionary<string, (UndertaleString Str, int Index)> _map =
                new Dictionary<string, (UndertaleString, int)>(StringComparer.Ordinal);
            private int _indexedCount;
            private UndertaleString _firstRef;
            private UndertaleString _lastRef;
            private volatile bool _dirty;
            private bool _subscribed;

            public UndertaleString MakeString(IList<UndertaleString> list, string content, bool createNew)
            {
                if (content == null) throw new ArgumentNullException(nameof(content));
                if (list == null) throw new ArgumentNullException(nameof(list));

                lock (_sync)
                {
                    SyncLocked(list);
                    if (!createNew && _map.TryGetValue(content, out var entry))
                    {
                        if (entry.Str != null && string.Equals(entry.Str.Content, content, StringComparison.Ordinal))
                        {
                            return entry.Str;
                        }
                        RebuildLocked(list);
                        if (_map.TryGetValue(content, out entry))
                        {
                            return entry.Str;
                        }
                    }

                    var created = new UndertaleString(content);
                    int idx = list.Count;
                    list.Add(created);
                    _map.TryAdd(content, (created, idx));
                    _indexedCount = list.Count;
                    if (_indexedCount == 1) _firstRef = created;
                    _lastRef = created;
                    return created;
                }
            }

            public UndertaleString MakeString(IList<UndertaleString> list, string content, out int index)
            {
                if (content == null) throw new ArgumentNullException(nameof(content));
                if (list == null) throw new ArgumentNullException(nameof(list));

                lock (_sync)
                {
                    SyncLocked(list);
                    if (_map.TryGetValue(content, out var entry))
                    {
                        if (entry.Index < list.Count &&
                            ReferenceEquals(list[entry.Index], entry.Str) &&
                            string.Equals(entry.Str.Content, content, StringComparison.Ordinal))
                        {
                            index = entry.Index;
                            return entry.Str;
                        }
                        RebuildLocked(list);
                        if (_map.TryGetValue(content, out entry))
                        {
                            index = entry.Index;
                            return entry.Str;
                        }
                    }

                    var created = new UndertaleString(content);
                    index = list.Count;
                    list.Add(created);
                    _map.TryAdd(content, (created, index));
                    _indexedCount = list.Count;
                    if (_indexedCount == 1) _firstRef = created;
                    _lastRef = created;
                    return created;
                }
            }

            public void Warm(IList<UndertaleString> list)
            {
                if (list == null) return;
                lock (_sync)
                {
                    SyncLocked(list);
                }
            }

            private void EnsureSubscribedLocked(IList<UndertaleString> list)
            {
                if (_subscribed) return;
                if (list is INotifyCollectionChanged ncc)
                {
                    ncc.CollectionChanged += (_, e) =>
                    {
                        if (e.Action != NotifyCollectionChangedAction.Add ||
                            (e.NewStartingIndex >= 0 && e.NewStartingIndex < _indexedCount))
                        {
                            _dirty = true;
                        }
                    };
                }
                _subscribed = true;
            }

            private void SyncLocked(IList<UndertaleString> list)
            {
                EnsureSubscribedLocked(list);
                int count = list.Count;
                if (count == 0)
                {
                    if (_indexedCount != 0 || _dirty)
                    {
                        _map.Clear();
                        _indexedCount = 0;
                        _firstRef = null;
                        _lastRef = null;
                        _dirty = false;
                    }
                    return;
                }

                if (_dirty || _indexedCount == 0 || count < _indexedCount ||
                    !ReferenceEquals(list[0], _firstRef) ||
                    !ReferenceEquals(list[_indexedCount - 1], _lastRef))
                {
                    RebuildLocked(list);
                    return;
                }

                if (count > _indexedCount)
                {
                    for (int i = _indexedCount; i < count; i++)
                    {
                        var s = list[i];
                        if (s?.Content != null)
                        {
                            _map.TryAdd(s.Content, (s, i));
                        }
                    }
                    _indexedCount = count;
                    _lastRef = list[count - 1];
                }
            }

            private void RebuildLocked(IList<UndertaleString> list)
            {
                int count = list.Count;
                _map.Clear();
                _map.EnsureCapacity(count + 256);
                for (int i = 0; i < count; i++)
                {
                    var s = list[i];
                    if (s?.Content != null)
                    {
                        _map.TryAdd(s.Content, (s, i));
                    }
                }
                _indexedCount = count;
                _firstRef = count > 0 ? list[0] : null;
                _lastRef = count > 0 ? list[count - 1] : null;
                _dirty = false;
            }
        }

        private sealed class CodeLocalsIndex
        {
            private readonly object _sync = new object();
            private readonly Dictionary<string, UndertaleCodeLocals> _byName =
                new Dictionary<string, UndertaleCodeLocals>(StringComparer.Ordinal);
            private int _indexedCount;
            private UndertaleCodeLocals _firstRef;
            private UndertaleCodeLocals _lastRef;
            private volatile bool _dirty;
            private bool _subscribed;

            public UndertaleCodeLocals Lookup(IList<UndertaleCodeLocals> list, UndertaleCode code)
            {
                if (list == null || code == null || code.Name == null) return null;
                string key = code.Name.Content;
                if (key == null) return null;

                lock (_sync)
                {
                    SyncLocked(list);
                    if (_byName.TryGetValue(key, out var hit))
                    {
                        if (hit != null && hit.Name != null &&
                            (ReferenceEquals(hit.Name, code.Name) || string.Equals(hit.Name.Content, key, StringComparison.Ordinal)))
                        {
                            return hit;
                        }
                        RebuildLocked(list);
                        if (_byName.TryGetValue(key, out hit))
                        {
                            return hit;
                        }
                    }
                    return null;
                }
            }

            private void EnsureSubscribedLocked(IList<UndertaleCodeLocals> list)
            {
                if (_subscribed) return;
                if (list is INotifyCollectionChanged ncc)
                {
                    ncc.CollectionChanged += (_, e) =>
                    {
                        if (e.Action != NotifyCollectionChangedAction.Add ||
                            (e.NewStartingIndex >= 0 && e.NewStartingIndex < _indexedCount))
                        {
                            _dirty = true;
                        }
                    };
                }
                _subscribed = true;
            }

            private void SyncLocked(IList<UndertaleCodeLocals> list)
            {
                EnsureSubscribedLocked(list);
                int count = list.Count;
                if (count == 0)
                {
                    if (_indexedCount != 0 || _dirty)
                    {
                        _byName.Clear();
                        _indexedCount = 0;
                        _firstRef = null;
                        _lastRef = null;
                        _dirty = false;
                    }
                    return;
                }

                if (_dirty || _indexedCount == 0 || count < _indexedCount ||
                    !ReferenceEquals(list[0], _firstRef) ||
                    !ReferenceEquals(list[_indexedCount - 1], _lastRef))
                {
                    RebuildLocked(list);
                    return;
                }

                if (count > _indexedCount)
                {
                    for (int i = _indexedCount; i < count; i++)
                    {
                        var item = list[i];
                        var k = item?.Name?.Content;
                        if (k != null) _byName.TryAdd(k, item);
                    }
                    _indexedCount = count;
                    _lastRef = list[count - 1];
                }
            }

            private void RebuildLocked(IList<UndertaleCodeLocals> list)
            {
                int count = list.Count;
                _byName.Clear();
                _byName.EnsureCapacity(count + 64);
                for (int i = 0; i < count; i++)
                {
                    var item = list[i];
                    var k = item?.Name?.Content;
                    if (k != null) _byName.TryAdd(k, item);
                }
                _indexedCount = count;
                _firstRef = count > 0 ? list[0] : null;
                _lastRef = count > 0 ? list[count - 1] : null;
                _dirty = false;
            }
        }

        private sealed class VariableListIndex
        {
            private readonly object _sync = new object();
            private readonly Dictionary<string, UndertaleVariable> _byNameFirst =
                new Dictionary<string, UndertaleVariable>(StringComparer.Ordinal);
            private readonly Dictionary<(string Name, UndertaleInstruction.InstanceType Inst), UndertaleVariable> _byNameInst =
                new Dictionary<(string, UndertaleInstruction.InstanceType), UndertaleVariable>();
            private readonly Dictionary<(string Name, int VarId), (UndertaleVariable Var, int ListIndex)> _byNameVarId =
                new Dictionary<(string, int), (UndertaleVariable, int)>();
            private readonly Dictionary<UndertaleVariable, int> _indexByRef =
                new Dictionary<UndertaleVariable, int>(ReferenceEqualityComparer.Instance);
            private int _indexedCount;
            private UndertaleVariable _firstRef;
            private UndertaleVariable _lastRef;
            private volatile bool _dirty;
            private bool _subscribed;

            public int IndexOfRef(IList<UndertaleVariable> list, UndertaleVariable target)
            {
                if (list == null || target == null) return -1;
                lock (_sync)
                {
                    SyncLocked(list);
                    if (_indexByRef.TryGetValue(target, out int idx))
                    {
                        if (idx < list.Count && ReferenceEquals(list[idx], target)) return idx;
                        RebuildLocked(list);
                        if (_indexByRef.TryGetValue(target, out idx)) return idx;
                    }
                    return -1;
                }
            }

            public UndertaleVariable FindFirstByName(IList<UndertaleVariable> list, string name)
            {
                if (list == null || name == null) return null;
                lock (_sync)
                {
                    SyncLocked(list);
                    if (_byNameFirst.TryGetValue(name, out var hit) && hit?.Name?.Content == name)
                    {
                        return hit;
                    }
                    return null;
                }
            }

            public UndertaleVariable FindByNameAndInst(IList<UndertaleVariable> list, string name, UndertaleInstruction.InstanceType inst)
            {
                if (list == null || name == null) return null;
                lock (_sync)
                {
                    SyncLocked(list);
                    if (_byNameInst.TryGetValue((name, inst), out var hit) &&
                        hit?.Name?.Content == name && hit.InstanceType == inst)
                    {
                        return hit;
                    }
                    return null;
                }
            }

            public bool TryFindByNameAndVarId(IList<UndertaleVariable> list, string name, int varId, out UndertaleVariable variable, out int listIndex)
            {
                variable = null;
                listIndex = -1;
                if (list == null || name == null) return false;
                lock (_sync)
                {
                    SyncLocked(list);
                    if (_byNameVarId.TryGetValue((name, varId), out var hit))
                    {
                        if (hit.ListIndex < list.Count && ReferenceEquals(list[hit.ListIndex], hit.Var) &&
                            hit.Var.Name?.Content == name && hit.Var.VarID == varId)
                        {
                            variable = hit.Var;
                            listIndex = hit.ListIndex;
                            return true;
                        }
                        RebuildLocked(list);
                        if (_byNameVarId.TryGetValue((name, varId), out hit))
                        {
                            variable = hit.Var;
                            listIndex = hit.ListIndex;
                            return true;
                        }
                    }
                    return false;
                }
            }

            public void NotifyAdded(IList<UndertaleVariable> list, UndertaleVariable v, int idx)
            {
                if (list == null || v == null) return;
                lock (_sync)
                {
                    if (!_dirty && list.Count == _indexedCount + 1 && idx == _indexedCount && ReferenceEquals(list[idx], v))
                    {
                        IndexOneLocked(v, idx);
                        _indexedCount = list.Count;
                        if (_indexedCount == 1) _firstRef = v;
                        _lastRef = v;
                    }
                    else
                    {
                        SyncLocked(list);
                    }
                }
            }

            private void EnsureSubscribedLocked(IList<UndertaleVariable> list)
            {
                if (_subscribed) return;
                if (list is INotifyCollectionChanged ncc)
                {
                    ncc.CollectionChanged += (_, e) =>
                    {
                        if (e.Action != NotifyCollectionChangedAction.Add ||
                            (e.NewStartingIndex >= 0 && e.NewStartingIndex < _indexedCount))
                        {
                            _dirty = true;
                        }
                    };
                }
                _subscribed = true;
            }

            private void SyncLocked(IList<UndertaleVariable> list)
            {
                EnsureSubscribedLocked(list);
                int count = list.Count;
                if (count == 0)
                {
                    if (_indexedCount != 0 || _dirty)
                    {
                        _byNameFirst.Clear();
                        _byNameInst.Clear();
                        _byNameVarId.Clear();
                        _indexByRef.Clear();
                        _indexedCount = 0;
                        _firstRef = null;
                        _lastRef = null;
                        _dirty = false;
                    }
                    return;
                }

                if (_dirty || _indexedCount == 0 || count < _indexedCount ||
                    !ReferenceEquals(list[0], _firstRef) ||
                    !ReferenceEquals(list[_indexedCount - 1], _lastRef))
                {
                    RebuildLocked(list);
                    return;
                }

                if (count > _indexedCount)
                {
                    for (int i = _indexedCount; i < count; i++)
                    {
                        IndexOneLocked(list[i], i);
                    }
                    _indexedCount = count;
                    _lastRef = list[count - 1];
                }
            }

            private void RebuildLocked(IList<UndertaleVariable> list)
            {
                int count = list.Count;
                _byNameFirst.Clear();
                _byNameInst.Clear();
                _byNameVarId.Clear();
                _indexByRef.Clear();
                _byNameFirst.EnsureCapacity(count / 2 + 64);
                _byNameInst.EnsureCapacity(count + 64);
                _byNameVarId.EnsureCapacity(count + 64);
                _indexByRef.EnsureCapacity(count + 64);
                for (int i = 0; i < count; i++)
                {
                    IndexOneLocked(list[i], i);
                }
                _indexedCount = count;
                _firstRef = count > 0 ? list[0] : null;
                _lastRef = count > 0 ? list[count - 1] : null;
                _dirty = false;
            }

            private void IndexOneLocked(UndertaleVariable v, int idx)
            {
                if (v == null) return;
                _indexByRef.TryAdd(v, idx);
                var k = v.Name?.Content;
                if (k == null) return;
                _byNameFirst.TryAdd(k, v);
                _byNameInst.TryAdd((k, v.InstanceType), v);
                _byNameVarId.TryAdd((k, v.VarID), (v, idx));
            }
        }

        private static class GenericIndexTable<T> where T : UndertaleNamedResource
        {
            public static readonly ConditionalWeakTable<object, NamedListIndex<T>> Table =
                new ConditionalWeakTable<object, NamedListIndex<T>>();
        }

        private static readonly ConditionalWeakTable<object, StringListIndex> s_stringIndexes =
            new ConditionalWeakTable<object, StringListIndex>();
        private static readonly ConditionalWeakTable<object, CodeLocalsIndex> s_codeLocalsIndexes =
            new ConditionalWeakTable<object, CodeLocalsIndex>();
        private static readonly ConditionalWeakTable<object, VariableListIndex> s_variableIndexes =
            new ConditionalWeakTable<object, VariableListIndex>();

        // ============================================================
        // Dirty & Revision Tracking per UndertaleData / UndertaleCode
        // ============================================================

        public sealed class DataTrackingState
        {
            private readonly object _sync = new object();
            public readonly HashSet<UndertaleCode> DirtyCodes = new HashSet<UndertaleCode>();
            public readonly HashSet<UndertaleRoom> DirtyRooms = new HashSet<UndertaleRoom>();
            public readonly HashSet<string> DirtyTables = new HashSet<string>(StringComparer.Ordinal);
            public int BaselineCodeCount;
            public int BaselineStringCount;
            public int BaselineRoomCount;
            public int BaselineSpriteCount;
            public int BaselineGameObjectCount;
            public int BaselineTextureCount;
            public int BaselineTpagCount;
            public int BaselineVariableCount;
            public int BaselineFunctionCount;
            public long MutationGeneration;

            public void CaptureBaseline(UndertaleData data)
            {
                if (data == null) return;
                lock (_sync)
                {
                    DirtyCodes.Clear();
                    DirtyRooms.Clear();
                    DirtyTables.Clear();
                    BaselineCodeCount = data.Code?.Count ?? 0;
                    BaselineStringCount = data.Strings?.Count ?? 0;
                    BaselineRoomCount = data.Rooms?.Count ?? 0;
                    BaselineSpriteCount = data.Sprites?.Count ?? 0;
                    BaselineGameObjectCount = data.GameObjects?.Count ?? 0;
                    BaselineTextureCount = data.EmbeddedTextures?.Count ?? 0;
                    BaselineTpagCount = data.TexturePageItems?.Count ?? 0;
                    BaselineVariableCount = data.Variables?.Count ?? 0;
                    BaselineFunctionCount = data.Functions?.Count ?? 0;
                }
            }

            public void MarkCodeDirty(UndertaleCode code)
            {
                if (code == null) return;
                ScriptChanges.RecordWrite(code.Name?.Content);
                lock (_sync)
                {
                    DirtyCodes.Add(code);
                    MutationGeneration++;
                }
            }

            public void MarkRoomDirty(UndertaleRoom room)
            {
                if (room == null) return;
                lock (_sync)
                {
                    DirtyRooms.Add(room);
                    MutationGeneration++;
                }
            }

            public void MarkTableDirty(string tableName)
            {
                if (string.IsNullOrEmpty(tableName)) return;
                lock (_sync)
                {
                    DirtyTables.Add(tableName);
                    MutationGeneration++;
                }
            }

            public HashSet<UndertaleCode> SnapshotDirtyCodes()
            {
                lock (_sync) return new HashSet<UndertaleCode>(DirtyCodes);
            }

            public HashSet<UndertaleRoom> SnapshotDirtyRooms()
            {
                lock (_sync) return new HashSet<UndertaleRoom>(DirtyRooms);
            }

            public HashSet<string> SnapshotDirtyTables()
            {
                lock (_sync) return new HashSet<string>(DirtyTables, StringComparer.Ordinal);
            }
        }

        private sealed class CodeMeta
        {
            public long Revision;
            public UndertaleData OwnerData;
        }

        private static readonly ConditionalWeakTable<UndertaleData, DataTrackingState> s_tracking =
            new ConditionalWeakTable<UndertaleData, DataTrackingState>();
        private static readonly ConditionalWeakTable<UndertaleCode, CodeMeta> s_codeMeta =
            new ConditionalWeakTable<UndertaleCode, CodeMeta>();

        // Multi-entry GML decompile cache (replaces Msl._lastGml* without Disassembler.Disassemble snapshotting).
        private sealed class GmlCacheEntry
        {
            public long Revision;
            public GlobalDecompileContext Context;
            public long StructuralFingerprint;
            public string Source;
        }

        private static readonly ConditionalWeakTable<UndertaleCode, GmlCacheEntry> s_gmlCache =
            new ConditionalWeakTable<UndertaleCode, GmlCacheEntry>();

        // Precompiled regex for Msl.CheckInstructionsVariables
        private static readonly Regex s_popVarRegex =
            new Regex(@"\bpop\.v\.\w\s(?<var>\w+)\.(?<name>\w+)", RegexOptions.Compiled);

        // ============================================================
        // Lifecycle API
        // ============================================================

        public static DataTrackingState GetTracking(UndertaleData data)
        {
            if (data == null) return null;
            return s_tracking.GetOrCreateValue(data);
        }

        public static void OnBaseLoaded(UndertaleData data)
        {
            if (data == null) return;
            var state = s_tracking.GetOrCreateValue(data);
            state.CaptureBaseline(data);

            // Bind code objects to their owner data for O(1) dirty tracking.
            if (data.Code != null)
            {
                for (int i = 0; i < data.Code.Count; i++)
                {
                    var c = data.Code[i];
                    if (c != null)
                    {
                        var meta = s_codeMeta.GetOrCreateValue(c);
                        meta.OwnerData = data;
                    }
                }
            }

            // Pre-warm string index for O(1) MakeString immediately.
            if (data.Strings != null)
            {
                s_stringIndexes.GetOrCreateValue(data.Strings).Warm(data.Strings);
            }
        }

        public static void ResetDirtyTracking(UndertaleData data)
        {
            if (data == null) return;
            s_tracking.GetOrCreateValue(data).CaptureBaseline(data);
        }

        public static long GetCodeRevision(UndertaleCode code)
        {
            if (code == null) return 0;
            return s_codeMeta.TryGetValue(code, out var meta) ? meta.Revision : 0;
        }

        public static void MarkCodeDirty(UndertaleData data, UndertaleCode code)
        {
            if (code == null) return;
            var meta = s_codeMeta.GetOrCreateValue(code);
            meta.Revision++;
            if (data != null)
            {
                meta.OwnerData = data;
            }
            var owner = data ?? meta.OwnerData ?? DataLoader.data;
            if (owner != null)
            {
                s_tracking.GetOrCreateValue(owner).MarkCodeDirty(code);
            }
            s_gmlCache.Remove(code);
        }

        public static void MarkRoomDirty(UndertaleData data, UndertaleRoom room)
        {
            var owner = data ?? DataLoader.data;
            if (owner == null || room == null) return;
            s_tracking.GetOrCreateValue(owner).MarkRoomDirty(room);
        }

        public static void MarkTableDirty(UndertaleData data, string tableName)
        {
            var owner = data ?? DataLoader.data;
            if (owner == null || string.IsNullOrEmpty(tableName)) return;
            s_tracking.GetOrCreateValue(owner).MarkTableDirty(tableName);
        }

        public static void InvalidateGmlCache(UndertaleCode code)
        {
            if (code != null) s_gmlCache.Remove(code);
        }

        // ============================================================
        // Trampolines: UndertaleModLib.UndertaleDataExtensionMethods
        // ============================================================

        /// <summary>
        /// Trampoline target for UndertaleDataExtensionMethods.ByName&lt;T&gt;(IList&lt;T&gt;, string, bool)
        /// </summary>
        public static T ByName<T>(IList<T> list, string name, bool ignoreCase = false) where T : UndertaleNamedResource
        {
            if (list == null || name == null) return default(T);
            var index = GenericIndexTable<T>.Table.GetOrCreateValue(list);
            return index.Lookup(list, name, ignoreCase);
        }

        /// <summary>
        /// Trampoline target for UndertaleDataExtensionMethods.For(IList&lt;UndertaleCodeLocals&gt;, UndertaleCode)
        /// </summary>
        public static UndertaleCodeLocals CodeLocalsFor(IList<UndertaleCodeLocals> list, UndertaleCode code)
        {
            if (list == null || code == null) return null;
            var index = s_codeLocalsIndexes.GetOrCreateValue(list);
            return index.Lookup(list, code);
        }

        /// <summary>
        /// Trampoline target for UndertaleDataExtensionMethods.MakeString(IList&lt;UndertaleString&gt;, string, bool)
        /// </summary>
        public static UndertaleString MakeString(IList<UndertaleString> list, string content, bool createNew = false)
        {
            if (content == null) throw new ArgumentNullException(nameof(content));
            if (list == null) throw new ArgumentNullException(nameof(list));
            var index = s_stringIndexes.GetOrCreateValue(list);
            return index.MakeString(list, content, createNew);
        }

        /// <summary>
        /// Trampoline target for UndertaleDataExtensionMethods.MakeString(IList&lt;UndertaleString&gt;, string, out int)
        /// </summary>
        public static UndertaleString MakeString(IList<UndertaleString> list, string content, out int index)
        {
            if (content == null) throw new ArgumentNullException(nameof(content));
            if (list == null) throw new ArgumentNullException(nameof(list));
            var strIndex = s_stringIndexes.GetOrCreateValue(list);
            return strIndex.MakeString(list, content, out index);
        }

        /// <summary>
        /// Trampoline target for UndertaleDataExtensionMethods.EnsureDefined(IList&lt;UndertaleFunction&gt;, string, IList&lt;UndertaleString&gt;, bool)
        /// </summary>
        public static UndertaleFunction EnsureDefinedFunction(
            IList<UndertaleFunction> list,
            string name,
            IList<UndertaleString> strg,
            bool fast = false)
        {
            UndertaleFunction func = fast ? null : ByName(list, name, false);
            if (func == null)
            {
                var str = MakeString(strg, name, out int id);
                func = new UndertaleFunction
                {
                    Name = str,
                    NameStringID = id
                };
                list.Add(func);
                GenericIndexTable<UndertaleFunction>.Table.GetOrCreateValue(list).NotifyAdded(list, func);
            }
            return func;
        }

        /// <summary>
        /// Trampoline target for UndertaleDataExtensionMethods.EnsureDefined(IList&lt;UndertaleVariable&gt;, string, InstanceType, bool, IList&lt;UndertaleString&gt;, UndertaleData, bool)
        /// </summary>
        public static UndertaleVariable EnsureDefinedVariable(
            IList<UndertaleVariable> list,
            string name,
            UndertaleInstruction.InstanceType inst,
            bool isBuiltin,
            IList<UndertaleString> strg,
            UndertaleData data,
            bool fast = false)
        {
            if (inst == UndertaleInstruction.InstanceType.Local)
                throw new InvalidOperationException("Use DefineLocal instead");

            bool bytecode14 = data?.GeneralInfo?.BytecodeVersion <= 14;
            if (bytecode14)
                inst = UndertaleInstruction.InstanceType.Undefined;

            var varIdx = s_variableIndexes.GetOrCreateValue(list);
            UndertaleVariable variable = fast ? null : varIdx.FindByNameAndInst(list, name, inst);
            if (variable == null)
            {
                var str = MakeString(strg, name, out int nameStringId);
                uint varId = data.VarCount1;
                if (!bytecode14)
                {
                    if (data.IsVersionAtLeast(2, 3))
                    {
                        if (!isBuiltin)
                        {
                            data.VarCount1++;
                            data.VarCount2 = data.VarCount1;
                        }
                        varId = (uint)nameStringId;
                    }
                    else if (!data.DifferentVarCounts)
                    {
                        data.VarCount1++;
                        data.VarCount2++;
                    }
                    else
                    {
                        if (inst == UndertaleInstruction.InstanceType.Self && !isBuiltin)
                        {
                            varId = data.VarCount2;
                            data.VarCount2++;
                        }
                        else if (inst == UndertaleInstruction.InstanceType.Global)
                        {
                            data.VarCount1++;
                        }
                    }
                }

                variable = new UndertaleVariable
                {
                    Name = str,
                    InstanceType = inst,
                    VarID = bytecode14 ? 0 : (isBuiltin ? (int)UndertaleInstruction.InstanceType.Builtin : (int)varId),
                    NameStringID = nameStringId
                };
                int newListIdx = list.Count;
                list.Add(variable);
                varIdx.NotifyAdded(list, variable, newListIdx);
            }
            return variable;
        }

        // ============================================================
        // Trampolines: UndertaleCode mutation interception
        // ============================================================

        /// <summary>
        /// Trampoline target for UndertaleCode.Append(IList&lt;UndertaleInstruction&gt;)
        /// </summary>
        public static void CodeAppend(UndertaleCode self, IList<UndertaleInstruction> instructions)
        {
            if (self == null || self.ParentEntry != null) return;
            self.Instructions.AddRange(instructions);
            self.UpdateAddresses();
            OnCodeMutated(self);
        }

        /// <summary>
        /// Trampoline target for UndertaleCode.Replace(IList&lt;UndertaleInstruction&gt;)
        /// </summary>
        public static void CodeReplace(UndertaleCode self, IList<UndertaleInstruction> instructions)
        {
            if (self == null || self.ParentEntry != null) return;
            self.Instructions.Clear();
            self.Instructions.AddRange(instructions);
            self.UpdateAddresses();
            OnCodeMutated(self);
        }

        internal static void OnCodeMutated(UndertaleCode code)
        {
            if (code == null) return;
            var meta = s_codeMeta.GetOrCreateValue(code);
            meta.Revision++;
            var owner = meta.OwnerData ?? DataLoader.data;
            if (owner != null)
            {
                s_tracking.GetOrCreateValue(owner).MarkCodeDirty(code);
            }
            s_gmlCache.Remove(code);
            MslFastDecompile.OnCodeModified(owner, code);
        }

        // ============================================================
        // Trampolines: UndertaleModLib Assembler / Disassembler O(N) Fixes
        // ============================================================

        /// <summary>
        /// Trampoline target for UndertaleModLib.Decompiler.Assembler::ParseVariableReference(string, IList&lt;UndertaleVariable&gt;, Dictionary&lt;string, UndertaleVariable&gt;, ref InstanceType, UndertaleInstruction, UndertaleData)
        /// Replaces O(62,566) Enumerable.Where scan with O(1) VariableListIndex lookup.
        /// </summary>
        public static UndertaleInstruction.Reference<UndertaleVariable> AssemblerParseVariableReference(
            string str,
            IList<UndertaleVariable> vars,
            Dictionary<string, UndertaleVariable> localvars,
            ref UndertaleInstruction.InstanceType instance,
            UndertaleInstruction instr,
            UndertaleData data)
        {
            var varType = UndertaleInstruction.VariableType.Normal;
            var realinstance = instance;

            if (str[0] != '[')
            {
                string instStr = null;
                int dotIdx = str.IndexOf('.', StringComparison.InvariantCulture);
                if (dotIdx >= 0)
                {
                    instStr = str.Substring(0, dotIdx);
                    str = str.Substring(dotIdx + 1);
                    if (instStr == "") throw new Exception("Whoops?");
                }

                if (instStr != null)
                {
                    if (short.TryParse(instStr, out short instNum))
                    {
                        instance = (UndertaleInstruction.InstanceType)instNum;
                    }
                    else
                    {
                        instance = (UndertaleInstruction.InstanceType)Enum.Parse(typeof(UndertaleInstruction.InstanceType), instStr, true);
                    }
                }
                else
                {
                    instance = UndertaleInstruction.InstanceType.Undefined;
                }

                realinstance = instance;
                if (realinstance >= 0) realinstance = UndertaleInstruction.InstanceType.Self;
                else if (realinstance == UndertaleInstruction.InstanceType.Other) realinstance = UndertaleInstruction.InstanceType.Self;
                else if (realinstance == UndertaleInstruction.InstanceType.Arg) realinstance = UndertaleInstruction.InstanceType.Builtin;
                else if (realinstance == UndertaleInstruction.InstanceType.Builtin) realinstance = UndertaleInstruction.InstanceType.Self;
                else if (realinstance == UndertaleInstruction.InstanceType.Stacktop) realinstance = UndertaleInstruction.InstanceType.Self;
            }
            else
            {
                int closeIdx = str.IndexOf(']', StringComparison.InvariantCulture);
                if (closeIdx < 0) throw new Exception("Missing ']' character in variable reference");

                string typeStr = str.Substring(1, closeIdx - 1);
                str = str.Substring(closeIdx + 1);
                varType = (UndertaleInstruction.VariableType)Enum.Parse(typeof(UndertaleInstruction.VariableType), typeStr, true);

                int dotIdx = str.IndexOf('.', StringComparison.InvariantCulture);
                if (dotIdx >= 0)
                {
                    string instStr = str.Substring(0, dotIdx);
                    str = str.Substring(dotIdx + 1);
                    realinstance = (UndertaleInstruction.InstanceType)Enum.Parse(typeof(UndertaleInstruction.InstanceType), instStr, true);
                }
                else
                {
                    if (varType == UndertaleInstruction.VariableType.Array || varType == UndertaleInstruction.VariableType.StackTop)
                    {
                        throw new Exception("Old instruction format is incompatible (missing instance type in array or stacktop)");
                    }
                    if (realinstance >= 0 || realinstance == UndertaleInstruction.InstanceType.Other)
                    {
                        realinstance = UndertaleInstruction.InstanceType.Self;
                    }
                }
            }

            if (data?.GeneralInfo?.BytecodeVersion <= 14)
            {
                realinstance = UndertaleInstruction.InstanceType.Undefined;
            }

            UndertaleVariable found;
            if (realinstance == UndertaleInstruction.InstanceType.Local)
            {
                localvars.TryGetValue(str, out found);
            }
            else
            {
                found = s_variableIndexes.GetOrCreateValue(vars).FindByNameAndInst(vars, str, realinstance);
            }

            if (found == null)
            {
                throw new Exception("Bad variable: " + realinstance.ToString().ToLower(System.Globalization.CultureInfo.InvariantCulture) + "." + str);
            }
            return new UndertaleInstruction.Reference<UndertaleVariable>(found, varType);
        }

        /// <summary>
        /// Trampoline target for UndertaleModLib.Decompiler.Disassembler::AppendLocalVarDefinitionsToStringBuilder(StringBuilder, UndertaleCode, IList&lt;UndertaleVariable&gt;, UndertaleCodeLocals)
        /// Replaces O(62,566) vars.IndexOf scan with O(1) ReferenceEqualityComparer index lookup.
        /// </summary>
        public static void DisassemblerAppendLocalVarDefinitions(
            StringBuilder sb,
            UndertaleCode code,
            IList<UndertaleVariable> vars,
            UndertaleCodeLocals locals)
        {
            if (code.WeirdLocalFlag && locals == null) return;
            if (locals == null)
            {
                sb.AppendLine("; Missing code locals, possibly due to unsupported bytecode version or brand new code entry.");
                return;
            }

            var refVars = code.FindReferencedLocalVars();
            if (locals.Name != code.Name)
            {
                throw new Exception("Name of the locals block does not match name of the code block!");
            }

            Dictionary<(string Name, int VarId), UndertaleVariable> refMap = null;
            if (refVars != null && refVars.Count > 0)
            {
                refMap = new Dictionary<(string, int), UndertaleVariable>(refVars.Count);
                for (int i = 0; i < refVars.Count; i++)
                {
                    var rv = refVars[i];
                    var rn = rv?.Name?.Content;
                    if (rn != null) refMap.TryAdd((rn, rv.VarID), rv);
                }
            }

            var varIndex = s_variableIndexes.GetOrCreateValue(vars);
            var localList = locals.Locals;
            for (int i = 0; i < localList.Count; i++)
            {
                var arg = localList[i];
                string argName = arg.Name.Content;
                sb.Append(".localvar ").Append(arg.Index).Append(' ').Append(argName);
                if (refMap != null && refMap.TryGetValue((argName, (int)arg.Index), out var matched))
                {
                    int idx = varIndex.IndexOfRef(vars, matched);
                    sb.Append(' ').Append(idx);
                }
                sb.AppendLine();
            }
        }

        // ============================================================
        // Trampolines: ModShardLauncher.Msl & AssemblyWrapper
        // ============================================================

        /// <summary>
        /// Trampoline target for ModShardLauncher.Msl.GetUMTCodeFromFile(string)
        /// </summary>
        public static UndertaleCode MslGetUMTCodeFromFile(string fileName)
        {
            try
            {
                var data = DataLoader.data;
                var code = ByName(data.Code, fileName, false);
                if (code == null)
                {
                    ScriptChanges.RecordMissing(fileName);
                    throw new InvalidOperationException("Sequence contains no matching element: " + fileName);
                }
                if (VerboseLookupLogging)
                {
                    Log.Information(string.Format("Found function: {0}", code));
                }
                return code;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Something went wrong");
                throw;
            }
        }

        /// <summary>
        /// Trampoline target for ModShardLauncher.Msl.GetSprite(string)
        /// </summary>
        public static UndertaleSprite MslGetSprite(string name)
        {
            try
            {
                var sprite = ByName(DataLoader.data.Sprites, name, false);
                if (sprite == null)
                {
                    throw new InvalidOperationException("Sequence contains no matching element: " + name);
                }
                if (VerboseLookupLogging)
                {
                    Log.Information(string.Format("Found sprite: {0}", name));
                }
                return sprite;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Something went wrong");
                throw;
            }
        }

        /// <summary>
        /// Trampoline target for ModShardLauncher.Msl.GetObject(string)
        /// </summary>
        public static UndertaleGameObject MslGetObject(string name)
        {
            var obj = ByName(DataLoader.data.GameObjects, name, false);
            if (obj == null)
            {
                throw new InvalidOperationException("Sequence contains no matching element: " + name);
            }
            if (VerboseLookupLogging)
            {
                Log.Information(string.Format("Found gameObject: {0}", name));
            }
            return obj;
        }

        /// <summary>
        /// Trampoline target for ModShardLauncher.Msl.GetRoom(string)
        /// </summary>
        public static UndertaleRoom MslGetRoom(string name)
        {
            try
            {
                var room = ByName(DataLoader.data.Rooms, name, false);
                if (room == null)
                {
                    throw new InvalidOperationException("Sequence contains no matching element: " + name);
                }
                // Getting a room often precedes mutating it; conservatively mark dirty for L2 IO safety.
                MarkRoomDirty(DataLoader.data, room);
                if (VerboseLookupLogging)
                {
                    Log.Information("Found room " + name);
                }
                return room;
            }
            catch
            {
                Log.Error("Cannot find room " + name + ".");
                throw;
            }
        }

        /// <summary>
        /// Trampoline target for ModShardLauncher.Msl.GetVariable(string)
        /// </summary>
        public static UndertaleVariable MslGetVariable(string name)
        {
            try
            {
                var vars = DataLoader.data.Variables;
                var v = s_variableIndexes.GetOrCreateValue(vars).FindFirstByName(vars, name);
                if (v == null)
                {
                    throw new InvalidOperationException("Sequence contains no matching element: " + name);
                }
                if (VerboseLookupLogging)
                {
                    Log.Information(string.Format("Found variable: {0}", v));
                }
                return v;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Something went wrong");
                throw;
            }
        }

        /// <summary>
        /// Trampoline target for ModShardLauncher.Msl.CheckInstructionsVariables(UndertaleCode, string)
        /// </summary>
        public static void MslCheckInstructionsVariables(UndertaleCode originalCode, string instructions)
        {
            if (string.IsNullOrEmpty(instructions)) return;

            int start = 0;
            int len = instructions.Length;
            while (start < len)
            {
                int nl = instructions.IndexOf('\n', start);
                int end = nl >= 0 ? nl : len;
                int sliceLen = end - start;
                if (sliceLen >= 5)
                {
                    // Quick filter: original predicate checks line.Contains("pop.v")
                    int popIdx = instructions.IndexOf("pop.v", start, sliceLen, StringComparison.Ordinal);
                    if (popIdx >= 0)
                    {
                        string line = instructions.Substring(start, sliceLen);
                        var m = s_popVarRegex.Match(line);
                        if (m.Success)
                        {
                            string varScope = m.Groups["var"].Value;
                            string varName = m.Groups["name"].Value;
                            if (varScope == "self")
                            {
                                AssemblyWrapper.CheckRefVariableOrCreate(varName, UndertaleInstruction.InstanceType.Self);
                            }
                            else if (varScope == "global")
                            {
                                AssemblyWrapper.CheckRefVariableOrCreate(varName, UndertaleInstruction.InstanceType.Global);
                            }
                            else if (varScope == "local")
                            {
                                AssemblyWrapper.CheckRefLocalVariableOrCreate(originalCode, varName);
                            }
                            else
                            {
                                Log.Warning("Cannot infer the instance type of " + line + ". There is a risk it will lead to an undefined variable.");
                            }
                        }
                    }
                }
                start = nl >= 0 ? nl + 1 : len;
            }
        }

        /// <summary>
        /// Trampoline target for ModShardLauncher.AssemblyWrapper.CreateLocalVarAssemblyAsString(UndertaleCode)
        /// </summary>
        public static string AssemblyWrapperCreateLocalVarAssemblyAsString(UndertaleCode code)
        {
            var data = DataLoader.data;
            var referenced = code.FindReferencedLocalVars();
            var refNames = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < referenced.Count; i++)
            {
                var n = referenced[i]?.Name?.Content;
                if (n != null) refNames.Add(n);
            }

            var localsEntry = CodeLocalsFor(data.CodeLocals, code);
            if (localsEntry == null) return string.Empty;

            var vars = data.Variables;
            var varIndex = s_variableIndexes.GetOrCreateValue(vars);
            var sb = new StringBuilder();

            var locals = localsEntry.Locals;
            for (int i = 0; i < locals.Count; i++)
            {
                var localVar = locals[i];
                string localName = localVar.Name.Content;
                if (refNames.Contains(localName)) continue;

                sb.Append(".localvar ").Append(localVar.Index).Append(' ').Append(localName);
                if (varIndex.TryFindByNameAndVarId(vars, localName, (int)localVar.Index, out _, out int listIdx))
                {
                    sb.Append(' ').Append(listIdx).Append('\n');
                }
                else
                {
                    sb.Append('\n');
                }
            }

            if (sb.Length > 0 && VerboseLookupLogging)
            {
                Log.Information("New local var to inject.");
            }
            return sb.ToString();
        }

        /// <summary>
        /// Trampoline target for ModShardLauncher.AssemblyWrapper.GetStringOrCreate(string)
        /// </summary>
        public static UndertaleResourceById<UndertaleString, UndertaleChunkSTRG> AssemblyWrapperGetStringOrCreate(string name)
        {
            try
            {
                var str = MakeString(DataLoader.data.Strings, name, out int idx);
                var res = new UndertaleResourceById<UndertaleString, UndertaleChunkSTRG>(str, idx);
                if (VerboseLookupLogging)
                {
                    Log.Information(string.Format("Find string: {0}", res));
                }
                return res;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Something went wrong");
                throw;
            }
        }

        /// <summary>
        /// Trampoline target for ModShardLauncher.AssemblyWrapper.GetRefVariableOrCreate(string, InstanceType)
        /// </summary>
        public static UndertaleInstruction.Reference<UndertaleVariable> AssemblyWrapperGetRefVariableOrCreate(
            string name,
            UndertaleInstruction.InstanceType instanceType)
        {
            var vars = DataLoader.data.Variables;
            var existing = s_variableIndexes.GetOrCreateValue(vars).FindFirstByName(vars, name);
            UndertaleInstruction.Reference<UndertaleVariable> result = existing == null
                ? AssemblyWrapper.CreateRefVariable(name, instanceType)
                : new UndertaleInstruction.Reference<UndertaleVariable>(existing, UndertaleInstruction.VariableType.Normal);

            if (VerboseLookupLogging)
            {
                Log.Information(string.Format("Found variable: {0}", result));
            }
            return result;
        }

        // ============================================================
        // Trampolines: ModShardLauncher.Msl.DecompileLastGml / ClearLastGml
        // ============================================================

        /// <summary>
        /// Trampoline target for ModShardLauncher.Msl.ClearLastGml()
        /// No-op global wipe: revision + structural fingerprint tracking guarantees exact invalidation per UndertaleCode.
        /// </summary>
        public static void MslClearLastGml()
        {
            // Intentionally does NOT wipe the entire multi-entry GML cache on every call.
            // Mutations automatically invalidate only the affected UndertaleCode via CodeAppend/CodeReplace/MarkCodeDirty.
        }

        /// <summary>
        /// Trampoline target for ModShardLauncher.Msl.DecompileLastGml(UndertaleCode, GlobalDecompileContext, Action&lt;string&gt;)
        /// </summary>
        public static string MslDecompileLastGml(
            UndertaleCode code,
            GlobalDecompileContext context,
            Action<string> msgDelegate)
        {
            if (code == null) return string.Empty;
            if (msgDelegate != null)
            {
                return Decompiler.Decompile(code, context, msgDelegate);
            }

            long rev = GetCodeRevision(code);
            long fp = ComputeFastStructuralFingerprint(code);

            if (s_gmlCache.TryGetValue(code, out var entry) &&
                entry.Revision == rev &&
                ReferenceEquals(entry.Context, context) &&
                entry.StructuralFingerprint == fp &&
                entry.Source != null)
            {
                return entry.Source;
            }

            string source = Decompiler.Decompile(code, context, null);
            if (source != null && !source.StartsWith("/*", StringComparison.Ordinal))
            {
                var cached = s_gmlCache.GetOrCreateValue(code);
                cached.Revision = rev;
                cached.Context = context;
                cached.StructuralFingerprint = fp;
                cached.Source = source;
            }
            return source;
        }

        /// <summary>
        /// Trampoline target for H-MSL ModShardLauncher.Msl.GetCachedGmlText(string, UndertaleCode).
        /// Uses MslFastIndex's revision + structural fingerprint GML cache backed by MslFastDecompile's .vidx context.
        /// </summary>
        public static string MslGetCachedGmlText(string name, UndertaleCode code)
        {
            if (code == null) return string.Empty;
            var ctx = MslFastDecompile.GetFastDecompileContext();
            return MslDecompileLastGml(code, ctx, null) ?? string.Empty;
        }

        /// <summary>
        /// O(1) structural guard against rogue direct mutations of code.Instructions bypassing Append/Replace.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static long ComputeFastStructuralFingerprint(UndertaleCode code)
        {
            var ins = code.Instructions;
            int count = ins != null ? ins.Count : 0;
            unchecked
            {
                long h = ((long)count << 32) ^ code.Length ^ ((long)code.Offset << 16);
                if (count > 0)
                {
                    h = (h * 397) ^ HashInstruction(ins[0]);
                    if (count > 1)
                    {
                        h = (h * 397) ^ HashInstruction(ins[count >> 1]);
                        h = (h * 397) ^ HashInstruction(ins[count - 1]);
                    }
                    if (count > 8)
                    {
                        h = (h * 397) ^ HashInstruction(ins[count >> 2]);
                        h = (h * 397) ^ HashInstruction(ins[(count * 3) >> 2]);
                    }
                }
                return h;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static long HashInstruction(UndertaleInstruction inst)
        {
            if (inst == null) return 0;
            unchecked
            {
                long h = ((int)inst.Kind * 31) ^ ((int)inst.Type1 << 8) ^ ((int)inst.Type2 << 16) ^ (int)inst.Address;
                h = (h * 397) ^ inst.JumpOffset;
                h = (h * 397) ^ inst.ArgumentsCount;
                if (inst.Value != null)
                {
                    h = (h * 397) ^ RuntimeHelpers.GetHashCode(inst.Value);
                }
                if (inst.Destination?.Target != null)
                {
                    h = (h * 397) ^ RuntimeHelpers.GetHashCode(inst.Destination.Target);
                }
                if (inst.Function?.Target != null)
                {
                    h = (h * 397) ^ RuntimeHelpers.GetHashCode(inst.Function.Target);
                }
                return h;
            }
        }
    }
}
