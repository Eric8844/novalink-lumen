using System;
using System.Collections;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace NovaLink.Lumen.Controls;

/// <summary>
/// 轻量虚拟化列表：ScrollViewer + ItemsRepeater + 代码建项。
/// 页面不再把上百张卡片一次性塞进 StackPanel；ItemsRepeater 只创建视口里需要的元素。
/// 必须放在有有限高度的位置（Grid 的 * 行、或设置 MaxHeight），否则父级会给它无限高度，
/// ItemsRepeater 会把所有项都 realize 出来，等于没有虚拟化。
/// </summary>
public sealed class VirtualizedList : UserControl
{
    private readonly ScrollViewer _scroll;
    private readonly ItemsRepeater _repeater;
    private readonly DelegateElementFactory _factory;
    private Func<object, FrameworkElement>? _build;
    private Action<object, FrameworkElement>? _rebind;
    /// <summary>回收池：滚动进出视口的行壳留着重用，避免每次 realize 都重建十几个 XAML 元素。</summary>
    private readonly Stack<FrameworkElement> _pool = new();
    private bool _restorePending;
    private double _restoreOffset;
    /// <summary>换了数据源之后的第一批 realize：按顺序交错播放入场动画。</summary>
    private bool _entranceBurst;
    private int _entranceShown;

    public VirtualizedList()
    {
        _scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollMode = ScrollMode.Enabled,
            HorizontalScrollMode = ScrollMode.Disabled,
            Padding = new Thickness(0, 0, 8, 0),
            IsTabStop = false
        };
        _repeater = new ItemsRepeater
        {
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        // 增量把新 realize 的行交给透镜层；不要再让背景层周期性全树扫描。
        // 元素会进回收池复用，同一个 Border 反复进出视口，所以只用「prepare 时补登记」维护；
        // Clearing 时摘掉会在复用路径上把刚登记的行又删掉，表现为库页玻璃整页消失。
        _repeater.ElementPrepared += (_, args) => GlassPanes.NotePrepared(args.Element);
        // 模板只建一次：每次 SetItems 都换新模板会让 ItemsRepeater 丢掉已 realize 的行，
        // 切页签/刷新时整页重新构建，表现为一次 40~70ms 的布局卡顿。
        _factory = new DelegateElementFactory(this);
        _repeater.ItemTemplate = _factory;
        _scroll.Content = _repeater;
        Content = _scroll;
        SizeChanged += (_, _) => RestoreScrollIfNeeded();
        LayoutUpdated += (_, _) => RestoreScrollIfNeeded();
    }

    public ScrollViewer Scroll => _scroll;
    public ItemsRepeater Repeater => _repeater;

    /// <summary>纵向行列表；spacing 是行间距。</summary>
    public void UseStack(double spacing = 8)
    {
        _repeater.Layout = new StackLayout { Spacing = spacing };
    }

    /// <summary>等宽卡片网格；每个 item 是一张卡，列数由可用宽度和 minItemWidth 自动算。</summary>
    public void UseGrid(double minItemWidth, double minItemHeight, double rowSpacing = 14, double columnSpacing = 14)
    {
        _repeater.Layout = new UniformGridLayout
        {
            MinItemWidth = minItemWidth,
            MinItemHeight = minItemHeight,
            MinRowSpacing = rowSpacing,
            MinColumnSpacing = columnSpacing,
            ItemsStretch = UniformGridLayoutItemsStretch.Fill,
            ItemsJustification = UniformGridLayoutItemsJustification.Start,
            Orientation = Orientation.Horizontal
        };
    }

    /// <summary>
    /// 替换数据源。preserveScroll=true 时先记住滚动偏移，等新一轮布局完成后再恢复，
    /// 用于「加载更多」追加内容，避免列表跳回顶部。
    /// rebind 给出时，滚动中新 realize 的行优先从回收池里取旧壳，只换数据不重建视觉树
    /// （库页 58 行，建一行要十几个 XAML 元素，滚动时每帧 realize 两三行就是十几毫秒）。
    /// </summary>
    public void SetItems(IEnumerable items, Func<object, FrameworkElement> build, bool preserveScroll = false,
        Action<object, FrameworkElement>? rebind = null)
    {
        // 数据源和模板都没变就别重挂 ItemSource：重挂会让 ItemsRepeater 把已实现的行全部重建，
        // 表现就是"改了一个开关/刷了一次列表，整页行都闪一下重新入场"。
        if (!preserveScroll && ReferenceEquals(_repeater.ItemsSource, items) && ReferenceEquals(_build, build))
            return;
        var itemsWatch = System.Diagnostics.Stopwatch.StartNew();
        _build = build;
        _rebind = rebind;
        if (rebind is null) _pool.Clear();
        if (preserveScroll)
        {
            _restoreOffset = _scroll.VerticalOffset;
            _restorePending = true;
        }
        _repeater.ItemsSource = items;
        // 换源后第一批行按顺序交错入场；之后的 realize（滚动到新行）逐行单独淡入，不带偏移延迟。
        _entranceBurst = true;
        _entranceShown = 0;
        itemsWatch.Stop();
        if (itemsWatch.ElapsedMilliseconds >= 15)
            NovaLink.Lumen.Services.AppLog.Warn("list", "虚拟列表换源耗时 " + itemsWatch.ElapsedMilliseconds + " ms");
    }

    public void Clear()
    {
        // 只能清数据源；ItemsRepeater.ItemTemplate 直接置 null 会在界面线程抛
        // COMException/ArgumentException（0x8000FFFF），导致导航崩溃。
        _repeater.ItemsSource = null;
    }

    /// <summary>
    /// 只刷新已经实装到屏上的行（例如「全选」后的勾选状态），不重建元素、不重播入场。
    /// 走的是同一套 rebind，所以每个行壳自己负责把新状态画出来。
    /// </summary>
    public void RefreshRealized()
    {
        if (_rebind is null) return;
        var source = _repeater.ItemsSource;
        if (source is null) return;
        try
        {
            var view = _repeater.ItemsSourceView;
            if (view is null) return;
            for (var i = 0; i < view.Count; i++)
            {
                if (_repeater.TryGetElement(i) is not FrameworkElement element) continue;
                var data = view.GetAt(i);
                if (data is null) continue;
                try { _rebind(data, element); } catch { }
            }
        }
        catch (Exception ex)
        {
            NovaLink.Lumen.Services.AppLog.Warn("list", "刷新已实装行失败：" + ex.Message);
        }
    }

    private void RestoreScrollIfNeeded()
    {
        if (!_restorePending) return;
        _restorePending = false;
        var offset = _restoreOffset;
        DispatcherQueue.TryEnqueue(() =>
        {
            try { _scroll.ChangeView(null, offset, null, true); } catch { }
        });
    }

    private sealed class DelegateElementFactory : IElementFactory
    {
        private readonly VirtualizedList _owner;

        public DelegateElementFactory(VirtualizedList owner) => _owner = owner;

        public UIElement GetElement(ElementFactoryGetArgs args)
        {
            var buildWatch = PerfTrace.Begin();
            UIElement? element = null;
            if (_owner._rebind is not null && _owner._pool.Count > 0)
            {
                var reused = _owner._pool.Pop();
                try
                {
                    _owner._rebind(args.Data, reused);
                    element = reused;
                }
                catch
                {
                    // 复用失败就退回新建：宁可慢一点，也不要让列表里出现空白行。
                    element = null;
                }
            }
            if (element is null)
            {
                element = new Grid();
                if (_owner._build is not null)
                {
                    try { element = _owner._build(args.Data); }
                    catch { }
                }
                // 新建的行壳同样要走一遍绑定，否则第一次 realize 出来的是空行。
                if (_owner._rebind is not null && element is FrameworkElement fresh)
                {
                    try { _owner._rebind(args.Data, fresh); }
                    catch { }
                }
            }
            PerfTrace.End("虚拟化-建行", buildWatch, 2.0);
            if (element is FrameworkElement row)
            {
                // 建行时立刻把胶囊/圆角算好：等延后那次整页扫描会把「先圆再更圆」闪出来一遍。
                ThemeManager.ApplyCorner(row);
                // 第一屏：按顺序交错（0,40,80…）；滚动到新行时：每行各自淡入，不再叠加延迟。
                var stagger = _owner._entranceBurst ? _owner._entranceShown++ : 0;
                if (_owner._entranceShown >= 24) _owner._entranceBurst = false;
                Motion.RowEnter(row, stagger);
            }
            return element;
        }

        // 有 rebind 时把行壳放回池里复用；否则每次 realize 新建，回收交给 GC。
        public void RecycleElement(ElementFactoryRecycleArgs args)
        {
            if (_owner._rebind is null) return;
            if (args.Element is not FrameworkElement element) return;
            if (_owner._pool.Count >= 96) return;
            _owner._pool.Push(element);
        }
    }
}
