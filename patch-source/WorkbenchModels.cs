using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ModShardLauncher;
using Newtonsoft.Json;
using Serilog;

namespace MslWorkbench
{
    public enum ModRunState
    {
        Idle,
        Pending,
        Running,
        Succeeded,
        Failed
    }

    public enum PipelineStage
    {
        Idle,
        LoadingBase,
        PreparingPatch,
        PatchingMods,
        FinalizingPatch,
        PatchCompleted,
        WritingFile,
        WriteSucceeded,
        Cancelled,
        Failed
    }

    public sealed class ModEntryViewModel : INotifyPropertyChanged
    {
        private static readonly Brush BrushMissing = Freeze(205, 92, 92);
        private static readonly Brush BrushPending = Freeze(154, 163, 184);
        private static readonly Brush BrushRunning = Freeze(235, 184, 82);
        private static readonly Brush BrushSucceeded = Freeze(84, 198, 132);
        private static readonly Brush BrushFailed = Freeze(232, 99, 99);
        private static readonly Brush BrushIdle = Freeze(138, 148, 170);

        private static Brush Freeze(byte r, byte g, byte b)
        {
            var br = new SolidColorBrush(Color.FromRgb(r, g, b));
            br.Freeze();
            return br;
        }

        private bool _isSelected;
        private bool _canEditSelection = true;
        private bool _isExpanded;
        private int _orderNumber;
        private ModRunState _runState;
        private long _elapsedMs;
        private bool _fileExists;

        public object RawModFile { get; set; }
        public string Name { get; set; }
        public string BuildMslVersion { get; set; }
        public string SmlPath { get; set; }
        public string Author { get; set; }
        public string ModVersion { get; set; }
        public string TargetVersion { get; set; }
        public string Description { get; set; }
        public string ShortDesc { get; set; }
        public ImageSource IconImage { get; set; }

        public bool CanEditSelection
        {
            get => _canEditSelection;
            set
            {
                if (_canEditSelection == value) return;
                _canEditSelection = value;
                OnPropertyChanged(nameof(CanEditSelection));
            }
        }

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected == value) return;
                _isSelected = value;
                OnPropertyChanged(nameof(IsSelected));
            }
        }

        public int OrderNumber
        {
            get => _orderNumber;
            set
            {
                if (_orderNumber == value) return;
                _orderNumber = value;
                OnPropertyChanged(nameof(OrderNumber));
                OnPropertyChanged(nameof(OrderLabel));
            }
        }

        public string OrderLabel => _orderNumber > 0 ? "#" + _orderNumber : "";

        public bool FileExists
        {
            get => _fileExists;
            set
            {
                if (_fileExists == value) return;
                _fileExists = value;
                OnPropertyChanged(nameof(FileExists));
                OnPropertyChanged(nameof(StatusText));
                OnPropertyChanged(nameof(StatusBrush));
            }
        }

        public ModRunState RunState
        {
            get => _runState;
            set
            {
                if (_runState == value) return;
                _runState = value;
                OnPropertyChanged(nameof(RunState));
                OnPropertyChanged(nameof(StatusText));
                OnPropertyChanged(nameof(StatusBrush));
            }
        }

        public long ElapsedMs
        {
            get => _elapsedMs;
            set
            {
                if (_elapsedMs == value) return;
                _elapsedMs = value;
                OnPropertyChanged(nameof(ElapsedMs));
                OnPropertyChanged(nameof(StatusText));
            }
        }

        private string _gameVersionForCompare = "";

        public string GameVersionForCompare => _gameVersionForCompare;

        public string VersionMismatchText
        {
            get
            {
                if (!GameEnvironmentInfo.IsVersionMismatch(TargetVersion, _gameVersionForCompare)) return "";
                return Loc.Fmt("mod_ver_mismatch", TargetVersion.Trim(), _gameVersionForCompare);
            }
        }

        public System.Windows.Visibility VersionMismatchVisibility
        {
            get
            {
                return GameEnvironmentInfo.IsVersionMismatch(TargetVersion, _gameVersionForCompare)
                    ? System.Windows.Visibility.Visible
                    : System.Windows.Visibility.Collapsed;
            }
        }

        public void UpdateGameVersionCompatibility(string gameVersion)
        {
            var next = gameVersion ?? "";
            if (_gameVersionForCompare == next) return;
            _gameVersionForCompare = next;
            OnPropertyChanged(nameof(VersionMismatchText));
            OnPropertyChanged(nameof(VersionMismatchVisibility));
        }

        public string Subtitle
        {
            get
            {
                var parts = new List<string>();
                if (!string.IsNullOrWhiteSpace(Author)) parts.Add(Loc.Get("author_prefix") + Author);
                if (!string.IsNullOrWhiteSpace(ModVersion)) parts.Add("v" + ModVersion);
                if (!string.IsNullOrWhiteSpace(TargetVersion)) parts.Add(Loc.Get("game_prefix") + TargetVersion);
                return parts.Count > 0 ? string.Join("  ·  ", parts) : Path.GetFileName(SmlPath ?? "");
            }
        }

        public string SummaryText
        {
            get
            {
                if (!IsPlaceholderText(ShortDesc)) return ShortDesc.Trim();
                if (!IsPlaceholderText(Description))
                {
                    var single = Description.Replace("\r", " ").Replace("\n", " ").Trim();
                    return single.Length > 100 ? single.Substring(0, 100) + "..." : single;
                }
                return "";
            }
        }

        public bool IsExpanded
        {
            get => _isExpanded;
            set
            {
                if (_isExpanded == value) return;
                _isExpanded = value;
                OnPropertyChanged(nameof(IsExpanded));
                OnPropertyChanged(nameof(ExpandButtonText));
                OnPropertyChanged(nameof(SummaryVisibility));
                OnPropertyChanged(nameof(FullDescriptionVisibility));
            }
        }

        public string FullDescriptionText
        {
            get
            {
                bool hasShort = !IsPlaceholderText(ShortDesc);
                bool hasDesc = !IsPlaceholderText(Description);
                if (hasDesc && hasShort)
                {
                    var s = ShortDesc.Trim();
                    var d = Description.Trim();
                    if (d.IndexOf(s, StringComparison.OrdinalIgnoreCase) >= 0) return d;
                    return s + "\n\n" + d;
                }
                if (hasDesc) return Description.Trim();
                if (hasShort) return ShortDesc.Trim();
                return "";
            }
        }

        public string ExtraMetaText
        {
            get
            {
                var file = string.IsNullOrEmpty(SmlPath) ? "" : Path.GetFileName(SmlPath);
                var ver = string.IsNullOrEmpty(BuildMslVersion) ? "" : (Loc.Get("build_msl") + BuildMslVersion);
                if (!string.IsNullOrEmpty(file) && !string.IsNullOrEmpty(ver)) return file + "  ·  " + ver;
                return !string.IsNullOrEmpty(file) ? file : ver;
            }
        }

        public bool HasFullDescription => !string.IsNullOrEmpty(FullDescriptionText);

        public System.Windows.Visibility ExpandButtonVisibility =>
            HasFullDescription ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

        public string ExpandButtonText => _isExpanded ? Loc.Get("expand_close") : Loc.Get("expand_open");

        public System.Windows.Visibility SummaryVisibility =>
            (!_isExpanded && !string.IsNullOrEmpty(SummaryText))
                ? System.Windows.Visibility.Visible
                : System.Windows.Visibility.Collapsed;

        public System.Windows.Visibility FullDescriptionVisibility =>
            (_isExpanded && HasFullDescription)
                ? System.Windows.Visibility.Visible
                : System.Windows.Visibility.Collapsed;

        private static bool IsPlaceholderText(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return true;
            var t = text.Trim();
            return t == "未知" || string.Equals(t, "Unknown", StringComparison.OrdinalIgnoreCase) || t == "无简介";
        }

        public string StatusText
        {
            get
            {
                if (!FileExists) return Loc.Get("mod_missing");
                switch (_runState)
                {
                    case ModRunState.Pending: return Loc.Get("mod_pending");
                    case ModRunState.Running: return Loc.Get("mod_running");
                    case ModRunState.Succeeded:
                        return _elapsedMs > 0 ? Loc.Fmt("mod_done_sec", _elapsedMs / 1000.0) : Loc.Get("mod_done");
                    case ModRunState.Failed: return Loc.Get("mod_failed");
                    default: return IsSelected ? Loc.Get("mod_queued") : Loc.Get("mod_unselected");
                }
            }
        }

        public void RefreshLocalizedProperties()
        {
            OnPropertyChanged(nameof(Subtitle));
            OnPropertyChanged(nameof(ExtraMetaText));
            OnPropertyChanged(nameof(ExpandButtonText));
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(VersionMismatchText));
            OnPropertyChanged(nameof(VersionMismatchVisibility));
        }

        public Brush StatusBrush
        {
            get
            {
                if (!FileExists) return BrushMissing;
                return _runState switch
                {
                    ModRunState.Pending => BrushPending,
                    ModRunState.Running => BrushRunning,
                    ModRunState.Succeeded => BrushSucceeded,
                    ModRunState.Failed => BrushFailed,
                    _ => BrushIdle
                };
            }
        }

        public static ImageSource CreateFrozenImage(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0) return null;
            try
            {
                using (var ms = new MemoryStream(bytes))
                {
                    var bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.DecodePixelWidth = 68; // Avoid wasting VRAM on oversized 2K mod icons
                    bmp.StreamSource = ms;
                    bmp.EndInit();
                    bmp.Freeze();
                    return bmp;
                }
            }
            catch
            {
                return null;
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;
        public void OnPropertyChanged(string name)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }

    public sealed class PatchProgressSnapshot
    {
        public long RunGeneration;
        public PipelineStage Stage;
        public string StageTitle;
        public string CurrentModName;
        public int CurrentModIndex;
        public int CompletedMods;
        public int TotalMods;
        public long LastModElapsedMs;
        public string DetailMessage;
        public bool PatchCompleted;
        public bool WriteSucceeded;
        public string OutputPath;
        public long OutputFileSize;
    }

    public sealed class PipelineFailureInfo
    {
        public string StageName;
        public string ModName;
        public bool PatchWasCompleted;
        public string ErrorSummary;
        public string ExceptionDetail;
        public string LogFilePath;
    }

    public sealed class PipelineRunResult
    {
        public bool Succeeded;
        public bool Cancelled;
        public bool PatchCompleted;
        public bool WriteSucceeded;
        public int AppliedModCount;
        public long LoadBaseElapsedMs;
        public long PatchElapsedMs;
        public long ValidateElapsedMs;
        public long WriteElapsedMs;
        public long TotalElapsedMs;
        public string OutputPath;
        public long OutputFileSize;
        public string CancelledAtStage;
        public ValidationReport StageAReport;
        public ValidationReport StageBReport;
        public PipelineFailureInfo Failure;
    }

    [DataContract]
    public sealed class WorkbenchConfig
    {
        private static readonly object SaveLock = new object();

        [DataMember]
        public string BaseDataPath { get; set; }

        [DataMember]
        public string OutputDataPath { get; set; }

        [DataMember]
        public List<string> EnabledModsOrder { get; set; }

        [DataMember]
        public bool SelectionSaved { get; set; }

        [DataMember]
        public List<string> LastSuccessfulOrder { get; set; }

        [DataMember]
        public string SuccessfulBase { get; set; }

        [DataMember]
        public bool SmartSort { get; set; }

        [DataMember]
        public bool ForceColdRebuild { get; set; }

        public WorkbenchConfig()
        {
            EnabledModsOrder = new List<string>();
        }

        public static string GetLauncherDirectory()
        {
            try
            {
                var procPath = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(procPath))
                {
                    var dir = Path.GetDirectoryName(procPath);
                    if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) return dir;
                }
            }
            catch
            {
            }
            var baseDir = AppContext.BaseDirectory;
            if (!string.IsNullOrEmpty(baseDir) && Directory.Exists(baseDir))
            {
                return baseDir.TrimEnd('\\', '/');
            }
            return Directory.GetCurrentDirectory();
        }

        public static string GetConfigPath()
        {
            return Path.Combine(GetLauncherDirectory(), "WorkbenchSettings.json");
        }

        public static WorkbenchConfig Load()
        {
            try
            {
                var path = GetConfigPath();
                if (!File.Exists(path)) return new WorkbenchConfig();
                var json = File.ReadAllText(path, Encoding.UTF8);
                using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(json)))
                {
                    var serializer = new DataContractJsonSerializer(typeof(WorkbenchConfig));
                    var cfg = serializer.ReadObject(ms) as WorkbenchConfig;
                    if (cfg != null)
                    {
                        if (cfg.EnabledModsOrder == null) cfg.EnabledModsOrder = new List<string>();
                        return cfg;
                    }
                }
            }
            catch
            {
                // Backup corrupt settings and fall back cleanly.
                try
                {
                    var path = GetConfigPath();
                    if (File.Exists(path))
                    {
                        File.Copy(path, path + ".corrupt", overwrite: true);
                    }
                }
                catch { }
            }
            return new WorkbenchConfig();
        }

        public void Save()
        {
            lock (SaveLock)
            {
                try
                {
                    var path = GetConfigPath();
                    using (var ms = new MemoryStream())
                    {
                        var serializer = new DataContractJsonSerializer(typeof(WorkbenchConfig));
                        serializer.WriteObject(ms, this);
                        var json = Encoding.UTF8.GetString(ms.ToArray());
                        SafeFileIO.WriteAllTextAtomic(path, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                    }
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "Cannot save WorkbenchSettings.json");
                }
            }
        }
    }

    public static class SafeFileIO
    {
        public static void WriteAllTextAtomic(string path, string content, Encoding encoding)
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }
            string tmp = path + $".{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(tmp, content, encoding);
                ReplaceWithRetry(tmp, path, backupPath: null);
            }
            catch
            {
                SafeDelete(tmp);
                throw;
            }
        }

        /// <summary>
        /// Atomic file replacement using Win32 File.Replace when target exists (with exponential backoff
        /// retries for transient Windows Defender / indexer locks), or File.Move(..., overwrite: true) otherwise.
        /// Never leaves the target missing on failure.
        /// </summary>
        public static void ReplaceWithRetry(string sourceTempPath, string destPath, string backupPath, int maxAttempts = 4)
        {
            int delayMs = 150;
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                try
                {
                    if (File.Exists(destPath))
                    {
                        if (!string.IsNullOrEmpty(backupPath))
                        {
                            SafeDelete(backupPath);
                            File.Replace(sourceTempPath, destPath, backupPath, ignoreMetadataErrors: true);
                            SafeDelete(backupPath);
                        }
                        else
                        {
                            File.Move(sourceTempPath, destPath, overwrite: true);
                        }
                    }
                    else
                    {
                        File.Move(sourceTempPath, destPath, overwrite: true);
                    }
                    return;
                }
                catch (IOException) when (attempt < maxAttempts)
                {
                    Thread.Sleep(delayMs);
                    delayMs *= 2;
                }
                catch (UnauthorizedAccessException) when (attempt < maxAttempts)
                {
                    Thread.Sleep(delayMs);
                    delayMs *= 2;
                }
            }
        }

        public static void SafeDelete(string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// Thread-safe, atomic, corruption-resilient Settings.json loader/saver and idempotent LogUtils trampoline.
    /// Replaces ModShardLauncher.UserSettings.LoadSettings / SaveSettings via Cecil trampoline.
    /// </summary>
    public static class SafeSettings
    {
        private static readonly object SettingsLock = new object();

        public static string GetSettingsPath()
        {
            return Path.Combine(WorkbenchConfig.GetLauncherDirectory(), "Settings.json");
        }

        public static void UpdateConsoleLogLevel(bool enabled)
        {
            Main.lls.MinimumLevel = enabled
                ? Serilog.Events.LogEventLevel.Information
                : (Serilog.Events.LogEventLevel)6;
        }

        public static void LoadSettings()
        {
            lock (SettingsLock)
            {
                var path = GetSettingsPath();
                if (!File.Exists(path)) return;
                try
                {
                    string json = File.ReadAllText(path, Encoding.UTF8);
                    var parsed = JsonConvert.DeserializeObject<UserSettings>(json);
                    if (parsed == null)
                    {
                        throw new InvalidDataException("Settings.json deserialized to null.");
                    }
                    if (parsed.EnableMods == null)
                    {
                        parsed.EnableMods = new List<string>();
                    }
                    Main.Settings = parsed;
                    try { UserSettings.CheckLog(parsed.EnableLogger); } catch { }
                }
                catch (Exception ex)
                {
                    try { File.Copy(path, path + ".corrupt", overwrite: true); } catch { }
                    Main.Settings = new UserSettings();
                    try { Log.Warning(ex, "Settings.json was corrupted and backed up to Settings.json.corrupt; using defaults."); } catch { }
                }
            }
        }

        public static void SaveSettings(UserSettings settings)
        {
            if (settings == null) return;
            lock (SettingsLock)
            {
                try
                {
                    var path = GetSettingsPath();
                    var updated = Newtonsoft.Json.Linq.JObject.FromObject(settings);
                    if (File.Exists(path))
                    {
                        try
                        {
                            var previous = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(path));
                            foreach (var field in previous.Properties())
                                if (!updated.ContainsKey(field.Name)) updated.Add(field.Name, field.Value);
                        }
                        catch (JsonException) { /* LoadSettings already backed up the invalid file. */ }
                    }
                    SafeFileIO.WriteAllTextAtomic(path, updated.ToString(Formatting.None), new UTF8Encoding(false));
                }
                catch (Exception ex)
                {
                    try { Log.Warning(ex, "Failed to save Settings.json"); } catch { }
                }
            }
        }

        public static bool IsLogAlreadyInjected()
        {
            var data = DataLoader.data;
            if (data?.GameObjects == null) return false;
            for (int i = 0; i < data.GameObjects.Count; i++)
            {
                var name = data.GameObjects[i]?.Name?.Content;
                if (string.Equals(name, "o_msl_log", StringComparison.Ordinal)) return true;
            }
            return false;
        }
    }

    /// <summary>
    /// Wraps a Stream to allow millisecond-responsive cancellation during UndertaleIO.Write.
    /// </summary>
    public sealed class CancellableWriteStream : Stream
    {
        private readonly Stream _inner;
        private readonly CancellationToken _ct;
        private int _writeCalls;

        public CancellableWriteStream(Stream inner, CancellationToken ct)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _ct = ct;
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => _inner.CanSeek;
        public override bool CanWrite => _inner.CanWrite;
        public override long Length => _inner.Length;
        public override long Position
        {
            get => _inner.Position;
            set => _inner.Position = value;
        }

        public override void Flush()
        {
            _ct.ThrowIfCancellationRequested();
            _inner.Flush();
        }

        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);

        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);

        public override void SetLength(long value) => _inner.SetLength(value);

        public override void Write(byte[] buffer, int offset, int count)
        {
            if ((++_writeCalls & 0x3FF) == 0) _ct.ThrowIfCancellationRequested();
            _inner.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if ((++_writeCalls & 0x3FF) == 0) _ct.ThrowIfCancellationRequested();
            _inner.Write(buffer);
        }

        public override void WriteByte(byte value)
        {
            if ((++_writeCalls & 0xFFF) == 0) _ct.ThrowIfCancellationRequested();
            _inner.WriteByte(value);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
    }

    public sealed class GameEnvironmentInfo
    {
        public string GameDirectory;
        public string GameExePath;
        public string GameVersion;
        public bool IsSteamInstall;
        public string BetaBranch;

        public static GameEnvironmentInfo Detect(string baseDataPath, string outputDataPath)
        {
            var info = new GameEnvironmentInfo();
            string exePath = FindGameExe(outputDataPath, baseDataPath);
            if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
            {
                info.GameExePath = exePath;
                info.GameDirectory = Path.GetDirectoryName(exePath);
                try
                {
                    var fvi = System.Diagnostics.FileVersionInfo.GetVersionInfo(exePath);
                    string ver = !string.IsNullOrWhiteSpace(fvi.FileVersion) ? fvi.FileVersion : fvi.ProductVersion;
                    if (!string.IsNullOrWhiteSpace(ver))
                    {
                        info.GameVersion = ver.Trim();
                    }
                }
                catch
                {
                }
            }

            string probeDir = info.GameDirectory;
            if (string.IsNullOrEmpty(probeDir))
            {
                probeDir = TryGetDir(outputDataPath) ?? TryGetDir(baseDataPath);
            }
            if (!string.IsNullOrEmpty(probeDir))
            {
                DetectSteamManifest(probeDir, info);
            }
            return info;
        }

        private static string TryGetDir(string path)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path)) return null;
                var dir = Path.GetDirectoryName(Path.GetFullPath(path));
                return Directory.Exists(dir) ? dir : null;
            }
            catch
            {
                return null;
            }
        }

        private static string FindGameExe(string outputDataPath, string baseDataPath)
        {
            var candidates = new List<string>();
            void AddCandidateDir(string dir)
            {
                if (string.IsNullOrEmpty(dir)) return;
                candidates.Add(Path.Combine(dir, "StoneShard.exe"));
                candidates.Add(Path.Combine(dir, "Stoneshard.exe"));
            }

            AddCandidateDir(TryGetDir(outputDataPath));
            AddCandidateDir(TryGetDir(baseDataPath));
            var launcherDir = WorkbenchConfig.GetLauncherDirectory();
            AddCandidateDir(launcherDir);
            try
            {
                var parent = Directory.GetParent(launcherDir);
                if (parent != null) AddCandidateDir(parent.FullName);
            }
            catch { }

            foreach (var p in candidates)
            {
                try
                {
                    if (File.Exists(p)) return p;
                }
                catch { }
            }
            return null;
        }

        private static void DetectSteamManifest(string gameDir, GameEnvironmentInfo info)
        {
            try
            {
                // Stoneshard is typically at <steamapps>\common\Stoneshard
                var cur = new DirectoryInfo(gameDir);
                for (int i = 0; i < 3 && cur != null; i++)
                {
                    string acf = Path.Combine(cur.FullName, "appmanifest_625960.acf");
                    if (File.Exists(acf))
                    {
                        info.IsSteamInstall = true;
                        string text = File.ReadAllText(acf, Encoding.UTF8);
                        var m = System.Text.RegularExpressions.Regex.Match(
                            text,
                            "\"BetaKey\"\\s+\"([^\"]+)\"",
                            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                        if (m.Success)
                        {
                            info.BetaBranch = m.Groups[1].Value.Trim();
                        }
                        return;
                    }
                    cur = cur.Parent;
                }
            }
            catch
            {
            }
        }

        public static bool IsVersionMismatch(string modTargetVersion, string gameVersion)
        {
            if (string.IsNullOrWhiteSpace(modTargetVersion) || string.IsNullOrWhiteSpace(gameVersion)) return false;
            string modTrim = modTargetVersion.Trim();
            if (modTrim == "0.0.0.0" || modTrim == "0.0.0" ||
                modTrim.Equals("Unknown", StringComparison.OrdinalIgnoreCase) ||
                modTrim == "未知")
            {
                return false;
            }

            if (!TryParseMajorMinorBuild(modTrim, out int m1, out int m2, out int m3)) return false;
            if (!TryParseMajorMinorBuild(gameVersion.Trim(), out int g1, out int g2, out int g3)) return false;
            return m1 != g1 || m2 != g2 || m3 != g3;
        }

        private static bool TryParseMajorMinorBuild(string s, out int p1, out int p2, out int p3)
        {
            p1 = p2 = p3 = 0;
            var m = System.Text.RegularExpressions.Regex.Match(s, @"(\d+)\.(\d+)\.(\d+)");
            if (!m.Success) return false;
            return int.TryParse(m.Groups[1].Value, out p1)
                && int.TryParse(m.Groups[2].Value, out p2)
                && int.TryParse(m.Groups[3].Value, out p3);
        }
    }
}
