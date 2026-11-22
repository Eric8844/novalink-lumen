using System.Text.Json;
using System.Text.Json.Serialization;

namespace NovaLink.Lumen.Core.Models;

public sealed class AppSettings
{
    public int Schema { get; set; } = 1;
    public string GameRoot { get; set; } = "";
    public string JavaPath { get; set; } = "";
    public string JavaArgs { get; set; } = "";
    public int Memory { get; set; }
    public string MemoryMode { get; set; } = "auto";
    public bool MemoryOptimize { get; set; } = true;
    public int MinMemory { get; set; } = 512;
    public int Width { get; set; } = 1280;
    public int Height { get; set; } = 720;
    public bool Fullscreen { get; set; }
    public bool MinimizeOnLaunch { get; set; } = true;
    public bool ShowConsole { get; set; } = true;
    public string Language { get; set; } = "zh_cn";
    public bool AutoConfigGame { get; set; } = true;
    public bool DefaultIsolation { get; set; } = true;
    public string Theme { get; set; } = "dark";
    public string Accent { get; set; } = "aurora";
    public string BackgroundKind { get; set; } = "default";
    public string BackgroundPath { get; set; } = "";
    public double BackgroundScale { get; set; } = 1.0;
    public double BackgroundOffsetX { get; set; }
    public double BackgroundOffsetY { get; set; }
    public bool BackgroundVideoSound { get; set; }
    public double BackgroundDim { get; set; } = 0.42;
    /// <summary>卡片材质：solid=纯黑 / acrylic=亚克力 / frosted=磨砂 / clear=通透。</summary>
        public List<string> MusicTracks { get; set; } = [];
    public string MusicMode { get; set; } = "list";
    public double MusicVolume { get; set; } = 0.65;
    public bool MusicAutoplay { get; set; } = true;
    /// <summary>记住上次播放的曲目与进度；下次启动时直接接着放/接着停。</summary>
    public bool MusicRememberPosition { get; set; } = true;
    /// <summary>上次退出时选中的曲目序号（-1 表示没有）。</summary>
    public int MusicLastIndex { get; set; } = -1;
    /// <summary>上次退出时的播放位置（秒）。</summary>
    public double MusicLastPositionSeconds { get; set; }
    /// <summary>上次退出时是否正在播放；为 false 时下次启动只恢复位置、不自动播放。</summary>
    public bool MusicLastWasPlaying { get; set; }
    public string GlassQuality { get; set; } = "auto";
    /// <summary>
    /// 省内存模式：音乐侧车不常驻（离开音乐页就回收）、背景场景纹理减半、
    /// 图标缓存收紧到 64 张、切页后主动回收一次内存。牺牲一点流畅度换峰值内存。
    /// </summary>
    public bool MemorySaver { get; set; }
    public bool GlassMotion { get; set; } = true;
    /// <summary>设置里打开的调试浮层：帧率、CPU 占用、内存与慢操作。</summary>
    public bool ShowDebugOverlay { get; set; }

    /// <summary>按钮形状：false = 圆角矩形（默认），true = 胶囊（圆角取高的一半）。</summary>
    public bool PillButtons { get; set; }
    public bool AutoUpdate { get; set; } = true;
    public bool KeepLauncherOpen { get; set; } = true;
    public List<AccountRecord> Accounts { get; set; } = [];
    public string? SelectedAccountId { get; set; }
    public string? SelectedInstanceId { get; set; }
    public bool OnboardingDone { get; set; }
    public int DownloadConcurrency { get; set; } = 10;
    public int DownloadThreads { get; set; } = 6;
    public string DownloadSource { get; set; } = "auto";
    public Dictionary<string, InstanceMeta> InstanceMeta { get; set; } = [];
    public List<GameRootHistory> GameRootHistory { get; set; } = [];
    public List<string> RecentProjects { get; set; } = [];
    public string LastSeenVersion { get; set; } = "";

    /// <summary>实验性功能：启动器插件（默认关闭）。开启后才会加载插件、显示插件商店与插件设置页。</summary>
    public bool ExperimentalPlugins { get; set; }

    /// <summary>游戏内高性能优化：启动时注入高性能 JVM 参数、GC 与内存参数；崩溃后由启动器自动关闭并回退。</summary>
    public bool InGamePerformance { get; set; }

    /// <summary>高性能优化因游戏崩溃被自动关闭的次数（设置页用来提示「上次已自动回退」）。</summary>
    public int InGamePerformanceRollbacks { get; set; }

    /// <summary>最近一次自动回退的原因；空字符串表示从未回退过。</summary>
    public string InGamePerformanceRollbackReason { get; set; } = "";

    /// <summary>发现页「寻找服务器」里收藏 / 写过招募信息的服务器（本地保存，不上传）。</summary>
    public List<ServerBookmark> ServerBookmarks { get; set; } = [];

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}
