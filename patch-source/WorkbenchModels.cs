using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;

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
            get { return _canEditSelection; }
            set
            {
                if (_canEditSelection == value) return;
                _canEditSelection = value;
                OnPropertyChanged("CanEditSelection");
            }
        }

        public bool IsSelected
        {
            get { return _isSelected; }
            set
            {
                if (_isSelected == value) return;
                _isSelected = value;
                OnPropertyChanged("IsSelected");
            }
        }

        public int OrderNumber
        {
            get { return _orderNumber; }
            set
            {
                if (_orderNumber == value) return;
                _orderNumber = value;
                OnPropertyChanged("OrderNumber");
                OnPropertyChanged("OrderLabel");
            }
        }

        public string OrderLabel
        {
            get { return _orderNumber > 0 ? "#" + _orderNumber : ""; }
        }

        public bool FileExists
        {
            get { return _fileExists; }
            set
            {
                if (_fileExists == value) return;
                _fileExists = value;
                OnPropertyChanged("FileExists");
                OnPropertyChanged("StatusText");
            }
        }

        public ModRunState RunState
        {
            get { return _runState; }
            set
            {
                if (_runState == value) return;
                _runState = value;
                OnPropertyChanged("RunState");
                OnPropertyChanged("StatusText");
                OnPropertyChanged("StatusBrush");
            }
        }

        public long ElapsedMs
        {
            get { return _elapsedMs; }
            set
            {
                if (_elapsedMs == value) return;
                _elapsedMs = value;
                OnPropertyChanged("ElapsedMs");
                OnPropertyChanged("StatusText");
            }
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
            get { return _isExpanded; }
            set
            {
                if (_isExpanded == value) return;
                _isExpanded = value;
                OnPropertyChanged("IsExpanded");
                OnPropertyChanged("ExpandButtonText");
                OnPropertyChanged("SummaryVisibility");
                OnPropertyChanged("FullDescriptionVisibility");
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

        public bool HasFullDescription
        {
            get { return !string.IsNullOrEmpty(FullDescriptionText); }
        }

        public System.Windows.Visibility ExpandButtonVisibility
        {
            get { return HasFullDescription ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed; }
        }

        public string ExpandButtonText
        {
            get { return _isExpanded ? Loc.Get("expand_close") : Loc.Get("expand_open"); }
        }

        public System.Windows.Visibility SummaryVisibility
        {
            get
            {
                return (!_isExpanded && !string.IsNullOrEmpty(SummaryText))
                    ? System.Windows.Visibility.Visible
                    : System.Windows.Visibility.Collapsed;
            }
        }

        public System.Windows.Visibility FullDescriptionVisibility
        {
            get
            {
                return (_isExpanded && HasFullDescription)
                    ? System.Windows.Visibility.Visible
                    : System.Windows.Visibility.Collapsed;
            }
        }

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
            OnPropertyChanged("Subtitle");
            OnPropertyChanged("ExtraMetaText");
            OnPropertyChanged("ExpandButtonText");
            OnPropertyChanged("StatusText");
        }

        public Brush StatusBrush
        {
            get
            {
                if (!FileExists) return Brushes.IndianRed;
                switch (_runState)
                {
                    case ModRunState.Pending: return new SolidColorBrush(Color.FromRgb(154, 163, 184));
                    case ModRunState.Running: return new SolidColorBrush(Color.FromRgb(235, 184, 82));
                    case ModRunState.Succeeded: return new SolidColorBrush(Color.FromRgb(84, 198, 132));
                    case ModRunState.Failed: return new SolidColorBrush(Color.FromRgb(232, 99, 99));
                    default: return new SolidColorBrush(Color.FromRgb(138, 148, 170));
                }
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
            var handler = PropertyChanged;
            if (handler != null) handler(this, new PropertyChangedEventArgs(name));
        }
    }

    public sealed class PatchProgressSnapshot
    {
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
        public long PatchElapsedMs;
        public long WriteElapsedMs;
        public long TotalElapsedMs;
        public string OutputPath;
        public long OutputFileSize;
        public string CancelledAtStage;
        public PipelineFailureInfo Failure;
    }

    [DataContract]
    public sealed class WorkbenchConfig
    {
        [DataMember]
        public string BaseDataPath { get; set; }

        [DataMember]
        public string OutputDataPath { get; set; }

        [DataMember]
        public List<string> EnabledModsOrder { get; set; }

        public WorkbenchConfig()
        {
            EnabledModsOrder = new List<string>();
        }

        public static string GetLauncherDirectory()
        {
            try
            {
                var proc = System.Diagnostics.Process.GetCurrentProcess();
                if (proc != null && proc.MainModule != null && !string.IsNullOrEmpty(proc.MainModule.FileName))
                {
                    var dir = Path.GetDirectoryName(proc.MainModule.FileName);
                    if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) return dir;
                }
            }
            catch
            {
                // Fall back to current working directory.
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
                // Ignore malformed settings file and fall back to defaults.
            }
            return new WorkbenchConfig();
        }

        public void Save()
        {
            try
            {
                var path = GetConfigPath();
                using (var ms = new MemoryStream())
                {
                    var serializer = new DataContractJsonSerializer(typeof(WorkbenchConfig));
                    serializer.WriteObject(ms, this);
                    var json = Encoding.UTF8.GetString(ms.ToArray());
                    File.WriteAllText(path, json, Encoding.UTF8);
                }
            }
            catch
            {
                // Best-effort persistence.
            }
        }
    }
}
