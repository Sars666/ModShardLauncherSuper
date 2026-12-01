using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows;

namespace MslWorkbench
{
    public sealed class ModSourceSnapshot
    {
        public string Name;
        public string Path;
    }

    public sealed class ModInfoSnapshot
    {
        public object RawModFile;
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

    public sealed class MslBridge
    {
        private const BindingFlags AnyStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        private const BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        public Window MainWindow { get; private set; }
        public Assembly MslAssembly { get; private set; }
        public string MslVersion { get; private set; }
        public string UtmtVersion { get; private set; }

        private readonly Type _mainType;
        private readonly Type _dataLoaderType;
        private readonly Type _modLoaderType;
        private readonly Type _modFileType;
        private readonly Type _modType;
        private readonly Type _weaponType;
        private readonly Type _mslType;
        private readonly Type _logUtilsType;
        private readonly Type _lootUtilsType;
        private readonly Type _contextMenuUtilsType;
        private readonly Type _textureLoaderType;
        private readonly Type _patchStatusType;
        private readonly Type _serilogLogType;

        private readonly FieldInfo _mainModPageField;
        private readonly FieldInfo _mainModSourcePageField;
        private readonly FieldInfo _mainSettingsPageField;
        private readonly FieldInfo _mainSettingsField;
        private readonly MethodInfo _mainLogModListMethod;

        private readonly FieldInfo _dataField;
        private readonly FieldInfo _dataPathField;
        private readonly FieldInfo _savedDataPathField;
        private readonly FieldInfo _exportPathField;
        private readonly FieldInfo _lastCountContextField;
        private readonly EventInfo _fileMessageEvent;
        private readonly MethodInfo _loadUmtMethod;
        private readonly MethodInfo _saveTempWithUmtMethod;
        private readonly MethodInfo _exportItemsMethod;

        private readonly FieldInfo _creditsField;
        private readonly FieldInfo _disclaimersField;
        private readonly FieldInfo _menusField;
        private readonly MethodInfo _modLoaderInitMethod;
        private readonly MethodInfo _modLoaderLoadFilesMethod;
        private readonly MethodInfo _modLoaderPatchInnerFileMethod;
        private readonly MethodInfo _modLoaderLoadWeaponMethod;

        private readonly MethodInfo _logUtilsInjectLogMethod;
        private readonly MethodInfo _lootUtilsResetMethod;
        private readonly MethodInfo _lootUtilsInjectMethod;
        private readonly MethodInfo _lootUtilsSaveMethod;
        private readonly MethodInfo _contextReadLastMethod;
        private readonly MethodInfo _textureLoadMethod;

        private readonly MethodInfo _mslResetFastContextMethod;
        private readonly MethodInfo _mslGetStringGmlMethod;
        private readonly MethodInfo _mslAddDisclaimerRoomMethod;
        private readonly MethodInfo _mslChainDisclaimerRoomsMethod;
        private readonly MethodInfo _mslCreateMenuMethod;
        private readonly MethodInfo _mslAddFunctionMethod;

        private readonly FieldInfo _modFileNameField;
        private readonly FieldInfo _modFilePathField;
        private readonly FieldInfo _modFileAssemblyField;
        private readonly PropertyInfo _modFileVersionProp;
        private readonly PropertyInfo _modFileInstanceProp;
        private readonly PropertyInfo _modFileIsEnabledProp;
        private readonly PropertyInfo _modFilePatchStatusProp;
        private readonly PropertyInfo _modFileIconProp;
        private readonly MethodInfo _modPatchModMethod;
        private readonly PropertyInfo _modAuthorProp;
        private readonly PropertyInfo _modVersionProp;
        private readonly PropertyInfo _modTargetVersionProp;
        private readonly PropertyInfo _modDescProp;
        private readonly PropertyInfo _modShortDescProp;

        private readonly PropertyInfo _modInfosModsProp;
        private readonly PropertyInfo _modSourceInfosListProp;
        private readonly PropertyInfo _modSourceNameProp;
        private readonly PropertyInfo _modSourcePathProp;
        private readonly MethodInfo _utilsPackerPackMethod;
        private readonly FieldInfo _userSettingsLanguageField;
        private readonly FieldInfo _userSettingsEnableModsField;
        private readonly MethodInfo _userSettingsChangeLanguageMethod;
        private readonly MethodInfo _userSettingsSaveMethod;

        private readonly MethodInfo _logInfoStringMethod;
        private readonly MethodInfo _logWarnStringMethod;
        private readonly MethodInfo _logErrorExStringMethod;

        private readonly Type _undertaleIoType;
        private readonly PropertyInfo _undertaleIoIsDictClearedProp;
        private readonly FieldInfo _undertaleDataFormField;
        private readonly FieldInfo _undertaleFormChunksField;
        private readonly Type _undertaleListChunkInterface;
        private readonly MethodInfo _clearIndexDictMethod;

        public MslBridge(Window mainWindow)
        {
            if (mainWindow == null) throw new ArgumentNullException("mainWindow");
            MainWindow = mainWindow;
            _mainType = mainWindow.GetType();
            MslAssembly = _mainType.Assembly;

            MslVersion = (string)RequireField(_mainType, "mslVersion", AnyInstance).GetValue(mainWindow) ?? "unknown";
            UtmtVersion = (string)RequireField(_mainType, "utmtlibVersion", AnyInstance).GetValue(mainWindow) ?? "unknown";

            _dataLoaderType = RequireType("ModShardLauncher.DataLoader");
            _modLoaderType = RequireType("ModShardLauncher.ModLoader");
            _modFileType = RequireType("ModShardLauncher.ModFile");
            _modType = RequireType("ModShardLauncher.Mods.Mod");
            _weaponType = RequireType("ModShardLauncher.Mods.Weapon");
            _mslType = RequireType("ModShardLauncher.Msl");
            _logUtilsType = RequireType("ModShardLauncher.LogUtils");
            _lootUtilsType = RequireType("ModShardLauncher.LootUtils");
            _contextMenuUtilsType = RequireType("ModShardLauncher.ContextMenuUtils");
            _textureLoaderType = RequireType("ModShardLauncher.TextureLoader");
            _patchStatusType = RequireType("ModShardLauncher.PatchStatus");

            _mainModPageField = RequireField(_mainType, "ModPage", AnyInstance);
            _mainModSourcePageField = RequireField(_mainType, "ModSourcePage", AnyInstance);
            _mainSettingsPageField = RequireField(_mainType, "SettingsPage", AnyInstance);
            _mainSettingsField = RequireField(_mainType, "Settings", AnyStatic);
            _mainLogModListMethod = RequireMethod(_mainType, "LogModList", AnyInstance);

            _dataField = RequireField(_dataLoaderType, "data", AnyStatic);
            _dataPathField = RequireField(_dataLoaderType, "dataPath", AnyStatic);
            _savedDataPathField = RequireField(_dataLoaderType, "savedDataPath", AnyStatic);
            _exportPathField = RequireField(_dataLoaderType, "exportPath", AnyStatic);
            _lastCountContextField = RequireField(_dataLoaderType, "LastCountContext", AnyStatic);
            _fileMessageEvent = _dataLoaderType.GetEvent("FileMessageEvent", AnyStatic);
            _loadUmtMethod = RequireMethod(_dataLoaderType, "LoadUmt", AnyStatic);
            _saveTempWithUmtMethod = RequireMethod(_dataLoaderType, "SaveTempWithUmt", AnyStatic);
            _exportItemsMethod = RequireMethod(_dataLoaderType, "ExportItems", AnyStatic);

            _creditsField = RequireField(_modLoaderType, "Credits", AnyStatic);
            _disclaimersField = RequireField(_modLoaderType, "Disclaimers", AnyStatic);
            _menusField = RequireField(_modLoaderType, "Menus", AnyStatic);
            _modLoaderInitMethod = RequireMethod(_modLoaderType, "Initalize", AnyStatic);
            _modLoaderLoadFilesMethod = RequireMethod(_modLoaderType, "LoadFiles", AnyStatic);
            _modLoaderPatchInnerFileMethod = RequireMethod(_modLoaderType, "PatchInnerFile", AnyStatic);
            _modLoaderLoadWeaponMethod = RequireMethod(_modLoaderType, "LoadWeapon", AnyStatic);

            _logUtilsInjectLogMethod = RequireMethod(_logUtilsType, "InjectLog", AnyStatic);
            _lootUtilsResetMethod = RequireMethod(_lootUtilsType, "ResetLootTables", AnyStatic);
            _lootUtilsInjectMethod = RequireMethod(_lootUtilsType, "InjectLootScripts", AnyStatic);
            _lootUtilsSaveMethod = RequireMethod(_lootUtilsType, "SaveLootTables", AnyStatic);
            _contextReadLastMethod = RequireMethod(_contextMenuUtilsType, "ReadLastContextIndex", AnyStatic);
            _textureLoadMethod = RequireMethod(_textureLoaderType, "LoadTextures", AnyStatic);

            _mslResetFastContextMethod = _mslType.GetMethod("ResetFastDecompileContext", AnyStatic);
            _mslGetStringGmlMethod = _mslType.GetMethod("GetStringGMLFromFile", AnyStatic, null, new[] { typeof(string) }, null);
            _mslAddDisclaimerRoomMethod = RequireMethod(_mslType, "AddDisclaimerRoom", AnyStatic);
            _mslChainDisclaimerRoomsMethod = RequireMethod(_mslType, "ChainDisclaimerRooms", AnyStatic);
            _mslCreateMenuMethod = RequireMethod(_mslType, "CreateMenu", AnyStatic);
            _mslAddFunctionMethod = _mslType.GetMethods(AnyStatic).First(m =>
                m.Name == "AddFunction" &&
                m.GetParameters().Length == 2 &&
                m.GetParameters()[0].ParameterType == typeof(string) &&
                m.GetParameters()[1].ParameterType == typeof(string));

            _modFileNameField = RequireField(_modFileType, "Name", AnyInstance);
            _modFilePathField = RequireField(_modFileType, "Path", AnyInstance);
            _modFileAssemblyField = RequireField(_modFileType, "Assembly", AnyInstance);
            _modFileVersionProp = RequireProp(_modFileType, "Version");
            _modFileInstanceProp = RequireProp(_modFileType, "instance");
            _modFileIsEnabledProp = RequireProp(_modFileType, "isEnabled");
            _modFilePatchStatusProp = RequireProp(_modFileType, "PatchStatus");
            _modFileIconProp = RequireProp(_modFileType, "Icon");
            _modPatchModMethod = RequireMethod(_modType, "PatchMod", AnyInstance);
            _modAuthorProp = _modType.GetProperty("Author", AnyInstance);
            _modVersionProp = _modType.GetProperty("Version", AnyInstance);
            _modTargetVersionProp = _modType.GetProperty("TargetVersion", AnyInstance);
            _modDescProp = _modType.GetProperty("Description", AnyInstance);
            _modShortDescProp = _modType.GetProperty("ShortDesc", AnyInstance);

            var modInfosType = RequireType("ModShardLauncher.Controls.ModInfos");
            _modInfosModsProp = RequireProp(modInfosType, "Mods");

            var modSourceInfosType = RequireType("ModShardLauncher.Controls.ModSourceInfos");
            _modSourceInfosListProp = RequireProp(modSourceInfosType, "ModSources");
            var modSourceType = RequireType("ModShardLauncher.ModSource");
            _modSourceNameProp = RequireProp(modSourceType, "Name");
            _modSourcePathProp = RequireProp(modSourceType, "Path");
            var utilsPackerType = RequireType("ModShardLauncher.UtilsPacker");
            _utilsPackerPackMethod = RequireMethod(utilsPackerType, "Pack", AnyStatic);

            var userSettingsType = RequireType("ModShardLauncher.UserSettings");
            _userSettingsLanguageField = RequireField(userSettingsType, "Language", AnyInstance);
            _userSettingsEnableModsField = RequireField(userSettingsType, "EnableMods", AnyInstance);
            _userSettingsChangeLanguageMethod = RequireMethod(userSettingsType, "ChangeLanguage", AnyStatic);
            _userSettingsSaveMethod = RequireMethod(userSettingsType, "SaveSettings", AnyInstance);

            _serilogLogType = AppDomain.CurrentDomain.GetAssemblies()
                .Select(a => a.GetType("Serilog.Log", false))
                .FirstOrDefault(t => t != null);
            if (_serilogLogType != null)
            {
                _logInfoStringMethod = _serilogLogType.GetMethod("Information", new[] { typeof(string) });
                _logWarnStringMethod = _serilogLogType.GetMethod("Warning", new[] { typeof(string) });
                _logErrorExStringMethod = _serilogLogType.GetMethod("Error", new[] { typeof(Exception), typeof(string) });
            }

            var umtAssembly = _dataField.FieldType.Assembly;
            _undertaleIoType = umtAssembly.GetType("UndertaleModLib.UndertaleIO", false);
            if (_undertaleIoType != null)
            {
                _undertaleIoIsDictClearedProp = _undertaleIoType.GetProperty("IsDictionaryCleared", AnyStatic);
            }
            _undertaleDataFormField = _dataField.FieldType.GetField("FORM", AnyInstance);
            if (_undertaleDataFormField != null)
            {
                _undertaleFormChunksField = _undertaleDataFormField.FieldType.GetField("Chunks", AnyInstance);
            }
            _undertaleListChunkInterface = umtAssembly.GetType("UndertaleModLib.IUndertaleListChunk", false);
            if (_undertaleListChunkInterface != null)
            {
                _clearIndexDictMethod = _undertaleListChunkInterface.GetMethod("ClearIndexDict", AnyInstance);
            }
        }

        public bool HasFastDecompileCache
        {
            get { return _mslResetFastContextMethod != null; }
        }

        public object GetModSourcePage()
        {
            return _mainModSourcePageField.GetValue(MainWindow);
        }

        public object GetSettingsPage()
        {
            return _mainSettingsPageField.GetValue(MainWindow);
        }

        public bool IsDataLoaded()
        {
            var data = _dataField.GetValue(null);
            if (data == null || _undertaleDataFormField == null) return false;
            return _undertaleDataFormField.GetValue(data) != null;
        }

        public string LoadedDataPath
        {
            get { return _dataPathField.GetValue(null) as string; }
            set { _dataPathField.SetValue(null, value); }
        }

        public string SavedDataPath
        {
            get { return _savedDataPathField.GetValue(null) as string; }
            set { _savedDataPathField.SetValue(null, value); }
        }

        public List<ModInfoSnapshot> ReadLoadedModsOnUiThread()
        {
            var result = new List<ModInfoSnapshot>();
            var modPage = _mainModPageField.GetValue(MainWindow);
            if (modPage == null) return result;
            var mods = _modInfosModsProp.GetValue(modPage, null) as IEnumerable;
            if (mods == null) return result;

            foreach (var modFile in mods)
            {
                if (modFile == null) continue;
                var instance = _modFileInstanceProp.GetValue(modFile, null);
                var snap = new ModInfoSnapshot
                {
                    RawModFile = modFile,
                    Name = (_modFileNameField.GetValue(modFile) as string) ?? "",
                    Version = (_modFileVersionProp.GetValue(modFile, null) as string) ?? "",
                    Path = (_modFilePathField.GetValue(modFile) as string) ?? "",
                    IconBytes = _modFileIconProp.GetValue(modFile, null) as byte[],
                    IsEnabled = Convert.ToBoolean(_modFileIsEnabledProp.GetValue(modFile, null))
                };
                if (instance != null)
                {
                    snap.Author = SafePropString(_modAuthorProp, instance);
                    snap.ModVersion = SafePropString(_modVersionProp, instance);
                    snap.TargetVersion = SafePropString(_modTargetVersionProp, instance);
                    snap.Description = SafePropString(_modDescProp, instance);
                    snap.ShortDesc = SafePropString(_modShortDescProp, instance);
                }
                result.Add(snap);
            }
            return result;
        }

        public List<ModSourceSnapshot> ReadModSourcesOnUiThread()
        {
            var result = new List<ModSourceSnapshot>();
            var page = _mainModSourcePageField.GetValue(MainWindow);
            if (page == null) return result;
            var sources = _modSourceInfosListProp.GetValue(page, null) as IEnumerable;
            if (sources == null) return result;
            foreach (var s in sources)
            {
                if (s == null) continue;
                result.Add(new ModSourceSnapshot
                {
                    Name = (_modSourceNameProp.GetValue(s, null) as string) ?? "",
                    Path = (_modSourcePathProp.GetValue(s, null) as string) ?? ""
                });
            }
            return result;
        }

        public bool PackModSourceBackground(string sourcePath)
        {
            return Convert.ToBoolean(InvokeUnwrapped(_utilsPackerPackMethod, null, new object[] { sourcePath }));
        }

        public string GetUserLanguage()
        {
            var settings = _mainSettingsField.GetValue(null);
            if (settings == null) return "English";
            return (_userSettingsLanguageField.GetValue(settings) as string) ?? "English";
        }

        public void ChangeLanguageOnUiThread(int index)
        {
            InvokeUnwrapped(_userSettingsChangeLanguageMethod, null, new object[] { index });
            var settings = _mainSettingsField.GetValue(null);
            if (settings != null)
            {
                InvokeUnwrapped(_userSettingsSaveMethod, settings, null);
            }
        }

        public void ReloadModFilesOnUiThread()
        {
            InvokeUnwrapped(_modLoaderLoadFilesMethod, null, null);
        }

        public void SyncEnabledModsAndSaveSettingsOnUiThread(IList<object> orderedAllModFiles, IList<string> enabledNames)
        {
            var modPage = _mainModPageField.GetValue(MainWindow);
            var list = modPage != null ? _modInfosModsProp.GetValue(modPage, null) as IList : null;
            if (list != null && orderedAllModFiles != null)
            {
                list.Clear();
                foreach (var mf in orderedAllModFiles)
                {
                    list.Add(mf);
                }
            }

            var enabledSet = new HashSet<string>(enabledNames, StringComparer.OrdinalIgnoreCase);
            if (list != null)
            {
                foreach (var mf in list)
                {
                    var name = (_modFileNameField.GetValue(mf) as string) ?? "";
                    _modFileIsEnabledProp.SetValue(mf, enabledSet.Contains(name), null);
                }
            }

            var settings = _mainSettingsField.GetValue(null);
            if (settings != null)
            {
                var enableMods = _userSettingsEnableModsField.GetValue(settings) as IList;
                if (enableMods != null)
                {
                    enableMods.Clear();
                    foreach (var name in enabledNames)
                    {
                        enableMods.Add(name);
                    }
                }
                InvokeUnwrapped(_userSettingsSaveMethod, settings, null);
            }
        }

        public void SetModPatchStatus(object modFile, int statusValue)
        {
            var enumVal = Enum.ToObject(_patchStatusType, statusValue);
            _modFilePatchStatusProp.SetValue(modFile, enumVal, null);
        }

        public bool LoadBaseFileBackground(string filename)
        {
            _dataPathField.SetValue(null, filename);
            _exportPathField.SetValue(null, System.IO.Path.Combine(Directory.GetCurrentDirectory(), "export"));
            bool hadWarnings = Convert.ToBoolean(InvokeUnwrapped(_loadUmtMethod, null, new object[] { filename }));
            InvokeUnwrapped(_modLoaderInitMethod, null, null);
            InvokeUnwrapped(_lootUtilsResetMethod, null, null);
            int lastCtx = Convert.ToInt32(InvokeUnwrapped(_contextReadLastMethod, null, null));
            _lastCountContextField.SetValue(null, lastCtx);
            InvokeUnwrapped(_exportItemsMethod, null, new object[] { false });
            return hadWarnings;
        }

        public void ResetFastDecompileContext()
        {
            if (_mslResetFastContextMethod != null)
            {
                InvokeUnwrapped(_mslResetFastContextMethod, null, null);
            }
        }

        public void PreparePatchEnvironmentBackground()
        {
            InvokeUnwrapped(_logUtilsInjectLogMethod, null, null);
            InvokeUnwrapped(_modLoaderPatchInnerFileMethod, null, null);
            ResetFastDecompileContext();
            ClearStaticList(_creditsField);
            ClearStaticList(_disclaimersField);
            ClearStaticList(_menusField);
        }

        public void WarmupDecompilerBackground()
        {
            if (_mslGetStringGmlMethod == null) return;
            // Decompiling a standard game script that resolves global functions triggers the one-time
            // GlobalDecompileContext global-script scan & UTMT Decompiler JIT warm-up before Mod #1 runs.
            string[] candidates = { "gml_Object_o_inv_slot_Step_2", "gml_Object_o_msl_log_Create_0" };
            for (int i = 0; i < candidates.Length; i++)
            {
                try
                {
                    InvokeUnwrapped(_mslGetStringGmlMethod, null, new object[] { candidates[i] });
                    return;
                }
                catch
                {
                    // Try next candidate if script is absent in a custom data.win.
                }
            }
        }

        public void ApplySingleModBackground(object modFile, bool resetContextBeforeMod)
        {
            InvokeUnwrapped(_textureLoadMethod, null, new object[] { modFile });
            var instance = _modFileInstanceProp.GetValue(modFile, null);
            if (instance == null)
            {
                throw new InvalidOperationException("Mod instance is null.");
            }
            if (resetContextBeforeMod)
            {
                ResetFastDecompileContext();
            }
            InvokeUnwrapped(_modPatchModMethod, instance, null);

            var assembly = _modFileAssemblyField.GetValue(modFile) as Assembly;
            if (assembly != null)
            {
                var types = assembly.GetTypes();
                for (int i = 0; i < types.Length; i++)
                {
                    var t = types[i];
                    if (!t.IsAbstract && t.IsSubclassOf(_weaponType))
                    {
                        InvokeUnwrapped(_modLoaderLoadWeaponMethod, null, new object[] { t });
                    }
                }
            }
        }

        public void FinalizeModPatchesBackground()
        {
            ResetFastDecompileContext();

            var modNames = new List<string>();
            var authors = new List<string>();
            var credits = _creditsField.GetValue(null) as IEnumerable;
            if (credits != null)
            {
                foreach (var entry in credits)
                {
                    if (entry == null) continue;
                    var entryType = entry.GetType();
                    var f1 = entryType.GetField("Item1");
                    var f2 = entryType.GetField("Item2");
                    if (f1 != null)
                    {
                        var name = f1.GetValue(entry) as string;
                        modNames.Add(name);
                    }
                    if (f2 != null)
                    {
                        var arr = f2.GetValue(entry) as IEnumerable<string>;
                        if (arr != null)
                        {
                            foreach (var a in arr) authors.Add(a);
                        }
                    }
                }
            }

            InvokeUnwrapped(_mslAddDisclaimerRoomMethod, null, new object[]
            {
                modNames.ToArray(),
                authors.Distinct().ToArray()
            });
            InvokeUnwrapped(_mslChainDisclaimerRoomsMethod, null, new object[] { _disclaimersField.GetValue(null) });
            InvokeUnwrapped(_mslCreateMenuMethod, null, new object[] { _menusField.GetValue(null) });
            InvokeUnwrapped(_mslAddFunctionMethod, null, new object[]
            {
                "function msl_always_true() {\n    return true;\n}",
                "msl_always_true"
            });
            InvokeUnwrapped(_lootUtilsInjectMethod, null, null);
        }

        public void LogModListOnUiThread()
        {
            InvokeUnwrapped(_mainLogModListMethod, MainWindow, null);
        }

        public void SaveTempWithUmtBackground(string outputPath)
        {
            InvokeUnwrapped(_saveTempWithUmtMethod, null, new object[] { outputPath });
        }

        public void SaveLootTablesBackground(string outputDirectory)
        {
            InvokeUnwrapped(_lootUtilsSaveMethod, null, new object[] { outputDirectory });
        }

        public void ClearFailedSaveDictionariesBackground()
        {
            try
            {
                if (_undertaleIoIsDictClearedProp != null && Convert.ToBoolean(_undertaleIoIsDictClearedProp.GetValue(null, null)))
                {
                    return;
                }
                var data = _dataField.GetValue(null);
                if (data == null || _undertaleDataFormField == null || _undertaleFormChunksField == null || _clearIndexDictMethod == null)
                {
                    return;
                }
                var form = _undertaleDataFormField.GetValue(data);
                if (form == null) return;
                var chunksDict = _undertaleFormChunksField.GetValue(form) as IDictionary;
                if (chunksDict == null) return;
                foreach (var val in chunksDict.Values)
                {
                    if (val != null && _undertaleListChunkInterface != null && _undertaleListChunkInterface.IsInstanceOfType(val))
                    {
                        _clearIndexDictMethod.Invoke(val, null);
                    }
                }
                if (_undertaleIoIsDictClearedProp != null)
                {
                    _undertaleIoIsDictClearedProp.SetValue(null, true, null);
                }
            }
            catch
            {
                // Ignore secondary cleanup errors during save failure recovery.
            }
        }

        public IDisposable SubscribeFileMessages(Action<string> handler)
        {
            if (_fileMessageEvent == null || handler == null) return NoopDisposable.Instance;
            try
            {
                var del = Delegate.CreateDelegate(_fileMessageEvent.EventHandlerType, handler.Target, handler.Method);
                _fileMessageEvent.AddEventHandler(null, del);
                return new EventSubscription(_fileMessageEvent, del);
            }
            catch
            {
                return NoopDisposable.Instance;
            }
        }

        public void LogInfo(string message)
        {
            if (_logInfoStringMethod != null)
            {
                _logInfoStringMethod.Invoke(null, new object[] { message });
            }
        }

        public void LogWarning(string message)
        {
            if (_logWarnStringMethod != null)
            {
                _logWarnStringMethod.Invoke(null, new object[] { message });
            }
        }

        public void LogError(Exception ex, string message)
        {
            if (_logErrorExStringMethod != null)
            {
                _logErrorExStringMethod.Invoke(null, new object[] { ex, message });
            }
        }

        private static void ClearStaticList(FieldInfo field)
        {
            var list = field.GetValue(null) as IList;
            if (list != null)
            {
                list.Clear();
            }
            else
            {
                field.SetValue(null, Activator.CreateInstance(field.FieldType));
            }
        }

        private static string SafePropString(PropertyInfo prop, object instance)
        {
            if (prop == null || instance == null) return "";
            try { return (prop.GetValue(instance, null) as string) ?? ""; }
            catch { return ""; }
        }

        private static object InvokeUnwrapped(MethodInfo method, object target, object[] args)
        {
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

        private Type RequireType(string fullName)
        {
            var t = MslAssembly.GetType(fullName, false);
            if (t == null) throw new InvalidOperationException("Required MSL type not found: " + fullName);
            return t;
        }

        private static FieldInfo RequireField(Type type, string name, BindingFlags flags)
        {
            var f = type.GetField(name, flags);
            if (f == null) throw new InvalidOperationException("Required field not found: " + type.FullName + "." + name);
            return f;
        }

        private static PropertyInfo RequireProp(Type type, string name)
        {
            var p = type.GetProperty(name, AnyInstance | AnyStatic);
            if (p == null) throw new InvalidOperationException("Required property not found: " + type.FullName + "." + name);
            return p;
        }

        private static MethodInfo RequireMethod(Type type, string name, BindingFlags flags)
        {
            var m = type.GetMethod(name, flags);
            if (m == null) throw new InvalidOperationException("Required method not found: " + type.FullName + "." + name);
            return m;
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
                try { _evt.RemoveEventHandler(null, _del); }
                catch { }
            }
        }
    }
}
