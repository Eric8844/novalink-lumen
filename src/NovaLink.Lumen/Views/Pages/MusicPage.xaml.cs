using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Windows.Storage.Pickers;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using NovaLink.Lumen.Controls;
using NovaLink.Lumen.Services;
using NovaLink.Lumen.Services.Music;
using Windows.System;
using DispatcherQueueTimer = Microsoft.UI.Dispatching.DispatcherQueueTimer;

namespace NovaLink.Lumen.Views.Pages;

/// <summary>
/// 「音乐」页：先选音乐商 → 需要登录的先登录 → 出现搜索框，下面是推荐与随机播放。
/// 两个平台各自一套 HTTP 协议，登录态按平台分别保存在 lumen 数据目录的 music\session.json。
/// </summary>
public sealed partial class MusicPage : Page
{
    private string _provider = "netease";
    private CancellationTokenSource? _searchCts;
    private int _searchSeq;
    private int _recommendSeq;
    private List<MusicTrack> _recommend = new();
    private bool _shuffleBusy;

    public MusicPage()
    {
        InitializeComponent();

            // 页面缓存：来回切页直接复用实例，省掉重建的 40–70 ms。
            NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Disabled; // Frame 自带缓存会复现空页，先禁用
        Loaded += MusicPage_Loaded;
        Unloaded += MusicPage_Unloaded;
    }

    private MusicService? Service => LumenRuntime.Music;
    // 防重复重建：同样的平台 + 同样的登录态，只应用一次（重建会重拉推荐、重排几十个 XAML 元素）。
    private string _appliedSignature = "";

    private void MusicPage_Loaded(object sender, RoutedEventArgs e)
    {
        SyncLocalMusic();
        UpdateProviderVisuals();
        ApplyProviderState();
    }

    private void MusicPage_Unloaded(object sender, RoutedEventArgs e)
    {
        _searchCts?.Cancel();
    }

    // ---- 音乐商切换 ----

    private void Provider_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not string key) return;
        LocalMusicSection.Visibility = Visibility.Collapsed;
        NovaLink.Lumen.Services.AppLog.Info("music", "切换音乐商 " + key + "（原 " + _provider + "）");
        if (key == _provider) return;
        _provider = key;
        if (_localOpen) ShowLayer(false);
        _recommend = new List<MusicTrack>();
        RecommendPanel.Children.Clear();
        ResultsPanel.Children.Clear();
        ResultsSection.Visibility = Visibility.Collapsed;
        RecommendSection.Visibility = Visibility.Visible;
        UpdateProviderVisuals();
        ApplyProviderState();
    }

    private void UpdateProviderVisuals()
    {
        var service = Service;
        SetState(ProviderNetease, NeteaseState, "netease");
        SetState(ProviderQq, QqState, "qq");
        SetState(ProviderKugou, KugouState, "kugou");

        void SetState(Button button, TextBlock state, string key)
        {
            var active = key == _provider;
            button.BorderBrush = (Brush)Application.Current.Resources["BrushGlassRim"];
            button.BorderThickness = new Thickness(active ? 1.6 : 1);
            button.Background = active
                ? (Brush)Application.Current.Resources["BrushGlassCard"]
                : (Brush)Application.Current.Resources["BrushGlass"];
            var provider = service?.Get(key);
            var ready = provider is not null && (!provider.RequiresLogin || provider.IsLoggedIn);
            state.Text = provider is null
                ? "不可用"
                : provider.IsLoggedIn ? "已登录" : provider.RequiresLogin ? "未登录" : "免登录";


            state.Foreground = (Brush)Application.Current.Resources[ready ? "BrushMint" : "BrushTextTertiary"];
        }


    }

    /// <summary>按「是否需要登录」在登录闸门与浏览区之间切换。</summary>
    private async void ApplyProviderState()
    {
        // async void 里任何异常都会把进程带崩（CoreMessagingXP 0xc000027b），所以这里兜一层。
        try
        {
            await ApplyProviderStateCoreAsync();
        }
        catch (Exception ex)
        {
            NovaLink.Lumen.Services.AppLog.Error("music", "应用音源状态失败：" + ex);
        }
    }

    private async Task ApplyProviderStateCoreAsync()
    {
        var provider = Service?.Get(_provider);
        if (provider is null) return;

        var ready = !provider.RequiresLogin || provider.IsLoggedIn;

        var signature = provider.Key + "|" + ready;
        if (signature == _appliedSignature) return;
        _appliedSignature = signature;
        NovaLink.Lumen.Services.AppLog.Info("music", "ApplyProviderState " + provider.Key + " ready=" + ready);
        if (!ready)
        {
            LoginGate.Visibility = Visibility.Visible;
            BrowseArea.Visibility = Visibility.Collapsed;
            GateTitle.Text = "先登录" + provider.DisplayName;
            ConfigureGate(provider);
            return;
        }

        LoginGate.Visibility = Visibility.Collapsed;
        BrowseArea.Visibility = _localOpen ? Visibility.Collapsed : Visibility.Visible;
        UpdateShortcuts();
        LoginButtonText.Text = provider.IsLoggedIn
            ? (string.IsNullOrEmpty(provider.AccountName) ? "我的账号" : provider.AccountName!)
            : "登录";
        PageSubtitle.Text = provider.IsLoggedIn
            ? "已连接 " + provider.DisplayName + "。搜索、推荐与随机播放都在下面。"
            : "正在使用 " + provider.DisplayName + "（免登录）。搜索、推荐与随机播放都在下面。";
        if (_recommend.Count == 0) await LoadRecommendAsync();
    }

    private void ConfigureGate(IMusicProvider provider)
    {
        // 不再往页面里塞二维码 / Cookie 输入框：统一走「登录」弹窗。
        QrShell.Visibility = Visibility.Collapsed;
        LoginActionButton.Content = "扫码登录";
        LoginHintText.Text = _provider switch
        {
            "netease" => "弹窗里会直接给出网易云二维码，用手机网易云扫一下就登录了。",
            "qq" => "弹窗里会直接给出 QQ 音乐二维码，用手机 QQ 音乐扫一下、在 App 里点确认即可。",
            _ => "弹窗里是酷狗官方登录页，扫码登录后会自动记住凭据。"
        };
        GateTitle.Text = "先登录" + provider.DisplayName;
    }

    // ---- 登录（统一独立弹窗） ----

    private async void Login_Click(object sender, RoutedEventArgs e)
    {
        var provider = Service?.Get(_provider);
        if (provider is not null && provider.IsLoggedIn)
        {
            ShowAccount(provider);
            return;
        }

        await OpenLoginDialogAsync();
    }

    /// <summary>看当前音源的账号：只有昵称和「退出登录」。</summary>
    private void ShowAccount(IMusicProvider provider)
    {
        var modal = NovaLink.Lumen.Views.Dialogs.GlassModal.Show(
            string.IsNullOrEmpty(provider.AccountName) ? "已登录" : provider.AccountName!,
            provider.DisplayName, width: 380);

        var name = new TextBlock
        {
            Text = string.IsNullOrEmpty(provider.AccountName) ? "已登录" + provider.DisplayName : provider.AccountName!,
            FontSize = 15,
            Foreground = (Brush)Application.Current.Resources["BrushText"]
        };
        modal.Body.Children.Add(name);

        modal.PrimaryText = "退出登录";
        modal.PrimaryInvoked = () =>
        {
            Service?.Logout(provider.Key);
            NovaLink.Lumen.Services.AppLog.Info("music", "退出登录 " + provider.Key);
            modal.Close();
            UpdateProviderVisuals();
            ApplyProviderState();
            return Task.CompletedTask;
        };
        modal.Closed += () => UpdateProviderVisuals();
    }

    private void LoginClose_Click(object sender, RoutedEventArgs e)
    {
        var provider = Service?.Get(_provider);
        var ready = provider is not null && (!provider.RequiresLogin || provider.IsLoggedIn);
        if (ready)
        {
            LoginGate.Visibility = Visibility.Collapsed;
            BrowseArea.Visibility = _localOpen ? Visibility.Collapsed : Visibility.Visible;
        }
        else
        {
            StatusText.Text = "没有登录就只能看着这个页面了，点右上角「登录」再试。";
        }
    }

    private async void LoginAction_Click(object sender, RoutedEventArgs e) => await OpenLoginDialogAsync();

    /// <summary>登录都走同一个弹窗：网易云直接出二维码，酷狗内嵌官方登录页。</summary>
    private async Task OpenLoginDialogAsync()
    {
        // 弹窗是单例：已经有弹窗时再点「登录」会抛「已有弹窗正在显示」，
        // 而 async void 里漏出的异常在 WinUI 里是直接 fail-fast（0xc000027b 崩溃），所以这里先挡一道。
        if (NovaLink.Lumen.Views.Dialogs.GlassModal.Current is not null) return;
        if (Service is null) return;
        var provider = Service.Get(_provider);
        if (provider is null) return;

        var ok = await NovaLink.Lumen.Views.Dialogs.MusicLoginDialog.ShowAsync(Service, _provider);
        UpdateProviderVisuals();
        if (ok) StatusText.Text = "已登录 " + provider.DisplayName + "。";
        ApplyProviderState();
    }

    // ---- 推荐与随机播放 ----

    private async Task LoadRecommendAsync()
    {
        var provider = Service?.Get(_provider);
        if (provider is null) return;
        var seq = ++_recommendSeq;
        RecommendCaption.Text = "正在取榜单…";
        IReadOnlyList<MusicTrack> list;
        try
        {
            list = await provider.RecommendAsync(12);
        }
        catch
        {
            list = Array.Empty<MusicTrack>();
        }
        if (seq != _recommendSeq) return;

        _recommend = new List<MusicTrack>(list);
        RecommendPanel.Children.Clear();
        if (_recommend.Count == 0)
        {
            RecommendCaption.Text = "这个平台没给推荐，直接搜吧。";
            return;
        }
        RecommendCaption.Text = provider.DisplayName + "热歌榜 · " + _recommend.Count + " 首";
        var index = 0;
        foreach (var track in _recommend) RecommendPanel.Children.Add(BuildRow(track, ++index));
        AnimateRowsIn(RecommendPanel);
    }

    // ---- 音源专属入口（榜单 / 私人电台） ----

    private void UpdateShortcuts()
    {
        ShortcutPanel.Children.Clear();
        var provider = Service?.Get(_provider);
        if (provider is null) return;
        foreach (var shortcut in provider.Shortcuts)
        {
            var chip = new Button
            {
                Content = shortcut.Title,
                Style = (Style)Application.Current.Resources["GlassChoice"],
                Tag = shortcut.Id,
                Margin = new Thickness(0, 0, 8, 0),
            };
            ToolTipService.SetToolTip(chip, shortcut.Hint);
            chip.Click += Shortcut_Click;
            AttachPressScale(chip, 0.96);
            ShortcutPanel.Children.Add(chip);
        }
    }

    private async void Shortcut_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button chip || chip.Tag is not string id) return;
        var provider = Service?.Get(_provider);
        if (provider is null) return;
        // 榜单/电台这类入口大多是不用登录的公开接口（网易云歌单、酷狗榜单），所以这里不先拦登录；
        // 真需要登录的平台会在取回空列表时给一句「这个入口要登录」的说明。

        var seq = ++_recommendSeq;
        RecommendCaption.Text = "正在取「" + chip.Content + "」…";
        IReadOnlyList<MusicTrack> list;
        try
        {
            list = await provider.LoadShortcutAsync(id, 12);
        }
        catch (Exception ex)
        {
            if (seq == _recommendSeq) RecommendCaption.Text = "没取到：" + ex.Message;
            return;
        }
        if (seq != _recommendSeq) return;

        _recommend = new List<MusicTrack>(list);
        RecommendPanel.Children.Clear();
        if (_recommend.Count == 0)
        {
            RecommendCaption.Text = "「" + chip.Content + "」这次没内容（可能是接口限流或需要登录），换个入口或直接搜。";
            return;
        }
        RecommendCaption.Text = provider.DisplayName + " · " + chip.Content + " · " + _recommend.Count + " 首";
        ResultsSection.Visibility = Visibility.Collapsed;
        RecommendSection.Visibility = Visibility.Visible;
        var index = 0;
        foreach (var track in _recommend) RecommendPanel.Children.Add(BuildRow(track, ++index));
        AnimateRowsIn(RecommendPanel);
    }

    /// <summary>结果区铺完后做一次「自下而上」的交错入场，让列表不是硬生生出现。</summary>
    private static void AnimateRowsIn(Panel panel) => NovaLink.Lumen.Controls.Motion.StaggerIn(panel);

    /// <summary>按下缩一点、松开弹回来，给按钮一点「按到了」的手感。</summary>
    private static void AttachPressScale(UIElement element, double pressed = 0.95)
    {
        if (element is FrameworkElement fe)
        {
            fe.PointerPressed += (_, _) => fe.Opacity = 0.8;
            fe.PointerReleased += (_, _) => fe.Opacity = 1;
            fe.PointerExited += (_, _) => fe.Opacity = 1;
        }
    }

    private async void Shuffle_Click(object sender, RoutedEventArgs e) => await PlayRandomAsync();

    /// <summary>从推荐里随机挑一首，解析直链失败（VIP 曲）就换下一首，最多试 6 次。</summary>
    private async Task PlayRandomAsync()
    {
        if (_shuffleBusy) return;
        if (_recommend.Count == 0) await LoadRecommendAsync();
        if (_recommend.Count == 0)
        {
            StatusText.Text = "还没有推荐列表，先换个音乐商或搜索一首。";
            return;
        }
        _shuffleBusy = true;
        ShuffleButton.IsEnabled = false;
        try
        {
            var random = new Random();
            for (var attempt = 0; attempt < 6; attempt++)
            {
                var track = _recommend[random.Next(_recommend.Count)];
                StatusText.Text = "随机播放：尝试「" + track.Title + "」…";
                var provider = Service?.Get(track.Provider);
                if (provider is null) continue;
                string? url;
                try
                {
                    url = await provider.ResolveStreamUrlAsync(track);
                }
                catch
                {
                    url = null;
                }
                if (string.IsNullOrWhiteSpace(url)) continue;
                await PlayResolvedAsync(provider, track, url);
                return;
            }
            StatusText.Text = "随机试了几首都没拿到直链（VIP 或版权受限），换手动搜索吧。";
        }
        finally
        {
            _shuffleBusy = false;
            ShuffleButton.IsEnabled = true;
        }
    }

    // ---- 搜索 ----

    private void QueryBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        e.Handled = true;
        _ = SearchAsync();
    }

    private void Search_Click(object sender, RoutedEventArgs e) => _ = SearchAsync();

    private void BackToRecommend_Click(object sender, RoutedEventArgs e)
    {
        ResultsSection.Visibility = Visibility.Collapsed;
        RecommendSection.Visibility = Visibility.Visible;
        ResultsPanel.Children.Clear();
        DispatcherQueue.TryEnqueue(() => Motion.StaggerIn(ResultsPanel));
        QueryBox.Text = string.Empty;
        StatusText.Text = "已回到推荐。";
    }

    private async Task SearchAsync()
    {
        var query = QueryBox.Text.Trim();
        if (query.Length == 0)
        {
            StatusText.Text = "先输入关键词。";
            return;
        }
        var provider = Service?.Get(_provider);
        if (provider is null) return;
        if (provider.RequiresLogin && !provider.IsLoggedIn)
        {
            StatusText.Text = "先登录 " + provider.DisplayName + " 再搜索。";
            ApplyProviderState();
            return;
        }

        var seq = ++_searchSeq;
        _searchCts?.Cancel();
        var cts = new CancellationTokenSource();
        _searchCts = cts;
        StatusText.Text = "正在搜索「" + query + "」…";
        ResultsPanel.Children.Clear();
        ResultsTitle.Text = "搜索结果 · " + provider.DisplayName;
        RecommendSection.Visibility = Visibility.Collapsed;
        ResultsSection.Visibility = Visibility.Visible;

        IReadOnlyList<MusicTrack> tracks;
        try
        {
            tracks = await provider.SearchAsync(query, 30, cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            if (seq == _searchSeq) StatusText.Text = "搜索失败：" + ex.Message;
            return;
        }
        if (seq != _searchSeq || cts.IsCancellationRequested) return;

        if (tracks.Count == 0)
        {
            StatusText.Text = "没搜到结果，换个关键词试试。";
            return;
        }
        StatusText.Text = "共 " + tracks.Count + " 条 · 只显示 " + provider.DisplayName + " 的结果";
        var index = 0;
        foreach (var track in tracks) ResultsPanel.Children.Add(BuildRow(track, ++index));
    }

    // ---- 结果行 ----

    private Border BuildRow(MusicTrack track, int index)
    {
        var row = new Border
        {
            Style = (Style)Application.Current.Resources["GlassRow"],
            Padding = new Thickness(14, 10, 14, 10),
        };
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        grid.Children.Add(new TextBlock
        {
            Text = index.ToString(),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)Application.Current.Resources["BrushTextTertiary"],
        });

        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(track.Title) ? "（未知曲目）" : track.Title,
            FontSize = 13.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = (Brush)Application.Current.Resources["BrushText"],
        });
        text.Children.Add(new TextBlock
        {
            Text = track.Subtitle,
            FontSize = 11.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = (Brush)Application.Current.Resources["BrushTextTertiary"],
        });
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        var play = new Button
        {
            Style = (Style)Application.Current.Resources["GhostButton"],
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children =
                {
                    new FontIcon { Glyph = "\uE768", FontSize = 12 },
                    new TextBlock { Text = "播放", VerticalAlignment = VerticalAlignment.Center },
                },
            },
            VerticalAlignment = VerticalAlignment.Center,
        };
        play.Click += async (_, _) => await PlayAsync(track);
        Grid.SetColumn(play, 2);
        grid.Children.Add(play);

        row.Child = grid;
        return row;
    }

    private async Task PlayAsync(MusicTrack track)
    {
        var provider = Service?.Get(track.Provider);
        if (provider is null) return;
        // 先看本地缓存：有就直接放，没网也能听。
        if (NovaLink.Lumen.Services.Music.MusicCache.TryGet(provider.Key, track.Id, out var cached))
        {
            StatusText.Text = track.Title + " - " + track.ArtistOrDefault + "（本地缓存）";
            await PlayResolvedAsync(provider, track, cached, fromCache: true);
            return;
        }
        StatusText.Text = "正在解析「" + track.Title + "」…";
        var wanted = Service?.GetQuality(provider.Key) ?? provider.DefaultQuality;
        string? url = null;
        try
        {
            url = await provider.ResolveStreamUrlAsync(track);
            // 选了高音质但账号权限不够时，各家会直接不给直链；这时退回自己那一档再试一次。
            if (string.IsNullOrWhiteSpace(url) && provider.Quality != provider.DefaultQuality)
            {
                provider.Quality = provider.DefaultQuality;
                StatusText.Text = "当前音质拿不到（可能权限不够），正在按默认音质重试…";
                url = await provider.ResolveStreamUrlAsync(track);
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = "解析失败：" + ex.Message;
            return;
        }
        if (string.IsNullOrWhiteSpace(url))
        {
            // 优先用平台给的真实原因（会员/版权/真的没登录），别一律说成「要登录」。
            StatusText.Text = provider.LastPlayError
                ?? provider.LoginHint
                ?? ("这首歌没能拿到直链，通常是需要会员或版权受限。可以试试换一首，或先在 " + provider.DisplayName + " 客户端确认能播。");
            return;
        }
        _ = wanted;
        await PlayResolvedAsync(provider, track, url);
    }

    private async Task PlayResolvedAsync(IMusicProvider provider, MusicTrack track, string url, bool fromCache = false)
    {
        var shell = ShellPage.Current;
        if (shell is null)
        {
            StatusText.Text = "播放器还没准备好，稍后再试。";
            return;
        }
        shell.Music.PlayRemote(url, track.Title + " - " + track.ArtistOrDefault);
        shell.PersistMusicState(playingOverride: true, quiet: true);
        StatusText.Text = "正在播放：" + track.Title + " - " + track.ArtistOrDefault;

        // 记住这首：下次启动可以恢复（是否自动播放由设置决定）。
        // 注意必须放在「等歌词」之前 —— 歌词接口偶尔会挂住十几秒，放后面会拖住落盘。
        Service?.SaveLastPlayed(new NovaLink.Lumen.Services.Music.MusicService.LastPlayedTrack(
            provider.Key, track.Id, track.Title, track.ArtistOrDefault, track.CoverUrl, 0));

        // 在线取到的直链顺手缓存一份，下次断网也能听。
        if (!fromCache && url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            var cacheProvider = provider.Key;
            var cacheId = track.Id;
            var cacheUrl = url;
            _ = Task.Run(async () =>
            {
                try { await NovaLink.Lumen.Services.Music.MusicCache.DownloadAsync(cacheProvider, cacheId, cacheUrl); }
                catch { }
            });
        }

        // 在线曲目没有本地文件，封面和歌词得由平台接口一起送进音乐台。
        string? lyricText = null;
        try
        {
            lyricText = await provider.FetchLyricsAsync(track);
        }
        catch
        {
            // 歌词拿不到不影响播放。
        }
        shell.SetRemoteTrackMeta(track.CoverUrl, ParseLrc(lyricText), provider.Key);
        // 记住这首：下次启动可以恢复（是否自动播放由设置决定）。
        Service?.SaveLastPlayed(new NovaLink.Lumen.Services.Music.MusicService.LastPlayedTrack(
            provider.Key, track.Id, track.Title, track.ArtistOrDefault, track.CoverUrl, 0));

        // 在线取到的直链顺手缓存一份，下次断网也能听。
        if (!fromCache && url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            var cacheProvider = provider.Key;
            var cacheId = track.Id;
            var cacheUrl = url;
            _ = Task.Run(async () =>
            {
                try { await NovaLink.Lumen.Services.Music.MusicCache.DownloadAsync(cacheProvider, cacheId, cacheUrl); }
                catch { }
            });
        }
    }


    /// <summary>LRC 解析：只认 [mm:ss.xx] 行，其余（[ar:] 等标签）跳过。</summary>
    private static List<(TimeSpan At, string Text)> ParseLrc(string? text)
    {
        var lines = new List<(TimeSpan At, string Text)>();
        if (string.IsNullOrWhiteSpace(text)) return lines;
        foreach (var raw in text.Replace("\r", string.Empty).Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length < 6 || line[0] != '[') continue;
            var close = line.IndexOf(']');
            if (close <= 1) continue;
            var stamp = line[1..close];
            var content = line[(close + 1)..].Trim();
            if (content.Length == 0) continue;
            // 平台歌词开头常把「作词: xx / 作曲: xx」也做成时间轴行，留着会顶掉真正的第一句。
            if (content.StartsWith("作词") || content.StartsWith("作曲") || content.StartsWith("编曲") ||
                content.StartsWith("制作") || content.StartsWith("混音") || content.StartsWith("母带") ||
                content.StartsWith("原唱") || content.StartsWith("演唱")) continue;
            var parts = stamp.Split(':');
            if (parts.Length != 2) continue;
            if (!int.TryParse(parts[0], out var minutes)) continue;
            if (!double.TryParse(parts[1], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var seconds)) continue;
            lines.Add((TimeSpan.FromSeconds(minutes * 60 + seconds), content));
        }
        lines.Sort((a, b) => a.At.CompareTo(b.At));
        return lines;
    }
    // ── 本地音乐（原「设置 → 音乐」迁到这里）────────────────────────────
    private bool _syncLocal;
    private bool _localOpen;   // 本地曲库是否独占内容区
    private bool _ready;

    /// <summary>左上四宫格里的「本地音乐」：点开/收起本地曲库面板，不切换在线音乐商。</summary>
    /// <summary>内容区同一时刻只显示一层：在线（搜索/推荐/结果）或本地曲库。</summary>
    private void ShowLayer(bool local)
    {
        _localOpen = local;
        LocalMusicSection.Visibility = local ? Visibility.Visible : Visibility.Collapsed;
        BrowseArea.Visibility = local ? Visibility.Collapsed : Visibility.Visible;
        if (local) LoginGate.Visibility = Visibility.Collapsed;
        if (local) { SyncLocalMusic(); NovaLink.Lumen.Services.AppLog.Info("music", "本地层打开：曲目 " + (LocalMusicList?.Children.Count ?? -1) + "，文件 " + LumenRuntime.Settings.Settings.MusicTracks.Count + "，可见 " + LocalMusicList?.Visibility); }
    }

    private void LocalMusic_Click(object sender, RoutedEventArgs e)
    {
        var open = !_localOpen;
        ShowLayer(open);
        _localOpen = open;
        LocalMusicSection.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (!open) return;
        LoginGate.Visibility = Visibility.Collapsed;
        SyncLocalMusic();
    }

    private void UpdateLocalState()
    {
        if (LocalState is null) return;
        var count = LumenRuntime.Settings.Settings.MusicTracks.Count;
        LocalState.Text = count == 0 ? "未导入" : count + " 首";
    }


    private void SyncLocalMusic()
    {
        var s = LumenRuntime.Settings.Settings;
        _syncLocal = true;
        try
        {
            if (LocalMusicMode is not null)
                LocalMusicMode.SelectedIndex = s.MusicMode switch { "one" => 0, "shuffle" => 2, _ => 1 };
            if (LocalMusicVolume is not null)
                LocalMusicVolume.Value = Math.Clamp(s.MusicVolume, 0, 1);
            if (LocalMusicVolumeText is not null)
                LocalMusicVolumeText.Text = (int)Math.Round(Math.Clamp(s.MusicVolume, 0, 1) * 100) + "%";
            if (LocalMusicHint is not null)
                LocalMusicHint.Text = s.MusicTracks.Count == 0
                    ? "未导入音乐"
                    : s.MusicTracks.Count + " 首 · " + NovaLink.Lumen.Controls.BackgroundMusicService.ModeLabel(s.MusicMode);
            if (LocalMusicRemember is not null)
                LocalMusicRemember.IsOn = s.MusicRememberPosition;
            if (LocalMusicAutoplay is not null)
                LocalMusicAutoplay.IsOn = s.MusicAutoplay;
            RebuildLocalMusicList();
            UpdateLocalState();
        }
        finally { _syncLocal = false; }
    }

    /// <summary>上次渲染用的曲目签名：内容没变就不重建列表。</summary>
    private string _localSignature = "";

    private void RebuildLocalMusicList()
    {
        if (LocalMusicList is null) return;
        var tracks = LumenRuntime.Settings.Settings.MusicTracks ?? new System.Collections.Generic.List<string>();
        // 曲目表没变就直接返回：以前每次音量/开关/刷新都会整表重建 + 重播入场，
        // 看起来像"改一下就重载一次界面"。
        var signature = string.Join("|", tracks);
        if (signature == _localSignature && LocalMusicList.Children.Count > 0) return;
        var firstFill = _localSignature.Length == 0;
        _localSignature = signature;

        LocalMusicList.Children.Clear();
        if (tracks.Count == 0)
        {
            LocalMusicList.Children.Add(new TextBlock
            {
                Text = "还没有导入音乐。",
                FontSize = 11.5,
                Foreground = (Brush)Application.Current.Resources["BrushTextTertiary"]
            });
            return;
        }
        for (var i = 0; i < tracks.Count; i++)
        {
            try { LocalMusicList.Children.Add(BuildLocalRow(tracks[i], i + 1, i)); }
            catch (Exception ex) { NovaLink.Lumen.Services.AppLog.Warn("music", "建本地行失败：" + ex); return; }
        }
        // 只有第一次铺满时才逐行入场；之后增删曲目直接出结果，不重播动画。
        if (firstFill) NovaLink.Lumen.Controls.Motion.StaggerIn(LocalMusicList);
    }

    /// <summary>与在线音乐（BuildRow）完全一致的排版：序号 / 标题+副标题 / 右侧播放+移除。</summary>
    private Border BuildLocalRow(string path, int displayIndex, int index)
    {
        var row = new Border
        {
            Style = (Style)Application.Current.Resources["GlassRow"],
            Padding = new Thickness(14, 10, 14, 10),
        };
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        grid.Children.Add(new TextBlock
        {
            Text = displayIndex.ToString(),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)Application.Current.Resources["BrushTextTertiary"],
        });

        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock
        {
            Text = System.IO.Path.GetFileNameWithoutExtension(path),
            FontSize = 13.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = (Brush)Application.Current.Resources["BrushText"],
        });
        text.Children.Add(new TextBlock
        {
            Text = "本地文件 · " + KindOf(path),
            FontSize = 11.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = (Brush)Application.Current.Resources["BrushTextTertiary"],
        });
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        var play = new Button
        {
            Content = "播放",
            Height = 32,
            Padding = new Thickness(14, 0, 14, 0),
            Style = (Style)Application.Current.Resources["GhostButton"],
        };
        play.Click += (_, _) => ShellPage.Current?.Music.PlayIndex(index);
        Grid.SetColumn(play, 2);
        grid.Children.Add(play);

        var remove = new Button
        {
            Content = "移除",
            Height = 32,
            Padding = new Thickness(14, 0, 14, 0),
            Style = (Style)Application.Current.Resources["GhostButton"],
        };
        remove.Click += (_, _) =>
        {
            var list = LumenRuntime.Settings.Settings.MusicTracks;
            if (index >= 0 && index < list.Count) list.RemoveAt(index);
            LumenRuntime.Settings.Save();
            ShellPage.Current?.RefreshMusicTracks();
            SyncLocalMusic();
        };
        Grid.SetColumn(remove, 3);
        grid.Children.Add(remove);

        row.Child = grid;
        return row;
    }

    private static string KindOf(string path)
    {
        var ext = System.IO.Path.GetExtension(path).TrimStart('.').ToUpperInvariant();
        return string.IsNullOrEmpty(ext) ? "音频" : ext;
    }

    private async void ImportLocalMusic_Click(object sender, RoutedEventArgs e)
    {
        if (MainWindow.Current is null) return;
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.MusicLibrary };
            foreach (var ext in new[] { ".mp3", ".wav", ".flac", ".m4a", ".ogg", ".aac", ".wma" })
                picker.FileTypeFilter.Add(ext);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(MainWindow.Current));
            var files = await picker.PickMultipleFilesAsync();
            if (files is null || files.Count == 0) return;
            var list = LumenRuntime.Settings.Settings.MusicTracks;
            foreach (var file in files)
            {
                if (!list.Any(x => string.Equals(x, file.Path, StringComparison.OrdinalIgnoreCase)))
                    list.Add(file.Path);
            }
            LumenRuntime.Settings.Save();
            ShellPage.Current?.RefreshMusicTracks();
            if (ShellPage.Current is { } shell && shell.Music.HasTracks && !shell.Music.IsPlaying)
                shell.Music.PlayIndex(0);
            SyncLocalMusic();
        }
        catch (Exception ex)
        {
            NovaLink.Lumen.Services.AppLog.Warn("music", "导入音乐失败：" + ex.Message);
        }
    }

    private void ClearLocalMusic_Click(object sender, RoutedEventArgs e)
    {
        LumenRuntime.Settings.Settings.MusicTracks.Clear();
        LumenRuntime.Settings.Save();
        ShellPage.Current?.RefreshMusicTracks();
        SyncLocalMusic();
    }

    private void LocalMusicMode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_syncLocal || !_ready) return;
        if (LocalMusicMode.SelectedItem is not ComboBoxItem item || item.Tag is not string mode) return;
        LumenRuntime.Settings.Settings.MusicMode = mode;
        LumenRuntime.Settings.Save();
        ShellPage.Current?.Music.SetMode(mode);
        if (LocalMusicHint is not null)
            LocalMusicHint.Text = LumenRuntime.Settings.Settings.MusicTracks.Count + " 首 · "
                + NovaLink.Lumen.Controls.BackgroundMusicService.ModeLabel(mode);
    }

    private void LocalMusicVolume_Changed(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_syncLocal || !_ready) return;
        var volume = Math.Clamp(e.NewValue, 0, 1);
        LumenRuntime.Settings.Settings.MusicVolume = volume;
        LumenRuntime.Settings.Save();
        if (ShellPage.Current is { } shell) shell.Music.Volume = volume;
        if (LocalMusicVolumeText is not null)
            LocalMusicVolumeText.Text = (int)Math.Round(volume * 100) + "%";
    }

    private void LocalMusicRemember_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncLocal || !_ready) return;
        LumenRuntime.Settings.Settings.MusicRememberPosition = LocalMusicRemember.IsOn;
        LumenRuntime.Settings.Save();
    }

    private void LocalMusicAutoplay_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncLocal || !_ready) return;
        LumenRuntime.Settings.Settings.MusicAutoplay = LocalMusicAutoplay.IsOn;
        LumenRuntime.Settings.Save();
    }}
