using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using NovaLink.Lumen.Controls;
using System;
using Windows.System;
using Windows.UI;

namespace NovaLink.Lumen.Views.Dialogs;

/// <summary>
/// 图片全屏查看器：快讯配图、模组截图、论坛配图共用。
/// 先用缩略图立刻出画面，再在后台加载原图，加载完成时淡入替换，避免"先黑屏再突然出现"。
/// </summary>
public static class ImageViewer
{
    private const double FadeMilliseconds = 220;

    /// <summary>在当前弹窗之上打开全屏图片预览；地址不合法时静默忽略。</summary>
    public static void Show(GlassModal modal, string? url) => Show(modal, url, null, null);

    /// <summary>用缩略图占位、原图加载完成后淡入替换。</summary>
    public static void Show(GlassModal modal, string? previewUrl, string? fullUrl) => Show(modal, previewUrl, fullUrl, null);

    /// <summary>独立开一个全屏玻璃弹窗看大图（论坛这类没有现成弹窗的页面用）。</summary>
    public static void ShowFullscreen(string? previewUrl, string? fullUrl = null)
    {
        var host = GlassModal.Show("", null, 1280, takeover: true);
        host.HideHeader();
        host.HideButtons();
        host.SetCloseAllowed(true);
        Show(host, previewUrl, fullUrl, () => host.Close());
    }

    private static void Show(GlassModal modal, string? previewUrl, string? fullUrl, Action? close)
    {
        if (modal is null || modal.IsClosed) return;
        var preview = Normalize(previewUrl) ?? Normalize(fullUrl);
        if (preview is null) return;
        var full = Normalize(fullUrl);
        // 原图和缩略图一样就没必要两段加载。
        if (full is not null && string.Equals(full, preview, StringComparison.OrdinalIgnoreCase)) full = null;
        close ??= modal.ClearOverlay;

        // 背景跟随主题：浅色用近白遮罩，深色用近黑遮罩（之前两种主题都用深色，浅色下会显得"整个屏幕黑了"）。
        var lightBackdrop = ThemeManager.IsLight;
        var overlay = new Grid
        {
            Background = new SolidColorBrush(lightBackdrop
                ? Color.FromArgb(0xF2, 0xF4, 0xF8, 0xFC)
                : Color.FromArgb(0xF4, 0x03, 0x07, 0x0D)),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            IsTabStop = true,
            UseSystemFocusVisuals = false
        };
        AutomationProperties.SetAutomationId(overlay, "ImageViewerOverlay");

        // 两层图：thumb 立刻显示，full 加载好后淡入盖上去。
        var thumb = new Image
        {
            Stretch = Stretch.Uniform,
            Margin = new Thickness(48, 56, 48, 56),
            Opacity = 1
        };
        AutomationProperties.SetAutomationId(thumb, "ImageViewerImage");

        var fullImage = new Image
        {
            Stretch = Stretch.Uniform,
            Margin = new Thickness(48, 56, 48, 56),
            Opacity = 0f,
            Visibility = Visibility.Collapsed
        };
        AutomationProperties.SetAutomationId(fullImage, "ImageViewerImageFull");

        var spinner = new ProgressRing
        {
            IsActive = true,
            Width = 30,
            Height = 30,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = lightBackdrop ? ThemeManager.BrushText : new SolidColorBrush(Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF))
        };
        var loadingText = new TextBlock
        {
            Text = "正在加载原图…",
            FontSize = 11,
            Margin = new Thickness(0, 0, 0, 10),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Foreground = lightBackdrop ? ThemeManager.BrushTextSecondary : new SolidColorBrush(Color.FromArgb(0xC0, 0xFF, 0xFF, 0xFF))
        };
        var loading = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 8,
            Children = { spinner, loadingText }
        };
        loadingText.Margin = new Thickness(0);
        AutomationProperties.SetAutomationId(loading, "ImageViewerLoading");

        var fallback = new TextBlock
        {
            Text = "该图片无法显示",
            FontSize = 13,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = lightBackdrop ? ThemeManager.BrushTextSecondary : new SolidColorBrush(Color.FromArgb(0xB0, 0xFF, 0xFF, 0xFF)),
            Visibility = Visibility.Collapsed
        };

        thumb.ImageFailed += (_, _) =>
        {
            thumb.Visibility = Visibility.Collapsed;
            if (full is null) fallback.Visibility = Visibility.Visible;
        };
        fullImage.ImageFailed += (_, _) =>
        {
            // 原图取不到就保留缩略图，别把画面清空。
            fullImage.Visibility = Visibility.Collapsed;
            loading.Visibility = Visibility.Collapsed;
        };

        // 缩放容器：滚轮缩放、按住拖动平移。图片本身仍是 Stretch=Uniform 铺满，缩放由 ScrollViewer 负责。
        var canvas = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        canvas.Children.Add(thumb);
        canvas.Children.Add(fullImage);

        var zoomHost = new ScrollViewer
        {
            Content = canvas,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            ZoomMode = ZoomMode.Enabled,
            MinZoomFactor = 0.5f,
            MaxZoomFactor = 8f,
            HorizontalScrollMode = ScrollMode.Enabled,
            VerticalScrollMode = ScrollMode.Enabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = new SolidColorBrush(Color.FromArgb(0x01, 0, 0, 0))
        };
        AutomationProperties.SetAutomationId(zoomHost, "ImageViewerZoomHost");
        overlay.Children.Add(zoomHost);
        overlay.Children.Add(fallback);
        overlay.Children.Add(loading);

        var closeButton = new Button
        {
            Content = "关闭预览",
            Height = 32,
            Padding = new Thickness(16, 0, 16, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 52, 24, 0),
            CornerRadius = new CornerRadius(10),
            FontSize = 10.5,
            BorderThickness = new Thickness(1),
            BorderBrush = ThemeManager.Brush("BrushGlassRim", ThemeManager.CardBorder),
            Background = ThemeManager.Brush("BrushField", ThemeManager.ControlFill),
            Foreground = ThemeManager.BrushText
        };
        Motion.Hover(closeButton, 1.03f, 0f);
        AutomationProperties.SetAutomationId(closeButton, "ImageViewerClose");
        AutomationProperties.SetName(closeButton, "关闭图片预览");
        ToolTipService.SetToolTip(closeButton, "关闭预览（Esc）");
        closeButton.Click += (_, _) => close();
        overlay.Children.Add(closeButton);

        // ── 缩放工具条（左上）：－ / 100% / ＋ / 适应窗口 ─────────────────
        var zoomLabel = new TextBlock
        {
            Text = "100%",
            FontSize = 10.5,
            Width = 46,
            TextAlignment = TextAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ThemeManager.BrushText
        };
        AutomationProperties.SetAutomationId(zoomLabel, "ImageViewerZoomLabel");

        Button ZoomChip(string text, string tip, string automationId)
        {
            var chip = new Button
            {
                Content = text,
                Height = 28,
                MinWidth = 32,
                Padding = new Thickness(8, 0, 8, 0),
                CornerRadius = new CornerRadius(9),
                FontSize = 11,
                BorderThickness = new Thickness(1),
                BorderBrush = ThemeManager.Brush("BrushGlassRim", ThemeManager.CardBorder),
                Background = ThemeManager.Brush("BrushField", ThemeManager.ControlFill),
                Foreground = ThemeManager.BrushText
            };
            Motion.Hover(chip, 1.03f, 0f);
            AutomationProperties.SetAutomationId(chip, automationId);
            ToolTipService.SetToolTip(chip, tip);
            return chip;
        }

        void ApplyZoom(double factor)
        {
            var next = (float)Math.Clamp(factor, zoomHost.MinZoomFactor, zoomHost.MaxZoomFactor);
            if (Math.Abs(next - zoomHost.ZoomFactor) < 0.001f) return;
            zoomHost.ChangeView(null, null, next, false);
            zoomLabel.Text = (int)Math.Round(next * 100) + "%";
        }

        var zoomOut = ZoomChip("－", "缩小（滚轮向下 / 减号）", "ImageViewerZoomOut");
        var zoomReset = ZoomChip("1:1", "恢复原始大小", "ImageViewerZoomReset");
        var zoomIn = ZoomChip("＋", "放大（滚轮向上 / 加号）", "ImageViewerZoomIn");
        zoomOut.Click += (_, _) => ApplyZoom(zoomHost.ZoomFactor / 1.25);
        zoomReset.Click += (_, _) => ApplyZoom(1);
        zoomIn.Click += (_, _) => ApplyZoom(zoomHost.ZoomFactor * 1.25);

        var zoomBar = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(24, 52, 0, 0),
            Padding = new Thickness(6, 4, 6, 4),
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            BorderBrush = ThemeManager.Brush("BrushGlassRim", ThemeManager.CardBorder),
            Background = ThemeManager.Brush("BrushField", ThemeManager.ControlFill),
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                Children = { zoomOut, zoomLabel, zoomIn, zoomReset }
            }
        };
        overlay.Children.Add(zoomBar);

        // 滚轮缩放
        zoomHost.PointerWheelChanged += (_, e) =>
        {
            var delta = e.GetCurrentPoint(zoomHost).Properties.MouseWheelDelta;
            if (delta == 0) return;
            ApplyZoom(zoomHost.ZoomFactor * (delta > 0 ? 1.15 : 1 / 1.15));
            e.Handled = true;
        };

        // 放大状态下按住拖动平移
        uint? panPointer = null;
        double panStartX = 0, panStartY = 0, panOriginH = 0, panOriginV = 0;
        zoomHost.PointerPressed += (_, e) =>
        {
            if (zoomHost.ZoomFactor <= 1.01) return;
            var point = e.GetCurrentPoint(zoomHost);
            if (!point.Properties.IsLeftButtonPressed) return;
            panPointer = e.Pointer.PointerId;
            panStartX = point.Position.X;
            panStartY = point.Position.Y;
            panOriginH = zoomHost.HorizontalOffset;
            panOriginV = zoomHost.VerticalOffset;
            zoomHost.CapturePointer(e.Pointer);
            e.Handled = true;
        };
        zoomHost.PointerMoved += (_, e) =>
        {
            if (panPointer is null || e.Pointer.PointerId != panPointer) return;
            var point = e.GetCurrentPoint(zoomHost);
            zoomHost.ChangeView(
                panOriginH - (point.Position.X - panStartX),
                panOriginV - (point.Position.Y - panStartY),
                null,
                true);
            e.Handled = true;
        };
        zoomHost.PointerReleased += (_, e) =>
        {
            if (panPointer is null) return;
            panPointer = null;
            zoomHost.ReleasePointerCapture(e.Pointer);
        };
        // 双击还原 / 放大到 2×
        zoomHost.DoubleTapped += (_, e) =>
        {
            ApplyZoom(zoomHost.ZoomFactor > 1.2 ? 1 : 2);
            e.Handled = true;
        };

        var hint = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 20),
            Padding = new Thickness(14, 7, 14, 7),
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            BorderBrush = ThemeManager.Brush("BrushGlassRim", ThemeManager.CardBorder),
            Background = ThemeManager.Brush("BrushField", ThemeManager.ControlFill),
            IsHitTestVisible = false,
            Child = new TextBlock
            {
                Text = "滚轮缩放 · 放大后拖动平移 · 双击还原 · 点空白或 Esc 关闭",
                FontSize = 11,
                Foreground = ThemeManager.BrushTextSecondary
            }
        };
        overlay.Children.Add(hint);

        overlay.Tapped += (_, e) =>
        {
            if (ReferenceEquals(e.OriginalSource, overlay)) close();
        };
        overlay.KeyDown += (_, e) =>
        {
            switch (e.Key)
            {
                case VirtualKey.Escape:
                    close();
                    break;
                case VirtualKey.Add:
                    ApplyZoom(zoomHost.ZoomFactor * 1.25);
                    break;
                case VirtualKey.Subtract:
                    ApplyZoom(zoomHost.ZoomFactor / 1.25);
                    break;
                case VirtualKey.Number0:
                    ApplyZoom(1);
                    break;
                default:
                    return;
            }
            e.Handled = true;
        };
        overlay.Loaded += (_, _) => overlay.Focus(FocusState.Programmatic);

        // 缩略图先上屏（本地/边缘缓存命中时几乎瞬时）。
        var previewSource = new BitmapImage { UriSource = new Uri(preview) };
        thumb.Source = previewSource;

        if (full is null)
        {
            loading.Visibility = Visibility.Collapsed;
        }
        else
        {
            var fullSource = new BitmapImage { UriSource = new Uri(full) };
            fullSource.ImageOpened += (_, _) =>
            {
                fullImage.Visibility = Visibility.Visible;
                FadeTo(fullImage, 1, FadeMilliseconds, () => thumb.Visibility = Visibility.Collapsed);
                loading.Visibility = Visibility.Collapsed;
            };
            fullImage.Source = fullSource;
        }

        modal.ShowOverlay(overlay);
    }

    private static string? Normalize(string? url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.AbsoluteUri : null;

    /// <summary>合成器级淡入：只改 Opacity，不触发布局。</summary>
    private static void FadeTo(FrameworkElement element, double to, double milliseconds, Action? done = null)
    {
        var storyboard = new Storyboard();
        var animation = new DoubleAnimation
        {
            To = to,
            Duration = new Duration(TimeSpan.FromMilliseconds(milliseconds)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(animation, element);
        Storyboard.SetTargetProperty(animation, "Opacity");
        storyboard.Children.Add(animation);
        if (done is not null) storyboard.Completed += (_, _) => done();
        storyboard.Begin();
    }
}
