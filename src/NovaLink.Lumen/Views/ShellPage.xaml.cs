using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using NovaLink.Lumen.Controls;
using NovaLink.Lumen.Core;
using NovaLink.Lumen.Core.Models;
using NovaLink.Lumen.Core.Plugins;
using NovaLink.Lumen.Plugins;
using NovaLink.Lumen.Services;
using NovaLink.Lumen.Services.Minecraft;
using NovaLink.Lumen.Services.Updates;
using NovaLink.Lumen.Views.Dialogs;
using NovaLink.Lumen.Views.Pages;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.System;
using Windows.UI;

namespace NovaLink.Lumen.Views;

public sealed partial class ShellPage : Page
{
    private string _active = "home";
    private string? _pendingNavTag;
    private DateTime _pendingNavAt;
    // 正在交给 Frame 的页面类型。导航在途时 Frame.CurrentSourcePageType 还是旧值，
    // 用它做去重会把「刚点的新目标」误判成「已经是这个页面」而整段跳过。
    private Type? _navigatingTo;
    /// <summary>已经显示出来的页面类型：Frame 用 SuppressNavigationTransitionInfo 导航后 CurrentSourcePageType 会是 null。</summary>
    private Type? _activeType;
    private FrameworkElement? _currentPage;
    private readonly List<Button> _pluginNavButtons = new();
    private readonly List<(string Title, string Message, string Level)> _pluginNotices = new();
    private int _toastToken;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _dockTimer;
    private bool _rootSwitching;
    private Microsoft.UI.Xaml.Media.Animation.Storyboard? _rootSwitchSpin;
    private readonly BackgroundMusicService _music;
    private bool _musicProgressSyncing;
    private bool _musicVolumeSyncing;
    private long _lastMusicPersist;
    private bool _musicVolumeDirty;
    private bool _musicUiReady;
    private MediaPlayer? _backgroundVideoPlayer;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _musicPulseTimer;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _musicProgressTimer;
    private bool _musicDetailOpen;
    private bool _musicDetailPinned;
    private GamePhase _lastGamePhase = GamePhase.Idle;
    private Storyboard? _musicDetailStory;
    public AuroraBackdrop GlassBackdrop => Aurora;
    public BackgroundMusicService Music => _music;

    public static ShellPage? Current { get; private set; }

    public ShellPage()
    {
        InitializeComponent();
        Current = this;
        // 关掉 Frame 自己的导航日志：App 没有「后退」功能，但 Frame 默认会把每一页塞进
        // BackStack 并保留页面实例，来回切页时旧页面就一直被这个日志钉住（实测每次切页 +5MB，
        // 切十次涨到 380MB）。关掉之后离开的页面才能真正被回收。
        ContentFrame.IsNavigationStackEnabled = false;
        // 页面缓存只留当前页：离开的页面尽快释放视觉树、图片和计时器。
        ResourceReclaimer.ConfigureFrame(ContentFrame);
        _music = new BackgroundMusicService(DispatcherQueue);
        _music.Changed += (_, _) => UpdateMusicDock();
        // 音乐台四个按钮也是玻璃胶囊，补上与卡片一致的悬停/按压手感。
        foreach (var musicButton in new[] { MusicModeButton, MusicPrevButton, MusicPlayButton, MusicNextButton })
            Motion.SlideHover(musicButton, 1.0);
        ContentFrame.Navigated += ContentFrame_Navigated;

        AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(Shell_PointerMoved), true);
        AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(Shell_PointerPressed), true);
        AddHandler(UIElement.PointerExitedEvent, new PointerEventHandler(Shell_PointerExited), true);
        AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) =>
        {
            IdleMemoryTrim.NoteActivity();
            Aurora.NoteInteraction();
        }), true);
        AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler((_, _) => Aurora.NoteInteraction()), true);
        AddHandler(UIElement.KeyDownEvent, new KeyEventHandler((_, _) => IdleMemoryTrim.NoteActivity()), true);
        Loaded += OnLoaded;
        Unloaded += (_, _) =>
        {
            try
            {
                _musicPulseTimer?.Stop();
                _musicProgressTimer?.Stop();
                if (_backgroundVideoPlayer is { } player)
                {
                    player.Pause();
                    player.Source = null;
                    player.Dispose();
                    _backgroundVideoPlayer = null;
                }
            }
            catch { }
            PluginUiService.Instance.DetachShell(this);
            LumenPluginHost.Notice -= OnPluginNotice;
            IdleMemoryTrim.Stop();
            _music.Dispose();
        };
        SizeChanged += (_, _) => { UpdateTopBar(); LayoutCustomBackground(); };
        // 左侧导航的选中底色不是「按钮自己变蓝」，而是底下一枚胶囊滑过去（竖直方向）。
        LiquidSlide.Enable(NavRailGrid, vertical: true,
            fill: () => (Brush)Application.Current.Resources["BrushNavSelected"], fixedRadius: 16);
        foreach (var button in NavButtons) AttachNavButton(button);
        Motion.RotateOnHover(BrandLogo, 4f, 1.04f);

        // 插件通知（App 层广播）→ 右下角气泡 + 铃铛历史。
        LumenPluginHost.Notice += OnPluginNotice;

        // 插件在窗口创建之前就已加载完，导航项已排队；这里补渲染一次。
        PluginUiService.Instance.AttachShell(this);

        // XAML 解析阶段 Slider 的初始 Value 会触发 ValueChanged（此时后面的 TextBlock 还没创建），
        // 所以所有音乐控件回调都以这个标志为准，构造完成后才允许响应。
        _musicUiReady = true;

        // 版本徽章走通道信息：测试版显示 "1.5.0 Preview"，正式版显示 "1.5.0"。
        // 写在这里而不是 XAML，是为了让"当前是不是测试版"只有 LauncherChannelInfo 一个真源。
        try
        {
            VersionChipText.Text = LauncherChannelInfo.DisplayVersion;
            ToolTipService.SetToolTip(VersionChipText, LauncherChannelInfo.ChannelLabel + " " + LauncherChannelInfo.DisplayVersion);
        }
        catch { }
    }

    private Button[] BuiltInNavButtons => new[] { NavHome, NavVersions, NavDiscover, NavForum, NavLibrary, NavMusic, NavSettings };

    private IEnumerable<Button> NavButtons
    {
        get
        {
            foreach (var button in BuiltInNavButtons) yield return button;
            foreach (var button in _pluginNavButtons) yield return button;
        }
    }

    /// <summary>当前激活的导航 tag（插件页面 retry 之类的场景用得到）。</summary>
    public string ActiveTag => _active;

    private void AttachNavButton(Button button)
    {
        // 导航项只做横向滑动（无缩放、无回弹）。之前 1.035 的悬停放大就是用户说的「果冻效果」。
        Motion.SlideHover(button, 3);
        button.PointerEntered += (_, _) =>
        {
            if ((button.Tag as string) == _active) return;
            // 未选中项悬停时给一枚和卡片同材质的玻璃底，离开由 UpdateNav() 还原。
            button.Background = (Brush)Application.Current.Resources["BrushGlass"];
            button.BorderBrush = (Brush)Application.Current.Resources["BrushGlassRim"];
            button.BorderThickness = new Thickness(1);
            var strong = (Brush)Application.Current.Resources["BrushText"];
            button.Foreground = strong;
            ApplyNavIconBrush(button, strong);
        };
        button.PointerExited += (_, _) => UpdateNav();
    }

    /// <summary>统一处理内置（Path 描边图标）与插件（FontIcon）两种导航项的着色。</summary>
    private static void ApplyNavIconBrush(Button button, Brush brush)
    {
        if (button.Content is not Grid grid || grid.Children.Count == 0 || grid.Children[0] is not StackPanel panel) return;

        if (panel.Children.Count > 0)
        {
            switch (panel.Children[0])
            {
                case Microsoft.UI.Xaml.Shapes.Path path:
                    path.Stroke = brush;
                    break;
                case FontIcon icon:
                    icon.Foreground = brush;
                    break;
            }
        }

        if (panel.Children.Count > 1 && panel.Children[1] is TextBlock label) label.Foreground = brush;
    }

    // ------------------------------------------------------------------
    // 插件导航项注入（由 PluginUiService 在插件登记完成后调用）
    // ------------------------------------------------------------------

    /// <summary>
    /// 用插件登记的导航项重建「插件区」。内置导航永不被顶掉，插件项追加在下面。
    /// 可在任意线程调用：非 UI 线程会排队到 UI 线程执行。
    /// </summary>
    public void SetPluginNavigation(IReadOnlyList<PluginNavItem> items)
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => SetPluginNavigation(items));
            return;
        }

        foreach (var old in _pluginNavButtons) NavItemsPanel.Children.Remove(old);
        _pluginNavButtons.Clear();

        if (items is { Count: > 0 })
        {
            foreach (var item in items)
            {
                var button = CreatePluginNavButton(item);
                NavItemsPanel.Children.Add(button);
                _pluginNavButtons.Add(button);
            }
        }

        UpdateNav();
    }

    private Button CreatePluginNavButton(PluginNavItem item)
    {
        var icon = new FontIcon
        {
            Glyph = string.IsNullOrWhiteSpace(item.Glyph) ? "\uE8F1" : item.Glyph!,
            FontSize = 22,
            Margin = new Thickness(0, 0, 0, 6),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var label = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(item.Title) ? "插件" : item.Title!,
            FontSize = 10,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            LineHeight = 12,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0),
            Padding = new Thickness(0),
            MaxWidth = 64,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var stack = new StackPanel
        {
            Orientation = Orientation.Vertical,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        stack.Children.Add(icon);
        stack.Children.Add(label);

        var grid = new Grid { Width = 64, Height = 64, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        grid.Children.Add(stack);

        var button = new Button
        {
            Tag = item.Tag,
            Content = grid,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Style = (Style)Application.Current.Resources["NavButton"]
        };

        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(button, "NavPlugin_" + item.Tag.Replace(':', '_').Replace('.', '_'));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, string.IsNullOrWhiteSpace(item.Title) ? "插件" : item.Title!);
        ToolTipService.SetToolTip(button, string.IsNullOrWhiteSpace(item.Title) ? item.Tag : item.Title);
        button.Click += Nav_Click;
        AttachNavButton(button);
        return button;
    }

    public void ApplyTheme(bool light)
    {
        Aurora.ApplyTheme(light);
        ContentFrame.RequestedTheme = light ? ElementTheme.Light : ElementTheme.Dark;
        BackdropTint.Fill = Solid(light ? Color.FromArgb(0x0C, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x18, 0x04, 0x0A, 0x12));
        // 首页的 hero 卡自带一套「原画 + scrim + 文字」取色，需要跟着主题换（换页重建时会自己套用）。
        if (ContentFrame.Content is NovaLink.Lumen.Views.Pages.HomePage home)
            home.ApplyTheme(light);
        NavRail.Background = Solid(light ? Color.FromArgb(0xC4, 0xF5, 0xF8, 0xFC) : Color.FromArgb(0x38, 0x06, 0x0B, 0x13));
        NavRail.BorderBrush = Solid(light ? Color.FromArgb(0x16, 0x00, 0x00, 0x00) : Color.FromArgb(0x12, 0xFF, 0xFF, 0xFF));
        LiquidSlide.Refresh(NavRailGrid);
        VersionChip.Background = Solid(light ? Color.FromArgb(0xC4, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x12, 0xFF, 0xFF, 0xFF));
        VersionChip.BorderBrush = Solid(light ? Color.FromArgb(0x1C, 0x00, 0x00, 0x00) : Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF));
        if (!SearchBox.FocusState.Equals(FocusState.Unfocused))
            SearchShell.BorderBrush = (Brush)Application.Current.Resources["BrushMint"];
        else
            SearchShell.BorderBrush = Solid(light ? Color.FromArgb(0x26, 0x0B, 0x1B, 0x2B) : Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF));
        SearchShortcut.Background = Solid(light ? Color.FromArgb(0x12, 0x0B, 0x1B, 0x2B) : Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF));
        GameStatusChip.Background = Solid(light ? Color.FromArgb(0x2A, 0x0C, 0x94, 0x78) : Color.FromArgb(0x2A, 0x0E, 0x2A, 0x22));
        GameStatusChip.BorderBrush = Solid(light ? Color.FromArgb(0x55, 0x0C, 0x94, 0x78) : Color.FromArgb(0x55, 0x7C, 0xEB, 0xD6));
        ProgressDock.Background = Solid(light ? Color.FromArgb(0xF7, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xF2, 0x0A, 0x12, 0x20));
        ProgressDock.BorderBrush = Solid(light ? Color.FromArgb(0x28, 0x0B, 0x1B, 0x2B) : Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF));
        ProgressDockBar.Background = Solid(light ? Color.FromArgb(0x1A, 0x0B, 0x1B, 0x2B) : Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF));
        if (CustomBackgroundVeil.Visibility == Visibility.Visible)
            UpdateBackgroundVeil(LumenRuntime.Settings.Settings.BackgroundDim);
    }

    private static SolidColorBrush Solid(Color color) => new(color);

    public void OpenAccountMenu() => Account_Click(AccountButton, new RoutedEventArgs());

    /// <summary>
    /// The Win2D canvas composites independently of the XAML opacity tree, so its stars stay
    /// bright above a translucent modal scrim and read as white noise. Collapse it while a
    /// modal is open instead of letting it float above the dim layer.
    /// </summary>
    public void SetBackdropVisible(bool visible)
    {
        if (Aurora is null) return;
        Aurora.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ContentFrame_Navigated(object sender, Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
    {
        if (e.Content is not FrameworkElement page) return;
        var previous = _currentPage;
        _currentPage = page;
        // 新页面已经进入 Frame，旧页面不再可见：立刻断开图片引用并清空它的内容树。
        // Frame.CacheSize=0 且禁用返回栈，所以这里不会让“返回”拿到一个被清空的页面。
        if (previous is not null && !ReferenceEquals(previous, page))
        {
            // 旧页面回收里那次 GC 会按住 UI 线程几十毫秒，等淡入动画起来之后再收。
            var stale = previous;
            DeferAfterFade(() => ResourceReclaimer.ReclaimPage(stale));
        }
        if (page.IsLoaded) AttachPageAfterFade(page);
        else page.Loaded += (_, _) => AttachPageAfterFade(page);
    }

    /// <summary>
    /// 把导航之后的重活（玻璃重扫、动效挂载、旧页面回收）推迟到 340ms 淡入结束之后。
    /// 这些都要遍历视觉树，和淡入挤在同一帧里就是 100-190ms 的卡顿。
    /// </summary>
    private void DeferAfterFade(Action work)
    {
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(340);
        timer.IsRepeating = false;
        timer.Tick += (_, _) =>
        {
            try { work(); }
            catch (Exception ex) { NovaLink.Lumen.Services.AppLog.Warn("ui", "延后任务失败：" + ex.Message); }
        };
        timer.Start();
    }

    private void AttachPageAfterFade(FrameworkElement page)
    {
        // 玻璃登记必须立刻做：它是这一页的视觉主体，延后会有一段时间“没有玻璃”。
        var start = PerfTrace.Begin();
        GlassPanes.Track(page);
        PerfTrace.End("导航-玻璃卡登记", start);
        // 再补一次：首帧前那次用的是 Frame.Content（可能还是旧页），这里在页面 Loaded 之后一定拿到新页。
        ThemeManager.ApplyButtonShape(page);
        ThemeManager.ApplyCardMaterial(page);
        DeferAfterFade(() =>
        {
            if (!ReferenceEquals(_currentPage, page)) return;
            AttachPageMotion(page);
        });
    }

    /// <summary>
    /// 导航后的动效挂载。AttachButtons 要遍历整棵视觉树、EnterPage 要给大量元素建动画，
    /// 两者分开计时，卡顿日志里才能看出是哪一半贵。
    /// </summary>
    private void AttachPageMotion(FrameworkElement page)
    {
        var start = PerfTrace.Begin();
        Motion.AttachButtons(page);
        PerfTrace.End("导航-AttachButtons", start);
        // 按钮形状（圆角矩形 / 胶囊）要等布局有高度之后才能按“高的一半”算，所以放在导航之后。
        ThemeManager.ApplyButtonShape(page);
        start = PerfTrace.Begin();
        // 页面入场动画和内容自身的首帧动画会叠加成"弹两下"，先关掉这一层，只保留 ContentFrame 的淡入。
        PerfTrace.End("导航-EnterPage", start);
    }

    private void Root_DragOver(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        e.AcceptedOperation = DataPackageOperation.Copy;
        e.DragUIOverride.Caption = "拖入以导入整合包";
        e.DragUIOverride.IsCaptionVisible = true;
        e.DragUIOverride.IsGlyphVisible = true;
    }

    private async void Root_Drop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var items = await e.DataView.GetStorageItemsAsync();
        var file = items.OfType<StorageFile>().FirstOrDefault(f =>
            f.Name.EndsWith(".mrpack", StringComparison.OrdinalIgnoreCase) ||
            f.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));
        if (file is null) return;
        await Dialogs.InstallModpackDialog.InstallAsync(XamlRoot, file.Path);
        if (ContentFrame.Content is Pages.VersionsPage page) page.Reload();
    }

    private DependencyObject? _lastPointerSource;

    private void Shell_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        // 浅色互动背景：点击处产生一圈涟漪
        if (Aurora is null) return;
        var p = e.GetCurrentPoint(this).Position;
        Aurora.Pulse(p.X, p.Y);
    }

    private void Shell_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        IdleMemoryTrim.NoteActivity();
        var start = PerfTrace.Begin();
        var point = e.GetCurrentPoint(Aurora).Position;
        Aurora.SetPointer(point.X, point.Y);

        // 按压/悬停缩放兜底：页面里运行时新建的按钮（列表行、卡片按钮）不一定走过
        // AttachButtons 的视觉树遍历，这里在指针扫过时补挂一次（幂等，不会重复订阅）。
        // 指针还在同一个元素里移动时不重复向上找：GetParent 走的是 COM，每次划动扫 16 层
        // 会在滚动/快速移动时占掉 UI 线程。
        if (!ReferenceEquals(e.OriginalSource, _lastPointerSource))
        {
            _lastPointerSource = e.OriginalSource as DependencyObject;
            EnsureButtonMotion(_lastPointerSource);
        }
        PerfTrace.End("交互-指针移动(含按钮补挂)", start, 3.0);
    }

    /// <summary>沿视觉树向上找最近的按钮并挂上统一的缩放动效（已挂过会直接忽略）。</summary>
    private static void EnsureButtonMotion(DependencyObject? source)
    {
        for (var depth = 0; source is not null && depth < 16; depth++)
        {
            if (source is ButtonBase button)
            {
                Motion.AttachButtonScale(button);
                return;
            }

            source = VisualTreeHelper.GetParent(source);
        }
    }

    private void Shell_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        _lastPointerSource = null;
        Aurora.ClearPointer();
    }

    private void SearchBox_GotFocus(object sender, RoutedEventArgs e)
    {
        SearchShell.BorderBrush = (Brush)Application.Current.Resources["BrushMint"];
        SearchShell.BorderThickness = new Thickness(1.2);
    }

    private void SearchBox_LostFocus(object sender, RoutedEventArgs e)
    {
        SearchShell.BorderBrush = Solid(ThemeManager.IsLight
            ? Color.FromArgb(0x26, 0x0B, 0x1B, 0x2B)
            : Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF));
        SearchShell.BorderThickness = new Thickness(1);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // 缓存上限只在启动时设一次：运行时改 CacheSize 会清空缓存并把内容置空。
        ContentFrame.CacheSize = 3;
            // 调试（魔鬼测试用）：把每一次点击写进日志（只在 --perf-hud 下生效）。
            AddHandler(UIElement.PointerReleasedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler(OnUiProbePointerReleased), true);
        LumenRuntime.Accounts.AccountsChanged += (_, _) => DispatcherQueue.TryEnqueue(RefreshAccount);
        LumenRuntime.Settings.Changed += (_, _) => DispatcherQueue.TryEnqueue(RefreshAccount);
        ProgressCenter.Changed += () => DispatcherQueue.TryEnqueue(RefreshProgressDock);
        LumenRuntime.Launch.StateChanged += state => DispatcherQueue.TryEnqueue(() => ApplyGameState(state));
        RefreshAccount();
        Navigate("home");
        Motion.Pulse(StatusDot, 0.55, 1, 2800);
        ApplyGameState(LumenRuntime.Launch.State);
        UpdateTopBar();
        ApplyBackground();
        ConfigureMusic();
        _musicPulseTimer ??= DispatcherQueue.CreateTimer();
        _musicPulseTimer.Interval = TimeSpan.FromMilliseconds(50);
        _musicPulseTimer.IsRepeating = true;
        _musicPulseTimer.Tick += (_, _) =>
        {
            var start = PerfTrace.Begin();
            Aurora.SetMusicSpectrum(_music.GetSpectrum());
            PerfTrace.End("定时-音乐频谱(50ms)", start, 3.0);
        };
        _musicPulseTimer.Start();

        // 音乐台详情区的进度刷新：450ms 一次即可，比频谱的 50ms 定时器轻得多。
        if (_musicProgressTimer is null)
        {
            _musicProgressTimer = DispatcherQueue.CreateTimer();
            _musicProgressTimer.Interval = TimeSpan.FromMilliseconds(450);
            _musicProgressTimer.IsRepeating = true;
            _musicProgressTimer.Tick += (_, _) => RefreshMusicProgress();
        }
        _musicProgressTimer.Start();
        IdleMemoryTrim.Start(DispatcherQueue, MainWindow.Current);
        // 设置里打开过「显示调试信息」就接管 HUD 初始状态（命令行 --perf-hud 由 MainWindow 处理）。
        if (LumenRuntime.Settings.Settings.ShowDebugOverlay) MainWindow.Current?.SetDebugOverlay(true);
    }

    /// <summary>只刷新音乐相关的状态（导入/清空/移除曲目后调用）。</summary>
    public void RefreshMusicTracks()
    {
        ConfigureMusic(false);
        UpdateMusicDock();
    }

    public void ApplyBackgroundAndMusic()
    {
        ApplyBackground();
        ConfigureMusic(false);
        UpdateMusicDock();
    }

    public void ApplyBackground()
    {
        var s = LumenRuntime.Settings.Settings;
        // 复用同一个 MediaPlayer：反复 SetMediaPlayer(null) / Dispose / 新建播放器会让
        // MediaPlayerElement 在视频解码器还没释放时重建，WinUI 会直接原生崩溃。
        try { _backgroundVideoPlayer?.Pause(); } catch { }
        CustomBackgroundImage.Visibility = Visibility.Collapsed;
        CustomBackgroundVideo.Visibility = Visibility.Collapsed;
        CustomBackgroundVeil.Visibility = Visibility.Collapsed;

        var kind = s.BackgroundKind ?? "default";
        var path = s.BackgroundPath ?? "";
        if (kind == "image" && File.Exists(path))
        {
            try
            {
                CustomBackgroundImage.Source = new BitmapImage(new Uri(path));
                CustomBackgroundImage.Visibility = Visibility.Visible;
                CustomBackgroundImage.Opacity = 1.0 - Math.Clamp(s.BackgroundDim, 0, 0.7);
                Aurora.Visibility = Visibility.Collapsed;
            }
            catch { kind = "default"; }
        }
        else if (kind == "video" && File.Exists(path))
        {
            try
            {
                var player = EnsureBackgroundVideoPlayer();
                player.IsLoopingEnabled = true;
                player.IsMuted = !s.BackgroundVideoSound;
                player.AutoPlay = true;
                player.Source = MediaSource.CreateFromUri(new Uri(path));
                CustomBackgroundVideo.Visibility = Visibility.Visible;
                CustomBackgroundVideo.Opacity = 1.0 - Math.Clamp(s.BackgroundDim, 0, 0.7);
                Aurora.Visibility = Visibility.Collapsed;
            }
            catch (Exception ex)
            {
                AppLog.Warn("background", "视频背景加载失败：" + ex.Message);
                kind = "default";
            }
        }
        else
        {
            kind = "default";
        }

        if (kind != "video" && _backgroundVideoPlayer is { } oldPlayer)
        {
            try { oldPlayer.Pause(); oldPlayer.Source = null; } catch { }
        }

        if (kind == "default")
        {
            Aurora.Visibility = Visibility.Visible;
            CustomBackgroundImage.Source = null;
        }
        else
        {
            UpdateBackgroundVeil(s.BackgroundDim);
        }
        LayoutCustomBackground();
    }

    private MediaPlayer EnsureBackgroundVideoPlayer()
    {
        if (_backgroundVideoPlayer is not null) return _backgroundVideoPlayer;
        var player = new MediaPlayer
        {
            IsLoopingEnabled = true,
            IsMuted = true,
            AutoPlay = false
        };
        player.MediaFailed += (_, args) =>
        {
            AppLog.Warn("background", "视频背景播放失败：" + args.ErrorMessage);
            DispatcherQueue.TryEnqueue(() =>
            {
                CustomBackgroundVideo.Visibility = Visibility.Collapsed;
                CustomBackgroundVeil.Visibility = Visibility.Collapsed;
                Aurora.Visibility = Visibility.Visible;
            });
        };
        _backgroundVideoPlayer = player;
        // 视频也按「铺满但不变形」显示：XAML 里已设 UniformToFill，
        // 这里再显式写一次，避免某些 MediaPlayer 版本或重建 Payer 后把 Stretch 丢掉而出现黑边。
        CustomBackgroundVideo.Stretch = Stretch.UniformToFill;
        CustomBackgroundVideo.SetMediaPlayer(player);
        return player;
    }

    private void UpdateBackgroundVeil(double dim)
    {
        var light = ThemeManager.IsLight;
        CustomBackgroundVeil.Fill = new SolidColorBrush(light
            ? Windows.UI.Color.FromArgb(255, 246, 249, 252)
            : Windows.UI.Color.FromArgb(255, 5, 10, 18));
        CustomBackgroundVeil.Opacity = light
            ? Math.Clamp(0.32 + dim * 0.40, 0.32, 0.78)
            : Math.Clamp(0.52 + dim * 0.34, 0.52, 0.88);
        CustomBackgroundVeil.Visibility = Visibility.Visible;
    }

    private void LayoutCustomBackground()
    {
        var s = LumenRuntime.Settings.Settings;
        var scale = Math.Clamp(s.BackgroundScale <= 0 ? 1 : s.BackgroundScale, 1, 2.6);
        // 铺满但不改比例：Stretch=UniformToFill 已经保证「盖住窗口」，
        // 真正会露出底色的是平移量 —— 所以按当前缩放算出可平移上限，
        // 超出就把偏移夹住，宁可少移动一点也不留黑边。
        var maxOffset = (scale - 1) / (2 * 0.42);
        var ox = Math.Clamp(s.BackgroundOffsetX, -maxOffset, maxOffset);
        var oy = Math.Clamp(s.BackgroundOffsetY, -maxOffset, maxOffset);
        foreach (var transform in new[] { CustomImageTransform, CustomVideoTransform })
        {
            transform.CenterX = ActualWidth / 2;
            transform.CenterY = ActualHeight / 2;
            transform.ScaleX = scale;
            transform.ScaleY = scale;
            transform.TranslateX = ox * ActualWidth * 0.42;
            transform.TranslateY = oy * ActualHeight * 0.42;
        }
    }

    private void ConfigureMusic(bool autoplay = true)
    {
        var s = LumenRuntime.Settings.Settings;
        _music.Configure(s.MusicTracks, s.MusicMode, s.MusicVolume);
        // 上次在放的是在线曲目（有 last-played.json）就以它为准，哪怕本地也有曲库。
        var lastRemote = LumenRuntime.Music.LastPlayedOrNull();
        if (lastRemote is not null && LumenRuntime.Music.Get(lastRemote.Provider) is not null)
        {
            RestoreRemoteTrack(s.MusicAutoplay);
        }
        else if (_music.HasTracks)
        {
            var restore = s.MusicRememberPosition && s.MusicLastIndex >= 0 && s.MusicLastIndex < _music.TrackCount;
            var index = restore ? s.MusicLastIndex : 0;
            var startAt = restore ? TimeSpan.FromSeconds(Math.Max(0, s.MusicLastPositionSeconds)) : TimeSpan.Zero;
            // 上次退出时是暂停/停着的，这次就停在原位等着，不要一启动就响起来。
            var play = autoplay && s.MusicAutoplay && (!restore || s.MusicLastWasPlaying);
            AppLog.Info("music", "恢复上次播放：曲目 " + index + "，位置 " + (int)startAt.TotalSeconds + " 秒，自动播放 " + play);
            _music.PlayIndex(index, play, startAt);
        }
        else
        {
            // 没有本地曲库时，看看上次是不是在播在线曲目：缓存优先，没网也能放。
            RestoreRemoteTrack(s.MusicAutoplay);
        }
        UpdateMusicDock();
    }

    /// <summary>上次是在线曲目的话，这次启动把它放回音乐台（缓存优先，没网也能听）。</summary>
    private void RestoreRemoteTrack(bool autoplay)
    {
        try
        {
            var last = LumenRuntime.Music?.LoadLastPlayed();
            if (last is null) return;
            var provider = LumenRuntime.Music?.Get(last.Provider);
            if (provider is null) return;
            var startAt = TimeSpan.FromSeconds(Math.Max(0, last.PositionSeconds));
            var play = autoplay && LumenRuntime.Settings.Settings.MusicAutoplay;
            _ = RestoreRemoteTrackAsync(provider, last, play, startAt);
        }
        catch (Exception ex)
        {
            AppLog.Warn("music", "恢复上次在线曲目失败：" + ex.Message);
        }
    }

    private async Task RestoreRemoteTrackAsync(NovaLink.Lumen.Services.Music.IMusicProvider provider, NovaLink.Lumen.Services.Music.MusicService.LastPlayedTrack last, bool play, TimeSpan startAt)
    {
        try
        {
            string? url = null;
            var cached = false;
            if (NovaLink.Lumen.Services.Music.MusicCache.TryGet(provider.Key, last.Id, out var local))
            {
                url = local;
                cached = true;
            }
            else
            {
                var track = new NovaLink.Lumen.Services.Music.MusicTrack(provider.Key, last.Id, last.Title, last.Artist, string.Empty, last.CoverUrl);
                url = await provider.ResolveStreamUrlAsync(track);
            }
            if (string.IsNullOrWhiteSpace(url))
            {
                AppLog.Info("music", "上次的在线曲目这次没拿到直链（可能断网/受限），跳过恢复");
                return;
            }
            _music.PlayRemote(url, last.Title + " - " + last.Artist, startAt);
            if (!play) _music.Pause();
            SetRemoteTrackMeta(last.CoverUrl, null, provider.Key);
            UpdateMusicDock();
            AppLog.Info("music", "恢复上次在线曲目：" + last.Title + "（" + (cached ? "本地缓存" : "在线") + "，位置 " + (int)startAt.TotalSeconds + " 秒，自动播放 " + play + "）");
        }
        catch (Exception ex)
        {
            AppLog.Warn("music", "恢复上次在线曲目失败：" + ex.Message);
        }
    }

    /// <summary>把当前曲目、进度与「是否在播」写回设置，下次启动接着上次听。</summary>
    /// <param name="playingOverride">
    /// 刚点过播放/暂停时用「意图」覆盖 MediaPlayer 的状态：它的 PlaybackState 要过几十毫秒才变，
    /// 立刻读会读到旧值（表现为「明明点了暂停，重启后却又自己响起来」）。
    /// </param>
    public void PersistMusicState(bool? playingOverride = null, bool quiet = false)
    {
        try
        {
            var settings = LumenRuntime.Settings.Settings;
            // 在线曲目也用同一份文件记住，下次启动可恢复。
            if (_music.IsRemote)
            {
                var prev = LumenRuntime.Music?.LoadLastPlayed();
                if (prev is not null)
                {
                    LumenRuntime.Music!.SaveLastPlayed(prev with { PositionSeconds = Math.Max(0, _music.Position.TotalSeconds) });
                }
            }
            if (!settings.MusicRememberPosition) return;
            var index = _music.TrackIndex;
            settings.MusicLastIndex = index;
            settings.MusicLastPositionSeconds = index < 0 ? 0 : Math.Max(0, _music.Position.TotalSeconds);
            settings.MusicLastWasPlaying = index >= 0 && (playingOverride ?? _music.IsPlaying);
            // 只写盘、不广播：这条路径每次点播放/暂停都会走一遍，广播会让首页和论坛页整个重载。
            LumenRuntime.Settings.Save(notify: false);
            // 定时保存（每 10 秒一次）不写日志，避免刷屏；只有用户手动操作与退出时留一条。
            if (!quiet) AppLog.Info("music", "保存播放状态：曲目 " + index + "，位置 " + (int)settings.MusicLastPositionSeconds + " 秒，播放中 " + settings.MusicLastWasPlaying);
        }
        catch (Exception ex)
        {
            AppLog.Warn("music", "保存播放进度失败：" + ex.Message);
        }
    }

    /// <summary>定时保存进度（每 10 秒最多一次），避免崩溃/断电后只能从头开始。</summary>
    private void PersistMusicStateThrottled()
    {
        var now = Environment.TickCount64;
        if (now - _lastMusicPersist < 10000) return;
        _lastMusicPersist = now;
        PersistMusicState(quiet: true);
    }

    private void UpdateMusicDock()
    {
        var has = _music.HasTracks;
        MusicDock.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        Aurora.SetMusicPlaying(has && _music.IsPlaying);
        if (!has)
        {
            // 曲目被清空时顺手把悬停详情收回去，避免下次显示时停在展开态。
            ResetMusicDetail();
            return;
        }
        MusicTitle.Text = _music.CurrentTitle;
        MusicSubtitle.Text = _music.Tracks.Count + " 首 · " + BackgroundMusicService.ModeLabel(_music.Mode);
        MusicPlayIcon.Glyph = _music.IsPlaying ? "" : "";
        MusicModeIcon.Glyph = _music.Mode switch
        {
            "one" => "",
            "shuffle" => "",
            _ => ""
        };
        ToolTipService.SetToolTip(MusicModeButton, "播放方式：" + BackgroundMusicService.ModeLabel(_music.Mode));
        // 切回本地曲目时把在线封面/歌词撤掉，否则会一直挂着上一首在线歌的信息。
        if (_music.CurrentPath is not { } currentPath ||
            !currentPath.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            _remoteCoverUrl = null;
            _lyricsFromRemote = false;
        }
        UpdateMusicCover();
        EnsureMusicLyrics();
        UpdateMusicCoverSpin();
        RefreshMusicProgress();
    }

    // ---- 收起态的唱片：封面 + 旋转 + 歌词 ----

    private string? _musicCoverPath;
    private Storyboard? _musicCoverSpin;
    private string? _musicLyricPath;
    private readonly List<(TimeSpan At, string Text)> _lyricLines = [];
    private int _lyricShownIndex = -2;
    // 在线曲目没有本地文件：封面从 URL 取、歌词由平台接口给，不能再去读同名 .lrc。
    private string? _remoteCoverUrl;

    /// <summary>当前正在播的在线曲目属于哪个平台（本地曲目为 null）；音质按钮靠它取档位。</summary>
    private bool _lyricsFromRemote;

    /// <summary>
    /// 在线播放时由「音乐」页把远程封面与歌词交给音乐台。
    /// 本地曲目走原来的文件名 + 同名 .lrc 逻辑，两条路互不覆盖。
    /// </summary>
    public void SetRemoteTrackMeta(string? coverUrl, IReadOnlyList<(TimeSpan At, string Text)>? lyrics, string? providerKey = null)
    {
        _remoteCoverUrl = string.IsNullOrWhiteSpace(coverUrl) ? null : coverUrl;
        _ = providerKey; // 音质改为固定 320k，不再按平台记录
        _lyricsFromRemote = lyrics is { Count: > 0 };
        _lyricLines.Clear();
        if (_lyricsFromRemote)
        {
            _lyricLines.AddRange(lyrics!);
            _lyricLines.Sort((a, b) => a.At.CompareTo(b.At));
        }
        _musicCoverPath = null;
        _musicLyricPath = null;
        _lyricShownIndex = -2;
        UpdateMusicCover();
        UpdateMusicLyrics();
    }

    /// <summary>
    /// 封面从音频文件里取：WinRT 的缩略图会读 ID3/APE 的封面帧，
    /// 比自己解析标签省事，也不会因为某个格式没封面就崩。
    /// </summary>
    private async void UpdateMusicCover()
    {
        var path = _music.CurrentPath;
        if (string.Equals(path, _musicCoverPath, StringComparison.OrdinalIgnoreCase)) return;
        _musicCoverPath = path;
        MusicCoverImage.Source = null;
        MusicOrbIcon.Visibility = Visibility.Visible;
        if (path is null) return;

        // 在线曲目：直接用平台给的封面地址，取不到就保持音符图标。
        if (_remoteCoverUrl is { Length: > 0 } remote &&
            path.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var bitmap = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(remote));
                MusicCoverImage.Source = bitmap;
                MusicOrbIcon.Visibility = Visibility.Collapsed;
            }
            catch
            {
                // 封面地址失效就不显示，不影响播放。
            }
            return;
        }

        try
        {
            var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(path);
            var thumb = await file.GetThumbnailAsync(Windows.Storage.FileProperties.ThumbnailMode.MusicView, 192);
            if (thumb is null) return;
            var bitmap = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage();
            await bitmap.SetSourceAsync(thumb);
            // 异步回来时可能已经切歌了，别把上一首的封面贴到新歌上。
            if (!string.Equals(_music.CurrentPath, path, StringComparison.OrdinalIgnoreCase)) return;
            MusicCoverImage.Source = bitmap;
            MusicOrbIcon.Visibility = Visibility.Collapsed;
        }
        catch
        {
            // 没有封面/格式不支持时保持音符图标。
        }
    }

    /// <summary>播放时封面慢慢转，暂停时停下。</summary>
    private void UpdateMusicCoverSpin()
    {
        var spinning = _music.HasTracks && _music.IsPlaying;
        if (spinning && _musicCoverSpin is null)
        {
            var spin = new Storyboard { RepeatBehavior = RepeatBehavior.Forever };
            var turn = new DoubleAnimation
            {
                From = 0,
                To = 360,
                Duration = new Duration(TimeSpan.FromSeconds(14)),
                EnableDependentAnimation = true,
            };
            Storyboard.SetTarget(turn, MusicCoverTurn);
            Storyboard.SetTargetProperty(turn, "Angle");
            spin.Children.Add(turn);
            _musicCoverSpin = spin;
            spin.Begin();
        }
        else if (!spinning && _musicCoverSpin is not null)
        {
            _musicCoverSpin.Stop();
            _musicCoverSpin = null;
        }
    }

    /// <summary>歌词按同名 .lrc 读取；没有就明确显示「未找到歌词」，而不是留一片空白。</summary>
    private void EnsureMusicLyrics()
    {
        // 在线曲目的歌词由平台接口提供，别拿 URL 去改名找 .lrc。
        if (_lyricsFromRemote)
        {
            UpdateMusicLyrics();
            return;
        }
        var path = _music.CurrentPath;
        if (string.Equals(path, _musicLyricPath, StringComparison.OrdinalIgnoreCase))
        {
            UpdateMusicLyrics();
            return;
        }
        _musicLyricPath = path;
        _lyricLines.Clear();
        _lyricShownIndex = -2;
        MusicLyricNow.Text = "未找到歌词";
        MusicLyricNext.Text = string.Empty;
        if (path is null) return;

        try
        {
            var lrc = System.IO.Path.ChangeExtension(path, ".lrc");
            if (!System.IO.File.Exists(lrc)) return;
            foreach (var raw in System.IO.File.ReadAllLines(lrc))
            {
                var line = raw.Trim();
                if (line.Length < 6 || line[0] != '[') continue;
                var close = line.IndexOf(']');
                if (close <= 1) continue;
                var stamp = line[1..close];
                var text = line[(close + 1)..].Trim();
                if (text.Length == 0) continue;
                var parts = stamp.Split(':');
                if (parts.Length != 2) continue;
                if (!int.TryParse(parts[0], out var minutes)) continue;
                if (!double.TryParse(parts[1], System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var seconds)) continue;
                _lyricLines.Add((TimeSpan.FromSeconds(minutes * 60 + seconds), text));
            }
            _lyricLines.Sort((a, b) => a.At.CompareTo(b.At));
        }
        catch
        {
            _lyricLines.Clear();
        }
        UpdateMusicLyrics();
    }

    private void UpdateMusicLyrics()
    {
        if (_lyricLines.Count == 0)
        {
            MusicLyricNow.Text = _music.HasTracks ? "未找到歌词" : "暂无播放";
            MusicLyricNext.Text = string.Empty;
            return;
        }

        var position = _music.Position;
        var index = -1;
        for (var i = 0; i < _lyricLines.Count; i++)
        {
            if (_lyricLines[i].At > position) break;
            index = i;
        }
        if (index == _lyricShownIndex) return;
        _lyricShownIndex = index;
        MusicLyricNow.Text = index >= 0 ? _lyricLines[index].Text : "…";
        MusicLyricNext.Text = index + 1 < _lyricLines.Count ? _lyricLines[index + 1].Text : string.Empty;
    }

    /// <summary>
    /// 收起/展开的同时改尺寸：58px 的圆形唱片 ⇄ 352px 的胶囊面板。
    /// 圆角分两套——「更圆的按钮」开着时是正圆/大圆角，关着时是圆角方形，跟工具条按钮一致。
    /// </summary>
    private static Microsoft.UI.Xaml.Media.Animation.EasingFunctionBase MusicEaseSoftOut() =>
        new Microsoft.UI.Xaml.Media.Animation.CubicEase { EasingMode = EasingMode.EaseOut };

    private static Microsoft.UI.Xaml.Media.Animation.EasingFunctionBase MusicEaseSoftInOut() =>
        new Microsoft.UI.Xaml.Media.Animation.CubicEase { EasingMode = EasingMode.EaseInOut };

    private void AnimateMusicDockSize(bool open)
    {
        var pill = ThemeManager.PillButtons;
        var collapsedRadius = pill ? 29.0 : 16.0;
        var expandedRadius = pill ? 26.0 : 15.0;

        var fromWidth = MusicDock.ActualWidth > 1 ? MusicDock.ActualWidth : 58;
        var fromHeight = MusicDock.ActualHeight > 1 ? MusicDock.ActualHeight : 58;

        if (open)
        {
            MusicDock.CornerRadius = new CornerRadius(expandedRadius);
            MusicPanel.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            var targetHeight = Math.Max(120, MusicPanel.DesiredSize.Height);
            var story = new Storyboard();
            AddMusicDetailAnimation(story, MusicDock, "Width", fromWidth, 352, 200, 0, MusicEaseOut());
            AddMusicDetailAnimation(story, MusicDock, "Height", fromHeight, targetHeight, 200, 0, MusicEaseOut());
            story.Completed += (_, _) =>
            {
                if (!_musicDetailOpen) return;
                story.Stop();
                MusicDock.Width = 352;
                MusicDock.Height = double.NaN;
            };
            story.Begin();
            return;
        }

        var currentWidth = MusicDock.ActualWidth > 1 ? MusicDock.ActualWidth : fromWidth;
        var currentHeight = MusicDock.ActualHeight > 1 ? MusicDock.ActualHeight : fromHeight;
        MusicDock.Width = currentWidth;
        MusicDock.Height = currentHeight;
        var closing = new Storyboard();
        AddMusicDetailAnimation(closing, MusicDock, "Width", currentWidth, 58, 180, 0, MusicEaseInOut());
        AddMusicDetailAnimation(closing, MusicDock, "Height", currentHeight, 58, 180, 0, MusicEaseInOut());
        closing.Completed += (_, _) =>
        {
            if (_musicDetailOpen) return;
            closing.Stop();
            MusicDock.Width = 58;
            MusicDock.Height = 58;
            MusicDock.CornerRadius = new CornerRadius(collapsedRadius);
            MusicPanel.Visibility = Visibility.Collapsed;
            MusicOrb.Visibility = Visibility.Visible;
        };
        closing.Begin();
    }

    private void MusicToggle_Click(object sender, RoutedEventArgs e)
    {
        var wasPlaying = _music.IsPlaying;
        _music.Toggle();
        PersistMusicState(!wasPlaying);
    }

    private void MusicNext_Click(object sender, RoutedEventArgs e)
    {
        _music.Next();
        PersistMusicState();
    }

    private void MusicPrevious_Click(object sender, RoutedEventArgs e)
    {
        _music.Previous();
        PersistMusicState();
    }

    private void MusicMode_Click(object sender, RoutedEventArgs e)
    {
        var mode = _music.CycleMode();
        LumenRuntime.Settings.Settings.MusicMode = mode;
        LumenRuntime.Settings.Save(notify: false);
        UpdateMusicDock();
    }


    // ---- 音乐台：悬停放大 + 详情区（进度、时间、第几首、播放方式、音量）----

    private void MusicDock_PointerEntered(object sender, PointerRoutedEventArgs e) => SetMusicDetailOpen(true);

    /// <summary>
    /// 移出就收起，但**拖动进度/音量时不能收**：按住鼠标往两边拖，指针很容易瞬间离开音乐台，
    /// 一离开就塌回去会让滑块看起来「一拖就没」。
    /// </summary>
    private void MusicDock_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        // 拖动时指针跟着走，松手落到浮层外面也会先收到一次 Exited；正在拖就一律不收起。
        if (e.Pointer.IsInContact) return;
        // 点击展开的是「钉住」状态：鼠标移开不收起，再点一下音乐台才关，避免拖完滑块一松手就塌掉。
        if (_musicDetailPinned) return;
        SetMusicDetailOpen(false);
    }

    /// <summary>
    /// 点一下音乐台也能展开/收起详情：悬停展开在触屏和部分鼠标/远程桌面场景下不一定触发，
    /// 给一个明确的点击入口，进度条与音量就不会「看不见也点不到」。
    /// 详情区内部的点击（滑块、播放按钮、音量）不算「点音乐台」——否则点一下滑块会把整个浮层关掉，
    /// 这就是「拖动条根本用不了」的直接原因。
    /// </summary>
    private void MusicDock_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (IsInsideDetail(e.OriginalSource)) return;
        if (_musicDetailOpen && _musicDetailPinned)
        {
            _musicDetailPinned = false;
            SetMusicDetailOpen(false);
            return;
        }
        _musicDetailPinned = true;
        SetMusicDetailOpen(true);
    }

    private bool IsInsideDetail(object? source)
    {
        var node = source as DependencyObject;
        while (node is not null)
        {
            if (ReferenceEquals(node, MusicDetail) || node is Button) return true;
            node = VisualTreeHelper.GetParent(node);
        }
        return false;
    }

    private void SetMusicDetailOpen(bool open)
    {
        if (_musicDetailOpen == open) return;
        _musicDetailOpen = open;
        if (open)
        {
            // 详情区必须可点击：之前这里一直是 IsHitTestVisible=False，进度条与音量都点不动。
            MusicDetail.IsHitTestVisible = true;
            MusicOrb.Visibility = Visibility.Collapsed;
            MusicPanel.Visibility = Visibility.Visible;
            EnsureMusicLyrics();
            RefreshMusicProgress();
        }
        else
        {
            MusicDetail.IsHitTestVisible = false;
            PersistMusicVolume();
        }

        AnimateMusicDockSize(open);
        AnimateMusicDetail(open);
        AnimateMusicDockScale(open ? 1.05 : 1, open ? 180 : 150);
    }

    /// <summary>
    /// 展开/收起是「一段」动画，不是「内容先消失、外框后塌」两段。
    /// 旧实现收起时只淡出内容，等淡出动画结束后才把 Visibility 设成 Collapsed，
    /// 于是进度条与音量先没了、玻璃框再跳一下，视觉上被切成两截。
    /// 现在高度和透明度走同一条时间线：框一边缩、内容一边淡出。
    /// </summary>
    private void AnimateMusicDetail(bool open)
    {
        _musicDetailStory?.Stop();
        _musicDetailStory = null;

        if (open)
        {
            MusicDetail.Visibility = Visibility.Visible;
            MusicDetail.Height = double.NaN;
            MusicDetail.UpdateLayout();
            var target = MusicDetail.ActualHeight;

            MusicDetail.Opacity = 0;
            MusicDetailShift.Y = 8;

            if (target < 1)
            {
                // 首次布局还没算出来高度：只淡入，不硬做高度动画（宁可少一段，也不要闪一下）。
                var fade = new Storyboard();
                AddMusicDetailAnimation(fade, MusicDetail, "Opacity", 0, 1, 140, 0, MusicEaseOut());
                fade.Begin();
                return;
            }

            MusicDetail.Height = 0;
            var story = new Storyboard();
            AddMusicDetailAnimation(story, MusicDetail, "Height", 0, target, 180, 0, MusicEaseOut());
            AddMusicDetailAnimation(story, MusicDetail, "Opacity", 0, 1, 140, 30, MusicEaseOut());
            AddMusicDetailAnimation(story, MusicDetailShift, "Y", 8, 0, 180, 0, MusicEaseOut());
            story.Completed += (_, _) =>
            {
                if (!_musicDetailOpen) return;
                story.Stop();
                MusicDetail.Height = double.NaN;
                MusicDetail.Opacity = 1;
                MusicDetailShift.Y = 0;
            };
            _musicDetailStory = story;
            story.Begin();
            return;
        }

        var current = MusicDetail.ActualHeight;
        if (current < 1)
        {
            MusicDetail.Visibility = Visibility.Collapsed;
            MusicDetail.Height = double.NaN;
            MusicDetail.Opacity = 0;
            MusicDetailShift.Y = 8;
            return;
        }

        // 固定住当前高度，变成可以过渡的确定值。
        MusicDetail.Height = current;
        var closing = new Storyboard();
        AddMusicDetailAnimation(closing, MusicDetail, "Height", current, 0, 160, 0, MusicEaseInOut());
        AddMusicDetailAnimation(closing, MusicDetail, "Opacity", 1, 0, 160, 0, MusicEaseInOut());
        AddMusicDetailAnimation(closing, MusicDetailShift, "Y", 0, 8, 160, 0, MusicEaseInOut());
        closing.Completed += (_, _) =>
        {
            if (_musicDetailOpen) return;
            closing.Stop();
            MusicDetail.Visibility = Visibility.Collapsed;
            MusicDetail.Height = double.NaN;
            MusicDetail.Opacity = 0;
            MusicDetailShift.Y = 8;
        };
        _musicDetailStory = closing;
        closing.Begin();
    }

    private void ResetMusicDetail()
    {
        _musicDetailOpen = false;
        _musicDetailPinned = false;
        _musicDetailStory?.Stop();
        _musicDetailStory = null;
        MusicDetail.Visibility = Visibility.Collapsed;
        MusicDetail.Height = double.NaN;
        MusicDetail.Opacity = 0;
        MusicDetailShift.Y = 8;
        // 回到收起态：只留右下角那颗唱片。
        MusicDock.Width = 58;
        MusicDock.Height = 58;
        MusicDock.CornerRadius = new CornerRadius(ThemeManager.PillButtons ? 29 : 16);
        MusicPanel.Visibility = Visibility.Collapsed;
        MusicOrb.Visibility = Visibility.Visible;
    }

    private void AnimateMusicDockScale(double to, int durationMs)
    {
        var story = new Storyboard();
        AddMusicDockScale(story, to, durationMs, to > 1 ? MusicEaseOut() : MusicEaseInOut());
        story.Begin();
    }

    private static EasingFunctionBase MusicEaseOut() => new CubicEase { EasingMode = EasingMode.EaseOut };

    private static EasingFunctionBase MusicEaseInOut() => new CubicEase { EasingMode = EasingMode.EaseInOut };

    private void AddMusicDockScale(Storyboard story, double to, int durationMs, EasingFunctionBase ease)
    {
        AddMusicDetailAnimation(story, MusicDockScale, "ScaleX", 1, to, durationMs, 0, ease);
        AddMusicDetailAnimation(story, MusicDockScale, "ScaleY", 1, to, durationMs, 0, ease);
    }

    private static void AddMusicDetailAnimation(Storyboard story, DependencyObject target, string property,
        double from, double to, int durationMs, int delayMs, EasingFunctionBase ease)
    {
        var animation = new DoubleAnimation
        {
            From = from,
            To = to,
            Duration = new Duration(TimeSpan.FromMilliseconds(durationMs)),
            BeginTime = TimeSpan.FromMilliseconds(delayMs),
            EasingFunction = ease,
            EnableDependentAnimation = true
        };
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, property);
        story.Children.Add(animation);
    }

    /// <summary>把当前播放进度、时间与曲目信息写进详情区；没有曲目时进度归零、时间显示 00:00 / 00:00。</summary>
    private void RefreshMusicProgress()
    {
        if (!_musicUiReady) return;
        if (MusicDock.Visibility != Visibility.Visible) return;

        var duration = _music.Duration;
        var position = _music.Position;
        if (duration <= TimeSpan.Zero)
        {
            duration = TimeSpan.Zero;
            position = TimeSpan.Zero;
        }
        else if (position > duration)
        {
            position = duration;
        }
        if (position < TimeSpan.Zero) position = TimeSpan.Zero;

        // 程序回写滑块时要屏蔽 ValueChanged，否则拖动/播放会被自己打断。
        _musicProgressSyncing = true;
        try
        {
            MusicProgress.Value = duration > TimeSpan.Zero ? position.TotalSeconds / duration.TotalSeconds : 0;
            _musicVolumeSyncing = true;
            try
            {
                var volume = Math.Clamp(_music.Volume, 0, 1);
                MusicVolume.Value = volume;
                MusicVolumeText.Text = (int)Math.Round(volume * 100) + "%";
            }
            finally { _musicVolumeSyncing = false; }
        }
        finally { _musicProgressSyncing = false; }
        MusicTimeText.Text = FormatMusicTime(position) + " / " + FormatMusicTime(duration);
        MusicMetaText.Text = BuildMusicMeta();
        PersistMusicStateThrottled();
    }

    /// <summary>拖动进度条：按当前曲目总时长换算成秒并跳转，播放状态保持不变。</summary>
    private void MusicProgress_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (!_musicUiReady || _musicProgressSyncing) return;
        var duration = _music.Duration;
        if (duration <= TimeSpan.Zero)
        {
            RefreshMusicProgress();
            return;
        }
        var target = TimeSpan.FromSeconds(Math.Clamp(e.NewValue, 0, 1) * duration.TotalSeconds);
        _music.Seek(target);
        MusicTimeText.Text = FormatMusicTime(target) + " / " + FormatMusicTime(duration);
        PersistMusicStateThrottled();
    }

    /// <summary>拖动音量：立刻作用于播放器；真正落盘等悬停收起时一次写完，避免拖动过程频繁写盘。</summary>
    private void MusicVolume_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (!_musicUiReady || _musicVolumeSyncing) return;
        // 取两位小数：MediaPlayer.Volume 内部按 float 存，不取整会把 0.35 写成 0.34999999…
        var volume = Math.Round(Math.Clamp(e.NewValue, 0, 1), 2);
        _music.Volume = volume;
        MusicVolumeText.Text = (int)Math.Round(volume * 100) + "%";
        _musicVolumeDirty = true;
    }

    private void PersistMusicVolume()
    {
        if (!_musicVolumeDirty) return;
        _musicVolumeDirty = false;
        try
        {
            var settings = LumenRuntime.Settings.Settings;
            settings.MusicVolume = Math.Round(Math.Clamp(_music.Volume, 0, 1), 2);
            LumenRuntime.Settings.Save(notify: false);
        }
        catch (Exception ex)
        {
            AppLog.Warn("music", "保存音量失败：" + ex.Message);
        }
    }

    private string BuildMusicMeta()
    {
        var count = _music.TrackCount;
        var index = _music.TrackIndex;
        var track = count == 0 || index < 0 ? "暂无曲目" : "第 " + (index + 1) + " / " + count + " 首";
        return track + " · " + BackgroundMusicService.ModeLabel(_music.Mode);
    }

    private static string FormatMusicTime(TimeSpan value)
    {
        if (value < TimeSpan.Zero) value = TimeSpan.Zero;
        var minutes = (int)value.TotalMinutes;
        return minutes.ToString("00") + ":" + value.Seconds.ToString("00");
    }

    private void UpdateTopBar()
    {
        // 顶栏改成两列后这里只管「搜索框最多多宽」：窄窗口或游戏运行时压窄搜索框，
        // 并把右侧不关键的 Ctrl K 提示让出来，保证状态条永远不和搜索框重叠。
        var gameActive = GameStatusChip.Visibility == Visibility.Visible;
        var compact = ActualWidth < 1180 || gameActive;
        SearchShell.MaxWidth = compact ? 286 : 372;
        SearchShortcut.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RefreshAccount()
    {
        var account = LumenRuntime.Accounts.SelectedPublic();
        if (account is null)
        {
            AccountName.Text = "未登录";
            AccountSubtitle.Text = "离线账户";
            AccountInitial.Text = "N";
            AccountAvatar.Source = null;
            AccountAvatar.Visibility = Visibility.Collapsed;
            return;
        }

        AccountName.Text = account.Name;
        AccountSubtitle.Text = account.Subtitle;
        AccountInitial.Text = string.IsNullOrWhiteSpace(account.Initial) ? "N" : account.Initial;
        AccountAvatar.Visibility = Visibility.Visible;
        try
        {
            if (!string.IsNullOrWhiteSpace(account.AvatarUrl))
                AccountAvatar.Source = new BitmapImage(new Uri(account.AvatarUrl));
            else
                AccountAvatar.Source = null;
        }
        catch { AccountAvatar.Source = null; }
    }

    private void AccountAvatar_ImageFailed(object sender, ExceptionRoutedEventArgs e)
    {
        AccountAvatar.Visibility = Visibility.Collapsed;
    }

    private void Nav_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.Tag is string tag)
        {
            Motion.TapPulse(button, 0.97f, 240);
            Navigate(tag);
        }
    }

    public void Navigate(string tag, bool force = false)
    {
        var previousActive = _active;
        var leavingMusic = _active == "music" && tag != "music";
        _active = tag;
        if (leavingMusic) CooldownMusicSidecar();

        // 插件页面全部复用 PluginPageHost，靠导航参数区分是哪一个插件。
        var isPlugin = tag.StartsWith("plugin:", StringComparison.Ordinal);
        // 连点导航：同一个目标在 800ms 内只执行一次（WebView2 与玻璃重扫来不及收尾时会被叠爆）。
        if (!force && !isPlugin && tag == _pendingNavTag && (DateTime.UtcNow - _pendingNavAt).TotalMilliseconds < 800) return;
        _pendingNavTag = tag;
        _pendingNavAt = DateTime.UtcNow;
        var type = isPlugin ? typeof(PluginPageHost) : tag switch
        {
            "versions" => typeof(VersionsPage),
            "discover" => typeof(DiscoverPage),
            "forum" => typeof(ForumPage),
            "library" => typeof(LibraryPage),
            "music" => typeof(MusicPage),
            "settings" => typeof(SettingsPage),
            _ => typeof(HomePage)
        };
        // 两个插件页面之间切换时页面类型相同，不能走上面的去重判断，必须强制导航。
        // 正在导航时以「目标类型」为准：Frame.CurrentSourcePageType 此时仍是上一页，
        // 拿它去重会把用户刚点的新目标误判成"已经在这一页"，于是停在没加载完的旧界面上。
        var shownType = _navigatingTo ?? ContentFrame.CurrentSourcePageType ?? _activeType;
        // 点的就是当前这一页（而且已经显示出来了）：直接返回。
        // 以前这里会继续走到底下的 Bump 动画，看起来像"点已选中项又把页面刷了一次"。
        if (!force && !isPlugin && tag == previousActive && shownType == type && !_navAnimating) return;
        if (force || isPlugin || shownType != type)
        {
            // 动画期间又点了一次：只记下最后一个目标，中间那些页面根本不构建。
            if (_navAnimating)
            {
                // 目标就是当前页（同类型）就不排队：否则动画结束会再导航一次，界面会闪两次。
                if (tag == _active && shownType == type)
                {
                    UpdateNav();
                    return;
                }
                _queuedTag = tag;
                UpdateNav(); // 侧栏高亮立刻跟手，页面等动画结束再换
                return;
            }
            _navAnimating = true;
            _navigatingTo = type;
            _activeType = type;
            ContentFrame.Opacity = 1; // 内容始终可见：淡入只做骨架淡出，避免动画失败时整页空白
            var navigateStart = PerfTrace.Begin();
            ContentFrame.Navigate(type, isPlugin ? tag : null, new Microsoft.UI.Xaml.Media.Animation.SuppressNavigationTransitionInfo());
            PerfTrace.End("导航-Frame.Navigate(" + tag + ")", navigateStart);
            // 按钮圆角必须在第一帧之前就写好：这一步以前放在"淡入结束后"的延后任务里，
            // 于是新页面会先按样式里的方角渲染一帧，再被改成圆角 —— 也就是用户看到的"先方后圆"。
            if (ContentFrame.Content is FrameworkElement freshPage) { ThemeManager.ApplyButtonShape(freshPage); ThemeManager.ApplyCardMaterial(freshPage); }
            BeginStageFade();
            // 兜底：600ms 后强制恢复（动画回调丢失时不至于整页空白）。
            var hardStop = DispatcherQueue.CreateTimer();
            hardStop.Interval = TimeSpan.FromMilliseconds(600);
            hardStop.IsRepeating = false;
            hardStop.Tick += (_, _) => RestoreStage();
            hardStop.Start();
            GlassPanes.Suspend();
            // 骨架层会先铺一次占位条、再被内容顶掉，观感上是"弹两下"，所以不再显示（保留方法备用）。
        }
        var updateStart = PerfTrace.Begin();
        UpdateNav();
        var activeButton = NavButtons.FirstOrDefault(button => (button.Tag as string) == _active);
        if (activeButton is not null) Motion.Bump(activeButton, 1.045f);
        PerfTrace.End("导航-UpdateNav", updateStart);
    }

    /// <summary>Versions → Discover, landing directly on the Mojang vanilla catalogue.</summary>
    public void OpenVanillaInstall()
    {
        Navigate("discover", true);
        if (ContentFrame.Content is Pages.DiscoverPage page)
            page.ShowVanilla();
    }

    /// <summary>Animated .minecraft switch: veil, spinning arc, rescan, then a fresh page tree.</summary>
    public async Task SwitchGameRootAsync(string path)
    {
        if (_rootSwitching || string.IsNullOrWhiteSpace(path)) return;
        _rootSwitching = true;
        try
        {
            ShowRootSwitch(path);
            await Task.Delay(180);
            var count = await LumenRuntime.SwitchGameRootAsync(path, stage =>
            {
                if (DispatcherQueue.HasThreadAccess) RootSwitchStatus.Text = stage;
                else DispatcherQueue.TryEnqueue(() => RootSwitchStatus.Text = stage);
            });
            RootSwitchStatus.Text = count == 0
                ? "目录已切换 · 这个目录还没有已安装版本"
                : "目录已切换 · 已载入 " + count + " 个实例";
            await Task.Delay(260);
            Navigate("home", true);
            await Task.Delay(300);
            await HideRootSwitchAsync();
        }
        catch (Exception ex)
        {
            AppLog.Warn("app", "切换游戏目录失败：" + ex.Message);
            RootSwitchStatus.Text = "切换失败：" + ex.Message;
            await Task.Delay(1400);
            await HideRootSwitchAsync();
        }
        finally
        {
            _rootSwitching = false;
        }
    }

    private void ShowRootSwitch(string path)
    {
        RootSwitchPath.Text = path;
        RootSwitchStatus.Text = "正在写入游戏目录…";
        RootSwitchLayer.Background = Solid(ThemeManager.IsLight
            ? Color.FromArgb(0xCC, 0xEE, 0xF3, 0xF9)
            : Color.FromArgb(0xD9, 0x04, 0x08, 0x0E));
        RootSwitchLayer.Visibility = Visibility.Visible;
        RootSwitchLayer.Opacity = 0;
        RootSwitchCard.Opacity = 1;

        var fade = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
        var reveal = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
        {
            From = 0,
            To = 1,
            Duration = new Duration(TimeSpan.FromMilliseconds(260)),
            EasingFunction = new Microsoft.UI.Xaml.Media.Animation.CubicEase
            {
                EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseOut
            }
        };
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(reveal, RootSwitchLayer);
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(reveal, "Opacity");
        fade.Children.Add(reveal);
        fade.Begin();
        Motion.Enter(RootSwitchCard, 40, 0.96f, 16);

        _rootSwitchSpin?.Stop();
        var spin = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
        var rotate = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
        {
            From = 0,
            To = 360,
            Duration = new Duration(TimeSpan.FromMilliseconds(900)),
            RepeatBehavior = Microsoft.UI.Xaml.Media.Animation.RepeatBehavior.Forever
        };
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(rotate, RootSwitchRotate);
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(rotate, "Angle");
        spin.Children.Add(rotate);
        _rootSwitchSpin = spin;
        spin.Begin();
    }

    private async Task HideRootSwitchAsync()
    {
        if (RootSwitchLayer.Visibility != Visibility.Visible) return;
        var fade = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
        var hide = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
        {
            From = RootSwitchLayer.Opacity,
            To = 0,
            Duration = new Duration(TimeSpan.FromMilliseconds(240)),
            EasingFunction = new Microsoft.UI.Xaml.Media.Animation.CubicEase
            {
                EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseIn
            }
        };
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(hide, RootSwitchLayer);
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(hide, "Opacity");
        fade.Children.Add(hide);
        fade.Begin();
        await Task.Delay(250);
        RootSwitchLayer.Visibility = Visibility.Collapsed;
        _rootSwitchSpin?.Stop();
        _rootSwitchSpin = null;
    }

    private Microsoft.UI.Xaml.Media.Animation.Storyboard? _navFade;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _navGuard;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _sidecarCooldown;

    private void BeginStageFade()
    {
        _navFade?.Stop();
        var fade = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
        _navFade = fade;
        AddFade(fade, ContentFrame, 320);
        // 除了淡入，再让内容轻轻上浮 12px：纯 opacity 的切换在 165Hz 以上会显得「硬切」，
        // 加一点位移后眼睛更容易把它读成一次「翻页」。走合成器通道，不进 UI 线程。
        Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.SetIsTranslationEnabled(ContentFrame, true);
        var visual = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(ContentFrame);
        var move = visual.Compositor.CreateVector3KeyFrameAnimation();
        move.InsertKeyFrame(0f, new System.Numerics.Vector3(0f, 12f, 0f));
        move.InsertKeyFrame(1f, System.Numerics.Vector3.Zero,
            visual.Compositor.CreateCubicBezierEasingFunction(
                new System.Numerics.Vector2(0.22f, 1f), new System.Numerics.Vector2(0.36f, 1f)));
        move.Duration = TimeSpan.FromMilliseconds(320);
        visual.StartAnimation("Translation", move);
        fade.Completed += (_, _) => RestoreStage();
        fade.Begin();
        _navGuard?.Stop();
        _navGuard ??= DispatcherQueue.CreateTimer();
        _navGuard.Interval = TimeSpan.FromMilliseconds(350);
        _navGuard.IsRepeating = false;
        _navGuard.Tick += (_, _) => RestoreStage();
        _navGuard.Start();
    }

    private void RestoreStage()
    {
        _navGuard?.Stop();
        if (_navFade is not null)
        {
            _navFade.Stop();
            _navFade = null;
        }
        Backdrop.Opacity = 1;
        ContentFrame.Opacity = 1;
        GlassPanes.Resume();
        HideNavSkeleton();
        _navAnimating = false;
        _navigatingTo = null;
        var queued = _queuedTag;
        _queuedTag = null;
        // 只认「最后一次点击」：动画期间连点 A→B→C，这里只会切到 C，A、B 根本不构建。
        if (queued is not null && !string.Equals(queued, TagOfType(ContentFrame.CurrentSourcePageType), StringComparison.Ordinal))
            Navigate(queued, true);
        else TrimMemoryAfterNavigate();
    }

    private static string? TagOfType(Type? type) => type?.Name switch
    {
        nameof(VersionsPage) => "versions",
        nameof(DiscoverPage) => "discover",
        nameof(ForumPage) => "forum",
        nameof(LibraryPage) => "library",
        nameof(MusicPage) => "music",
        nameof(SettingsPage) => "settings",
        nameof(HomePage) => "home",
        _ => null
    };

    /// <summary>
    /// 省内存模式：切页稳定后回收一次。旧页面的视觉树与解码过的位图此时已经没人引用，
    /// 不回收的话 GC 要等到下次分配压力才会真正释放，任务管理器的峰值就一直停在旧页的高度。
    /// 用后台 GC（blocking:false）避免在 UI 线程上停顿；非省内存模式直接返回，不参与稳态性能。
    /// </summary>
    /// <summary>
    /// 省内存模式：离开音乐页 90 秒后把 QQ sidecar 收掉（常驻空载约 76 MB）。
    /// 期间又回到音乐页就取消；真正需要时会由 QqMusicBridge 重新拉起（token 在文件里，不用重扫）。
    /// </summary>
    private void CooldownMusicSidecar()
    {
        if (!NovaLink.Lumen.LumenRuntime.Settings.Settings.MemorySaver) return;
        _sidecarCooldown ??= DispatcherQueue.CreateTimer();
        _sidecarCooldown.Stop();
        _sidecarCooldown.Interval = TimeSpan.FromSeconds(90);
        _sidecarCooldown.IsRepeating = false;
        _sidecarCooldown.Tick += (_, _) =>
        {
            if (_active == "music") return;
            NovaLink.Lumen.Services.AppLog.Info("music", "省内存模式：离开音乐页已 90 秒，回收 QQ sidecar");
            _ = Task.Run(() => NovaLink.Lumen.Services.NodeSidecar.ShutdownAll());
        };
        _sidecarCooldown.Start();
    }

    private void TrimMemoryAfterNavigate()
    {        if (!NovaLink.Lumen.LumenRuntime.Settings.Settings.MemorySaver) return;
        try
        {
            System.Runtime.GCSettings.LargeObjectHeapCompactionMode =
                System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Optimized, blocking: false, compacting: false);
        }
        catch (Exception ex)
        {
            NovaLink.Lumen.Services.AppLog.Warn("ui", "切页后回收失败：" + ex.Message);
        }
    }

    private static void AddFade(Microsoft.UI.Xaml.Media.Animation.Storyboard storyboard, Microsoft.UI.Xaml.UIElement target, int milliseconds)
    {
        var animation = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
        {
            From = 0.15,
            To = 1,
            Duration = new Microsoft.UI.Xaml.Duration(TimeSpan.FromMilliseconds(milliseconds)),
            EasingFunction = new Microsoft.UI.Xaml.Media.Animation.CubicEase
            {
                EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseOut
            }
        };
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(animation, target);
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(animation, "Opacity");
        storyboard.Children.Add(animation);
    }

    private void UpdateNav()
    {
        Button? current = null;
        foreach (var button in NavButtons)
        {
            var on = (button.Tag as string) == _active;
            // 选中底色由 NavRailGrid 里的胶囊负责，按钮自己保持透明（否则会盖住胶囊）。
            button.Background = TransparentBrush;
            button.BorderBrush = null;
            button.BorderThickness = new Thickness(0);
            var foreground = (Brush)Application.Current.Resources[on ? "BrushMint" : "BrushTextSecondary"];
            button.Foreground = foreground;
            ApplyNavIconBrush(button, foreground);
            if (on) current = button;
        }

        LiquidSlide.Select(NavRailGrid, current);
    }

    private static readonly SolidColorBrush TransparentBrush = new(Microsoft.UI.Colors.Transparent);

    private async void Account_Click(object sender, RoutedEventArgs e)
    {
        var flyout = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight };
        var accounts = LumenRuntime.Accounts.PublicAccounts();
        if (accounts.Count == 0)
        {
            flyout.Items.Add(new MenuFlyoutItem { Text = "尚未添加账户", IsEnabled = false });
        }
        foreach (var account in accounts)
        {
            var item = new MenuFlyoutItem { Text = account.IsSelected ? account.Name + "   \u2713" : account.Name, Tag = account.Subtitle };
            item.Icon = IconFor(account);
            item.Click += (_, _) => { LumenRuntime.Accounts.Select(account.Id); RefreshAccount(); };
            flyout.Items.Add(item);
        }
        flyout.Items.Add(new MenuFlyoutSeparator());
        var offline = new MenuFlyoutItem { Text = "创建离线账户", Icon = new FontIcon { Glyph = "\uE77B" } };
        offline.Click += async (_, _) => await CreateOfflineAsync();
        flyout.Items.Add(offline);
        var ms = new MenuFlyoutItem { Text = "Microsoft 登录（未绑定）", Icon = new FontIcon { Glyph = "\uE77B" } };
        ms.Click += async (_, _) =>
        {
            try
            {
                var code = await Views.Dialogs.MicrosoftLoginWindow.ShowAsync();
                if (string.IsNullOrWhiteSpace(code)) return;
                var busy = Views.Dialogs.GlassModal.Show("正在完成 Microsoft 登录", "正在换取 Minecraft 档案，请稍候。", 420);
                busy.HideButtons();
                busy.SetCloseAllowed(false);
                try
                {
                    var result = await LumenRuntime.Microsoft.CompleteLoginAsync(code);
                    busy.Close();
                    RefreshAccount();
                    await Views.Dialogs.MessageDialog.ShowAsync(XamlRoot, "Microsoft 已登录",
                        result.Name + " 已添加，皮肤与名称将用于启动。");
                }
                catch
                {
                    busy.Close();
                    throw;
                }
            }
            catch (Exception ex)
            {
                await Views.Dialogs.MessageDialog.ShowAsync(XamlRoot, "Microsoft 登录失败", ex.Message);
            }
        };
        flyout.Items.Add(ms);
        var ls = new MenuFlyoutItem { Text = "LittleSkin 登录", Icon = new FontIcon { Glyph = "" } };
        ls.Click += async (_, _) =>
        {
            var account = await Views.Dialogs.LittleSkinLoginDialog.ShowAsync(XamlRoot);
            if (account is not null) RefreshAccount();
        };
        flyout.Items.Add(ls);
        flyout.Items.Add(new MenuFlyoutSeparator());
        var manage = new MenuFlyoutItem { Text = "管理账户", Icon = new FontIcon { Glyph = "\uE713" } };
        manage.Click += (_, _) => Navigate("settings");
        flyout.Items.Add(manage);
        flyout.ShowAt(AccountButton);
        await Task.CompletedTask;
    }

    private static IconElement IconFor(AccountPublic account)
    {
        if (!string.IsNullOrWhiteSpace(account.AvatarUrl))
        {
            try
            {
                return new IconSourceElement { IconSource = new ImageIconSource { ImageSource = new BitmapImage(new Uri(account.AvatarUrl)) } };
            }
            catch { }
        }
        return new FontIcon { Glyph = "\uE77B" };
    }

    private async Task CreateOfflineAsync()
    {
        var name = await Views.Dialogs.OfflineAccountDialog.ShowAsync(XamlRoot);
        if (string.IsNullOrWhiteSpace(name)) return;
        try
        {
            await LumenRuntime.Accounts.CreateOfflineAsync(name);
            RefreshAccount();
        }
        catch (Exception ex)
        {
            await ShowAsync("创建失败", ex.Message);
        }
    }

    private async Task ComingSoonAsync(string title)
        => await ShowAsync(title, "该模块尚未接入当前版本。");

    private Task ShowAsync(string title, string message)
        => Views.Dialogs.MessageDialog.ShowAsync(XamlRoot, title, message);

    private async void SearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        e.Handled = true;
        var query = SearchBox.Text.Trim();
        if (query.Length == 0) { Navigate("versions"); return; }
        IReadOnlyList<InstanceSummary> all;
        try { all = await LumenRuntime.Instances.ScanAsync(); }
        catch (Exception ex) { await ShowAsync("搜索失败", ex.Message); return; }
        var matches = all.Where(x => x.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || x.Kernel.Contains(query, StringComparison.OrdinalIgnoreCase)
                || x.Loader.Contains(query, StringComparison.OrdinalIgnoreCase)
                || x.Id.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Take(8).ToList();
        if (matches.Count == 0)
        {
            await ShowAsync("没有匹配结果", "没有找到与 “" + query + "” 相关的本地实例。");
            return;
        }
        if (matches.Count == 1)
        {
            OpenInstance(matches[0].Id);
            return;
        }
        var modal = GlassModal.Show("搜索结果", "找到 " + matches.Count + " 个实例，选择一个打开。", 440);
        modal.HideButtons();
        foreach (var item in matches)
        {
            var button = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(14, 10, 14, 10),
                CornerRadius = new CornerRadius(12),
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(12, 255, 255, 255)),
                BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(22, 255, 255, 255)),
                BorderThickness = new Thickness(1)
            };
            var text = new StackPanel { Spacing = 2 };
            text.Children.Add(new TextBlock { Text = item.Name, FontSize = 13.5, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            text.Children.Add(new TextBlock { Text = item.Loader + " · 内核 " + item.Kernel, FontSize = 11, Opacity = 0.66 });
            button.Content = text;
            button.Click += (_, _) => { modal.Close(); OpenInstance(item.Id); };
            modal.Body.Children.Add(button);
        }
    }

    private void OpenInstance(string id)
    {
        Navigate("versions");
        _ = DispatcherQueue.TryEnqueue(async () =>
        {
            await Task.Delay(220);
            if (ContentFrame.Content is VersionsPage page) page.FocusInstance(id);
        });
    }

    private void Activity_Click(object sender, RoutedEventArgs e) => ProgressCenter.OpenOverlay();

    private async void Bell_Click(object sender, RoutedEventArgs e)
    {
        if (_pluginNotices.Count == 0)
        {
            await ShowAsync("通知", "暂时没有新的通知。");
            return;
        }

        var recent = _pluginNotices.AsEnumerable().Reverse().Take(12).ToList();
        var lines = recent.Select(note =>
            "· " + note.Title + (string.IsNullOrWhiteSpace(note.Message) ? "" : "：" + note.Message));
        await ShowAsync("通知", string.Join(Environment.NewLine + Environment.NewLine, lines));
    }

    /// <summary>插件/宿主通知：写日志并浮出气泡；非 UI 线程自动切回 UI 线程。</summary>
    private void OnPluginNotice(string title, string message, string level)
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => OnPluginNotice(title, message, level));
            return;
        }

        try
        {
            _pluginNotices.Add((title ?? "", message ?? "", level ?? "info"));
            if (_pluginNotices.Count > 30) _pluginNotices.RemoveRange(0, _pluginNotices.Count - 30);
            _ = ShowPluginToastAsync(title ?? "", message ?? "", level ?? "info");
        }
        catch (Exception ex)
        {
            AppLog.Warn("plugin-ui", "登记插件通知失败：" + ex.Message);
        }
    }

    private async Task ShowPluginToastAsync(string title, string message, string level)
    {
        var token = ++_toastToken;
        try
        {
            PluginToastTitle.Text = string.IsNullOrWhiteSpace(title) ? "插件通知" : title;
            PluginToastBody.Text = message;
            PluginToastIcon.Glyph = level.ToLowerInvariant() switch
            {
                "warn" or "warning" => "",
                "error" => "",
                _ => ""
            };
            PluginToastIcon.Foreground = (Brush)Application.Current.Resources[
                level.Equals("error", StringComparison.OrdinalIgnoreCase) ? "BrushDanger" : "BrushMint"];

            PluginToast.Visibility = Visibility.Visible;
            PluginToast.Opacity = 0;
            for (var step = 1; step <= 5; step++)
            {
                if (token != _toastToken) return;
                PluginToast.Opacity = step / 5.0;
                await Task.Delay(22);
            }

            await Task.Delay(3800);
            if (token != _toastToken) return;

            for (var step = 5; step >= 0; step--)
            {
                if (token != _toastToken) return;
                PluginToast.Opacity = step / 5.0;
                await Task.Delay(22);
            }

            if (token == _toastToken) PluginToast.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            AppLog.Warn("plugin-ui", "显示插件通知失败：" + ex.Message);
        }
    }

    private void GameStatusChip_Tapped(object sender, TappedRoutedEventArgs e) => ProgressCenter.OpenOverlay();

    private void ProgressDock_Tapped(object sender, TappedRoutedEventArgs e) => ProgressCenter.OpenOverlay();

    private void GameStop_Click(object sender, RoutedEventArgs e)
    {
        if (LumenRuntime.Launch.State.Phase is not (GamePhase.Preparing or GamePhase.Starting or GamePhase.Running)) return;
        LumenRuntime.Launch.Kill();
    }

    private void ApplyGameState(GameState state)
    {
        var wasActive = _lastGamePhase is GamePhase.Preparing or GamePhase.Starting or GamePhase.Running;
        _lastGamePhase = state.Phase;
        var active = state.Phase is GamePhase.Preparing or GamePhase.Starting or GamePhase.Running;
        GameStatusChip.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        GameStopButton.Visibility = state.Phase == GamePhase.Running
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (active)
        {
            GameStatusText.Text = state.Phase switch
            {
                GamePhase.Preparing => "正在启动",
                GamePhase.Starting => "正在启动",
                _ => "实例运行中"
            };
            GameInstanceText.Text = state.InstanceName;
        }

        UpdateTopBar();
        if (ContentFrame.Content is HomePage home) home.UpdatePlayState(state);
        if (ContentFrame.Content is VersionsPage versions) versions.UpdatePlayState(state);

        // 游戏刚退出：重新扫一次实例，让「上次启动 / 上次游玩」和"按最近启动排序"立刻生效。
        if (wasActive && state.Phase is GamePhase.Exited or GamePhase.Crashed)
        {
            if (ContentFrame.Content is VersionsPage page) page.Reload();
            else if (ContentFrame.Content is HomePage hero) hero.Reload();
        }
    }

    private void RefreshProgressDock()
    {
        var tasks = ProgressCenter.Snapshot();
        var active = tasks.Where(t => t.Status is ProgressStatus.Active or ProgressStatus.Stopping).ToList();
        var aggregate = ProgressCenter.Aggregate();
        var last = tasks.FirstOrDefault();

        if (aggregate.Count == 0)
        {
            // 刚结束的任务在小窗里多留 1.5 秒，让用户看到「完成」而不是瞬间消失。
            if (last is null || last.FinishedAt is null ||
                (DateTimeOffset.Now - last.FinishedAt.Value).TotalSeconds > 1.5)
            {
                ProgressDock.Visibility = Visibility.Collapsed;
                return;
            }
            if (_dockTimer is null)
            {
                _dockTimer = DispatcherQueue.CreateTimer();
                _dockTimer.Interval = TimeSpan.FromSeconds(1.5);
                _dockTimer.IsRepeating = false;
                _dockTimer.Tick += (_, _) => { _dockTimer = null; RefreshProgressDock(); };
                _dockTimer.Start();
            }
            ProgressDock.Visibility = Visibility.Visible;
            ProgressDockTitle.Text = last.Title;
            ProgressDockIcon.Glyph = last.Kind == "launch" ? "\uE768" : "\uE896";
            ProgressDockPercent.Text = last.Indeterminate ? "···" : last.PercentValue + "%";
            ProgressDockBar.IsIndeterminate = last.Indeterminate;
            ProgressDockBar.Value = last.Indeterminate ? 0 : last.PercentValue;
            ProgressDockStatus.Text = last.StatusText;
            ProgressDockMessage.Text = last.Message;
            ProgressDockMore.Visibility = Visibility.Collapsed;
            return;
        }

        // 进行中的任务一律合成一条总进度，不再只显示排在最前面的那个任务。
        ProgressDock.Visibility = Visibility.Visible;
        // 只有一个启动任务且已经 100%：游戏已经进入，标题直接写「实例运行中」，别再说"总进度/进行中"。
        var single = aggregate.Count == 1 ? active.FirstOrDefault() : null;
        var running = single is { Kind: "launch" } && single.PercentValue >= 100;
        ProgressDockTitle.Text = running
            ? "实例运行中"
            : aggregate.Count > 1 ? "总进度 · " + aggregate.Count + " 个任务" : "总进度";
        ProgressDockIcon.Glyph = active.Any(t => t.Kind == "launch") ? "\uE768" : "\uE896";
        ProgressDockPercent.Text = aggregate.Indeterminate ? "···" : Math.Round(aggregate.Percent) + "%";
        ProgressDockBar.IsIndeterminate = aggregate.Indeterminate;
        ProgressDockBar.Value = aggregate.Indeterminate ? 0 : aggregate.Percent;
        var status = running
            ? "游戏已进入 · 可随时停止"
            : aggregate.Indeterminate ? "处理中" : aggregate.Total > 0 ? "下载中" : "进行中";
        if (aggregate.Speed > 0) status += " · " + ProgressTask.FormatBytes((long)aggregate.Speed) + "/s";
        if (aggregate.Total > 0)
            status += " · " + ProgressTask.FormatBytes(aggregate.Bytes) + " / " + ProgressTask.FormatBytes(aggregate.Total);
        ProgressDockStatus.Text = status;
        ProgressDockMessage.Text = active.FirstOrDefault()?.Message ?? "";
        var more = Math.Max(0, aggregate.Count - 1);
        ProgressDockMore.Visibility = more > 0 ? Visibility.Visible : Visibility.Collapsed;
        ProgressDockMoreText.Text = "+" + more;


    }

        // 调试（魔鬼测试用）：把界面上每一次点击都写进日志，方便还原操作序列。
        private void OnUiProbePointerReleased(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            try
            {
                if (!NovaLink.Lumen.Startup.StartupOptions.Current.PerfHud) return;
                var source = e.OriginalSource as DependencyObject;
                var fe = source as FrameworkElement;
                var type = source?.GetType().Name ?? "?";
                var name = fe?.Name ?? "";
                string? text = null;
                if (fe is ContentControl cc) text = cc.Content?.ToString();
                else if (fe is TextBlock tb) text = tb.Text;
                if (string.IsNullOrWhiteSpace(text) && fe is Panel pl && pl.Children.Count > 0 && pl.Children[0] is TextBlock pt) text = pt.Text;
                if (text is not null && text.Length > 24) text = text.Substring(0, 24) + "…";
                var page = ContentFrame?.Content?.GetType().Name ?? "-";
                AppLog.Info("ui", "点击 " + type + (name.Length > 0 ? " #" + name : "") + (string.IsNullOrWhiteSpace(text) ? "" : " 「" + text!.Trim() + "」") + " @ " + page);
            }
            catch { }
        }

    /// <summary>导航一开始就铺骨架：先给"有内容"的观感，真正的页面在后面构建。</summary>
    private void ShowNavSkeleton()
    {
        NavSkeleton.Visibility = Visibility.Visible;
        NavSkeleton.Opacity = 1;
    }

    private void HideNavSkeleton()
    {
        NavSkeleton.Visibility = Visibility.Collapsed;
        NavSkeleton.Opacity = 0;
    }
    private bool _navAnimating;
    private string? _queuedTag;

    /// <summary>先淡出旧页（140ms），换页，再淡入新页（320ms）。动画中途再点，只排队最后一个目标。</summary>
    private async void RunFadeOutThenNavigate(string tag, Type type, bool isPlugin)
    {
        try
        {
            await FadeAsync(ContentFrame, ContentFrame.Opacity, 0.0, 140);
            var navigateStart = PerfTrace.Begin();
            ContentFrame.Navigate(type, isPlugin ? tag : null, new Microsoft.UI.Xaml.Media.Animation.SuppressNavigationTransitionInfo());
            PerfTrace.End("导航-Frame.Navigate(" + tag + ")", navigateStart);
            ContentFrame.Opacity = 0.0;
            BeginStageFade();
        }
        catch (Exception ex)
        {
            NovaLink.Lumen.Services.AppLog.Warn("ui", "切页失败：" + ex.Message);
            RestoreStage();
        }
    }

    private Task FadeAsync(UIElement element, double from, double to, int milliseconds)
    {
        var done = new TaskCompletionSource<object?>();
        var fade = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
        var animation = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
        {
            From = from,
            To = to,
            Duration = new Duration(TimeSpan.FromMilliseconds(milliseconds)),
            EnableDependentAnimation = true
        };
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(animation, element);
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(animation, "Opacity");
        fade.Children.Add(animation);
        fade.Completed += (_, _) => done.TrySetResult(null);
        fade.Begin();
        return done.Task;
    }}
