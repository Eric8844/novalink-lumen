using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using NovaLink.Lumen.Controls;
using NovaLink.Lumen.Core.Models;
using NovaLink.Lumen.Services;
using NovaLink.Lumen.Services.Modrinth;
using NovaLink.Lumen.Views.Dialogs;
using Windows.Storage.Pickers;
using Windows.UI;

namespace NovaLink.Lumen.Views.Pages;

public sealed partial class LibraryPage : Page
{
    private readonly List<InstanceSummary> _instances = new();
    private readonly HashSet<string> _selected = new(StringComparer.OrdinalIgnoreCase);
    private InstanceSummary? _current;
    private string _kind = "mod";
    private LibrarySnapshot? _snapshot;
    private LoadingState? _loading;
    private int _renderVersion;
    private int _rowsBuilt;
    private FileSystemWatcher? _watcher;
    private DispatcherQueueTimer? _watchDebounce;

    public LibraryPage()
    {
        InitializeComponent();
            // 页面缓存：来回切页直接复用实例，省掉重建的 40–70 ms。
            NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Disabled; // Frame 自带缓存会复现空页，先禁用
        _loading = LoadingState.Attach(LoadingHost, "正在读取库…");
        _loading.Hide();
        Loaded += LibraryPage_Loaded;
        Unloaded += LibraryPage_Unloaded;
    }

    private void LibraryPage_Unloaded(object sender, RoutedEventArgs e)
    {
        // 页面离开时取消排队中的渲染，并停掉加载动画，别让它在后台继续跑。
        _renderVersion++;
        _loading?.Detach();
        _watcher?.Dispose();
        _watcher = null;
        _watchDebounce?.Stop();
        _watchDebounce = null;
    }

    /// <summary>
    /// 两条「轨道 + 胶囊」的圆角必须比里面的胶囊大一个 padding（4px），否则轨道是胶囊、
    /// 内层是圆角矩形时，两圈弧线会各走各的，看起来就是「形状不统一」。
    /// 圆角模式：内 12 + 4 = 16；胶囊模式：内 17（34 高的一半）+ 4 = 21。
    /// </summary>
    private void UpdateTrackCorners()
    {
        var pill = NovaLink.Lumen.ThemeManager.PillButtons;
        var outer = new CornerRadius(pill ? 21 : 16);
        InstanceTrack.CornerRadius = outer;
        TabTrack.CornerRadius = outer;
    }

    private async void LibraryPage_Loaded(object sender, RoutedEventArgs e)
    {
        UpdateTrackCorners();
        try
        {
            ShowBusy("正在读取实例…");
            _instances.Clear();
            // 扫描在后台线程完成，UI 线程只负责显示，背景动画不会停。
            _instances.AddRange(await Task.Run(async () => await LumenRuntime.Instances.ScanAsync()));
            InstanceCombo.Items.Clear();
            foreach (var instance in _instances)
            {
                InstanceCombo.Items.Add(new ComboBoxItem
                {
                    Content = instance.Name + "  ·  " + instance.Kernel,
                    Tag = instance
                });
            }
            if (_instances.Count == 0)
            {
                HideBusy();
                ShowEmpty("还没有可管理的实例");
                return;
            }
            var activeId = LumenRuntime.Settings.Settings.SelectedInstanceId;
            var index = _instances.FindIndex(x => string.Equals(x.Id, activeId, StringComparison.OrdinalIgnoreCase));
            InstanceCombo.SelectedIndex = index >= 0 ? index : 0;
            SelectTab("mod");
            await ReloadAsync();
        }
        catch (Exception ex)
        {
            AppLog.Warn("library", "读取库失败：" + ex.Message);
            HideBusy();
            ShowEmpty("读取库失败：" + ex.Message);
        }
    }

    private void ShowBusy(string message)
    {
        _loading?.SetMessage(message);
        _loading?.Show();
        EmptyPanel.Visibility = Visibility.Collapsed;
    }

    private void HideBusy() => _loading?.Hide();

    private string KindLabel => _kind switch
    {
        "world" => "世界",
        "resourcepack" => "资源包",
        "shader" => "光影",
        _ => "模组"
    };

    /// <summary>
    /// 统计行只算**当前实例**：切版本、点刷新、外部增删文件、装完内容都会在同一个渲染周期里重算。
    /// 之前这里统计的是「全部实例合计」（12 个实例 · 545 模组），而且只在进页面时算一次，
    /// 所以切换实例数字纹丝不动，看起来像没跟着刷新——用户反馈的就是这个。
    /// 数据直接取本次扫描出来的 snapshot，不再额外扫盘。
    /// </summary>
    private void UpdateOverview()
    {
        if (_snapshot is null)
        {
            OverviewText.Text = string.Empty;
            return;
        }
        var mods = _snapshot.Mods.Count;
        var worlds = _snapshot.Worlds.Count;
        var packs = _snapshot.ResourcePacks.Count + _snapshot.ShaderPacks.Count;
        long bytes = 0;
        foreach (var item in _snapshot.Mods) bytes += item.Size;
        foreach (var item in _snapshot.Worlds) bytes += item.Size;
        foreach (var item in _snapshot.ResourcePacks) bytes += item.Size;
        foreach (var item in _snapshot.ShaderPacks) bytes += item.Size;
        OverviewText.Text = mods + " 个模组 · " + worlds + " 个世界 · " + packs + " 个资源包 · 占用 " + FormatSize(bytes)
            + " · " + _instances.Count + " 个实例";
    }

    private async void Instance_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (InstanceCombo.SelectedItem is ComboBoxItem { Tag: InstanceSummary instance })
        {
            _current = instance;
            _selected.Clear();
            await ReloadAsync();
        }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await ReloadAsync(force: true);

    private sealed class SnapshotCacheEntry
    {
        public LibrarySnapshot Snapshot = null!;
        public long Stamp;
    }

    // 进库扫描要读几十个 jar 的元数据，每次重新进页面都重扫一遍既慢又会在原生层留下
    // 解码/异步 IO 句柄。这里按实例缓存最近一次结果，返回库页先秒开，文件监听或手动
    // 刷新仍然强制重扫，所以外部改动不会丢。
    private static readonly Dictionary<string, SnapshotCacheEntry> SnapshotCache = new(StringComparer.OrdinalIgnoreCase);
    private const long SnapshotFreshMs = 30_000;

    private async void Tab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string kind }) return;
        var switchWatch = Stopwatch.StartNew();
        _rowsBuilt = 0;
        SelectTab(kind);
        _selected.Clear();
        await RenderAsync(++_renderVersion);
        var syncMs = switchWatch.ElapsedMilliseconds;
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            var total = switchWatch.ElapsedMilliseconds;
            if (total >= 30)
                AppLog.Warn("library", "页签切换 " + kind + "：同步 " + syncMs + " ms，含布局 " + total + " ms，建行 " + _rowsBuilt);
        });
    }

    private void SelectTab(string kind)
    {
        _kind = kind;
        var tabs = new[] { (TabMods, "mod"), (TabWorlds, "world"), (TabResources, "resourcepack"), (TabShaders, "shader") };
        var index = Array.FindIndex(tabs, t => t.Item2 == kind);
        if (index < 0) index = 0;
        // 选中态交给 SegmentedSwitch 的胶囊（与发现/论坛同一套）。
        // 这里不能再动按钮的圆角：以前每次点击都把 CornerRadius 设回 999，WinUI 不会把圆角
        // 夹到短边一半，胶囊会被画成溢出按钮边界的巨大椭圆，压到相邻页签上——用户看到的
        // 「穿过去 / 圆很难看」就是它。圆角只由 SegmentedSwitch.PrepareButton 按高度算。
        SegmentedSwitch.Select(TabBarHost, index);
        ListTitle.Text = kind switch
        {
            "world" => "世界",
            "resourcepack" => "资源包",
            "shader" => "光影",
            _ => "模组"
        };
        BatchUpdateButton.Visibility = kind == "mod" ? Visibility.Visible : Visibility.Collapsed;
        BatchEnableButton.Visibility = kind == "mod" ? Visibility.Visible : Visibility.Collapsed;
        BatchDisableButton.Visibility = kind == "mod" ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task ReloadAsync(bool force = false)
    {
        if (_current is null) { HideBusy(); return; }
        var current = _current;
        var version = ++_renderVersion;
        if (!force && SnapshotCache.TryGetValue(current.Id, out var cached)
            && Environment.TickCount64 - cached.Stamp < SnapshotFreshMs)
        {
            _snapshot = cached.Snapshot;
            await RenderAsync(version);
            return;
        }
        ShowBusy("正在扫描" + KindLabel + "…");
        try
        {
            // 磁盘扫描（读 jar 元数据、算 SHA1）全部放在后台线程。
            var scanWatch = PerfTrace.Begin();
            var snapshot = await Task.Run(() => LumenRuntime.Library.Scan(current));
            PerfTrace.End("库页-磁盘扫描", scanWatch, 8.0);
            if (version != _renderVersion) return;
            _snapshot = snapshot;
            if (SnapshotCache.Count > 32) SnapshotCache.Clear();
            SnapshotCache[current.Id] = new SnapshotCacheEntry { Snapshot = snapshot, Stamp = Environment.TickCount64 };
            await RenderAsync(version);
        }
        catch (Exception ex)
        {
            AppLog.Warn("library", "扫描内容失败：" + ex.Message);
            if (version == _renderVersion) ShowEmpty("扫描失败：" + ex.Message);
        }
        finally
        {
            if (version == _renderVersion) HideBusy();
        }
    }

    private IReadOnlyList<LibraryItem> CurrentItems()
    {
        if (_snapshot is null) return Array.Empty<LibraryItem>();
        return _kind switch
        {
            "world" => _snapshot.Worlds,
            "resourcepack" => _snapshot.ResourcePacks.OrderBy(x => x.Title, StringComparer.CurrentCulture).ToList(),
            "shader" => _snapshot.ShaderPacks.OrderBy(x => x.Title, StringComparer.CurrentCulture).ToList(),
            _ => _snapshot.Mods
        };
    }

    /// <summary>
    /// 分批把列表画出来：每批之间让出一帧，UI 线程不会被长时间占住，
    /// 背景的极光/方格动画在处理大列表时也能继续动。
    /// </summary>
    private Task RenderAsync(int version)
    {
        if (_current is null || _snapshot is null) return Task.CompletedTask;
        var renderWatch = System.Diagnostics.Stopwatch.StartNew();
        var items = CurrentItems();
        var folder = NovaLink.Lumen.Services.Minecraft.LibraryService.FolderFor(_current, _kind);
        PathText.Text = folder;
        WatchFolder(folder);
        CountText.Text = items.Count + " 项";
        UpdateOverview();
        EmptyPanel.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ItemList.Visibility = items.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        // 内容开始上屏就收起加载层：否则会出现「转圈还在 + 列表已经出现」两层叠在一起。
        HideBusy();
        EmptyText.Text = _kind switch
        {
            "world" => "还没有世界",
            "resourcepack" => "还没有资源包",
            "shader" => "还没有光影",
            _ => "还没有模组"
        };
        _selected.RemoveWhere(path => items.All(item => !string.Equals(item.Path, path, StringComparison.OrdinalIgnoreCase)));

        if (version != _renderVersion) return Task.CompletedTask;
        // ItemsRepeater 只 realize 视口里的行；不要再逐行 Motion.RowIn，
        // 否则上百行会重新创建上百个 Storyboard，把虚拟化省下的时间又还回去。
        ItemList.UseStack(8);
        var listWatch = PerfTrace.Begin();
        ItemList.SetItems(items, _ => BuildRowShell(), rebind: (data, element) =>
        {
            if (element is Border row && data is LibraryItem item) BindRow(row, item);
        });
        PerfTrace.End("库页-建表", listWatch, 4.0);
        UpdateSelection();
        // 行卡由 VirtualizedList 的 ElementPrepared/ElementClearing 增量登记，切页签/刷新时不再全树重扫，
        // 否则每次切页签都会在 UI 线程上多花一次扫描 + 重新挂 Hover 的时间。
        renderWatch.Stop();
        if (renderWatch.ElapsedMilliseconds >= 15)
            AppLog.Warn("library", "库页渲染耗时 " + renderWatch.ElapsedMilliseconds + " ms，项目 " + items.Count + " 个");
        return Task.CompletedTask;
    }

    /// <summary>库目录被外部改动（资源管理器删除/游戏写入）时自动重扫，600ms 防抖。</summary>
    private void WatchFolder(string folder)
    {
        try
        {
            if (_watcher is not null && string.Equals(_watcher.Path, folder, StringComparison.OrdinalIgnoreCase))
                return;
            _watcher?.Dispose();
            _watcher = null;
            if (!Directory.Exists(folder)) return;
            var watcher = new FileSystemWatcher(folder)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName,
                InternalBufferSize = 32 * 1024,
                EnableRaisingEvents = true
            };
            watcher.Created += (_, _) => QueueWatchRefresh();
            watcher.Deleted += (_, _) => QueueWatchRefresh();
            watcher.Renamed += (_, _) => QueueWatchRefresh();
            _watcher = watcher;
        }
        catch (Exception)
        {
            // 目录不可监听（权限/网络盘）时静默放弃，手动刷新仍然可用。
        }
    }

    private void QueueWatchRefresh()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_watchDebounce is null)
            {
                _watchDebounce = DispatcherQueue.CreateTimer();
                _watchDebounce.IsRepeating = false;
                _watchDebounce.Interval = TimeSpan.FromMilliseconds(600);
                _watchDebounce.Tick += (_, _) => _ = ReloadAsync(force: true);
            }
            // 每次事件都重新计时，避免批量删除时整目录被反复扫描。
            _watchDebounce.Start();
        });
    }

    private static Color ThemeColor(string key, Color fallback) =>
        Application.Current.Resources.TryGetValue(key, out var value) && value is SolidColorBrush brush
            ? brush.Color
            : fallback;

    private static Color Alpha(Color color, byte alpha) => Color.FromArgb(alpha, color.R, color.G, color.B);

    private static Color DangerColor => ThemeColor("BrushDanger", ThemeManager.IsLight
        ? Color.FromArgb(0xFF, 0xD1, 0x3F, 0x62)
        : Color.FromArgb(0xFF, 0xFF, 0x6B, 0x8A));

    /// <summary>换色时用 Motion.HoverInMs 过渡，选中/未选中的切换不再硬跳。</summary>
    private static void FadeBrush(Control target, bool background, Color to, int durationMs)
    {
        var previous = (background ? target.Background : target.BorderBrush) as SolidColorBrush;
        var brush = new SolidColorBrush(to);
        if (background) target.Background = brush; else target.BorderBrush = brush;
        AnimateBrush(brush, previous?.Color, to, durationMs);
    }

    private static void FadeBrush(Border target, bool background, Color to, int durationMs)
    {
        var previous = (background ? target.Background : target.BorderBrush) as SolidColorBrush;
        var brush = new SolidColorBrush(to);
        if (background) target.Background = brush; else target.BorderBrush = brush;
        AnimateBrush(brush, previous?.Color, to, durationMs);
    }

    private static void AnimateBrush(SolidColorBrush brush, Color? from, Color to, int durationMs)
    {
        if (from is null || durationMs <= 0 || from.Value == to) return;
        try
        {
            var animation = new ColorAnimation
            {
                From = from.Value,
                To = to,
                Duration = new Duration(TimeSpan.FromMilliseconds(durationMs)),
                FillBehavior = FillBehavior.Stop,
                EnableDependentAnimation = true,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(animation, brush);
            Storyboard.SetTargetProperty(animation, "Color");
            var storyboard = new Storyboard();
            storyboard.Children.Add(animation);
            storyboard.Begin();
        }
        catch (Exception)
        {
            // 动画失败时颜色已经落地为目标色，不影响可用性。
        }
    }

    private readonly Dictionary<Border, RowParts> _rowParts = new();

    /// <summary>
    /// 行卡外壳：视觉树只建一次，滚动时由 VirtualizedList 的元素池回收复用。
    /// 以前每 realize 一行都新建 Border + Grid + 十几个元素，实测单行 2~3.5 ms；
    /// 快速滚动一帧 realize 两三行就是十几毫秒 —— 这就是库页「一往下滑帧时间就拉长」的主因。
    /// 行内所有事件闭包都不捕获具体条目，只读 parts.Item，所以复用只要换数据。
    /// </summary>
    private Border BuildRowShell()
    {
        var card = new Border
        {
            // 玻璃行卡片：观感统一交给 Theme.xaml 的 GlassRow（淡玻璃填充 + 主题描边 + 14 圆角）。
            // GlassPanes 只按 Style 识别玻璃，所以这里必须走样式，不能逐个设属性。
            Style = (Style)Application.Current.Resources["GlassRow"],
            // 行高统一：内容（标题/描述行数）不一样时，Auto 高度会让列表参差不齐。
            MinHeight = 84,
            Padding = new Thickness(12, 10, 14, 10),
            Tag = "no-motion"
        };
        GlassPanes.Watch(card);
        var grid = new Grid { ColumnSpacing = 11 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var parts = new RowParts();

        parts.CheckGlyph = new FontIcon
        {
            Glyph = "\uE73E",
            FontSize = 10,
            Foreground = ThemeManager.Brush("BrushOnAccent", Color.FromArgb(0xFF, 0, 0, 0))
        };
        // 行内选择框用轻量 Border 自绘，不用 CheckBox：原生 CheckBox 的视觉状态/指针事件
        // 会在原生层留下大量 Event 句柄，反复进出库页句柄只涨不降。
        parts.Check = new Button
        {
            Width = 20,
            Height = 20,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
            BorderBrush = ThemeManager.BrushCardBorder,
            Content = parts.CheckGlyph
        };
        parts.Check.Click += (_, _) => ToggleRowSelection(parts);
        Grid.SetColumn(parts.Check, 0);
        grid.Children.Add(parts.Check);

        parts.MarkLetter = new TextBlock
        {
            FontSize = 15,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)Application.Current.Resources["BrushMint"]
        };
        parts.Mark = new Border
        {
            Width = 42,
            Height = 42,
            CornerRadius = new CornerRadius(11),
            Background = ThemeManager.Brush("BrushAccentSoft", Alpha(ThemeManager.Accent, 0x14)),
            VerticalAlignment = VerticalAlignment.Center,
            Child = parts.MarkLetter
        };
        Grid.SetColumn(parts.Mark, 1);
        grid.Children.Add(parts.Mark);

        parts.Title = new TextBlock
        {
            FontSize = 13.5,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 520,
            VerticalAlignment = VerticalAlignment.Center
        };
        parts.DisabledTag = PillTag("已禁用", DangerColor);
        parts.DisabledTag.Visibility = Visibility.Collapsed;
        parts.LoaderText = new TextBlock
        {
            FontSize = 10,
            Foreground = new SolidColorBrush(ThemeManager.Accent)
        };
        parts.LoaderTag = new Border
        {
            Padding = new Thickness(7, 2, 7, 2),
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(Alpha(ThemeManager.Accent, 22)),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Child = parts.LoaderText
        };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        titleRow.Children.Add(parts.Title);
        titleRow.Children.Add(parts.DisabledTag);
        titleRow.Children.Add(parts.LoaderTag);

        parts.Line2 = new TextBlock
        {
            FontSize = 11,
            Foreground = (Brush)Application.Current.Resources["BrushTextTertiary"],
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        parts.Line3 = new TextBlock
        {
            FontSize = 11.5,
            Foreground = (Brush)Application.Current.Resources["BrushTextSecondary"],
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 2, 0, 0)
        };
        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(titleRow);
        text.Children.Add(parts.Line2);
        text.Children.Add(parts.Line3);
        Grid.SetColumn(text, 2);
        grid.Children.Add(text);

        parts.Details = SmallButton("详情");
        parts.Details.Click += async (_, _) => { if (parts.Item is { } row) await ShowDetailsAsync(row); };
        parts.Toggle = SmallButton("禁用");
        parts.Toggle.Click += async (_, _) => await ToggleRowEnabledAsync(parts);
        parts.Open = SmallButton("打开");
        parts.Open.Click += (_, _) => { if (parts.Item is { } row) OpenItem(row); };
        parts.Remove = SmallButton("删除", true);
        parts.Remove.Click += async (_, _) => { if (parts.Item is { } row) await DeleteAsync(row); };
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center
        };
        actions.Children.Add(parts.Details);
        actions.Children.Add(parts.Toggle);
        actions.Children.Add(parts.Open);
        actions.Children.Add(parts.Remove);
        Grid.SetColumn(actions, 3);
        grid.Children.Add(actions);

        card.Child = grid;
        _rowParts[card] = parts;
        Motion.Hover(card, 1.003f, 1.0f);
        return card;
    }

    /// <summary>把一条内容绑到已存在的行壳上：只换文本/图标/可见性，不重建视觉树。</summary>
    private void BindRow(Border card, LibraryItem item)
    {
        _rowsBuilt++;
        if (!_rowParts.TryGetValue(card, out var parts)) return;
        parts.Item = item;
        ApplyRowCheck(parts);
        AutomationProperties.SetName(parts.Check, "选择 " + item.Title);

        var icon = IconFor(item);
        if (icon is not null)
        {
            parts.Mark.Background = icon;
            parts.MarkLetter.Visibility = Visibility.Collapsed;
        }
        else
        {
            parts.Mark.Background = ThemeManager.Brush("BrushAccentSoft", Alpha(ThemeManager.Accent, 0x14));
            parts.MarkLetter.Text = LetterOf(item);
            parts.MarkLetter.Visibility = Visibility.Visible;
        }

        parts.Title.Text = item.Title;
        parts.DisabledTag.Visibility = item.Enabled ? Visibility.Collapsed : Visibility.Visible;
        var loader = item.Loader;
        var hasLoader = !string.IsNullOrWhiteSpace(loader);
        parts.LoaderTag.Visibility = hasLoader ? Visibility.Visible : Visibility.Collapsed;
        parts.LoaderText.Text = hasLoader ? loader! : "";
        parts.Line2.Text = FormatSize(item.Size) + "  ·  " + FormatTime(item.Modified) +
                           (string.IsNullOrWhiteSpace(item.Subtitle) ? "" : "  ·  " + item.Subtitle);
        if (!string.IsNullOrWhiteSpace(item.Description))
        {
            parts.Line3.Text = item.Description;
            parts.Line3.Visibility = Visibility.Visible;
        }
        else if (!string.IsNullOrWhiteSpace(item.Authors))
        {
            parts.Line3.Text = "作者 " + item.Authors;
            parts.Line3.Visibility = Visibility.Visible;
        }
        else
        {
            parts.Line3.Text = "";
            parts.Line3.Visibility = Visibility.Collapsed;
        }
        parts.Toggle.Visibility = item.Kind == "mod" ? Visibility.Visible : Visibility.Collapsed;
        parts.Toggle.Content = item.Enabled ? "禁用" : "启用";
    }

    private void ApplyRowCheck(RowParts parts)
    {
        var on = parts.Item is { } item && _selected.Contains(item.Path);
        parts.Check.Background = on ? ThemeManager.BrushAccent : new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
        parts.Check.BorderBrush = on ? ThemeManager.BrushAccent : ThemeManager.BrushCardBorder;
        parts.CheckGlyph.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ToggleRowSelection(RowParts parts)
    {
        if (parts.Item is not { } item) return;
        if (!_selected.Remove(item.Path)) _selected.Add(item.Path);
        ApplyRowCheck(parts);
        UpdateSelection();
    }

    private async Task ToggleRowEnabledAsync(RowParts parts)
    {
        if (parts.Item is not { } item) return;
        try
        {
            if (!LumenRuntime.Library.SetEnabled(item, !item.Enabled))
                await MessageDialog.ShowAsync(XamlRoot, "无法切换", "目标文件已存在或源文件已消失。");
        }
        catch (Exception ex)
        {
            await MessageDialog.ShowAsync(XamlRoot, "无法切换", ex.Message);
        }
        await ReloadAsync();
    }

    private static ImageBrush? IconFor(LibraryItem item)
    {
        if (string.IsNullOrWhiteSpace(item.IconPath)) return null;
        try
        {
            if (!File.Exists(item.IconPath)) return null;
            return IconFor(item.IconPath!);
        }
        catch
        {
            return null;
        }
    }

    private static string LetterOf(LibraryItem item) => item.Kind switch
    {
        "world" => "W",
        "resourcepack" => "R",
        "shader" => "S",
        _ => string.IsNullOrWhiteSpace(item.Title) ? "M" : item.Title[..1].ToUpperInvariant()
    };

    /// <summary>行壳里的固定部件：复用时不重新查树，直接拿引用改数据。</summary>
    private sealed class RowParts
    {
        public LibraryItem? Item;
        public Button Check = null!;
        public FontIcon CheckGlyph = null!;
        public Border Mark = null!;
        public TextBlock MarkLetter = null!;
        public TextBlock Title = null!;
        public Border DisabledTag = null!;
        public Border LoaderTag = null!;
        public TextBlock LoaderText = null!;
        public TextBlock Line2 = null!;
        public TextBlock Line3 = null!;
        public Button Details = null!;
        public Button Toggle = null!;
        public Button Open = null!;
        public Button Remove = null!;
    }
    private static readonly Dictionary<string, ImageBrush> IconCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 模组图标按路径复用同一个 ImageBrush（而不只是 BitmapImage）。每次进库都新建
    /// ImageBrush 会在原生层为同一张图重复建合成刷和事件，几十行累起来就是每次几十个句柄。
    /// </summary>
    private static ImageBrush? IconFor(string path)
    {
        if (IconCache.TryGetValue(path, out var cached)) return cached;
        try
        {
            var brush = new ImageBrush
            {
                // 图标只显示 42px，按 2 倍解码就够了：整包图标解码是进库时卡顿的大头。
                ImageSource = new BitmapImage(new Uri("file:///" + path.Replace('\\', '/')))
                {
                    DecodePixelWidth = 84,
                    DecodePixelType = DecodePixelType.Logical
                },
                Stretch = Stretch.UniformToFill
            };
            // 省内存模式把图标缓存压到 64 张（每张按 84px 解码，约 28 KB），来回翻库时会重建。
            if (IconCache.Count > (LumenRuntime.Settings.Settings.MemorySaver ? 64 : 192)) IconCache.Clear();
            IconCache[path] = brush;
            return brush;
        }
        catch
        {
            return null;
        }
    }

    private static Border BuildMark(LibraryItem item)
    {
        var host = new Border
        {
            Width = 42,
            Height = 42,
            CornerRadius = new CornerRadius(11),
            Background = ThemeManager.Brush("BrushAccentSoft", Alpha(ThemeManager.Accent, 0x14)),
            VerticalAlignment = VerticalAlignment.Center
        };
        if (!string.IsNullOrWhiteSpace(item.IconPath) && File.Exists(item.IconPath))
        {
            try
            {
                var brush = IconFor(item.IconPath!);
                if (brush is not null)
                {
                    host.Background = brush;
                    return host;
                }
            }
            catch { }
        }
        var letter = item.Kind switch
        {
            "world" => "W",
            "resourcepack" => "R",
            "shader" => "S",
            _ => string.IsNullOrWhiteSpace(item.Title) ? "M" : item.Title[..1].ToUpperInvariant()
        };
        host.Child = new TextBlock
        {
            Text = letter,
            FontSize = 15,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)Application.Current.Resources["BrushMint"]
        };
        return host;
    }

    private static Border PillTag(string text, Color color) => new()
    {
        Padding = new Thickness(7, 2, 7, 2),
        CornerRadius = new CornerRadius(6),
        Background = new SolidColorBrush(Color.FromArgb(22, color.R, color.G, color.B)),
        Child = new TextBlock { Text = text, FontSize = 10, Foreground = new SolidColorBrush(color) }
    };

    /// <summary>
    /// 行内选择框用轻量 Border 自绘，不用 CheckBox：库页每次进入会 realize 几十行，
    /// 原生 CheckBox 的视觉状态/指针事件会在原生层留下几十个 Event 句柄，反复进出库页
    /// 句柄只涨不降。Border + Tapped 只有一次命中测试，离开页面随视觉树一起释放。
    /// </summary>
    private Button BuildRowCheck(LibraryItem item)
    {
        var glyph = new FontIcon
        {
            Glyph = "\uE73E",
            FontSize = 10,
            Foreground = ThemeManager.Brush("BrushOnAccent", Color.FromArgb(0xFF, 0, 0, 0))
        };
        var box = new Button
        {
            Width = 20,
            Height = 20,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
            BorderBrush = ThemeManager.BrushCardBorder,
            Content = glyph,
            Tag = item
        };
        AutomationProperties.SetName(box, "选择 " + item.Title);
        void Apply(bool on)
        {
            box.Background = on ? ThemeManager.BrushAccent : new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
            box.BorderBrush = on ? ThemeManager.BrushAccent : ThemeManager.BrushCardBorder;
            glyph.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        }
        Apply(_selected.Contains(item.Path));
        box.Click += (_, _) =>
        {
            var now = !_selected.Contains(item.Path);
            if (now) _selected.Add(item.Path); else _selected.Remove(item.Path);
            Apply(now);
            UpdateSelection();
        };
        return box;
    }

    private void SetSelected(LibraryItem item, bool selected)
    {
        if (selected) _selected.Add(item.Path); else _selected.Remove(item.Path);
        UpdateSelection();
    }

    private void UpdateSelection()
    {
        var items = CurrentItems();
        var all = items.Count > 0 && items.All(item => _selected.Contains(item.Path));
        SelectAllBox.IsEnabled = items.Count > 0;
        SelectAllBox.Background = all ? ThemeManager.BrushAccent : new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
        SelectAllBox.BorderBrush = all ? ThemeManager.BrushAccent : ThemeManager.BrushCardBorder;
        SelectAllGlyph.Visibility = all ? Visibility.Visible : Visibility.Collapsed;
        SelectionText.Text = _selected.Count == 0 ? "全选" : "已选 " + _selected.Count + " 项";
        var has = _selected.Count > 0;
        BatchEnableButton.IsEnabled = has && _kind == "mod";
        BatchDisableButton.IsEnabled = has && _kind == "mod";
        BatchUpdateButton.IsEnabled = has && _kind == "mod";
        BatchDeleteButton.IsEnabled = has;
    }

    private async void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        var items = CurrentItems();
        var check = _selected.Count != items.Count || _selected.Count == 0;
        _selected.Clear();
        if (check)
            foreach (var item in items) _selected.Add(item.Path);
        // 只改勾选状态：更新已实装的行 + 顶部计数，不重建整表（以前这里会重新渲染并重播入场）。
        UpdateSelection();
        ItemList.RefreshRealized();
        await Task.CompletedTask;
    }

    private List<LibraryItem> SelectedItems() => CurrentItems().Where(item => _selected.Contains(item.Path)).ToList();

    private async Task EnsureSelectionAsync()
    {
        if (_selected.Count == 0)
            await MessageDialog.ShowAsync(XamlRoot, "还没有选择", "先勾选要操作的内容。");
    }

    private async void BatchEnable_Click(object sender, RoutedEventArgs e)
    {
        await EnsureSelectionAsync();
        var count = LumenRuntime.Library.SetEnabled(SelectedItems(), true);
        await ReloadAsync();
        if (_selected.Count > 0) await MessageDialog.ShowAsync(XamlRoot, "已启用", "已启用 " + count + " 个模组。");
    }

    private async void BatchDisable_Click(object sender, RoutedEventArgs e)
    {
        await EnsureSelectionAsync();
        var count = LumenRuntime.Library.SetEnabled(SelectedItems(), false);
        await ReloadAsync();
        if (_selected.Count > 0) await MessageDialog.ShowAsync(XamlRoot, "已禁用", "已禁用 " + count + " 个模组。");
    }

    private async void BatchUpdate_Click(object sender, RoutedEventArgs e)
    {
        await EnsureSelectionAsync();
        var mods = SelectedItems();
        if (mods.Count > 0) await RunUpdatesAsync(mods);
    }

    private async void BatchDelete_Click(object sender, RoutedEventArgs e)
    {
        await EnsureSelectionAsync();
        var items = SelectedItems();
        if (items.Count == 0) return;
        var modal = GlassModal.Show("删除 " + items.Count + " 项内容", "文件会被永久删除，无法撤销。", 480);
        modal.PrimaryText = "删除";
        modal.PrimaryInvoked = async () =>
        {
            var count = 0;
            foreach (var item in items)
            {
                try { LumenRuntime.Library.Delete(item); count++; }
                catch (Exception ex) { AppLog.Warn("library", "删除失败：" + ex.Message); }
            }
            _selected.Clear();
            modal.Close();
            await ReloadAsync();
            await MessageDialog.ShowAsync(XamlRoot, "删除完成", "已删除 " + count + " 项内容。");
        };
        await modal.WaitAsync();
    }

    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null) return;
        if (_kind == "world")
        {
            await MessageDialog.ShowAsync(XamlRoot, "导入世界", "请把世界文件夹直接放入 saves 目录，或在实例页打开游戏目录。");
            return;
        }
        var picker = new FileOpenPicker();
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(MainWindow.Current));
        picker.ViewMode = PickerViewMode.List;
        picker.SuggestedStartLocation = PickerLocationId.Downloads;
        if (_kind == "mod") picker.FileTypeFilter.Add(".jar");
        else { picker.FileTypeFilter.Add(".zip"); }
        var files = await picker.PickMultipleFilesAsync();
        if (files.Count == 0) return;
        var failed = 0;
        foreach (var file in files)
        {
            try { LumenRuntime.Library.Import(file.Path, _current, _kind); }
            catch (Exception ex) { failed++; AppLog.Warn("library", "导入失败：" + ex.Message); }
        }
        await ReloadAsync();
        var message = "已导入 " + (files.Count - failed) + " 个文件。";
        if (failed > 0) message += "\n" + failed + " 个文件导入失败。";
        await MessageDialog.ShowAsync(XamlRoot, "导入完成", message);
    }

    private async Task ShowDetailsAsync(LibraryItem item)
    {
        if (item.Kind == "world")
        {
            // 世界没有 jar 详情：直接打开所在的存档目录。
            OpenItem(item);
            return;
        }

        if (item.Kind == "mod")
        {
            ModrinthVersion? version = null;
            GlassModal? busy = null;
            try
            {
                // 指纹改成按需算：扫描阶段不再读一遍整个 jar，只有打开详情才花这一下。
                var sha1 = LumenRuntime.Library.Sha1Of(item);
                if (!string.IsNullOrWhiteSpace(sha1))
                {
                    busy = GlassModal.Show("识别模组", "正在向 Modrinth 匹配文件指纹…", 430);
                    busy.HideButtons();
                    busy.SetBusy(true);
                    version = await LumenRuntime.Modrinth.LookupByHashAsync(sha1);
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn("library", "Modrinth 指纹查询失败：" + ex.Message);
            }
            finally
            {
                busy?.Close();
            }

            ModrinthProject? project = null;
            if (version is not null && !string.IsNullOrWhiteSpace(version.ProjectId))
            {
                try { project = await LumenRuntime.Modrinth.ProjectAsync(version.ProjectId); }
                catch (Exception ex) { AppLog.Warn("library", "读取 Modrinth 项目失败：" + ex.Message); }
            }
            project ??= await FindProjectAsync(item);
            if (project is not null)
            {
                await ProjectDetailDialog.ShowAsync(XamlRoot, project, _current, item.Version, true);
                return;
            }
        }
        await ShowLocalDetailsAsync(item);
    }

    private async Task<ModrinthProject?> FindProjectAsync(LibraryItem item)
    {
        try
        {
            var query = SearchQuery(item);
            if (query.Length < 3) return null;
            var result = await LumenRuntime.Modrinth.SearchAsync(query, "mod", "", "", 0, 10);
            var key = NormalizeKey(query);
            var hit = result.Hits.FirstOrDefault(h => NormalizeKey(h.Title) == key)
                ?? result.Hits.FirstOrDefault(h => NormalizeKey(h.Title).Contains(key) || key.Contains(NormalizeKey(h.Title)));
            if (hit is null || string.IsNullOrWhiteSpace(hit.ProjectId)) return null;
            return await LumenRuntime.Modrinth.ProjectAsync(hit.ProjectId);
        }
        catch (Exception ex)
        {
            AppLog.Warn("library", "Modrinth 搜索匹配失败：" + ex.Message);
            return null;
        }
    }

    private static string SearchQuery(LibraryItem item)
    {
        var name = Path.GetFileNameWithoutExtension(item.Name);
        name = Regex.Replace(name ?? "", @"\[[^\]]*\]", " ");
        name = Regex.Replace(name, @"(?i)(fabric|forge|neoforge|quilt)[-_]?\d.*$", " ");
        name = Regex.Replace(name, @"[-_ ]?v?\d+(\.\d+)+.*$", " ");
        return Regex.Replace(name, @"[-_]+", " ").Trim();
    }

    private static string NormalizeKey(string? value)
        => Regex.Replace((value ?? "").ToLowerInvariant(), "[^a-z0-9]", "");

    private async Task ShowLocalDetailsAsync(LibraryItem item)
    {
        var modal = GlassModal.Show(item.Title, item.Subtitle, 560);
        var details = new StackPanel { Spacing = 8 };
        void Line(string label, string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            var row = new Grid { ColumnSpacing = 14 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(94) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.Children.Add(new TextBlock { Text = label, FontSize = 11.5, Foreground = (Brush)Application.Current.Resources["BrushTextTertiary"] });
            var body = new TextBlock { Text = value, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = (Brush)Application.Current.Resources["BrushTextSecondary"] };
            Grid.SetColumn(body, 1);
            row.Children.Add(body);
            details.Children.Add(row);
        }
        Line("文件", item.Name);
        Line("版本", item.Version);
        Line("加载器", item.Loader);
        Line("作者", item.Authors);
        Line("格式", item.PackFormat > 0 ? "pack_format " + item.PackFormat : null);
        Line("大小", FormatSize(item.Size));
        Line("修改", FormatTime(item.Modified));
        Line("SHA1", LumenRuntime.Library.Sha1Of(item));
        Line("路径", item.Path);
        if (!string.IsNullOrWhiteSpace(item.Description))
        {
            details.Children.Add(new TextBlock
            {
                Text = item.Description,
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = (Brush)Application.Current.Resources["BrushTextSecondary"],
                Margin = new Thickness(0, 6, 0, 0)
            });
        }
        modal.Body.Children.Add(new ScrollViewer
        {
            MaxHeight = 300,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = details
        });
        modal.PrimaryText = "打开目录";
        modal.PrimaryInvoked = () => { OpenItem(item); return Task.CompletedTask; };
        modal.SecondaryText = "关闭";
        await modal.WaitAsync();
    }

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null) return;
        if (_kind != "mod")
        {
            SelectTab("mod");
            await RenderAsync(++_renderVersion);
        }
        var mods = CurrentItems().ToList();
        if (mods.Count == 0)
        {
            await MessageDialog.ShowAsync(XamlRoot, "没有模组", "当前实例还没有安装任何模组。");
            return;
        }
        await RunUpdatesAsync(mods);
    }

    private async Task RunUpdatesAsync(IReadOnlyList<LibraryItem> mods)
    {
        if (_current is null) return;
        var busy = GlassModal.Show("检查模组更新", "正在向 Modrinth 查询最新版本…", 560);
        busy.HideButtons();
        busy.SetCloseAllowed(false);
        var status = new TextBlock
        {
            Text = "正在计算 " + mods.Count + " 个文件的指纹…",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)Application.Current.Resources["BrushTextSecondary"]
        };
        var bar = new ProgressBar { IsIndeterminate = true, Height = 4, CornerRadius = new CornerRadius(2) };
        busy.Body.Children.Add(status);
        busy.Body.Children.Add(bar);

        IReadOnlyList<ModrinthService.ModFileUpdate> updates;
        try
        {
            updates = await LumenRuntime.Modrinth.CheckUpdatesAsync(mods, _current.Kernel, LoaderTag(_current.Loader));
        }
        catch (Exception ex)
        {
            busy.Close();
            AppLog.Warn("library", "检查模组更新失败：" + ex.Message);
            await MessageDialog.ShowAsync(XamlRoot, "检查更新失败", ex.Message);
            return;
        }
        busy.Close();

        if (updates.Count == 0)
        {
            await MessageDialog.ShowAsync(XamlRoot, "已是最新", "已检查 " + mods.Count + " 个模组，没有发现可更新版本。");
            return;
        }

        var confirm = GlassModal.Show("发现 " + updates.Count + " 个更新", "更新会替换原模组文件，世界与配置不受影响。", 560);
        var list = new StackPanel { Spacing = 9 };
        foreach (var update in updates.Take(10))
        {
            var row = new StackPanel { Spacing = 2 };
            row.Children.Add(new TextBlock
            {
                Text = update.Item.Title,
                FontSize = 13,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            row.Children.Add(new TextBlock
            {
                Text = update.Version.VersionNumber + "  ·  " + update.FileName,
                FontSize = 11,
                Foreground = (Brush)Application.Current.Resources["BrushTextTertiary"],
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            list.Children.Add(row);
        }
        if (updates.Count > 10)
            list.Children.Add(new TextBlock { Text = "以及另外 " + (updates.Count - 10) + " 个模组", FontSize = 11, Foreground = (Brush)Application.Current.Resources["BrushTextTertiary"] });
        confirm.Body.Children.Add(list);
        confirm.PrimaryText = "更新全部";
        confirm.SecondaryText = "稍后";
        confirm.PrimaryInvoked = async () =>
        {
            confirm.HideButtons();
            confirm.SetCloseAllowed(false);
            var updateStatus = new TextBlock
            {
                Text = "准备更新…",
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = (Brush)Application.Current.Resources["BrushTextSecondary"]
            };
            var updateBar = new ProgressBar { Height = 4, CornerRadius = new CornerRadius(2), Minimum = 0, Maximum = 100 };
            confirm.Body.Children.Add(updateStatus);
            confirm.Body.Children.Add(updateBar);
            IProgress<DownloadProgress> progress = new Progress<DownloadProgress>(p =>
            {
                updateBar.Value = Math.Clamp(p.Percent, 0, 100);
                updateStatus.Text = p.Message;
            });
            var done = 0;
            var failed = 0;
            foreach (var update in updates)
            {
                try
                {
                    progress.Report(new DownloadProgress("update", 0, 0, 0, 0, update.Item.Title));
                    await LumenRuntime.Modrinth.ApplyUpdateAsync(update, progress);
                    done++;
                }
                catch (Exception ex)
                {
                    failed++;
                    AppLog.Warn("library", "更新 " + update.Item.Title + " 失败：" + ex.Message);
                }
            }
            confirm.Close();
            await ReloadAsync();
            var message = "已更新 " + done + " 个模组。";
            if (failed > 0) message += "\n" + failed + " 个模组更新失败，已保留原文件，请稍后重试。";
            await MessageDialog.ShowAsync(XamlRoot, "更新完成", message);
        };
        await confirm.WaitAsync();
    }

    private static string LoaderTag(string loader) => loader switch
    {
        "Fabric" => "fabric",
        "Quilt" => "quilt",
        "Forge" => "forge",
        "NeoForge" => "neoforge",
        _ => ""
    };

    private static Button SmallButton(string label, bool danger = false)
    {
        var button = new Button
        {
            Content = label,
            Tag = "no-motion",
            Height = 30,
            Padding = new Thickness(11, 0, 11, 0),
            FontSize = 11.5,
            CornerRadius = new CornerRadius(8),
            Background = ThemeManager.Brush("BrushFillSubtle", Alpha(ThemeManager.Text, 0x0A)),
            BorderBrush = ThemeManager.BrushCardBorder,
            BorderThickness = new Thickness(1)
        };
        if (danger)
            button.Foreground = ThemeManager.BrushDanger;
        return button;
    }

    private async Task DeleteAsync(LibraryItem item)
    {
        var modal = GlassModal.Show("删除内容", item.Title, 460);
        modal.Body.Children.Add(new TextBlock
        {
            Text = "此操作会永久删除文件，无法撤销。",
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)Application.Current.Resources["BrushTextSecondary"]
        });
        modal.PrimaryText = "删除";
        modal.PrimaryInvoked = async () =>
        {
            try
            {
                LumenRuntime.Library.Delete(item);
                modal.Close();
                await ReloadAsync();
            }
            catch (Exception ex)
            {
                await MessageDialog.ShowAsync(XamlRoot, "删除失败", ex.Message);
            }
        };
        await modal.WaitAsync();
    }

    private void OpenItem(LibraryItem item)
    {
        try
        {
            var args = item.IsDirectory ? "\"" + item.Path + "\"" : "/select,\"" + item.Path + "\"";
            Process.Start(new ProcessStartInfo("explorer.exe", args) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Warn("library", "打开失败：" + ex.Message);
        }
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null) return;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", NovaLink.Lumen.Services.Minecraft.LibraryService.FolderFor(_current, _kind)) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Warn("library", "打开目录失败：" + ex.Message);
        }
    }

    private void ShowEmpty(string message)
    {
        ItemList.Visibility = Visibility.Collapsed;
        EmptyPanel.Visibility = Visibility.Visible;
        EmptyText.Text = message;
    }

    private static string FormatSize(long bytes)
    {
        if (bytes <= 0) return "0 B";
        string[] units = { "B", "KB", "MB", "GB" };
        double value = bytes;
        var index = 0;
        while (value >= 1024 && index < units.Length - 1) { value /= 1024; index++; }
        return value.ToString(value >= 100 ? "0" : "0.0", CultureInfo.InvariantCulture) + " " + units[index];
    }

    private static string FormatTime(long unixMs)
    {
        if (unixMs <= 0) return "未知时间";
        var time = DateTimeOffset.FromUnixTimeMilliseconds(unixMs).ToLocalTime();
        return time.Year == DateTimeOffset.Now.Year ? time.ToString("MM-dd HH:mm") : time.ToString("yyyy-MM-dd");
    }
}
