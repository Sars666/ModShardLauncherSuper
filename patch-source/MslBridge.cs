using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using ModShardLauncher;
using ModShardLauncher.Mods;
using Serilog;
using UndertaleModLib;
using UndertaleModLib.Models;
using UndertaleModLib.Util;

namespace MslWorkbench
{
    public sealed class ModSourceSnapshot
    {
        public string Name;
        public string Path;
    }

    public sealed class ModInfoSnapshot
    {
        public ModFile RawModFile;
        public string Name;
        public string Version;
        public string Path;
        public string Author;
        public string ModVersion;
        public string TargetVersion;
        public string Description;
        public string ShortDesc;
        public byte[] IconBytes;
        public bool IsEnabled;
    }

    /// <summary>
    /// Decoupled registration point so perf-engine (L1/L2/L3) and compat-auditor hooks
    /// plug cleanly into PatchPipeline / MslBridge without cross-file merge conflicts.
    /// </summary>
    public static class EngineHooks
    {
        public static Func<string, bool, bool> TryAcquireResidentBase;
        public static Action<UndertaleData, string, bool> OnBaseLoaded;
        public static Action<UndertaleData> OnPatchRunStart;
        public static Action<bool> OnPatchRunFinished;
        public static Action<IReadOnlyList<ModFile>, CancellationToken> StartTexturePreload;
        public static Func<UndertaleData, ISet<UndertaleCode>> GetDirtyCodes;
        public static Func<UndertaleData, ISet<string>> GetDirtyTables;
        public static Func<UndertaleData, string, IReadOnlyList<ModFile>, bool, int> TryReplayPrefixCache;
        public static Action<UndertaleData, string, IReadOnlyList<ModFile>, int> SavePrefixCheckpoint;
        public static Func<UndertaleData, string, bool, CancellationToken, bool> TryFastWriteDataWin;
        public static Action<bool> SetEnableL2FastIO;
        public static Action<bool> SetForceColdRebuild;
        public static Action ClearAllRuntimeCaches;
    }

    public sealed class MslBridge
    {
        private const BindingFlags AnyStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        private const BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        public Window MainWindow { get; private set; }
        public Assembly MslAssembly { get; private set; }
        public string MslVersion { get; private set; }
        public string UtmtVersion { get; private set; }

        private readonly FieldInfo _mainModPageField;
        private readonly FieldInfo _mainModSourcePageField;
        private readonly FieldInfo _mainSettingsPageField;
        private readonly MethodInfo _mainLogModListMethod;

        // Cached reflective handles ONLY for non-public (private/internal) members in ModShardLauncher.dll
        private static readonly FieldInfo DataPathField = typeof(DataLoader).GetField("dataPath", AnyStatic);
        private static readonly FieldInfo SavedDataPathField = typeof(DataLoader).GetField("savedDataPath", AnyStatic);
        private static readonly FieldInfo ExportPathField = typeof(DataLoader).GetField("exportPath", AnyStatic);
        private static readonly MethodInfo LoadUmtMethod =
            typeof(DataLoader).GetMethod("LoadUmt", AnyStatic, null, new[] { typeof(string), typeof(bool) }, null)
            ?? typeof(DataLoader).GetMethod("LoadUmt", AnyStatic, null, new[] { typeof(string) }, null)
            ?? typeof(DataLoader).GetMethod("LoadUmt", AnyStatic);
        private static readonly MethodInfo ExportItemsMethod = typeof(DataLoader).GetMethod("ExportItems", AnyStatic);
        private static readonly EventInfo FileMessageEventInfo = typeof(DataLoader).GetEvent("FileMessageEvent", AnyStatic);

        private static readonly FieldInfo CreditsField = typeof(ModLoader).GetField("Credits", AnyStatic);
        private static readonly FieldInfo DisclaimersField = typeof(ModLoader).GetField("Disclaimers", AnyStatic);
        private static readonly FieldInfo MenusField = typeof(ModLoader).GetField("Menus", AnyStatic);
        private static readonly MethodInfo PatchInnerFileMethod = typeof(ModLoader).GetMethod("PatchInnerFile", AnyStatic);
        private static readonly MethodInfo BeginExplicitPatchSessionMethod = typeof(ModLoader).GetMethod("BeginExplicitPatchSession", AnyStatic);
        private static readonly MethodInfo BeginExplicitModPatchMethod = typeof(ModLoader).GetMethod("BeginExplicitModPatch", AnyStatic, null, new[] { typeof(ModFile) }, null);
        private static readonly MethodInfo CompleteCurrentModPatchMethod = typeof(ModLoader).GetMethod("CompleteCurrentModPatch", AnyStatic);
        private static readonly MethodInfo EndExplicitModPatchMethod = typeof(ModLoader).GetMethod("EndExplicitModPatch", AnyStatic);
        private static readonly MethodInfo ApplyExplicitDeclarativeOperationsMethod = typeof(ModLoader).GetMethod("ApplyExplicitDeclarativeOperations", AnyStatic);

        private static readonly MethodInfo ClearCodeCachesMethod = typeof(Msl).GetMethod("ClearCodeCaches", AnyStatic);
        private static readonly MethodInfo AddDisclaimerRoomMethod = typeof(Msl).GetMethod("AddDisclaimerRoom", AnyStatic);
        private static readonly MethodInfo ChainDisclaimerRoomsMethod = typeof(Msl).GetMethod("ChainDisclaimerRooms", AnyStatic);
        private static readonly MethodInfo CreateMenuMethod = typeof(Msl).GetMethod("CreateMenu", AnyStatic);

        private static readonly MethodInfo ReadLastContextIndexMethod =
            typeof(DataLoader).Assembly.GetType("ModShardLauncher.ContextMenuUtils")?.GetMethod("ReadLastContextIndex", AnyStatic);

        private readonly Dictionary<string, ValidationBaseline> _baselineCache = new Dictionary<string, ValidationBaseline>(StringComparer.OrdinalIgnoreCase);

        static MslBridge()
        {
            // Ensure perf-engine + compat texture preload hooks are always wired.
            MslFastIO.RegisterEngineHooks();
            EngineHooks.StartTexturePreload = (mods, ct) =>
            {
                if (mods != null && mods.Count > 0)
                {
                    _ = MslFastTextureLoader.PreloadTexturesAsync(mods);
                }
            };
        }

        public MslBridge(Window mainWindow)
        {
            if (mainWindow == null) throw new ArgumentNullException(nameof(mainWindow));
            MainWindow = mainWindow;
            var mainType = mainWindow.GetType();
            MslAssembly = mainType.Assembly;

            MslVersion = (mainType.GetField("mslVersion", AnyInstance)?.GetValue(mainWindow) as string) ?? "v" + (Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "2.1.0") + "-super";
            UtmtVersion = (mainType.GetField("utmtlibVersion", AnyInstance)?.GetValue(mainWindow) as string)
                ?? (typeof(UndertaleCode).Assembly.GetName().Version?.ToString() ?? "0.6.1");

            _mainModPageField = mainType.GetField("ModPage", AnyInstance);
            _mainModSourcePageField = mainType.GetField("ModSourcePage", AnyInstance);
            _mainSettingsPageField = mainType.GetField("SettingsPage", AnyInstance);
            _mainLogModListMethod = mainType.GetMethod("LogModList", AnyInstance);
        }

        private MslBridge()
        {
            MainWindow = null;
            MslAssembly = typeof(ModLoader).Assembly;
            MslVersion = "v" + (Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "2.1.0") + "-super";
            UtmtVersion = typeof(UndertaleCode).Assembly.GetName().Version?.ToString() ?? "0.6.1";
        }

        public static MslBridge CreateHeadless() => new MslBridge();

        public bool HasFastDecompileCache => true;

        public UndertaleData CurrentData => DataLoader.data;

        public bool IsDataLoaded()
        {
            var data = DataLoader.data;
            return data != null && data.FORM != null;
        }

        public string LoadedDataPath
        {
            get => DataPathField?.GetValue(null) as string;
            set => DataPathField?.SetValue(null, value);
        }

        public string SavedDataPath
        {
            get => SavedDataPathField?.GetValue(null) as string;
            set => SavedDataPathField?.SetValue(null, value);
        }

        public List<ModInfoSnapshot> ReadLoadedModsOnUiThread()
        {
            var result = new List<ModInfoSnapshot>();
            if (MainWindow == null || _mainModPageField == null) return result;
            var modPage = _mainModPageField.GetValue(MainWindow) as ModShardLauncher.Controls.ModInfos;
            var mods = modPage?.Mods;
            if (mods == null) return result;

            foreach (var modFile in mods)
            {
                if (modFile == null) continue;
                var instance = modFile.instance;
                var snap = new ModInfoSnapshot
                {
                    RawModFile = modFile,
                    Name = modFile.Name ?? "",
                    Version = modFile.Version ?? "",
                    Path = modFile.Path ?? "",
                    IconBytes = modFile.Icon,
                    IsEnabled = modFile.isEnabled
                };
                if (instance != null)
                {
                    snap.Author = SafeString(() => instance.Author);
                    snap.ModVersion = SafeString(() => instance.Version);
                    snap.TargetVersion = SafeString(() => instance.TargetVersion);
                    snap.Description = SafeString(() => instance.Description);
                    snap.ShortDesc = SafeString(() => instance.ShortDesc);
                }
                result.Add(snap);
            }
            return result;
        }

        public List<ModSourceSnapshot> ReadModSourcesOnUiThread()
        {
            var result = new List<ModSourceSnapshot>();
            if (MainWindow == null || _mainModSourcePageField == null) return result;
            var page = _mainModSourcePageField.GetValue(MainWindow) as ModShardLauncher.Controls.ModSourceInfos;
            var sources = page?.ModSources;
            if (sources == null) return result;
            foreach (var s in sources)
            {
                if (s == null) continue;
                result.Add(new ModSourceSnapshot
                {
                    Name = s.Name ?? "",
                    Path = s.Path ?? ""
                });
            }
            return result;
        }

        public bool PackModSourceBackground(string sourcePath)
        {
            return UtilsPacker.Pack(sourcePath);
        }

        public string GetUserLanguage()
        {
            var settings = Main.Settings;
            if (settings == null) return "Chinese";
            return settings.Language ?? "Chinese";
        }

        public void ChangeLanguageOnUiThread(int index)
        {
            UserSettings.ChangeLanguage(index);
            if (Main.Settings != null)
            {
                SafeSettings.SaveSettings(Main.Settings);
            }
        }

        public void ReloadModFilesOnUiThread()
        {
            ModLoader.LoadFiles();
        }

        public void SyncEnabledModsAndSaveSettingsOnUiThread(IList<ModFile> orderedAllModFiles, IList<string> enabledNames)
        {
            if (MainWindow != null && _mainModPageField != null)
            {
                var modPage = _mainModPageField.GetValue(MainWindow) as ModShardLauncher.Controls.ModInfos;
                var list = modPage?.Mods;
                if (list != null && orderedAllModFiles != null)
                {
                    list.Clear();
                    foreach (var mf in orderedAllModFiles) list.Add(mf);
                }

                var enabledSet = new HashSet<string>(enabledNames, StringComparer.OrdinalIgnoreCase);
                if (list != null)
                {
                    foreach (var mf in list)
                    {
                        mf.isEnabled = enabledSet.Contains(mf.Name ?? "");
                    }
                }
            }

            SaveEnabledOrder(enabledNames);
        }

        public void SaveEnabledOrder(IList<string> enabledNames)
        {
            var settings = Main.Settings;
            if (settings != null)
            {
                if (settings.EnableMods == null) settings.EnableMods = new List<string>();
                settings.EnableMods.Clear();
                foreach (var name in enabledNames) settings.EnableMods.Add(name);
                SafeSettings.SaveSettings(settings);
            }
        }

        public void SetModPatchStatus(ModFile modFile, int statusValue)
        {
            if (modFile == null) return;
            modFile.PatchStatus = (PatchStatus)statusValue;
        }

        public bool LoadBaseFileBackground(string filename, bool forceCold = false)
        {
            string launcherDir = WorkbenchConfig.GetLauncherDirectory();
            DataPathField?.SetValue(null, filename);
            ExportPathField?.SetValue(null, Path.Combine(launcherDir, "export"));

            if (!forceCold && EngineHooks.TryAcquireResidentBase != null && EngineHooks.TryAcquireResidentBase(filename, false))
            {
                ModLoader.Initalize();
                LootUtils.ResetLootTables();
                if (ReadLastContextIndexMethod != null)
                {
                    DataLoader.LastCountContext = Convert.ToInt32(InvokeUnwrapped(ReadLastContextIndexMethod, null, null));
                }
                EngineHooks.OnBaseLoaded?.Invoke(DataLoader.data, filename, false);
                return false;
            }

            object[] loadArgs = LoadUmtMethod != null && LoadUmtMethod.GetParameters().Length == 2
                ? new object[] { filename, true }
                : new object[] { filename };
            bool hadWarnings = Convert.ToBoolean(InvokeUnwrapped(LoadUmtMethod, null, loadArgs));
            ModLoader.Initalize();
            LootUtils.ResetLootTables();
            if (ReadLastContextIndexMethod != null)
            {
                DataLoader.LastCountContext = Convert.ToInt32(InvokeUnwrapped(ReadLastContextIndexMethod, null, null));
            }
            if (ExportItemsMethod != null && ExportItemsMethod.GetParameters().Length == 1)
            {
                InvokeUnwrapped(ExportItemsMethod, null, new object[] { false });
            }
            EngineHooks.OnBaseLoaded?.Invoke(DataLoader.data, filename, forceCold);
            return hadWarnings;
        }

        public ValidationBaseline GetOrCaptureBaseline(string basePath, UndertaleData cleanBaseData, bool forceCold)
        {
            if (cleanBaseData == null) return null;
            if (!forceCold && !string.IsNullOrEmpty(basePath) && _baselineCache.TryGetValue(basePath, out var cached))
            {
                return cached;
            }
            var captured = ValidationBaseline.Capture(cleanBaseData);
            if (!string.IsNullOrEmpty(basePath))
            {
                _baselineCache[basePath] = captured;
            }
            return captured;
        }

        public void ResetFastDecompileContext()
        {
            MslFastDecompile.ResetFastDecompileContext();
        }

        public void PreparePatchEnvironmentBackground()
        {
            // Clear ALL per-run static containers so cancelled/failed runs can never leak into subsequent runs.
            ClearStaticList(CreditsField);
            ClearStaticList(DisclaimersField);
            ClearStaticList(MenusField);
            ModLoader.ScriptCallbacks?.Clear();
            LootUtils.ResetLootTables();
            ClearTextureLoaderStatics();
            InvokeUnwrapped(ClearCodeCachesMethod, null, null);
            InvokeUnwrapped(BeginExplicitPatchSessionMethod, null, null);

            // Idempotent log injection (safe even if base already contains log helper).
            if (!SafeSettings.IsLogAlreadyInjected())
            {
                LogUtils.InjectLog();
            }
            InvokeUnwrapped(PatchInnerFileMethod, null, null);
            EngineHooks.OnPatchRunStart?.Invoke(DataLoader.data);
        }

        public void ApplySingleModBackground(ModFile modFile)
        {
            if (modFile == null) throw new ArgumentNullException(nameof(modFile));
            bool explicitActive = false;
            if (BeginExplicitModPatchMethod != null)
            {
                InvokeUnwrapped(BeginExplicitModPatchMethod, null, new object[] { modFile });
                explicitActive = true;
            }
            try
            {
                TextureLoader.LoadTextures(modFile);
                var instance = modFile.instance;
                if (instance == null)
                {
                    throw new InvalidOperationException("Mod instance is null for " + modFile.Name);
                }

                // NOTE: Intentionally do NOT call ResetFastDecompileContext() between mods!
                // MslFastDecompile incrementally invalidates only mutated scripts.
                instance.PatchMod();
                InvokeUnwrapped(CompleteCurrentModPatchMethod, null, null);

                var assembly = modFile.Assembly;
                if (assembly != null)
                {
                    var types = assembly.GetTypes();
                    for (int i = 0; i < types.Length; i++)
                    {
                        var t = types[i];
                        if (!t.IsAbstract && t.IsSubclassOf(typeof(Weapon)))
                        {
                            ModLoader.LoadWeapon(t);
                        }
                    }
                }
            }
            finally
            {
                if (explicitActive)
                {
                    try { InvokeUnwrapped(EndExplicitModPatchMethod, null, null); } catch { }
                }
            }
        }

        public void FinalizeModPatchesBackground()
        {
            InvokeUnwrapped(ApplyExplicitDeclarativeOperationsMethod, null, null);
            var modNames = new List<string>();
            var authors = new List<string>();
            if (CreditsField?.GetValue(null) is IList<(string, string[])> credits)
            {
                for (int i = 0; i < credits.Count; i++)
                {
                    var entry = credits[i];
                    modNames.Add(entry.Item1);
                    if (entry.Item2 != null)
                    {
                        for (int j = 0; j < entry.Item2.Length; j++) authors.Add(entry.Item2[j]);
                    }
                }
            }

            InvokeUnwrapped(AddDisclaimerRoomMethod, null, new object[] { modNames.ToArray(), authors.Distinct().ToArray() });
            InvokeUnwrapped(ChainDisclaimerRoomsMethod, null, new object[] { DisclaimersField?.GetValue(null) });
            InvokeUnwrapped(CreateMenuMethod, null, new object[] { MenusField?.GetValue(null) });
            Msl.AddFunction("function msl_always_true() {\n    return true;\n}", "msl_always_true");
            LootUtils.InjectLootScripts();
        }

        public void LogModListOnUiThread()
        {
            if (MainWindow != null && _mainLogModListMethod != null)
            {
                _mainLogModListMethod.Invoke(MainWindow, null);
            }
        }

        public void WriteDataWinToTempBackground(string tempPath, bool enableL2FastIO, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            if (EngineHooks.TryFastWriteDataWin != null &&
                EngineHooks.TryFastWriteDataWin(DataLoader.data, tempPath, enableL2FastIO, ct))
            {
                return;
            }

            // Standard buffered + cancellable write path (L1 fallback)
            try
            {
                using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 4 * 1024 * 1024))
                using (var cancellable = new CancellableWriteStream(fs, ct))
                {
                    UndertaleIO.Write(cancellable, DataLoader.data, msg =>
                    {
                        ct.ThrowIfCancellationRequested();
                        RaiseFileMessage(msg);
                    });
                }
            }
            finally
            {
                QoiConverter.ClearSharedBuffer();
            }
        }

        public void SaveLootTablesBackground(string outputDirectory)
        {
            LootUtils.SaveLootTables(outputDirectory);
        }

        public void ClearFailedSaveDictionariesBackground()
        {
            try
            {
                if (!UndertaleIO.IsDictionaryCleared)
                {
                    var data = DataLoader.data;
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
                }
            }
            catch
            {
            }
            finally
            {
                try { QoiConverter.ClearSharedBuffer(); } catch { }
            }
        }

        public void CleanupAfterRun(bool keepResidentBase)
        {
            try
            {
                ClearTextureLoaderStatics();
                QoiConverter.ClearSharedBuffer();
                EngineHooks.OnPatchRunFinished?.Invoke(keepResidentBase);
            }
            catch
            {
            }
        }

        private static void ClearTextureLoaderStatics()
        {
            try
            {
                var stField = typeof(TextureLoader).GetField("SourceTextures", AnyStatic);
                (stField?.GetValue(null) as IList)?.Clear();
                var atField = typeof(TextureLoader).GetField("Atlasses", AnyStatic);
                (atField?.GetValue(null) as IList)?.Clear();
            }
            catch
            {
            }
        }

        private static void RaiseFileMessage(string msg)
        {
            try
            {
                var evtField = typeof(DataLoader).GetField("FileMessageEvent", AnyStatic);
                var del = evtField?.GetValue(null) as Delegate;
                del?.DynamicInvoke(msg);
            }
            catch
            {
            }
        }

        public IDisposable SubscribeFileMessages(Action<string> handler)
        {
            if (handler == null || FileMessageEventInfo == null) return NoopDisposable.Instance;
            try
            {
                var del = Delegate.CreateDelegate(FileMessageEventInfo.EventHandlerType, handler.Target, handler.Method);
                FileMessageEventInfo.AddEventHandler(null, del);
                return new EventSubscription(FileMessageEventInfo, del);
            }
            catch
            {
                return NoopDisposable.Instance;
            }
        }

        private static void ClearStaticList(FieldInfo field)
        {
            if (field == null) return;
            var list = field.GetValue(null) as IList;
            if (list != null) list.Clear();
            else field.SetValue(null, Activator.CreateInstance(field.FieldType));
        }

        private static object InvokeUnwrapped(MethodInfo method, object target, object[] args)
        {
            if (method == null) return null;
            try
            {
                return method.Invoke(target, args);
            }
            catch (TargetInvocationException tie)
            {
                if (tie.InnerException != null) throw tie.InnerException;
                throw;
            }
        }

        public void LogInfo(string message) => Log.Information(message);
        public void LogWarning(string message) => Log.Warning(message);
        public void LogError(Exception ex, string message) => Log.Error(ex, message);

        private static string SafeString(Func<string> getter)
        {
            try { return getter() ?? ""; }
            catch { return ""; }
        }

        private sealed class NoopDisposable : IDisposable
        {
            public static readonly NoopDisposable Instance = new NoopDisposable();
            public void Dispose() { }
        }

        private sealed class EventSubscription : IDisposable
        {
            private readonly EventInfo _evt;
            private readonly Delegate _del;
            private bool _disposed;

            public EventSubscription(EventInfo evt, Delegate del)
            {
                _evt = evt;
                _del = del;
            }

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                try { _evt.RemoveEventHandler(null, _del); } catch { }
            }
        }
    }
}
