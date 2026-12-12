using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace MslWorkbench
{
    public static class WorkbenchApp
    {
        public static void Attach(Window owner)
        {
            if (owner == null) throw new ArgumentNullException("owner");
            var controller = new WorkbenchController(owner);
            controller.Initialize();
        }
    }

    internal sealed class WorkbenchController
    {
        // Dark-slate Stoneshard-inspired palette
        private static readonly Brush BgCanvas = FreezeBrush(20, 22, 31);
        private static readonly Brush BgCard = FreezeBrush(28, 31, 43);
        private static readonly Brush BgElevated = FreezeBrush(36, 40, 55);
        private static readonly Brush BgInput = FreezeBrush(22, 25, 35);
        private static readonly Brush BorderSubtle = FreezeBrush(52, 59, 82);
        private static readonly Brush BorderAccent = FreezeBrush(216, 155, 60);
        private static readonly Brush TextPrimary = FreezeBrush(236, 239, 247);
        private static readonly Brush TextSecondary = FreezeBrush(154, 163, 184);
        private static readonly Brush TextMuted = FreezeBrush(118, 127, 149);
        private static readonly Brush AccentGold = FreezeBrush(216, 155, 60);
        private static readonly Brush AccentGoldHover = FreezeBrush(232, 174, 79);
        private static readonly Brush AccentGoldDark = FreezeBrush(172, 118, 36);
        private static readonly Brush StatusGreenBg = FreezeBrush(28, 66, 48);
        private static readonly Brush StatusGreenFg = FreezeBrush(96, 214, 146);
        private static readonly Brush StatusAmberBg = FreezeBrush(74, 56, 24);
        private static readonly Brush StatusAmberFg = FreezeBrush(242, 190, 82);
        private static readonly Brush StatusRedBg = FreezeBrush(78, 30, 36);
        private static readonly Brush StatusRedFg = FreezeBrush(244, 114, 114);
        private static readonly Brush StatusBlueBg = FreezeBrush(31, 52, 82);
        private static readonly Brush StatusBlueFg = FreezeBrush(122, 184, 255);
        private static readonly Brush StatusNeutralBg = FreezeBrush(42, 47, 64);
        private static readonly Brush LogDefaultFg = FreezeBrush(218, 224, 238);

        private readonly Window _owner;
        private readonly MslBridge _bridge;
        private readonly PatchPipeline _pipeline;
        private readonly LogStore _logStore;
        private readonly WorkbenchConfig _config;

        private readonly ObservableCollection<ModEntryViewModel> _allMods = new ObservableCollection<ModEntryViewModel>();
        private readonly ObservableCollection<ModEntryViewModel> _filteredMods = new ObservableCollection<ModEntryViewModel>();
        private readonly ObservableCollection<ModEntryViewModel> _orderedSelectedMods = new ObservableCollection<ModEntryViewModel>();

        private string _baseDataPath = "";
        private string _outputDataPath = "";
        private bool _baseLoaded;
        private bool _baseLoadHasChecksumWarning;
        private bool _dataDirty;
        private bool _isBusy;
        private bool _showFullLog;
        private bool _suppressSelectionEvents;
        private bool _suppressLanguageEvents;
        private int _lastCompletedMods;
        private string _searchQuery = "";
        private Stopwatch _activeRunWatch;
        private CancellationTokenSource _activeCts;
        private DispatcherTimer _uiTimer;
        private LogSnapshot _lastLogSnapshot;
        private long _currentRunGeneration;
        private int _logRefreshRunning;
        private CheckBox _forceColdCheckBox;
        private Paragraph _summaryParagraph;
        private GameEnvironmentInfo _gameEnv;
        private bool _hasUnsavedModChanges;
        private bool _launchAfterSave;

        // UI elements
        private Grid _workbenchView;
        private Grid _sourcesView;
        private ScrollViewer _settingsView;
        private Button _tabWorkbenchBtn;
        private Button _tabSourceBtn;
        private Button _tabSettingsBtn;

        private TextBlock _sourcesCountText;
        private TextBlock _sourcesStatusText;
        private StackPanel _sourcesListPanel;
        private ComboBox _settingsLangCombo;
        private TextBlock _settingsBasePathText;
        private TextBlock _settingsOutputPathText;
        private TextBlock _settingsStatusText;

        private TextBlock _basePathText;
        private Border _baseBadgeBorder;
        private TextBlock _baseBadgeText;
        private Button _chooseBaseBtn;
        private Button _reloadBaseBtn;

        private TextBlock _outputPathText;
        private Border _outputBadgeBorder;
        private TextBlock _outputBadgeText;
        private Button _chooseOutputBtn;
        private Button _openOutputDirBtn;

        private TextBox _searchBox;
        private TextBlock _modCountText;
        private Button _refreshModsBtn;
        private CheckBox _smartSort;
        private bool _queueReady;
        private string DisplayVersion => Environment.ProcessPath != null &&
            FileVersionInfo.GetVersionInfo(Environment.ProcessPath).ProductVersion is string version
            ? "v" + version.Replace("-beta", " Beta")
            : _bridge.MslVersion;
        private Button _selectAllBtn;
        private Button _clearAllBtn;
        private ListBox _modLibraryList;

        private TextBlock _queueCountText;
        private ListBox _queueList;
        private Button _moveUpBtn;
        private Button _moveDownBtn;
        private Button _removeQueueBtn;

        private Button _applySaveBtn;
        private Button _launchGameBtn;
        private Button _cancelRunBtn;
        private TextBlock _readinessHintText;
        private Border _gameBranchBadge;
        private TextBlock _gameBranchBadgeText;

        private Border[] _stepBorders;
        private TextBlock[] _stepTexts;
        private TextBlock _stageValueText;
        private TextBlock _currentModValueText;
        private TextBlock _completedCountText;
        private TextBlock _elapsedValueText;
        private ProgressBar _activityBar;
        private TextBlock _detailStatusText;

        private Border _resultBanner;
        private TextBlock _resultTitleText;
        private TextBlock _resultBodyText;
        private StackPanel _resultActionsPanel;

        private RadioButton _summaryLogRadio;
        private RadioButton _fullLogRadio;
        private TextBlock _logFileStatusText;
        private Button _copyLogBtn;
        private Button _openLogFolderBtn;
        private RichTextBox _logSummaryBox;
        private TextBox _logOutputBox;
        private string _lastRenderedSummaryText = "";

        public WorkbenchController(Window owner)
        {
            _owner = owner;
            _bridge = new MslBridge(owner);
            _pipeline = new PatchPipeline(_bridge);
            _logStore = new LogStore(LogStore.CurrentSessionLogPath);
            _config = WorkbenchConfig.Load();
        }

        public void Initialize()
        {
            Loc.Current = Loc.FromSettingString(_bridge.GetUserLanguage());
            ConfigureHostWindow();
            BuildRootLayout();
            LoadInitialPaths();
            PopulateModsFromBridge(true);
            UpdateAllVisualState();

            _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            _uiTimer.Tick += OnUiTimerTick;
            _owner.Loaded += delegate
            {
                RefreshLogView(true);
                _uiTimer.Start();
            };
            _owner.Closing += OnWindowClosing;
        }

        private void ConfigureHostWindow()
        {
            _owner.Title = $"{Loc.Get("win_title")} {DisplayVersion}";
            try
            {
                System.Windows.Shell.WindowChrome.SetWindowChrome(_owner, null);
            }
            catch
            {
                // Ignore if WindowChrome is unavailable.
            }
            try
            {
                _owner.AllowsTransparency = false;
            }
            catch
            {
                // Ignore if already initialized.
            }
            _owner.WindowStyle = WindowStyle.SingleBorderWindow;
            _owner.ResizeMode = ResizeMode.CanResize;
            _owner.Background = BgCanvas;
            _owner.Foreground = TextPrimary;
            _owner.FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI");
            _owner.WindowStartupLocation = WindowStartupLocation.CenterScreen;

            var work = SystemParameters.WorkArea;
            _owner.MinWidth = Math.Min(960, Math.Max(780, work.Width - 40));
            _owner.MinHeight = Math.Min(640, Math.Max(540, work.Height - 40));
            _owner.Width = Math.Min(1240, Math.Max(_owner.MinWidth, work.Width * 0.88));
            _owner.Height = Math.Min(820, Math.Max(_owner.MinHeight, work.Height * 0.88));
        }

        private void BuildRootLayout()
        {
            var root = new Grid { Background = BgCanvas };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Top header
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // Active view

            root.Children.Add(BuildTopHeader());

            _workbenchView = BuildWorkbenchView();
            Grid.SetRow(_workbenchView, 1);
            root.Children.Add(_workbenchView);

            _sourcesView = BuildSourcesView();
            _sourcesView.Visibility = Visibility.Collapsed;
            Grid.SetRow(_sourcesView, 1);
            root.Children.Add(_sourcesView);

            _settingsView = BuildSettingsView();
            _settingsView.Visibility = Visibility.Collapsed;
            Grid.SetRow(_settingsView, 1);
            root.Children.Add(_settingsView);

            _owner.Content = root;
        }

        private UIElement BuildTopHeader()
        {
            var header = new Border
            {
                Background = BgCard,
                BorderBrush = BorderSubtle,
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(18, 10, 18, 10)
            };

            var dock = new DockPanel { LastChildFill = false };

            var brandStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            brandStack.Children.Add(new TextBlock
            {
                Text = "MSL-Super",
                FontSize = 18,
                FontWeight = FontWeights.SemiBold,
                Foreground = TextPrimary,
                VerticalAlignment = VerticalAlignment.Center
            });
            brandStack.Children.Add(new TextBlock
            {
                Text = Loc.Get("brand_sub"),
                FontSize = 15,
                FontWeight = FontWeights.Medium,
                Foreground = AccentGold,
                Margin = new Thickness(8, 1, 12, 0),
                VerticalAlignment = VerticalAlignment.Center
            });

            var badgeText = string.Format("MSL {0}  ·  UTMT {1}{2}",
                DisplayVersion,
                _bridge.UtmtVersion,
                _bridge.HasFastDecompileCache ? Loc.Get("fast_on") : "");
            var badge = CreatePill(badgeText, StatusNeutralBg, TextSecondary);
            badge.VerticalAlignment = VerticalAlignment.Center;
            brandStack.Children.Add(badge);

            _gameBranchBadgeText = new TextBlock { FontSize = 11, FontWeight = FontWeights.Medium, Foreground = TextSecondary };
            _gameBranchBadge = new Border
            {
                Background = StatusNeutralBg,
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(8, 3, 8, 3),
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = Visibility.Collapsed,
                Child = _gameBranchBadgeText
            };
            AutomationProperties.SetAutomationId(_gameBranchBadge, "GameBranchBadge");
            brandStack.Children.Add(_gameBranchBadge);

            DockPanel.SetDock(brandStack, Dock.Left);
            dock.Children.Add(brandStack);

            var navStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            _tabWorkbenchBtn = CreateTabButton(Loc.Get("tab_workbench"), "NavWorkbenchButton", "workbench", true);
            _tabSourceBtn = CreateTabButton(Loc.Get("tab_sources"), "NavSourcesButton", "sources", false);
            _tabSettingsBtn = CreateTabButton(Loc.Get("tab_settings"), "NavSettingsButton", "settings", false);

            _tabWorkbenchBtn.Click += delegate { SwitchView(0); };
            _tabSourceBtn.Click += delegate { SwitchView(1); };
            _tabSettingsBtn.Click += delegate { SwitchView(2); };

            navStack.Children.Add(_tabWorkbenchBtn);
            navStack.Children.Add(_tabSourceBtn);
            navStack.Children.Add(_tabSettingsBtn);

            DockPanel.SetDock(navStack, Dock.Right);
            dock.Children.Add(navStack);

            header.Child = dock;
            return header;
        }

        private Grid BuildWorkbenchView()
        {
            var grid = new Grid { Margin = new Thickness(16, 10, 16, 12) };
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // IO bar
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star), MinHeight = 320 }); // Main split
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(8) }); // Splitter
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(168), MinHeight = 115 }); // Log drawer

            // Row 0: IO Cards
            var ioBar = BuildIoBar();
            Grid.SetRow(ioBar, 0);
            grid.Children.Add(ioBar);

            // Row 1: Main Split (Left: Mods Library, Right: Queue + Action/Progress)
            var mainSplit = new Grid { Margin = new Thickness(0, 12, 0, 0) };
            mainSplit.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.18, GridUnitType.Star), MinWidth = 380 });
            mainSplit.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
            mainSplit.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star), MinWidth = 380 });

            var modLibCard = BuildModLibraryCard();
            Grid.SetColumn(modLibCard, 0);
            mainSplit.Children.Add(modLibCard);

            var rightCol = BuildRightExecutionColumn();
            Grid.SetColumn(rightCol, 2);
            mainSplit.Children.Add(rightCol);

            Grid.SetRow(mainSplit, 1);
            grid.Children.Add(mainSplit);

            // Row 2: Horizontal GridSplitter
            var splitter = new GridSplitter
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Center,
                Height = 4,
                Background = BorderSubtle,
                Cursor = Cursors.SizeNS
            };
            Grid.SetRow(splitter, 2);
            grid.Children.Add(splitter);

            // Row 3: Log Drawer
            var logDrawer = BuildLogDrawer();
            Grid.SetRow(logDrawer, 3);
            grid.Children.Add(logDrawer);

            return grid;
        }

        private UIElement BuildIoBar()
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            // Base Input Card
            var baseCard = CreateCard(new Thickness(14, 10, 14, 10));
            var baseStack = new StackPanel();
            var baseHeader = new DockPanel { LastChildFill = false };
            baseHeader.Children.Add(new TextBlock
            {
                Text = Loc.Get("base_title"),
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = TextPrimary,
                VerticalAlignment = VerticalAlignment.Center
            });
            _baseBadgeText = new TextBlock { FontSize = 11, FontWeight = FontWeights.Medium, Foreground = TextSecondary };
            _baseBadgeBorder = new Border
            {
                Background = StatusNeutralBg,
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(7, 2, 7, 2),
                Margin = new Thickness(10, 0, 0, 0),
                Child = _baseBadgeText,
                VerticalAlignment = VerticalAlignment.Center
            };
            baseHeader.Children.Add(_baseBadgeBorder);

            var baseBtns = new StackPanel { Orientation = Orientation.Horizontal };
            _chooseBaseBtn = CreateSecondaryButton(Loc.Get("btn_choose_base"), "ChooseBaseButton");
            _chooseBaseBtn.Click += OnChooseBaseClick;
            _reloadBaseBtn = CreateSecondaryButton(Loc.Get("btn_preload_base"), "ReloadBaseButton");
            _reloadBaseBtn.Margin = new Thickness(6, 0, 0, 0);
            _reloadBaseBtn.Click += OnReloadBaseClick;
            baseBtns.Children.Add(_chooseBaseBtn);
            baseBtns.Children.Add(_reloadBaseBtn);
            DockPanel.SetDock(baseBtns, Dock.Right);
            baseHeader.Children.Add(baseBtns);

            baseStack.Children.Add(baseHeader);
            _basePathText = new TextBlock
            {
                FontFamily = new FontFamily("Consolas"),
                FontSize = 12,
                Foreground = TextPrimary,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 6, 0, 0)
            };
            AutomationProperties.SetAutomationId(_basePathText, "BasePathText");
            baseStack.Children.Add(_basePathText);

            baseCard.Child = baseStack;
            Grid.SetColumn(baseCard, 0);
            grid.Children.Add(baseCard);

            // Output Card
            var outCard = CreateCard(new Thickness(14, 10, 14, 10));
            var outStack = new StackPanel();
            var outHeader = new DockPanel { LastChildFill = false };
            outHeader.Children.Add(new TextBlock
            {
                Text = Loc.Get("out_title"),
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = TextPrimary,
                VerticalAlignment = VerticalAlignment.Center
            });
            _outputBadgeText = new TextBlock { FontSize = 11, FontWeight = FontWeights.Medium, Foreground = TextSecondary };
            _outputBadgeBorder = new Border
            {
                Background = StatusNeutralBg,
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(7, 2, 7, 2),
                Margin = new Thickness(10, 0, 0, 0),
                Child = _outputBadgeText,
                VerticalAlignment = VerticalAlignment.Center
            };
            outHeader.Children.Add(_outputBadgeBorder);

            var outBtns = new StackPanel { Orientation = Orientation.Horizontal };
            _chooseOutputBtn = CreateSecondaryButton(Loc.Get("btn_choose_out"), "ChooseOutputButton");
            _chooseOutputBtn.Click += OnChooseOutputClick;
            _openOutputDirBtn = CreateSecondaryButton(Loc.Get("btn_open_dir"), "OpenOutputDirButton");
            _openOutputDirBtn.Margin = new Thickness(6, 0, 0, 0);
            _openOutputDirBtn.Click += OnOpenOutputDirClick;
            outBtns.Children.Add(_chooseOutputBtn);
            outBtns.Children.Add(_openOutputDirBtn);
            DockPanel.SetDock(outBtns, Dock.Right);
            outHeader.Children.Add(outBtns);

            outStack.Children.Add(outHeader);
            _outputPathText = new TextBlock
            {
                FontFamily = new FontFamily("Consolas"),
                FontSize = 12,
                Foreground = TextPrimary,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 6, 0, 0)
            };
            AutomationProperties.SetAutomationId(_outputPathText, "OutputPathText");
            outStack.Children.Add(_outputPathText);

            outCard.Child = outStack;
            Grid.SetColumn(outCard, 2);
            grid.Children.Add(outCard);

            return grid;
        }

        private UIElement BuildModLibraryCard()
        {
            var card = CreateCard(new Thickness(14, 12, 14, 12));
            var dock = new DockPanel();

            var topBar = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 0, 0, 8) };
            var titleStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            titleStack.Children.Add(new TextBlock
            {
                Text = Loc.Get("mods_title"),
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                Foreground = TextPrimary,
                VerticalAlignment = VerticalAlignment.Center
            });
            _modCountText = new TextBlock
            {
                FontSize = 12,
                Foreground = TextSecondary,
                Margin = new Thickness(10, 1, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            AutomationProperties.SetAutomationId(_modCountText, "ModCountText");
            titleStack.Children.Add(_modCountText);
            DockPanel.SetDock(titleStack, Dock.Left);
            topBar.Children.Add(titleStack);

            var actionBtns = new StackPanel { Orientation = Orientation.Horizontal };
            _selectAllBtn = CreateSecondaryButton(Loc.Get("btn_select_all"), "SelectAllModsButton");
            _selectAllBtn.Click += OnSelectAllClick;
            _clearAllBtn = CreateSecondaryButton(Loc.Get("btn_clear"), "ClearAllModsButton");
            _clearAllBtn.Margin = new Thickness(6, 0, 0, 0);
            _clearAllBtn.Click += OnClearAllClick;
            _refreshModsBtn = CreateSecondaryButton(Loc.Get("btn_refresh"), "RefreshModsButton");
            _refreshModsBtn.Margin = new Thickness(6, 0, 0, 0);
            _refreshModsBtn.Click += OnRefreshModsClick;
            actionBtns.Children.Add(_selectAllBtn);
            actionBtns.Children.Add(_clearAllBtn);
            actionBtns.Children.Add(_refreshModsBtn);
            DockPanel.SetDock(actionBtns, Dock.Right);
            topBar.Children.Add(actionBtns);

            DockPanel.SetDock(topBar, Dock.Top);
            dock.Children.Add(topBar);

            // Search box
            var searchWrap = new Border
            {
                Background = BgInput,
                BorderBrush = BorderSubtle,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(8, 4, 8, 4),
                Margin = new Thickness(0, 0, 0, 8)
            };
            var searchGrid = new Grid();
            var placeholder = new TextBlock
            {
                Text = Loc.Get("search_placeholder"),
                Foreground = TextMuted,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false
            };
            _searchBox = new TextBox
            {
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Foreground = TextPrimary,
                CaretBrush = TextPrimary,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center
            };
            AutomationProperties.SetAutomationId(_searchBox, "ModSearchBox");
            _searchBox.TextChanged += delegate
            {
                _searchQuery = (_searchBox.Text ?? "").Trim();
                placeholder.Visibility = string.IsNullOrEmpty(_searchQuery) ? Visibility.Visible : Visibility.Collapsed;
                RebuildFilteredMods();
            };
            searchGrid.Children.Add(placeholder);
            searchGrid.Children.Add(_searchBox);
            searchWrap.Child = searchGrid;
            DockPanel.SetDock(searchWrap, Dock.Top);
            dock.Children.Add(searchWrap);

            _modLibraryList = new ListBox
            {
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                ItemsSource = _filteredMods,
                ItemTemplate = CreateModLibraryItemTemplate()
            };
            ScrollViewer.SetHorizontalScrollBarVisibility(_modLibraryList, ScrollBarVisibility.Disabled);
            ScrollViewer.SetCanContentScroll(_modLibraryList, true);
            VirtualizingPanel.SetIsVirtualizing(_modLibraryList, true);
            VirtualizingPanel.SetVirtualizationMode(_modLibraryList, VirtualizationMode.Recycling);
            AutomationProperties.SetAutomationId(_modLibraryList, "ModLibraryList");
            ApplyCleanListBoxItemStyle(_modLibraryList);
            dock.Children.Add(_modLibraryList);

            card.Child = dock;
            return card;
        }

        private UIElement BuildRightExecutionColumn()
        {
            var grid = new Grid();
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star), MinHeight = 140 });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(10) });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            // Top: Apply Order Queue Card
            var queueCard = CreateCard(new Thickness(14, 10, 14, 10));
            var queueDock = new DockPanel();

            var qHeader = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 0, 0, 8) };
            var qTitle = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            qTitle.Children.Add(new TextBlock
            {
                Text = Loc.Get("queue_title"),
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                Foreground = TextPrimary
            });
            _queueCountText = new TextBlock
            {
                FontSize = 12,
                Foreground = TextSecondary,
                Margin = new Thickness(8, 1, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            AutomationProperties.SetAutomationId(_queueCountText, "QueueCountText");
            qTitle.Children.Add(_queueCountText);
            DockPanel.SetDock(qTitle, Dock.Left);
            qHeader.Children.Add(qTitle);

            var qBtns = new StackPanel { Orientation = Orientation.Horizontal };
            _moveUpBtn = CreateSecondaryButton(Loc.Get("btn_up"), "QueueMoveUpButton");
            _moveUpBtn.Click += OnMoveUpClick;
            _moveDownBtn = CreateSecondaryButton(Loc.Get("btn_down"), "QueueMoveDownButton");
            _moveDownBtn.Margin = new Thickness(5, 0, 0, 0);
            _moveDownBtn.Click += OnMoveDownClick;
            _removeQueueBtn = CreateSecondaryButton(Loc.Get("btn_remove"), "QueueRemoveButton");
            _removeQueueBtn.Margin = new Thickness(5, 0, 0, 0);
            _removeQueueBtn.Click += OnRemoveFromQueueClick;
            qBtns.Children.Add(_moveUpBtn);
            qBtns.Children.Add(_moveDownBtn);
            qBtns.Children.Add(_removeQueueBtn);
            DockPanel.SetDock(qBtns, Dock.Right);
            qHeader.Children.Add(qBtns);

            DockPanel.SetDock(qHeader, Dock.Top);
            queueDock.Children.Add(qHeader);

            _smartSort = new CheckBox
            {
                Content = Loc.Get("smart_sort"),
                ToolTip = Loc.Get("smart_hint"),
                Foreground = TextPrimary,
                Margin = new Thickness(0, 0, 0, 6),
                IsChecked = _config.SmartSort
            };
            AutomationProperties.SetAutomationId(_smartSort, "SmartSortCheckBox");
            void ChangeSmartSort(object sender, RoutedEventArgs args)
            {
                _config.SmartSort = _smartSort.IsChecked == true;
                if (_config.SmartSort) SortQueue();
                PersistConfig();
                UpdateAllVisualState();
            }
            _smartSort.Checked += ChangeSmartSort;
            _smartSort.Unchecked += ChangeSmartSort;
            DockPanel.SetDock(_smartSort, Dock.Top);
            queueDock.Children.Add(_smartSort);

            _queueList = new ListBox
            {
                Background = BgInput,
                BorderBrush = BorderSubtle,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(4),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                ItemsSource = _orderedSelectedMods,
                ItemTemplate = CreateQueueItemTemplate()
            };
            ScrollViewer.SetHorizontalScrollBarVisibility(_queueList, ScrollBarVisibility.Disabled);
            AutomationProperties.SetAutomationId(_queueList, "ApplyOrderList");
            ApplyCleanListBoxItemStyle(_queueList);
            _queueList.SelectionChanged += delegate { UpdateQueueButtonsState(); };
            queueDock.Children.Add(_queueList);

            queueCard.Child = queueDock;
            Grid.SetRow(queueCard, 0);
            grid.Children.Add(queueCard);

            // Bottom: Action & Live Progress Card
            var execCard = CreateCard(new Thickness(12, 10, 12, 10));
            var execStack = new StackPanel();

            // Primary CTA Button + Launch Game button + mid-run Cancel button
            var ctaGrid = new Grid();
            ctaGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            ctaGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            ctaGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            _applySaveBtn = CreatePrimaryButton(Loc.Get("cta_apply_save"), "PrimaryApplySaveButton");
            _applySaveBtn.Click += OnApplyAndSaveClick;
            Grid.SetColumn(_applySaveBtn, 0);
            ctaGrid.Children.Add(_applySaveBtn);

            _launchGameBtn = CreateSecondaryButton(Loc.Get("btn_launch_game"), "LaunchGameButton");
            _launchGameBtn.Height = 36;
            _launchGameBtn.MinWidth = 92;
            _launchGameBtn.Margin = new Thickness(8, 0, 0, 0);
            _launchGameBtn.Foreground = StatusGreenFg;
            _launchGameBtn.Background = StatusGreenBg;
            _launchGameBtn.BorderBrush = StatusGreenFg;
            _launchGameBtn.FontWeight = FontWeights.SemiBold;
            _launchGameBtn.Click += OnLaunchGameClick;
            Grid.SetColumn(_launchGameBtn, 1);
            ctaGrid.Children.Add(_launchGameBtn);

            _cancelRunBtn = CreateSecondaryButton(Loc.Get("btn_cancel"), "CancelRunButton");
            _cancelRunBtn.Height = 36;
            _cancelRunBtn.MinWidth = 86;
            _cancelRunBtn.Margin = new Thickness(8, 0, 0, 0);
            _cancelRunBtn.Foreground = StatusRedFg;
            _cancelRunBtn.Background = StatusRedBg;
            _cancelRunBtn.BorderBrush = StatusRedFg;
            _cancelRunBtn.Visibility = Visibility.Collapsed;
            _cancelRunBtn.Click += OnCancelRunClick;
            Grid.SetColumn(_cancelRunBtn, 2);
            ctaGrid.Children.Add(_cancelRunBtn);

            execStack.Children.Add(ctaGrid);

            _readinessHintText = new TextBlock
            {
                FontSize = 11,
                Foreground = StatusAmberFg,
                Margin = new Thickness(2, 4, 2, 0),
                TextWrapping = TextWrapping.Wrap,
                Visibility = Visibility.Collapsed
            };
            execStack.Children.Add(_readinessHintText);

            // 5-stage milestone stepper clearly separating "补丁完成" and "文件写出成功"
            var stepper = new UniformGrid { Columns = 5, Margin = new Thickness(0, 8, 0, 6) };
            string[] stepNames = { Loc.Get("step_0"), Loc.Get("step_1"), Loc.Get("step_2"), Loc.Get("step_3"), Loc.Get("step_4") };
            _stepBorders = new Border[stepNames.Length];
            _stepTexts = new TextBlock[stepNames.Length];
            for (int i = 0; i < stepNames.Length; i++)
            {
                var txt = new TextBlock
                {
                    Text = stepNames[i],
                    FontSize = 11,
                    FontWeight = FontWeights.Medium,
                    Foreground = TextMuted,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                var brd = new Border
                {
                    Background = StatusNeutralBg,
                    BorderBrush = BorderSubtle,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(4, 4, 4, 4),
                    Margin = new Thickness(i == 0 ? 0 : 3, 0, i == stepNames.Length - 1 ? 0 : 3, 0),
                    Child = txt
                };
                AutomationProperties.SetAutomationId(brd, "StepPill_" + i);
                _stepBorders[i] = brd;
                _stepTexts[i] = txt;
                stepper.Children.Add(brd);
            }
            execStack.Children.Add(stepper);

            // 4 live metric tiles
            var metrics = new UniformGrid { Columns = 2, Margin = new Thickness(0, 0, 0, 4) };
            metrics.Children.Add(CreateMetricTile(Loc.Get("metric_stage"), Loc.Get("stage_idle"), "StatusStageText", out _stageValueText));
            metrics.Children.Add(CreateMetricTile(Loc.Get("metric_mod"), "—", "StatusModText", out _currentModValueText));
            metrics.Children.Add(CreateMetricTile(Loc.Get("metric_done"), "0 / 0", "StatusCountText", out _completedCountText));
            metrics.Children.Add(CreateMetricTile(Loc.Get("metric_elapsed"), "00:00", "StatusElapsedText", out _elapsedValueText));
            execStack.Children.Add(metrics);

            // Indeterminate progress indicator (never displays guessed percentages)
            _activityBar = new ProgressBar
            {
                Height = 5,
                Minimum = 0,
                Maximum = 100,
                Value = 0,
                IsIndeterminate = false,
                Background = BgInput,
                Foreground = AccentGold,
                BorderThickness = new Thickness(0),
                Margin = new Thickness(0, 0, 0, 4)
            };
            AutomationProperties.SetAutomationId(_activityBar, "ActivityProgressBar");
            execStack.Children.Add(_activityBar);

            _detailStatusText = new TextBlock
            {
                Text = Loc.Get("detail_idle"),
                FontSize = 11.5,
                Foreground = TextSecondary,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            AutomationProperties.SetAutomationId(_detailStatusText, "DetailStatusText");
            execStack.Children.Add(_detailStatusText);

            // Result / Failure Diagnostic Banner (compact header row with inline actions so nothing clips)
            _resultBanner = new Border
            {
                Visibility = Visibility.Collapsed,
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 7, 10, 7),
                Margin = new Thickness(0, 6, 0, 0)
            };
            AutomationProperties.SetAutomationId(_resultBanner, "ResultBanner");
            var resStack = new StackPanel();
            var resHeader = new DockPanel { LastChildFill = false };
            _resultTitleText = new TextBlock
            {
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            AutomationProperties.SetAutomationId(_resultTitleText, "ResultTitleText");
            DockPanel.SetDock(_resultTitleText, Dock.Left);
            resHeader.Children.Add(_resultTitleText);

            _resultActionsPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };
            DockPanel.SetDock(_resultActionsPanel, Dock.Right);
            resHeader.Children.Add(_resultActionsPanel);

            _resultBodyText = new TextBlock
            {
                FontSize = 11,
                Foreground = TextPrimary,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 0)
            };
            AutomationProperties.SetAutomationId(_resultBodyText, "ResultBodyText");
            resStack.Children.Add(resHeader);
            resStack.Children.Add(_resultBodyText);
            _resultBanner.Child = resStack;
            execStack.Children.Add(_resultBanner);

            execCard.Child = execStack;
            Grid.SetRow(execCard, 2);
            grid.Children.Add(execCard);

            return grid;
        }

        private UIElement BuildLogDrawer()
        {
            var card = CreateCard(new Thickness(14, 10, 14, 10));
            var dock = new DockPanel();

            var toolbar = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 0, 0, 8) };
            var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            left.Children.Add(new TextBlock
            {
                Text = Loc.Get("log_title"),
                FontSize = 13.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = TextPrimary,
                VerticalAlignment = VerticalAlignment.Center
            });

            _summaryLogRadio = new RadioButton
            {
                Content = Loc.Get("log_summary"),
                GroupName = "LogViewMode",
                IsChecked = !_showFullLog,
                Foreground = TextPrimary,
                FontSize = 12,
                Margin = new Thickness(14, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            AutomationProperties.SetAutomationId(_summaryLogRadio, "LogSummaryRadio");
            _summaryLogRadio.Checked += delegate
            {
                _showFullLog = false;
                RenderLogText(true);
            };

            _fullLogRadio = new RadioButton
            {
                Content = Loc.Get("log_full"),
                GroupName = "LogViewMode",
                IsChecked = _showFullLog,
                Foreground = TextPrimary,
                FontSize = 12,
                Margin = new Thickness(2, 0, 12, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            AutomationProperties.SetAutomationId(_fullLogRadio, "LogFullRadio");
            _fullLogRadio.Checked += delegate
            {
                _showFullLog = true;
                RefreshLogView(true);
            };

            _logFileStatusText = new TextBlock
            {
                FontSize = 11.5,
                Foreground = TextMuted,
                VerticalAlignment = VerticalAlignment.Center
            };
            AutomationProperties.SetAutomationId(_logFileStatusText, "LogFileStatusText");

            left.Children.Add(_summaryLogRadio);
            left.Children.Add(_fullLogRadio);
            left.Children.Add(_logFileStatusText);
            DockPanel.SetDock(left, Dock.Left);
            toolbar.Children.Add(left);

            var right = new StackPanel { Orientation = Orientation.Horizontal };
            _copyLogBtn = CreateSecondaryButton(Loc.Get("btn_copy_log"), "CopyLogButton");
            _copyLogBtn.Click += OnCopyLogClick;
            _openLogFolderBtn = CreateSecondaryButton(Loc.Get("btn_open_logs"), "OpenLogFolderButton");
            _openLogFolderBtn.Margin = new Thickness(6, 0, 0, 0);
            _openLogFolderBtn.Click += OnOpenLogFolderClick;
            right.Children.Add(_copyLogBtn);
            right.Children.Add(_openLogFolderBtn);
            DockPanel.SetDock(right, Dock.Right);
            toolbar.Children.Add(right);

            DockPanel.SetDock(toolbar, Dock.Top);
            dock.Children.Add(toolbar);

            var logHost = new Grid();

            _logSummaryBox = new RichTextBox
            {
                IsReadOnly = true,
                IsDocumentEnabled = false,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 12,
                Background = BgInput,
                Foreground = LogDefaultFg,
                BorderBrush = BorderSubtle,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(8, 6, 8, 6),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                Document = new FlowDocument
                {
                    PageWidth = 4000,
                    PagePadding = new Thickness(0),
                    LineHeight = 18
                }
            };
            AutomationProperties.SetAutomationId(_logSummaryBox, "LogSummaryBox");

            _logOutputBox = new TextBox
            {
                IsReadOnly = true,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.NoWrap,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 12,
                Background = BgInput,
                Foreground = LogDefaultFg,
                BorderBrush = BorderSubtle,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(8, 6, 8, 6),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                Visibility = Visibility.Collapsed
            };
            AutomationProperties.SetAutomationId(_logOutputBox, "LogOutputBox");

            logHost.Children.Add(_logSummaryBox);
            logHost.Children.Add(_logOutputBox);
            dock.Children.Add(logHost);

            card.Child = dock;
            return card;
        }

        private DataTemplate CreateModLibraryItemTemplate()
        {
            var template = new DataTemplate(typeof(ModEntryViewModel));
            var borderFactory = new FrameworkElementFactory(typeof(Border));
            borderFactory.SetValue(Border.BackgroundProperty, BgElevated);
            borderFactory.SetValue(Border.BorderBrushProperty, BorderSubtle);
            borderFactory.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            borderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
            borderFactory.SetValue(Border.PaddingProperty, new Thickness(10, 7, 10, 7));
            borderFactory.SetValue(Border.MarginProperty, new Thickness(0, 0, 2, 6));

            var outerStack = new FrameworkElementFactory(typeof(StackPanel));

            var gridFactory = new FrameworkElementFactory(typeof(Grid));
            var c0 = new FrameworkElementFactory(typeof(ColumnDefinition));
            c0.SetValue(ColumnDefinition.WidthProperty, GridLength.Auto);
            var c1 = new FrameworkElementFactory(typeof(ColumnDefinition));
            c1.SetValue(ColumnDefinition.WidthProperty, GridLength.Auto);
            var c2 = new FrameworkElementFactory(typeof(ColumnDefinition));
            c2.SetValue(ColumnDefinition.WidthProperty, new GridLength(1, GridUnitType.Star));
            var c3 = new FrameworkElementFactory(typeof(ColumnDefinition));
            c3.SetValue(ColumnDefinition.WidthProperty, GridLength.Auto);
            gridFactory.AppendChild(c0);
            gridFactory.AppendChild(c1);
            gridFactory.AppendChild(c2);
            gridFactory.AppendChild(c3);

            var cbFactory = new FrameworkElementFactory(typeof(CheckBox));
            cbFactory.SetBinding(ToggleButton.IsCheckedProperty, new System.Windows.Data.Binding("IsSelected")
            {
                Mode = System.Windows.Data.BindingMode.TwoWay,
                UpdateSourceTrigger = System.Windows.Data.UpdateSourceTrigger.PropertyChanged
            });
            cbFactory.SetBinding(UIElement.IsEnabledProperty, new System.Windows.Data.Binding("CanEditSelection"));
            cbFactory.SetBinding(AutomationProperties.NameProperty, new System.Windows.Data.Binding("Name"));
            cbFactory.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            cbFactory.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 10, 0));
            cbFactory.SetValue(Grid.ColumnProperty, 0);
            gridFactory.AppendChild(cbFactory);

            var iconBorder = new FrameworkElementFactory(typeof(Border));
            iconBorder.SetValue(Border.WidthProperty, 34.0);
            iconBorder.SetValue(Border.HeightProperty, 34.0);
            iconBorder.SetValue(Border.CornerRadiusProperty, new CornerRadius(5));
            iconBorder.SetValue(Border.BackgroundProperty, BgInput);
            iconBorder.SetValue(Border.BorderBrushProperty, BorderSubtle);
            iconBorder.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            iconBorder.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 10, 0));
            iconBorder.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            iconBorder.SetValue(Grid.ColumnProperty, 1);

            var imgFactory = new FrameworkElementFactory(typeof(Image));
            imgFactory.SetBinding(Image.SourceProperty, new System.Windows.Data.Binding("IconImage"));
            imgFactory.SetValue(Image.StretchProperty, Stretch.UniformToFill);
            iconBorder.AppendChild(imgFactory);
            gridFactory.AppendChild(iconBorder);

            var infoStack = new FrameworkElementFactory(typeof(StackPanel));
            infoStack.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            infoStack.SetValue(Grid.ColumnProperty, 2);

            var nameRow = new FrameworkElementFactory(typeof(StackPanel));
            nameRow.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);

            var nameTxt = new FrameworkElementFactory(typeof(TextBlock));
            nameTxt.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("Name"));
            nameTxt.SetValue(TextBlock.FontSizeProperty, 13.0);
            nameTxt.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
            nameTxt.SetValue(TextBlock.ForegroundProperty, TextPrimary);
            nameRow.AppendChild(nameTxt);

            var orderTxt = new FrameworkElementFactory(typeof(TextBlock));
            orderTxt.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("OrderLabel"));
            orderTxt.SetValue(TextBlock.FontSizeProperty, 11.5);
            orderTxt.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
            orderTxt.SetValue(TextBlock.ForegroundProperty, AccentGold);
            orderTxt.SetValue(FrameworkElement.MarginProperty, new Thickness(8, 1, 0, 0));
            nameRow.AppendChild(orderTxt);

            var verWarnTxt = new FrameworkElementFactory(typeof(TextBlock));
            verWarnTxt.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("VersionMismatchText"));
            verWarnTxt.SetBinding(UIElement.VisibilityProperty, new System.Windows.Data.Binding("VersionMismatchVisibility"));
            verWarnTxt.SetValue(TextBlock.FontSizeProperty, 11.0);
            verWarnTxt.SetValue(TextBlock.FontWeightProperty, FontWeights.Medium);
            verWarnTxt.SetValue(TextBlock.ForegroundProperty, StatusAmberFg);
            verWarnTxt.SetValue(FrameworkElement.MarginProperty, new Thickness(8, 1, 0, 0));
            nameRow.AppendChild(verWarnTxt);

            infoStack.AppendChild(nameRow);

            var subTxt = new FrameworkElementFactory(typeof(TextBlock));
            subTxt.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("Subtitle"));
            subTxt.SetValue(TextBlock.FontSizeProperty, 11.0);
            subTxt.SetValue(TextBlock.ForegroundProperty, TextMuted);
            subTxt.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 2, 0, 0));
            infoStack.AppendChild(subTxt);

            var descTxt = new FrameworkElementFactory(typeof(TextBlock));
            descTxt.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("SummaryText"));
            descTxt.SetBinding(UIElement.VisibilityProperty, new System.Windows.Data.Binding("SummaryVisibility"));
            descTxt.SetValue(TextBlock.FontSizeProperty, 11.5);
            descTxt.SetValue(TextBlock.ForegroundProperty, TextSecondary);
            descTxt.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
            descTxt.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 2, 0, 0));
            infoStack.AppendChild(descTxt);

            gridFactory.AppendChild(infoStack);

            var rightStack = new FrameworkElementFactory(typeof(StackPanel));
            rightStack.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            rightStack.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Right);
            rightStack.SetValue(FrameworkElement.MarginProperty, new Thickness(10, 0, 2, 0));
            rightStack.SetValue(Grid.ColumnProperty, 3);

            var statusTxt = new FrameworkElementFactory(typeof(TextBlock));
            statusTxt.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("StatusText"));
            statusTxt.SetBinding(TextBlock.ForegroundProperty, new System.Windows.Data.Binding("StatusBrush"));
            statusTxt.SetValue(TextBlock.FontSizeProperty, 11.5);
            statusTxt.SetValue(TextBlock.FontWeightProperty, FontWeights.Medium);
            statusTxt.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Right);
            rightStack.AppendChild(statusTxt);

            var expandToggle = new FrameworkElementFactory(typeof(ToggleButton));
            expandToggle.SetBinding(ToggleButton.IsCheckedProperty, new System.Windows.Data.Binding("IsExpanded")
            {
                Mode = System.Windows.Data.BindingMode.TwoWay,
                UpdateSourceTrigger = System.Windows.Data.UpdateSourceTrigger.PropertyChanged
            });
            expandToggle.SetBinding(ContentControl.ContentProperty, new System.Windows.Data.Binding("ExpandButtonText"));
            expandToggle.SetBinding(UIElement.VisibilityProperty, new System.Windows.Data.Binding("ExpandButtonVisibility"));
            expandToggle.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Right);
            expandToggle.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 4, 0, 0));
            expandToggle.SetValue(Control.PaddingProperty, new Thickness(7, 2, 7, 2));
            expandToggle.SetValue(Control.FontSizeProperty, 11.0);
            expandToggle.SetValue(Control.ForegroundProperty, StatusBlueFg);
            expandToggle.SetValue(Control.BackgroundProperty, StatusNeutralBg);
            expandToggle.SetValue(Control.BorderBrushProperty, BorderSubtle);
            expandToggle.SetValue(Control.BorderThicknessProperty, new Thickness(1));
            expandToggle.SetValue(FrameworkElement.CursorProperty, Cursors.Hand);
            expandToggle.SetValue(Control.TemplateProperty, CreateExpandToggleTemplate());
            rightStack.AppendChild(expandToggle);

            gridFactory.AppendChild(rightStack);
            outerStack.AppendChild(gridFactory);

            // Expandable full description box
            var detailBox = new FrameworkElementFactory(typeof(Border));
            detailBox.SetBinding(UIElement.VisibilityProperty, new System.Windows.Data.Binding("FullDescriptionVisibility"));
            detailBox.SetValue(Border.BackgroundProperty, BgInput);
            detailBox.SetValue(Border.BorderBrushProperty, BorderSubtle);
            detailBox.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            detailBox.SetValue(Border.CornerRadiusProperty, new CornerRadius(5));
            detailBox.SetValue(Border.PaddingProperty, new Thickness(10, 8, 10, 8));
            detailBox.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 8, 0, 0));

            var detailStack = new FrameworkElementFactory(typeof(StackPanel));
            var fullDescTxt = new FrameworkElementFactory(typeof(TextBlock));
            fullDescTxt.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("FullDescriptionText"));
            fullDescTxt.SetValue(TextBlock.FontSizeProperty, 12.0);
            fullDescTxt.SetValue(TextBlock.ForegroundProperty, TextPrimary);
            fullDescTxt.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
            fullDescTxt.SetValue(TextBlock.LineHeightProperty, 19.0);
            detailStack.AppendChild(fullDescTxt);

            var metaTxt = new FrameworkElementFactory(typeof(TextBlock));
            metaTxt.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("ExtraMetaText"));
            metaTxt.SetValue(TextBlock.FontFamilyProperty, new FontFamily("Consolas"));
            metaTxt.SetValue(TextBlock.FontSizeProperty, 11.0);
            metaTxt.SetValue(TextBlock.ForegroundProperty, TextMuted);
            metaTxt.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 6, 0, 0));
            detailStack.AppendChild(metaTxt);

            detailBox.AppendChild(detailStack);
            outerStack.AppendChild(detailBox);

            borderFactory.AppendChild(outerStack);
            template.VisualTree = borderFactory;
            return template;
        }

        private static ControlTemplate CreateExpandToggleTemplate()
        {
            var template = new ControlTemplate(typeof(ToggleButton));
            var bd = new FrameworkElementFactory(typeof(Border), "bd");
            bd.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
            bd.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
            bd.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Control.BorderThicknessProperty));
            bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
            bd.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));

            var cp = new FrameworkElementFactory(typeof(ContentPresenter));
            cp.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            cp.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
            bd.AppendChild(cp);

            template.VisualTree = bd;

            var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(Border.BackgroundProperty, StatusBlueBg, "bd"));
            hover.Setters.Add(new Setter(Border.BorderBrushProperty, StatusBlueFg, "bd"));
            template.Triggers.Add(hover);

            var chkd = new Trigger { Property = ToggleButton.IsCheckedProperty, Value = true };
            chkd.Setters.Add(new Setter(Border.BackgroundProperty, StatusBlueBg, "bd"));
            chkd.Setters.Add(new Setter(Border.BorderBrushProperty, StatusBlueFg, "bd"));
            template.Triggers.Add(chkd);

            return template;
        }

        private DataTemplate CreateQueueItemTemplate()
        {
            var template = new DataTemplate(typeof(ModEntryViewModel));
            var borderFactory = new FrameworkElementFactory(typeof(Border));
            borderFactory.SetValue(Border.BackgroundProperty, BgElevated);
            borderFactory.SetValue(Border.BorderBrushProperty, BorderSubtle);
            borderFactory.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            borderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(5));
            borderFactory.SetValue(Border.PaddingProperty, new Thickness(9, 5, 9, 5));
            borderFactory.SetValue(Border.MarginProperty, new Thickness(0, 0, 0, 4));

            var gridFactory = new FrameworkElementFactory(typeof(Grid));
            var c0 = new FrameworkElementFactory(typeof(ColumnDefinition));
            c0.SetValue(ColumnDefinition.WidthProperty, new GridLength(32));
            var c1 = new FrameworkElementFactory(typeof(ColumnDefinition));
            c1.SetValue(ColumnDefinition.WidthProperty, new GridLength(1, GridUnitType.Star));
            var c2 = new FrameworkElementFactory(typeof(ColumnDefinition));
            c2.SetValue(ColumnDefinition.WidthProperty, GridLength.Auto);
            gridFactory.AppendChild(c0);
            gridFactory.AppendChild(c1);
            gridFactory.AppendChild(c2);

            var idxTxt = new FrameworkElementFactory(typeof(TextBlock));
            idxTxt.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("OrderLabel"));
            idxTxt.SetValue(TextBlock.FontFamilyProperty, new FontFamily("Consolas"));
            idxTxt.SetValue(TextBlock.FontSizeProperty, 12.0);
            idxTxt.SetValue(TextBlock.FontWeightProperty, FontWeights.Bold);
            idxTxt.SetValue(TextBlock.ForegroundProperty, AccentGold);
            idxTxt.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            idxTxt.SetValue(Grid.ColumnProperty, 0);
            gridFactory.AppendChild(idxTxt);

            var nameTxt = new FrameworkElementFactory(typeof(TextBlock));
            nameTxt.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("Name"));
            nameTxt.SetValue(TextBlock.FontSizeProperty, 12.5);
            nameTxt.SetValue(TextBlock.ForegroundProperty, TextPrimary);
            nameTxt.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
            nameTxt.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            nameTxt.SetValue(Grid.ColumnProperty, 1);
            gridFactory.AppendChild(nameTxt);

            var statusTxt = new FrameworkElementFactory(typeof(TextBlock));
            statusTxt.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("StatusText"));
            statusTxt.SetBinding(TextBlock.ForegroundProperty, new System.Windows.Data.Binding("StatusBrush"));
            statusTxt.SetValue(TextBlock.FontSizeProperty, 11.0);
            statusTxt.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            statusTxt.SetValue(FrameworkElement.MarginProperty, new Thickness(8, 0, 0, 0));
            statusTxt.SetValue(Grid.ColumnProperty, 2);
            gridFactory.AppendChild(statusTxt);

            borderFactory.AppendChild(gridFactory);
            template.VisualTree = borderFactory;
            return template;
        }

        private void LoadInitialPaths()
        {
            var launcherDir = WorkbenchConfig.GetLauncherDirectory();
            if (!string.IsNullOrWhiteSpace(_config.BaseDataPath) && File.Exists(_config.BaseDataPath))
            {
                _baseDataPath = _config.BaseDataPath;
            }
            else
            {
                // Auto-detect game folder: prefer existing vanilla.win backup, otherwise data.win.
                var parentDir = Directory.GetParent(launcherDir.TrimEnd('\\', '/'));
                var searchDirs = new List<string>();
                if (parentDir != null) searchDirs.Add(parentDir.FullName);
                searchDirs.Add(launcherDir);
                searchDirs.Add(@"C:\Program Files (x86)\Steam\steamapps\common\Stoneshard");

                string[] fileNames = { "vanilla.win", "data.win" };
                foreach (var dir in searchDirs)
                {
                    if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) continue;
                    foreach (var fn in fileNames)
                    {
                        var candidate = Path.Combine(dir, fn);
                        if (File.Exists(candidate))
                        {
                            _baseDataPath = candidate;
                            break;
                        }
                    }
                    if (!string.IsNullOrEmpty(_baseDataPath)) break;
                }
            }

            if (!string.IsNullOrWhiteSpace(_config.OutputDataPath))
            {
                _outputDataPath = _config.OutputDataPath;
            }
            else if (!string.IsNullOrWhiteSpace(_baseDataPath))
            {
                var baseDir = Path.GetDirectoryName(_baseDataPath);
                _outputDataPath = !string.IsNullOrEmpty(baseDir)
                    ? Path.Combine(baseDir, "data.win")
                    : Path.Combine(launcherDir, "output", "data.win");
            }
            else
            {
                _outputDataPath = Path.Combine(launcherDir, "output", "data.win");
            }
            RefreshGameEnvironment();
        }

        private bool NeedsAutoVanillaBackup(out string backupTargetPath)
        {
            backupTargetPath = null;
            if (string.IsNullOrWhiteSpace(_baseDataPath) || string.IsNullOrWhiteSpace(_outputDataPath)) return false;
            try
            {
                var fullBase = Path.GetFullPath(_baseDataPath);
                var fullOut = Path.GetFullPath(_outputDataPath);
                if (!string.Equals(fullBase, fullOut, StringComparison.OrdinalIgnoreCase)) return false;
                if (!string.Equals(Path.GetFileName(fullBase), "data.win", StringComparison.OrdinalIgnoreCase)) return false;
                var dir = Path.GetDirectoryName(fullBase);
                if (string.IsNullOrEmpty(dir)) return false;
                var vanilla = Path.Combine(dir, "vanilla.win");
                if (File.Exists(vanilla)) return false;
                backupTargetPath = vanilla;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private void PopulateModsFromBridge(bool applySavedOrder)
        {
            _suppressSelectionEvents = true;
            try
            {
                var prevSelectedOrder = _orderedSelectedMods.Select(m => m.Name).ToList();
                foreach (var old in _allMods)
                {
                    old.PropertyChanged -= OnModPropertyChanged;
                }
                _allMods.Clear();
                _orderedSelectedMods.Clear();

                var snapshots = _bridge.ReadLoadedModsOnUiThread();
                var byName = new Dictionary<string, ModEntryViewModel>(StringComparer.OrdinalIgnoreCase);

                foreach (var snap in snapshots)
                {
                    var vm = new ModEntryViewModel
                    {
                        RawModFile = snap.RawModFile,
                        Name = snap.Name,
                        BuildMslVersion = snap.Version,
                        SmlPath = snap.Path,
                        Author = snap.Author,
                        ModVersion = snap.ModVersion,
                        TargetVersion = snap.TargetVersion,
                        Description = snap.Description,
                        ShortDesc = snap.ShortDesc,
                        FileExists = !string.IsNullOrEmpty(snap.Path) && File.Exists(snap.Path),
                        IconImage = ModEntryViewModel.CreateFrozenImage(snap.IconBytes),
                        IsSelected = false,
                        RunState = ModRunState.Idle
                    };
                    vm.PropertyChanged += OnModPropertyChanged;
                    _allMods.Add(vm);
                    if (!byName.ContainsKey(vm.Name)) byName[vm.Name] = vm;
                }

                var restoreList = prevSelectedOrder;
                if (applySavedOrder)
                {
                    restoreList = _config.EnabledModsOrder;
                    if (!_config.SelectionSaved && restoreList.Count == 0)
                    {
                        var legacy = ModShardLauncher.Main.Settings?.EnableMods;
                        restoreList = legacy?.Count > 0 ? legacy :
                            snapshots.Where(s => s.IsEnabled).Select(s => s.Name).ToList();
                    }
                }
                foreach (var name in restoreList)
                {
                    if (string.IsNullOrWhiteSpace(name) || !byName.TryGetValue(name, out var vm) || vm.IsSelected) continue;
                    vm.IsSelected = true;
                    _orderedSelectedMods.Add(vm);
                }

                _queueReady = true;
                if (_config.SmartSort) SortQueue();
                RenumberQueue();
                RebuildFilteredMods();
                RefreshGameEnvironment();
            }
            finally
            {
                _suppressSelectionEvents = false;
            }
        }

        private void OnModPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (_suppressSelectionEvents || e.PropertyName != "IsSelected") return;
            var vm = sender as ModEntryViewModel;
            if (vm == null) return;

            if (vm.IsSelected)
            {
                if (!_orderedSelectedMods.Contains(vm))
                {
                    _orderedSelectedMods.Add(vm);
                    if (_config.SmartSort) SortQueue();
                }
            }
            else
            {
                _orderedSelectedMods.Remove(vm);
                vm.RunState = ModRunState.Idle;
                vm.ElapsedMs = 0;
            }

            RenumberQueue();
            _lastCompletedMods = 0;
            _hasUnsavedModChanges = true;
            PersistConfig();
            UpdateAllVisualState();
        }

        private void SortQueue()
        {
            var current = _orderedSelectedMods.ToList();
            var sorted = current.ToList();
            if (_config.LastSuccessfulOrder != null &&
                string.Equals(_config.SuccessfulBase, _baseDataPath, StringComparison.OrdinalIgnoreCase))
            {
                var ranks = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (var name in _config.LastSuccessfulOrder)
                    if (!string.IsNullOrEmpty(name)) ranks.TryAdd(name, ranks.Count);
                sorted = current.OrderBy(m => ranks.GetValueOrDefault(m.Name, int.MaxValue)).ToList();
            }

            // Both edit the Mannshire scribe. Preserve the relative order of other mods.
            var shop = sorted.FindIndex(m => m.Name.Equals("greatsword", StringComparison.OrdinalIgnoreCase));
            var night = sorted.FindIndex(m => m.Name.Equals("nightlord", StringComparison.OrdinalIgnoreCase));
            if (shop >= 0 && night > shop)
            {
                var mod = sorted[night];
                sorted.RemoveAt(night);
                sorted.Insert(shop, mod);
            }
            SetQueueOrder(sorted);
        }

        private void SetQueueOrder(List<ModEntryViewModel> sorted)
        {
            if (_orderedSelectedMods.SequenceEqual(sorted)) return;
            _orderedSelectedMods.Clear();
            foreach (var vm in sorted) _orderedSelectedMods.Add(vm);
            RenumberQueue();
            _hasUnsavedModChanges = true;
        }

        private void RenumberQueue()
        {
            foreach (var vm in _allMods)
            {
                vm.OrderNumber = 0;
            }
            for (int i = 0; i < _orderedSelectedMods.Count; i++)
            {
                _orderedSelectedMods[i].OrderNumber = i + 1;
            }
            foreach (var vm in _allMods)
            {
                vm.OnPropertyChanged("StatusText");
            }
        }

        private void RebuildFilteredMods()
        {
            _filteredMods.Clear();
            foreach (var vm in _allMods)
            {
                if (string.IsNullOrEmpty(_searchQuery) ||
                    ContainsIgnoreCase(vm.Name, _searchQuery) ||
                    ContainsIgnoreCase(vm.Author, _searchQuery) ||
                    ContainsIgnoreCase(vm.SummaryText, _searchQuery))
                {
                    _filteredMods.Add(vm);
                }
            }
        }

        private void SwitchView(int index)
        {
            SetTabActive(_tabWorkbenchBtn, index == 0);
            SetTabActive(_tabSourceBtn, index == 1);
            SetTabActive(_tabSettingsBtn, index == 2);

            _workbenchView.Visibility = index == 0 ? Visibility.Visible : Visibility.Collapsed;
            _sourcesView.Visibility = index == 1 ? Visibility.Visible : Visibility.Collapsed;
            _settingsView.Visibility = index == 2 ? Visibility.Visible : Visibility.Collapsed;

            if (index == 1)
            {
                RefreshSourcesView();
            }
            else if (index == 2)
            {
                RefreshSettingsView();
            }
        }

        private Grid BuildSourcesView()
        {
            var root = new Grid { Margin = new Thickness(16, 12, 16, 14) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            var headerCard = CreateCard(new Thickness(14, 12, 14, 12));
            var headerDock = new DockPanel { LastChildFill = false };
            var left = new StackPanel();
            var titleRow = new StackPanel { Orientation = Orientation.Horizontal };
            titleRow.Children.Add(new TextBlock
            {
                Text = Loc.Get("src_title"),
                FontSize = 15,
                FontWeight = FontWeights.SemiBold,
                Foreground = TextPrimary
            });
            _sourcesCountText = new TextBlock
            {
                FontSize = 12,
                Foreground = TextSecondary,
                Margin = new Thickness(10, 2, 0, 0)
            };
            AutomationProperties.SetAutomationId(_sourcesCountText, "SourcesCountText");
            titleRow.Children.Add(_sourcesCountText);
            left.Children.Add(titleRow);

            var modSourcesDir = Path.Combine(WorkbenchConfig.GetLauncherDirectory(), "ModSources");
            left.Children.Add(new TextBlock
            {
                Text = Loc.Get("src_dir_label") + modSourcesDir,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 11.5,
                Foreground = TextMuted,
                Margin = new Thickness(0, 4, 0, 0)
            });
            _sourcesStatusText = new TextBlock
            {
                Text = Loc.Get("src_hint"),
                FontSize = 11.5,
                Foreground = TextSecondary,
                Margin = new Thickness(0, 4, 0, 0)
            };
            AutomationProperties.SetAutomationId(_sourcesStatusText, "SourcesStatusText");
            left.Children.Add(_sourcesStatusText);
            DockPanel.SetDock(left, Dock.Left);
            headerDock.Children.Add(left);

            var btns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var refreshBtn = CreateSecondaryButton(Loc.Get("btn_refresh_src"), "RefreshSourcesButton");
            refreshBtn.Click += delegate
            {
                if (_isBusy) return;
                _bridge.ReloadModFilesOnUiThread();
                PopulateModsFromBridge(false);
                RefreshSourcesView();
            };
            var openSrcBtn = CreateSecondaryButton(Loc.Get("btn_open_src_dir"), "OpenModSourcesFolderButton");
            openSrcBtn.Margin = new Thickness(6, 0, 0, 0);
            openSrcBtn.Click += delegate { OpenFolderSafe(Path.Combine(WorkbenchConfig.GetLauncherDirectory(), "ModSources")); };
            var openModsBtn = CreateSecondaryButton(Loc.Get("btn_open_mods_dir"), "OpenModsFolderFromSourcesButton");
            openModsBtn.Margin = new Thickness(6, 0, 0, 0);
            openModsBtn.Click += delegate { OpenFolderSafe(Path.Combine(WorkbenchConfig.GetLauncherDirectory(), "Mods")); };
            btns.Children.Add(refreshBtn);
            btns.Children.Add(openSrcBtn);
            btns.Children.Add(openModsBtn);
            DockPanel.SetDock(btns, Dock.Right);
            headerDock.Children.Add(btns);
            headerCard.Child = headerDock;

            Grid.SetRow(headerCard, 0);
            root.Children.Add(headerCard);

            var listCard = CreateCard(new Thickness(14, 12, 14, 12));
            listCard.Margin = new Thickness(0, 12, 0, 0);
            var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            _sourcesListPanel = new StackPanel();
            scroll.Content = _sourcesListPanel;
            listCard.Child = scroll;
            Grid.SetRow(listCard, 1);
            root.Children.Add(listCard);

            return root;
        }

        private void RefreshSourcesView()
        {
            var sources = _bridge.ReadModSourcesOnUiThread();
            _sourcesCountText.Text = Loc.Fmt("src_count", sources.Count);
            _sourcesListPanel.Children.Clear();

            if (sources.Count == 0)
            {
                var empty = new Border
                {
                    Background = BgElevated,
                    BorderBrush = BorderSubtle,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(18, 22, 18, 22)
                };
                var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
                stack.Children.Add(new TextBlock
                {
                    Text = Loc.Get("src_empty_title"),
                    FontSize = 14,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = TextPrimary,
                    HorizontalAlignment = HorizontalAlignment.Center
                });
                stack.Children.Add(new TextBlock
                {
                    Text = Loc.Get("src_empty_body"),
                    FontSize = 12,
                    Foreground = TextSecondary,
                    TextAlignment = TextAlignment.Center,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 8, 0, 12)
                });
                var openBtn = CreateSecondaryButton(Loc.Get("btn_open_src_dir"), "EmptyOpenModSourcesButton");
                openBtn.HorizontalAlignment = HorizontalAlignment.Center;
                openBtn.Click += delegate { OpenFolderSafe(Path.Combine(WorkbenchConfig.GetLauncherDirectory(), "ModSources")); };
                stack.Children.Add(openBtn);
                empty.Child = stack;
                _sourcesListPanel.Children.Add(empty);
                return;
            }

            foreach (var src in sources)
            {
                var item = src;
                var rowCard = new Border
                {
                    Background = BgElevated,
                    BorderBrush = BorderSubtle,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(12, 9, 12, 9),
                    Margin = new Thickness(0, 0, 0, 8)
                };
                var dock = new DockPanel { LastChildFill = false };
                var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                info.Children.Add(new TextBlock
                {
                    Text = item.Name,
                    FontSize = 13.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = TextPrimary
                });
                info.Children.Add(new TextBlock
                {
                    Text = item.Path,
                    FontFamily = new FontFamily("Consolas"),
                    FontSize = 11.5,
                    Foreground = TextMuted,
                    Margin = new Thickness(0, 2, 0, 0)
                });
                DockPanel.SetDock(info, Dock.Left);
                dock.Children.Add(info);

                var act = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                var packBtn = CreateSecondaryButton(Loc.Get("btn_pack_sml"), "PackSource_" + item.Name);
                packBtn.Click += async delegate
                {
                    if (_isBusy) return;
                    _isBusy = true;
                    _sourcesStatusText.Text = Loc.Fmt("src_packing", item.Name);
                    UpdateAllVisualState();
                    try
                    {
                        bool ok = await System.Threading.Tasks.Task.Run(() => _bridge.PackModSourceBackground(item.Path));
                        _bridge.ReloadModFilesOnUiThread();
                        PopulateModsFromBridge(false);
                        _sourcesStatusText.Text = ok
                            ? Loc.Fmt("src_pack_ok", item.Name)
                            : Loc.Fmt("src_pack_fail", item.Name);
                    }
                    catch (Exception ex)
                    {
                        _bridge.LogError(ex, "编译打包模组源码失败: " + item.Name);
                        _sourcesStatusText.Text = ex.Message;
                    }
                    finally
                    {
                        _isBusy = false;
                        UpdateAllVisualState();
                        RefreshLogView(true);
                    }
                };
                var openDirBtn = CreateSecondaryButton(Loc.Get("btn_open_dir"), "OpenSourceDir_" + item.Name);
                openDirBtn.Margin = new Thickness(6, 0, 0, 0);
                openDirBtn.Click += delegate { OpenFolderSafe(item.Path); };
                act.Children.Add(packBtn);
                act.Children.Add(openDirBtn);
                DockPanel.SetDock(act, Dock.Right);
                dock.Children.Add(act);

                rowCard.Child = dock;
                _sourcesListPanel.Children.Add(rowCard);
            }
        }

        private ScrollViewer BuildSettingsView()
        {
            var scroll = new ScrollViewer
            {
                Margin = new Thickness(16, 12, 16, 14),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            var stack = new StackPanel { MaxWidth = 860, HorizontalAlignment = HorizontalAlignment.Left };

            // Card 1: General & Language
            var genCard = CreateCard(new Thickness(16, 14, 16, 14));
            var genStack = new StackPanel();
            genStack.Children.Add(new TextBlock
            {
                Text = Loc.Get("set_general_title"),
                FontSize = 15,
                FontWeight = FontWeights.SemiBold,
                Foreground = TextPrimary,
                Margin = new Thickness(0, 0, 0, 10)
            });

            var langRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            langRow.Children.Add(new TextBlock
            {
                Text = Loc.Get("set_lang_label"),
                FontSize = 12.5,
                Foreground = TextPrimary,
                VerticalAlignment = VerticalAlignment.Center,
                Width = 140
            });
            // Order matches MSL UserSettings.ChangeLanguage(int): 0 = Chinese, 1 = English, 2 = Русский
            _settingsLangCombo = new ComboBox
            {
                Width = 190,
                FontSize = 12.5,
                ItemsSource = new[] { "中文", "English", "Русский" }
            };
            AutomationProperties.SetAutomationId(_settingsLangCombo, "SettingsLanguageCombo");
            _settingsLangCombo.SelectionChanged += delegate
            {
                if (_suppressLanguageEvents || _settingsLangCombo.SelectedIndex < 0) return;
                int idx = _settingsLangCombo.SelectedIndex;
                try
                {
                    _bridge.ChangeLanguageOnUiThread(idx);
                    Loc.Current = (UiLang)idx;
                    ApplyLanguageLive(2);
                    if (_settingsStatusText != null)
                    {
                        _settingsStatusText.Text = Loc.Get("set_lang_saved");
                    }
                }
                catch (Exception ex)
                {
                    _bridge.LogError(ex, "切换语言失败");
                    if (_settingsStatusText != null) _settingsStatusText.Text = ex.Message;
                }
            };
            langRow.Children.Add(_settingsLangCombo);
            genStack.Children.Add(langRow);

            genStack.Children.Add(new TextBlock
            {
                Text = Loc.Get("set_log_mode"),
                FontSize = 11.5,
                Foreground = TextSecondary,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 10, 0, 0)
            });
            genCard.Child = genStack;
            stack.Children.Add(genCard);

            // Card 2: Paths & Directories
            var pathCard = CreateCard(new Thickness(16, 14, 16, 14));
            pathCard.Margin = new Thickness(0, 12, 0, 0);
            var pathStack = new StackPanel();
            pathStack.Children.Add(new TextBlock
            {
                Text = Loc.Get("set_paths_title"),
                FontSize = 15,
                FontWeight = FontWeights.SemiBold,
                Foreground = TextPrimary,
                Margin = new Thickness(0, 0, 0, 10)
            });

            _settingsBasePathText = new TextBlock
            {
                FontFamily = new FontFamily("Consolas"),
                FontSize = 12,
                Foreground = TextSecondary,
                TextWrapping = TextWrapping.Wrap
            };
            AutomationProperties.SetAutomationId(_settingsBasePathText, "SettingsBasePathText");
            _settingsOutputPathText = new TextBlock
            {
                FontFamily = new FontFamily("Consolas"),
                FontSize = 12,
                Foreground = TextSecondary,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 10)
            };
            AutomationProperties.SetAutomationId(_settingsOutputPathText, "SettingsOutputPathText");
            pathStack.Children.Add(_settingsBasePathText);
            pathStack.Children.Add(_settingsOutputPathText);

            var dirBtns = new WrapPanel { Orientation = Orientation.Horizontal };
            var btnLauncher = CreateSecondaryButton(Loc.Get("btn_open_launcher_dir"), "SettingsOpenLauncherDir");
            btnLauncher.Margin = new Thickness(0, 0, 8, 6);
            btnLauncher.Click += delegate { OpenFolderSafe(WorkbenchConfig.GetLauncherDirectory()); };
            var btnMods = CreateSecondaryButton(Loc.Get("btn_open_mods_dir"), "SettingsOpenModsDir");
            btnMods.Margin = new Thickness(0, 0, 8, 6);
            btnMods.Click += delegate { OpenFolderSafe(Path.Combine(WorkbenchConfig.GetLauncherDirectory(), "Mods")); };
            var btnLogs = CreateSecondaryButton(Loc.Get("btn_open_logs"), "SettingsOpenLogsDir");
            btnLogs.Margin = new Thickness(0, 0, 8, 6);
            btnLogs.Click += OnOpenLogFolderClick;
            var btnOut = CreateSecondaryButton(Loc.Get("banner_open_out"), "SettingsOpenOutputDir");
            btnOut.Margin = new Thickness(0, 0, 8, 6);
            btnOut.Click += OnOpenOutputDirClick;
            var btnReset = CreateSecondaryButton(Loc.Get("btn_reset_out"), "SettingsResetOutputBtn");
            btnReset.Margin = new Thickness(0, 0, 8, 6);
            btnReset.Click += delegate
            {
                _outputDataPath = Path.Combine(WorkbenchConfig.GetLauncherDirectory(), "output", "data.win");
                PersistConfig();
                UpdateAllVisualState();
                RefreshSettingsView();
                _settingsStatusText.Text = Loc.Get("set_reset_done");
            };
            dirBtns.Children.Add(btnLauncher);
            dirBtns.Children.Add(btnMods);
            dirBtns.Children.Add(btnLogs);
            dirBtns.Children.Add(btnOut);
            dirBtns.Children.Add(btnReset);
            pathStack.Children.Add(dirBtns);
            pathCard.Child = pathStack;
            stack.Children.Add(pathCard);

            // Card 3: Engine & Diagnostics
            var infoCard = CreateCard(new Thickness(16, 14, 16, 14));
            infoCard.Margin = new Thickness(0, 12, 0, 0);
            var infoStack = new StackPanel();
            infoStack.Children.Add(new TextBlock
            {
                Text = Loc.Get("set_engine_title"),
                FontSize = 15,
                FontWeight = FontWeights.SemiBold,
                Foreground = TextPrimary,
                Margin = new Thickness(0, 0, 0, 8)
            });
            infoStack.Children.Add(new TextBlock
            {
                Text = Loc.Fmt("set_engine_line",
                    DisplayVersion, _bridge.UtmtVersion,
                    Environment.Version.ToString()),
                FontSize = 12,
                Foreground = TextPrimary
            });
            infoStack.Children.Add(new TextBlock
            {
                Text = Loc.Get("set_cfg_prefix") + WorkbenchConfig.GetConfigPath(),
                FontFamily = new FontFamily("Consolas"),
                FontSize = 11.5,
                Foreground = TextMuted,
                Margin = new Thickness(0, 6, 0, 0)
            });

            var cacheDivider = new Border
            {
                Height = 1,
                Background = BorderSubtle,
                Margin = new Thickness(0, 12, 0, 10)
            };
            infoStack.Children.Add(cacheDivider);

            _forceColdCheckBox = new CheckBox
            {
                Content = Loc.Get("chk_force_cold"),
                IsChecked = _config.ForceColdRebuild,
                IsEnabled = !_isBusy,
                Foreground = TextPrimary,
                FontSize = 12.5,
                FontWeight = FontWeights.Medium,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            AutomationProperties.SetAutomationId(_forceColdCheckBox, "ForceColdRebuildCheckBox");
            _forceColdCheckBox.Checked += delegate { _config.ForceColdRebuild = true; PersistConfig(); };
            _forceColdCheckBox.Unchecked += delegate { _config.ForceColdRebuild = false; PersistConfig(); };
            infoStack.Children.Add(_forceColdCheckBox);

            infoStack.Children.Add(new TextBlock
            {
                Text = Loc.Get("chk_force_cold_desc"),
                FontSize = 11.5,
                Foreground = TextSecondary,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(20, 5, 0, 0)
            });

            _settingsStatusText = new TextBlock
            {
                FontSize = 11.5,
                Foreground = StatusGreenFg,
                Margin = new Thickness(0, 8, 0, 0)
            };
            AutomationProperties.SetAutomationId(_settingsStatusText, "SettingsStatusText");
            infoStack.Children.Add(_settingsStatusText);
            infoCard.Child = infoStack;
            stack.Children.Add(infoCard);

            scroll.Content = stack;
            return scroll;
        }

        private void ApplyLanguageLive(int activeTabIndex)
        {
            _owner.Title = $"{Loc.Get("win_title")} {DisplayVersion}";
            _lastRenderedSummaryText = "";
            _summaryParagraph = null;
            BuildRootLayout();
            foreach (var vm in _allMods)
            {
                vm.RefreshLocalizedProperties();
            }
            RefreshGameEnvironment();
            UpdateAllVisualState();
            RefreshLogView(true);
            SwitchView(activeTabIndex);
        }

        private void RefreshSettingsView()
        {
            _suppressLanguageEvents = true;
            try
            {
                _settingsLangCombo.SelectedIndex = (int)Loc.Current;
            }
            finally
            {
                _suppressLanguageEvents = false;
            }
            _settingsBasePathText.Text = Loc.Get("set_base_prefix") + (string.IsNullOrWhiteSpace(_baseDataPath) ? Loc.Get("badge_unselected") : _baseDataPath);
            _settingsOutputPathText.Text = Loc.Get("set_out_prefix") + (string.IsNullOrWhiteSpace(_outputDataPath) ? Loc.Get("out_unset") : _outputDataPath);
        }

        private static void OpenFolderSafe(string dir)
        {
            try
            {
                if (string.IsNullOrEmpty(dir)) return;
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
            }
            catch
            {
                // Ignore explorer launch errors.
            }
        }

        private void OnChooseBaseClick(object sender, RoutedEventArgs e)
        {
            if (_isBusy) return;
            var dlg = new OpenFileDialog
            {
                Title = "选择未打补丁的游戏底包文件（如 vanilla.win 或原版 data.win）",
                DefaultExt = "win",
                Filter = "GameMaker 数据文件 (*.win;*.unx;*.ios;*.droid)|*.win;*.unx;*.ios;*.droid|所有文件 (*.*)|*.*"
            };
            if (!string.IsNullOrWhiteSpace(_baseDataPath))
            {
                var dir = Path.GetDirectoryName(_baseDataPath);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) dlg.InitialDirectory = dir;
            }
            if (dlg.ShowDialog(_owner) == true)
            {
                _baseDataPath = dlg.FileName;
                _baseLoaded = false;
                _baseLoadHasChecksumWarning = false;
                _dataDirty = false;
                PersistConfig();
                UpdateAllVisualState();
            }
        }

        private async void OnReloadBaseClick(object sender, RoutedEventArgs e)
        {
            if (_isBusy || string.IsNullOrWhiteSpace(_baseDataPath) || !File.Exists(_baseDataPath)) return;

            long runGen = Interlocked.Increment(ref _currentRunGeneration);
            _isBusy = true;
            _activeRunWatch = Stopwatch.StartNew();
            _resultBanner.Visibility = Visibility.Collapsed;
            ResetSteps(PipelineStage.LoadingBase, false);
            _stageValueText.Text = Loc.Get("stage_loading_base");
            _currentModValueText.Text = "—";
            _completedCountText.Text = "0 / " + _orderedSelectedMods.Count;
            _activityBar.IsIndeterminate = true;
            _detailStatusText.Text = Path.GetFileName(_baseDataPath) + "...";
            UpdateAllVisualState();

            try
            {
                bool forceCold = _config.ForceColdRebuild;
                bool hadWarnings = await _pipeline.LoadBaseAsync(_baseDataPath, msg =>
                {
                    _owner.Dispatcher.BeginInvoke(new Action(delegate
                    {
                        if (_isBusy && Volatile.Read(ref _currentRunGeneration) == runGen)
                        {
                            _detailStatusText.Text = msg;
                        }
                    }));
                }, forceCold);

                _baseLoaded = _bridge.IsDataLoaded();
                _baseLoadHasChecksumWarning = hadWarnings;
                _dataDirty = false;
                _stageValueText.Text = Loc.Get("stage_base_ready");
                _detailStatusText.Text = Loc.Get("detail_base_ready");
                SetStepState(0, 2);
            }
            catch (Exception ex)
            {
                _baseLoaded = false;
                _bridge.LogError(ex, "读取底包失败: " + _baseDataPath);
                ShowFailureBanner(new PipelineFailureInfo
                {
                    StageName = Loc.Get("stage_loading_base"),
                    ModName = null,
                    PatchWasCompleted = false,
                    ErrorSummary = ex.Message,
                    ExceptionDetail = ex.ToString(),
                    LogFilePath = _logStore.LogFilePath
                });
                SetStepState(0, 3);
                _stageValueText.Text = Loc.Get("stage_base_failed");
                _detailStatusText.Text = ex.Message;
            }
            finally
            {
                if (_activeRunWatch != null) _activeRunWatch.Stop();
                _activityBar.IsIndeterminate = false;
                _isBusy = false;
                UpdateAllVisualState();
                RefreshLogView(true);
            }
        }

        private void OnChooseOutputClick(object sender, RoutedEventArgs e)
        {
            if (_isBusy) return;
            var dlg = new SaveFileDialog
            {
                Title = "选择输出位置",
                DefaultExt = "win",
                Filter = "GameMaker 数据文件 (*.win)|*.win|所有文件 (*.*)|*.*",
                FileName = string.IsNullOrWhiteSpace(_outputDataPath) ? "data.win" : Path.GetFileName(_outputDataPath)
            };
            if (!string.IsNullOrWhiteSpace(_outputDataPath))
            {
                var dir = Path.GetDirectoryName(_outputDataPath);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) dlg.InitialDirectory = dir;
            }
            if (dlg.ShowDialog(_owner) == true)
            {
                _outputDataPath = dlg.FileName;
                _hasUnsavedModChanges = true;
                PersistConfig();
                RefreshGameEnvironment();
                UpdateAllVisualState();
            }
        }

        private void OnOpenOutputDirClick(object sender, RoutedEventArgs e)
        {
            try
            {
                var dir = string.IsNullOrWhiteSpace(_outputDataPath)
                    ? WorkbenchConfig.GetLauncherDirectory()
                    : Path.GetDirectoryName(_outputDataPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                    Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
                }
            }
            catch
            {
                // Ignore explorer launch failures.
            }
        }

        private void OnSelectAllClick(object sender, RoutedEventArgs e)
        {
            if (_isBusy) return;
            _suppressSelectionEvents = true;
            try
            {
                foreach (var vm in _filteredMods)
                {
                    if (!vm.IsSelected)
                    {
                        vm.IsSelected = true;
                        if (!_orderedSelectedMods.Contains(vm)) _orderedSelectedMods.Add(vm);
                    }
                }
                if (_config.SmartSort) SortQueue();
                RenumberQueue();
                _hasUnsavedModChanges = true;
                PersistConfig();
            }
            finally
            {
                _suppressSelectionEvents = false;
            }
            UpdateAllVisualState();
        }

        private void OnClearAllClick(object sender, RoutedEventArgs e)
        {
            if (_isBusy) return;
            _suppressSelectionEvents = true;
            try
            {
                foreach (var vm in _allMods)
                {
                    vm.IsSelected = false;
                    vm.RunState = ModRunState.Idle;
                    vm.ElapsedMs = 0;
                }
                _orderedSelectedMods.Clear();
                RenumberQueue();
                _hasUnsavedModChanges = true;
                PersistConfig();
            }
            finally
            {
                _suppressSelectionEvents = false;
            }
            UpdateAllVisualState();
        }

        private void OnRefreshModsClick(object sender, RoutedEventArgs e)
        {
            if (_isBusy) return;
            try
            {
                _bridge.ReloadModFilesOnUiThread();
                PopulateModsFromBridge(false);
                UpdateAllVisualState();
                RefreshLogView(true);
            }
            catch (Exception ex)
            {
                _bridge.LogError(ex, "刷新模组列表失败");
                MessageBox.Show(_owner, "刷新模组列表失败：\n" + ex.Message, "刷新失败", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void OnMoveUpClick(object sender, RoutedEventArgs e)
        {
            if (_isBusy) return;
            int idx = _queueList.SelectedIndex;
            if (idx <= 0 || idx >= _orderedSelectedMods.Count) return;
            _smartSort.IsChecked = false;
            var item = _orderedSelectedMods[idx];
            _orderedSelectedMods.RemoveAt(idx);
            _orderedSelectedMods.Insert(idx - 1, item);
            _queueList.SelectedIndex = idx - 1;
            RenumberQueue();
            _hasUnsavedModChanges = true;
            PersistConfig();
            UpdateQueueButtonsState();
        }

        private void OnMoveDownClick(object sender, RoutedEventArgs e)
        {
            if (_isBusy) return;
            int idx = _queueList.SelectedIndex;
            if (idx < 0 || idx >= _orderedSelectedMods.Count - 1) return;
            _smartSort.IsChecked = false;
            var item = _orderedSelectedMods[idx];
            _orderedSelectedMods.RemoveAt(idx);
            _orderedSelectedMods.Insert(idx + 1, item);
            _queueList.SelectedIndex = idx + 1;
            RenumberQueue();
            _hasUnsavedModChanges = true;
            PersistConfig();
            UpdateQueueButtonsState();
        }

        private void OnRemoveFromQueueClick(object sender, RoutedEventArgs e)
        {
            if (_isBusy) return;
            var item = _queueList.SelectedItem as ModEntryViewModel;
            if (item == null) return;
            item.IsSelected = false;
        }

        private void OnCancelRunClick(object sender, RoutedEventArgs e)
        {
            if (!_isBusy || _activeCts == null || _activeCts.IsCancellationRequested) return;
            _activeCts.Cancel();
            _cancelRunBtn.IsEnabled = false;
            _cancelRunBtn.Content = Loc.Get("btn_cancelling");
            _detailStatusText.Text = Loc.Get("detail_cancelling");
        }

        private string ChooseConflictMod(ScriptChanges first, PipelineFailureInfo firstError,
            PipelineFailureInfo secondError)
        {
            var dialog = new Window
            {
                Owner = _owner,
                Title = Loc.Get("pair_title"),
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ShowInTaskbar = false,
                Width = Math.Min(560, SystemParameters.WorkArea.Width),
                MaxHeight = SystemParameters.WorkArea.Height * 0.9,
                SizeToContent = SizeToContent.Height,
                ResizeMode = ResizeMode.NoResize,
                Background = BgCard,
                Foreground = TextPrimary
            };
            AutomationProperties.SetAutomationId(dialog, "PairConflictDialog");
            var panel = new StackPanel { Margin = new Thickness(20) };
            dialog.Content = new ScrollViewer
            {
                Content = panel,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            panel.Children.Add(new TextBlock
            {
                Text = Loc.Fmt("pair_body", first.PreviousMod, first.FailedMod),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 14,
                Margin = new Thickness(0, 0, 0, 12)
            });

            string disabled = null;
            void AddChoice(string name, string id)
            {
                var label = Loc.Fmt("pair_disable", name);
                var button = CreateSecondaryButton(label, id);
                button.Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap };
                button.Margin = new Thickness(0, 0, 0, 8);
                button.Click += delegate
                {
                    disabled = name;
                    dialog.DialogResult = true;
                };
                panel.Children.Add(button);
            }
            AddChoice(first.PreviousMod, "DisableFirstMod");
            AddChoice(first.FailedMod, "DisableSecondMod");

            var details = new TextBox
            {
                Text = $"{first.PreviousMod} → {first.FailedMod}\n{firstError.ExceptionDetail}\n\n" +
                       $"{first.FailedMod} → {first.PreviousMod}\n{secondError.ExceptionDetail}",
                IsReadOnly = true,
                TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Height = 190,
                Padding = new Thickness(8),
                Background = BgCanvas,
                Foreground = TextPrimary,
                BorderBrush = BorderSubtle
            };
            AutomationProperties.SetAutomationId(details, "PairErrorText");
            var expander = new Expander
            {
                Header = Loc.Get("pair_details"), Content = details, Foreground = TextPrimary,
                Margin = new Thickness(0, 4, 0, 12)
            };
            AutomationProperties.SetAutomationId(expander, "PairDetails");
            panel.Children.Add(expander);
            var cancel = CreateSecondaryButton(Loc.Get("pair_cancel"), "CancelPairPatch");
            cancel.IsCancel = true;
            cancel.HorizontalAlignment = HorizontalAlignment.Right;
            panel.Children.Add(cancel);
            dialog.Loaded += delegate { cancel.Focus(); };
            return dialog.ShowDialog() == true ? disabled : null;
        }

        private void SyncQueue()
        {
            var orderedAll = _orderedSelectedMods.Concat(_allMods.Where(m => !m.IsSelected))
                .Select(m => m.RawModFile).OfType<ModShardLauncher.ModFile>().ToList();
            _bridge.SyncEnabledModsAndSaveSettingsOnUiThread(orderedAll, _orderedSelectedMods.Select(m => m.Name).ToList());
            PersistConfig();
        }

        private async void OnApplyAndSaveClick(object sender, RoutedEventArgs e)
        {
            if (_isBusy) return;

            string validationError = ValidateReadyToRun();
            if (!string.IsNullOrEmpty(validationError))
            {
                UpdateAllVisualState();
                return;
            }

            // If base and output are both data.win and vanilla.win does not exist yet,
            // verify the file is NOT already patched (positive sentinel scan) and atomically back it up in the background.
            string autoBackupPath;
            if (NeedsAutoVanillaBackup(out autoBackupPath))
            {
                _isBusy = true;
                _resultBanner.Visibility = Visibility.Collapsed;
                _activityBar.IsIndeterminate = true;
                _stageValueText.Text = Loc.Get("stage_backup_vanilla");
                _detailStatusText.Text = Path.GetFileName(autoBackupPath);
                UpdateAllVisualState();
                try
                {
                    string srcBase = _baseDataPath;
                    await System.Threading.Tasks.Task.Run(() =>
                    {
                        if (PostPatchValidator.ScanFileForMslSentinels(srcBase, out var sentinels))
                        {
                            throw new InvalidOperationException(Loc.Fmt("err_vanilla_already_patched", string.Join(", ", sentinels)));
                        }
                        string tmpBackup = autoBackupPath + $".{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
                        try
                        {
                            File.Copy(srcBase, tmpBackup, overwrite: true);
                            long srcLen = new FileInfo(srcBase).Length;
                            long dstLen = new FileInfo(tmpBackup).Length;
                            if (dstLen != srcLen)
                            {
                                throw new IOException("Backup file size mismatch: " + autoBackupPath);
                            }
                            File.Move(tmpBackup, autoBackupPath, overwrite: false);
                        }
                        catch
                        {
                            SafeFileIO.SafeDelete(tmpBackup);
                            throw;
                        }
                    });

                    _bridge.LogInfo("已自动备份原版底包: " + autoBackupPath);
                    bool alreadyLoadedSameVanilla = _baseLoaded && !_dataDirty && _bridge.IsDataLoaded() &&
                        string.Equals(_bridge.LoadedDataPath, _baseDataPath, StringComparison.OrdinalIgnoreCase);
                    _baseDataPath = autoBackupPath;
                    if (alreadyLoadedSameVanilla)
                    {
                        _bridge.LoadedDataPath = autoBackupPath;
                    }
                    else
                    {
                        _baseLoaded = false;
                        _dataDirty = false;
                    }
                    PersistConfig();
                }
                catch (Exception ex)
                {
                    _bridge.LogError(ex, "自动备份原版底包失败: " + autoBackupPath);
                    ShowFailureBanner(new PipelineFailureInfo
                    {
                        StageName = Loc.Get("stage_backup_vanilla"),
                        ModName = null,
                        PatchWasCompleted = false,
                        ErrorSummary = ex.Message,
                        ExceptionDetail = ex.ToString(),
                        LogFilePath = _logStore.LogFilePath
                    });
                    _activityBar.IsIndeterminate = false;
                    _isBusy = false;
                    UpdateAllVisualState();
                    RefreshLogView(true);
                    return;
                }
                finally
                {
                    _activityBar.IsIndeterminate = false;
                    _isBusy = false;
                    UpdateAllVisualState();
                }
            }

            // Pre-validate all selected .sml files exist on the UI thread BEFORE starting background work.
            var missing = _orderedSelectedMods.Where(m => !File.Exists(m.SmlPath)).ToList();
            if (missing.Count > 0)
            {
                foreach (var m in missing) m.FileExists = false;
                ShowFailureBanner(new PipelineFailureInfo
                {
                    StageName = Loc.Get("stage_starting"),
                    ModName = missing[0].Name,
                    PatchWasCompleted = false,
                    ErrorSummary = "Mod file missing: " + missing[0].SmlPath,
                    ExceptionDetail = "",
                    LogFilePath = _logStore.LogFilePath
                });
                return;
            }

            // Sync ordered mod list & Settings.json cleanly on the UI thread (zero WPF mutation from worker thread).
            if (_config.SmartSort) SortQueue();
            SyncQueue();
            var enabledSet = new HashSet<ModEntryViewModel>(_orderedSelectedMods);

            // Snapshot immutable work list on the UI thread.
            var workItems = _orderedSelectedMods.Select(m => new ModWorkItem
            {
                RawModFile = m.RawModFile as ModShardLauncher.ModFile,
                Name = m.Name,
                BuildMslVersion = m.BuildMslVersion,
                SmlPath = m.SmlPath
            }).ToList();

            var runModsSnapshot = _orderedSelectedMods.ToList();
            foreach (var m in _allMods)
            {
                m.RunState = enabledSet.Contains(m) ? ModRunState.Pending : ModRunState.Idle;
                m.ElapsedMs = 0;
            }

            long runGen = Interlocked.Increment(ref _currentRunGeneration);
            _isBusy = true;
            _lastCompletedMods = 0;
            _activeCts = new CancellationTokenSource();
            _cancelRunBtn.Content = Loc.Get("btn_cancel");
            _cancelRunBtn.IsEnabled = true;
            _cancelRunBtn.Visibility = Visibility.Visible;
            _resultBanner.Visibility = Visibility.Collapsed;
            _activeRunWatch = Stopwatch.StartNew();
            _activityBar.IsIndeterminate = true;
            _activityBar.Value = 0;
            _stageValueText.Text = Loc.Get("stage_starting");
            _currentModValueText.Text = "—";
            _completedCountText.Text = string.Format("0 / {0}", workItems.Count);
            _elapsedValueText.Text = "00:00";
            _detailStatusText.Text = Loc.Get("detail_starting");
            ResetSteps(PipelineStage.LoadingBase, false);
            UpdateAllVisualState();

            try
            {
                bool forceCold = _config.ForceColdRebuild;
                bool needReloadBase = forceCold || _dataDirty || !_baseLoaded || !_bridge.IsDataLoaded() ||
                    !string.Equals(_bridge.LoadedDataPath, _baseDataPath, StringComparison.OrdinalIgnoreCase);

                var request = new PipelineRequest
                {
                    RunGeneration = runGen,
                    BaseDataPath = _baseDataPath,
                    OutputDataPath = _outputDataPath,
                    MslVersion = _bridge.MslVersion,
                    NeedReloadBase = needReloadBase,
                    ForceColdRebuild = forceCold,
                    EnableL2FastIO = true,
                    EnableL3PrefixCache = !forceCold,
                    OrderedMods = workItems,
                    ResolveCurrentLogPath = delegate { return _logStore.LogFilePath; },
                    CancellationToken = _activeCts.Token
                };

                // Mark data dirty as soon as patching begins so any subsequent run acquires a fresh base.
                _dataDirty = true;

                void OnProgress(PatchProgressSnapshot snap)
                {
                    _owner.Dispatcher.BeginInvoke(new Action(delegate
                    {
                        ApplyProgressSnapshot(snap, runModsSnapshot);
                    }));
                }

                async System.Threading.Tasks.Task<PipelineRunResult> RebuildAsync(long elapsed)
                {
                    request.RunGeneration = Interlocked.Increment(ref _currentRunGeneration);
                    request.NeedReloadBase = true;
                    request.ForceColdRebuild = true;
                    request.EnableL3PrefixCache = false;
                    foreach (var vm in runModsSnapshot)
                    {
                        vm.RunState = ModRunState.Pending;
                        vm.ElapsedMs = 0;
                    }
                    _lastCompletedMods = 0;
                    var next = await _pipeline.RunPatchAndSaveAsync(request, OnProgress);
                    next.TotalElapsedMs += elapsed;
                    return next;
                }

                PipelineRunResult result = await _pipeline.RunPatchAndSaveAsync(request, OnProgress);
                var changes = request.Changes;
                if (_config.SmartSort && result.Failure != null && changes.PreviousMod != null &&
                    !_activeCts.IsCancellationRequested)
                {
                    int from = runModsSnapshot.FindIndex(m => m.Name == changes.FailedMod);
                    int to = runModsSnapshot.FindIndex(m => m.Name == changes.PreviousMod);
                    if (to >= 0 && from > to)
                    {
                        var firstError = result.Failure;
                        _bridge.LogWarning(Loc.Fmt("retry_order", changes.FailedMod, changes.PreviousMod));
                        var failed = runModsSnapshot[from];
                        runModsSnapshot.RemoveAt(from);
                        runModsSnapshot.Insert(to, failed);
                        var item = workItems[from];
                        workItems.RemoveAt(from);
                        workItems.Insert(to, item);
                        result = await RebuildAsync(result.TotalElapsedMs);
                        if (result.Succeeded)
                        {
                            SetQueueOrder(runModsSnapshot);
                            SyncQueue();
                        }
                        else if (result.Failure != null && !result.PatchCompleted)
                        {
                            var reverse = request.Changes;
                            string disabled = null;
                            if (reverse.FailedMod == changes.PreviousMod && reverse.PreviousMod == changes.FailedMod &&
                                !_activeCts.IsCancellationRequested && _owner.IsVisible)
                            {
                                disabled = ChooseConflictMod(changes, firstError, result.Failure);
                            }
                            if (disabled == null)
                            {
                                string note = Loc.Fmt("retry_failed", firstError.ErrorSummary);
                                result.Failure.ErrorSummary += Environment.NewLine + note;
                                result.Failure.ExceptionDetail += Environment.NewLine + note;
                                _bridge.LogWarning(note);
                            }
                            else
                            {
                                // Drop only the selected mod, retaining the original order of all others.
                                var byMod = runModsSnapshot.Zip(workItems).ToDictionary(pair => pair.First, pair => pair.Second);
                                _orderedSelectedMods.First(m => m.Name == disabled).IsSelected = false;
                                SyncQueue();
                                runModsSnapshot = _orderedSelectedMods.ToList();
                                workItems = runModsSnapshot.Select(m => byMod[m]).ToList();
                                request.OrderedMods = workItems;
                                _bridge.LogWarning(Loc.Fmt("pair_disabled", disabled));
                                result = await RebuildAsync(result.TotalElapsedMs);
                            }
                        }
                    }
                }
                else if (result.Failure != null && changes.PreviousMod != null)
                {
                    result.Failure.ErrorSummary += Environment.NewLine +
                        Loc.Fmt("conflict_script", changes.FailedMod, changes.PreviousMod, changes.Script);
                }

                // Bump generation immediately so any in-flight Dispatcher.BeginInvoke snapshots are ignored!
                Interlocked.Increment(ref _currentRunGeneration);

                if (_activeRunWatch != null) _activeRunWatch.Stop();
                _baseLoaded = _bridge.IsDataLoaded();
                _elapsedValueText.Text = FormatElapsed(TimeSpan.FromMilliseconds(result.TotalElapsedMs));

                try
                {
                    _bridge.LogModListOnUiThread();
                }
                catch
                {
                }

                if (result.Succeeded)
                {
                    _config.LastSuccessfulOrder = runModsSnapshot.Select(m => m.Name).ToList();
                    _config.SuccessfulBase = _baseDataPath;
                    PersistConfig();
                    _activityBar.Value = 100;
                    _lastCompletedMods = result.AppliedModCount;
                    _stageValueText.Text = Loc.Get("stage_saved");
                    _currentModValueText.Text = "—";
                    _completedCountText.Text = string.Format("{0} / {1}", result.AppliedModCount, workItems.Count);
                    _detailStatusText.Text = Loc.Fmt("detail_done_summary",
                        result.PatchElapsedMs / 1000.0,
                        result.WriteElapsedMs / 1000.0,
                        FormatElapsed(TimeSpan.FromMilliseconds(result.TotalElapsedMs)));
                    for (int i = 0; i < 5; i++) SetStepState(i, 2);
                    _hasUnsavedModChanges = false;
                    ShowSuccessBanner(result);
                    if (_launchAfterSave)
                    {
                        _launchAfterSave = false;
                        LaunchStoneshardGame();
                    }
                }
                else if (result.Cancelled)
                {
                    _launchAfterSave = false;
                    _activityBar.Value = 0;
                    _lastCompletedMods = result.AppliedModCount;
                    _stageValueText.Text = Loc.Get("stage_cancelled");
                    _currentModValueText.Text = "—";
                    _completedCountText.Text = string.Format("{0} / {1}", result.AppliedModCount, workItems.Count);
                    foreach (var vm in runModsSnapshot)
                    {
                        if (vm.RunState == ModRunState.Pending || vm.RunState == ModRunState.Running)
                        {
                            vm.RunState = ModRunState.Idle;
                        }
                    }
                    ResetSteps(PipelineStage.Idle, false);
                    ShowCancelledBanner(result, workItems.Count);
                }
                else
                {
                    _launchAfterSave = false;
                    _activityBar.Value = 0;
                    if (result.Failure != null)
                    {
                        if (!string.IsNullOrEmpty(result.Failure.ModName))
                        {
                            var failedVm = runModsSnapshot.FirstOrDefault(m => m.Name == result.Failure.ModName);
                            if (failedVm != null) failedVm.RunState = ModRunState.Failed;
                        }
                        ShowFailureBanner(result.Failure);
                    }
                }
            }
            catch (Exception ex)
            {
                _launchAfterSave = false;
                _bridge.LogError(ex, "Unexpected UI pipeline error");
                ShowFailureBanner(new PipelineFailureInfo
                {
                    StageName = Loc.Get("stage_failed_patch"),
                    ModName = null,
                    PatchWasCompleted = false,
                    ErrorSummary = ex.Message,
                    ExceptionDetail = ex.ToString(),
                    LogFilePath = _logStore.LogFilePath
                });
            }
            finally
            {
                if (_activeRunWatch != null) _activeRunWatch.Stop();
                if (_activeCts != null)
                {
                    _activeCts.Dispose();
                    _activeCts = null;
                }
                _cancelRunBtn.Visibility = Visibility.Collapsed;
                _activityBar.IsIndeterminate = false;
                _isBusy = false;
                UpdateAllVisualState();
                RefreshLogView(true);
            }
        }

        private void ApplyProgressSnapshot(PatchProgressSnapshot snap, List<ModEntryViewModel> runMods)
        {
            if (snap == null || !_isBusy || snap.RunGeneration != Volatile.Read(ref _currentRunGeneration)) return;
            _stageValueText.Text = snap.StageTitle ?? "";
            _currentModValueText.Text = string.IsNullOrEmpty(snap.CurrentModName) ? "—" : snap.CurrentModName;
            _completedCountText.Text = string.Format("{0} / {1}", snap.CompletedMods, snap.TotalMods);
            if (!string.IsNullOrEmpty(snap.DetailMessage))
            {
                _detailStatusText.Text = snap.DetailMessage;
            }

            if (snap.Stage == PipelineStage.PatchingMods && snap.CurrentModIndex >= 0 && snap.CurrentModIndex < runMods.Count)
            {
                for (int i = 0; i < runMods.Count; i++)
                {
                    if (i < snap.CompletedMods)
                    {
                        runMods[i].RunState = ModRunState.Succeeded;
                    }
                    else if (i == snap.CurrentModIndex)
                    {
                        runMods[i].RunState = ModRunState.Running;
                    }
                }
                if (snap.CompletedMods > snap.CurrentModIndex && snap.LastModElapsedMs > 0)
                {
                    runMods[snap.CurrentModIndex].ElapsedMs = snap.LastModElapsedMs;
                    runMods[snap.CurrentModIndex].RunState = ModRunState.Succeeded;
                }
            }

            ResetSteps(snap.Stage, snap.PatchCompleted);
        }

        private void ResetSteps(PipelineStage stage, bool patchCompleted)
        {
            // States: 0 = pending, 1 = active, 2 = done, 3 = failed
            int[] states = { 0, 0, 0, 0, 0 };
            switch (stage)
            {
                case PipelineStage.LoadingBase:
                    states[0] = 1;
                    break;
                case PipelineStage.PreparingPatch:
                    states[0] = 2; states[1] = 1;
                    break;
                case PipelineStage.PatchingMods:
                    states[0] = 2; states[1] = 2; states[2] = 1;
                    break;
                case PipelineStage.FinalizingPatch:
                    states[0] = 2; states[1] = 2; states[2] = 2; states[3] = 1;
                    break;
                case PipelineStage.PatchCompleted:
                    states[0] = 2; states[1] = 2; states[2] = 2; states[3] = 2;
                    break;
                case PipelineStage.WritingFile:
                    states[0] = 2; states[1] = 2; states[2] = 2; states[3] = 2; states[4] = 1;
                    break;
                case PipelineStage.WriteSucceeded:
                    states[0] = 2; states[1] = 2; states[2] = 2; states[3] = 2; states[4] = 2;
                    break;
                case PipelineStage.Failed:
                    if (patchCompleted)
                    {
                        states[0] = 2; states[1] = 2; states[2] = 2; states[3] = 2; states[4] = 3;
                    }
                    else
                    {
                        states[0] = 2; states[1] = 2; states[2] = 3;
                    }
                    break;
            }
            for (int i = 0; i < states.Length; i++) SetStepState(i, states[i]);
        }

        private void SetStepState(int index, int state)
        {
            if (_stepBorders == null || index < 0 || index >= _stepBorders.Length) return;
            var b = _stepBorders[index];
            var t = _stepTexts[index];
            switch (state)
            {
                case 1: // Active
                    b.Background = StatusBlueBg;
                    b.BorderBrush = StatusBlueFg;
                    t.Foreground = StatusBlueFg;
                    break;
                case 2: // Done
                    b.Background = StatusGreenBg;
                    b.BorderBrush = StatusGreenFg;
                    t.Foreground = StatusGreenFg;
                    break;
                case 3: // Failed
                    b.Background = StatusRedBg;
                    b.BorderBrush = StatusRedFg;
                    t.Foreground = StatusRedFg;
                    break;
                default: // Pending
                    b.Background = StatusNeutralBg;
                    b.BorderBrush = BorderSubtle;
                    t.Foreground = TextMuted;
                    break;
            }
        }

        private void ShowCancelledBanner(PipelineRunResult result, int totalMods)
        {
            _resultBanner.Background = StatusAmberBg;
            _resultBanner.BorderBrush = StatusAmberFg;
            _resultTitleText.Foreground = StatusAmberFg;
            _resultTitleText.Text = Loc.Get("banner_cancel_title");
            _resultBodyText.Text = Loc.Fmt("banner_cancel_body",
                string.IsNullOrEmpty(result.CancelledAtStage) ? "—" : result.CancelledAtStage,
                result.AppliedModCount,
                totalMods,
                FormatElapsed(TimeSpan.FromMilliseconds(result.TotalElapsedMs)));

            _resultActionsPanel.Children.Clear();
            _resultBanner.Visibility = Visibility.Visible;
        }

        private void ShowSuccessBanner(PipelineRunResult result)
        {
            _resultBanner.Background = StatusGreenBg;
            _resultBanner.BorderBrush = StatusGreenFg;
            _resultTitleText.Foreground = StatusGreenFg;
            _resultTitleText.Text = Loc.Get("banner_ok_title");
            _resultBodyText.Text = Loc.Fmt("banner_ok_body",
                result.AppliedModCount,
                result.PatchElapsedMs / 1000.0,
                result.WriteElapsedMs / 1000.0,
                result.OutputPath,
                result.OutputFileSize / (1024.0 * 1024.0),
                result.TotalElapsedMs / 1000.0);

            _resultActionsPanel.Children.Clear();
            var openBtn = CreateSecondaryButton(Loc.Get("banner_open_out"), "BannerOpenOutputDirButton");
            openBtn.Click += OnOpenOutputDirClick;
            _resultActionsPanel.Children.Add(openBtn);

            _resultBanner.Visibility = Visibility.Visible;
        }

        private void ShowFailureBanner(PipelineFailureInfo failure)
        {
            _resultBanner.Background = StatusRedBg;
            _resultBanner.BorderBrush = StatusRedFg;
            _resultTitleText.Foreground = StatusRedFg;
            _resultTitleText.Text = failure.PatchWasCompleted
                ? Loc.Get("banner_fail_write")
                : Loc.Get("banner_fail_patch");

            var modLine = string.IsNullOrEmpty(failure.ModName) ? Loc.Get("no_specific_mod") : failure.ModName;
            _resultBodyText.Text = Loc.Fmt("banner_fail_body",
                failure.StageName,
                modLine,
                failure.ErrorSummary,
                failure.LogFilePath);

            _resultActionsPanel.Children.Clear();
            var viewFullBtn = CreateSecondaryButton(Loc.Get("btn_view_full_log"), "BannerFullLogButton");
            viewFullBtn.Click += delegate
            {
                _fullLogRadio.IsChecked = true;
                RefreshLogView(true);
            };
            var copyErrBtn = CreateSecondaryButton(Loc.Get("btn_copy_error"), "BannerCopyErrorButton");
            copyErrBtn.Margin = new Thickness(6, 0, 0, 0);
            copyErrBtn.Click += delegate
            {
                var payload = string.Format("{0}\r\n{1} / {2}\r\n{3}\r\n\r\n{4}",
                    _resultTitleText.Text, failure.StageName, modLine, failure.LogFilePath, failure.ExceptionDetail);
                TryCopyToClipboard(payload);
            };
            var openLogsBtn = CreateSecondaryButton(Loc.Get("btn_open_logs"), "BannerOpenLogsButton");
            openLogsBtn.Margin = new Thickness(6, 0, 0, 0);
            openLogsBtn.Click += OnOpenLogFolderClick;

            _resultActionsPanel.Children.Add(viewFullBtn);
            _resultActionsPanel.Children.Add(copyErrBtn);
            _resultActionsPanel.Children.Add(openLogsBtn);

            _resultBanner.Visibility = Visibility.Visible;
        }

        private int _timerTickCounter;

        private void OnUiTimerTick(object sender, EventArgs e)
        {
            if (_isBusy && _activeRunWatch != null)
            {
                _elapsedValueText.Text = FormatElapsed(_activeRunWatch.Elapsed);
            }
            _timerTickCounter++;
            // Poll log file every ~600ms (every 2nd tick) so timer stays smooth while keeping disk/GC overhead near zero.
            if (_timerTickCounter % 2 == 0)
            {
                RefreshLogView(false);
            }
        }

        private void RefreshLogView(bool forceRender)
        {
            if (Interlocked.CompareExchange(ref _logRefreshRunning, 1, 0) != 0)
            {
                return;
            }
            bool needRaw = _showFullLog;
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    var snap = _logStore.TryRefresh(needRaw, out bool changed, out string status);
                    _owner.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                    {
                        try
                        {
                            if (!string.IsNullOrEmpty(status) && _logFileStatusText != null)
                            {
                                _logFileStatusText.Text = status;
                            }
                            if (snap != null)
                            {
                                _lastLogSnapshot = snap;
                                if (changed || forceRender)
                                {
                                    RenderLogText(forceRender);
                                }
                            }
                        }
                        finally
                        {
                            Interlocked.Exchange(ref _logRefreshRunning, 0);
                        }
                    }));
                }
                catch
                {
                    Interlocked.Exchange(ref _logRefreshRunning, 0);
                }
            });
        }

        private void RenderLogText(bool forceRebuild)
        {
            if (_lastLogSnapshot == null) return;
            if (_showFullLog)
            {
                _logSummaryBox.Visibility = Visibility.Collapsed;
                _logOutputBox.Visibility = Visibility.Visible;
                bool wasAtBottom = forceRebuild || string.IsNullOrEmpty(_logOutputBox.Text) || IsScrolledNearBottom(_logOutputBox);
                string target = _lastLogSnapshot.RawText ?? "";
                if (_logOutputBox.Text.Length != target.Length || !string.Equals(_logOutputBox.Text, target, StringComparison.Ordinal))
                {
                    _logOutputBox.Text = target;
                    if (wasAtBottom) ScrollToBottomDeferred(_logOutputBox);
                }
            }
            else
            {
                _logOutputBox.Visibility = Visibility.Collapsed;
                _logSummaryBox.Visibility = Visibility.Visible;
                bool wasAtBottom = forceRebuild || string.IsNullOrEmpty(_lastRenderedSummaryText) || IsScrolledNearBottom(_logSummaryBox);
                string summary = _lastLogSnapshot.SummaryText ?? "";
                bool needFullRebuild = forceRebuild || _summaryParagraph == null || _lastLogSnapshot.SummaryWasReset || string.IsNullOrEmpty(_lastRenderedSummaryText);
                if (needFullRebuild)
                {
                    _lastRenderedSummaryText = summary;
                    _summaryParagraph = PopulateColoredSummary(_logSummaryBox.Document, summary);
                    if (wasAtBottom) ScrollToBottomDeferred(_logSummaryBox);
                }
                else if (_lastLogSnapshot.NewSummaryLines != null && _lastLogSnapshot.NewSummaryLines.Count > 0)
                {
                    _lastRenderedSummaryText = summary;
                    AppendColoredSummaryLines(_summaryParagraph, _lastLogSnapshot.NewSummaryLines);
                    if (wasAtBottom) ScrollToBottomDeferred(_logSummaryBox);
                }
            }
        }

        private void ScrollToBottomDeferred(TextBoxBase box)
        {
            if (box == null) return;
            box.ScrollToEnd();
            _owner.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(delegate
            {
                box.ScrollToEnd();
            }));
        }

        private static Paragraph PopulateColoredSummary(FlowDocument doc, string summary)
        {
            doc.Blocks.Clear();
            var para = new Paragraph { Margin = new Thickness(0) };
            using (var reader = new StringReader(summary))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    AppendSingleSummaryLine(para, line);
                }
            }
            doc.Blocks.Add(para);
            return para;
        }

        private static void AppendColoredSummaryLines(Paragraph para, List<string> lines)
        {
            if (para == null || lines == null) return;
            for (int i = 0; i < lines.Count; i++)
            {
                AppendSingleSummaryLine(para, lines[i]);
            }
        }

        private static void AppendSingleSummaryLine(Paragraph para, string line)
        {
            if (para.Inlines.Count > 0) para.Inlines.Add(new LineBreak());

            string timePart = null;
            string bodyPart = line;
            if (line.Length >= 10 && line[2] == ':' && line[5] == ':' && line[8] == ' ' && line[9] == ' ')
            {
                timePart = line.Substring(0, 10);
                bodyPart = line.Substring(10);
            }

            if (timePart != null)
            {
                para.Inlines.Add(new Run(timePart) { Foreground = TextMuted });
            }

            Brush lineBrush = PickSummaryLineBrush(bodyPart, timePart == null);
            para.Inlines.Add(new Run(bodyPart) { Foreground = lineBrush });
        }

        private static Brush PickSummaryLineBrush(string body, bool isContinuation)
        {
            if (isContinuation || body.StartsWith("[错误]", StringComparison.Ordinal) ||
                body.StartsWith("Failed patching", StringComparison.Ordinal) ||
                body.StartsWith("补丁失败", StringComparison.Ordinal))
            {
                return StatusRedFg;
            }
            if (body.StartsWith("[警告]", StringComparison.Ordinal) ||
                body.StartsWith("用户已取消", StringComparison.Ordinal))
            {
                return StatusAmberFg;
            }
            if (body.StartsWith("✓ ", StringComparison.Ordinal) ||
                body.StartsWith("文件写出成功", StringComparison.Ordinal) ||
                body.StartsWith("已应用 ", StringComparison.Ordinal) ||
                body.StartsWith("Successfully patch vanilla", StringComparison.Ordinal) ||
                body.StartsWith("Successfully load:", StringComparison.Ordinal) ||
                body.StartsWith("预热反编译引擎完成", StringComparison.Ordinal) ||
                body.StartsWith("[Validator]", StringComparison.Ordinal) ||
                body.StartsWith("[L3]", StringComparison.Ordinal) ||
                body.StartsWith("Patching lasts", StringComparison.Ordinal))
            {
                return StatusGreenFg;
            }
            if (body.StartsWith("▶ ", StringComparison.Ordinal) ||
                body.StartsWith("开始应用 ", StringComparison.Ordinal) ||
                body.StartsWith("Writing patched game data", StringComparison.Ordinal) ||
                body.StartsWith("Launching msl", StringComparison.Ordinal))
            {
                return StatusBlueFg;
            }
            return LogDefaultFg;
        }

        private static bool IsScrolledNearBottom(TextBoxBase box)
        {
            if (box == null) return true;
            if (box.ExtentHeight <= box.ViewportHeight + 16) return true;
            return (box.VerticalOffset + box.ViewportHeight) >= (box.ExtentHeight - 28);
        }

        private void OnCopyLogClick(object sender, RoutedEventArgs e)
        {
            if (_showFullLog && (_lastLogSnapshot == null || _lastLogSnapshot.RawText == null))
            {
                RefreshLogView(true);
            }
            if (_lastLogSnapshot == null) return;
            string text = _showFullLog ? _lastLogSnapshot.RawText : _lastLogSnapshot.SummaryText;
            if (!string.IsNullOrEmpty(text))
            {
                TryCopyToClipboard(text);
                _logFileStatusText.Text = _showFullLog ? Loc.Get("log_copied_full") : Loc.Get("log_copied_summary");
            }
        }

        private void OnOpenLogFolderClick(object sender, RoutedEventArgs e)
        {
            try
            {
                if (!Directory.Exists(_logStore.LogDirectory)) Directory.CreateDirectory(_logStore.LogDirectory);
                Process.Start(new ProcessStartInfo(_logStore.LogDirectory) { UseShellExecute = true });
            }
            catch
            {
                _logFileStatusText.Text = "无法打开日志文件夹。";
            }
        }

        private void TryCopyToClipboard(string text)
        {
            try
            {
                Clipboard.SetText(text);
            }
            catch
            {
                _logFileStatusText.Text = "剪贴板暂时不可用。";
            }
        }

        private string ValidateReadyToRun()
        {
            if (string.IsNullOrWhiteSpace(_baseDataPath) || !File.Exists(_baseDataPath))
            {
                return Loc.Get("val_no_base");
            }
            if (string.IsNullOrWhiteSpace(_outputDataPath))
            {
                return Loc.Get("val_no_out");
            }
            try
            {
                var fullBase = Path.GetFullPath(_baseDataPath);
                var fullOut = Path.GetFullPath(_outputDataPath);
                string autoBackup;
                if (string.Equals(fullBase, fullOut, StringComparison.OrdinalIgnoreCase) && !NeedsAutoVanillaBackup(out autoBackup))
                {
                    return Loc.Get("val_same_path");
                }
            }
            catch
            {
                return Loc.Get("val_bad_path");
            }
            if (_orderedSelectedMods.Count == 0)
            {
                return Loc.Get("val_no_mods");
            }
            return null;
        }

        private void UpdateAllVisualState()
        {
            // Base card state
            if (string.IsNullOrWhiteSpace(_baseDataPath))
            {
                _basePathText.Text = Loc.Get("base_unselected");
                _basePathText.ToolTip = null;
                SetBadge(_baseBadgeBorder, _baseBadgeText, Loc.Get("badge_unselected"), StatusAmberBg, StatusAmberFg);
            }
            else if (!File.Exists(_baseDataPath))
            {
                _basePathText.Text = _baseDataPath;
                _basePathText.ToolTip = _baseDataPath;
                SetBadge(_baseBadgeBorder, _baseBadgeText, Loc.Get("badge_missing"), StatusRedBg, StatusRedFg);
            }
            else
            {
                var info = new FileInfo(_baseDataPath);
                _basePathText.Text = _baseDataPath;
                _basePathText.ToolTip = _baseDataPath;
                bool isDataWinName = string.Equals(info.Name, "data.win", StringComparison.OrdinalIgnoreCase);
                if (_baseLoaded && !_dataDirty)
                {
                    SetBadge(_baseBadgeBorder, _baseBadgeText,
                        _baseLoadHasChecksumWarning ? Loc.Get("badge_loaded_warn") : Loc.Get("badge_loaded"),
                        _baseLoadHasChecksumWarning ? StatusAmberBg : StatusGreenBg,
                        _baseLoadHasChecksumWarning ? StatusAmberFg : StatusGreenFg);
                }
                else
                {
                    SetBadge(_baseBadgeBorder, _baseBadgeText,
                        isDataWinName
                            ? Loc.Fmt("badge_auto_load_datawin", info.Length / (1024.0 * 1024.0))
                            : Loc.Fmt("badge_auto_load", info.Length / (1024.0 * 1024.0)),
                        isDataWinName ? StatusAmberBg : StatusBlueBg,
                        isDataWinName ? StatusAmberFg : StatusBlueFg);
                }
            }

            // Output card state
            if (string.IsNullOrWhiteSpace(_outputDataPath))
            {
                _outputPathText.Text = Loc.Get("out_unset");
                _outputPathText.ToolTip = null;
                SetBadge(_outputBadgeBorder, _outputBadgeText, Loc.Get("badge_unselected"), StatusAmberBg, StatusAmberFg);
            }
            else
            {
                _outputPathText.Text = _outputDataPath;
                _outputPathText.ToolTip = _outputDataPath;
                bool sameAsBase = false;
                try
                {
                    if (!string.IsNullOrWhiteSpace(_baseDataPath))
                    {
                        sameAsBase = string.Equals(Path.GetFullPath(_baseDataPath), Path.GetFullPath(_outputDataPath), StringComparison.OrdinalIgnoreCase);
                    }
                }
                catch { }

                string autoBackup;
                if (NeedsAutoVanillaBackup(out autoBackup))
                {
                    SetBadge(_outputBadgeBorder, _outputBadgeText, Loc.Get("badge_auto_backup"), StatusBlueBg, StatusBlueFg);
                }
                else if (sameAsBase)
                {
                    SetBadge(_outputBadgeBorder, _outputBadgeText, Loc.Get("badge_same_as_base"), StatusRedBg, StatusRedFg);
                }
                else if (File.Exists(_outputDataPath))
                {
                    SetBadge(_outputBadgeBorder, _outputBadgeText, Loc.Get("badge_replace"), StatusAmberBg, StatusAmberFg);
                }
                else
                {
                    SetBadge(_outputBadgeBorder, _outputBadgeText, Loc.Get("badge_new_file"), StatusGreenBg, StatusGreenFg);
                }
            }

            _modCountText.Text = Loc.Fmt("mods_count", _orderedSelectedMods.Count, _allMods.Count);
            _queueCountText.Text = Loc.Fmt("queue_count", _orderedSelectedMods.Count);

            if (!_isBusy)
            {
                int shownDone = Math.Min(_lastCompletedMods, _orderedSelectedMods.Count);
                _completedCountText.Text = string.Format("{0} / {1}", shownDone, _orderedSelectedMods.Count);
            }

            // Lock mutations while busy, while keeping both lists dark & scrollable so users can watch live status.
            foreach (var vm in _allMods)
            {
                vm.CanEditSelection = !_isBusy;
            }
            _chooseBaseBtn.IsEnabled = !_isBusy;
            _reloadBaseBtn.IsEnabled = !_isBusy && !string.IsNullOrWhiteSpace(_baseDataPath) && File.Exists(_baseDataPath);
            _chooseOutputBtn.IsEnabled = !_isBusy;
            _selectAllBtn.IsEnabled = !_isBusy && _filteredMods.Count > 0;
            _clearAllBtn.IsEnabled = !_isBusy && _orderedSelectedMods.Count > 0;
            _refreshModsBtn.IsEnabled = !_isBusy;
            _smartSort.IsEnabled = !_isBusy;
            _tabSourceBtn.IsEnabled = !_isBusy;
            _tabSettingsBtn.IsEnabled = !_isBusy;
            if (_forceColdCheckBox != null) _forceColdCheckBox.IsEnabled = !_isBusy;
            UpdateQueueButtonsState();

            string err = ValidateReadyToRun();
            _applySaveBtn.IsEnabled = !_isBusy && string.IsNullOrEmpty(err);
            _applySaveBtn.Content = _isBusy ? Loc.Get("cta_running") : Loc.Get("cta_apply_save");
            if (_launchGameBtn != null)
            {
                bool hasGameExe = _gameEnv != null && !string.IsNullOrEmpty(_gameEnv.GameExePath);
                _launchGameBtn.Visibility = _isBusy ? Visibility.Collapsed : Visibility.Visible;
                _launchGameBtn.IsEnabled = !_isBusy && (hasGameExe || (_gameEnv != null && _gameEnv.IsSteamInstall));
            }
            if (!_isBusy && !string.IsNullOrEmpty(err))
            {
                _readinessHintText.Text = err;
                _readinessHintText.Visibility = Visibility.Visible;
            }
            else
            {
                _readinessHintText.Visibility = Visibility.Collapsed;
            }
        }

        private void RefreshGameEnvironment()
        {
            _gameEnv = GameEnvironmentInfo.Detect(_baseDataPath, _outputDataPath);
            string gameVer = _gameEnv != null ? _gameEnv.GameVersion : "";
            foreach (var vm in _allMods)
            {
                vm.UpdateGameVersionCompatibility(gameVer);
            }

            if (_gameBranchBadge == null || _gameBranchBadgeText == null) return;
            if (_gameEnv == null || (string.IsNullOrEmpty(_gameEnv.GameVersion) && string.IsNullOrEmpty(_gameEnv.BetaBranch)))
            {
                _gameBranchBadge.Visibility = Visibility.Collapsed;
                return;
            }

            bool hasBeta = !string.IsNullOrEmpty(_gameEnv.BetaBranch);
            string text;
            if (!string.IsNullOrEmpty(_gameEnv.GameVersion))
            {
                text = hasBeta
                    ? Loc.Fmt("game_ver_branch", _gameEnv.GameVersion, _gameEnv.BetaBranch)
                    : Loc.Fmt("game_ver_stable", _gameEnv.GameVersion);
            }
            else
            {
                text = Loc.Fmt("game_branch_only", _gameEnv.BetaBranch);
            }

            SetBadge(
                _gameBranchBadge,
                _gameBranchBadgeText,
                text,
                hasBeta ? StatusAmberBg : StatusGreenBg,
                hasBeta ? StatusAmberFg : StatusGreenFg);
            _gameBranchBadge.Visibility = Visibility.Visible;
        }

        private void OnLaunchGameClick(object sender, RoutedEventArgs e)
        {
            if (_isBusy) return;
            RefreshGameEnvironment();
            if (IsGameProcessRunning())
            {
                MessageBox.Show(_owner, Loc.Get("launch_already_running"), Loc.Get("launch_title"), MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (_hasUnsavedModChanges && _orderedSelectedMods.Count > 0 && _applySaveBtn.IsEnabled)
            {
                var choice = MessageBox.Show(
                    _owner,
                    Loc.Get("launch_unsaved_prompt"),
                    Loc.Get("launch_title"),
                    MessageBoxButton.YesNoCancel,
                    MessageBoxImage.Question);
                if (choice == MessageBoxResult.Cancel) return;
                if (choice == MessageBoxResult.Yes)
                {
                    _launchAfterSave = true;
                    OnApplyAndSaveClick(_applySaveBtn, new RoutedEventArgs());
                    return;
                }
            }

            LaunchStoneshardGame();
        }

        private void LaunchStoneshardGame()
        {
            try
            {
                if (_gameEnv == null) RefreshGameEnvironment();
                if (_gameEnv != null && _gameEnv.IsSteamInstall)
                {
                    Process.Start(new ProcessStartInfo("steam://rungameid/625960") { UseShellExecute = true });
                    return;
                }
                if (_gameEnv != null && !string.IsNullOrEmpty(_gameEnv.GameExePath) && File.Exists(_gameEnv.GameExePath))
                {
                    Process.Start(new ProcessStartInfo(_gameEnv.GameExePath)
                    {
                        WorkingDirectory = _gameEnv.GameDirectory ?? Path.GetDirectoryName(_gameEnv.GameExePath),
                        UseShellExecute = true
                    });
                    return;
                }
                MessageBox.Show(_owner, Loc.Get("launch_not_found"), Loc.Get("launch_title"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            catch (Exception ex)
            {
                _bridge.LogError(ex, "启动游戏失败");
                MessageBox.Show(_owner, ex.Message, Loc.Get("launch_title"), MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private static bool IsGameProcessRunning()
        {
            try
            {
                var procs = Process.GetProcessesByName("StoneShard");
                bool running = procs != null && procs.Length > 0;
                if (procs != null)
                {
                    foreach (var p in procs) { try { p.Dispose(); } catch { } }
                }
                return running;
            }
            catch
            {
                return false;
            }
        }

        private void UpdateQueueButtonsState()
        {
            int idx = _queueList.SelectedIndex;
            _moveUpBtn.IsEnabled = !_isBusy && idx > 0;
            _moveDownBtn.IsEnabled = !_isBusy && idx >= 0 && idx < _orderedSelectedMods.Count - 1;
            _removeQueueBtn.IsEnabled = !_isBusy && idx >= 0 && idx < _orderedSelectedMods.Count;
        }

        private void PersistConfig()
        {
            _config.BaseDataPath = _baseDataPath;
            _config.OutputDataPath = _outputDataPath;
            if (_queueReady && _allMods.Count > 0)
            {
                _config.EnabledModsOrder = _orderedSelectedMods.Select(m => m.Name).ToList();
                _config.SelectionSaved = true;
                _bridge.SaveEnabledOrder(_config.EnabledModsOrder);
            }
            _config.Save();
        }

        private void OnWindowClosing(object sender, CancelEventArgs e)
        {
            if (_isBusy)
            {
                var choice = MessageBox.Show(
                    _owner,
                    Loc.Get("close_busy_body"),
                    Loc.Get("close_busy_title"),
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);
                if (choice != MessageBoxResult.Yes)
                {
                    e.Cancel = true;
                    return;
                }
                try { _activeCts?.Cancel(); } catch { }
            }
            if (_uiTimer != null) _uiTimer.Stop();
            PersistConfig();
        }

        // UI helper factories
        private static Border CreateCard(Thickness padding)
        {
            return new Border
            {
                Background = BgCard,
                BorderBrush = BorderSubtle,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = padding
            };
        }

        private static Border CreatePill(string text, Brush bg, Brush fg)
        {
            return new Border
            {
                Background = bg,
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(8, 2, 8, 2),
                Child = new TextBlock { Text = text, FontSize = 11, Foreground = fg }
            };
        }

        private static void SetBadge(Border border, TextBlock text, string label, Brush bg, Brush fg)
        {
            border.Background = bg;
            text.Foreground = fg;
            text.Text = label;
        }

        private static Border CreateMetricTile(string label, string initialValue, string automationId, out TextBlock valueText)
        {
            var stack = new StackPanel();
            stack.Children.Add(new TextBlock
            {
                Text = label,
                FontSize = 11,
                Foreground = TextMuted
            });
            valueText = new TextBlock
            {
                Text = initialValue,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = TextPrimary,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 2, 0, 0)
            };
            AutomationProperties.SetAutomationId(valueText, automationId);
            stack.Children.Add(valueText);

            return new Border
            {
                Background = BgInput,
                BorderBrush = BorderSubtle,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(8, 4, 8, 4),
                Margin = new Thickness(0, 0, 6, 4),
                Child = stack
            };
        }

        private static Button CreateTabButton(string label, string automationId, string iconKind, bool active)
        {
            var btn = CreateSecondaryButton(label, automationId);
            btn.Margin = new Thickness(6, 0, 0, 0);
            btn.Padding = new Thickness(10, 4, 12, 4);

            var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var icon = CreateNavIcon(iconKind);
            icon.Margin = new Thickness(0, 0, 6, 0);
            panel.Children.Add(icon);
            panel.Children.Add(new TextBlock
            {
                Text = label,
                VerticalAlignment = VerticalAlignment.Center
            });
            btn.Content = panel;
            AutomationProperties.SetName(btn, label);

            SetTabActive(btn, active);
            return btn;
        }

        private static System.Windows.Shapes.Path CreateNavIcon(string kind)
        {
            var path = new System.Windows.Shapes.Path
            {
                Width = 13,
                Height = 13,
                Stretch = Stretch.Uniform,
                VerticalAlignment = VerticalAlignment.Center
            };
            var fgBinding = new System.Windows.Data.Binding("Foreground")
            {
                RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.FindAncestor, typeof(Button), 1)
            };

            if (kind == "workbench")
            {
                // 4-tile dashboard/workbench grid
                path.Data = Geometry.Parse("M1,1 H6.5 V6.5 H1 Z M9.5,1 H15 V6.5 H9.5 Z M1,9.5 H6.5 V15 H1 Z M9.5,9.5 H15 V15 H9.5 Z");
                path.SetBinding(System.Windows.Shapes.Shape.FillProperty, fgBinding);
            }
            else if (kind == "sources")
            {
                // </> code brackets
                path.Data = Geometry.Parse("M5.2,3.5 L1.2,8 L5.2,12.5 M10.8,3.5 L14.8,8 L10.8,12.5 M9.3,2.5 L6.7,13.5");
                path.StrokeThickness = 1.6;
                path.StrokeStartLineCap = PenLineCap.Round;
                path.StrokeEndLineCap = PenLineCap.Round;
                path.StrokeLineJoin = PenLineJoin.Round;
                path.SetBinding(System.Windows.Shapes.Shape.StrokeProperty, fgBinding);
            }
            else
            {
                // Universal gear/cog icon for Settings
                path.Data = Geometry.Parse("M6.7,1 L9.3,1 L9.7,2.8 C10.3,3.0 10.9,3.3 11.4,3.7 L13.1,3.0 L14.4,5.2 L13.0,6.5 C13.1,7.0 13.1,7.5 13.1,8 C13.1,8.5 13.1,9.0 13.0,9.5 L14.4,10.8 L13.1,13.0 L11.4,12.3 C10.9,12.7 10.3,13.0 9.7,13.2 L9.3,15 L6.7,15 L6.3,13.2 C5.7,13.0 5.1,12.7 4.6,12.3 L2.9,13.0 L1.6,10.8 L3.0,9.5 C2.9,9.0 2.9,8.5 2.9,8 C2.9,7.5 2.9,7.0 3.0,6.5 L1.6,5.2 L2.9,3.0 L4.6,3.7 C5.1,3.3 5.7,3.0 6.3,2.8 Z M8,5.3 A2.7,2.7 0 1,0 8,10.7 A2.7,2.7 0 1,0 8,5.3 Z");
                path.SetBinding(System.Windows.Shapes.Shape.FillProperty, fgBinding);
            }
            return path;
        }

        private static void SetTabActive(Button btn, bool active)
        {
            btn.Background = active ? StatusBlueBg : BgElevated;
            btn.BorderBrush = active ? StatusBlueFg : BorderSubtle;
            btn.Foreground = active ? StatusBlueFg : TextSecondary;
        }

        private static Button CreateSecondaryButton(string text, string automationId)
        {
            var btn = new Button
            {
                Content = text,
                Padding = new Thickness(10, 4, 10, 4),
                FontSize = 12,
                Foreground = TextPrimary,
                Background = BgElevated,
                BorderBrush = BorderSubtle,
                BorderThickness = new Thickness(1),
                Cursor = Cursors.Hand
            };
            AutomationProperties.SetAutomationId(btn, automationId);
            AutomationProperties.SetName(btn, text);
            btn.Template = CreateRoundedButtonTemplate(BgElevated, FreezeBrush(52, 58, 78), FreezeBrush(30, 34, 48), FreezeBrush(32, 35, 46));
            return btn;
        }

        private static Button CreatePrimaryButton(string text, string automationId)
        {
            var btn = new Button
            {
                Content = text,
                Height = 36,
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                Background = AccentGold,
                BorderBrush = AccentGoldHover,
                BorderThickness = new Thickness(1),
                Cursor = Cursors.Hand
            };
            var style = new Style(typeof(Button));
            style.Setters.Add(new Setter(Control.ForegroundProperty, FreezeBrush(22, 18, 12)));
            var dis = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
            dis.Setters.Add(new Setter(Control.ForegroundProperty, FreezeBrush(214, 202, 174)));
            style.Triggers.Add(dis);
            btn.Style = style;
            AutomationProperties.SetAutomationId(btn, automationId);
            AutomationProperties.SetName(btn, text);
            btn.Template = CreateRoundedButtonTemplate(AccentGold, AccentGoldHover, AccentGoldDark, FreezeBrush(58, 52, 42), FreezeBrush(214, 202, 174));
            return btn;
        }

        private static ControlTemplate CreateRoundedButtonTemplate(Brush normal, Brush hover, Brush pressed, Brush disabled, Brush disabledFg = null)
        {
            var template = new ControlTemplate(typeof(Button));
            var border = new FrameworkElementFactory(typeof(Border), "bd");
            border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
            border.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
            border.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Control.BorderThicknessProperty));
            border.SetValue(Border.CornerRadiusProperty, new CornerRadius(5));
            border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));

            var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
            presenter.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            presenter.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
            border.AppendChild(presenter);

            template.VisualTree = border;

            var hoverTrigger = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hoverTrigger.Setters.Add(new Setter(Border.BackgroundProperty, hover, "bd"));
            template.Triggers.Add(hoverTrigger);

            var pressTrigger = new Trigger { Property = ButtonBase.IsPressedProperty, Value = true };
            pressTrigger.Setters.Add(new Setter(Border.BackgroundProperty, pressed, "bd"));
            template.Triggers.Add(pressTrigger);

            var disabledTrigger = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
            disabledTrigger.Setters.Add(new Setter(Border.BackgroundProperty, disabled, "bd"));
            if (disabledFg != null)
            {
                disabledTrigger.Setters.Add(new Setter(Control.ForegroundProperty, disabledFg));
                disabledTrigger.Setters.Add(new Setter(Border.BorderBrushProperty, BorderSubtle, "bd"));
            }
            else
            {
                disabledTrigger.Setters.Add(new Setter(UIElement.OpacityProperty, 0.55, "bd"));
            }
            template.Triggers.Add(disabledTrigger);

            return template;
        }

        private static void ApplyCleanListBoxItemStyle(ListBox listBox)
        {
            var style = new Style(typeof(ListBoxItem));
            style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(0)));
            style.Setters.Add(new Setter(Control.MarginProperty, new Thickness(0)));
            style.Setters.Add(new Setter(Control.BackgroundProperty, Brushes.Transparent));
            style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0)));
            style.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));

            var ct = new ControlTemplate(typeof(ListBoxItem));
            var bd = new FrameworkElementFactory(typeof(Border), "itemBd");
            bd.SetValue(Border.BackgroundProperty, Brushes.Transparent);
            bd.SetValue(Border.BorderBrushProperty, Brushes.Transparent);
            bd.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
            var cp = new FrameworkElementFactory(typeof(ContentPresenter));
            bd.AppendChild(cp);
            ct.VisualTree = bd;

            var selTrigger = new Trigger { Property = ListBoxItem.IsSelectedProperty, Value = true };
            selTrigger.Setters.Add(new Setter(Border.BorderBrushProperty, BorderAccent, "itemBd"));
            ct.Triggers.Add(selTrigger);

            style.Setters.Add(new Setter(Control.TemplateProperty, ct));
            listBox.ItemContainerStyle = style;
        }

        private static string FormatElapsed(TimeSpan ts)
        {
            if (ts.TotalHours >= 1)
            {
                return string.Format("{0:00}:{1:00}:{2:00}", (int)ts.TotalHours, ts.Minutes, ts.Seconds);
            }
            return string.Format("{0:00}:{1:00}", ts.Minutes, ts.Seconds);
        }

        private static bool ContainsIgnoreCase(string source, string query)
        {
            if (string.IsNullOrEmpty(source)) return false;
            return source.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static SolidColorBrush FreezeBrush(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }
    }
}
