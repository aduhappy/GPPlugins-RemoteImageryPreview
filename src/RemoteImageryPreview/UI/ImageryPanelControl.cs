using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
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
    private readonly TextBox _startDateInput;
    private readonly TextBox _endDateInput;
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
    private GeoBoundingBox? _activeBbox;
    private IReadOnlyList<VectorOverlayRenderer.OverlayRing> _activeOverlayRings = [];
    private string? _lastLayerIdentity;
    private string? _lastSelectionSignature;
    private string? _lastViewportSignature;
    private int? _lockedWaybackRelease;
    private StreamingTileSource? _lastStreamingSource;
    private RenderedImagery? _lastRawRendered;
    private byte[]? _lastDisplayPng;
    private LargeImageryWindow? _largeWindow;
    private bool _suppressAutoPreview;
    private bool _suppressBboxTextEvent;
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
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _mainMapOverlay = new MainMapBasemapOverlay(_context, _service);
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
        _startDateInput = new TextBox
        {
            PlaceholderText = "YYYY-MM-DD",
            Text = "2014-01-01",
        };
        _endDateInput = new TextBox
        {
            PlaceholderText = "YYYY-MM-DD",
            Text = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        };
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
        _presetCombo.SelectionChanged += (_, _) => ScheduleDebouncedPreview();
        _lockReleaseToggle.IsCheckedChanged += (_, _) => OnLockReleaseToggled();
        _searchButton.Click += (_, _) => _ = ExecuteAsync("正在查询影像…", SearchAndRenderAsync);
        _cancelButton.Click += (_, _) => CancelActiveOperation();

        _overlayVectorToggle.IsCheckedChanged += (_, _) => ReapplyOverlayToCurrentPreview();
        _overlayTargetToggle.IsCheckedChanged += (_, _) => ReapplyOverlayToCurrentPreview();
        _targetMetersInput.ValueChanged += (_, _) => ReapplyOverlayToCurrentPreview();

        _sceneCombo.SelectionChanged += (_, _) => OnSceneComboChanged();
        _previewButton.Click += (_, _) => _ = ExecuteAsync("正在刷新预览…", RenderPreviewAsync);
        _popoutButton.Click += (_, _) => OpenLargeWindow();
        _previewImage.DoubleTapped += (_, _) => OpenLargeWindow();
        _exportButton.Click += (_, _) => _ = ExecuteAsync("正在导出 GeoTIFF…", ExportCurrentAsync);
        _copyXyzButton.Click += (_, _) => _ = CopyXyzUrlAsync();
        _openDirButton.Click += (_, _) => OpenExportDirectory();

        _contextHandler = snapshot => RunOnUi(() => ApplyContextSnapshot(snapshot));
        _context.ContextChanged += _contextHandler;
        ApplyContextSnapshot(_context.Snapshot);
        RefreshCdseCredentialsFromStore(populateClientIdInput: true);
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

    internal void SetMainMapProjectionCheckedForTest(bool isChecked) =>
        _projectToMainMapToggle.IsChecked = isChecked;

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

        var dateGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,6,*") };
        var startStack = new StackPanel
        {
            Spacing = 2,
            Children = { new TextBlock { Text = "开始日期", FontSize = 11 }, _startDateInput },
        };
        var endStack = new StackPanel
        {
            Spacing = 2,
            Children = { new TextBlock { Text = "结束日期", FontSize = 11 }, _endDateInput },
        };
        Grid.SetColumn(startStack, 0);
        Grid.SetColumn(endStack, 2);
        dateGrid.Children.Add(startStack);
        dateGrid.Children.Add(endStack);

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
                dateGrid,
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
        _mainMapOverlay.SetEnabled(enabled);
        if (enabled)
        {
            if (_lastStreamingSource is { IsValid: true })
            {
                _mainMapOverlay.SetStreamingTileSource(_lastStreamingSource);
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
        RoiResolutionResult roi = await RoiResolver.ResolveViewportAsync(_context, bufferPercent: 0.0, ct);
        if (!roi.Success)
        {
            return;
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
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
        });

        await SearchAndRenderForBboxAsync(roi.Bbox, isAutoFollow: true, ct);
    }

    private async Task AutoFollowLayerYearAsync(int year, string layerName, CancellationToken ct)
    {
        // 1. If the user configured a year-named host basemap preset (e.g. "Wayback 2017"), switch it via basemap.set.
        var (switchedHost, hostBasemapName) = await RoiResolver.TrySwitchHostBasemapByYearAsync(_context, year, ct);

        // 2. For Sentinel-2 / Landsat / CDSE, align the date filter window to the matched year's snow-free growing season.
        ImagerySource src = await Dispatcher.UIThread.InvokeAsync(() => SelectedSource);
        if (src is ImagerySource.Sentinel2L2A or ImagerySource.LandsatC2L2 or ImagerySource.CopernicusCdse)
        {
            (DateOnly gsStart, DateOnly gsEnd) = ImageryDatePolicy.ComputeGrowingSeasonForYear(year, DateOnly.FromDateTime(DateTime.UtcNow));
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                _startDateInput.Text = gsStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                _endDateInput.Text = gsEnd.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            });
        }

        // 3. Resolve best ROI (prefer live viewport so zoomed-in detail stays sharp on county-wide layers).
        double bufferPct = await Dispatcher.UIThread.InvokeAsync(() => _settings.RoiBufferPercent);
        RoiResolutionResult roi = await RoiResolver.ResolveViewportAsync(_context, bufferPercent: 0.0, ct);
        if (!roi.Success)
        {
            roi = await RoiResolver.ResolveBestAvailableAsync(_context, bufferPct, ct);
        }

        if (!roi.Success)
        {
            if (switchedHost)
            {
                RunOnUi(() => SetStatus($"已随「{layerName}」切换主图底图至：{hostBasemapName}。", isError: false));
            }

            return;
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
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
        });

        await SearchAndRenderForBboxAsync(roi.Bbox, isAutoFollow: true, ct);
    }

    private async Task AutoFollowSelectionAsync(CancellationToken ct)
    {
        double bufferPct = await Dispatcher.UIThread.InvokeAsync(() => _settings.RoiBufferPercent);
        var (roi, rings) = await RoiResolver.ResolveSelectionWithOverlayAsync(
            _context, bufferPct, MinPointSelectionSpanMeters, ct);

        if (!roi.Success)
        {
            RunOnUi(() =>
            {
                SetRoiMeta($"⚠ 联动读取选中要素失败：{roi.ErrorMessage}", isError: true);
                SetStatus($"⚠ {roi.ErrorMessage}", isError: true);
            });
            return;
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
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
        });

        await SearchAndRenderForBboxAsync(roi.Bbox, isAutoFollow: true, ct);
    }

    private void QuickSwitchSource(ImagerySource targetSource, RenderPreset targetPreset)
    {
        _suppressAutoPreview = true;
        try
        {
            _sourceCombo.SelectedIndex = (int)targetSource;
            _presetCombo.SelectedIndex = (int)targetPreset;
            DateOnly today = DateOnly.FromDateTime(DateTime.UtcNow);
            _startDateInput.Text = DefaultStartDateFor(targetSource, today);
            _endDateInput.Text = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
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

        UpdateSourceDependentUi();
        ImagerySource src = SelectedSource;
        DateOnly today = DateOnly.FromDateTime(DateTime.UtcNow);
        _startDateInput.Text = DefaultStartDateFor(src, today);
        _endDateInput.Text = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        _suppressAutoPreview = true;
        try
        {
            _scenes = [];
            _lastStreamingSource = null;
            _sceneCombo.ItemsSource = Array.Empty<string>();
            SetStatus($"已切换数据源为 {ImageryLabels.GetSourceName(src)}，请点击「查询并加载」。", isError: false);
        }
        finally
        {
            _suppressAutoPreview = false;
        }
    }

    private void OnLockReleaseToggled()
    {
        if (_lockReleaseToggle.IsChecked == true)
        {
            int idx = _sceneCombo.SelectedIndex;
            if (idx >= 0 && idx < _scenes.Count && _scenes[idx].Source == ImagerySource.EsriWayback)
            {
                _lockedWaybackRelease = _scenes[idx].ReleaseNumber;
                SetStatus($"已锁定 Wayback 期次 #{_lockedWaybackRelease}（切换要素时不漂移）。", isError: false);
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

        int idx = _sceneCombo.SelectedIndex;
        if (idx >= 0 && idx < _scenes.Count)
        {
            ImageryScene picked = _scenes[idx];
            if (!picked.IsMosaic && picked.Source is ImagerySource.Sentinel2L2A or ImagerySource.LandsatC2L2)
            {
                _lastStreamingSource = null;
            }

            _mainMapOverlay.SetActiveScene(picked);
            if (_lockReleaseToggle.IsChecked == true && picked.Source == ImagerySource.EsriWayback)
            {
                _lockedWaybackRelease = picked.ReleaseNumber;
            }
        }

        ScheduleDebouncedPreview();
    }

    private void UpdateSourceDependentUi()
    {
        ImagerySource src = SelectedSource;
        bool isWayback = src == ImagerySource.EsriWayback;
        bool isEox = src == ImagerySource.CopernicusCloudless;
        bool isCdse = src == ImagerySource.CopernicusCdse;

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
        CdseCredentialStore.ClearPrivateFile(_cdseCredFilePath);
        _cdseClientIdInput.Text = string.Empty;
        _cdseClientSecretInput.Text = string.Empty;
        RefreshCdseCredentialsFromStore(populateClientIdInput: false);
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
        var (rawText, modeIdx, cachedBbox) = await Dispatcher.UIThread.InvokeAsync(() =>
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
        return await Dispatcher.UIThread.InvokeAsync(() => _activeBbox);
    }

    private async Task SearchAndRenderAsync(CancellationToken ct)
    {
        _mainMapOverlay.ClearFailedTiles();
        GeoBoundingBox? bbox = await EnsureValidBboxOnUiAsync(ct);
        if (!bbox.HasValue)
        {
            return;
        }

        await SearchAndRenderForBboxAsync(bbox.Value, isAutoFollow: false, ct);
    }

    private async Task SearchAndRenderForBboxAsync(GeoBoundingBox bbox, bool isAutoFollow, CancellationToken ct)
    {
        var (startRaw, endRaw, source, maxCloud, lockRelease, matchAttrDate, dateField, lockedReleaseNum) =
            await Dispatcher.UIThread.InvokeAsync(() => (
                _startDateInput.Text,
                _endDateInput.Text,
                SelectedSource,
                (double)(_maxCloudInput.Value ?? (decimal)_settings.DefaultMaxCloud),
                _lockReleaseToggle.IsChecked == true,
                _matchAttrDateToggle.IsChecked == true,
                _dateFieldInput.Text,
                _lockedWaybackRelease));

        if (source == ImagerySource.CopernicusCdse)
        {
            await Dispatcher.UIThread.InvokeAsync(() => RefreshCdseCredentialsFromStore(populateClientIdInput: false));
            if (!_service.GetCdseCredentials().IsConfigured)
            {
                _lastStreamingSource = null;
                _mainMapOverlay.SetStreamingTileSource(null);
                RunOnUi(() => SetStatus(CdseNotConfiguredException.DefaultGuidanceMessage, isError: true));
                return;
            }
        }

        if (!TryParseDateRange(startRaw, endRaw, out DateOnly startDate, out DateOnly endDate, out string? dateErr))
        {
            RunOnUi(() => SetStatus($"⚠ {dateErr}", isError: true));
            return;
        }

        // Resolve target attribute date or layer year across ALL sources when auto-match is enabled.
        RoiResolver.TargetDateMatch dateMatch = default;
        if (matchAttrDate && !(source == ImagerySource.EsriWayback && lockRelease && lockedReleaseNum.HasValue))
        {
            dateMatch = await RoiResolver.TryResolveTargetDateAsync(_context, dateField, ct).ConfigureAwait(false);
        }

        string dateMatchNote = string.Empty;
        if (dateMatch.Found && source is ImagerySource.Sentinel2L2A or ImagerySource.LandsatC2L2 or ImagerySource.CopernicusCdse)
        {
            DateOnly today = DateOnly.FromDateTime(DateTime.UtcNow);
            if (dateMatch.IsYearOnly)
            {
                int targetYear = dateMatch.Year ?? dateMatch.Date.Year;
                (startDate, endDate) = ImageryDatePolicy.ComputeGrowingSeasonForYear(targetYear, today);
                dateMatchNote = $"（按{dateMatch.MatchedSource} {targetYear}年生长季自动匹配 {startDate:yyyy-MM-dd}~{endDate:yyyy-MM-dd}）";
            }
            else
            {
                (startDate, endDate) = ImageryDatePolicy.ComputeWindowAroundDate(dateMatch.Date, today, halfWindowDays: 45);
                dateMatchNote = $"（按 {dateMatch.MatchedSource}={dateMatch.Date:yyyy-MM-dd} 自动匹配 ±45天窗口）";
            }

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                _startDateInput.Text = startDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                _endDateInput.Text = endDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            });
        }

        // For Wayback auto-follow, reuse already-loaded release catalog so switching features is instant (0 catalog wait!)
        IReadOnlyList<ImageryScene> found;
        if (source == ImagerySource.EsriWayback && isAutoFollow && _scenes.Count > 0 && _scenes[0].Source == ImagerySource.EsriWayback)
        {
            found = _scenes;
        }
        else
        {
            found = await _service.SearchScenesAsync(source, bbox, startDate, endDate, maxCloud, limit: 24, ct);
        }

        int pickedIndex = 0;

        if (found.Count > 0 && source == ImagerySource.EsriWayback)
        {
            if (lockRelease && lockedReleaseNum.HasValue)
            {
                int foundLocked = FindReleaseIndex(found, lockedReleaseNum.Value);
                if (foundLocked >= 0)
                {
                    pickedIndex = foundLocked;
                    dateMatchNote = $"（已锁定期次 #{lockedReleaseNum.Value}）";
                }
            }
            else if (dateMatch.Found)
            {
                pickedIndex = FindClosestDateIndex(found, dateMatch.Date);
                dateMatchNote = dateMatch.IsYearOnly && dateMatch.Year.HasValue
                    ? $"（按{dateMatch.MatchedSource} {dateMatch.Year}年自动匹配）"
                    : $"（按 {dateMatch.MatchedSource}={dateMatch.Date:yyyy-MM-dd} 自动匹配）";
            }
        }
        else if (found.Count > 0 && source == ImagerySource.CopernicusCloudless && dateMatch.Found)
        {
            int targetYear = dateMatch.Year ?? dateMatch.Date.Year;
            int clampedYear = CopernicusEoxClient.ClampYear(targetYear);
            int matchedIdx = CopernicusEoxClient.FindMatchingYearIndex(found, clampedYear);
            if (matchedIdx >= 0)
            {
                pickedIndex = matchedIdx;
                dateMatchNote = clampedYear == targetYear
                    ? $"（按{dateMatch.MatchedSource} {targetYear}年自动匹配）"
                    : $"（按{dateMatch.MatchedSource} {targetYear}年自动夹紧至 {clampedYear}年）";
            }
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            _suppressAutoPreview = true;
            try
            {
                bool listChanged = !ReferenceEquals(_scenes, found);
                _scenes = found;
                if (listChanged)
                {
                    _sceneCombo.ItemsSource = found.Select(s => s.DisplayLabel).ToList();
                }

                if (found.Count > 0)
                {
                    int safeIdx = Math.Clamp(pickedIndex, 0, found.Count - 1);
                    _sceneCombo.SelectedIndex = safeIdx;
                    _mainMapOverlay.SetActiveScene(found[safeIdx]);
                    SetStatus($"已选定 {found[safeIdx].AcquiredUtc:yyyy-MM-dd} {dateMatchNote}，正在加载影像…", isError: false);
                }
                else
                {
                    SetStatus("未检索到符合条件的影像，请放宽日期或云量。", isError: true);
                }
            }
            finally
            {
                _suppressAutoPreview = false;
            }
        });

        if (found.Count > 0 && Volatile.Read(ref _disposed) == 0)
        {
            await RenderPreviewCoreAsync(overrideMaxPx: null, extraNote: dateMatchNote, ct);
        }
    }

    private Task RenderPreviewAsync(CancellationToken ct)
    {
        _mainMapOverlay.ClearFailedTiles();
        return RenderPreviewCoreAsync(overrideMaxPx: null, extraNote: string.Empty, ct);
    }

    private async Task RenderPreviewCoreAsync(int? overrideMaxPx, string extraNote, CancellationToken ct)
    {
        GeoBoundingBox? bbox = await EnsureValidBboxOnUiAsync(ct);
        if (!bbox.HasValue)
        {
            return;
        }

        var (scene, preset, maxPx) = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            int idx = _sceneCombo.SelectedIndex;
            ImageryScene? picked = idx >= 0 && idx < _scenes.Count ? _scenes[idx] : null;
            return (picked, SelectedPreset, overrideMaxPx ?? _settings.PreviewMaxPx);
        });

        if (scene is null)
        {
            RunOnUi(() => SetStatus("请先点击「查询并加载」。", isError: true));
            return;
        }

        // Resolve live streaming tile source first so main-map basemap starts streaming immediately
        // for Wayback, EOX, Planetary Computer multi-scene mosaic, and CDSE.
        StreamingTileSource? streamSource = await _service.ResolveStreamingTileSourceAsync(scene, bbox.Value, preset, ct);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            _lastStreamingSource = streamSource;
            if (streamSource is { IsValid: true })
            {
                _mainMapOverlay.SetStreamingTileSource(streamSource);
            }
            else
            {
                _mainMapOverlay.SetActiveScene(scene);
            }
        });

        RenderedImagery rendered = await _service.RenderPreviewAsync(scene, bbox.Value, preset, maxPx, ct);

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (Volatile.Read(ref _disposed) != 0)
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
        });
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

        Bitmap bmp = CreateBitmapFromBytes(displayPng);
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
        if (Volatile.Read(ref _disposed) != 0 || _lastDisplayPng is null || _lastRawRendered is null)
        {
            return;
        }

        if (_largeWindow is null)
        {
            var win = new LargeImageryWindow(
                hdReloadCallback: () => ExecuteAsync("正在高清重绘 (1024px)…", ct => RenderPreviewCoreAsync(PluginSettings.PreviewHardCapPx, string.Empty, ct)),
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
        string? url = _lastRawRendered?.XyzTileUrlTemplate;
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

    private async Task ExecuteAsync(string busyMessage, Func<CancellationToken, Task> work)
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

        SetBusy(true, busyMessage);
        try
        {
            await work(opCts.Token);
        }
        catch (OperationCanceledException)
        {
            RunOnUi(() => SetStatus("操作已取消。", isError: false));
        }
        catch (Exception ex)
        {
            CdseCredentials creds = _service.GetCdseCredentials();
            string safeMsg = CopernicusCdseClient.SanitizeSensitiveText(ex.Message, creds.ClientSecret);
            RunOnUi(() => SetStatus($"⚠ {safeMsg}", isError: true));
        }
        finally
        {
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

        _ = _previewDebounce.ScheduleAsync(async ct =>
        {
            if (!ct.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (!ct.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
                    {
                        _ = ExecuteAsync("正在刷新预览…", RenderPreviewAsync);
                    }
                });
            }
        });
    }

    private void CancelActiveOperation()
    {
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

    private void SetStatus(string message, bool isError)
    {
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

    private void RunOnUi(Action action)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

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

    private static string DefaultStartDateFor(ImagerySource src, DateOnly today) => src switch
    {
        ImagerySource.LandsatC2L2 => today.AddYears(-5).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        ImagerySource.EsriWayback => "2014-01-01",
        ImagerySource.CopernicusCloudless => $"{CopernicusEoxClient.MinYear}-01-01",
        _ => today.AddYears(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
    };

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

    private static bool TryParseDateRange(
        string? startRaw,
        string? endRaw,
        out DateOnly start,
        out DateOnly end,
        out string? error)
    {
        start = default;
        end = default;
        error = null;

        if (!DateOnly.TryParseExact((startRaw ?? string.Empty).Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out start))
        {
            error = "开始日期格式无效，请使用 YYYY-MM-DD。";
            return false;
        }

        if (!DateOnly.TryParseExact((endRaw ?? string.Empty).Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out end))
        {
            error = "结束日期格式无效，请使用 YYYY-MM-DD。";
            return false;
        }

        return true;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _context.ContextChanged -= _contextHandler;
        _mainMapOverlay.Dispose();
        _previewDebounce.Dispose();
        _selectionFollowDebounce.Dispose();
        _operationSlot.Dispose();
        _lifetimeCts.Cancel();
        _lifetimeCts.Dispose();

        void CleanupUi()
        {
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

        if (Dispatcher.UIThread.CheckAccess())
        {
            CleanupUi();
        }
        else
        {
            Dispatcher.UIThread.Post(CleanupUi);
        }
    }
}
