using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using NovaLink.Lumen.Controls;
using NovaLink.Lumen.Services;
using NovaLink.Lumen.Views.Dialogs;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Windows.System;

namespace NovaLink.Lumen.Views.Pages;

/// <summary>
/// 论坛页：只保留苦力怕论坛与 MineBBS。
/// 网页只在一个 2x2 的隐藏 WebView2 里负责抓取（真实浏览器 UA、站点 Cookie 与登录态），
/// 主题列表、正文、作者与回复全部由 XAML 重新绘制，因此看起来是启动器的一部分，而不是嵌进去的网页。
/// </summary>
public sealed partial class ForumPage : Page
{
    private sealed record ForumSite(
        string Name,
        string Host,
        string Description,
        string Url,
        string FeedUrl,
        string LoginUrl,
        string ComposeUrl,
        string FeedScript,
        string ThreadScript);

    private sealed record ForumPost(
        string? Title,
        string? Url,
        string? Author,
        string? Category,
        string? Time,
        string? Summary,
        string? Avatar,
        string? Image,
        string? Stats);

    private sealed record ForumFeed(bool LoggedIn, string? User, List<ForumPost>? Items);

    private sealed record ForumReply(string? Author, string? Avatar, string? Time, string? Body);

    private sealed record ForumThread(
        string? Title,
        string? Author,
        string? Avatar,
        string? Time,
        string? Category,
        string? Body,
        List<string>? Images,
        List<ForumReply>? Replies,
        bool LoggedIn);

    private static readonly ForumSite Klp = new(
        "苦力怕论坛",
        "klpbbs.com",
        "中文我的世界社区 · 整合包 / 地图 / 问答",
        "https://klpbbs.com/",
        "https://klpbbs.com/forum.php?mod=guide&view=newthread",
        "https://klpbbs.com/member.php?mod=logging&action=login",
        "https://klpbbs.com/forum.php?mod=post&action=newthread&fid=41",
        KlpFeedScript,
        KlpThreadScript);

    private static readonly ForumSite MineBbs = new(
        "MineBBS",
        "minebbs.com",
        "我的世界中文论坛 · 服务端 / 插件 / 资源",
        "https://www.minebbs.com/",
        "https://www.minebbs.com/forums/",
        "https://www.minebbs.com/login/",
        "https://www.minebbs.com/forums/",
        MineBbsFeedScript,
        MineBbsThreadScript);

    private static readonly ForumSite[] Sites = { Klp, MineBbs };
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly List<Button> _chips = new();
    private ForumSite _site = Klp;
    private WebView2? _fetcher;
    private CoreWebView2? _core;
    private readonly SemaphoreSlim _fetchLock = new(1, 1);
    private int _loadGeneration;
    private bool _loadedOnce;
    private Border? _selectedCard;
    private ForumPost? _selectedPost;

    // 回复分页：第一屏只放若干条，点「显示更多回复」再抓下一页（Discuz 一篇一页大约 10 条）。
    private const int RepliesPerBatch = 10;
    private readonly List<ForumReply> _pendingReplies = new();
    private StackPanel? _replyPanel;
    private Button? _replyMore;
    private TextBlock? _replyHeader;
    private string? _threadUrl;
    private int _threadPage = 1;
    private int _replyCount;

    public ForumPage()
    {
        InitializeComponent();

            // 页面缓存：来回切页直接复用实例，省掉重建的 40–70 ms。
            NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Disabled; // Frame 自带缓存会复现空页，先禁用
        BuildForumChips();
        Loaded += ForumPage_Loaded;
        Unloaded += ForumPage_Unloaded;
    }

    private async void ForumPage_Loaded(object sender, RoutedEventArgs e)
    {
        if (_loadedOnce) return;
        _loadedOnce = true;
        await LoadFeedAsync();
        // 主题列表是在页面可见之前就渲染好的（数据先回来），如果只靠 RenderFeed 里那次
        // 入场，动画会在用户看不见的时候播完。这里在页面真正上屏后再统一播一次。
        if (FeedList.Children.Count > 0) Motion.StaggerIn(FeedList);
    }

    private void ForumPage_Unloaded(object sender, RoutedEventArgs e)
    {
        // 离开页面立刻释放隐藏浏览器，避免 WebView2 子进程和 GPU 缓存留在后台。
        _loadGeneration++;
        _core = null;
        var web = _fetcher;
        _fetcher = null;
        if (web is null) return;
        try { web.Close(); } catch { }
        FetcherHost.Children.Remove(web);
    }

    private void BuildForumChips()
    {
        for (var index = 0; index < Sites.Length; index++)
        {
            var site = Sites[index];
            var chip = new Button
            {
                Content = site.Name,
                Style = (Style)Application.Current.Resources["GlassChoice"],
                Tag = site,
                Height = 40,
                Padding = new Thickness(18, 0, 18, 0),
                FontSize = 12.5
            };
            AutomationProperties.SetAutomationId(chip, "ForumSite" + index);
            AutomationProperties.SetName(chip, "切换到 " + site.Name);
            ToolTipService.SetToolTip(chip, site.Description + "\n" + site.Host);
            chip.Click += (_, _) => SelectSite(site);
            _chips.Add(chip);
            ForumRow.Children.Add(chip);
        }
        UpdateForumChips();
    }

    private void UpdateForumChips()
    {
        foreach (var chip in _chips)
        {
            var active = chip.Tag is ForumSite site && ReferenceEquals(site, _site);
            chip.Background = active
                ? ThemeManager.Brush("BrushNavSelected", ThemeManager.Accent)
                : ThemeManager.Brush("BrushGlass", ThemeManager.ControlFill);
            chip.BorderBrush = active
                ? ThemeManager.Brush("BrushNavSelectedBorder", ThemeManager.Accent)
                : ThemeManager.Brush("BrushGlassRim", ThemeManager.ControlBorder);
            chip.Foreground = active ? ThemeManager.BrushAccent : ThemeManager.BrushTextSecondary;
        }
    }

    private void SelectSite(ForumSite site)
    {
        if (ReferenceEquals(site, _site)) return;
        _site = site;
        _selectedPost = null;
        _selectedCard = null;
        UpdateForumChips();
        ShowDetailEmpty();
        _ = LoadFeedAsync();
    }

    private async Task LoadFeedAsync()
    {
        var generation = ++_loadGeneration;
        ShowFeedBusy("正在读取 " + _site.Name + "…");
        FeedEmpty.Visibility = Visibility.Collapsed;
        StatusText.Text = "正在读取 " + _site.Name + "…";

        try
        {
            var feed = await FetchAsync<ForumFeed>(_site.FeedUrl, _site.FeedScript, generation);
            if (generation != _loadGeneration) return;
            if (feed is null)
            {
                ShowFeedEmpty("没有读取到主题。站点可能要求先登录，或暂时限制了访问。");
                return;
            }

            RenderFeed(feed);
            UpdateLoginState(feed.LoggedIn, feed.User);
            StatusText.Text = _site.Name + " · 已更新 " + DateTime.Now.ToString("HH:mm");
        }
        catch (Exception ex)
        {
            if (generation != _loadGeneration) return;
            AppLog.Error("forum", "读取论坛列表失败", ex);
            ShowFeedEmpty("读取失败：" + ex.Message);
        }
    }

    private async Task<T?> FetchAsync<T>(string url, string script, int generation) where T : class
    {
        await _fetchLock.WaitAsync();
        try
        {
            if (generation != _loadGeneration) return null;
            await EnsureFetcherAsync();
            var core = _core;
            if (core is null) return null;

            var navigation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs args)
                => navigation.TrySetResult(args.IsSuccess);

            core.NavigationCompleted += OnCompleted;
            try
            {
                core.Navigate(url);
                await navigation.Task.WaitAsync(TimeSpan.FromSeconds(30));
            }
            finally
            {
                core.NavigationCompleted -= OnCompleted;
            }

            // 站点列表是服务端渲染，但头像 / 图片 / 懒加载文字会晚一拍；留一点时间再取 DOM。
            await Task.Delay(550);
            if (generation != _loadGeneration) return null;

            var raw = await core.ExecuteScriptAsync(script);
            if (string.IsNullOrWhiteSpace(raw) || raw == "null") return null;
            var json = JsonSerializer.Deserialize<string>(raw);
            if (string.IsNullOrWhiteSpace(json) || json == "null") return null;
            return JsonSerializer.Deserialize<T>(json, JsonOptions);
        }
        finally
        {
            _fetchLock.Release();
        }
    }

    /// <summary>
    /// WebView2 的缓存/登录态目录。默认仍在 %LOCALAPPDATA%，但用 --data-root（便携/测试）
    /// 启动时跟着数据目录走，否则环境变量指向的目录写不进去，WebView2 初始化会失败。
    /// </summary>
    private static string WebViewDataFolder()
    {
        var dataRoot = NovaLink.Lumen.Startup.StartupOptions.Current.DataRoot;
        return dataRoot is null
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NovaLink Lumen", "WebView2")
            : Path.Combine(dataRoot, "WebView2");
    }
    private async Task EnsureFetcherAsync()
    {
        if (_core is not null) return;

        var webViewData = WebViewDataFolder();
        Directory.CreateDirectory(webViewData);
        // 官方支持的环境变量：把全部 WebView2（隐藏抓取器和登录弹窗）固定到启动器数据目录，
        // 站点 Cookie 才会在下次启动后保留，实现论坛账号免登录。
        Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", webViewData);

        var web = new WebView2
        {
            Width = 2,
            Height = 2,
            Opacity = 0,
            IsHitTestVisible = false,
            DefaultBackgroundColor = Microsoft.UI.Colors.Transparent
        };
        FetcherHost.Children.Add(web);
        await web.EnsureCoreWebView2Async();
        var core = web.CoreWebView2;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.IsZoomControlEnabled = false;
        core.NewWindowRequested += (s, e) =>
        {
            e.Handled = true;
            if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri)) _ = Launcher.LaunchUriAsync(uri);
        };
        _fetcher = web;
        _core = core;
    }

    private void RenderFeed(ForumFeed feed)
    {
        FeedList.Children.Clear();
        DispatcherQueue.TryEnqueue(() => Motion.StaggerIn(FeedList));
        _selectedCard = null;
        var items = feed.Items ?? new List<ForumPost>();
        FeedCountText.Text = items.Count == 0
            ? "没有主题"
            : items.Count + " 篇 · 刚刚更新";

        if (items.Count == 0)
        {
            ShowFeedEmpty(feed.LoggedIn
                ? "这个站点暂时没有返回主题，稍后刷新试试。"
                : "需要先在站点内登录，才能读取到主题。");
            return;
        }

        FeedBusy.Visibility = Visibility.Collapsed;
        FeedEmpty.Visibility = Visibility.Collapsed;
        for (var index = 0; index < items.Count; index++)
        {
            var post = items[index];
            if (string.IsNullOrWhiteSpace(post.Title) || string.IsNullOrWhiteSpace(post.Url)) continue;
            var card = BuildFeedCard(post, index);
            FeedList.Children.Add(card);
        }
        // 换站/刷新后列表重建，滚动位置必须回到顶部，否则第一条会被滚到标题栏下面。
        // ChangeView 在列表还没测量完时会被忽略，所以先强制布局，再排一次低优先级复位。
        FeedScroll.UpdateLayout();
        FeedScroll.ChangeView(null, 0, null, true);
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            FeedScroll.ChangeView(null, 0, null, true));
        GlassPanes.RescanActive();
    }

    private Border BuildFeedCard(ForumPost post, int index)
    {
        var card = new Border
        {
            Style = (Style)Application.Current.Resources["GlassRow"],
            Padding = new Thickness(12, 11, 12, 11),
            Tag = post
        };
        GlassPanes.Watch(card);
        AutomationProperties.SetAutomationId(card, "ForumPost" + index);
        AutomationProperties.SetName(card, post.Title ?? "主题");

        var layout = new Grid { ColumnSpacing = 11 };
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var avatar = BuildAvatar(post.Avatar, post.Author, post.Title, 38);
        layout.Children.Add(avatar);

        var text = new StackPanel { Spacing = 5 };
        Grid.SetColumn(text, 1);

        var top = new Grid();
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var category = Label(string.IsNullOrWhiteSpace(post.Category) ? _site.Name : post.Category!, "TextSmall");
        category.Foreground = ThemeManager.BrushAccent;
        category.FontSize = 10.5;
        top.Children.Add(category);
        var time = Label(post.Time ?? "", "TextSmall");
        time.FontSize = 10.5;
        time.HorizontalAlignment = HorizontalAlignment.Right;
        Grid.SetColumn(time, 1);
        top.Children.Add(time);
        text.Children.Add(top);

        var title = new TextBlock
        {
            Text = post.Title ?? "",
            FontSize = 14.5,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = ThemeManager.BrushText,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        text.Children.Add(title);

        if (!string.IsNullOrWhiteSpace(post.Summary))
        {
            var summary = new TextBlock
            {
                Text = post.Summary,
                FontSize = 12,
                Foreground = ThemeManager.BrushTextSecondary,
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 2,
                TextTrimming = TextTrimming.CharacterEllipsis,
                LineHeight = 18
            };
            text.Children.Add(summary);
        }

        var bottom = new Grid();
        bottom.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bottom.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var author = Label(string.IsNullOrWhiteSpace(post.Author) ? "社区成员" : post.Author!, "TextSmall");
        author.FontSize = 10.5;
        bottom.Children.Add(author);
        var stats = Label(post.Stats ?? "", "TextSmall");
        stats.FontSize = 10.5;
        stats.HorizontalAlignment = HorizontalAlignment.Right;
        Grid.SetColumn(stats, 1);
        bottom.Children.Add(stats);
        text.Children.Add(bottom);

        layout.Children.Add(text);
        card.Child = layout;
        card.Tapped += (_, _) => _ = OpenThreadAsync(post, card);
        return card;
    }

    private async Task OpenThreadAsync(ForumPost post, Border? card = null)
    {
        _selectedPost = post;
        if (card is not null) MarkSelected(card);
        ShowDetailBusy("正在读取主题…");
        var generation = ++_loadGeneration;
        StatusText.Text = "正在读取《" + post.Title + "》…";

        try
        {
            var thread = await FetchAsync<ForumThread>(post.Url!, _site.ThreadScript, generation);
            if (generation != _loadGeneration) return;
            if (thread is null || string.IsNullOrWhiteSpace(thread.Title))
            {
                ShowDetailError("这个主题没有读取到内容", "站点要求登录，或限制了直接访问。登录后重试即可。", post);
                return;
            }
            RenderThread(thread, post);
            StatusText.Text = _site.Name + " · " + thread.Title;
        }
        catch (Exception ex)
        {
            if (generation != _loadGeneration) return;
            AppLog.Error("forum", "读取论坛主题失败", ex);
            ShowDetailError("读取主题失败", ex.Message, post);
        }
    }

    private void RenderThread(ForumThread thread, ForumPost source)
    {
        DetailBody.Children.Clear();
        DispatcherQueue.TryEnqueue(() => Motion.StaggerIn(DetailBody));
        DetailEmpty.Visibility = Visibility.Collapsed;
        DetailBusy.Visibility = Visibility.Collapsed;
        DetailScroll.Visibility = Visibility.Visible;

        var header = new StackPanel { Spacing = 9 };
        var meta = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        meta.Children.Add(Pill(string.IsNullOrWhiteSpace(thread.Category) ? "主题" : thread.Category!));
        meta.Children.Add(Label(thread.Time ?? source.Time ?? "", "TextSmall"));
        header.Children.Add(meta);

        var title = new TextBlock
        {
            Text = thread.Title ?? source.Title ?? "",
            FontSize = 25,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = ThemeManager.BrushText,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 34,
            IsTextSelectionEnabled = true
        };
        AutomationProperties.SetAutomationId(title, "ForumThreadTitle");
        header.Children.Add(title);

        var authorRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        authorRow.Children.Add(BuildAvatar(thread.Avatar ?? source.Avatar, thread.Author ?? source.Author, thread.Title, 34));
        var authorStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        authorStack.Children.Add(Label(string.IsNullOrWhiteSpace(thread.Author) ? (source.Author ?? "社区成员") : thread.Author!, "TextBody"));
        var authorMeta = Label("来自 " + _site.Name, "TextSmall");
        authorMeta.FontSize = 10.5;
        authorStack.Children.Add(authorMeta);
        authorRow.Children.Add(authorStack);
        header.Children.Add(authorRow);
        DetailBody.Children.Add(header);
        DetailBody.Children.Add(Divider());

        var body = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(thread.Body)
                ? "这个主题的正文需要在社区页面内查看（可能需要登录）。"
                : thread.Body,
            FontSize = 13.5,
            Foreground = ThemeManager.BrushText,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 24,
            IsTextSelectionEnabled = true
        };
        DetailBody.Children.Add(body);

        if (thread.Images is { Count: > 0 })
        {
            var images = new StackPanel { Spacing = 10, Margin = new Thickness(0, 6, 0, 4) };
            foreach (var url in thread.Images.Take(8))
            {
                var image = RemoteImage(url, 440);
                if (image is null) continue;
                var frame = new Border
                {
                    CornerRadius = new CornerRadius(14),
                    Background = ThemeManager.Brush("BrushGlassFaint", ThemeManager.ControlFill),
                    BorderBrush = ThemeManager.Brush("BrushGlassRim", ThemeManager.ControlBorder),
                    BorderThickness = new Thickness(1),
                    Child = image,
                    HorizontalAlignment = HorizontalAlignment.Left
                };
                // 帖子配图点开看大图：和模组截图同一个查看器（先缩略图、原图加载好再淡入）。
                var imageUrl = url;
                frame.Tapped += (_, _) => ImageViewer.ShowFullscreen(imageUrl);
                Motion.Hover(frame, 1.01f, 0f);
                ToolTipService.SetToolTip(frame, "点击查看大图");
                images.Children.Add(frame);
            }
            if (images.Children.Count > 0) DetailBody.Children.Add(images);
        }

        // ---------- 回复：先放一屏，剩下的点「显示更多」再抓（Discuz 每页 10 条左右） ----------
        _threadUrl = source.Url;
        _threadPage = 1;
        _pendingReplies.Clear();
        var replies = thread.Replies ?? new List<ForumReply>();
        _replyCount = replies.Count;
        var firstBatch = replies.Take(RepliesPerBatch).ToList();
        _pendingReplies.AddRange(replies.Skip(firstBatch.Count));

        if (replies.Count > 0)
        {
            DetailBody.Children.Add(Divider());
            _replyHeader = Label("回复 · " + ThreadsHint(replies.Count), "TextSectionTitle");
            _replyHeader.FontSize = 16;
            DetailBody.Children.Add(_replyHeader);

            _replyPanel = new StackPanel { Spacing = 8 };
            foreach (var reply in firstBatch) _replyPanel.Children.Add(BuildReplyCard(reply));
            DetailBody.Children.Add(_replyPanel);

            _replyMore = new Button
            {
                Content = "显示更多回复",
                Style = (Style)Application.Current.Resources["GhostButton"],
                Height = 36,
                Padding = new Thickness(18, 0, 18, 0),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 4, 0, 0)
            };
            AutomationProperties.SetAutomationId(_replyMore, "ForumReplyMore");
            _replyMore.Click += async (_, _) => await LoadMoreRepliesAsync();
            // 本页就把回复显示完了、而且不满一页，说明没有下一页，就别摆一个点了没反应的按钮。
            if (_pendingReplies.Count > 0 || replies.Count >= RepliesPerBatch)
                DetailBody.Children.Add(_replyMore);
        }

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 9,
            Margin = new Thickness(0, 10, 0, 0)
        };
        var replyButton = new Button
        {
            Content = "在社区回复",
            Style = (Style)Application.Current.Resources["AccentButton"],
            Height = 40,
            Padding = new Thickness(20, 0, 20, 0)
        };
        replyButton.Click += (_, _) => OpenCommunityModal(_site.ComposeUrl, "在 " + _site.Name + " 发帖", "发布内容会保存在社区站点里。");
        actions.Children.Add(replyButton);

        var external = new Button
        {
            Content = "浏览器打开",
            Style = (Style)Application.Current.Resources["GhostButton"],
            Height = 40,
            Padding = new Thickness(18, 0, 18, 0)
        };
        external.Click += (_, _) => _ = Launcher.LaunchUriAsync(new Uri(threadTitleUrl(_site, source)));
        actions.Children.Add(external);
        DetailBody.Children.Add(actions);

        if (DetailScroll.Content is FrameworkElement)
        {
            DetailScroll.ChangeView(null, 0, null, true);
        }
    }

    private static string threadTitleUrl(ForumSite site, ForumPost post) => post.Url ?? site.Url;

    private void ShowFeedBusy(string text)
    {
        FeedBusyText.Text = text;
        FeedBusy.Visibility = Visibility.Visible;
        FeedEmpty.Visibility = Visibility.Collapsed;
    }

    private void ShowFeedEmpty(string text)
    {
        FeedBusy.Visibility = Visibility.Collapsed;
        FeedEmptyText.Text = text;
        FeedEmpty.Visibility = Visibility.Visible;
        FeedCountText.Text = "没有可用主题";
        StatusText.Text = text;
    }

    private void ShowDetailEmpty()
    {
        DetailScroll.Visibility = Visibility.Collapsed;
        DetailBusy.Visibility = Visibility.Collapsed;
        DetailEmpty.Visibility = Visibility.Visible;
    }

    private void ShowDetailBusy(string text)
    {
        DetailBusyText.Text = text;
        DetailEmpty.Visibility = Visibility.Collapsed;
        DetailScroll.Visibility = Visibility.Collapsed;
        DetailBusy.Visibility = Visibility.Visible;
    }

    private void ShowDetailError(string title, string message, ForumPost? post)
    {
        DetailBody.Children.Clear();
        DispatcherQueue.TryEnqueue(() => Motion.StaggerIn(DetailBody));
        DetailEmpty.Visibility = Visibility.Collapsed;
        DetailBusy.Visibility = Visibility.Collapsed;
        DetailScroll.Visibility = Visibility.Visible;

        var stack = new StackPanel { Spacing = 12, Margin = new Thickness(0, 40, 0, 0) };
        var icon = new FontIcon { Glyph = "\uE774", FontSize = 26, Foreground = ThemeManager.Brush("BrushWarn", ThemeManager.Accent) };
        stack.Children.Add(icon);
        var heading = new TextBlock
        {
            Text = title,
            FontSize = 18,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = ThemeManager.BrushText,
            TextWrapping = TextWrapping.Wrap
        };
        stack.Children.Add(heading);
        stack.Children.Add(new TextBlock
        {
            Text = message,
            FontSize = 13,
            Foreground = ThemeManager.BrushTextSecondary,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 21
        });

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 9 };
        var login = new Button
        {
            Content = "登录后重试",
            Style = (Style)Application.Current.Resources["AccentButton"],
            Height = 40,
            Padding = new Thickness(20, 0, 20, 0)
        };
        login.Click += (_, _) => OpenLoginModal();
        actions.Children.Add(login);
        var external = new Button
        {
            Content = "在浏览器打开",
            Style = (Style)Application.Current.Resources["GhostButton"],
            Height = 40,
            Padding = new Thickness(18, 0, 18, 0)
        };
        external.Click += (_, _) =>
        {
            var url = post?.Url ?? _site.Url;
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri)) _ = Launcher.LaunchUriAsync(uri);
        };
        actions.Children.Add(external);
        stack.Children.Add(actions);
        DetailBody.Children.Add(stack);
    }

    private void MarkSelected(Border card)
    {
        if (_selectedCard is not null && !ReferenceEquals(_selectedCard, card))
        {
            _selectedCard.BorderBrush = ThemeManager.Brush("BrushGlassRim", ThemeManager.ControlBorder);
            _selectedCard.Background = ThemeManager.Brush("BrushGlassFaint", ThemeManager.ControlFill);
        }
        _selectedCard = card;
        card.BorderBrush = ThemeManager.BrushAccent;
        card.Background = ThemeManager.Brush("BrushNavSelected", ThemeManager.ControlFill);
    }

    private void UpdateLoginState(bool loggedIn, string? user)
    {
        LoginText.Text = loggedIn && !string.IsNullOrWhiteSpace(user)
            ? user!
            : loggedIn ? "已登录" : "登录社区";
        ToolTipService.SetToolTip(LoginButton, loggedIn
            ? "已登录 " + _site.Name + "，点击可管理账号"
            : "登录 " + _site.Name + "，Cookie 会保存在本机");
    }

    private void Login_Click(object sender, RoutedEventArgs e) => OpenLoginModal();

    private void OpenLoginModal() => OpenCommunityModal(
        _site.LoginUrl,
        "登录 " + _site.Name,
        "登录状态会保存在本机，下次打开启动器仍然有效。");

    private void Compose_Click(object sender, RoutedEventArgs e) => OpenCommunityModal(
        _site.ComposeUrl,
        "在 " + _site.Name + " 发帖",
        "发布会话与登录态共用，关掉窗口后主题会重新读取。");

    private void OpenCommunityModal(string url, string title, string subtitle)
    {
        WebView2? web = null;
        try
        {
            var modal = GlassModal.Show(title, subtitle, 980);
            modal.HideButtons();
            var height = Math.Max(420, Math.Min(560, MainWindow.Current is null ? 520 : 520));
            web = new WebView2
            {
                Height = height,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                DefaultBackgroundColor = Microsoft.UI.Colors.Transparent
            };
            modal.Body.Children.Add(web);
            var target = web;
            modal.Closed += async () =>
            {
                try { target.Close(); } catch { }
                // 登录/发帖窗口关闭后再刷新，才能读到站点刚写入的 Cookie。
                // Closed 是 Action 事件，async 回调等于 async void，异常必须在这里兜住。
                try
                {
                    await Task.Delay(600);
                    await RefreshAfterCommunityAsync();
                }
                catch (Exception ex)
                {
                    AppLog.Error("forum", "关闭社区窗口后刷新失败", ex);
                }
            };

            _ = InitializeModalWebAsync(target, modal, url);
        }
        catch (Exception ex)
        {
            AppLog.Error("forum", "打开社区窗口失败", ex);
            StatusText.Text = "无法打开社区窗口：" + ex.Message;
            try { web?.Close(); } catch { }
        }
    }

    private async Task InitializeModalWebAsync(WebView2 web, GlassModal modal, string url)
    {
        try
        {
            var webViewData = WebViewDataFolder();
            Directory.CreateDirectory(webViewData);
            Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", webViewData);
            await web.EnsureCoreWebView2Async();
            var core = web.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = true;
            core.NewWindowRequested += (s, e) =>
            {
                e.Handled = true;
                if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri)) _ = Launcher.LaunchUriAsync(uri);
            };
            core.Navigate(url);
        }
        catch (Exception ex)
        {
            AppLog.Error("forum", "社区窗口初始化失败", ex);
            if (!modal.IsClosed)
            {
                modal.Body.Children.Add(new TextBlock
                {
                    Text = "内嵌窗口启动失败：" + ex.Message + "\n可以改用系统浏览器登录。",
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = ThemeManager.BrushTextSecondary
                });
            }
        }
    }

    private async Task RefreshAfterCommunityAsync()
    {
        try
        {
            await LoadFeedAsync();
            if (_selectedPost is { } selected)
            {
                var card = FeedList.Children.OfType<Border>()
                    .FirstOrDefault(x => ReferenceEquals(x.Tag, selected));
                if (card is not null) _ = OpenThreadAsync(selected, card);
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("forum", "社区操作后刷新失败", ex);
        }
    }

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        _ = LoadFeedAsync();
        if (_selectedPost is { } selected)
        {
            var card = FeedList.Children.OfType<Border>()
                .FirstOrDefault(x => ReferenceEquals(x.Tag, selected));
            _ = OpenThreadAsync(selected, card);
        }
    }

    private void OpenExternal_Click(object sender, RoutedEventArgs e)
    {
        var url = _selectedPost?.Url ?? _site.Url;
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri)) _ = Launcher.LaunchUriAsync(uri);
    }

    private static TextBlock Label(string text, string styleKey) => new()
    {
        Text = text,
        Style = (Style)Application.Current.Resources[styleKey],
        TextWrapping = TextWrapping.NoWrap,
        TextTrimming = TextTrimming.CharacterEllipsis
    };

    private static Border Pill(string text) => new()
    {
        CornerRadius = new CornerRadius(7),
        Padding = new Thickness(9, 3, 9, 3),
        Background = ThemeManager.Brush("BrushAccentSoft", ThemeManager.ControlFill),
        VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock
        {
            Text = text,
            FontSize = 10.5,
            Foreground = ThemeManager.BrushAccent
        }
    };

    private static Border Divider() => new()
    {
        Height = 1,
        Margin = new Thickness(0, 8, 0, 4),
        Background = ThemeManager.Brush("BrushBorderSubtle", ThemeManager.ControlBorder)
    };

    private static FrameworkElement BuildAvatar(string? url, string? name, string? title, double size)
    {
        var border = new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(size * 0.30),
            Background = ThemeManager.Brush("BrushGlass", ThemeManager.ControlFill),
            BorderBrush = ThemeManager.Brush("BrushGlassRim", ThemeManager.ControlBorder),
            BorderThickness = new Thickness(1)
        };
        if (!string.IsNullOrWhiteSpace(url) && Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            try
            {
                border.Child = new Image
                {
                    Source = new BitmapImage(uri),
                    Stretch = Stretch.UniformToFill
                };
                return border;
            }
            catch
            {
                // 头像失败就退回首字，不让列表因为一张远程图片起不来。
            }
        }
        var initial = string.IsNullOrWhiteSpace(name) ? "N" : name.Trim()[..1];
        border.Child = new TextBlock
        {
            Text = initial,
            FontSize = size * 0.42,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = ThemeManager.BrushAccent,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        return border;
    }

    private Border BuildReplyCard(ForumReply reply)
    {
        var replyCard = new Border
        {
            Style = (Style)Application.Current.Resources["GlassRow"],
            Padding = new Thickness(14, 12, 14, 12)
        };
        var replyLayout = new Grid { ColumnSpacing = 10 };
        replyLayout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        replyLayout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        replyLayout.Children.Add(BuildAvatar(reply.Avatar, reply.Author, reply.Author, 30));

        var replyText = new StackPanel { Spacing = 4 };
        Grid.SetColumn(replyText, 1);
        var replyTop = new Grid();
        replyTop.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        replyTop.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var replyAuthor = Label(string.IsNullOrWhiteSpace(reply.Author) ? "社区成员" : reply.Author!, "TextBody");
        replyAuthor.FontSize = 12.5;
        replyTop.Children.Add(replyAuthor);
        var replyTime = Label(reply.Time ?? "", "TextSmall");
        replyTime.FontSize = 10.5;
        Grid.SetColumn(replyTime, 1);
        replyTop.Children.Add(replyTime);
        replyText.Children.Add(replyTop);
        replyText.Children.Add(new TextBlock
        {
            Text = reply.Body ?? "",
            FontSize = 12.5,
            Foreground = ThemeManager.BrushTextSecondary,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 20,
            IsTextSelectionEnabled = true
        });
        replyLayout.Children.Add(replyText);
        replyCard.Child = replyLayout;
        return replyCard;
    }

    private static string ThreadsHint(int count) => count <= 0 ? "还没有回复" : count + " 条";

    /// <summary>「显示更多回复」：先把本页没显示的补齐，再按页抓下一页。</summary>
    private async Task LoadMoreRepliesAsync()
    {
        if (_replyPanel is null || _replyMore is null) return;
        _replyMore.IsEnabled = false;
        _replyMore.Content = "正在加载…";
        try
        {
            if (_pendingReplies.Count > 0)
            {
                var batch = _pendingReplies.Take(RepliesPerBatch).ToList();
                _pendingReplies.RemoveRange(0, batch.Count);
                AddReplyCards(batch);
                if (_pendingReplies.Count > 0) { ResetMoreButton(); return; }
            }

            var generation = _loadGeneration;
            var page = ++_threadPage;
            var thread = await FetchAsync<ForumThread>(PageUrl(_threadUrl ?? "", page), _site.ThreadScript, generation);
            if (generation != _loadGeneration) return;
            var replies = thread?.Replies ?? new List<ForumReply>();
            if (replies.Count == 0)
            {
                _replyMore.Content = "没有更多回复了";
                return;
            }
            AddReplyCards(replies);
            if (replies.Count < RepliesPerBatch) _replyMore.Content = "没有更多回复了";
            else ResetMoreButton();
        }
        catch (Exception ex)
        {
            AppLog.Warn("forum", "加载更多回复失败：" + ex.Message);
            _replyMore.Content = "加载失败，点这里重试";
            _replyMore.IsEnabled = true;
        }
    }

    /// <summary>只给新加进来的几条做入场，已经在屏上的卡片不再重播（否则每点一次整块闪一下）。</summary>
    private void AddReplyCards(IEnumerable<ForumReply> replies)
    {
        if (_replyPanel is null) return;
        var index = 0;
        foreach (var reply in replies)
        {
            var card = BuildReplyCard(reply);
            _replyPanel.Children.Add(card);
            Motion.RowIn(card, index++, 40);
            _replyCount++;
        }
        if (_replyHeader is not null) _replyHeader.Text = "回复 · " + ThreadsHint(_replyCount);
    }

    private void ResetMoreButton()
    {
        if (_replyMore is null) return;
        _replyMore.Content = "显示更多回复";
        _replyMore.IsEnabled = true;
    }

    /// <summary>Discuz 分页地址：thread-123-1-1.html → thread-123-2-1.html；其它形式退回 ?page=N。</summary>
    private static string PageUrl(string url, int page)
    {
        var match = System.Text.RegularExpressions.Regex.Match(url, @"-(\d+)-1-1\.html");
        if (match.Success) return url.Replace(match.Value, "-" + match.Groups[1].Value + "-" + page + "-1.html");
        return url + (url.Contains('?') ? "&" : "?") + "page=" + page;
    }

    private static Image? RemoteImage(string? url, double maxHeight)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        try
        {
            return new Image
            {
                Source = new BitmapImage(uri),
                Stretch = Stretch.Uniform,
                MaxHeight = maxHeight,
                HorizontalAlignment = HorizontalAlignment.Left
            };
        }
        catch
        {
            return null;
        }
    }

    // ---------- 抓取脚本：只取 DOM，不注入任何站点逻辑 ----------

    private const string KlpFeedScript = """
(() => {
  const clean = s => (s || '').replace(/\r/g, '').replace(/[ \t]+/g, ' ').replace(/\n{2,}/g, '\n').trim();
  const abs = u => { if (!u) return ''; try { return new URL(u, location.href).href; } catch { return ''; } };
  const items = [...document.querySelectorAll('.feed-item')].slice(0, 36).map(el => {
    const a = el.querySelector('.feed-title a');
    const av = el.querySelector('.k-av img');
    const img = el.querySelector('.feed-imgs img');
    const stats = [...el.querySelectorAll('.feed-stat .k-mono')].map(x => clean(x.textContent)).filter(Boolean);
    return {
      title: clean(a && a.textContent),
      url: abs(a && a.getAttribute('href')),
      author: clean((el.querySelector('.feed-author') || {}).textContent),
      category: clean((el.querySelector('.k-chip') || {}).textContent),
      time: clean((el.querySelector('.feed-time') || {}).textContent),
      summary: clean((el.querySelector('.feed-excerpt') || {}).textContent),
      avatar: abs(av && (av.getAttribute('data-original') || av.getAttribute('src'))),
      image: abs(img && (img.getAttribute('data-original') || img.getAttribute('src'))),
      stats: stats.join(' · ')
    };
  }).filter(x => x.title && x.url);
  const userEl = document.querySelector('.vwmy a') || document.querySelector('.klp-user-name');
  return JSON.stringify({
    loggedIn: typeof discuz_uid !== 'undefined' && String(discuz_uid) !== '0',
    user: clean(userEl && userEl.textContent),
    items
  });
})()
""";

    private const string KlpThreadScript = """
(() => {
  const clean = s => (s || '').replace(/\r/g, '').replace(/[ \t]+/g, ' ').replace(/\n{3,}/g, '\n\n').trim();
  const abs = u => { if (!u) return ''; try { return new URL(u, location.href).href; } catch { return ''; } };
  const readBody = root => {
    const body = root.querySelector('.t_f') || root.querySelector('.pcb');
    if (!body) return { text: '', images: [] };
    const clone = body.cloneNode(true);
    clone.querySelectorAll('.klpai,.tip,.attach_nopermission,.locked,script,style,.quote,.pstatus,.klp-replycredit').forEach(n => n.remove());
    const images = [...clone.querySelectorAll('img')].map(i => abs(i.getAttribute('zoomfile') || i.getAttribute('file') || i.getAttribute('src')))
      .filter(u => u && !u.includes('none.gif') && !u.startsWith('data:'));
    return { text: clean(clone.innerText), images };
  };
  const first = readBody(document.querySelector('#postlist .klp-post-first') || document);
  const authorEl = document.querySelector('.klp-ta-name a') || document.querySelector('.klp-author');
  const avatarEl = document.querySelector('.klp-ta-av img') || document.querySelector('.klp-post-first .favatar img');
  const timeEl = document.querySelector('[id^=authorposton] span[title]');
  const path = [...document.querySelectorAll('#pt a')];
  const replies = [...document.querySelectorAll('#postlist article.klp-floor')].map(el => {
    const body = readBody(el);
    const av = el.querySelector('.favatar img');
    return {
      author: clean((el.querySelector('.klp-author') || {}).textContent),
      avatar: abs(av && (av.getAttribute('data-original') || av.getAttribute('src'))),
      time: clean((el.querySelector('.klp-floor-meta em') || {}).textContent),
      body: body.text
    };
  });
  return JSON.stringify({
    title: clean((document.querySelector('#thread_subject') || document.querySelector('h1')).textContent),
    author: clean(authorEl && authorEl.textContent),
    avatar: abs(avatarEl && (avatarEl.getAttribute('data-original') || avatarEl.getAttribute('src'))),
    time: clean((timeEl && (timeEl.getAttribute('title') || timeEl.textContent)) || ''),
    category: clean(path.length ? path[path.length - 1].textContent : ''),
    body: first.text,
    images: first.images,
    replies,
    loggedIn: typeof discuz_uid !== 'undefined' && String(discuz_uid) !== '0'
  });
})()
""";

    private const string MineBbsFeedScript = """
(() => {
  const clean = s => (s || '').replace(/\r/g, '').replace(/[ \t]+/g, ' ').replace(/\n{2,}/g, '\n').trim();
  const abs = u => { if (!u) return ''; try { return new URL(u, location.href).href; } catch { return ''; } };
  const seen = new Set();
  const items = [];
  [...document.querySelectorAll('.node--forum')].forEach(node => {
    const a = node.querySelector('a.node-extra-title') || node.querySelector('.node-extra-title a') || node.querySelector('.node-extra-title');
    const title = clean(a && a.textContent);
    const url = abs(a && a.getAttribute('href'));
    if (!title || !url || seen.has(url)) return;
    seen.add(url);
    const av = node.querySelector('.node-extra-icon img');
    const stats = [...node.querySelectorAll('.node-stats dd')].map(x => clean(x.textContent)).filter(Boolean);
    items.push({
      title,
      url,
      author: clean((node.querySelector('.node-extra-user .username') || {}).textContent),
      category: clean((node.querySelector('.node-title') || {}).textContent),
      time: clean((node.querySelector('.node-extra-date') || {}).textContent),
      summary: clean((node.querySelector('.node-description') || {}).textContent),
      avatar: abs(av && (av.getAttribute('data-src') || av.getAttribute('src'))),
      image: '',
      stats: stats.join(' · ')
    });
  });
  const userEl = document.querySelector('.p-navgroup--member .p-navgroup-link--user .p-navgroup-linkText');
  return JSON.stringify({
    loggedIn: document.documentElement.dataset.loggedIn === 'true',
    user: clean(userEl && userEl.textContent),
    items
  });
})()
""";

    private const string MineBbsThreadScript = """
(() => {
  const clean = s => (s || '').replace(/\r/g, '').replace(/[ \t]+/g, ' ').replace(/\n{3,}/g, '\n\n').trim();
  const abs = u => { if (!u) return ''; try { return new URL(u, location.href).href; } catch { return ''; } };
  const read = root => {
    if (!root) return { text: '', images: [] };
    const clone = root.cloneNode(true);
    clone.querySelectorAll('script,style,.js-quoteContainer,.bbCodeBlock--quote').forEach(n => n.remove());
    const images = [...clone.querySelectorAll('img.bbImage')].map(i => abs(i.getAttribute('src')))
      .filter(u => u && !u.startsWith('data:'));
    return { text: clean(clone.innerText), images };
  };
  const messages = [...document.querySelectorAll('article.message')];
  const first = messages[0];
  const body = read(first && first.querySelector('.message-body .bbWrapper'));
  const replies = messages.slice(1).map(m => {
    const b = read(m.querySelector('.message-body .bbWrapper'));
    return {
      author: clean((m.querySelector('.message-name') || {}).textContent),
      avatar: abs((m.querySelector('.message-userAvatar img') || {}).getAttribute('src')),
      time: clean((m.querySelector('time') || {}).textContent),
      body: b.text
    };
  });
  const avatarEl = first && first.querySelector('.message-userAvatar img');
  const path = [...document.querySelectorAll('.p-breadcrumbs li a')];
  return JSON.stringify({
    title: clean((document.querySelector('.p-title-value') || {}).textContent),
    author: clean((first && first.getAttribute('data-author')) || (first && first.querySelector('.message-name') && first.querySelector('.message-name').textContent)),
    avatar: abs(avatarEl && avatarEl.getAttribute('src')),
    time: clean((first && first.querySelector('time') || {}).textContent),
    category: clean(path.length ? path[path.length - 1].textContent : ''),
    body: body.text,
    images: body.images,
    replies,
    loggedIn: document.documentElement.dataset.loggedIn === 'true'
  });
})()
""";
}
