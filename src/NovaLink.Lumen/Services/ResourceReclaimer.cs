using System;
using System.Threading;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using NovaLink.Lumen.Controls;

namespace NovaLink.Lumen.Services;

/// <summary>
/// 及时回收页面资源：Frame 只缓存当前页；页面离开时裁掉追加出来的卡片，
/// 并主动断开 Image.Source，避免旧 BitmapImage 跟着已离屏的视觉树一起被页面缓存拖住。
/// </summary>
internal static class ResourceReclaimer
{
    /// <summary>
    /// 导航帧不缓存任何页面，也不保留返回/前进历史，离开的页面不会被 Frame 钉住。
    /// 主界面的导航是平铺入口，不依赖 Alt+Left 回退。
    /// </summary>
    public static void ConfigureFrame(Frame frame)
    {
        if (frame is null) return;
        if (frame.CacheSize != 0) frame.CacheSize = 0;
        if (frame.IsNavigationStackEnabled) frame.IsNavigationStackEnabled = false;
    }

    /// <summary>
    /// 页面已经离开屏幕后调用：先断开图片引用，再清空页面内容树。
    /// 页面本身由 Frame 释放；把 Content 置空后，卡片、行、图片画笔和列表项也会立刻失去根引用。
    /// </summary>
    public static void ReclaimPage(FrameworkElement? page)
    {
        if (page is null) return;
        var total = PerfTrace.Begin();
        GlassPanes.Forget(page);
        var step = PerfTrace.Begin();
        ReleaseVirtualizedLists(page);
        PerfTrace.End("回收-清空虚拟化列表", step);
        step = PerfTrace.Begin();
        ReleaseImages(page);
        PerfTrace.End("回收-断开图片", step);
        step = PerfTrace.Begin();
        // Page 派生自 UserControl 而不是 ContentControl；只判 ContentControl 时这里永远不会执行，
        // 旧页面的整棵视觉树（卡片、图标、列表 realize 出来的行）会一直挂在 Page 上。
        if (page is UserControl userControl) userControl.Content = null;
        else if (page is ContentControl content) content.Content = null;
        PerfTrace.End("回收-摘除内容树", step);
        PerfTrace.End("回收-ReclaimPage 合计", total);
        RequestCollection();
    }

    private static int _collectionQueued;

    /// <summary>
    /// 合并同一轮导航里的回收请求，在 UI 队列空闲后触发一次非阻塞 GC；
    /// 不阻塞页面切换动画，但让刚断开的大批 BitmapImage/视觉树尽快真正释放。
    /// </summary>
    public static void RequestCollection()
    {
        if (Interlocked.Exchange(ref _collectionQueued, 1) != 0) return;
        var queue = DispatcherQueue.GetForCurrentThread();
        if (queue is null)
        {
            Interlocked.Exchange(ref _collectionQueued, 0);
            return;
        }
        var requested = PerfTrace.Begin();
        queue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            Interlocked.Exchange(ref _collectionQueued, 0);
            // 排队延迟 = 从导航结束到这条回调真正执行的时间，期间 UI 线程被别的东西占着。
            PerfTrace.End("强制GC-排队延迟", requested, 800);
            var collect = PerfTrace.Begin();
            // 必须在页面离开的调用栈返回之后再做完整回收：ReclaimPage 的 page 参数和
            // ContentFrame_Navigated 的 previous 局部变量还钉着这一页，当场 GC 收不掉它。
            // Forced 而不是 Optimized：后者只是给 GC 一个“可做可不做”的提示，实测页面会
            // 在堆里停留多轮，Native 图像句柄也跟着不释放。
            // 一次非阻塞全量回收请求：blocking:false 时 CLR 会尽量走后台 GC，标记/清扫在 GC 线程上
            // 并发进行，UI 线程只被短暂挂起。原来是 blocking:true + WaitForPendingFinalizers 跑两轮，
            // 每次换页都把 UI 线程按住几十毫秒——这正是换页/切页时帧时间被拖长的根源。
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: false, compacting: false);
            PerfTrace.End("强制GC-两轮全量回收", collect);
        });
    }

    /// <summary>
    /// 从 Panel 末尾保留 keep 个直接子元素，其余移除并释放其中的图片。
    /// 返回移除的子元素数量，便于调用方同步列表数据。
    /// </summary>
    public static int TrimPanel(Panel panel, int keep)
    {
        if (panel is null) return 0;
        var removed = 0;
        while (panel.Children.Count > Math.Max(0, keep))
        {
            var child = panel.Children[panel.Children.Count - 1];
            panel.Children.RemoveAt(panel.Children.Count - 1);
            ReleaseImages(child);
            removed++;
        }
        return removed;
    }

    /// <summary>递归清空虚拟化列表的数据源，让 ItemsRepeater 回收已 realize 的行。</summary>
    private static void ReleaseVirtualizedLists(DependencyObject? root)
    {
        if (root is null) return;
        if (root is VirtualizedList list) list.Clear();
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
            ReleaseVirtualizedLists(VisualTreeHelper.GetChild(root, i));
    }

    /// <summary>递归断开视觉树里的图片引用；BitmapImage 本身不可 Dispose，断引用后交给 GC 及时回收。</summary>
    public static void ReleaseImages(DependencyObject? root)
    {
        if (root is null) return;
        if (root is Image image) image.Source = null;
        if (root is PersonPicture person) person.ProfilePicture = null;
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
            ReleaseImages(VisualTreeHelper.GetChild(root, i));
    }

}
