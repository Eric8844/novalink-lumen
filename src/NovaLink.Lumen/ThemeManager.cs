using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace NovaLink.Lumen;

/// <summary>Central light/dark palette. Brushes are mutated in place so StaticResource controls update without reloading pages.</summary>
public static class ThemeManager
{
    private static bool _initialized;

    public static bool IsLight { get; private set; }

    /// <summary>卡片材质：solid=纯黑，acrylic=亚克力（默认），frosted=磨砂，clear=通透。</summary>
    public static string CardStyle => "acrylic"; // 卡片样式选项已移除，固定使用系统亚克力

    /// <summary>按当前 CardStyle 生成卡片/行卡的底刷。纯黑是真的纯色刷，不是「很浓的亚克力」。</summary>
    private static Brush MakeCardBrush(bool row)
    {
        var alphaShift = row ? 0.06 : 0.0;
        switch (CardStyle)
        {
            case "solid":
                return new SolidColorBrush(IsLight
                    ? Color.FromArgb(0xF7, 0xFF, 0xFF, 0xFF)
                    : Color.FromArgb(0xF7, 0x00, 0x00, 0x00));
            case "frosted":
                // 磨砂：亚克力 + 更浓的乳白雾层，透光但看不清背景细节。
                return new AcrylicBrush
                {
                    TintColor = IsLight ? Color.FromArgb(0xFF, 0xFA, 0xFB, 0xFD) : Color.FromArgb(0xFF, 0x3A, 0x45, 0x53),
                    TintOpacity = 0.82 - alphaShift,
                    TintLuminosityOpacity = 0.95 - alphaShift,
                    FallbackColor = IsLight ? Color.FromArgb(0xF0, 0xF3, 0xF6, 0xFA) : Color.FromArgb(0xF0, 0x18, 0x20, 0x2C)
                };
            case "clear":
                return new AcrylicBrush
                {
                    TintColor = IsLight ? Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xFF, 0x0B, 0x12, 0x20),
                    TintOpacity = Math.Max(0.04, 0.14 - alphaShift),
                    TintLuminosityOpacity = Math.Max(0.05, 0.30 - alphaShift),
                    FallbackColor = IsLight ? Color.FromArgb(0xB8, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xB8, 0x0B, 0x12, 0x20)
                };
            default:
                return new AcrylicBrush
                {
                    TintColor = IsLight ? Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xFF, 0x0B, 0x12, 0x20),
                    TintOpacity = (IsLight ? 0.42 : 0.32) - alphaShift,
                    TintLuminosityOpacity = (IsLight ? 0.92 : 0.62) - alphaShift,
                    FallbackColor = IsLight ? Color.FromArgb(0xF2, 0xF7, 0xFA, 0xFD) : Color.FromArgb(0xE6, 0x0B, 0x12, 0x20)
                };
        }
    }

    /// <summary>
    /// 把「卡片样式」真正写进可视树：样式里是 StaticResource，改 brush 数值只能微调，
    /// 想从亚克力切成纯黑必须换掉 Border.Background 本身。导航后与切换样式时各跑一次。
    /// </summary>
    /// <summary>已被「卡片样式」接管的 Border：切换样式时它们要一起重刷，不能靠类型判断。</summary>
    private static readonly ConditionalWeakTable<Border, string> ManagedBorders = new();
    /// <summary>上一次材质替换命中了多少个 Border（诊断用）。</summary>
    public static int ReplacedBorders { get; private set; }

    public static void ApplyCardMaterial(DependencyObject? root)
    {
        if (root is null) return;
        var card = MakeCardBrush(false);
        var row = MakeCardBrush(true);
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Border border)
            {
                // 已经被接管的卡片一律重刷：纯黑那档它的 Background 已是 SolidColorBrush，
                // 若仍按「是不是 AcrylicBrush」判断就会被漏掉 —— 表现为「有的卡片改了、有的没改」。
                var managed = ManagedBorders.TryGetValue(border, out _);
                if (managed || border.Background is AcrylicBrush)
                {
                    if (!managed) ManagedBorders.Add(border, string.Empty);
                    var radius = border.CornerRadius.TopLeft;
                    border.Background = radius >= 20 ? card : row;
                    ReplacedBorders++;
                }
            }
            ApplyCardMaterial(child);
        }
    }
    /// <summary>卡片底色的染色浓度（越大越实、越接近纯色）。</summary>
    private static double CardStyleTint(string style, bool light) => style switch
    {
        "solid" => light ? 0.93 : 0.95,
        "frosted" => light ? 0.62 : 0.55,
        "clear" => light ? 0.18 : 0.14,
        _ => light ? 0.40 : 0.30
    };

    /// <summary>亮度层强度（磨砂靠它压出雾感，纯黑则一起拉满）。</summary>
    private static double CardStyleLuminosity(string style, bool light) => style switch
    {
        "solid" => light ? 0.96 : 0.96,
        "frosted" => light ? 0.80 : 0.72,
        "clear" => light ? 0.55 : 0.30,
        _ => light ? 0.90 : 0.46
    };
    public static Color Accent { get; private set; } = Color.FromArgb(0xFF, 0x7C, 0xEB, 0xD6);
    public static event EventHandler? Changed;

    public static Color Background => IsLight ? Color.FromArgb(0xFF, 0xF2, 0xF6, 0xFA) : Color.FromArgb(0xFF, 0x04, 0x06, 0x0B);
    public static Color Text => IsLight ? Color.FromArgb(0xFF, 0x12, 0x1B, 0x27) : Color.FromArgb(0xFF, 0xF3, 0xF7, 0xFE);
    public static Color TextSecondary => IsLight ? Color.FromArgb(0xFF, 0x4D, 0x5F, 0x75) : Color.FromArgb(0xFF, 0x91, 0xA0, 0xB8);
    public static Color TextTertiary => IsLight ? Color.FromArgb(0xFF, 0x78, 0x8A, 0x9F) : Color.FromArgb(0xFF, 0x5E, 0x6B, 0x81);
    public static Color CardSurface => IsLight ? Color.FromArgb(0xFF, 0xF9, 0xFC, 0xFE) : Color.FromArgb(0xFA, 0x0A, 0x11, 0x1E);
    public static Color CardBorder => IsLight ? Color.FromArgb(0xD8, 0xC9, 0xD8, 0xE5) : Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF);
    public static Color Dim => IsLight ? Color.FromArgb(0x88, 0xD9, 0xE5, 0xEF) : Color.FromArgb(0xC4, 0x02, 0x04, 0x08);
    public static Color ControlFill => IsLight ? Color.FromArgb(0xB8, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF);
    public static Color ControlBorder => IsLight ? Color.FromArgb(0x28, 0x1B, 0x2B, 0x3A) : Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF);

    public static void Initialize(string? theme, string? accent = null)
    {
        IsLight = string.Equals(theme, "light", StringComparison.OrdinalIgnoreCase);
        Accent = ParseColor(accent) ?? DefaultAccent(IsLight);
        _initialized = true;
        ApplyResources();
    }

    public static void Apply(string? theme, string? accent = null)
    {
        var light = string.Equals(theme, "light", StringComparison.OrdinalIgnoreCase);
        var changed = !_initialized || light != IsLight;
        IsLight = light;
        if (ParseColor(accent) is { } parsed) Accent = parsed;
        _initialized = true;
        ApplyResources();
        MainWindow.Current?.ApplyTheme(light);
        Views.ShellPage.Current?.ApplyTheme(light);
        RefreshCardMaterials();
        if (changed) Changed?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>
    /// 卡片底色是逐个 Border 写死的 brush，换主题/换卡片样式时必须整树重刷一遍，
    /// 否则浅色下这些卡片（比如设置左栏）还是深色，只有文字跟着变了。
    /// </summary>
    private static void RefreshCardMaterials()
    {
        try
        {
            if (Views.ShellPage.Current is { } shell) ApplyCardMaterial(shell);
        }
        catch (Exception ex)
        {
            Services.AppLog.Warn("theme", "重刷卡片材质失败：" + ex.Message);
        }
    }

    public static void ApplyAccent(string? accent)
    {
        if (ParseColor(accent) is not { } parsed) return;
        var changed = !parsed.Equals(Accent);
        Accent = parsed;
        ApplyResources();
        if (changed) Changed?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>
    /// Returns the live theme brush for a resource key (so code-built dialogs follow light/dark
    /// switches without caching a frozen color), falling back to a solid brush of <paramref name="fallback"/>.
    /// </summary>
    public static Brush Brush(string key, Color fallback)
    {
        try
        {
            if (Application.Current?.Resources is { } r && TryFind(r, key, out var value) && value is Brush brush)
                return brush;
        }
        catch { }
        return new SolidColorBrush(fallback);
    }

    public static Brush BrushText => Brush("BrushText", Text);
    public static Brush BrushTextSecondary => Brush("BrushTextSecondary", TextSecondary);
    public static Brush BrushTextTertiary => Brush("BrushTextTertiary", TextTertiary);
    public static Brush BrushAccent => Brush("BrushMint", Accent);
    public static Brush BrushDanger => Brush("BrushDanger", IsLight ? Color.FromArgb(0xFF, 0xD1, 0x3F, 0x62) : Color.FromArgb(0xFF, 0xFF, 0x6B, 0x8A));
    public static Brush BrushCardBorder => Brush("BrushBorderSubtle", ControlBorder);
    public static Brush BrushGlassCard => Brush("BrushGlassCard", CardSurface);

    public static Color DefaultAccent(bool light) => light
        ? Color.FromArgb(0xFF, 0x0C, 0x94, 0x80)
        : Color.FromArgb(0xFF, 0x7C, 0xEB, 0xD6);

    private static Color? ParseColor(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = value.Trim();
        if (text.Equals("aurora", StringComparison.OrdinalIgnoreCase)) return null;
        if (!text.StartsWith('#')) text = "#" + text;
        try
        {
            if (text.Length == 7)
                return Color.FromArgb(0xFF,
                    Convert.ToByte(text.Substring(1, 2), 16),
                    Convert.ToByte(text.Substring(3, 2), 16),
                    Convert.ToByte(text.Substring(5, 2), 16));
            if (text.Length == 9)
                return Color.FromArgb(
                    Convert.ToByte(text.Substring(1, 2), 16),
                    Convert.ToByte(text.Substring(3, 2), 16),
                    Convert.ToByte(text.Substring(5, 2), 16),
                    Convert.ToByte(text.Substring(7, 2), 16));
        }
        catch { }
        return null;
    }

    private static void ApplyResources()
    {
        var r = Application.Current.Resources;
        if (r is null) return;

        // Keep the picked hue, but nudge very bright accents darker in light mode so
        // accent-coloured text and 1px highlights stay readable on white glass.
        var accent = IsLight && Luminance(Accent) > 0.70 ? Shift(Accent, 0, 0.02, -0.20) : Accent;
        var accentLight = Shift(accent, -7, -0.04, 0.20);
        var accentAlt = Shift(accent, 24, 0.04, 0.10);
        var accentSky = Shift(accent, -32, 0.06, 0.24);

        SetSolid(r, "BrushBg", Background);
        SetSolid(r, "BrushText", Text);
        SetSolid(r, "BrushTextSecondary", TextSecondary);
        SetSolid(r, "BrushTextTertiary", TextTertiary);
        SetSolid(r, "BrushMint", accent);
        SetSolid(r, "BrushViolet", accentAlt);
        SetSolid(r, "BrushSky", accentSky);
        SetSolid(r, "BrushDanger", IsLight ? Color.FromArgb(0xFF, 0xD1, 0x3F, 0x62) : Color.FromArgb(0xFF, 0xFF, 0x6B, 0x8A));
        SetSolid(r, "BrushStroke", IsLight ? Color.FromArgb(0x1C, 0x15, 0x25, 0x36) : Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF));
        SetSolid(r, "BrushSurface", IsLight ? Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xB3, 0x0A, 0x10, 0x1B));
        SetSolid(r, "BrushSurfaceRaised", IsLight ? Color.FromArgb(0xEE, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xD0, 0x0E, 0x16, 0x24));

        SetSolid(r, "BrushFillSubtle", IsLight ? Color.FromArgb(0x0F, 0x12, 0x22, 0x32) : Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF));
        SetSolid(r, "BrushFillSoft", IsLight ? Color.FromArgb(0x0A, 0x12, 0x22, 0x32) : Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF));
        SetSolid(r, "BrushBorderSubtle", IsLight ? Color.FromArgb(0x1E, 0x15, 0x25, 0x36) : Color.FromArgb(0x1E, 0xFF, 0xFF, 0xFF));
        SetSolid(r, "BrushSliderTrack", IsLight ? Color.FromArgb(0x2E, 0x0E, 0x22, 0x33) : Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF));
        // Amber used for "restart required" style notices is unreadable on a light surface, so the
        // token darkens in light mode instead of staying the dark-theme #FFC078.
        SetSolid(r, "BrushWarn", IsLight ? Color.FromArgb(0xFF, 0xB0, 0x6A, 0x00) : Color.FromArgb(0xFF, 0xFF, 0xC0, 0x78));
        SetSolid(r, "BrushWarnSoft", IsLight ? Color.FromArgb(0x26, 0xFF, 0xB8, 0x6B) : Color.FromArgb(0x33, 0xFF, 0xB8, 0x6B));
        SetSolid(r, "BrushField", IsLight ? Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x0E, 0xFF, 0xFF, 0xFF));
        SetSolid(r, "BrushFieldBorder", IsLight ? Color.FromArgb(0x26, 0x15, 0x25, 0x36) : Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF));
        SetSolid(r, "BrushHover", IsLight ? Color.FromArgb(0x10, 0x0E, 0x22, 0x33) : Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF));
        SetSolid(r, "BrushPressed", IsLight ? Color.FromArgb(0x1C, 0x0E, 0x22, 0x33) : Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF));
        SetSolid(r, "BrushSelected", WithAlpha(accent, IsLight ? (byte)0x2A : (byte)0x2E));
        SetSolid(r, "BrushSelectedHover", WithAlpha(accent, IsLight ? (byte)0x38 : (byte)0x3A));
        SetSolid(r, "BrushOnAccent", Luminance(accent) > 0.60
            ? Color.FromArgb(0xFF, 0x06, 0x10, 0x18)
            : Color.FromArgb(0xFF, 0xF7, 0xFB, 0xFF));
        SetSolid(r, "BrushCardTint", IsLight ? Color.FromArgb(0xF4, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x33, 0x16, 0x21, 0x34));

        SetGradient(r, "BrushAccent", new[] { accent, accentLight, accentAlt });
        SetGradient(r, "BrushAccentSoft", new[] { WithAlpha(accent, 0x33), WithAlpha(accentAlt, 0x1F) });

        // 玻璃是一层薄白雾（Lens）：Win2D 已经把背景模糊好，XAML 这层只负责把对比拉稳，
        // 透明度压到 0.10~0.25，模糊面才透得出来；以前的 0.70~0.90 等于把模糊层全盖住。
        SetGradient(r, "BrushGlass", IsLight
            ? new[] { Color.FromArgb(0xB3, 0xFF, 0xFF, 0xFF), Color.FromArgb(0xA3, 0xF6, 0xFA, 0xFF), Color.FromArgb(0x8F, 0xEF, 0xF4, 0xFA) }
            : new[] { Color.FromArgb(0x4D, 0x0A, 0x10, 0x18), Color.FromArgb(0x3D, 0x08, 0x0D, 0x14), Color.FromArgb(0x2E, 0x06, 0x0A, 0x10) });
        // WebGL/Lens 面本身负责颜色与折射，卡片底必须透明（参考仓库 .webgl-ready .lg-surface）。
        // 这里若再叠一层白雾，就会看到「白色滤镜」，也会把 shader 的暗部抬灰。
        SetGradient(r, "BrushGlassCard", IsLight
            ? new[] { Color.FromArgb(0xA6, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x96, 0xF7, 0xFB, 0xFF), Color.FromArgb(0x85, 0xF1, 0xF6, 0xFB) }
            : new[] { Color.FromArgb(0x00, 0xF2, 0xF7, 0xFF), Color.FromArgb(0x00, 0xEC, 0xF3, 0xFC), Color.FromArgb(0x00, 0xE6, 0xEE, 0xFA) });
        SetGradient(r, "BrushGlassFaint", IsLight
            ? new[] { Color.FromArgb(0x73, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x3D, 0xFF, 0xFF, 0xFF) }
            : new[] { Color.FromArgb(0x00, 0xF2, 0xF7, 0xFF), Color.FromArgb(0x00, 0xEC, 0xF3, 0xFC) });
        SetGradient(r, "BrushGlassRim", IsLight
            ? new[] { Color.FromArgb(0x8C, 0x1A, 0x2B, 0x3B), Color.FromArgb(0x3D, 0x1A, 0x2B, 0x3B), Color.FromArgb(0x1C, 0x1A, 0x2B, 0x3B), Color.FromArgb(0x0C, 0x1A, 0x2B, 0x3B) }
            : new[] { Color.FromArgb(0x8C, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x3D, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x17, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x0A, 0xFF, 0xFF, 0xFF) });
        // 内缘折射环 + 外缘暗边（Lens 的 .lg-optic-rim）：Win2D 侧用 AuroraBackdrop 调色板的对应数值绘制，
        // 这里同步令牌。浅色主题把白边换成冷灰蓝，否则白底上的亮边会糊成一片没有轮廓。
        SetGradient(r, "BrushGlassEdge", IsLight
            ? new[] { Color.FromArgb(0x52, 0x1A, 0x2B, 0x3B), Color.FromArgb(0x1C, 0x1A, 0x2B, 0x3B), Color.FromArgb(0x08, 0x1A, 0x2B, 0x3B) }
            : new[] { Color.FromArgb(0x59, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x21, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x0A, 0xFF, 0xFF, 0xFF) });
        SetSolid(r, "BrushGlassEdgeOuter", IsLight ? Color.FromArgb(0x14, 0x1A, 0x2B, 0x3B) : Color.FromArgb(0x33, 0x00, 0x00, 0x00));

        // 卡片底层用的是 Windows 原生 AcrylicBrush，它在 XAML 里写死了深色 tint，
        // 不会跟着 SetGradient 走 —— 所以切浅色主题后卡片仍然是黑的。这里按主题重写 tint。
        // 同时按用户选的「卡片样式」调透明度：同一个 AcrylicBrush 只改两个数值，
        // 就能在「纯黑 / 亚克力 / 磨砂 / 通透」之间切换，不需要换资源类型（StaticResource 已捕获实例）。
        var style = CardStyle;
        if (r.TryGetValue("BrushCardAcrylic", out var cardAcrylicObj) && cardAcrylicObj is AcrylicBrush cardAcrylic)
        {
            cardAcrylic.TintColor = IsLight ? Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xFF, 0x0B, 0x12, 0x20);
            cardAcrylic.TintOpacity = IsLight ? CardStyleTint(style, true) : CardStyleTint(style, false);
            cardAcrylic.TintLuminosityOpacity = IsLight ? CardStyleLuminosity(style, true) : CardStyleLuminosity(style, false);
            cardAcrylic.FallbackColor = IsLight
                ? Color.FromArgb(0xF2, 0xF7, 0xFA, 0xFD)
                : Color.FromArgb(0xE6, 0x0B, 0x12, 0x20);
        }
        if (r.TryGetValue("BrushRowAcrylic", out var rowAcrylicObj) && rowAcrylicObj is AcrylicBrush rowAcrylic)
        {
            rowAcrylic.TintColor = IsLight ? Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xFF, 0x0B, 0x12, 0x20);
            rowAcrylic.TintOpacity = Math.Max(0.05, (IsLight ? CardStyleTint(style, true) : CardStyleTint(style, false)) - 0.06);
            rowAcrylic.TintLuminosityOpacity = Math.Max(0.05, (IsLight ? CardStyleLuminosity(style, true) : CardStyleLuminosity(style, false)) - 0.06);
            rowAcrylic.FallbackColor = IsLight
                ? Color.FromArgb(0xE6, 0xF9, 0xFB, 0xFE)
                : Color.FromArgb(0xD9, 0x0B, 0x12, 0x20);
        }
        SetGradient(r, "BrushNavSelected", new[]
        {
            WithAlpha(accent, IsLight ? (byte)0x3A : (byte)0x3D),
            WithAlpha(accentAlt, IsLight ? (byte)0x1C : (byte)0x1F)
        });
        SetSolid(r, "BrushNavSelectedBorder", WithAlpha(accent, IsLight ? (byte)0x52 : (byte)0x4D));
        SetSolid(r, "BrushNavHover", IsLight ? Color.FromArgb(0x10, 0x0E, 0x22, 0x33) : Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF));

        // Control theme resources live in the merged theme dictionary and are resolved when a
        // popup presenter is created. They used to point at the static {StaticResource ColorText},
        // which is frozen at the dark-mode value, so every menu/combo popup kept white text on a
        // white light-mode surface (invisible items). Keep them in sync with the active theme.
        SetSolid(r, "MenuFlyoutItemForeground", Text);
        SetSolid(r, "MenuFlyoutItemForegroundPointerOver", Text);
        SetSolid(r, "ComboBoxForeground", Text);
        SetSolid(r, "ComboBoxForegroundPointerOver", Text);
        SetSolid(r, "ComboBoxDropDownForeground", Text);
        SetSolid(r, "ComboBoxItemForegroundSelected", Text);
        SetSolid(r, "ComboBoxItemPillFillBrush", accent);
        SetColorKey(r, "ColorText", Text);
        SetColorKey(r, "ColorTextSecondary", TextSecondary);
        SetColorKey(r, "ColorTextTertiary", TextTertiary);
        SetColorKey(r, "ColorMint", accent);

        SetSolid(r, "MenuFlyoutPresenterBorderBrush", IsLight ? Color.FromArgb(0x26, 0x15, 0x25, 0x36) : Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF));
        SetSolid(r, "MenuFlyoutItemBackgroundPointerOver", IsLight ? Color.FromArgb(0x10, 0x0E, 0x22, 0x33) : Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF));
        SetSolid(r, "MenuFlyoutItemBackgroundPressed", IsLight ? Color.FromArgb(0x1C, 0x0E, 0x22, 0x33) : Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF));
        SetSolid(r, "ComboBoxDropDownBorderBrush", IsLight ? Color.FromArgb(0x26, 0x15, 0x25, 0x36) : Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF));
        SetSolid(r, "ComboBoxBackground", IsLight ? Color.FromArgb(0xB8, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x12, 0xFF, 0xFF, 0xFF));
        SetSolid(r, "ComboBoxBackgroundPointerOver", IsLight ? Color.FromArgb(0xD8, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x1C, 0xFF, 0xFF, 0xFF));
        SetSolid(r, "ComboBoxBackgroundPressed", IsLight ? Color.FromArgb(0xEE, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF));
        SetSolid(r, "ComboBoxBorderBrush", IsLight ? Color.FromArgb(0x26, 0x15, 0x25, 0x36) : Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF));
        SetSolid(r, "ComboBoxBorderBrushPointerOver", IsLight ? Color.FromArgb(0x4A, 0x15, 0x25, 0x36) : Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF));
        SetSolid(r, "ComboBoxItemBackgroundPointerOver", IsLight ? Color.FromArgb(0x10, 0x0E, 0x22, 0x33) : Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF));
        SetSolid(r, "ComboBoxItemBackgroundSelected", WithAlpha(accent, IsLight ? (byte)0x2A : (byte)0x2E));
        SetSolid(r, "ComboBoxItemBackgroundSelectedPointerOver", WithAlpha(accent, IsLight ? (byte)0x38 : (byte)0x3A));

        SetGradient(r, "BrushGlassHighlight", IsLight
            ? new[] { Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF) }
            : new[] { Color.FromArgb(0x3D, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x12, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF) });

        // 弹窗顶部柔光：浅色下用冷一点的白，深色下用中性白，两端都淡到全透明。
        SetGradient(r, "BrushGlassTopBand", IsLight
            ? new[] { Color.FromArgb(0x46, 0xEC, 0xF4, 0xFF), Color.FromArgb(0x18, 0xEC, 0xF4, 0xFF), Color.FromArgb(0x00, 0xEC, 0xF4, 0xFF) }
            : new[] { Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x12, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF) });

        SetAcrylic(r, "BrushSearchGlass", IsLight ? Color.FromArgb(0xFF, 0xF7, 0xFA, 0xFD) : Color.FromArgb(0xFF, 0x0A, 0x11, 0x1D), IsLight ? 0.76 : 0.58);
        // Slightly more transparent in light mode so the frosted blur still reads as glass
        // instead of a flat white panel.
        SetAcrylic(r, "BrushGlassLiquid", IsLight ? Color.FromArgb(0xFF, 0xF4, 0xF8, 0xFC) : Color.FromArgb(0xFF, 0x0A, 0x11, 0x1E), IsLight ? 0.82 : 0.62);
        // Light mode used to sit at 0.88-0.90 opacity, which rendered menus as flat opaque white
        // sheets. Dropping it lets the frosted blur read through without hurting legibility.
        SetAcrylic(r, "ComboBoxDropDownBackground", IsLight ? Color.FromArgb(0xFF, 0xF7, 0xFA, 0xFD) : Color.FromArgb(0xFF, 0x0A, 0x11, 0x1E), IsLight ? 0.78 : 0.72);
        SetAcrylic(r, "MenuFlyoutPresenterBackground", IsLight ? Color.FromArgb(0xFF, 0xF7, 0xFA, 0xFD) : Color.FromArgb(0xFF, 0x0A, 0x11, 0x1E), IsLight ? 0.74 : 0.80);
    }

    private static bool TryFind(ResourceDictionary root, string key, out object? value)
    {
        if (root.ContainsKey(key))
        {
            value = root[key];
            return true;
        }
        foreach (var merged in root.MergedDictionaries)
            if (TryFind(merged, key, out value)) return true;
        foreach (var theme in root.ThemeDictionaries.Values)
            if (theme is ResourceDictionary dictionary && TryFind(dictionary, key, out value)) return true;
        value = null;
        return false;
    }

    private static Color WithAlpha(Color color, byte alpha)
        => Color.FromArgb(alpha, color.R, color.G, color.B);

    internal static double Luminance(Color color)
        => (0.2126 * color.R + 0.7152 * color.G + 0.0722 * color.B) / 255.0;

    internal static Color Shift(Color color, double hueDelta, double saturationDelta, double lightnessDelta)
    {
        RgbToHsl(color, out var h, out var s, out var l);
        h = (h + hueDelta / 360.0 + 1.0) % 1.0;
        s = Math.Clamp(s + saturationDelta, 0.0, 1.0);
        l = Math.Clamp(l + lightnessDelta, 0.0, 1.0);
        return HslToRgb(h, s, l);
    }

    private static void RgbToHsl(Color color, out double h, out double s, out double l)
    {
        var r = color.R / 255.0;
        var g = color.G / 255.0;
        var b = color.B / 255.0;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        l = (max + min) / 2.0;
        if (Math.Abs(max - min) < 0.00001)
        {
            h = 0;
            s = 0;
            return;
        }
        var d = max - min;
        s = l > 0.5 ? d / (2.0 - max - min) : d / (max + min);
        if (max == r) h = (g - b) / d + (g < b ? 6 : 0);
        else if (max == g) h = (b - r) / d + 2;
        else h = (r - g) / d + 4;
        h /= 6.0;
    }

    private static Color HslToRgb(double h, double s, double l)
    {
        if (s <= 0.00001)
        {
            var v = (byte)Math.Round(l * 255);
            return Color.FromArgb(0xFF, v, v, v);
        }
        var q = l < 0.5 ? l * (1 + s) : l + s - l * s;
        var p = 2 * l - q;
        return Color.FromArgb(0xFF, Channel(p, q, h + 1.0 / 3.0), Channel(p, q, h), Channel(p, q, h - 1.0 / 3.0));
    }

    private static byte Channel(double p, double q, double t)
    {
        if (t < 0) t += 1;
        if (t > 1) t -= 1;
        double value;
        if (t < 1.0 / 6.0) value = p + (q - p) * 6 * t;
        else if (t < 1.0 / 2.0) value = q;
        else if (t < 2.0 / 3.0) value = p + (q - p) * (2.0 / 3.0 - t) * 6;
        else value = p;
        return (byte)Math.Round(Math.Clamp(value, 0.0, 1.0) * 255);
    }

    /// <summary>
    /// Updates a raw <c>Color</c> resource. Brushes created from it are frozen copies, so every
    /// brush that derives from a color key must also be refreshed explicitly (see ApplyResources).
    /// </summary>
    private static void SetColorKey(ResourceDictionary r, string key, Color color)
    {
        if (TryFind(r, key, out var value) && value is Color) r[key] = color;
    }

    private static void SetSolid(ResourceDictionary r, string key, Color color)
    {
        if (!TryFind(r, key, out var value) || value is not SolidColorBrush brush) return;
        brush.Color = color;
    }

    private static void SetGradient(ResourceDictionary r, string key, Color[] colors)
    {
        if (!TryFind(r, key, out var value) || value is not LinearGradientBrush brush) return;
        for (var i = 0; i < brush.GradientStops.Count && i < colors.Length; i++)
            brush.GradientStops[i].Color = colors[i];
    }

    private static void SetAcrylic(ResourceDictionary r, string key, Color tint, double opacity)
    {
        if (!TryFind(r, key, out var value) || value is not AcrylicBrush brush) return;
        try
        {
            brush.TintColor = tint;
            brush.TintOpacity = opacity;
            brush.FallbackColor = Color.FromArgb(0xFF, tint.R, tint.G, tint.B);
        }
        catch { }
    }

    /// <summary>
    /// 按钮形状：圆角矩形（默认）或胶囊。样式里的 <c>CornerRadius</c> 是静态资源，
    /// 改了资源也不会回灌到已经解析过的 Style，所以这里直接给按钮实例赋新圆角。
    /// 只处理这四个玻璃系样式，行卡里的 SmallButton、导航按钮有自己的圆角语言，不动。
    /// </summary>
    public static bool PillButtons
        => LumenRuntime.Settings?.Settings?.PillButtons ?? false;

    public static void ApplyButtonShape(FrameworkElement? root)
    {
        if (root is null) return;
        var pill = PillButtons;

        foreach (var button in Descendants(root).OfType<Button>())
        {
            var radius = button.Style switch
            {
                var s when ReferenceEquals(s, Lookup("GhostButton")) => pill ? Pill(button, 44) : 12,
                var s when ReferenceEquals(s, Lookup("AccentButton")) => pill ? Pill(button, 46) : 12,
                var s when ReferenceEquals(s, Lookup("GlassChoice")) => pill ? Pill(button, 40) : 12,
                var s when ReferenceEquals(s, Lookup("IconButton")) => pill ? Pill(button, 38) : 12,
                _ => double.NaN,
            };
            if (double.IsNaN(radius)) continue;
            button.CornerRadius = new CornerRadius(radius);

        }

        ApplyCorner(root);
    }

    /// <summary>
    /// 只处理卡片 / 行卡 / chip 的圆角。单独暴露出来是为了在「元素刚被创建、还没进视觉树」时
    /// 立刻按胶囊设置算好，否则它会先用样式里的 14/24 渲染一帧，再被改成 22/32 —— 也就是
    /// 用户看到的「先渲染圆的、再渲染更圆的」。
    /// </summary>
    public static void ApplyCorner(FrameworkElement? root)
    {
        if (root is null) return;
        var pill = PillButtons;
        foreach (var border in Descendants(root).OfType<Border>())
        {
            if (border.CornerRadius.TopLeft <= 0) continue;
            if (!OriginalCorner.TryGetValue(border, out var boxed))
            {
                boxed = border.CornerRadius.TopLeft;
                OriginalCorner.Add(border, boxed);
            }
            var original = (double)boxed;
            border.CornerRadius = new CornerRadius(pill ? PillOf(border, original) : original);
        }
    }

    /// <summary>元素自己记录的原始圆角（胶囊模式关掉时要还原成它）。</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Border, object> OriginalCorner = new();

    /// <summary>
    /// 胶囊模式下的圆角：从元素自己的原始圆角推算，完全不依赖 ActualHeight/ActualWidth。
    /// 依赖布局尺寸会导致「首帧按默认值算一次、布局完再算一次」，也就是用户看到的「先方后圆」。
    /// </summary>
    private static double PillOf(FrameworkElement element, double fallbackRadius) => Math.Min(32, fallbackRadius + 8);

    /// <summary>胶囊圆角：实际高度的一半；还没布局时按样式的默认高度算。</summary>
    private static double Pill(Button button, double fallbackHeight)
    {
        var height = button.ActualHeight > 2 ? button.ActualHeight : fallbackHeight;
        var width = button.ActualWidth > 2 ? button.ActualWidth : height;
        return Math.Max(0, Math.Min(width, height) / 2);
    }

    private static Style? Lookup(string key)
        => Application.Current.Resources.TryGetValue(key, out var value) ? value as Style : null;

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        var stack = new Stack<DependencyObject>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            yield return node;
            var count = VisualTreeHelper.GetChildrenCount(node);
            for (var i = 0; i < count; i++) stack.Push(VisualTreeHelper.GetChild(node, i));
        }
    }
}
