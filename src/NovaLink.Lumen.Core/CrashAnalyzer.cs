using System.Text.RegularExpressions;

namespace NovaLink.Lumen.Core;

public sealed record CrashDiagnosis(string Title, string Detail, string Suggestion);

public static class CrashAnalyzer
{
    public static CrashDiagnosis? Analyze(string log, int? exitCode = null)
    {
        // 启动器自己写进日志的行（以 [Lumen] 开头）里会出现「OpenGL」等词（例如性能模式回退记录），
        // 参与匹配会让正常退出被误判成显卡错误，所以先剔除再分析。
        var raw = log ?? "";
        var text = raw.Contains("[Lumen]", StringComparison.Ordinal)
            ? string.Join('\n', raw.Split('\n').Where(line =>
                !line.Contains("[Lumen]", StringComparison.OrdinalIgnoreCase)))
            : raw;
        if (Regex.IsMatch(text, "OutOfMemoryError|Java heap space", RegexOptions.IgnoreCase))
            return new("内存不足", "游戏在启动或加载世界时耗尽了 Java 堆内存。", "在版本设置中提高内存，或减少同时加载的模组。");
        if (Regex.IsMatch(text, "StackOverflowError|stack overflow", RegexOptions.IgnoreCase))
            return new("栈溢出", "游戏线程的调用栈溢出，通常由模组递归调用或过深的合成/渲染逻辑引起。", "移出最近添加的模组，或降低渲染距离后重试。");
        if (Regex.IsMatch(text, "UnsupportedClassVersionError", RegexOptions.IgnoreCase))
            return new("Java 版本不匹配", "当前 Java 版本低于该 Minecraft 或模组要求。", "在设置中切换到 Java 21 或更高版本。");
        if (Regex.IsMatch(text, "Missing or unsupported mandatory dependencies|ModResolutionException|Incompatible mod set", RegexOptions.IgnoreCase))
            return new("模组依赖不完整", "缺少前置模组，或模组之间版本不兼容。", "检查缺失依赖，或暂时移出最近添加的模组。");
        if (Regex.IsMatch(text, "Failed to locate library|Failed to load a library|UnsatisfiedLinkError|Could not initialize class org[.]lwjgl", RegexOptions.IgnoreCase))
            return new("本地运行库缺失", "游戏启动时没有找到 LWJGL 等原生库，和模组兼容性无关。", "重新启动一次让启动器补全原生库；仍然失败时检查 Java 架构是否为 64 位。");
        if (Regex.IsMatch(text, "NoSuchMethodError|NoClassDefFoundError|ClassNotFoundException", RegexOptions.IgnoreCase))
            return new("模组与游戏版本不兼容", "某个模组调用了当前版本不存在的类或方法。", "确认模组支持当前 Minecraft 与加载器版本。");
        // 只匹配「真的建不出图形窗口」的写法。以前这里直接匹配 OpenGL 三个字母，
        // 而正常日志里也有 “OpenGL 4.6.0 / OpenGL info” 这种行，退出游戏时就会被误报成显卡错误。
        if (Regex.IsMatch(text,
                "Pixel format not accelerated|GLFW error 65542|GLFW error 65539|Failed to create GLFW window|Couldn't set pixel format|OpenGL (?:error|ERROR|failure|Failure)|GL_INVALID_OPERATION",
                RegexOptions.IgnoreCase))
            return new("显卡驱动或 OpenGL 不可用", "游戏无法创建图形窗口。", "更新显卡驱动，或在远程桌面/虚拟机中使用软渲染。");
        if (Regex.IsMatch(text, "ConnectException|Connection refused|UnknownHostException|SocketTimeoutException|Failed to connect", RegexOptions.IgnoreCase))
            return new("网络连接失败", "游戏或登录服务无法连接到服务器。", "检查网络、代理与 DNS；使用代理时确认游戏进程也走代理，然后重试。");
        if (Regex.IsMatch(text, "AuthenticationException|InvalidCredentialsException|Failed to authenticate|Invalid session|401 Unauthorized|invalid_grant", RegexOptions.IgnoreCase))
            return new("登录验证失败", "登录令牌已失效，或账号验证没有通过。", "在账户页重新登录后再启动游戏。");
        if (Regex.IsMatch(text, "No space left on device|There is not enough space|not enough space on the disk", RegexOptions.IgnoreCase))
            return new("磁盘空间不足", "游戏或启动器在写入文件时磁盘空间不够。", "清理系统盘或游戏所在磁盘的空间后重试。");
        if (Regex.IsMatch(text, "Failed to download|Failed to write|Access is denied|Access denied|拒绝访问", RegexOptions.IgnoreCase))
            return new("文件读写失败", "下载或写入游戏文件失败，通常是权限、杀毒软件拦截或文件被占用。", "把游戏目录加入杀毒软件白名单，确认目录可写后重新启动。");
        if (exitCode is int stackExit && stackExit == -1073741571)
            return new("栈溢出", "游戏进程因栈溢出被系统终止（退出码 -1073741571）。", "移出最近添加的模组；使用光影或大型整合包时降低渲染距离后重试。");
        if (exitCode is int aborted && aborted == -1073741510)
            return new("游戏被强制结束", "游戏进程被外部结束（可能是任务管理器、关机或启动器关闭）。", "重新启动游戏；如果反复出现，检查后台优化或杀毒软件是否结束了 Java 进程。");
        if (exitCode is int code && (code == -1073741819 || code == -1073740791))
            return new("游戏进程异常退出", "游戏可能因显卡驱动、模组或本地库崩溃。", "查看日志末尾的 Caused by，或暂时移出最近添加的模组。");
        return null;
    }
}
