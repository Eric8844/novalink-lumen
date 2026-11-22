using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using NovaLink.Lumen.Controls;
using NovaLink.Lumen.Core.Models;
using NovaLink.Lumen.Services;
using NovaLink.Lumen.Services.Servers;
using NovaLink.Lumen.Views.Dialogs;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel.DataTransfer;

namespace NovaLink.Lumen.Views.Pages;

/// <summary>
/// 发现页的「服务器」分栏：公开服务器目录（minecraftservers.org）的卡片网格，
/// 加上局域网世界扫描与本地收藏（含招募信息）。
/// <para>
/// 目录只给名字、地址与在线人数，延迟和 MOTD 由 <see cref="ServerBrowserService"/> 对当前页实测后回填；
/// 所有失败都只变成卡片上的一行中文提示或底部的「重试」，绝不往 UI 线程抛异常。
/// </para>
/// </summary>
public sealed partial class DiscoverPage
{
    private const string ServerLogArea = "discover-servers";

    /// <summary>卡片网格的列数，和「寻找模组」保持一致的 3 列。</summary>
    private const int CatalogColumns = 3;

    private bool _serverMode;
    private bool _serverWired;
    private bool _serverLoaded;
    private bool _lanScanning;
    private CancellationTokenSource? _serverCts;
    private DispatcherTimer? _serverHintTimer;

    // ---- 目录（公开服务器）状态
    private readonly List<CatalogServer> _catalogItems = new();
    private readonly Dictionary<string, ServerStatus> _catalogStatus = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CatalogCardSlots> _catalogSlots = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _catalogPinging = new(StringComparer.OrdinalIgnoreCase);
    private string? _catalogQuery;
    private string _catalogType = "";
    private int _catalogPage;
    private bool _catalogHasMore = true;
    private bool _catalogLoading;
    private bool _serverTypesBuilt;
    private bool _serverTypesExpanded;
    private Button? _serverMoreButton;
    private readonly List<Button> _serverMoreChips = new();

    // ---- 局域网与收藏状态
    private readonly List<LanServer> _lanServers = new();
    private readonly Dictionary<string, ServerStatus> _lanStatus = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ServerStatus> _bookmarkStatus = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>卡片上需要随后台查询结果就地更新的几个控件。</summary>
    private sealed class CatalogCardSlots
    {
        public Border Pill = null!;
        public TextBlock PillText = null!;
        public TextBlock Meta = null!;
        public TextBlock Motd = null!;
        public Button Favorite = null!;
    }

    /// <summary>页面卸载后取消所有在飞的查询，避免回填已经没人看的控件。</summary>
    private CancellationToken ServerToken
    {
        get
        {
            _serverCts ??= new CancellationTokenSource();
            return _serverCts.Token;
        }
    }

    /// <summary>
    /// 在构造函数里补齐第三分段的联动：点「内容」/「启动器插件」时把服务器面板收起。
    /// 这两个按钮的 XAML 处理器（PluginStore 分栏）先执行，这里只是追加收尾，不改别人的文件。
    /// </summary>
    private void InitServerSegment()
    {
        if (_serverWired) return;
        _serverWired = true;

        SegContent.Click += (_, _) => LeaveServerSegment();
        SegPlugins.Click += (_, _) => LeaveServerSegment();

        Unloaded += (_, _) =>
        {
            _serverCts?.Cancel();
            _serverCts = null;
            _serverHintTimer?.Stop();
            _serverHintTimer = null;
        };
    }

    // ------------------------------------------------------------ 分段切换

    private async void SegServers_Click(object sender, RoutedEventArgs e) => await ShowServersAsync();

    private async Task ShowServersAsync()
    {
        _serverMode = true;
        ModrinthPanel.Visibility = Visibility.Collapsed;
        PluginStorePanel.Visibility = Visibility.Collapsed;
        ServersPanel.Visibility = Visibility.Visible;
        SegmentedSwitch.Select(SegBar, 2);
        FadeIn(ServersPanel);

        BuildServerTypeChips();
        RenderBookmarks();
        _ = RefreshBookmarkStatusAsync();

        if (_serverLoaded) return;
        _serverLoaded = true;
        await LoadCatalogAsync(reset: true);
    }

    /// <summary>收起服务器面板（点「内容」/「启动器插件」时由追加的监听调用）。</summary>
    private void LeaveServerSegment()
    {
        if (!_serverMode) return;
        _serverMode = false;
        ServersPanel.Visibility = Visibility.Collapsed;
    }

    // ------------------------------------------------------------ 类型 chips

    private void BuildServerTypeChips()
    {
        if (_serverTypesBuilt) return;
        _serverTypesBuilt = true;

        ServerTypeRow.Children.Clear();
        _serverMoreChips.Clear();

        foreach (var type in ServerCatalogTypes.Primary)
            ServerTypeRow.Children.Add(MakeTypeChip(type.Label, type.Slug, false));

        // 「更多类型」本身不是分类：点一下把剩下的分类展开/收起。
        _serverMoreButton = new Button
        {
            Content = "更多类型",
            Height = 32,
            Padding = new Thickness(15, 0, 15, 0),
            CornerRadius = new CornerRadius(9),
            FontSize = 11.5,
            BorderThickness = new Thickness(0),
            Background = Res("BrushFillSubtle"),
            Foreground = Res("BrushTextSecondary")
        };
        _serverMoreButton.Click += MoreTypes_Click;
        Motion.Hover(_serverMoreButton, 1.012f, 1.2f);
        ServerTypeRow.Children.Add(_serverMoreButton);

        foreach (var type in ServerCatalogTypes.More)
        {
            var chip = MakeTypeChip(type.Label, type.Slug, true);
            _serverMoreChips.Add(chip);
            ServerTypeRow.Children.Add(chip);
        }

        UpdateServerTypeChips();
    }

    private Button MakeTypeChip(string label, string slug, bool expandedOnly)
    {
        var chip = new Button
        {
            Content = label,
            Tag = slug,
            Height = 32,
            Padding = new Thickness(15, 0, 15, 0),
            CornerRadius = new CornerRadius(9),
            FontSize = 11.5,
            BorderThickness = new Thickness(0),
            Visibility = expandedOnly && !_serverTypesExpanded ? Visibility.Collapsed : Visibility.Visible
        };
        chip.Click += ServerType_Click;
        Motion.Hover(chip, 1.012f, 1.2f);
        return chip;
    }

    private void MoreTypes_Click(object sender, RoutedEventArgs e)
    {
        _serverTypesExpanded = !_serverTypesExpanded;
        foreach (var chip in _serverMoreChips)
            chip.Visibility = _serverTypesExpanded ? Visibility.Visible : Visibility.Collapsed;
        if (_serverMoreButton is not null)
            _serverMoreButton.Content = _serverTypesExpanded ? "收起类型" : "更多类型";
    }

    private void UpdateServerTypeChips()
    {
        foreach (var child in ServerTypeRow.Children)
        {
            if (child is not Button chip) continue;
            if (chip.Tag is null)
            {
                chip.Background = Res("BrushFillSubtle");
                chip.Foreground = Res("BrushTextSecondary");
                continue;
            }

            var active = string.Equals(chip.Tag.ToString() ?? "", _catalogType, StringComparison.OrdinalIgnoreCase);
            chip.Background = active ? Res("BrushSelected") : Res("BrushFillSubtle");
            chip.Foreground = active ? Res("BrushMint") : Res("BrushTextSecondary");
        }
    }

    private async void ServerType_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button chip) return;
        var slug = chip.Tag?.ToString() ?? "";
        if (string.Equals(slug, _catalogType, StringComparison.OrdinalIgnoreCase) &&
            string.IsNullOrEmpty(_catalogQuery))
            return;

        _catalogType = slug;
        _catalogQuery = null;
        if (!string.IsNullOrEmpty(ServerSearchBox.Text)) ServerSearchBox.Text = "";
        UpdateServerTypeChips();
        await LoadCatalogAsync(reset: true);
    }

    // ------------------------------------------------------------ 目录

    private async void ServerSearch_Click(object sender, RoutedEventArgs e) => await ApplyServerSearchAsync();

    private async void ServerSearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Enter) return;
        e.Handled = true;
        await ApplyServerSearchAsync();
    }

    private async Task ApplyServerSearchAsync()
    {
        var text = (ServerSearchBox.Text ?? "").Trim();
        _catalogQuery = text.Length == 0 ? null : text;
        await LoadCatalogAsync(reset: true);
    }

    private async void CatalogLoadMore_Click(object sender, RoutedEventArgs e) => await LoadCatalogAsync(reset: false);

    private async void CatalogRetry_Click(object sender, RoutedEventArgs e) => await LoadCatalogAsync(reset: true);

    private async Task LoadCatalogAsync(bool reset)
    {
        if (_catalogLoading) return;
        _catalogLoading = true;
        CatalogLoadMoreButton.IsEnabled = false;

        if (reset)
        {
            _catalogPage = 0;
            _catalogHasMore = true;
            _catalogItems.Clear();
            _catalogStatus.Clear();
            _catalogPinging.Clear();
            _catalogSlots.Clear();
            CatalogItemsPanel.Children.Clear();
            DispatcherQueue.TryEnqueue(() => Motion.StaggerIn(CatalogItemsPanel));
            CatalogEmptyPanel.Visibility = Visibility.Collapsed;
        }

        var page = reset ? 1 : _catalogPage + 1;
        var searching = !string.IsNullOrWhiteSpace(_catalogQuery);
        SetServerText(
            CatalogStatusText,
            reset
                ? (searching
                    ? "正在搜索「" + _catalogQuery + "」…"
                    : "正在读取服务器目录…（目录站点在国外，慢一点是正常的）")
                : "正在加载第 " + page + " 页…",
            true);

        try
        {
            var result = await ServerCatalogService.BrowseAsync(_catalogQuery, _catalogType, page, ServerToken);

            if (result.Error is not null)
            {
                SetServerText(CatalogStatusText, result.Error, true);
                if (_catalogItems.Count == 0) ShowCatalogEmpty(true, "服务器目录暂时打不开");
                UpdateCatalogFooter();
                return;
            }

            _catalogPage = page;
            _catalogHasMore = result.HasMore;

            var added = 0;
            foreach (var item in result.Items)
            {
                if (_catalogSlots.ContainsKey(item.Id)) continue;
                _catalogItems.Add(item);
                added++;
            }

            var fromRow = reset ? 0 : Math.Max(0, (_catalogItems.Count - added) / CatalogColumns);
            RenderCatalog(animate: true, fromRow: fromRow);

            if (_catalogItems.Count == 0)
            {
                ShowCatalogEmpty(true, searching ? "没有搜到匹配的服务器" : "这个分类下暂时没有服务器");
                SetServerText(
                    CatalogStatusText,
                    searching
                        ? "没有搜到「" + _catalogQuery + "」。换个关键词，或者回到「全部」看看。"
                        : "这个分类下暂时没有服务器，换一个分类试试。",
                    true);
            }
            else
            {
                ShowCatalogEmpty(false);
                SetServerText(CatalogStatusText,
                    "已从目录读到 " + _catalogItems.Count + " 台服务器，正在实测延迟与 MOTD…", true);
                _ = PingCatalogAsync();
            }

            UpdateCatalogFooter();
        }
        catch (OperationCanceledException)
        {
            // 页面已经离开，安静收尾。
        }
        catch (Exception ex)
        {
            AppLog.Warn(ServerLogArea, "读取服务器目录失败：" + ex.Message);
            SetServerText(CatalogStatusText, "读取服务器目录失败，请检查网络后点「重试」。", true);
            if (_catalogItems.Count == 0) ShowCatalogEmpty(true, "服务器目录暂时打不开");
            UpdateCatalogFooter();
        }
        finally
        {
            _catalogLoading = false;
            CatalogLoadMoreButton.IsEnabled = true;
        }
    }

    private void RenderCatalog(bool animate, int fromRow)
    {
        var rows = (_catalogItems.Count + CatalogColumns - 1) / CatalogColumns;
        for (var rowIndex = Math.Max(0, fromRow); rowIndex < rows; rowIndex++)
        {
            var row = new Grid { ColumnSpacing = 14, Height = 206 };
            for (var column = 0; column < CatalogColumns; column++)
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            for (var column = 0; column < CatalogColumns; column++)
            {
                var index = rowIndex * CatalogColumns + column;
                if (index >= _catalogItems.Count) break;
                var card = BuildCatalogCard(_catalogItems[index]);
                Grid.SetColumn(card, column);
                row.Children.Add(card);
            }

            if (rowIndex < CatalogItemsPanel.Children.Count)
            {
                CatalogItemsPanel.Children.RemoveAt(rowIndex);
                CatalogItemsPanel.Children.Insert(rowIndex, row);
            }
            else
            {
                CatalogItemsPanel.Children.Add(row);
            }

            if (!animate) continue;
            for (var i = 0; i < row.Children.Count; i++)
                if (row.Children[i] is FrameworkElement element) Motion.RowIn(element, rowIndex * CatalogColumns + i);
        }
        GlassPanes.RescanActive();
    }

    private Border BuildCatalogCard(CatalogServer item)
    {
        var card = new Border
        {
            Style = (Style)Application.Current.Resources["GlassCard"],
            Padding = new Thickness(16, 14, 16, 12)
        };
        GlassPanes.Watch(card);
        Motion.Hover(card, 1.008f, 2f);

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // 第一行：图标 + 名称/地址 + 状态药丸
        var head = new Grid { ColumnSpacing = 11 };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.Children.Add(BuildCatalogIcon(item));

        var titles = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        titles.Children.Add(new TextBlock
        {
            Text = item.Name,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = Res("BrushText"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1
        });
        titles.Children.Add(new TextBlock
        {
            Text = item.Address,
            FontSize = 10.5,
            Foreground = Res("BrushTextTertiary"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1
        });
        Grid.SetColumn(titles, 1);
        head.Children.Add(titles);

        var pill = BuildServerPill(item.Online ? "目录 · 在线" : "目录 · 离线", Res("BrushTextSecondary"));
        Grid.SetColumn(pill, 2);
        head.Children.Add(pill);
        var pillText = pill.Child as TextBlock ?? new TextBlock();
        root.Children.Add(head);

        // 第二行：在线人数 + 延迟
        var meta = new TextBlock
        {
            Text = "在线 " + item.Players + " / " + item.MaxPlayers + " · 延迟查询中…",
            FontSize = 11,
            Margin = new Thickness(0, 10, 0, 0),
            Foreground = Res("BrushTextSecondary"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1
        };
        Grid.SetRow(meta, 1);
        root.Children.Add(meta);

        // 第三行：MOTD（目录没有，等实测回填）
        var motd = new TextBlock
        {
            Text = "正在向服务器查询 MOTD…",
            FontSize = 11.5,
            LineHeight = 17,
            Margin = new Thickness(0, 8, 0, 0),
            Foreground = Res("BrushTextSecondary"),
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Top
        };
        Grid.SetRow(motd, 2);
        root.Children.Add(motd);

        // 第四行：来源 + 详情/收藏
        var foot = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        foot.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        foot.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        foot.Children.Add(new TextBlock
        {
            Text = "公开目录 · minecraftservers.org",
            FontSize = 10,
            Foreground = Res("BrushTextTertiary"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1
        });

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var detail = CardButton("详情", primary: false);
        detail.Click += async (_, _) => await ShowCatalogDetailAsync(item);
        actions.Children.Add(detail);
        var favorite = CardButton(FindBookmark(AddressOf(item)) is null ? "收藏" : "已收藏", primary: false);
        favorite.Click += (_, _) => ToggleBookmark(AddressOf(item), item.Name, _catalogStatus.TryGetValue(item.Id, out var s) ? s : null);
        actions.Children.Add(favorite);
        Grid.SetColumn(actions, 1);
        foot.Children.Add(actions);
        Grid.SetRow(foot, 3);
        root.Children.Add(foot);

        card.Child = root;

        _catalogSlots[item.Id] = new CatalogCardSlots
        {
            Pill = pill,
            PillText = pillText,
            Meta = meta,
            Motd = motd,
            Favorite = favorite
        };
        ApplyCatalogCard(item);
        return card;
    }

    private static Border BuildCatalogIcon(CatalogServer item)
    {
        var holder = new Border
        {
            Width = 44,
            Height = 44,
            CornerRadius = new CornerRadius(22),
            Background = Res("BrushFillSoft"),
            BorderBrush = Res("BrushBorderSubtle"),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Top
        };

        var stack = new Grid();
        stack.Children.Add(new TextBlock
        {
            Text = Initial(item.Name),
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Foreground = Res("BrushTextSecondary"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        });

        if (!string.IsNullOrWhiteSpace(item.IconUrl) &&
            Uri.TryCreate(item.IconUrl, UriKind.Absolute, out var iconUri))
        {
            var image = new Image { Stretch = Stretch.UniformToFill };
            image.Source = new BitmapImage { UriSource = iconUri };
            // 图标站点偶尔 404：失败就露出下面的首字母，不留白框。
            image.ImageFailed += (_, _) => image.Visibility = Visibility.Collapsed;
            stack.Children.Add(image);
        }

        holder.Child = stack;
        return holder;
    }

    /// <summary>把一台目录服务器的状态画到卡片上（没有状态时显示「目录数据」）。</summary>
    private void ApplyCatalogCard(CatalogServer item)
    {
        if (!_catalogSlots.TryGetValue(item.Id, out var slots)) return;
        _catalogStatus.TryGetValue(item.Id, out var status);

        if (status is null)
        {
            slots.Pill.Background = Res("BrushFillSubtle");
            slots.PillText.Text = item.Online ? "目录 · 在线" : "目录 · 离线";
            slots.PillText.Foreground = item.Online ? Res("BrushTextSecondary") : Res("BrushTextTertiary");
            slots.Meta.Text = "在线 " + item.Players + " / " + item.MaxPlayers + " · 延迟查询中…";
            slots.Motd.Text = "正在向服务器查询 MOTD…";
        }
        else if (status.IsOnline)
        {
            slots.Pill.Background = Res("BrushFillSubtle");
            slots.PillText.Text = "在线";
            slots.PillText.Foreground = Res("BrushAccent");
            slots.Meta.Text = "在线 " + status.PlayersText + " · 延迟 " + status.LatencyText;
            slots.Motd.Text = string.IsNullOrWhiteSpace(status.Motd) ? "这台服务器没有公开 MOTD。" : status.Motd;
        }
        else
        {
            slots.Pill.Background = Res("BrushFillSubtle");
            slots.PillText.Text = status.StateText;
            slots.PillText.Foreground = status.State == ServerPingState.Timeout
                ? Res("BrushWarn")
                : Res("BrushDanger");
            slots.Meta.Text = "目录记录在线 " + item.Players + " / " + item.MaxPlayers;
            slots.Motd.Text = status.State == ServerPingState.Timeout
                ? "这次没连上服务器：它可能正在维护，或者你的网络无法直连。"
                : "服务器当前离线，目录里的数字可能已经过时。";
        }

        slots.Favorite.Content = FindBookmark(AddressOf(item)) is null ? "收藏" : "已收藏";
    }

    private void RefreshFavoriteButtons()
    {
        foreach (var pair in _catalogSlots)
        {
            var server = _catalogItems.FirstOrDefault(x => string.Equals(x.Id, pair.Key, StringComparison.Ordinal));
            if (server is null) continue;
            pair.Value.Favorite.Content = FindBookmark(AddressOf(server)) is null ? "收藏" : "已收藏";
        }
    }

    /// <summary>对还没查过的目录服务器补一次延迟与 MOTD；一台失败不影响其它台。</summary>
    private async Task PingCatalogAsync()
    {
        try
        {
            var pending = _catalogItems
                .Where(x => !_catalogStatus.ContainsKey(x.Id) && _catalogPinging.Add(x.Id))
                .ToList();
            if (pending.Count == 0) return;

            var statuses = await ServerBrowserService.Shared.PingManyAsync(
                pending.Select(AddressOf), 4000, ServerToken);

            for (var i = 0; i < pending.Count && i < statuses.Count; i++)
            {
                _catalogStatus[pending[i].Id] = statuses[i];
                ApplyCatalogCard(pending[i]);
            }

            var online = _catalogStatus.Values.Count(x => x.IsOnline);
            if (_catalogItems.Count > 0 && !string.IsNullOrWhiteSpace(CatalogStatusText.Text) &&
                CatalogStatusText.Text.Contains("正在实测"))
            {
                SetServerText(CatalogStatusText,
                    "已加载 " + _catalogItems.Count + " 台服务器，其中 " + online + " 台现在在线。", true);
            }

            UpdateCatalogFooter();
        }
        catch (OperationCanceledException)
        {
            // 页面已经离开。
        }
        catch (Exception ex)
        {
            AppLog.Warn(ServerLogArea, "实测目录服务器状态失败：" + ex.Message);
        }
    }

    private async Task ShowCatalogDetailAsync(CatalogServer item)
    {
        _catalogStatus.TryGetValue(item.Id, out var status);
        await ShowServerDetailAsync(item.Name, "来自公开的服务器目录。", AddressOf(item), status);
    }

    private void UpdateCatalogFooter()
    {
        var scope = _catalogQuery is null
            ? TypeLabel(_catalogType)
            : "搜索「" + _catalogQuery + "」";
        CatalogFooterText.Text = _catalogItems.Count == 0
            ? ""
            : "已显示 " + _catalogItems.Count + " 台 · " + scope + " · 第 " + Math.Max(1, _catalogPage) + " 页";

        CatalogLoadMoreButton.Visibility = _catalogHasMore && _catalogItems.Count > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        CatalogEndText.Visibility = !_catalogHasMore && _catalogItems.Count > 0
            ? Visibility.Visible
            : Visibility.Collapsed;

        ServerCountText.Text = _catalogItems.Count == 0
            ? "正在读取服务器目录"
            : "已加载 " + _catalogItems.Count + " 台";
    }

    private void ShowCatalogEmpty(bool visible, string? message = null)
    {
        if (!string.IsNullOrWhiteSpace(message)) CatalogEmptyText.Text = message;
        CatalogEmptyPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    // ------------------------------------------------------------ 局域网扫描

    private async void LanScan_Click(object sender, RoutedEventArgs e) => await ScanLanAsync();

    private async Task ScanLanAsync()
    {
        if (_lanScanning) return;
        _lanScanning = true;
        LanScanButton.IsEnabled = false;
        SetServerText(LanStatusText, "正在扫描局域网…（最多等 4 秒）", true);

        try
        {
            var found = await ServerBrowserService.Shared.DiscoverLanAsync(4000, ServerToken);
            _lanServers.Clear();
            _lanServers.AddRange(found);
            _lanStatus.Clear();
            RenderLan();

            if (found.Count == 0)
            {
                SetServerText(LanStatusText, "没有发现局域网世界。确认已在游戏里「对局域网开放」，并且两台设备在同一个网络里。", true);
                return;
            }

            SetServerText(LanStatusText, "发现 " + found.Count + " 个局域网世界，正在查询状态…", true);
            var statuses = await ServerBrowserService.Shared.PingManyAsync(
                found.Select(x => x.Address), 3000, ServerToken);
            for (var i = 0; i < found.Count && i < statuses.Count; i++)
                _lanStatus[found[i].Address.Key] = statuses[i];
            RenderLan();

            var online = statuses.Count(x => x.IsOnline);
            SetServerText(LanStatusText, online > 0
                ? "发现 " + found.Count + " 个局域网世界，其中 " + online + " 个状态已就绪。"
                : "发现 " + found.Count + " 个局域网世界，但状态查询都没成功，可能刚刚关闭了。", true);
        }
        catch (OperationCanceledException)
        {
            SetServerText(LanStatusText, "扫描已取消。", true);
        }
        catch (Exception ex)
        {
            AppLog.Warn(ServerLogArea, "局域网扫描失败：" + ex.Message);
            SetServerText(LanStatusText, "扫描失败，请稍后再试。", true);
        }
        finally
        {
            _lanScanning = false;
            LanScanButton.IsEnabled = true;
        }
    }

    private void RenderLan()
    {
        LanItemsPanel.Children.Clear();
        DispatcherQueue.TryEnqueue(() => Motion.StaggerIn(LanItemsPanel));
        var index = 0;
        foreach (var server in _lanServers)
        {
            _lanStatus.TryGetValue(server.Address.Key, out var status);
            var row = BuildLanRow(server, status ?? server.Status);
            Motion.RowIn(row, index++);
            LanItemsPanel.Children.Add(row);
        }
        LanEmptyText.Visibility = _lanServers.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private Border BuildLanRow(LanServer server, ServerStatus? status)
    {
        var row = new Border
        {
            Background = Res("BrushFillSubtle"),
            BorderBrush = Res("BrushBorderSubtle"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(14, 10, 14, 10)
        };
        GlassPanes.Watch(row);
        Motion.Hover(row, 1.004f, 1.2f);

        var grid = new Grid { ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var texts = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        texts.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(server.Motd) ? server.Address.Display : server.Motd,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = Res("BrushText"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1
        });
        texts.Children.Add(new TextBlock
        {
            Text = server.Address.Display + " · 局域网",
            FontSize = 10.5,
            Foreground = Res("BrushTextTertiary"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1
        });
        grid.Children.Add(texts);

        var pill = BuildServerPill(status is null ? "未查询" : status.StateText, ServerStateBrush(status));
        Grid.SetColumn(pill, 1);
        grid.Children.Add(pill);

        var detail = CardButton("详情", primary: false);
        detail.Click += async (_, _) => await ShowServerDetailAsync(
            string.IsNullOrWhiteSpace(server.Motd) ? "局域网世界" : server.Motd,
            "来自局域网广播的世界。",
            server.Address,
            status ?? server.Status);
        Grid.SetColumn(detail, 2);
        grid.Children.Add(detail);

        row.Child = grid;
        return row;
    }

    // ------------------------------------------------------------ 收藏

    private static List<ServerBookmark> BookmarkList => LumenRuntime.Settings.Settings.ServerBookmarks;

    private static ServerBookmark? FindBookmark(ServerAddress address)
    {
        foreach (var bookmark in BookmarkList)
        {
            if (string.Equals(bookmark.Id, address.Key, StringComparison.OrdinalIgnoreCase)) return bookmark;
        }
        return null;
    }

    private void RenderBookmarks()
    {
        BookmarksPanel.Children.Clear();
        DispatcherQueue.TryEnqueue(() => Motion.StaggerIn(BookmarksPanel));
        var list = BookmarkList;
        BookmarksEmptyText.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        var index = 0;
        foreach (var bookmark in list.OrderByDescending(x => x.AddedAt).Take(30))
        {
            var address = BookmarkAddress(bookmark);
            _bookmarkStatus.TryGetValue(address.Key, out var status);
            var row = BuildBookmarkRow(bookmark, address, status);
            Motion.RowIn(row, index++);
            BookmarksPanel.Children.Add(row);
        }
    }

    private Border BuildBookmarkRow(ServerBookmark bookmark, ServerAddress address, ServerStatus? status)
    {
        var row = new Border
        {
            Background = Res("BrushFillSubtle"),
            BorderBrush = Res("BrushBorderSubtle"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(12, 9, 12, 9)
        };
        GlassPanes.Watch(row);
        Motion.Hover(row, 1.004f, 1.2f);

        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var texts = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        texts.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(bookmark.Name) ? address.Display : bookmark.Name,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = Res("BrushText"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1
        });
        var hint = address.Display;
        if (!string.IsNullOrWhiteSpace(bookmark.Recruit)) hint += " · 招募：" + bookmark.Recruit;
        texts.Children.Add(new TextBlock
        {
            Text = hint,
            FontSize = 10.5,
            Foreground = Res("BrushTextTertiary"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 2,
            TextWrapping = TextWrapping.Wrap
        });
        grid.Children.Add(texts);

        var pill = BuildServerPill(status is null ? "未查询" : status.StateText, ServerStateBrush(status));
        Grid.SetColumn(pill, 1);
        grid.Children.Add(pill);

        var detail = CardButton("详情", primary: false);
        detail.Click += async (_, _) => await ShowServerDetailAsync(
            string.IsNullOrWhiteSpace(bookmark.Name) ? address.Display : bookmark.Name,
            "我的收藏",
            address,
            status);
        Grid.SetColumn(detail, 2);
        grid.Children.Add(detail);

        row.Child = grid;
        return row;
    }

    /// <summary>给还没有状态的收藏补一次查询；失败保持「未查询」，不打扰用户。</summary>
    private async Task RefreshBookmarkStatusAsync()
    {
        var pending = BookmarkList
            .Select(BookmarkAddress)
            .Where(x => !string.IsNullOrWhiteSpace(x.Host) && !_bookmarkStatus.ContainsKey(x.Key))
            .Take(20)
            .ToList();
        if (pending.Count == 0) return;

        try
        {
            var statuses = await ServerBrowserService.Shared.PingManyAsync(pending, 3500, ServerToken);
            for (var i = 0; i < pending.Count && i < statuses.Count; i++)
                _bookmarkStatus[pending[i].Key] = statuses[i];
            RenderBookmarks();
        }
        catch (OperationCanceledException)
        {
            // 页面已经离开，不用处理。
        }
        catch (Exception ex)
        {
            AppLog.Warn(ServerLogArea, "刷新收藏服务器状态失败：" + ex.Message);
        }
    }

    private void ToggleBookmark(ServerAddress address, string name, ServerStatus? status)
    {
        var existing = FindBookmark(address);
        if (existing is null)
        {
            SaveBookmark(address, name, status, "");
            ShowServerHint("已收藏「" + DisplayName(name, address) + "」。");
            return;
        }

        _bookmarkStatus.Remove(address.Key);
        BookmarkList.Remove(existing);
        SaveBookmarkList();
        ShowServerHint("已取消收藏「" + DisplayName(name, address) + "」。");
    }

    private void SaveBookmark(ServerAddress address, string name, ServerStatus? status, string? recruit)
    {
        var existing = FindBookmark(address);
        var trimmed = (recruit ?? "").Trim();
        if (existing is null)
        {
            BookmarkList.Add(new ServerBookmark
            {
                Id = address.Key,
                Name = string.IsNullOrWhiteSpace(name) ? address.Host : name.Trim(),
                Host = address.Host,
                Port = address.Port,
                Recruit = trimmed,
                Group = "收藏",
                AddedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            });
            ShowServerHint("已收藏「" + DisplayName(name, address) + "」。");
        }
        else
        {
            existing.Recruit = trimmed;
            ShowServerHint("已保存「" + DisplayName(name, address) + "」的收藏信息。");
        }

        if (status is not null) _bookmarkStatus[address.Key] = status;
        SaveBookmarkList();
    }

    private void SaveBookmarkList()
    {
        try
        {
            LumenRuntime.Settings.Save();
        }
        catch (Exception ex)
        {
            AppLog.Warn(ServerLogArea, "保存服务器收藏失败：" + ex.Message);
        }
        RenderBookmarks();
        RenderLan();
        RefreshFavoriteButtons();
    }

    // ------------------------------------------------------------ 详情弹窗

    private async Task ShowServerDetailAsync(string name, string tagline, ServerAddress address, ServerStatus? status)
    {
        try
        {
            if (status is null)
            {
                ShowServerHint("正在查询 " + address.Display + " 的状态…");
                status = await ServerBrowserService.Shared.PingAsync(address, 4000, ServerToken);
            }

            var modal = GlassModal.Show(string.IsNullOrWhiteSpace(name) ? address.Host : name, address.Display, 580);
            modal.Body.Spacing = 12;

            AddDetailLine(modal.Body, "状态", status.IsOnline
                ? status.StateText + " · 延迟 " + status.LatencyText
                : status.StateText + "（服务器可能维护，或者网络无法直连）");
            AddDetailLine(modal.Body, "版本", string.IsNullOrWhiteSpace(status.Version) ? "未知" : status.Version);
            AddDetailLine(modal.Body, "在线人数", status.PlayersText);
            AddDetailLine(modal.Body, "简介", string.IsNullOrWhiteSpace(status.Motd) ? tagline : status.Motd);

            var players = status.Players;
            var samples = players is { Count: > 0 } ? string.Join("、", players) : "没有公开玩家样本";
            AddDetailLine(modal.Body, "玩家样本", samples);

            var queryResult = new TextBlock
            {
                FontSize = 11,
                Foreground = ThemeManager.BrushTextTertiary,
                TextWrapping = TextWrapping.Wrap,
                Visibility = Visibility.Collapsed
            };

            var copyButton = CardButton("复制 IP", primary: false);
            copyButton.Click += (_, _) => CopyServerAddress(address, copyButton);

            var queryButton = CardButton("查询完整玩家列表", primary: false);
            queryButton.Click += async (_, _) =>
            {
                queryButton.IsEnabled = false;
                queryResult.Text = "正在向服务器查询完整玩家列表…";
                queryResult.Visibility = Visibility.Visible;
                try
                {
                    var fullPlayers = await ServerBrowserService.Shared.QueryPlayersAsync(address, 3000, ServerToken);
                    queryResult.Text = fullPlayers is { Count: > 0 }
                        ? "完整玩家列表：" + string.Join("、", fullPlayers)
                        : "这个服务器没有开启 Query 查询，或者当前没有玩家在线，只能看到样本列表。";
                }
                catch (Exception ex)
                {
                    AppLog.Warn(ServerLogArea, "Query 查询玩家失败：" + ex.Message);
                    queryResult.Text = "查询失败，请稍后再试。";
                }
                finally
                {
                    queryButton.IsEnabled = true;
                }
            };

            var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            tools.Children.Add(queryButton);
            tools.Children.Add(copyButton);
            modal.Body.Children.Add(tools);
            modal.Body.Children.Add(queryResult);

            modal.Body.Children.Add(new TextBlock
            {
                Text = "招募信息 / 备注（只保存在本机，不会上传）",
                FontSize = 11.5,
                Foreground = ThemeManager.BrushTextTertiary,
                Margin = new Thickness(0, 4, 0, 0)
            });

            var bookmark = FindBookmark(address);
            var recruitBox = new TextBox
            {
                Style = (Style)Application.Current.Resources["FieldBox"],
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                Height = 96,
                PlaceholderText = "例如：招 5 名建筑师、开荒中、周末晚上开服、交流群……",
                Text = bookmark?.Recruit ?? ""
            };
            modal.Body.Children.Add(recruitBox);

            modal.PrimaryText = "保存并收藏";
            modal.SecondaryText = "取消";
            modal.SecondaryInvoked = () =>
            {
                modal.Close();
                return Task.CompletedTask;
            };
            modal.PrimaryInvoked = () =>
            {
                SaveBookmark(address, name, status, recruitBox.Text);
                modal.Close();
                return Task.CompletedTask;
            };

            await modal.WaitAsync();
        }
        catch (OperationCanceledException)
        {
            // 页面已离开，弹窗内容不再回填。
        }
        catch (Exception ex)
        {
            AppLog.Warn(ServerLogArea, "打开服务器详情失败：" + ex.Message);
            await MessageDialog.ShowAsync(XamlRoot, "打开服务器详情失败", "请稍后再试一次。");
        }
    }

    private static void AddDetailLine(StackPanel body, string label, string value)
    {
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        row.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 11.5,
            Foreground = ThemeManager.BrushTextTertiary,
            VerticalAlignment = VerticalAlignment.Top
        });

        var text = new TextBlock
        {
            Text = value,
            FontSize = 11.5,
            Foreground = ThemeManager.BrushTextSecondary,
            TextWrapping = TextWrapping.Wrap
        };
        Grid.SetColumn(text, 1);
        row.Children.Add(text);

        body.Children.Add(row);
    }

    private void CopyServerAddress(ServerAddress address, Button button)
    {
        try
        {
            var package = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
            package.SetText(address.Display);
            Clipboard.SetContent(package);

            button.Content = "已复制";
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.4) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                button.Content = "复制 IP";
            };
            timer.Start();
        }
        catch (Exception ex)
        {
            AppLog.Warn(ServerLogArea, "复制服务器地址失败：" + ex.Message);
            ShowServerHint("复制失败，可以手动选中地址复制。");
        }
    }

    // ------------------------------------------------------------ 小工具

    private static ServerAddress AddressOf(CatalogServer item)
        => ServerAddress.TryParse(item.Address, out var parsed)
            ? parsed
            : new ServerAddress(item.Address, ServerAddress.DefaultPort);

    private static ServerAddress BookmarkAddress(ServerBookmark bookmark)
        => new(
            string.IsNullOrWhiteSpace(bookmark.Host) ? bookmark.Id : bookmark.Host,
            bookmark.Port <= 0 ? ServerAddress.DefaultPort : bookmark.Port);

    private static string Initial(string name)
    {
        var trimmed = (name ?? "").Trim();
        return trimmed.Length == 0 ? "?" : trimmed[..1].ToUpperInvariant();
    }

    private static string DisplayName(string name, ServerAddress address)
        => string.IsNullOrWhiteSpace(name) ? address.Display : name.Trim();

    private static string TypeLabel(string slug)
    {
        if (string.IsNullOrEmpty(slug)) return "全部服务器";
        foreach (var type in ServerCatalogTypes.Primary)
            if (string.Equals(type.Slug, slug, StringComparison.OrdinalIgnoreCase)) return type.Label;
        foreach (var type in ServerCatalogTypes.More)
            if (string.Equals(type.Slug, slug, StringComparison.OrdinalIgnoreCase)) return type.Label;
        return slug;
    }

    private static Border BuildServerPill(string text, Brush foreground) => new()
    {
        Style = (Style)Application.Current.Resources["Pill"],
        VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock
        {
            Text = text,
            FontSize = 10,
            Foreground = foreground,
            VerticalAlignment = VerticalAlignment.Center
        }
    };

    private static Button CardButton(string text, bool primary)
    {
        var button = new Button
        {
            Content = text,
            Height = 30,
            Padding = new Thickness(14, 0, 14, 0),
            FontSize = 11.5,
            CornerRadius = new CornerRadius(9),
            Style = (Style)Application.Current.Resources[primary ? "AccentButton" : "GhostButton"]
        };
        Motion.Hover(button, 1.03f, 1.2f);
        return button;
    }

    private static Brush ServerStateBrush(ServerStatus? status)
    {
        if (status is null) return ThemeManager.BrushTextTertiary;
        if (status.IsOnline)
        {
            return status.LatencyMs is int latency && latency <= 120
                ? ThemeManager.BrushAccent
                : ThemeManager.BrushTextSecondary;
        }
        return status.State == ServerPingState.Timeout
            ? ThemeManager.Brush("BrushWarn", ThemeManager.TextSecondary)
            : ThemeManager.BrushDanger;
    }

    private static void SetServerText(TextBlock block, string text, bool visible)
    {
        block.Text = text;
        block.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowServerHint(string text)
    {
        ServerHintText.Text = text;
        ServerHintText.Visibility = Visibility.Visible;

        _serverHintTimer?.Stop();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.6) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (ReferenceEquals(_serverHintTimer, timer))
                ServerHintText.Visibility = Visibility.Collapsed;
        };
        _serverHintTimer = timer;
        timer.Start();
    }
}
