using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using GeoPreviewer.PluginContracts;
using RemoteImageryPreview.Imaging;
using RemoteImageryPreview.Models;
using RemoteImageryPreview.Services;

namespace RemoteImageryPreview.UI;

/// <summary>
/// Left-docked Avalonia imagery panel built for GeoPreviewer 5.0.0 (API 1.1):
/// supports Auto-Follow for selected features, live main-map viewport (viewport.changed), and layer-year switching,
/// live main-map custom basemap projection (IMapExtensions.RegisterBasemap) + host basemap.set preset matching,
/// vector outline + metric center target box overlay (including Albers/GK/UTM/WGS84), Esri Wayback release locking,
/// one-click Wayback / Sentinel-2 TrueColor / SWIR switching, large-window zoom, XYZ link copy, and GeoTIFF export.
/// </summary>
public sealed class ImageryPanelControl : IDisposable
{
    private const double MinPointSelectionSpanMeters = 440.0;

    private readonly IPluginContext _context;
    private readonly ImageryService _service;
    private readonly MainMapBasemapOverlay _mainMapOverlay;
    private readonly CancellationTokenSource _lifetimeCts;
    private readonly CancellationSlot _operationSlot;
    private readonly DebouncedTrigger _previewDebounce;
    private readonly DebouncedTrigger _selectionFollowDebounce;
    private readonly Action<JsonElement> _contextHandler;
    private readonly Action<StreamingDiagnosticNotification> _streamingDiagnosticHandler;

    private readonly ScrollViewer _root;
    private readonly TextBlock _contextSummaryText;
    private readonly CheckBox _autoFollowToggle;
    private readonly CheckBox _projectToMainMapToggle;
    private readonly ComboBox _roiModeCombo;
    private readonly TextBox _bboxInput;
    private readonly TextBlock _roiMetaText;
    private readonly Button _readRoiButton;

    private readonly Button _quickWaybackBtn;
    private readonly Button _quickEoxBtn;
    private readonly Button _quickS2MosaicBtn;
    private readonly Button _quickS2SwirBtn;
    private readonly ComboBox _sourceCombo;
    private readonly ComboBox _temporalPresetCombo;
    private readonly ComboBox _yearCombo;
    private readonly CalendarDatePicker _customStartDatePicker;
    private readonly CalendarDatePicker _customEndDatePicker;
    private readonly DatePickerValidationTracker _customStartValidation;
    private readonly DatePickerValidationTracker _customEndValidation;
    private readonly StackPanel _customDatePanel;
    private readonly StackPanel _standardTemporalPanel;
    private readonly ComboBox _eoxYearCombo;
    private readonly Grid _eoxYearPanel;
    private readonly NumericUpDown _maxCloudInput;
    private readonly ComboBox _presetCombo;
    private readonly StackPanel _waybackOptionsPanel;
    private readonly CheckBox _lockReleaseToggle;
    private readonly CheckBox _matchAttrDateToggle;
    private readonly TextBox _dateFieldInput;
    private readonly Border _cdseCredPanel;
    private readonly TextBox _cdseClientIdInput;
    private readonly TextBox _cdseClientSecretInput;
    private readonly Button _cdseSaveVerifyBtn;
    private readonly Button _cdseClearBtn;
    private readonly Button _cdseGuideBtn;
    private readonly TextBlock _cdseStatusText;
    private readonly string _cdseCredFilePath;
    private readonly Button _searchButton;
    private readonly Button _cancelButton;
    private readonly ProgressBar _progressBar;
    private readonly TextBlock _statusText;

    private readonly CheckBox _overlayVectorToggle;
    private readonly CheckBox _overlayTargetToggle;
    private readonly NumericUpDown _targetMetersInput;
    private readonly ComboBox _sceneCombo;
    private readonly Button _previewButton;
    private readonly Image _previewImage;
    private readonly TextBlock _previewCaption;
    private readonly Button _popoutButton;
    private readonly Button _exportButton;
    private readonly Button _copyXyzButton;
    private readonly Button _openDirButton;

    private PluginSettings _settings;
    private bool _settingsInitializedFromHost;
    private IReadOnlyList<ImageryScene> _scenes = [];
    private IReadOnlyList<int> _availableYears = [];
    private IReadOnlyList<int> _eoxYears = [];
    private (DateOnly Start, DateOnly End)? _loadedWaybackRange;
    private GeoBoundingBox? _activeBbox;
    private IReadOnlyList<VectorOverlayRenderer.OverlayRing> _activeOverlayRings = [];
    private string? _lastLayerIdentity;
    private string? _lastSelectionSignature;
    private string? _lastViewportSignature;
    private int? _lockedWaybackRelease;
    private StreamingTileSource? _lastStreamingSource;
    private string? _activeStreamingDiagnosticStreamKey;
    private string? _activeStreamingDiagnosticText;
    private RenderedImagery? _lastRawRendered;
    private byte[]? _lastDisplayPng;
    private LargeImageryWindow? _largeWindow;
    private bool _suppressAutoPreview;
    private bool _suppressTemporalEvents;
    private bool _suppressLockReleaseEvent;
    private enum ActiveOperationPhase
    {
        Other,
        Searching,
        Rendering,
    }

    private sealed class ActiveOperationState
    {
        public ActiveOperationState(ActiveOperationPhase phase, ImageryScene? renderScene = null)
        {
            _phase = (int)phase;
            _renderScene = renderScene;
        }

        private int _phase;
        private ImageryScene? _renderScene;

        public ActiveOperationPhase Phase => (ActiveOperationPhase)Volatile.Read(ref _phase);
        public ImageryScene? RenderScene => Volatile.Read(ref _renderScene);

        public void SetPhase(ActiveOperationPhase phase, ImageryScene? renderScene)
        {
            Volatile.Write(ref _renderScene, renderScene);
            Volatile.Write(ref _phase, (int)phase);
        }
    }

    private bool _suppressBboxTextEvent;
    private long _queryGeneration;
    private long _streamingDiagnosticEpoch;
    private long _armedStreamingDiagnosticEpoch = -1;
    private string? _armedStreamingDiagnosticKey;
    private long _activeStreamingDiagnosticEpoch = -1;
    private long _activeStreamingDiagnosticStreamGen = -1;
    private long _activeStreamingDiagnosticSequence = -1;
    private ActiveOperationState? _currentOperation;
    private ImageryScene? _pendingPreviewScene;
    private readonly bool _inlineUiDispatch;
    private readonly SynchronizationContext? _inlineUiSyncContext;
    private readonly int _ownerThreadId;
    private readonly ConcurrentQueue<Action>? _inlineUiFallbackQueue;
    private int _disposed;
    private Bitmap? _previewBitmap;

    private static readonly string[] RoiModeLabels =
    [
        "自动（选中要素 / 主图视口）",
        "主图当前视口（跟随缩放）",
        "当前图层全幅",
        "手动经纬度框 (WGS84)",
    ];

    public Control View => _root;

    public ImageryPanelControl(IPluginContext context, ImageryService service)
        : this(context, service, inlineUiDispatchForTest: false)
    {
    }

    internal ImageryPanelControl(IPluginContext context, ImageryService service, bool inlineUiDispatchForTest)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _inlineUiDispatch = inlineUiDispatchForTest;
        _inlineUiSyncContext = inlineUiDispatchForTest ? SynchronizationContext.Current : null;
        _ownerThreadId = Environment.CurrentManagedThreadId;
        _inlineUiFallbackQueue = inlineUiDispatchForTest ? new ConcurrentQueue<Action>() : null;
        _mainMapOverlay = inlineUiDispatchForTest
            ? new MainMapBasemapOverlay(_context, _service, static a => a())
            : new MainMapBasemapOverlay(_context, _service);
        _lifetimeCts = CancellationTokenSource.CreateLinkedTokenSource(_context.Stopping);
        _operationSlot = new CancellationSlot(_lifetimeCts.Token);
        _previewDebounce = new DebouncedTrigger(TimeSpan.FromMilliseconds(180), _lifetimeCts.Token);
        _selectionFollowDebounce = new DebouncedTrigger(TimeSpan.FromMilliseconds(300), _lifetimeCts.Token);

        _settings = PluginSettings.FromSnapshot(_context.Snapshot);
        _settingsInitializedFromHost = HasSettingProperties(_context.Snapshot);
        _cdseCredFilePath = CdseCredentialStore.GetPrivateFilePath(_context.Paths.Data);

        _contextSummaryText = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 11.5,
            Opacity = 0.85,
        };
        _autoFollowToggle = new CheckBox
        {
            Content = "自动联动刷新（选中要素 / 主图视口 / 图层年份）",
            IsChecked = true,
            FontSize = 11.5,
        };
        bool defaultProjectToMainMap = ShouldEnableMainMapProjectionByDefault(_mainMapOverlay.IsSupportedByHost);
        _projectToMainMapToggle = new CheckBox
        {
            Content = "投射当前影像到主图底图（支持年份直切）",
            IsChecked = defaultProjectToMainMap,
            IsEnabled = _mainMapOverlay.IsSupportedByHost,
            FontSize = 11.5,
        };
        ToolTip.SetTip(
            _projectToMainMapToggle,
            _mainMapOverlay.IsSupportedByHost
                ? "默认开启：自动将当前 Esri Wayback 高分瓦片或 Sentinel-2/Landsat 影像投射到主地图矢量下方（支持 Albers/LCC/UTM/高斯克吕格无缝重投影）；取消勾选即恢复宿主原有底图。"
                : "需 GeoPreviewer 5.0.0（API 1.1）及以上宿主支持主图自定义底图。");
        _roiModeCombo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = RoiModeLabels,
            SelectedIndex = 0,
        };
        _readRoiButton = new Button
        {
            Content = "读取范围",
            FontSize = 11.5,
            Padding = new Thickness(8, 4),
        };
        _bboxInput = new TextBox
        {
            PlaceholderText = "WGS84: minLon, minLat, maxLon, maxLat",
            Text = string.Empty,
        };
        _roiMetaText = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 11,
            Opacity = 0.82,
            Text = "支持主图视口跟随、选中要素轮廓叠加（兼容 Albers/高斯克吕格/UTM/WGS84）及年份图层联动切底图。",
        };

        // Source quick-switch (4 compact buttons in 2x2 bar to prevent narrow-panel clipping) + detailed controls
        _quickWaybackBtn = MakeCompactButton("Wayback 高分");
        _quickEoxBtn = MakeCompactButton("S2 无云(年)");
        _quickS2MosaicBtn = MakeCompactButton("S2 镶嵌");
        _quickS2SwirBtn = MakeCompactButton("S2 SWIR");

        _sourceCombo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = ImageryLabels.Sources.Select(s => s.Label).ToList(),
            SelectedIndex = (int)ImagerySource.EsriWayback, // Default Wayback for crisp high-res QA sync
        };
        DateOnly today = DateOnly.FromDateTime(DateTime.UtcNow);
        _temporalPresetCombo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            FontSize = 11.5,
            ItemsSource = TemporalSelectionPolicy.Presets.Select(p => p.Label).ToList(),
            SelectedIndex = TemporalSelectionPolicy.IndexOfPreset(TemporalSelectionPolicy.GetDefaultPreset(ImagerySource.EsriWayback)),
        };
        _yearCombo = new ComboBox
        {
            MinWidth = 76,
            FontSize = 11.5,
            IsVisible = false,
        };
        _customStartDatePicker = CreateCompactDatePicker();
        _customEndDatePicker = CreateCompactDatePicker();

        var customStartRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,6,*") };
        var customStartLbl = new TextBlock { Text = "开始", FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(customStartLbl, 0);
        Grid.SetColumn(_customStartDatePicker, 2);
        customStartRow.Children.Add(customStartLbl);
        customStartRow.Children.Add(_customStartDatePicker);

        var customEndRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,6,*") };
        var customEndLbl = new TextBlock { Text = "结束", FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(customEndLbl, 0);
        Grid.SetColumn(_customEndDatePicker, 2);
        customEndRow.Children.Add(customEndLbl);
        customEndRow.Children.Add(_customEndDatePicker);

        _customDatePanel = new StackPanel
        {
            Spacing = 4,
            IsVisible = false,
            Children = { customStartRow, customEndRow },
        };

        var presetRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,6,Auto") };
        Grid.SetColumn(_temporalPresetCombo, 0);
        Grid.SetColumn(_yearCombo, 2);
        presetRow.Children.Add(_temporalPresetCombo);
        presetRow.Children.Add(_yearCombo);

        _standardTemporalPanel = new StackPanel
        {
            Spacing = 4,
            Children =
            {
                new TextBlock { Text = "时间范围", FontSize = 11 },
                presetRow,
                _customDatePanel,
            },
        };

        _eoxYears = TemporalSelectionPolicy.GetAvailableYears(ImagerySource.CopernicusCloudless, today);
        _eoxYearCombo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            FontSize = 11.5,
            ItemsSource = _eoxYears.Select(y => $"{y} 年").ToList(),
            SelectedIndex = 0,
        };
        _eoxYearPanel = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,6,*"),
            IsVisible = false,
        };
        var eoxYearLbl = new TextBlock { Text = "目标年份", FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(eoxYearLbl, 0);
        Grid.SetColumn(_eoxYearCombo, 2);
        _eoxYearPanel.Children.Add(eoxYearLbl);
        _eoxYearPanel.Children.Add(_eoxYearCombo);
        _maxCloudInput = new NumericUpDown
        {
            Minimum = 0,
            Maximum = 100,
            Increment = 5,
            FormatString = "0",
            Value = (decimal)_settings.DefaultMaxCloud,
        };
        _presetCombo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = ImageryLabels.Presets.Select(p => p.Label).ToList(),
            SelectedIndex = (int)_settings.DefaultPreset,
        };

        _lockReleaseToggle = new CheckBox
        {
            Content = "锁定当前 Wayback 期次（防底图漂移）",
            IsChecked = false,
            FontSize = 11.5,
        };
        _matchAttrDateToggle = new CheckBox
        {
            Content = "按属性日期或图层年份自动匹配影像与底图",
            IsChecked = true,
            FontSize = 11.5,
        };
        _dateFieldInput = new TextBox
        {
            PlaceholderText = "日期字段（留空自动识别属性日期或图层名年份如 2017年/2021年/2025年）",
            Text = string.Empty,
            FontSize = 11,
        };
        _waybackOptionsPanel = new StackPanel
        {
            Spacing = 4,
            Children = { _lockReleaseToggle, _matchAttrDateToggle, _dateFieldInput },
        };

        // Optional Copernicus CDSE credentials compact area (visible only when CopernicusCdse is selected)
        _cdseClientIdInput = new TextBox
        {
            PlaceholderText = "Client ID（CDSE OAuth 客户端 ID）",
            FontSize = 11,
        };
        _cdseClientSecretInput = new TextBox
        {
            PlaceholderText = "Client Secret（留空或粘贴密钥）",
            PasswordChar = '●',
            FontSize = 11,
        };
        _cdseSaveVerifyBtn = MakeCompactButton("保存并验证");
        _cdseClearBtn = MakeCompactButton("清除");
        _cdseGuideBtn = MakeCompactButton("申请指引");
        ToolTip.SetTip(_cdseGuideBtn, $"打开哥白尼 CDSE 控制台申请免费 OAuth 凭据：{CopernicusCdseClient.DashboardSettingsUrl}");
        _cdseStatusText = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 10.5,
            Opacity = 0.85,
            Text = "凭据状态：未配置（仅存插件数据目录私有文件，不影响免登录源）。",
        };
        var cdseBtnRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,4,Auto,4,Auto") };
        Grid.SetColumn(_cdseSaveVerifyBtn, 0);
        Grid.SetColumn(_cdseClearBtn, 2);
        Grid.SetColumn(_cdseGuideBtn, 4);
        cdseBtnRow.Children.Add(_cdseSaveVerifyBtn);
        cdseBtnRow.Children.Add(_cdseClearBtn);
        cdseBtnRow.Children.Add(_cdseGuideBtn);
        _cdseCredPanel = new Border
        {
            IsVisible = false,
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.FromArgb(64, 96, 144, 200)),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6),
            Child = new StackPanel
            {
                Spacing = 4,
                Children =
                {
                    new TextBlock { Text = "哥白尼 CDSE 凭据（可选 · 仅本地保存）", FontWeight = FontWeight.SemiBold, FontSize = 11 },
                    _cdseClientIdInput,
                    _cdseClientSecretInput,
                    cdseBtnRow,
                    _cdseStatusText,
                },
            },
        };

        _searchButton = new Button
        {
            Content = "查询并加载",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
        };
        _cancelButton = new Button
        {
            Content = "取消",
            IsEnabled = false,
        };
        _progressBar = new ProgressBar
        {
            IsIndeterminate = true,
            IsVisible = false,
            Height = 4,
            Margin = new Thickness(0, 2, 0, 2),
        };
        _statusText = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 11.5,
            Opacity = 0.85,
            Text = defaultProjectToMainMap
                ? "就绪：已默认开启主图底图投射；选中要素、移动视口或点「查询并加载」即自动替换主图底图。"
                : "就绪：在主图或右侧巡检选中要素将自动刷新高分影像并叠加轮廓。",
        };

        // Preview + overlay controls
        _overlayVectorToggle = new CheckBox
        {
            Content = "叠加矢量轮廓",
            IsChecked = true,
            FontSize = 11.5,
        };
        _overlayTargetToggle = new CheckBox
        {
            Content = "中心靶框(m)",
            IsChecked = true,
            FontSize = 11.5,
        };
        _targetMetersInput = new NumericUpDown
        {
            Minimum = 10,
            Maximum = 2000,
            Increment = 10,
            FormatString = "0",
            Value = 50,
            Width = 86,
        };

        _sceneCombo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        _previewButton = new Button { Content = "刷新", FontSize = 11.5, Padding = new Thickness(8, 4) };
        _previewImage = new Image { Stretch = Stretch.Uniform, MaxHeight = 360 };
        _previewCaption = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 11,
            Opacity = 0.82,
            Text = "尚未加载预览（加载后双击图片可大窗滚轮缩放）。",
        };
        _popoutButton = MakeCompactButton("大窗口查看", enabled: false);
        _exportButton = MakeCompactButton("导出 GeoTIFF", enabled: true);
        _copyXyzButton = MakeCompactButton("复制 XYZ 链", enabled: false);
        _openDirButton = MakeCompactButton("打开目录", enabled: true);

        _root = BuildLayout();

        // Wire UI events (all on UI thread)
        _projectToMainMapToggle.IsCheckedChanged += (_, _) => OnProjectToMainMapToggled();
        _roiModeCombo.SelectionChanged += (_, _) => OnRoiModeChanged();
        _bboxInput.TextChanged += (_, _) =>
        {
            if (!_suppressBboxTextEvent)
            {
                _activeBbox = null;
            }
        };
        _readRoiButton.Click += (_, _) => _ = ExecuteAsync("正在读取范围…", ReadRoiAsync);

        _quickWaybackBtn.Click += (_, _) => QuickSwitchSource(ImagerySource.EsriWayback, RenderPreset.TrueColor);
        _quickEoxBtn.Click += (_, _) => QuickSwitchSource(ImagerySource.CopernicusCloudless, RenderPreset.TrueColor);
        _quickS2MosaicBtn.Click += (_, _) => QuickSwitchSource(ImagerySource.Sentinel2L2A, RenderPreset.TrueColor);
        _quickS2SwirBtn.Click += (_, _) => QuickSwitchSource(ImagerySource.Sentinel2L2A, RenderPreset.Swir);

        _cdseSaveVerifyBtn.Click += (_, _) => _ = ExecuteAsync("正在保存并验证哥白尼 CDSE 凭据…", SaveAndVerifyCdseCredentialsAsync);
        _cdseClearBtn.Click += (_, _) => ClearCdseCredentials();
        _cdseGuideBtn.Click += (_, _) => OpenCdseDashboardGuide();

        _sourceCombo.SelectionChanged += (_, _) => OnSourceChanged();
        _temporalPresetCombo.SelectionChanged += (_, _) => OnTemporalPresetChanged();
        _yearCombo.SelectionChanged += (_, _) => OnYearComboChanged();
        _eoxYearCombo.SelectionChanged += (_, _) => OnEoxYearChanged();
        _customStartValidation = new DatePickerValidationTracker(
            _customStartDatePicker,
            "开始日期",
            () => _suppressTemporalEvents,
            () => !TemporalSelectionPolicy.UsesDirectYearMode(SelectedSource) &&
                  TemporalSelectionPolicy.IsCustomRange(SelectedTemporalPreset),
            errMsg =>
            {
                InvalidateInFlightQueries();
                InvalidateStreamingDiagnostics(clearShownStatus: false);
                SetStatus(errMsg, isError: true);
            },
            () =>
            {
                InvalidateInFlightQueries();
                InvalidateStreamingDiagnostics(clearShownStatus: true);
            });
        _customEndValidation = new DatePickerValidationTracker(
            _customEndDatePicker,
            "结束日期",
            () => _suppressTemporalEvents,
            () => !TemporalSelectionPolicy.UsesDirectYearMode(SelectedSource) &&
                  TemporalSelectionPolicy.IsCustomRange(SelectedTemporalPreset),
            errMsg =>
            {
                InvalidateInFlightQueries();
                InvalidateStreamingDiagnostics(clearShownStatus: false);
                SetStatus(errMsg, isError: true);
            },
            () =>
            {
                InvalidateInFlightQueries();
                InvalidateStreamingDiagnostics(clearShownStatus: true);
            });
        _presetCombo.SelectionChanged += (_, _) =>
        {
            if (!_suppressAutoPreview)
            {
                InvalidateInFlightQueries();
                InvalidateStreamingDiagnostics(clearShownStatus: true);
            }

            ScheduleDebouncedPreview();
        };
        _lockReleaseToggle.IsCheckedChanged += (_, _) => OnLockReleaseToggled();
        _searchButton.Click += (_, _) => _ = ExecuteAsync("正在查询影像…", SearchAndRenderAsync);
        _cancelButton.Click += (_, _) => CancelActiveOperation();

        _overlayVectorToggle.IsCheckedChanged += (_, _) => ReapplyOverlayToCurrentPreview();
        _overlayTargetToggle.IsCheckedChanged += (_, _) => ReapplyOverlayToCurrentPreview();
        _targetMetersInput.ValueChanged += (_, _) => ReapplyOverlayToCurrentPreview();

        _sceneCombo.SelectionChanged += (_, _) => OnSceneComboChanged();
        _previewButton.Click += (_, _) => _ = ExecuteAsync("正在刷新预览…", RenderPreviewAsync, ActiveOperationPhase.Rendering, GetSelectedSceneOnUi());
        _popoutButton.Click += (_, _) => OpenLargeWindow();
        _previewImage.DoubleTapped += (_, _) => OpenLargeWindow();
        _exportButton.Click += (_, _) => _ = ExecuteAsync("正在导出 GeoTIFF…", ExportCurrentAsync);
        _copyXyzButton.Click += (_, _) => _ = CopyXyzUrlAsync();
        _openDirButton.Click += (_, _) => OpenExportDirectory();

        _contextHandler = snapshot => RunOnUi(() => ApplyContextSnapshot(snapshot));
        _context.ContextChanged += _contextHandler;
        _streamingDiagnosticHandler = HandleStreamingDiagnostic;
        _mainMapOverlay.StreamingDiagnosticChanged += _streamingDiagnosticHandler;
        ApplyContextSnapshot(_context.Snapshot);
        RefreshCdseCredentialsFromStore(populateClientIdInput: true);
        ResetTemporalControlsForSource(SelectedSource, today);
        UpdateSourceDependentUi();
        if (defaultProjectToMainMap)
        {
            _mainMapOverlay.SetEnabled(true);
        }
    }

    internal static bool ShouldEnableMainMapProjectionByDefault(bool hostSupportsCustomBasemap) =>
        hostSupportsCustomBasemap;

    internal bool IsMainMapProjectionChecked => _projectToMainMapToggle.IsChecked == true;
    internal bool IsMainMapOverlayEnabled => _mainMapOverlay.IsEnabled;
    internal bool IsMainMapOverlayRegistered => _mainMapOverlay.IsRegistered;
    internal bool HasMainMapRenderableContent => _mainMapOverlay.HasRenderableContent;

    internal ImagerySource SelectedSourceForTest => SelectedSource;
    internal TemporalRangePreset SelectedTemporalPresetForTest => SelectedTemporalPreset;
    internal int? SelectedYearForTest => SelectedYearOption;
    internal int SelectedEoxYearForTest => SelectedEoxYear;
    internal IReadOnlyList<int> AvailableYearsForTest => _availableYears;
    internal IReadOnlyList<int> EoxYearsForTest => _eoxYears;
    internal bool IsStandardTemporalVisibleForTest => _standardTemporalPanel.IsVisible;
    internal bool IsYearComboVisibleForTest => _yearCombo.IsVisible;
    internal bool IsCustomDatePanelVisibleForTest => _customDatePanel.IsVisible;
    internal bool IsEoxYearPanelVisibleForTest => _eoxYearPanel.IsVisible;
    internal string? CustomStartTextForTest => _customStartDatePicker.Text;
    internal string? CustomEndTextForTest => _customEndDatePicker.Text;
    internal DateTime? CustomStartSelectedDateForTest => _customStartDatePicker.SelectedDate;
    internal DateTime? CustomEndSelectedDateForTest => _customEndDatePicker.SelectedDate;
    internal string StatusTextForTest
    {
        get
        {
            if (_inlineUiDispatch)
            {
                DrainInlineUiFallbackQueueOnOwnerThread();
            }

            return _statusText.Text ?? string.Empty;
        }
    }
    internal IReadOnlyList<ImageryScene> LoadedScenesForTest => _scenes;
    internal bool IsWaybackLockedCheckedForTest => _lockReleaseToggle.IsChecked == true;
    internal int? LockedWaybackReleaseForTest => _lockedWaybackRelease;
    internal int SelectedSceneIndexForTest => _sceneCombo.SelectedIndex;
    internal ImageryScene? SelectedSceneForTest =>
        _sceneCombo.SelectedIndex >= 0 && _sceneCombo.SelectedIndex < _scenes.Count
            ? _scenes[_sceneCombo.SelectedIndex]
            : null;
    internal string? CustomStartInvalidTextForTest => _customStartValidation.InvalidText;
    internal string? CustomEndInvalidTextForTest => _customEndValidation.InvalidText;
    internal CalendarDatePicker CustomStartDatePickerForTest => _customStartDatePicker;
    internal CalendarDatePicker CustomEndDatePickerForTest => _customEndDatePicker;
    internal string? MainMapStreamKeyForTest => _mainMapOverlay.CurrentStreamKey;
    internal MainMapBasemapOverlay MainMapOverlayForTest => _mainMapOverlay;
    internal void SetStreamingSourceForTest(StreamingTileSource? source)
    {
        InvalidateStreamingDiagnostics(clearShownStatus: true);
        _lastStreamingSource = source;
        _mainMapOverlay.SetStreamingTileSource(source);
        if (source is { IsValid: true })
        {
            ArmStreamingDiagnosticsOnUi(source);
        }
    }
    internal void ClearCdseCredentialsForTest() => ClearCdseCredentials();
    internal bool IsCopyXyzEnabledForTest => _copyXyzButton.IsEnabled;
    internal bool IsPopoutEnabledForTest => _popoutButton.IsEnabled;
    internal bool HasLastRenderedPreviewForTest => _lastRawRendered is not null;
    internal bool IsSearchButtonEnabledForTest => _searchButton.IsEnabled;
    internal string PreviewCaptionTextForTest => _previewCaption.Text ?? string.Empty;

    internal void SetMainMapProjectionCheckedForTest(bool isChecked) =>
        _projectToMainMapToggle.IsChecked = isChecked;

    internal void SetWaybackLockCheckedForTest(bool isChecked) =>
        _lockReleaseToggle.IsChecked = isChecked;

    internal void SetMatchAttrDateCheckedForTest(bool isChecked) =>
        _matchAttrDateToggle.IsChecked = isChecked;

    internal void SelectSourceForTest(ImagerySource source) =>
        _sourceCombo.SelectedIndex = (int)source;

    internal void SelectPresetForTest(RenderPreset preset) =>
        _presetCombo.SelectedIndex = (int)preset;

    internal void SelectTemporalPresetForTest(TemporalRangePreset preset) =>
        _temporalPresetCombo.SelectedIndex = TemporalSelectionPolicy.IndexOfPreset(preset);

    internal void SelectYearForTest(int year)
    {
        for (int i = 0; i < _availableYears.Count; i++)
        {
            if (_availableYears[i] == year)
            {
                _yearCombo.SelectedIndex = i;
                return;
            }
        }
    }

    internal void SelectEoxYearForTest(int year)
    {
        int clamped = CopernicusEoxClient.ClampYear(year);
        for (int i = 0; i < _eoxYears.Count; i++)
        {
            if (_eoxYears[i] == clamped)
            {
                _eoxYearCombo.SelectedIndex = i;
                return;
            }
        }
    }

    internal void SetCustomDatesForTest(DateTime? startSelected, DateTime? endSelected)
    {
        _customStartValidation.BeginProgrammaticDate(startSelected.HasValue ? DateOnly.FromDateTime(startSelected.Value) : null);
        _customEndValidation.BeginProgrammaticDate(endSelected.HasValue ? DateOnly.FromDateTime(endSelected.Value) : null);
        InvalidateInFlightQueries();
        InvalidateStreamingDiagnostics(clearShownStatus: true);
        _suppressTemporalEvents = true;
        try
        {
            _customStartDatePicker.SelectedDate = startSelected;
            _customEndDatePicker.SelectedDate = endSelected;
        }
        finally
        {
            _suppressTemporalEvents = false;
        }
    }

    internal bool TryResolveActiveDateRangeForTest(DateOnly today, out DateOnly start, out DateOnly end, out string? error) =>
        TryResolveActiveDateRange(SelectedSource, today, out start, out end, out error);

    internal void ApplyTemporalSyncForTest(TemporalUiSyncState state, DateOnly today) =>
        ApplyTemporalUiSyncStateOnUi(state, today);

    internal Task<(IReadOnlyList<ImageryScene> Found, string DateMatchNote)> ExecuteSearchAndSyncForTestAsync(
        GeoBoundingBox bbox,
        bool isAutoFollow,
        CancellationToken ct) =>
        SearchAndSyncScenesForBboxAsync(bbox, isAutoFollow, ct);

    internal Task ExecuteSearchViaOperationSlotForTestAsync(GeoBoundingBox bbox, bool isAutoFollow = false) =>
        ExecuteAsync("正在查询影像…", ct => SearchAndSyncScenesForBboxAsync(bbox, isAutoFollow, ct));

    internal Task ExecuteSearchAndRenderViaOperationSlotForTestAsync(GeoBoundingBox bbox, bool isAutoFollow = false) =>
        ExecuteAsync("正在查询影像…", ct => SearchAndRenderForBboxAsync(bbox, isAutoFollow, ct));

    internal Task ExecuteRenderViaOperationSlotForTestAsync(GeoBoundingBox bbox) =>
        ExecuteAsync(
            "正在刷新预览…",
            ct => RenderPreviewCoreAsync(overrideMaxPx: null, extraNote: string.Empty, ct, preselectedScene: GetSelectedSceneOnUi(), knownBbox: bbox, ownerOp: Volatile.Read(ref _currentOperation)),
            ActiveOperationPhase.Rendering,
            GetSelectedSceneOnUi());

    internal void SelectSceneIndexForTest(int index) => _sceneCombo.SelectedIndex = index;

    internal Task CopyXyzUrlForTestAsync() => CopyXyzUrlAsync();

    internal string? RenderedSceneIdForTest => _lastRawRendered?.Scene.Id;
    internal string? RenderedXyzUrlForTest => _lastRawRendered?.XyzTileUrlTemplate;
    internal byte[]? LastDisplayPngForTest => _lastDisplayPng;
    internal string PreviewCaptionForTest => _previewCaption.Text ?? string.Empty;

    internal void SeedRenderedPreviewStateForTest(RenderedImagery rendered)
    {
        _lastRawRendered = rendered;
        _lastDisplayPng = rendered.PngBytes;
        _copyXyzButton.IsEnabled = !string.IsNullOrWhiteSpace(rendered.XyzTileUrlTemplate);
        _popoutButton.IsEnabled = true;
        _previewCaption.Text = rendered.Scene.DisplayLabel;
    }

    private ScrollViewer BuildLayout()
    {
        var header = new TextBlock
        {
            Text = "卫星影像联动预览",
            FontWeight = FontWeight.SemiBold,
            FontSize = 14,
        };

        var roiRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,6,Auto") };
        Grid.SetColumn(_roiModeCombo, 0);
        Grid.SetColumn(_readRoiButton, 2);
        roiRow.Children.Add(_roiModeCombo);
        roiRow.Children.Add(_readRoiButton);

        var roiCard = WrapCard("1. 兴趣区与主图联动", new StackPanel
        {
            Spacing = 5,
            Children = { _contextSummaryText, _autoFollowToggle, _projectToMainMapToggle, roiRow, _bboxInput, _roiMetaText },
        });

        var quickRow1 = new Grid { ColumnDefinitions = new ColumnDefinitions("*,4,*") };
        Grid.SetColumn(_quickWaybackBtn, 0);
        Grid.SetColumn(_quickEoxBtn, 2);
        quickRow1.Children.Add(_quickWaybackBtn);
        quickRow1.Children.Add(_quickEoxBtn);

        var quickRow2 = new Grid { ColumnDefinitions = new ColumnDefinitions("*,4,*") };
        Grid.SetColumn(_quickS2MosaicBtn, 0);
        Grid.SetColumn(_quickS2SwirBtn, 2);
        quickRow2.Children.Add(_quickS2MosaicBtn);
        quickRow2.Children.Add(_quickS2SwirBtn);

        var quickBar = new StackPanel
        {
            Spacing = 4,
            Children = { quickRow1, quickRow2 },
        };

        var cloudPresetRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,6,72,8,*") };
        var cloudLbl = new TextBlock { Text = "云量≤", VerticalAlignment = VerticalAlignment.Center, FontSize = 11.5 };
        Grid.SetColumn(cloudLbl, 0);
        Grid.SetColumn(_maxCloudInput, 2);
        Grid.SetColumn(_presetCombo, 4);
        cloudPresetRow.Children.Add(cloudLbl);
        cloudPresetRow.Children.Add(_maxCloudInput);
        cloudPresetRow.Children.Add(_presetCombo);

        var searchRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,6,Auto") };
        Grid.SetColumn(_searchButton, 0);
        Grid.SetColumn(_cancelButton, 2);
        searchRow.Children.Add(_searchButton);
        searchRow.Children.Add(_cancelButton);

        var queryCard = WrapCard("2. 数据源与时相", new StackPanel
        {
            Spacing = 5,
            Children =
            {
                quickBar,
                _sourceCombo,
                _cdseCredPanel,
                _standardTemporalPanel,
                _eoxYearPanel,
                cloudPresetRow,
                _waybackOptionsPanel,
                searchRow,
                _progressBar,
                _statusText,
            },
        });

        var overlayRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,8,Auto,4,Auto") };
        Grid.SetColumn(_overlayVectorToggle, 0);
        Grid.SetColumn(_overlayTargetToggle, 2);
        Grid.SetColumn(_targetMetersInput, 4);
        overlayRow.Children.Add(_overlayVectorToggle);
        overlayRow.Children.Add(_overlayTargetToggle);
        overlayRow.Children.Add(_targetMetersInput);

        var sceneRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,6,Auto") };
        Grid.SetColumn(_sceneCombo, 0);
        Grid.SetColumn(_previewButton, 2);
        sceneRow.Children.Add(_sceneCombo);
        sceneRow.Children.Add(_previewButton);

        var imgFrame = new Border
        {
            BorderThickness = new Thickness(1),
            BorderBrush = Brushes.Gray,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(3),
            MinHeight = 160,
            Child = _previewImage,
        };

        var actionRow1 = new Grid { ColumnDefinitions = new ColumnDefinitions("*,6,*") };
        Grid.SetColumn(_popoutButton, 0);
        Grid.SetColumn(_exportButton, 2);
        actionRow1.Children.Add(_popoutButton);
        actionRow1.Children.Add(_exportButton);

        var actionRow2 = new Grid { ColumnDefinitions = new ColumnDefinitions("*,6,*") };
        Grid.SetColumn(_copyXyzButton, 0);
        Grid.SetColumn(_openDirButton, 2);
        actionRow2.Children.Add(_copyXyzButton);
        actionRow2.Children.Add(_openDirButton);

        var previewCard = WrapCard("3. 预览叠加与导出", new StackPanel
        {
            Spacing = 5,
            Children = { overlayRow, sceneRow, imgFrame, _previewCaption, actionRow1, actionRow2 },
        });

        return new ScrollViewer
        {
            Content = new StackPanel
            {
                Spacing = 8,
                Margin = new Thickness(8),
                Children = { header, roiCard, queryCard, previewCard },
            },
        };
    }

    private static CalendarDatePicker CreateCompactDatePicker() =>
        new()
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            CustomDateFormatString = "yyyy-MM-dd",
            SelectedDateFormat = CalendarDatePickerFormat.Custom,
            PlaceholderText = "YYYY-MM-DD",
            FontSize = 11.5,
            Padding = new Thickness(6, 3),
        };

    private static Button MakeCompactButton(string text, bool enabled = true) =>
        new()
        {
            Content = text,
            FontSize = 11.5,
            Padding = new Thickness(4, 5),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            IsEnabled = enabled,
        };

    private static Border WrapCard(string title, Control body) =>
        new()
        {
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.FromArgb(64, 128, 128, 128)),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(7),
            Child = new StackPanel
            {
                Spacing = 5,
                Children =
                {
                    new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, FontSize = 12 },
                    body,
                },
            },
        };

    private ImagerySource SelectedSource =>
        _sourceCombo.SelectedIndex >= 0 && _sourceCombo.SelectedIndex < ImageryLabels.Sources.Count
            ? ImageryLabels.Sources[_sourceCombo.SelectedIndex].Source
            : ImagerySource.EsriWayback;

    private RenderPreset SelectedPreset =>
        _presetCombo.SelectedIndex >= 0 && _presetCombo.SelectedIndex < ImageryLabels.Presets.Count
            ? ImageryLabels.Presets[_presetCombo.SelectedIndex].Preset
            : RenderPreset.TrueColor;

    private TemporalRangePreset SelectedTemporalPreset =>
        _temporalPresetCombo.SelectedIndex >= 0 && _temporalPresetCombo.SelectedIndex < TemporalSelectionPolicy.Presets.Count
            ? TemporalSelectionPolicy.Presets[_temporalPresetCombo.SelectedIndex].Preset
            : TemporalSelectionPolicy.GetDefaultPreset(SelectedSource);

    private int? SelectedYearOption =>
        _yearCombo.SelectedIndex >= 0 && _yearCombo.SelectedIndex < _availableYears.Count
            ? _availableYears[_yearCombo.SelectedIndex]
            : (_availableYears.Count > 0 ? _availableYears[0] : null);

    private int SelectedEoxYear =>
        _eoxYearCombo.SelectedIndex >= 0 && _eoxYearCombo.SelectedIndex < _eoxYears.Count
            ? _eoxYears[_eoxYearCombo.SelectedIndex]
            : CopernicusEoxClient.MaxYear;

    private void ApplyContextSnapshot(JsonElement snapshot)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _settings = PluginSettings.FromSnapshot(snapshot);
        RefreshCdseCredentialsFromStore(populateClientIdInput: false);
        if (!_settingsInitializedFromHost && HasSettingProperties(snapshot))
        {
            _settingsInitializedFromHost = true;
            _suppressAutoPreview = true;
            try
            {
                _maxCloudInput.Value = (decimal)_settings.DefaultMaxCloud;
            }
            finally
            {
                _suppressAutoPreview = false;
            }
        }

        string layerName = ReadString(snapshot, "layer.name") ?? "（未选中活动图层）";
        string layerType = ReadString(snapshot, "layer.type") ?? "-";
        string layerPath = ReadString(snapshot, "layer.path") ?? string.Empty;
        int selCount = ReadInt(snapshot, "selection.count");
        string? hostEvent = ReadString(snapshot, "event");
        string? vpCrs = ReadString(snapshot, "viewport.crs") ?? ReadString(snapshot, "map.crs");
        if (!string.IsNullOrWhiteSpace(vpCrs))
        {
            _mainMapOverlay.SetKnownViewportCrs(vpCrs);
        }

        string layerIdentity = $"{layerName}|{layerPath}";
        bool layerChanged = _lastLayerIdentity != null &&
                            !string.Equals(_lastLayerIdentity, layerIdentity, StringComparison.Ordinal);
        if (layerChanged)
        {
            _activeBbox = null;
            _activeOverlayRings = [];
            if (_roiModeCombo.SelectedIndex != 3)
            {
                SetBboxInputText(string.Empty);
                SetRoiMeta("图层已切换，缩放主图、选中要素或点「查询并加载」自动更新。", isError: false);
            }
        }

        _lastLayerIdentity = layerIdentity;
        _contextSummaryText.Text = $"图层：{layerName} ({layerType}) | 已选：{selCount}";

        // 1. Auto-follow selection with 300ms debounce when selection IDs change (in Auto mode)
        string selSig = RoiResolver.GetSelectionSignature(snapshot);
        bool selectionChanged = _lastSelectionSignature != null &&
                                !string.Equals(_lastSelectionSignature, selSig, StringComparison.Ordinal);
        _lastSelectionSignature = selSig;

        if (selectionChanged && selCount > 0 && _autoFollowToggle.IsChecked == true && _roiModeCombo.SelectedIndex == 0)
        {
            ScheduleFollowAction("检测到选中要素变更，正在联动刷新…", AutoFollowSelectionAsync);
            return;
        }

        // 2. Layer-year auto-switching when clicking a year-tagged layer (e.g., 2017年 / 2021年 / 2025年)
        if (layerChanged &&
            _autoFollowToggle.IsChecked == true &&
            _matchAttrDateToggle.IsChecked == true &&
            RoiResolver.TryParseYearInText(layerName, out int detectedYear))
        {
            ScheduleFollowAction($"检测到 {detectedYear} 年图层，正在联动切换影像与底图…", ct => AutoFollowLayerYearAsync(detectedYear, layerName, ct));
            return;
        }

        // 3. Viewport-follow on GeoPreviewer 5.0.0 viewport.changed event
        string vpSig = ExtractViewportSignature(snapshot);
        bool viewportChanged = !string.IsNullOrEmpty(vpSig) &&
                               _lastViewportSignature != null &&
                               !string.Equals(_lastViewportSignature, vpSig, StringComparison.Ordinal);
        if (!string.IsNullOrEmpty(vpSig))
        {
            _lastViewportSignature = vpSig;
        }

        bool inViewportMode = _roiModeCombo.SelectedIndex == 1 || (_roiModeCombo.SelectedIndex == 0 && selCount == 0);
        if ((string.Equals(hostEvent, "viewport.changed", StringComparison.OrdinalIgnoreCase) || viewportChanged) &&
            _autoFollowToggle.IsChecked == true &&
            inViewportMode &&
            (_scenes.Count > 0 || _roiModeCombo.SelectedIndex == 1 || _projectToMainMapToggle.IsChecked == true))
        {
            ScheduleFollowAction("主图视口已移动，正在联动刷新预览…", AutoFollowViewportAsync);
        }
    }

    private void ScheduleFollowAction(string busyMessage, Func<CancellationToken, Task> action)
    {
        _ = _selectionFollowDebounce.ScheduleAsync(async ct =>
        {
            if (!ct.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (!ct.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
                    {
                        _ = ExecuteAsync(busyMessage, action);
                    }
                });
            }
        });
    }

    private void OnProjectToMainMapToggled()
    {
        bool enabled = _projectToMainMapToggle.IsChecked == true;
        InvalidateStreamingDiagnostics(clearShownStatus: true);
        _mainMapOverlay.SetEnabled(enabled);
        if (enabled)
        {
            if (_lastStreamingSource is { IsValid: true })
            {
                _mainMapOverlay.SetStreamingTileSource(_lastStreamingSource);
                ArmStreamingDiagnosticsOnUi(_lastStreamingSource);
            }
            else
            {
                int idx = _sceneCombo.SelectedIndex;
                if (idx >= 0 && idx < _scenes.Count)
                {
                    _mainMapOverlay.SetActiveScene(_scenes[idx]);
                }

                if (_lastRawRendered is not null &&
                    !_lastRawRendered.Scene.IsMosaic &&
                    _lastRawRendered.Scene.Source is ImagerySource.Sentinel2L2A or ImagerySource.LandsatC2L2)
                {
                    _mainMapOverlay.SetRenderedSnapshot(_lastRawRendered);
                }
            }

            SetStatus("已开启主图底图投射：当前影像将实时绘制在主地图矢量图层下方。", isError: false);
        }
        else
        {
            SetStatus("已关闭主图底图投射，恢复宿主原有底图。", isError: false);
        }
    }

    private async Task AutoFollowViewportAsync(CancellationToken ct)
    {
        long queryGen = CurrentQueryGeneration;
        RoiResolutionResult roi = await RoiResolver.ResolveViewportAsync(_context, bufferPercent: 0.0, ct);
        if (!roi.Success || ct.IsCancellationRequested || !IsQueryGenerationCurrent(queryGen))
        {
            return;
        }

        bool applied = await InvokeOnUiAsync(() =>
        {
            if (ct.IsCancellationRequested || !IsQueryGenerationCurrent(queryGen))
            {
                return false;
            }

            _activeBbox = roi.Bbox;
            _activeOverlayRings = [];
            SetBboxInputText(roi.Bbox.FormatCompact());
            SetRoiMeta(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "跟随主图视口 · 约 {0:F2} × {1:F2} km",
                    roi.Bbox.ApproximateWidthKm,
                    roi.Bbox.ApproximateHeightKm),
                isError: false);
            return true;
        });

        if (!applied || ct.IsCancellationRequested || !IsQueryGenerationCurrent(queryGen))
        {
            return;
        }

        await SearchAndRenderForBboxAsync(roi.Bbox, isAutoFollow: true, ct);
    }

    private async Task AutoFollowLayerYearAsync(int year, string layerName, CancellationToken ct)
    {
        long queryGen = CurrentQueryGeneration;

        // 1. If the user configured a year-named host basemap preset (e.g. "Wayback 2017"), switch it via basemap.set.
        var (switchedHost, hostBasemapName) = await RoiResolver.TrySwitchHostBasemapByYearAsync(_context, year, ct);
        if (ct.IsCancellationRequested || !IsQueryGenerationCurrent(queryGen))
        {
            return;
        }

        // 2. Align temporal controls with the matched layer year across sources (S2/Landsat/CDSE growing season, EOX year, Wayback range expansion).
        DateOnly today = DateOnly.FromDateTime(DateTime.UtcNow);
        bool syncedTemporal = await InvokeOnUiAsync(() =>
        {
            if (ct.IsCancellationRequested || !IsQueryGenerationCurrent(queryGen))
            {
                return false;
            }

            SyncTemporalForLayerYearOnUi(year, today);
            return true;
        });
        if (!syncedTemporal || ct.IsCancellationRequested || !IsQueryGenerationCurrent(queryGen))
        {
            return;
        }

        // 3. Resolve best ROI (prefer live viewport so zoomed-in detail stays sharp on county-wide layers).
        double bufferPct = await InvokeOnUiAsync(() => _settings.RoiBufferPercent);
        RoiResolutionResult roi = await RoiResolver.ResolveViewportAsync(_context, bufferPercent: 0.0, ct);
        if (!roi.Success)
        {
            roi = await RoiResolver.ResolveBestAvailableAsync(_context, bufferPct, ct);
        }

        if (ct.IsCancellationRequested || !IsQueryGenerationCurrent(queryGen))
        {
            return;
        }

        if (!roi.Success)
        {
            if (switchedHost)
            {
                RunOnUi(() =>
                {
                    if (IsQueryGenerationCurrent(queryGen))
                    {
                        SetStatus($"已随「{layerName}」切换主图底图至：{hostBasemapName}。", isError: false);
                    }
                });
            }

            return;
        }

        bool applied = await InvokeOnUiAsync(() =>
        {
            if (ct.IsCancellationRequested || !IsQueryGenerationCurrent(queryGen))
            {
                return false;
            }

            _activeBbox = roi.Bbox;
            _activeOverlayRings = [];
            SetBboxInputText(roi.Bbox.FormatCompact());
            string hostNote = switchedHost ? $" · 主图底图→{hostBasemapName}" : string.Empty;
            SetRoiMeta(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "年份联动 ({0}年) · 约 {1:F2} × {2:F2} km{3}",
                    year,
                    roi.Bbox.ApproximateWidthKm,
                    roi.Bbox.ApproximateHeightKm,
                    hostNote),
                isError: false);
            return true;
        });

        if (!applied || ct.IsCancellationRequested || !IsQueryGenerationCurrent(queryGen))
        {
            return;
        }

        await SearchAndRenderForBboxAsync(roi.Bbox, isAutoFollow: true, ct);
    }

    private async Task AutoFollowSelectionAsync(CancellationToken ct)
    {
        long queryGen = CurrentQueryGeneration;
        double bufferPct = await InvokeOnUiAsync(() => _settings.RoiBufferPercent);
        var (roi, rings) = await RoiResolver.ResolveSelectionWithOverlayAsync(
            _context, bufferPct, MinPointSelectionSpanMeters, ct);

        if (ct.IsCancellationRequested || !IsQueryGenerationCurrent(queryGen))
        {
            return;
        }

        if (!roi.Success)
        {
            RunOnUi(() =>
            {
                if (IsQueryGenerationCurrent(queryGen))
                {
                    SetRoiMeta($"⚠ 联动读取选中要素失败：{roi.ErrorMessage}", isError: true);
                    SetStatus($"⚠ {roi.ErrorMessage}", isError: true);
                }
            });
            return;
        }

        bool applied = await InvokeOnUiAsync(() =>
        {
            if (ct.IsCancellationRequested || !IsQueryGenerationCurrent(queryGen))
            {
                return false;
            }

            _activeBbox = roi.Bbox;
            _activeOverlayRings = rings;
            SetBboxInputText(roi.Bbox.FormatCompact());
            SetRoiMeta(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "联动选中 · {0} · 约 {1:F2} × {2:F2} km（轮廓 {3} 环）",
                    roi.SourceDescription,
                    roi.Bbox.ApproximateWidthKm,
                    roi.Bbox.ApproximateHeightKm,
                    rings.Count),
                isError: false);
            return true;
        });

        if (!applied || ct.IsCancellationRequested || !IsQueryGenerationCurrent(queryGen))
        {
            return;
        }

        await SearchAndRenderForBboxAsync(roi.Bbox, isAutoFollow: true, ct);
    }

    private void QuickSwitchSource(ImagerySource targetSource, RenderPreset targetPreset)
    {
        InvalidateInFlightQueries();
        InvalidateStreamingDiagnostics(clearShownStatus: true);
        _suppressAutoPreview = true;
        try
        {
            _sourceCombo.SelectedIndex = (int)targetSource;
            _presetCombo.SelectedIndex = (int)targetPreset;
            _loadedWaybackRange = null;
            _lastStreamingSource = null;
            _mainMapOverlay.Clear();
            DateOnly today = DateOnly.FromDateTime(DateTime.UtcNow);
            ResetTemporalControlsForSource(targetSource, today);
            UpdateSourceDependentUi();
        }
        finally
        {
            _suppressAutoPreview = false;
        }

        _ = ExecuteAsync($"正在切换至 {ImageryLabels.GetSourceName(targetSource)}…", SearchAndRenderAsync);
    }

    private void OnSourceChanged()
    {
        if (_suppressAutoPreview)
        {
            return;
        }

        InvalidateInFlightQueries();
        InvalidateStreamingDiagnostics(clearShownStatus: true);
        ImagerySource src = SelectedSource;
        DateOnly today = DateOnly.FromDateTime(DateTime.UtcNow);
        ResetTemporalControlsForSource(src, today);
        UpdateSourceDependentUi();

        _suppressAutoPreview = true;
        try
        {
            _scenes = [];
            _loadedWaybackRange = null;
            _lastStreamingSource = null;
            _mainMapOverlay.Clear();
            _sceneCombo.ItemsSource = Array.Empty<string>();
            ClearStalePreviewIfSceneMismatchOnUi(null, "已切换数据源，请点击「查询并加载」。");
            SetStatus($"已切换数据源为 {ImageryLabels.GetSourceName(src)}，请点击「查询并加载」。", isError: false);
        }
        finally
        {
            _suppressAutoPreview = false;
        }
    }

    private void OnTemporalPresetChanged()
    {
        if (_suppressTemporalEvents)
        {
            return;
        }

        InvalidateInFlightQueries();
        InvalidateStreamingDiagnostics(clearShownStatus: true);
        ImagerySource src = SelectedSource;
        TemporalRangePreset preset = SelectedTemporalPreset;
        UpdateSourceDependentUi();

        if (!TemporalSelectionPolicy.IsCustomRange(preset))
        {
            DateOnly today = DateOnly.FromDateTime(DateTime.UtcNow);
            (DateOnly start, DateOnly end) = TemporalSelectionPolicy.ResolvePresetDateRange(src, preset, SelectedYearOption, today);
            SetCustomPickersSilently(start, end);
        }
        else if (!_customStartDatePicker.SelectedDate.HasValue && string.IsNullOrWhiteSpace(_customStartDatePicker.Text))
        {
            DateOnly today = DateOnly.FromDateTime(DateTime.UtcNow);
            (DateOnly start, DateOnly end) = TemporalSelectionPolicy.ResolvePresetDateRange(
                src, TemporalSelectionPolicy.GetDefaultPreset(src), SelectedYearOption, today);
            SetCustomPickersSilently(start, end);
        }
    }

    private void OnYearComboChanged()
    {
        if (_suppressTemporalEvents)
        {
            return;
        }

        InvalidateInFlightQueries();
        InvalidateStreamingDiagnostics(clearShownStatus: true);
        TemporalRangePreset preset = SelectedTemporalPreset;
        if (TemporalSelectionPolicy.RequiresYearPicker(preset))
        {
            DateOnly today = DateOnly.FromDateTime(DateTime.UtcNow);
            (DateOnly start, DateOnly end) = TemporalSelectionPolicy.ResolvePresetDateRange(SelectedSource, preset, SelectedYearOption, today);
            SetCustomPickersSilently(start, end);
        }
    }

    private void OnEoxYearChanged()
    {
        if (_suppressTemporalEvents || SelectedSource != ImagerySource.CopernicusCloudless)
        {
            return;
        }

        InvalidateInFlightQueries();
        InvalidateStreamingDiagnostics(clearShownStatus: true);
        int targetYear = SelectedEoxYear;
        (DateOnly start, DateOnly end) = TemporalSelectionPolicy.ResolveEoxTargetYearRange(targetYear);
        IReadOnlyList<ImageryScene> eoxScenes = CopernicusEoxClient.FilterCatalogByDateRange(start, end);
        if (eoxScenes.Count == 0)
        {
            return;
        }

        ImageryScene picked = eoxScenes[0];
        string template = string.IsNullOrWhiteSpace(picked.TileUrlTemplate)
            ? CopernicusEoxClient.BuildTileUrlTemplate(targetYear)
            : picked.TileUrlTemplate;
        var streamSource = new StreamingTileSource(
            StreamKey: $"eox:{targetYear}",
            MinZoom: CopernicusEoxClient.MinZoomLevel,
            MaxZoom: CopernicusEoxClient.MaxZoomLevel,
            UrlTemplate: template);

        _suppressAutoPreview = true;
        try
        {
            _scenes = eoxScenes;
            _sceneCombo.ItemsSource = eoxScenes.Select(s => s.DisplayLabel).ToList();
            _sceneCombo.SelectedIndex = 0;
            ClearStalePreviewIfSceneMismatchOnUi(picked, $"正在切换 {picked.DisplayLabel} 预览…");
            _lastStreamingSource = streamSource;
            _mainMapOverlay.SetActiveScene(picked);
            _mainMapOverlay.SetStreamingTileSource(streamSource);
            ArmStreamingDiagnosticsOnUi(streamSource);
        }
        finally
        {
            _suppressAutoPreview = false;
        }

        SetStatus($"已切换哥白尼 S2 年度无云至 {targetYear} 年。", isError: false);
        if (_activeBbox.HasValue || _lastRawRendered is not null)
        {
            ScheduleDebouncedPreview();
        }
    }

    private void ResetTemporalControlsForSource(ImagerySource source, DateOnly today)
    {
        _customStartValidation.Clear();
        _customEndValidation.Clear();
        _suppressTemporalEvents = true;
        try
        {
            if (TemporalSelectionPolicy.UsesDirectYearMode(source))
            {
                int prevYear = SelectedEoxYear;
                _eoxYears = TemporalSelectionPolicy.GetAvailableYears(ImagerySource.CopernicusCloudless, today);
                _eoxYearCombo.ItemsSource = _eoxYears.Select(y => $"{y} 年").ToList();
                int idx = FindIntIndex(_eoxYears, CopernicusEoxClient.ClampYear(prevYear));
                _eoxYearCombo.SelectedIndex = idx >= 0 ? idx : 0;
            }
            else
            {
                _availableYears = TemporalSelectionPolicy.GetAvailableYears(source, today);
                _yearCombo.ItemsSource = _availableYears.Select(y => $"{y} 年").ToList();
                _yearCombo.SelectedIndex = _availableYears.Count > 0 ? 0 : -1;

                TemporalRangePreset defaultPreset = TemporalSelectionPolicy.GetDefaultPreset(source);
                _temporalPresetCombo.SelectedIndex = TemporalSelectionPolicy.IndexOfPreset(defaultPreset);

                (DateOnly start, DateOnly end) = TemporalSelectionPolicy.ResolvePresetDateRange(source, defaultPreset, SelectedYearOption, today);
                SetPickerDate(_customStartDatePicker, _customStartValidation, start);
                SetPickerDate(_customEndDatePicker, _customEndValidation, end);
            }
        }
        finally
        {
            _suppressTemporalEvents = false;
        }
    }

    private void ApplyTemporalUiSyncStateOnUi(TemporalUiSyncState state, DateOnly today)
    {
        _customStartValidation.Clear();
        _customEndValidation.Clear();
        _suppressTemporalEvents = true;
        try
        {
            if (TemporalSelectionPolicy.UsesDirectYearMode(state.Source))
            {
                int targetYear = CopernicusEoxClient.ClampYear(state.SelectedYear ?? state.EndDate.Year);
                if (_eoxYears.Count == 0)
                {
                    _eoxYears = TemporalSelectionPolicy.GetAvailableYears(ImagerySource.CopernicusCloudless, today);
                    _eoxYearCombo.ItemsSource = _eoxYears.Select(y => $"{y} 年").ToList();
                }

                int idx = FindIntIndex(_eoxYears, targetYear);
                if (idx >= 0)
                {
                    _eoxYearCombo.SelectedIndex = idx;
                }
            }
            else
            {
                IReadOnlyList<int> expectedYears = TemporalSelectionPolicy.GetAvailableYears(state.Source, today);
                if (_availableYears.Count != expectedYears.Count ||
                    (_availableYears.Count > 0 && (_availableYears[0] != expectedYears[0] || _availableYears[^1] != expectedYears[^1])))
                {
                    _availableYears = expectedYears;
                    _yearCombo.ItemsSource = _availableYears.Select(y => $"{y} 年").ToList();
                }

                _temporalPresetCombo.SelectedIndex = TemporalSelectionPolicy.IndexOfPreset(state.Preset);

                if (state.SelectedYear.HasValue)
                {
                    int clamped = TemporalSelectionPolicy.ClampYearForSource(state.Source, state.SelectedYear.Value, today);
                    int yearIdx = FindIntIndex(_availableYears, clamped);
                    if (yearIdx >= 0)
                    {
                        _yearCombo.SelectedIndex = yearIdx;
                    }
                }

                SetPickerDate(_customStartDatePicker, _customStartValidation, state.StartDate);
                SetPickerDate(_customEndDatePicker, _customEndValidation, state.EndDate);
            }
        }
        finally
        {
            _suppressTemporalEvents = false;
        }

        UpdateSourceDependentUi();
    }

    private void SetCustomPickersSilently(DateOnly start, DateOnly end)
    {
        _customStartValidation.Clear();
        _customEndValidation.Clear();
        bool prev = _suppressTemporalEvents;
        _suppressTemporalEvents = true;
        try
        {
            SetPickerDate(_customStartDatePicker, _customStartValidation, start);
            SetPickerDate(_customEndDatePicker, _customEndValidation, end);
        }
        finally
        {
            _suppressTemporalEvents = prev;
        }
    }

    internal void SyncTemporalForLayerYearOnUi(int year, DateOnly today)
    {
        ImagerySource src = SelectedSource;
        TemporalRangePreset curPreset = SelectedTemporalPreset;
        int? curYear = SelectedYearOption;
        bool hasValidRange = TryResolveActiveDateRange(src, today, out DateOnly curStart, out DateOnly curEnd, out _);
        if (!hasValidRange)
        {
            // Force resync when the current custom range is empty/invalid so Wayback never stays stuck on invalid CustomRange.
            curStart = DateOnly.MaxValue;
            curEnd = DateOnly.MinValue;
        }

        TemporalUiSyncState syncState = TemporalSelectionPolicy.BuildStateForAutoMatchedYear(
            src, year, curPreset, curYear, curStart, curEnd, today);
        if (syncState.RequiresUiSync)
        {
            ApplyTemporalUiSyncStateOnUi(syncState, today);
        }
    }

    private static void SetPickerDate(CalendarDatePicker picker, DatePickerValidationTracker tracker, DateOnly date)
    {
        // Only assign SelectedDate (not Text): setting CalendarDatePicker.Text before its template is applied
        // triggers Avalonia Calendar.IsValidDateSelection(null, ...) and throws NullReferenceException.
        // If SelectedDate already equals dt but displayed Text is stale/invalid/cleared, toggle through null
        // so Avalonia refreshes formatted Text without touching picker.Text directly.
        tracker.BeginProgrammaticDate(date);
        DateTime dt = date.ToDateTime(TimeOnly.MinValue);
        string expected = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (picker.SelectedDate == dt &&
            picker.Text is not null &&
            !string.Equals(picker.Text.Trim(), expected, StringComparison.Ordinal))
        {
            picker.SelectedDate = null;
        }

        picker.SelectedDate = dt;
    }

    private static int FindIntIndex(IReadOnlyList<int> items, int value)
    {
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] == value)
            {
                return i;
            }
        }

        return -1;
    }

    private bool TryResolveActiveDateRange(
        ImagerySource source,
        DateOnly today,
        out DateOnly startDate,
        out DateOnly endDate,
        out string? error)
    {
        error = null;
        if (TemporalSelectionPolicy.UsesDirectYearMode(source))
        {
            (startDate, endDate) = TemporalSelectionPolicy.ResolveEoxTargetYearRange(SelectedEoxYear);
            return true;
        }

        TemporalRangePreset preset = SelectedTemporalPreset;
        if (TemporalSelectionPolicy.IsCustomRange(preset))
        {
            if (_customStartValidation.InvalidText is not null)
            {
                startDate = default;
                endDate = default;
                error = $"开始日期格式无效（\"{_customStartValidation.InvalidText}\"），请使用 YYYY-MM-DD。";
                return false;
            }

            bool resolved = TemporalSelectionPolicy.TryResolveCustomDateRange(
                _customStartDatePicker.SelectedDate,
                _customStartValidation.GetEffectiveRawText(),
                _customEndDatePicker.SelectedDate,
                _customEndValidation.GetEffectiveRawText(),
                out startDate,
                out endDate,
                out error);

            if (resolved && _customEndValidation.InvalidText is not null)
            {
                startDate = default;
                endDate = default;
                error = $"结束日期格式无效（\"{_customEndValidation.InvalidText}\"），请使用 YYYY-MM-DD。";
                return false;
            }

            return resolved;
        }

        (startDate, endDate) = TemporalSelectionPolicy.ResolvePresetDateRange(source, preset, SelectedYearOption, today);
        return true;
    }

    private void SetWaybackLockToggleSilently(bool isChecked)
    {
        bool prev = _suppressLockReleaseEvent;
        _suppressLockReleaseEvent = true;
        try
        {
            _lockReleaseToggle.IsChecked = isChecked;
        }
        finally
        {
            _suppressLockReleaseEvent = prev;
        }
    }

    private void OnLockReleaseToggled()
    {
        if (_suppressLockReleaseEvent)
        {
            return;
        }

        ImageryScene? currentSelected = GetSelectedSceneOnUi();
        ActiveOperationState? activeOp = Volatile.Read(ref _currentOperation);
        bool isRenderingCurrentWaybackScene =
            currentSelected is { Source: ImagerySource.EsriWayback } &&
            activeOp is { Phase: ActiveOperationPhase.Rendering } &&
            IsSameImageryScene(activeOp.RenderScene, currentSelected);
        bool isPendingCurrentWaybackPreview =
            currentSelected is { Source: ImagerySource.EsriWayback } &&
            activeOp is null &&
            IsSameImageryScene(Volatile.Read(ref _pendingPreviewScene), currentSelected);

        if (isRenderingCurrentWaybackScene || isPendingCurrentWaybackPreview)
        {
            // Keep the already-selected scene's active or debounced preview render alive so locking
            // it mid-render does not strand the UI without a preview or with disabled buttons.
            _selectionFollowDebounce.Cancel();
        }
        else
        {
            InvalidateInFlightQueries();
        }

        if (_lockReleaseToggle.IsChecked == true)
        {
            if (currentSelected is { Source: ImagerySource.EsriWayback })
            {
                _lockedWaybackRelease = currentSelected.ReleaseNumber;
                SetStatus($"已锁定 Wayback 期次 #{_lockedWaybackRelease}（切换要素时不漂移）。", isError: false);
            }
            else
            {
                _lockedWaybackRelease = null;
            }
        }
        else
        {
            _lockedWaybackRelease = null;
        }
    }

    private void OnSceneComboChanged()
    {
        if (_suppressAutoPreview)
        {
            return;
        }

        InvalidateInFlightQueries();
        InvalidateStreamingDiagnostics(clearShownStatus: true);

        int idx = _sceneCombo.SelectedIndex;
        if (idx >= 0 && idx < _scenes.Count)
        {
            ImageryScene picked = _scenes[idx];
            ClearStalePreviewIfSceneMismatchOnUi(picked, $"正在加载 {picked.DisplayLabel} 预览…");
            if (!picked.IsMosaic && picked.Source is ImagerySource.Sentinel2L2A or ImagerySource.LandsatC2L2)
            {
                _lastStreamingSource = null;
            }

            _mainMapOverlay.SetActiveScene(picked);
            if (_lockReleaseToggle.IsChecked == true && picked.Source == ImagerySource.EsriWayback)
            {
                _lockedWaybackRelease = picked.ReleaseNumber;
            }
            else if (picked.Source == ImagerySource.CopernicusCloudless)
            {
                int pickedYear = CopernicusEoxClient.ClampYear(picked.ReleaseNumber ?? picked.AcquiredUtc.Year);
                int eoxIdx = FindIntIndex(_eoxYears, pickedYear);
                if (eoxIdx >= 0 && _eoxYearCombo.SelectedIndex != eoxIdx)
                {
                    _suppressTemporalEvents = true;
                    try
                    {
                        _eoxYearCombo.SelectedIndex = eoxIdx;
                    }
                    finally
                    {
                        _suppressTemporalEvents = false;
                    }
                }
            }
        }

        ScheduleDebouncedPreview();
    }

    private void UpdateSourceDependentUi()
    {
        ImagerySource src = SelectedSource;
        bool isWayback = src == ImagerySource.EsriWayback;
        bool isEox = TemporalSelectionPolicy.UsesDirectYearMode(src);
        bool isCdse = src == ImagerySource.CopernicusCdse;
        TemporalRangePreset preset = SelectedTemporalPreset;

        _standardTemporalPanel.IsVisible = !isEox;
        _eoxYearPanel.IsVisible = isEox;
        _yearCombo.IsVisible = !isEox && TemporalSelectionPolicy.RequiresYearPicker(preset);
        _customDatePanel.IsVisible = !isEox && TemporalSelectionPolicy.IsCustomRange(preset);

        _maxCloudInput.IsEnabled = !isWayback && !isEox;
        _presetCombo.IsEnabled = !isWayback && !isEox;
        _lockReleaseToggle.IsVisible = isWayback;
        _waybackOptionsPanel.IsVisible = true;
        _cdseCredPanel.IsVisible = isCdse;
        if (isCdse)
        {
            RefreshCdseCredentialsFromStore(populateClientIdInput: false);
        }
    }

    private void RefreshCdseCredentialsFromStore(bool populateClientIdInput)
    {
        CdseCredentialResolution resolved = CdseCredentialStore.Resolve(_cdseCredFilePath, _settings);
        _service.SetCdseCredentials(resolved.Credentials);

        if (resolved.Credentials.IsConfigured)
        {
            string masked = CdseCredentials.MaskClientId(resolved.Credentials.ClientId);
            _cdseStatusText.Text = $"凭据状态：已配置（来源：{resolved.SourceLabel}，Client ID: {masked}）";
            if (populateClientIdInput && string.IsNullOrWhiteSpace(_cdseClientIdInput.Text) && resolved.SourceLabel == "私有文件")
            {
                _cdseClientIdInput.Text = resolved.Credentials.ClientId;
            }
        }
        else
        {
            _cdseStatusText.Text = "凭据状态：未配置（可免费申请，或直接使用免登录 EOX / Sentinel-2 L2A）。";
        }
    }

    private async Task SaveAndVerifyCdseCredentialsAsync(CancellationToken ct)
    {
        var (clientIdRaw, secretRaw) = await Dispatcher.UIThread.InvokeAsync(() =>
            ((_cdseClientIdInput.Text ?? string.Empty).Trim(), (_cdseClientSecretInput.Text ?? string.Empty).Trim()));

        if (string.IsNullOrWhiteSpace(clientIdRaw))
        {
            RunOnUi(() => SetStatus("⚠ 请输入哥白尼 CDSE Client ID。", isError: true));
            return;
        }

        string effectiveSecret = secretRaw;
        if (string.IsNullOrWhiteSpace(effectiveSecret))
        {
            CdseCredentials existing = _service.GetCdseCredentials();
            if (existing.IsConfigured && string.Equals(existing.ClientId.Trim(), clientIdRaw, StringComparison.Ordinal))
            {
                effectiveSecret = existing.ClientSecret;
            }
        }

        if (string.IsNullOrWhiteSpace(effectiveSecret))
        {
            RunOnUi(() => SetStatus("⚠ 请输入哥白尼 CDSE Client Secret。", isError: true));
            return;
        }

        var creds = new CdseCredentials(clientIdRaw, effectiveSecret);
        await Task.Run(() => CdseCredentialStore.SavePrivateFile(_cdseCredFilePath, creds), ct).ConfigureAwait(false);
        _service.SetCdseCredentials(creds);
        RunOnUi(() => RefreshCdseCredentialsFromStore(populateClientIdInput: false));

        var (ok, msg) = await _service.ValidateCdseCredentialsAsync(creds, ct).ConfigureAwait(false);
        RunOnUi(() =>
        {
            _cdseClientSecretInput.Text = string.Empty;
            if (ok)
            {
                _mainMapOverlay.ClearFailedTiles();
                _cdseStatusText.Text = $"凭据状态：已保存并验证通过（Client ID: {CdseCredentials.MaskClientId(clientIdRaw)}）";
                SetStatus(msg, isError: false);
            }
            else
            {
                _cdseStatusText.Text = "凭据状态：已保存但验证未通过，请核对 Client ID / Secret 或网络。";
                SetStatus($"⚠ {msg}", isError: true);
            }
        });
    }

    private void ClearCdseCredentials()
    {
        InvalidateInFlightQueries();
        InvalidateStreamingDiagnostics(clearShownStatus: true);
        CdseCredentialStore.ClearPrivateFile(_cdseCredFilePath);
        _cdseClientIdInput.Text = string.Empty;
        _cdseClientSecretInput.Text = string.Empty;
        RefreshCdseCredentialsFromStore(populateClientIdInput: false);
        _mainMapOverlay.ClearFailedTiles();
        if (SelectedSource == ImagerySource.CopernicusCdse && !_service.GetCdseCredentials().IsConfigured)
        {
            _lastStreamingSource = null;
            _mainMapOverlay.SetStreamingTileSource(null);
        }

        SetStatus("已清除本地保存的哥白尼 CDSE 凭据。", isError: false);
    }

    private void OpenCdseDashboardGuide()
    {
        _ = Task.Run(() =>
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = CopernicusCdseClient.DashboardSettingsUrl,
                    UseShellExecute = true,
                });
            }
            catch (Exception ex)
            {
                RunOnUi(() => SetStatus($"⚠ 无法打开申请页，请手动访问 {CopernicusCdseClient.DashboardSettingsUrl}（{ex.Message}）", isError: true));
            }
        });
    }

    private void OnRoiModeChanged()
    {
        if (_roiModeCombo.SelectedIndex != 3)
        {
            _activeBbox = null;
            SetRoiMeta("点「读取范围」或选中要素自动更新范围。", isError: false);
        }
        else
        {
            SetRoiMeta("手动模式：输入 minLon, minLat, maxLon, maxLat（WGS84）。", isError: false);
        }
    }

    private async Task ReadRoiAsync(CancellationToken ct)
    {
        var (modeIdx, manualText, bufferPct) = await Dispatcher.UIThread.InvokeAsync(() =>
            (_roiModeCombo.SelectedIndex, _bboxInput.Text, _roiModeCombo.SelectedIndex == 3 ? 0.0 : _settings.RoiBufferPercent));

        RoiResolutionResult result;
        IReadOnlyList<VectorOverlayRenderer.OverlayRing> rings = [];

        if (modeIdx == 0 && RoiResolver.ExtractSelectionIds(_context.Snapshot).Count > 0)
        {
            (result, rings) = await RoiResolver.ResolveSelectionWithOverlayAsync(_context, bufferPct, MinPointSelectionSpanMeters, ct);
            if (!result.Success)
            {
                result = await RoiResolver.ResolveViewportAsync(_context, bufferPercent: 0.0, ct);
                if (!result.Success)
                {
                    result = await RoiResolver.ResolveBestAvailableAsync(_context, bufferPct, ct);
                }

                rings = [];
            }
        }
        else if (modeIdx == 0)
        {
            result = await RoiResolver.ResolveViewportAsync(_context, bufferPercent: 0.0, ct);
            if (!result.Success)
            {
                result = await RoiResolver.ResolveBestAvailableAsync(_context, bufferPct, ct);
            }
        }
        else if (modeIdx == 1)
        {
            result = await RoiResolver.ResolveViewportAsync(_context, bufferPercent: 0.0, ct);
        }
        else if (modeIdx == 2)
        {
            result = await RoiResolver.ResolveFromHostAsync(_context, RoiMode.CurrentLayer, manualText, bufferPct, ct);
        }
        else
        {
            result = await RoiResolver.ResolveFromHostAsync(_context, RoiMode.ManualBox, manualText, 0.0, ct);
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            if (!result.Success)
            {
                _activeBbox = null;
                _activeOverlayRings = [];
                if (modeIdx != 3)
                {
                    SetBboxInputText(string.Empty);
                }

                string err = result.ErrorMessage ?? "无法读取范围。";
                SetRoiMeta($"⚠ {err}", isError: true);
                SetStatus($"⚠ {err}", isError: true);
                return;
            }

            _activeBbox = result.Bbox;
            _activeOverlayRings = rings;
            SetBboxInputText(result.Bbox.FormatCompact());
            string ringPart = rings.Count > 0 ? $" · 轮廓 {rings.Count} 环" : string.Empty;
            SetRoiMeta(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "{0} · 约 {1:F2} × {2:F2} km{3}",
                    result.SourceDescription,
                    result.Bbox.ApproximateWidthKm,
                    result.Bbox.ApproximateHeightKm,
                    ringPart),
                isError: false);
            SetStatus($"范围已更新：{result.SourceDescription}。", isError: false);
        });
    }

    private async Task<GeoBoundingBox?> EnsureValidBboxOnUiAsync(CancellationToken ct)
    {
        var (rawText, modeIdx, cachedBbox) = await InvokeOnUiAsync(() =>
            (_bboxInput.Text, _roiModeCombo.SelectedIndex, _activeBbox));

        if (modeIdx == 3)
        {
            RoiResolutionResult parsed = RoiResolver.ParseManualBbox(rawText);
            if (parsed.Success)
            {
                _activeBbox = parsed.Bbox;
                return parsed.Bbox;
            }

            RunOnUi(() => SetStatus($"⚠ {parsed.ErrorMessage}", isError: true));
            return null;
        }

        if (cachedBbox.HasValue && !string.IsNullOrWhiteSpace(rawText))
        {
            RoiResolutionResult parsed = RoiResolver.ParseManualBbox(rawText);
            if (parsed.Success)
            {
                return parsed.Bbox;
            }
        }

        await ReadRoiAsync(ct);
        return await InvokeOnUiAsync(() => _activeBbox);
    }

    private async Task SearchAndRenderAsync(CancellationToken ct)
    {
        _mainMapOverlay.ClearFailedTiles();
        DateOnly today = DateOnly.FromDateTime(DateTime.UtcNow);
        var (queryGen, dateValid, dateErr) = await InvokeOnUiAsync(() =>
        {
            long gen = CurrentQueryGeneration;
            bool ok = TryResolveActiveDateRange(SelectedSource, today, out _, out _, out string? err);
            return (gen, ok, err);
        });
        if (!dateValid)
        {
            await InvokeOnUiAsync(() =>
            {
                if (IsQueryGenerationCurrent(queryGen))
                {
                    SetStatus($"⚠ {dateErr}", isError: true);
                }
            });
            return;
        }

        GeoBoundingBox? bbox = await EnsureValidBboxOnUiAsync(ct);
        if (!bbox.HasValue || ct.IsCancellationRequested || !IsQueryGenerationCurrent(queryGen))
        {
            return;
        }

        await SearchAndRenderForBboxAsync(bbox.Value, isAutoFollow: false, ct);
    }

    private async Task SearchAndRenderForBboxAsync(GeoBoundingBox bbox, bool isAutoFollow, CancellationToken ct)
    {
        long queryGen = CurrentQueryGeneration;
        ActiveOperationState? opState = Volatile.Read(ref _currentOperation);
        var (found, dateMatchNote) = await SearchAndSyncScenesForBboxAsync(bbox, isAutoFollow, ct, opState);
        if (found.Count > 0 && !ct.IsCancellationRequested && IsQueryGenerationCurrent(queryGen))
        {
            ImageryScene? preselected = await InvokeOnUiAsync(GetSelectedSceneOnUi);
            await RenderPreviewCoreAsync(overrideMaxPx: null, extraNote: dateMatchNote, ct, preselectedScene: preselected, knownBbox: bbox, ownerOp: opState);
        }
    }

    private async Task<(IReadOnlyList<ImageryScene> Found, string DateMatchNote)> SearchAndSyncScenesForBboxAsync(
        GeoBoundingBox bbox,
        bool isAutoFollow,
        CancellationToken ct,
        ActiveOperationState? ownerOp = null)
    {
        InvalidateStreamingDiagnostics(clearShownStatus: false);
        bool ownsStandaloneOp = ownerOp is null && Volatile.Read(ref _currentOperation) is null;
        ActiveOperationState? activeOp = ownerOp ?? (ownsStandaloneOp ? new ActiveOperationState(ActiveOperationPhase.Searching) : Volatile.Read(ref _currentOperation));
        if (ownsStandaloneOp && activeOp is not null)
        {
            Volatile.Write(ref _currentOperation, activeOp);
        }
        else
        {
            activeOp?.SetPhase(ActiveOperationPhase.Searching, null);
        }

        try
        {
            return await SearchAndSyncScenesForBboxCoreAsync(bbox, isAutoFollow, ct);
        }
        finally
        {
            if (ownsStandaloneOp && activeOp is not null)
            {
                Interlocked.CompareExchange(ref _currentOperation, null, activeOp);
            }
        }
    }

    private async Task<(IReadOnlyList<ImageryScene> Found, string DateMatchNote)> SearchAndSyncScenesForBboxCoreAsync(
        GeoBoundingBox bbox,
        bool isAutoFollow,
        CancellationToken ct)
    {
        DateOnly today = DateOnly.FromDateTime(DateTime.UtcNow);
        var (queryGen, source, currentPreset, currentYear, dateValid, startDate, endDate, dateErr, maxCloud, lockRelease, matchAttrDate, dateField, lockedReleaseNum, existingScenes, loadedWaybackRange) =
            await InvokeOnUiAsync(() =>
            {
                long gen = CurrentQueryGeneration;
                ImagerySource src = SelectedSource;
                TemporalRangePreset preset = SelectedTemporalPreset;
                int? selYear = SelectedYearOption;
                bool ok = TryResolveActiveDateRange(src, today, out DateOnly s, out DateOnly e, out string? err);
                return (
                    gen,
                    src,
                    preset,
                    selYear,
                    ok,
                    s,
                    e,
                    err,
                    (double)(_maxCloudInput.Value ?? (decimal)_settings.DefaultMaxCloud),
                    _lockReleaseToggle.IsChecked == true,
                    _matchAttrDateToggle.IsChecked == true,
                    _dateFieldInput.Text,
                    _lockedWaybackRelease,
                    _scenes,
                    _loadedWaybackRange);
            });

        if (ct.IsCancellationRequested || !IsQueryGenerationCurrent(queryGen))
        {
            return ([], string.Empty);
        }

        // Always validate active temporal range and custom dates BEFORE checking CDSE credentials.
        if (!dateValid)
        {
            await InvokeOnUiAsync(() =>
            {
                if (IsQueryGenerationCurrent(queryGen))
                {
                    SetStatus($"⚠ {dateErr}", isError: true);
                }
            });
            return ([], string.Empty);
        }

        if (source == ImagerySource.CopernicusCdse)
        {
            bool stillCurrent = await InvokeOnUiAsync(() =>
            {
                if (ct.IsCancellationRequested || !IsQueryGenerationCurrent(queryGen))
                {
                    return false;
                }

                RefreshCdseCredentialsFromStore(populateClientIdInput: false);
                return true;
            });
            if (!stillCurrent)
            {
                return ([], string.Empty);
            }

            if (!_service.GetCdseCredentials().IsConfigured)
            {
                await InvokeOnUiAsync(() =>
                {
                    if (!IsQueryGenerationCurrent(queryGen))
                    {
                        return;
                    }

                    _lastStreamingSource = null;
                    _mainMapOverlay.SetStreamingTileSource(null);
                    SetStatus(CdseNotConfiguredException.DefaultGuidanceMessage, isError: true);
                });
                return ([], string.Empty);
            }
        }

        // Resolve target attribute date or layer year across ALL sources when auto-match is enabled.
        RoiResolver.TargetDateMatch dateMatch = default;
        if (matchAttrDate && !(source == ImagerySource.EsriWayback && lockRelease && lockedReleaseNum.HasValue))
        {
            dateMatch = await RoiResolver.TryResolveTargetDateAsync(_context, dateField, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || !IsQueryGenerationCurrent(queryGen))
            {
                return ([], string.Empty);
            }
        }

        string dateMatchNote = string.Empty;
        if (dateMatch.Found)
        {
            TemporalUiSyncState syncState = dateMatch.IsYearOnly
                ? TemporalSelectionPolicy.BuildStateForAutoMatchedYear(
                    source,
                    dateMatch.Year ?? dateMatch.Date.Year,
                    currentPreset,
                    currentYear,
                    startDate,
                    endDate,
                    today)
                : TemporalSelectionPolicy.BuildStateForAutoMatchedExactDate(
                    source,
                    dateMatch.Date,
                    currentPreset,
                    currentYear,
                    startDate,
                    endDate,
                    today);

            startDate = syncState.StartDate;
            endDate = syncState.EndDate;
            if (syncState.RequiresUiSync)
            {
                bool synced = await InvokeOnUiAsync(() =>
                {
                    if (ct.IsCancellationRequested || !IsQueryGenerationCurrent(queryGen))
                    {
                        return false;
                    }

                    ApplyTemporalUiSyncStateOnUi(syncState, today);
                    return true;
                });
                if (!synced)
                {
                    return ([], string.Empty);
                }
            }

            if (source is ImagerySource.Sentinel2L2A or ImagerySource.LandsatC2L2 or ImagerySource.CopernicusCdse)
            {
                if (dateMatch.IsYearOnly)
                {
                    int targetYear = dateMatch.Year ?? dateMatch.Date.Year;
                    int effectiveYear = syncState.SelectedYear ?? targetYear;
                    dateMatchNote = effectiveYear == targetYear
                        ? $"（按{dateMatch.MatchedSource} {targetYear}年生长季自动匹配 {startDate:yyyy-MM-dd}~{endDate:yyyy-MM-dd}）"
                        : $"（按{dateMatch.MatchedSource} {targetYear}年自动夹紧至 {effectiveYear}年生长季 {startDate:yyyy-MM-dd}~{endDate:yyyy-MM-dd}）";
                }
                else
                {
                    dateMatchNote = $"（按 {dateMatch.MatchedSource}={dateMatch.Date:yyyy-MM-dd} 自动匹配 ±45天窗口）";
                }
            }
        }

        if (ct.IsCancellationRequested || !IsQueryGenerationCurrent(queryGen))
        {
            return ([], string.Empty);
        }

        // For Wayback auto-follow, reuse already-loaded release catalog ONLY when the active date range is unchanged.
        IReadOnlyList<ImageryScene> found;
        if (source == ImagerySource.EsriWayback &&
            isAutoFollow &&
            existingScenes.Count > 0 &&
            existingScenes[0].Source == ImagerySource.EsriWayback &&
            loadedWaybackRange == (startDate, endDate))
        {
            found = existingScenes;
        }
        else
        {
            found = await _service.SearchScenesAsync(source, bbox, startDate, endDate, maxCloud, limit: 24, ct);
            if (ct.IsCancellationRequested || !IsQueryGenerationCurrent(queryGen))
            {
                return ([], string.Empty);
            }
        }

        int nonWaybackPickedIndex = 0;
        if (found.Count > 0 && source == ImagerySource.CopernicusCloudless && dateMatch.Found)
        {
            int targetYear = dateMatch.Year ?? dateMatch.Date.Year;
            int clampedYear = CopernicusEoxClient.ClampYear(targetYear);
            int matchedIdx = CopernicusEoxClient.FindMatchingYearIndex(found, clampedYear);
            if (matchedIdx >= 0)
            {
                nonWaybackPickedIndex = matchedIdx;
                dateMatchNote = clampedYear == targetYear
                    ? $"（按{dateMatch.MatchedSource} {targetYear}年自动匹配）"
                    : $"（按{dateMatch.MatchedSource} {targetYear}年自动夹紧至 {clampedYear}年）";
            }
        }

        string effectiveDateMatchNote = dateMatchNote;
        bool applied = await InvokeOnUiAsync(() =>
        {
            if (ct.IsCancellationRequested || !IsQueryGenerationCurrent(queryGen))
            {
                return false;
            }

            int pickedIndex = nonWaybackPickedIndex;
            bool unlockWaybackDueToFilter = false;
            int? excludedLockedRelease = null;
            string commitDateMatchNote = dateMatchNote;

            if (source == ImagerySource.EsriWayback)
            {
                bool currentLockRelease = _lockReleaseToggle.IsChecked == true;
                int? currentLockedReleaseNum = _lockedWaybackRelease;
                if (found.Count > 0)
                {
                    if (currentLockRelease && currentLockedReleaseNum.HasValue)
                    {
                        int foundLocked = FindReleaseIndex(found, currentLockedReleaseNum.Value);
                        if (foundLocked >= 0)
                        {
                            pickedIndex = foundLocked;
                            commitDateMatchNote = $"（已锁定期次 #{currentLockedReleaseNum.Value}）";
                        }
                        else
                        {
                            pickedIndex = 0;
                            unlockWaybackDueToFilter = true;
                            excludedLockedRelease = currentLockedReleaseNum.Value;
                            commitDateMatchNote = $"（原锁定期次 #{currentLockedReleaseNum.Value} 不在当前时间范围内，已自动解除锁定）";
                        }
                    }
                    else if (dateMatch.Found)
                    {
                        pickedIndex = FindClosestDateIndex(found, dateMatch.Date);
                        commitDateMatchNote = dateMatch.IsYearOnly && dateMatch.Year.HasValue
                            ? $"（按{dateMatch.MatchedSource} {dateMatch.Year}年自动匹配）"
                            : $"（按 {dateMatch.MatchedSource}={dateMatch.Date:yyyy-MM-dd} 自动匹配）";
                    }
                }
                else if (currentLockRelease)
                {
                    unlockWaybackDueToFilter = true;
                    excludedLockedRelease = currentLockedReleaseNum;
                }

                _loadedWaybackRange = (startDate, endDate);
            }

            effectiveDateMatchNote = commitDateMatchNote;

            _suppressAutoPreview = true;
            try
            {
                if (unlockWaybackDueToFilter)
                {
                    _lockedWaybackRelease = null;
                    SetWaybackLockToggleSilently(false);
                    _lastStreamingSource = null;
                }

                bool listChanged = !ReferenceEquals(_scenes, found);
                _scenes = found;
                if (listChanged)
                {
                    _sceneCombo.ItemsSource = found.Select(s => s.DisplayLabel).ToList();
                }

                if (found.Count > 0)
                {
                    int safeIdx = Math.Clamp(pickedIndex, 0, found.Count - 1);
                    ImageryScene nextScene = found[safeIdx];
                    _sceneCombo.SelectedIndex = safeIdx;
                    if (source == ImagerySource.EsriWayback &&
                        _lockReleaseToggle.IsChecked == true &&
                        !_lockedWaybackRelease.HasValue)
                    {
                        _lockedWaybackRelease = nextScene.ReleaseNumber;
                    }

                    ClearStalePreviewIfSceneMismatchOnUi(nextScene, $"正在加载 {nextScene.DisplayLabel} 预览…");
                    _mainMapOverlay.SetActiveScene(nextScene);
                    SetStatus($"已选定 {nextScene.AcquiredUtc:yyyy-MM-dd} {commitDateMatchNote}，正在加载影像…", isError: false);
                }
                else
                {
                    _sceneCombo.SelectedIndex = -1;
                    ClearCurrentImageryPresentationOnUi("未检索到符合条件的影像，当前无预览。");
                    string unlockNote = excludedLockedRelease.HasValue
                        ? $"（原锁定期次 #{excludedLockedRelease.Value} 已自动解除锁定）"
                        : string.Empty;
                    SetStatus($"未检索到符合条件的影像{unlockNote}，请放宽日期或云量。", isError: true);
                }
            }
            finally
            {
                _suppressAutoPreview = false;
            }

            return true;
        });

        if (!applied)
        {
            return ([], string.Empty);
        }

        return (found, effectiveDateMatchNote);
    }

    private ImageryScene? GetSelectedSceneOnUi()
    {
        int idx = _sceneCombo.SelectedIndex;
        return idx >= 0 && idx < _scenes.Count ? _scenes[idx] : null;
    }

    private static bool IsSameImageryScene(ImageryScene? a, ImageryScene? b) =>
        a is not null &&
        b is not null &&
        a.Source == b.Source &&
        string.Equals(a.Id, b.Id, StringComparison.Ordinal) &&
        a.ReleaseNumber == b.ReleaseNumber &&
        a.IsMosaic == b.IsMosaic &&
        a.MosaicStartDate == b.MosaicStartDate &&
        a.MosaicEndDate == b.MosaicEndDate &&
        Nullable.Equals(a.MosaicMaxCloud, b.MosaicMaxCloud);

    private void ClearStalePreviewIfSceneMismatchOnUi(ImageryScene? activeScene, string captionText)
    {
        if (activeScene is not null &&
            _lastRawRendered is not null &&
            IsSameImageryScene(_lastRawRendered.Scene, activeScene))
        {
            return;
        }

        if (_lastRawRendered is null &&
            _lastDisplayPng is null &&
            _previewBitmap is null &&
            !_copyXyzButton.IsEnabled &&
            !_popoutButton.IsEnabled)
        {
            return;
        }

        _lastRawRendered = null;
        _lastDisplayPng = null;
        ReplaceBitmap(ref _previewBitmap, _previewImage, null);
        _previewCaption.Text = captionText;
        _copyXyzButton.IsEnabled = false;
        _popoutButton.IsEnabled = false;
    }

    private void ClearCurrentImageryPresentationOnUi(string captionText)
    {
        InvalidateStreamingDiagnostics(clearShownStatus: true);
        Volatile.Write(ref _pendingPreviewScene, null);
        _previewDebounce.Cancel();
        _lastStreamingSource = null;
        _mainMapOverlay.Clear();
        _lastRawRendered = null;
        _lastDisplayPng = null;
        ReplaceBitmap(ref _previewBitmap, _previewImage, null);
        _previewCaption.Text = captionText;
        _copyXyzButton.IsEnabled = false;
        _popoutButton.IsEnabled = false;
    }

    private Task RenderPreviewAsync(CancellationToken ct)
    {
        _mainMapOverlay.ClearFailedTiles();
        return RenderPreviewCoreAsync(overrideMaxPx: null, extraNote: string.Empty, ct, ownerOp: Volatile.Read(ref _currentOperation));
    }

    private async Task RenderPreviewCoreAsync(
        int? overrideMaxPx,
        string extraNote,
        CancellationToken ct,
        ImageryScene? preselectedScene = null,
        GeoBoundingBox? knownBbox = null,
        ActiveOperationState? ownerOp = null)
    {
        long queryGen = CurrentQueryGeneration;
        bool ownsStandaloneOp = ownerOp is null && Volatile.Read(ref _currentOperation) is null;
        ActiveOperationState? activeOp = ownerOp ?? (ownsStandaloneOp ? new ActiveOperationState(ActiveOperationPhase.Rendering, preselectedScene) : Volatile.Read(ref _currentOperation));
        if (ownsStandaloneOp && activeOp is not null)
        {
            Volatile.Write(ref _currentOperation, activeOp);
        }
        else if (preselectedScene is not null)
        {
            activeOp?.SetPhase(ActiveOperationPhase.Rendering, preselectedScene);
        }

        try
        {
            GeoBoundingBox? bbox = knownBbox ?? await EnsureValidBboxOnUiAsync(ct);
            if (!bbox.HasValue || ct.IsCancellationRequested || !IsQueryGenerationCurrent(queryGen))
            {
                return;
            }

            var (scene, preset, maxPx, diagEpoch, stillCurrent) = await InvokeOnUiAsync(() =>
            {
                if (ct.IsCancellationRequested || !IsQueryGenerationCurrent(queryGen))
                {
                    return (null, RenderPreset.TrueColor, 0, -1L, false);
                }

                ImageryScene? picked = GetSelectedSceneOnUi();
                return (picked, SelectedPreset, overrideMaxPx ?? _settings.PreviewMaxPx, Volatile.Read(ref _streamingDiagnosticEpoch), true);
            });

            if (!stillCurrent)
            {
                return;
            }

            if (scene is null)
            {
                RunOnUi(() =>
                {
                    if (IsQueryGenerationCurrent(queryGen))
                    {
                        SetStatus("请先点击「查询并加载」。", isError: true);
                    }
                });
                return;
            }

            activeOp?.SetPhase(ActiveOperationPhase.Rendering, scene);

            // Resolve live streaming tile source first so main-map basemap starts streaming immediately
            // for Wayback, EOX, Planetary Computer multi-scene mosaic, and CDSE.
            StreamingTileSource? streamSource = await _service.ResolveStreamingTileSourceAsync(scene, bbox.Value, preset, ct);
            (bool appliedStream, long appliedStreamGen) = await InvokeOnUiAsync(() =>
            {
                if (ct.IsCancellationRequested ||
                    !IsQueryGenerationCurrent(queryGen) ||
                    Volatile.Read(ref _streamingDiagnosticEpoch) != diagEpoch ||
                    SelectedPreset != preset ||
                    !IsSameImageryScene(GetSelectedSceneOnUi(), scene) ||
                    (scene.Source == ImagerySource.CopernicusCdse && !_service.GetCdseCredentials().IsConfigured))
                {
                    return (false, -1L);
                }

                _lastStreamingSource = streamSource;
                if (streamSource is { IsValid: true })
                {
                    bool sameStreamKey = string.Equals(_mainMapOverlay.CurrentStreamKey, streamSource.StreamKey, StringComparison.Ordinal);
                    _mainMapOverlay.SetStreamingTileSource(streamSource);
                    if (sameStreamKey)
                    {
                        _mainMapOverlay.ClearFailedTiles();
                    }

                    return (true, _mainMapOverlay.CurrentStreamGeneration);
                }

                _mainMapOverlay.SetActiveScene(scene);
                return (true, _mainMapOverlay.CurrentStreamGeneration);
            });
            if (!appliedStream)
            {
                return;
            }

            RenderedImagery rendered = await _service.RenderPreviewAsync(scene, bbox.Value, preset, maxPx, ct);

            await InvokeOnUiAsync(() =>
            {
                if (ct.IsCancellationRequested ||
                    !IsQueryGenerationCurrent(queryGen) ||
                    Volatile.Read(ref _streamingDiagnosticEpoch) != diagEpoch ||
                    SelectedPreset != preset ||
                    !IsSameImageryScene(GetSelectedSceneOnUi(), rendered.Scene) ||
                    (rendered.Scene.Source == ImagerySource.CopernicusCdse && !_service.GetCdseCredentials().IsConfigured) ||
                    (streamSource is { IsValid: true } &&
                     (_lastStreamingSource is null ||
                      !string.Equals(_lastStreamingSource.StreamKey, streamSource.StreamKey, StringComparison.Ordinal) ||
                      !string.Equals(_mainMapOverlay.CurrentStreamKey, streamSource.StreamKey, StringComparison.Ordinal) ||
                      _mainMapOverlay.CurrentStreamGeneration != appliedStreamGen)))
                {
                    return;
                }

                _lastRawRendered = rendered;
                _copyXyzButton.IsEnabled = !string.IsNullOrWhiteSpace(rendered.XyzTileUrlTemplate);
                if (streamSource is null)
                {
                    _mainMapOverlay.SetRenderedSnapshot(rendered);
                }

                ApplyOverlayAndDisplayOnUi(rendered, extraNote);
                if (streamSource is { IsValid: true })
                {
                    ArmStreamingDiagnosticsOnUi(
                        streamSource,
                        surfaceActiveDiagnostic: true,
                        requiredStreamGeneration: appliedStreamGen,
                        expectedEpoch: diagEpoch);
                }
            });
        }
        finally
        {
            if (ownsStandaloneOp && activeOp is not null)
            {
                Interlocked.CompareExchange(ref _currentOperation, null, activeOp);
            }
        }
    }

    private void ReapplyOverlayToCurrentPreview()
    {
        if (Volatile.Read(ref _disposed) != 0 || _lastRawRendered is null)
        {
            return;
        }

        ApplyOverlayAndDisplayOnUi(_lastRawRendered, string.Empty);
    }

    private void ApplyOverlayAndDisplayOnUi(RenderedImagery raw, string extraNote)
    {
        bool drawVec = _overlayVectorToggle.IsChecked == true;
        bool drawTarget = _overlayTargetToggle.IsChecked == true;
        double targetMeters = drawTarget ? (double)(_targetMetersInput.Value ?? 50) : 0.0;
        bool isMercator = raw.Crs.Equals("EPSG:3857", StringComparison.OrdinalIgnoreCase);

        byte[] displayPng;
        try
        {
            displayPng = VectorOverlayRenderer.RenderOverlayOnPng(
                raw.PngBytes,
                raw.Bbox,
                isMercator,
                drawVec ? _activeOverlayRings : null,
                targetMeters,
                drawCrosshair: drawTarget);
        }
        catch
        {
            displayPng = raw.PngBytes;
        }

        Bitmap? bmp;
        if (_inlineUiDispatch)
        {
            try
            {
                bmp = CreateBitmapFromBytes(displayPng);
            }
            catch
            {
                // Unit tests without a bootstrapped Avalonia render platform still verify preview bytes/caption/buttons.
                bmp = null;
            }
        }
        else
        {
            bmp = CreateBitmapFromBytes(displayPng);
        }

        _lastDisplayPng = displayPng;
        ReplaceBitmap(ref _previewBitmap, _previewImage, bmp);
        _popoutButton.IsEnabled = true;

        string overlayTag = (drawVec && _activeOverlayRings.Count > 0 ? " + 青色轮廓" : string.Empty) +
                            (drawTarget ? $" + {targetMeters:F0}m靶框" : string.Empty);
        string fullNote = $"{raw.DetailNote}{overlayTag}{extraNote}";
        _previewCaption.Text = $"{raw.Scene.DisplayLabel}\n{fullNote}";
        SetStatus($"加载完成：{fullNote}", isError: false);

        if (_largeWindow is { IsVisible: true })
        {
            _largeWindow.ShowSingle(displayPng, raw.Scene.DisplayLabel, fullNote);
        }
    }

    private void OpenLargeWindow()
    {
        if (Volatile.Read(ref _disposed) != 0 ||
            _lastDisplayPng is null ||
            _lastRawRendered is null ||
            !IsSameImageryScene(GetSelectedSceneOnUi(), _lastRawRendered.Scene))
        {
            return;
        }

        if (_largeWindow is null)
        {
            var win = new LargeImageryWindow(
                hdReloadCallback: () => ExecuteAsync("正在高清重绘 (1024px)…", ct => RenderPreviewCoreAsync(PluginSettings.PreviewHardCapPx, string.Empty, ct, preselectedScene: GetSelectedSceneOnUi(), ownerOp: Volatile.Read(ref _currentOperation)), ActiveOperationPhase.Rendering, GetSelectedSceneOnUi()),
                exportCallback: () => ExecuteAsync("正在导出 GeoTIFF…", ExportCurrentAsync));
            win.Closed += (_, _) =>
            {
                if (ReferenceEquals(_largeWindow, win))
                {
                    _largeWindow = null;
                }
            };
            _largeWindow = win;
        }

        _largeWindow.ShowSingle(_lastDisplayPng, _lastRawRendered.Scene.DisplayLabel, _previewCaption.Text ?? _lastRawRendered.DetailNote);
        if (!_largeWindow.IsVisible)
        {
            if (TopLevel.GetTopLevel(_root) is Window owner)
            {
                _largeWindow.Show(owner);
            }
            else
            {
                _largeWindow.Show();
            }
        }
        else
        {
            _largeWindow.Activate();
        }
    }

    private async Task ExportCurrentAsync(CancellationToken ct)
    {
        GeoBoundingBox? bbox = await EnsureValidBboxOnUiAsync(ct);
        if (!bbox.HasValue)
        {
            return;
        }

        var (scene, preset, exportPx, exportDir) = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            int idx = _sceneCombo.SelectedIndex;
            return (
                idx >= 0 && idx < _scenes.Count ? _scenes[idx] : null,
                SelectedPreset,
                _settings.ExportMaxPx,
                ResolveExportDirectory(_settings));
        });

        if (scene is null)
        {
            RunOnUi(() => SetStatus("请先查询并选择一期影像。", isError: true));
            return;
        }

        ExportResult exp = await _service.ExportAsync(scene, bbox.Value, preset, exportPx, exportDir, ct);
        RunOnUi(() => SetStatus(
            $"已导出纯净 GeoTIFF：{Path.GetFileName(exp.PrimaryFilePath)} ({exp.Width}×{exp.Height}px, {exp.Crs})",
            isError: false));
    }

    private async Task CopyXyzUrlAsync()
    {
        ImageryScene? selected = GetSelectedSceneOnUi();
        if (selected is null ||
            _lastRawRendered is null ||
            !IsSameImageryScene(selected, _lastRawRendered.Scene))
        {
            return;
        }

        string? url = _lastRawRendered.XyzTileUrlTemplate;
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        try
        {
            var clipboard = TopLevel.GetTopLevel(_root)?.Clipboard;
            if (clipboard != null)
            {
                await clipboard.SetTextAsync(url);
                SetStatus("已复制 XYZ 瓦片链（可粘入「添加与管理底图 → XYZ → 无需密钥」进主地图大窗口）。", isError: false);
            }
            else
            {
                SetStatus($"XYZ 瓦片链：{url}", isError: false);
            }
        }
        catch (Exception ex)
        {
            SetStatus($"⚠ 复制失败：{ex.Message}", isError: true);
        }
    }

    private void OpenExportDirectory()
    {
        string dir = ResolveExportDirectory(_settings);
        _ = Task.Run(() =>
        {
            try
            {
                Directory.CreateDirectory(dir);
                Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
            }
            catch (Exception ex)
            {
                RunOnUi(() => SetStatus($"⚠ 无法打开目录：{ex.Message}", isError: true));
            }
        });
    }

    private string ResolveExportDirectory(PluginSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.ExportDirectory))
        {
            return settings.ExportDirectory;
        }

        string baseDir = !string.IsNullOrWhiteSpace(_context.Paths.Data)
            ? _context.Paths.Data
            : Path.Combine(Path.GetTempPath(), "GeoPreviewer-RemoteImagery");
        return Path.Combine(baseDir, "exports");
    }

    private long CurrentQueryGeneration => Volatile.Read(ref _queryGeneration);

    private bool IsQueryGenerationCurrent(long expectedGeneration) =>
        Volatile.Read(ref _disposed) == 0 && Volatile.Read(ref _queryGeneration) == expectedGeneration;

    private long InvalidateInFlightQueries(bool cancelOperations = true)
    {
        long next = Interlocked.Increment(ref _queryGeneration);
        if (cancelOperations)
        {
            Volatile.Write(ref _pendingPreviewScene, null);
            Volatile.Write(ref _currentOperation, null);
            _previewDebounce.Cancel();
            _selectionFollowDebounce.Cancel();
            _operationSlot.CancelCurrent();
        }

        return next;
    }

    private Task ExecuteAsync(string busyMessage, Func<CancellationToken, Task> work) =>
        ExecuteAsync(busyMessage, work, ActiveOperationPhase.Searching, initialRenderScene: null);

    private async Task ExecuteAsync(
        string busyMessage,
        Func<CancellationToken, Task> work,
        ActiveOperationPhase initialPhase,
        ImageryScene? initialRenderScene)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        CancellationTokenSource? opCts = _operationSlot.Replace();
        if (opCts is null)
        {
            return;
        }

        long opGen = CurrentQueryGeneration;
        var opState = new ActiveOperationState(initialPhase, initialRenderScene);
        Volatile.Write(ref _currentOperation, opState);
        InvalidateStreamingDiagnostics(clearShownStatus: false);
        SetBusy(true, busyMessage);
        try
        {
            await work(opCts.Token);
        }
        catch (OperationCanceledException)
        {
            RunOnUi(() =>
            {
                if (IsQueryGenerationCurrent(opGen))
                {
                    SetStatus("操作已取消。", isError: false);
                }
            });
        }
        catch (Exception ex)
        {
            CdseCredentials creds = _service.GetCdseCredentials();
            string safeMsg = CopernicusCdseClient.SanitizeSensitiveText(ex.Message, creds.ClientSecret);
            RunOnUi(() =>
            {
                if (IsQueryGenerationCurrent(opGen))
                {
                    SetStatus($"⚠ {safeMsg}", isError: true);
                }
            });
        }
        finally
        {
            Interlocked.CompareExchange(ref _currentOperation, null, opState);
            bool wasCurrent = _operationSlot.CompleteAndDispose(opCts);
            if (wasCurrent)
            {
                SetBusy(false, null);
            }
        }
    }

    private void ScheduleDebouncedPreview()
    {
        if (_suppressAutoPreview || Volatile.Read(ref _disposed) != 0 || _scenes.Count == 0)
        {
            return;
        }

        ImageryScene? scheduledScene = GetSelectedSceneOnUi();
        Volatile.Write(ref _pendingPreviewScene, scheduledScene);

        _ = _previewDebounce.ScheduleAsync(async ct =>
        {
            if (!ct.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (!ct.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
                    {
                        ImageryScene? targetScene = GetSelectedSceneOnUi();
                        Interlocked.CompareExchange(ref _pendingPreviewScene, null, scheduledScene);
                        _ = ExecuteAsync("正在刷新预览…", RenderPreviewAsync, ActiveOperationPhase.Rendering, targetScene);
                    }
                });
            }
        });
    }

    private void CancelActiveOperation()
    {
        Volatile.Write(ref _pendingPreviewScene, null);
        Volatile.Write(ref _currentOperation, null);
        _previewDebounce.Cancel();
        _selectionFollowDebounce.Cancel();
        _operationSlot.CancelCurrent();
    }

    private void SetBusy(bool busy, string? statusMessage)
    {
        RunOnUi(() =>
        {
            _progressBar.IsVisible = busy;
            _cancelButton.IsEnabled = busy;
            _searchButton.IsEnabled = !busy;
            _previewButton.IsEnabled = !busy;
            _exportButton.IsEnabled = !busy;
            _readRoiButton.IsEnabled = !busy;
            _cdseSaveVerifyBtn.IsEnabled = !busy;
            if (!string.IsNullOrWhiteSpace(statusMessage))
            {
                SetStatus(statusMessage, isError: false);
            }
        });
    }

    private void SetBboxInputText(string text)
    {
        _suppressBboxTextEvent = true;
        try
        {
            _bboxInput.Text = text;
        }
        finally
        {
            _suppressBboxTextEvent = false;
        }
    }

    private void SetRoiMeta(string message, bool isError)
    {
        _roiMetaText.Text = message;
        if (isError)
        {
            _roiMetaText.Foreground = Brushes.IndianRed;
            _roiMetaText.Opacity = 1.0;
        }
        else
        {
            _roiMetaText.ClearValue(TextBlock.ForegroundProperty);
            _roiMetaText.Opacity = 0.82;
        }
    }

    private void SetStatus(string message, bool isError) =>
        SetStatusCore(message, isError, isStreamingDiagnostic: false);

    private void SetStatusCore(string message, bool isError, bool isStreamingDiagnostic)
    {
        if (!isStreamingDiagnostic)
        {
            _activeStreamingDiagnosticStreamKey = null;
            _activeStreamingDiagnosticText = null;
            _activeStreamingDiagnosticEpoch = -1;
            _activeStreamingDiagnosticStreamGen = -1;
            _activeStreamingDiagnosticSequence = -1;
        }

        _statusText.Text = message;
        if (isError)
        {
            _statusText.Foreground = Brushes.IndianRed;
            _statusText.Opacity = 1.0;
        }
        else
        {
            _statusText.ClearValue(TextBlock.ForegroundProperty);
            _statusText.Opacity = 0.85;
        }
    }

    private long InvalidateStreamingDiagnostics(bool clearShownStatus)
    {
        long nextEpoch = Interlocked.Increment(ref _streamingDiagnosticEpoch);
        Volatile.Write(ref _armedStreamingDiagnosticEpoch, -1);
        Volatile.Write(ref _armedStreamingDiagnosticKey, null);
        if (clearShownStatus)
        {
            ClearActiveStreamingDiagnosticStatusIfShown();
        }
        else
        {
            _activeStreamingDiagnosticStreamKey = null;
            _activeStreamingDiagnosticText = null;
            _activeStreamingDiagnosticEpoch = -1;
            _activeStreamingDiagnosticStreamGen = -1;
            _activeStreamingDiagnosticSequence = -1;
        }

        return nextEpoch;
    }

    private void ArmStreamingDiagnosticsOnUi(
        StreamingTileSource streamSource,
        bool surfaceActiveDiagnostic = false,
        long? requiredStreamGeneration = null,
        long? expectedEpoch = null)
    {
        if (Volatile.Read(ref _disposed) != 0 || !streamSource.IsValid)
        {
            return;
        }

        long epoch = Volatile.Read(ref _streamingDiagnosticEpoch);
        if (expectedEpoch.HasValue && epoch != expectedEpoch.Value)
        {
            return;
        }

        Volatile.Write(ref _armedStreamingDiagnosticKey, streamSource.StreamKey);
        Volatile.Write(ref _armedStreamingDiagnosticEpoch, epoch);

        if (!surfaceActiveDiagnostic)
        {
            return;
        }

        StreamingDiagnosticNotification? activeDiag = _mainMapOverlay.TryGetActiveStreamingDiagnostic();
        if (activeDiag is not null &&
            activeDiag.Kind == StreamingDiagnosticKind.Failure &&
            string.Equals(activeDiag.StreamKey, streamSource.StreamKey, StringComparison.Ordinal) &&
            (!requiredStreamGeneration.HasValue || activeDiag.StreamGeneration == requiredStreamGeneration.Value))
        {
            ApplyStreamingDiagnosticOnUi(activeDiag, epoch);
        }
    }

    private void ClearActiveStreamingDiagnosticStatusIfShown()
    {
        if (_activeStreamingDiagnosticText is not null &&
            string.Equals(_statusText.Text, _activeStreamingDiagnosticText, StringComparison.Ordinal))
        {
            SetStatusCore(string.Empty, isError: false, isStreamingDiagnostic: false);
            return;
        }

        _activeStreamingDiagnosticStreamKey = null;
        _activeStreamingDiagnosticText = null;
        _activeStreamingDiagnosticEpoch = -1;
        _activeStreamingDiagnosticStreamGen = -1;
        _activeStreamingDiagnosticSequence = -1;
    }

    private void HandleStreamingDiagnostic(StreamingDiagnosticNotification notification)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        long eventEpoch = Volatile.Read(ref _streamingDiagnosticEpoch);

        RunOnUi(() => ApplyStreamingDiagnosticOnUi(notification, eventEpoch));
    }

    private void ApplyStreamingDiagnosticOnUi(StreamingDiagnosticNotification notification, long eventEpoch)
    {
        if (Volatile.Read(ref _disposed) != 0 ||
            Volatile.Read(ref _streamingDiagnosticEpoch) != eventEpoch)
        {
            return;
        }

        if (!_mainMapOverlay.IsDiagnosticStillCurrent(notification))
        {
            return;
        }

        if (notification.Kind == StreamingDiagnosticKind.Failure)
        {
            if (Volatile.Read(ref _armedStreamingDiagnosticEpoch) != eventEpoch ||
                !string.Equals(Volatile.Read(ref _armedStreamingDiagnosticKey), notification.StreamKey, StringComparison.Ordinal) ||
                _projectToMainMapToggle.IsChecked != true ||
                !_mainMapOverlay.IsEnabled ||
                _lastStreamingSource is null ||
                !string.Equals(_lastStreamingSource.StreamKey, notification.StreamKey, StringComparison.Ordinal) ||
                !string.Equals(_mainMapOverlay.CurrentStreamKey, notification.StreamKey, StringComparison.Ordinal))
            {
                return;
            }

            if (_activeStreamingDiagnosticText is not null &&
                _activeStreamingDiagnosticEpoch == eventEpoch &&
                _activeStreamingDiagnosticStreamGen == notification.StreamGeneration &&
                notification.Sequence < _activeStreamingDiagnosticSequence)
            {
                return;
            }

            string detail = string.IsNullOrWhiteSpace(notification.Message)
                ? "请检查网络或 CDSE 凭据"
                : notification.Message.Trim();
            string warning = detail.StartsWith('⚠')
                ? detail
                : $"⚠ CDSE 瓦片加载受阻：{detail}";

            _activeStreamingDiagnosticStreamKey = notification.StreamKey;
            _activeStreamingDiagnosticText = warning;
            _activeStreamingDiagnosticEpoch = eventEpoch;
            _activeStreamingDiagnosticStreamGen = notification.StreamGeneration;
            _activeStreamingDiagnosticSequence = notification.Sequence;
            SetStatusCore(warning, isError: true, isStreamingDiagnostic: true);
            return;
        }

        if (notification.Kind is StreamingDiagnosticKind.Recovered or StreamingDiagnosticKind.Cleared)
        {
            bool matchesKey = string.Equals(_activeStreamingDiagnosticStreamKey, notification.StreamKey, StringComparison.Ordinal);
            bool matchesEpoch = _activeStreamingDiagnosticEpoch == eventEpoch;
            bool matchesOrder = notification.Sequence == 0 || notification.Sequence > _activeStreamingDiagnosticSequence;
            bool matchesGeneration = notification.Kind == StreamingDiagnosticKind.Cleared
                ? (_activeStreamingDiagnosticStreamGen < 0 || notification.StreamGeneration >= _activeStreamingDiagnosticStreamGen)
                : (_activeStreamingDiagnosticStreamGen < 0 || notification.StreamGeneration == _activeStreamingDiagnosticStreamGen);
            bool isStillDisplayingThisDiagnostic =
                _activeStreamingDiagnosticText is not null &&
                matchesKey &&
                matchesEpoch &&
                matchesOrder &&
                matchesGeneration &&
                string.Equals(_statusText.Text, _activeStreamingDiagnosticText, StringComparison.Ordinal);

            if (matchesKey && matchesEpoch && matchesOrder && matchesGeneration)
            {
                _activeStreamingDiagnosticStreamKey = null;
                _activeStreamingDiagnosticText = null;
                _activeStreamingDiagnosticEpoch = -1;
                _activeStreamingDiagnosticStreamGen = -1;
                _activeStreamingDiagnosticSequence = -1;
            }

            if (!isStillDisplayingThisDiagnostic)
            {
                return;
            }

            if (notification.Kind == StreamingDiagnosticKind.Recovered)
            {
                SetStatusCore("CDSE 主图瓦片加载已恢复。", isError: false, isStreamingDiagnostic: false);
            }
            else
            {
                SetStatusCore(string.Empty, isError: false, isStreamingDiagnostic: false);
            }
        }
    }

    private Task InvokeOnUiAsync(Action action)
    {
        if (_inlineUiDispatch)
        {
            action();
            return Task.CompletedTask;
        }

        return Dispatcher.UIThread.InvokeAsync(action).GetTask();
    }

    private Task<T> InvokeOnUiAsync<T>(Func<T> func) =>
        _inlineUiDispatch ? Task.FromResult(func()) : Dispatcher.UIThread.InvokeAsync(func).GetTask();

    private void DrainInlineUiFallbackQueueOnOwnerThread()
    {
        if (_inlineUiFallbackQueue is null || Environment.CurrentManagedThreadId != _ownerThreadId)
        {
            return;
        }

        while (_inlineUiFallbackQueue.TryDequeue(out Action? queued))
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                queued();
            }
        }
    }

    private void RunOnUi(Action action)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (!_inlineUiDispatch)
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                action();
            }
            else
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (Volatile.Read(ref _disposed) == 0)
                    {
                        action();
                    }
                });
            }

            return;
        }

        if (Environment.CurrentManagedThreadId == _ownerThreadId)
        {
            DrainInlineUiFallbackQueueOnOwnerThread();
            action();
        }
        else if (_inlineUiSyncContext is not null)
        {
            _inlineUiSyncContext.Post(_ =>
            {
                if (Volatile.Read(ref _disposed) == 0)
                {
                    action();
                }
            }, null);
        }
        else
        {
            _inlineUiFallbackQueue!.Enqueue(action);
        }
    }

    private static int FindReleaseIndex(IReadOnlyList<ImageryScene> scenes, int releaseNumber)
    {
        for (int i = 0; i < scenes.Count; i++)
        {
            if (scenes[i].ReleaseNumber == releaseNumber)
            {
                return i;
            }
        }

        return -1;
    }

    private static int FindClosestDateIndex(IReadOnlyList<ImageryScene> scenes, DateOnly target)
    {
        int bestIdx = 0;
        int bestDiff = int.MaxValue;
        for (int i = 0; i < scenes.Count; i++)
        {
            DateOnly d = DateOnly.FromDateTime(scenes[i].AcquiredUtc.UtcDateTime);
            int diff = Math.Abs(d.DayNumber - target.DayNumber);
            if (diff < bestDiff)
            {
                bestDiff = diff;
                bestIdx = i;
            }
        }

        return bestIdx;
    }

    private static Bitmap CreateBitmapFromBytes(byte[] pngBytes)
    {
        using var ms = new MemoryStream(pngBytes, writable: false);
        return new Bitmap(ms);
    }

    private static void ReplaceBitmap(ref Bitmap? slot, Image imageControl, Bitmap? next)
    {
        Bitmap? old = slot;
        slot = next;
        imageControl.Source = next;
        old?.Dispose();
    }

    private static string ExtractViewportSignature(JsonElement snapshot)
    {
        if (snapshot.ValueKind != JsonValueKind.Object ||
            !snapshot.TryGetProperty("viewport.extent", out JsonElement extEl))
        {
            return string.Empty;
        }

        string crs = ReadString(snapshot, "viewport.crs") ?? string.Empty;
        if (extEl.ValueKind == JsonValueKind.Array && extEl.GetArrayLength() >= 4 &&
            extEl[0].TryGetDouble(out double a) && extEl[1].TryGetDouble(out double b) &&
            extEl[2].TryGetDouble(out double c) && extEl[3].TryGetDouble(out double d))
        {
            return string.Format(CultureInfo.InvariantCulture, "{0}|{1:F5},{2:F5},{3:F5},{4:F5}", crs, a, b, c, d);
        }

        return extEl.ValueKind == JsonValueKind.String ? $"{crs}|{extEl.GetString()}" : string.Empty;
    }

    private static string? ReadString(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object &&
        obj.TryGetProperty(key, out JsonElement el) &&
        el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static int ReadInt(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object &&
        obj.TryGetProperty(key, out JsonElement el) &&
        el.ValueKind == JsonValueKind.Number &&
        el.TryGetInt32(out int v)
            ? v
            : 0;

    private static bool HasSettingProperties(JsonElement snapshot)
    {
        if (snapshot.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (JsonProperty prop in snapshot.EnumerateObject())
        {
            if (prop.Name.StartsWith("setting.", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Interlocked.Increment(ref _streamingDiagnosticEpoch);
        Volatile.Write(ref _armedStreamingDiagnosticEpoch, -1);
        Volatile.Write(ref _armedStreamingDiagnosticKey, null);
        _context.ContextChanged -= _contextHandler;
        _mainMapOverlay.StreamingDiagnosticChanged -= _streamingDiagnosticHandler;
        _inlineUiFallbackQueue?.Clear();
        _mainMapOverlay.Dispose();
        _previewDebounce.Dispose();
        _selectionFollowDebounce.Dispose();
        _operationSlot.Dispose();
        _lifetimeCts.Cancel();
        _lifetimeCts.Dispose();

        void CleanupUi()
        {
            _customStartValidation.Detach();
            _customEndValidation.Detach();
            LargeImageryWindow? win = _largeWindow;
            _largeWindow = null;
            if (win != null)
            {
                try
                {
                    win.Close();
                }
                catch
                {
                    // Ignore shutdown races.
                }
            }

            ReplaceBitmap(ref _previewBitmap, _previewImage, null);
        }

        if ((_inlineUiDispatch && Environment.CurrentManagedThreadId == _ownerThreadId) ||
            (!_inlineUiDispatch && Dispatcher.UIThread.CheckAccess()))
        {
            CleanupUi();
        }
        else if (!_inlineUiDispatch)
        {
            Dispatcher.UIThread.Post(CleanupUi);
        }
    }

    private sealed class DatePickerValidationTracker
    {
        private readonly CalendarDatePicker _picker;
        private readonly string _fieldLabel;
        private readonly Func<bool> _isSuppressed;
        private readonly Func<bool> _isCustomModeActive;
        private readonly Action<string> _onValidationError;
        private readonly Action _onUserEdited;

        private TextBox? _templateTextBox;
        private string? _invalidText;
        private string? _revertedTextAfterError;
        private string? _programmaticText;
        private bool _hasProgrammaticDate;
        private DateOnly? _lastProgrammaticDate;

        public DatePickerValidationTracker(
            CalendarDatePicker picker,
            string fieldLabel,
            Func<bool> isSuppressed,
            Func<bool> isCustomModeActive,
            Action<string> onValidationError,
            Action onUserEdited)
        {
            _picker = picker;
            _fieldLabel = fieldLabel;
            _isSuppressed = isSuppressed;
            _isCustomModeActive = isCustomModeActive;
            _onValidationError = onValidationError;
            _onUserEdited = onUserEdited;

            _picker.DateValidationError += OnDateValidationError;
            _picker.SelectedDateChanged += OnSelectedDateChanged;
            _picker.TemplateApplied += OnTemplateApplied;
            _picker.PropertyChanged += OnPickerPropertyChanged;
        }

        public string? InvalidText => _invalidText;

        public string? GetEffectiveRawText()
        {
            if (_invalidText is not null)
            {
                return _invalidText;
            }

            if (_templateTextBox is not null)
            {
                return _templateTextBox.Text;
            }

            return _picker.Text;
        }

        public void BeginProgrammaticDate(DateOnly? date)
        {
            _invalidText = null;
            _revertedTextAfterError = null;
            _hasProgrammaticDate = true;
            _lastProgrammaticDate = date;
            _programmaticText = date.HasValue
                ? date.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : string.Empty;
        }

        public void Clear()
        {
            _invalidText = null;
            _revertedTextAfterError = null;
            _programmaticText = null;
            _hasProgrammaticDate = false;
            _lastProgrammaticDate = null;
        }

        public void Detach()
        {
            _picker.DateValidationError -= OnDateValidationError;
            _picker.SelectedDateChanged -= OnSelectedDateChanged;
            _picker.TemplateApplied -= OnTemplateApplied;
            _picker.PropertyChanged -= OnPickerPropertyChanged;
            if (_templateTextBox is not null)
            {
                _templateTextBox.PropertyChanged -= OnTemplateTextBoxPropertyChanged;
                _templateTextBox = null;
            }
        }

        private void OnTemplateApplied(object? sender, TemplateAppliedEventArgs e)
        {
            if (_templateTextBox is not null)
            {
                _templateTextBox.PropertyChanged -= OnTemplateTextBoxPropertyChanged;
                _templateTextBox = null;
            }

            _templateTextBox = e.NameScope.Find<TextBox>("PART_TextBox");
            if (_templateTextBox is not null)
            {
                _templateTextBox.PropertyChanged += OnTemplateTextBoxPropertyChanged;
            }
        }

        private void OnDateValidationError(object? sender, CalendarDatePickerDateValidationErrorEventArgs e)
        {
            string badText = string.IsNullOrWhiteSpace(e.Text) ? "(空)" : e.Text.Trim();
            _invalidText = badText;
            _programmaticText = null;
            _hasProgrammaticDate = false;
            _lastProgrammaticDate = null;
            _revertedTextAfterError = _picker.SelectedDate.HasValue
                ? DateOnly.FromDateTime(_picker.SelectedDate.Value).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : null;

            _onValidationError($"⚠ {_fieldLabel}格式无效（\"{badText}\"），请使用 YYYY-MM-DD。");
        }

        private void OnTemplateTextBoxPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property != TextBox.TextProperty)
            {
                return;
            }

            HandleObservedTextChange(_templateTextBox?.Text);
        }

        private void OnSelectedDateChanged(object? sender, SelectionChangedEventArgs e)
        {
            HandleObservedSelectedDateChange();
        }

        private void OnPickerPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == CalendarDatePicker.SelectedDateProperty)
            {
                HandleObservedSelectedDateChange();
                return;
            }

            if (_templateTextBox is null && e.Property == CalendarDatePicker.TextProperty)
            {
                HandleObservedTextChange(_picker.Text);
            }
        }

        private void HandleObservedSelectedDateChange()
        {
            _invalidText = null;
            _revertedTextAfterError = null;
            DateOnly? currentSelected = _picker.SelectedDate.HasValue
                ? DateOnly.FromDateTime(_picker.SelectedDate.Value)
                : null;

            if (_hasProgrammaticDate && currentSelected == _lastProgrammaticDate)
            {
                return;
            }

            _hasProgrammaticDate = true;
            _lastProgrammaticDate = currentSelected;
            _programmaticText = currentSelected.HasValue
                ? currentSelected.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : string.Empty;

            if (!_isSuppressed() && _isCustomModeActive())
            {
                _onUserEdited();
            }
        }

        private void HandleObservedTextChange(string? rawText)
        {
            string current = (rawText ?? string.Empty).Trim();

            if (_revertedTextAfterError is not null &&
                string.Equals(current, _revertedTextAfterError, StringComparison.Ordinal))
            {
                // Ignore Avalonia's revert back to the previous SelectedDate.
                return;
            }

            _invalidText = null;
            _revertedTextAfterError = null;

            if (_programmaticText is not null &&
                string.Equals(current, _programmaticText, StringComparison.Ordinal))
            {
                // Keep _programmaticText intact until the text actually diverges from the synced date.
                return;
            }

            _programmaticText = null;
            _hasProgrammaticDate = false;
            _lastProgrammaticDate = null;
            if (!_isSuppressed() && _isCustomModeActive())
            {
                _onUserEdited();
            }
        }
    }
}
