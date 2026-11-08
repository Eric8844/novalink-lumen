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
    private Func<object, FrameworkElement>? _build;
    private bool _restorePending;
    private double _restoreOffset;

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
    /// </summary>
    public void SetItems(IEnumerable items, Func<object, FrameworkElement> build, bool preserveScroll = false)
    {
        _build = build;
        _repeater.ItemTemplate = new DelegateElementFactory(this);
        if (preserveScroll)
        {
            _restoreOffset = _scroll.VerticalOffset;
            _restorePending = true;
        }
        _repeater.ItemsSource = items;
    }

    public void Clear()
    {
        _repeater.ItemsSource = null;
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
            if (_owner._build is not null)
            {
                try { return _owner._build(args.Data); }
                catch { }
            }
            return new Grid();
        }

        // 不缓存元素：每次 realize 新建，回收时交给 GC。
        // 这样不需要为每种卡片写一套 Bind/重置逻辑，也不会把旧卡片的事件闭包留到下一次复用。
        public void RecycleElement(ElementFactoryRecycleArgs args) { }
    }
}
