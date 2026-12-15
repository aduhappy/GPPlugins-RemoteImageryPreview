using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace RemoteImageryPreview.UI;

/// <summary>
/// Standalone resizable/maximizable Avalonia viewer window supporting smooth wheel zoom,
/// left-drag pan, single-period high-resolution inspection, and dual-period swipe or
/// synchronized side-by-side comparison. Owns its own cloned Bitmap instances so closing
/// or updating the sidebar never disposes bitmaps still rendered in this window.
/// </summary>
internal sealed class LargeImageryWindow : Window
{
    private const double MinZoom = 0.5;
    private const double MaxZoom = 12.0;

    private readonly ScaleTransform _scaleTransform = new(1.0, 1.0);
    private readonly TranslateTransform _translateTransform = new(0.0, 0.0);
    private readonly TransformGroup _sharedTransform;

    private readonly TextBlock _zoomText;
    private readonly TextBlock _infoText;
    private readonly Button _swipeModeButton;
    private readonly Button _sideBySideModeButton;
    private readonly Button _hdReloadButton;
    private readonly Grid _swipeBar;
    private readonly Slider _swipeSlider;
    private readonly TextBlock _swipePercentText;
    private readonly Border _viewportHost;
    private readonly Grid _swipeStage;
    private readonly Grid _sideBySideStage;

    private readonly Image _primaryImage;
    private readonly Image _swipeBeforeImage;
    private readonly Image _swipeAfterImage;
    private readonly Border _swipeDivider;
    private readonly TextBlock _swipeBeforeBadge;
    private readonly TextBlock _swipeAfterBadge;
    private readonly Image _sideBeforeImage;
    private readonly Image _sideAfterImage;
    private readonly TextBlock _sideBeforeHeader;
    private readonly TextBlock _sideAfterHeader;

    private readonly Func<Task>? _hdReloadCallback;
    private readonly Func<Task>? _exportCallback;

    private Bitmap? _ownedPrimary;
    private Bitmap? _ownedBefore;
    private Bitmap? _ownedAfter;

    private bool _isCompareMode;
    private bool _isSwipeMode = true;
    private bool _isPanning;
    private Point _lastPointerPos;

    public LargeImageryWindow(Func<Task>? hdReloadCallback, Func<Task>? exportCallback)
    {
        _hdReloadCallback = hdReloadCallback;
        _exportCallback = exportCallback;

        Title = "卫星影像大窗口查看";
        Width = 1140;
        Height = 820;
        MinWidth = 640;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _sharedTransform = new TransformGroup();
        _sharedTransform.Children.Add(_scaleTransform);
        _sharedTransform.Children.Add(_translateTransform);

        _zoomText = new TextBlock
        {
            Text = "缩放：100%",
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 12,
            MinWidth = 86,
        };
        _infoText = new TextBlock
        {
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 12,
            Opacity = 0.85,
        };

        var zoomOutBtn = new Button { Content = "－" };
        var zoomInBtn = new Button { Content = "＋" };
        var resetBtn = new Button { Content = "适应窗口" };
        _swipeModeButton = new Button { Content = "卷帘对比", IsVisible = false };
        _sideBySideModeButton = new Button { Content = "并排联动", IsVisible = false };
        _hdReloadButton = new Button { Content = "高清重绘 (1024px)", IsVisible = _hdReloadCallback != null };
        var exportBtn = new Button { Content = "导出 GeoTIFF", IsVisible = _exportCallback != null };

        zoomOutBtn.Click += (_, _) => AdjustZoom(1.0 / 1.25);
        zoomInBtn.Click += (_, _) => AdjustZoom(1.25);
        resetBtn.Click += (_, _) => ResetView();
        _swipeModeButton.Click += (_, _) => SetCompareLayout(swipe: true);
        _sideBySideModeButton.Click += (_, _) => SetCompareLayout(swipe: false);
        _hdReloadButton.Click += async (_, _) =>
        {
            if (_hdReloadCallback is null) return;
            _hdReloadButton.IsEnabled = false;
            try
            {
                await _hdReloadCallback();
            }
            finally
            {
                _hdReloadButton.IsEnabled = true;
            }
        };
        exportBtn.Click += async (_, _) =>
        {
            if (_exportCallback is null) return;
            exportBtn.IsEnabled = false;
            try
            {
                await _exportCallback();
            }
            finally
            {
                exportBtn.IsEnabled = true;
            }
        };

        var toolbar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Margin = new Thickness(10, 8, 10, 6),
            Children =
            {
                zoomOutBtn,
                zoomInBtn,
                resetBtn,
                _zoomText,
                _swipeModeButton,
                _sideBySideModeButton,
                _hdReloadButton,
                exportBtn,
            },
        };

        _swipeSlider = new Slider
        {
            Minimum = 0,
            Maximum = 100,
            Value = 50,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _swipePercentText = new TextBlock
        {
            Text = "卷帘位置：50%",
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 12,
            MinWidth = 96,
        };
        _swipeSlider.PropertyChanged += (_, e) =>
        {
            if (e.Property == Slider.ValueProperty)
            {
                UpdateSwipeClip();
            }
        };

        _swipeBar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,10,*,10,Auto"),
            Margin = new Thickness(10, 0, 10, 6),
            IsVisible = false,
        };
        var leftHint = new TextBlock { Text = "◀ 前时相 (Before)", FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center };
        var rightHint = new TextBlock { Text = "后时相 (After) ▶", FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(leftHint, 0);
        Grid.SetColumn(_swipeSlider, 2);
        Grid.SetColumn(_swipePercentText, 4);
        _swipeBar.Children.Add(leftHint);
        _swipeBar.Children.Add(_swipeSlider);
        _swipeBar.Children.Add(_swipePercentText);

        // Single-mode image
        _primaryImage = new Image
        {
            Stretch = Stretch.Uniform,
            RenderTransform = _sharedTransform,
            RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
        };

        // Swipe compare stage: After underneath, Before clipped on top
        _swipeAfterImage = new Image
        {
            Stretch = Stretch.Uniform,
            RenderTransform = _sharedTransform,
            RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
        };
        _swipeBeforeImage = new Image
        {
            Stretch = Stretch.Uniform,
            RenderTransform = _sharedTransform,
            RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
        };
        _swipeDivider = new Border
        {
            Width = 2,
            Background = new SolidColorBrush(Color.FromArgb(220, 255, 220, 40)),
            HorizontalAlignment = HorizontalAlignment.Left,
            IsHitTestVisible = false,
        };
        _swipeBeforeBadge = MakeOverlayBadge("前时相 (Before)", HorizontalAlignment.Left);
        _swipeAfterBadge = MakeOverlayBadge("后时相 (After)", HorizontalAlignment.Right);

        _swipeStage = new Grid
        {
            ClipToBounds = true,
            IsVisible = false,
            Children =
            {
                _swipeAfterImage,
                _swipeBeforeImage,
                _swipeDivider,
                _swipeBeforeBadge,
                _swipeAfterBadge,
            },
        };
        _swipeStage.SizeChanged += (_, _) => UpdateSwipeClip();

        // Side-by-side synchronized stage
        _sideBeforeHeader = new TextBlock { Text = "前时相 (Before)", FontSize = 12, FontWeight = FontWeight.SemiBold, Margin = new Thickness(4, 2) };
        _sideAfterHeader = new TextBlock { Text = "后时相 (After)", FontSize = 12, FontWeight = FontWeight.SemiBold, Margin = new Thickness(4, 2) };
        _sideBeforeImage = new Image
        {
            Stretch = Stretch.Uniform,
            RenderTransform = _sharedTransform,
            RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
        };
        _sideAfterImage = new Image
        {
            Stretch = Stretch.Uniform,
            RenderTransform = _sharedTransform,
            RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
        };

        _sideBySideStage = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,6,*"),
            IsVisible = false,
        };
        var leftPane = BuildSidePane(_sideBeforeHeader, _sideBeforeImage);
        var rightPane = BuildSidePane(_sideAfterHeader, _sideAfterImage);
        Grid.SetColumn(leftPane, 0);
        Grid.SetColumn(rightPane, 2);
        _sideBySideStage.Children.Add(leftPane);
        _sideBySideStage.Children.Add(rightPane);

        var stageContainer = new Grid
        {
            Children = { _primaryImage, _swipeStage, _sideBySideStage },
        };

        _viewportHost = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(22, 24, 28)),
            ClipToBounds = true,
            Margin = new Thickness(10, 0, 10, 6),
            CornerRadius = new CornerRadius(6),
            Child = stageContainer,
        };

        _viewportHost.PointerWheelChanged += OnViewportWheel;
        _viewportHost.PointerPressed += OnViewportPointerPressed;
        _viewportHost.PointerMoved += OnViewportPointerMoved;
        _viewportHost.PointerReleased += OnViewportPointerReleased;
        _viewportHost.DoubleTapped += (_, _) => ResetView();

        var footerBar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,12,Auto"),
            Margin = new Thickness(10, 0, 10, 8),
        };
        var tipText = new TextBlock
        {
            Text = "滚轮缩放 · 左键拖拽平移 · 双击重置 · 导出 GeoTIFF 后拖入主地图窗口可与矢量叠加",
            FontSize = 11,
            Opacity = 0.72,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(_infoText, 0);
        Grid.SetColumn(tipText, 2);
        footerBar.Children.Add(_infoText);
        footerBar.Children.Add(tipText);

        var rootGrid = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto"),
        };
        Grid.SetRow(toolbar, 0);
        Grid.SetRow(_swipeBar, 1);
        Grid.SetRow(_viewportHost, 2);
        Grid.SetRow(footerBar, 3);
        rootGrid.Children.Add(toolbar);
        rootGrid.Children.Add(_swipeBar);
        rootGrid.Children.Add(_viewportHost);
        rootGrid.Children.Add(footerBar);

        Content = rootGrid;
        Closed += (_, _) => DisposeOwnedBitmaps();
    }

    public void ShowSingle(byte[] pngBytes, string titleCaption, string detailLine)
    {
        _isCompareMode = false;
        Bitmap bmp = DecodeBitmap(pngBytes);
        ReplaceBitmap(ref _ownedPrimary, _primaryImage, bmp);
        ReplaceBitmap(ref _ownedBefore, _swipeBeforeImage, null);
        ReplaceBitmap(ref _ownedAfter, _swipeAfterImage, null);
        _sideBeforeImage.Source = null;
        _sideAfterImage.Source = null;

        _primaryImage.IsVisible = true;
        _swipeStage.IsVisible = false;
        _sideBySideStage.IsVisible = false;
        _swipeModeButton.IsVisible = false;
        _sideBySideModeButton.IsVisible = false;
        _swipeBar.IsVisible = false;
        _hdReloadButton.IsVisible = _hdReloadCallback != null;

        Title = $"卫星影像大窗口 — {titleCaption}";
        _infoText.Text = detailLine;
        ResetView();
    }

    public void ShowComparison(
        byte[] beforePng,
        string beforeLabel,
        byte[] afterPng,
        string afterLabel,
        string detailLine)
    {
        _isCompareMode = true;
        Bitmap beforeBmp = DecodeBitmap(beforePng);
        Bitmap afterBmp = DecodeBitmap(afterPng);

        ReplaceBitmap(ref _ownedPrimary, _primaryImage, null);
        ReplaceBitmap(ref _ownedBefore, _swipeBeforeImage, beforeBmp);
        ReplaceBitmap(ref _ownedAfter, _swipeAfterImage, afterBmp);
        _sideBeforeImage.Source = beforeBmp;
        _sideAfterImage.Source = afterBmp;

        _swipeBeforeBadge.Text = $"◀ {beforeLabel}";
        _swipeAfterBadge.Text = $"{afterLabel} ▶";
        _sideBeforeHeader.Text = $"前时相：{beforeLabel}";
        _sideAfterHeader.Text = $"后时相：{afterLabel}";

        _primaryImage.IsVisible = false;
        _swipeModeButton.IsVisible = true;
        _sideBySideModeButton.IsVisible = true;
        _hdReloadButton.IsVisible = false;

        Title = $"卫星影像双期大窗口对比 — {beforeLabel} vs {afterLabel}";
        _infoText.Text = detailLine;

        SetCompareLayout(swipe: _isSwipeMode);
        ResetView();
    }

    private void SetCompareLayout(bool swipe)
    {
        _isSwipeMode = swipe;
        if (!_isCompareMode)
        {
            return;
        }

        _swipeStage.IsVisible = swipe;
        _swipeBar.IsVisible = swipe;
        _sideBySideStage.IsVisible = !swipe;
        if (swipe)
        {
            UpdateSwipeClip();
        }
    }

    private void UpdateSwipeClip()
    {
        double pct = Math.Clamp(_swipeSlider.Value, 0.0, 100.0);
        _swipePercentText.Text = string.Format(CultureInfo.InvariantCulture, "卷帘位置：{0:F0}%", pct);

        double width = _swipeStage.Bounds.Width;
        double height = _swipeStage.Bounds.Height;
        if (width <= 1 || height <= 1)
        {
            return;
        }

        double splitX = width * (pct / 100.0);
        _swipeBeforeImage.Clip = new RectangleGeometry(new Rect(0, 0, splitX, height));
        _swipeDivider.Margin = new Thickness(Math.Max(0, splitX - 1), 0, 0, 0);
    }

    private void AdjustZoom(double factor)
    {
        double next = Math.Clamp(_scaleTransform.ScaleX * factor, MinZoom, MaxZoom);
        _scaleTransform.ScaleX = next;
        _scaleTransform.ScaleY = next;
        _zoomText.Text = string.Format(CultureInfo.InvariantCulture, "缩放：{0:F0}%", next * 100.0);
    }

    private void ResetView()
    {
        _scaleTransform.ScaleX = 1.0;
        _scaleTransform.ScaleY = 1.0;
        _translateTransform.X = 0.0;
        _translateTransform.Y = 0.0;
        _zoomText.Text = "缩放：100%";
        if (_isCompareMode && _isSwipeMode)
        {
            UpdateSwipeClip();
        }
    }

    private void OnViewportWheel(object? sender, PointerWheelEventArgs e)
    {
        double factor = e.Delta.Y >= 0 ? 1.18 : (1.0 / 1.18);
        AdjustZoom(factor);
        e.Handled = true;
    }

    private void OnViewportPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(_viewportHost).Properties.IsLeftButtonPressed)
        {
            _isPanning = true;
            _lastPointerPos = e.GetPosition(_viewportHost);
            e.Pointer.Capture(_viewportHost);
            e.Handled = true;
        }
    }

    private void OnViewportPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_isPanning)
        {
            return;
        }

        Point current = e.GetPosition(_viewportHost);
        Vector delta = current - _lastPointerPos;
        _lastPointerPos = current;
        _translateTransform.X += delta.X;
        _translateTransform.Y += delta.Y;
        e.Handled = true;
    }

    private void OnViewportPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_isPanning)
        {
            _isPanning = false;
            e.Pointer.Capture(null);
            e.Handled = true;
        }
    }

    private static Grid BuildSidePane(TextBlock header, Image img)
    {
        var imgWrap = new Border
        {
            ClipToBounds = true,
            Background = new SolidColorBrush(Color.FromRgb(18, 20, 24)),
            Child = img,
        };
        var g = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*"),
        };
        Grid.SetRow(header, 0);
        Grid.SetRow(imgWrap, 1);
        g.Children.Add(header);
        g.Children.Add(imgWrap);
        return g;
    }

    private static TextBlock MakeOverlayBadge(string text, HorizontalAlignment alignment) =>
        new()
        {
            Text = text,
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            Foreground = Brushes.White,
            Background = new SolidColorBrush(Color.FromArgb(170, 0, 0, 0)),
            Padding = new Thickness(8, 4),
            Margin = new Thickness(10),
            HorizontalAlignment = alignment,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
        };

    private static Bitmap DecodeBitmap(byte[] pngBytes)
    {
        using var ms = new MemoryStream(pngBytes, writable: false);
        return new Bitmap(ms);
    }

    private static void ReplaceBitmap(ref Bitmap? slot, Image control, Bitmap? next)
    {
        Bitmap? old = slot;
        slot = next;
        control.Source = next;
        old?.Dispose();
    }

    private void DisposeOwnedBitmaps()
    {
        _sideBeforeImage.Source = null;
        _sideAfterImage.Source = null;
        ReplaceBitmap(ref _ownedPrimary, _primaryImage, null);
        ReplaceBitmap(ref _ownedBefore, _swipeBeforeImage, null);
        ReplaceBitmap(ref _ownedAfter, _swipeAfterImage, null);
    }
}
