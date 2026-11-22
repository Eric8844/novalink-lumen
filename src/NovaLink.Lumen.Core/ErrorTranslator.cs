using System;
using System.Collections.Generic;

namespace NovaLink.Lumen.Core;

/// <summary>
/// 把启动器里冒出来的英文异常/系统错误翻译成一句能看懂的中文，并给出可执行的方向。
/// 只做「面向用户的一句话解释」，不替代日志：完整堆栈仍然写 AppLog。
/// </summary>
public static class ErrorTranslator
{
    private static readonly (string Needle, string Text)[] Rules =
    {
        // 网络
        ("no such host", "域名解析失败：当前网络找不到服务器地址，请检查 DNS 或网络代理设置。"),
        ("name or service not known", "域名解析失败：当前网络找不到服务器地址，请检查 DNS 或网络代理设置。"),
        ("getaddrinfo", "域名解析失败：当前网络找不到服务器地址，请检查 DNS 或网络代理设置。"),
        ("unable to connect to the remote server", "无法连接远程服务器：可能是服务器暂时不可用，或本机网络/防火墙拦截了连接。"),
        ("connection refused", "服务器拒绝了连接：目标端口没有在监听，或服务器暂时关闭。"),
        ("actively refused", "服务器拒绝了连接：目标端口没有在监听，或服务器暂时关闭。"),
        ("connection timed out", "连接超时：网络到服务器之间没有响应，请稍后重试或更换网络。"),
        ("timed out", "操作超时：服务器长时间没有响应，请稍后重试。"),
        ("timeout", "操作超时：服务器长时间没有响应，请稍后重试。"),
        ("ssl", "安全连接（HTTPS/TLS）失败：可能是证书校验不通过，或系统时间不正确。"),
        ("tls", "安全连接（HTTPS/TLS）失败：可能是证书校验不通过，或系统时间不正确。"),
        ("certificate", "证书校验失败：请确认系统时间和网络代理正常。"),

        // 文件与权限
        ("access is denied", "没有访问权限：文件或目录被系统、杀毒软件或其他程序占用/保护，请关闭占用程序后重试。"),
        ("access denied", "没有访问权限：文件或目录被系统、杀毒软件或其他程序占用/保护，请关闭占用程序后重试。"),
        ("unauthorizedaccess", "没有访问权限：文件或目录被系统、杀毒软件或其他程序占用/保护，请关闭占用程序后重试。"),
        ("being used by another process", "文件正被另一个程序占用：请先关闭游戏或相关程序再重试。"),
        ("used by another process", "文件正被另一个程序占用：请先关闭游戏或相关程序再重试。"),
        ("sharing violation", "文件被占用（共享冲突）：请先关闭正在使用它的程序。"),
        ("not enough space", "磁盘空间不足：请清理目标磁盘后再试。"),
        ("disk full", "磁盘空间不足：请清理目标磁盘后再试。"),
        ("could not find file", "找不到需要的文件：文件可能已被移动或删除，请刷新后重试。"),
        ("cannot find the file", "找不到需要的文件：文件可能已被移动或删除，请刷新后重试。"),
        ("filenotfound", "找不到需要的文件：文件可能已被移动或删除，请刷新后重试。"),
        ("directorynotfound", "找不到目录：安装目录可能被移动或删除，请在设置里重新指定。"),
        ("path too long", "路径太长：请把游戏或启动器放到层级更浅的目录。"),
        ("0x80070005", "权限不足（拒绝访问）：请检查目录权限，或暂时关闭杀毒软件的拦截。"),
        ("0x80070020", "文件被占用：请先关闭正在使用该文件的程序。"),
        ("0x80070070", "磁盘空间不足：请清理目标磁盘后再试。"),

        // Java / 游戏
        ("java heap space", "游戏内存不足（Java 堆溢出）：请在设置里调大内存，或减少同时加载的模组。"),
        ("outofmemory", "内存不足：请在设置里调大内存，或关闭部分程序后重试。"),
        ("java.lang.noclassdeffounderror", "缺少 Java 类：通常是模组缺少前置或 Java 版本不匹配，请检查模组依赖。"),
        ("unsupportedclassversion", "Java 版本不匹配：当前 Java 版本低于游戏/模组所需版本，请换用更新的 Java。"),
        ("could not find or load main class", "找不到游戏主类：版本文件可能损坏，请校验游戏文件。"),
        ("no lwjgl", "缺少图形库（LWJGL）：游戏文件不完整，请校验游戏文件。"),
        ("pixel format not accelerated", "显卡不支持所需的 OpenGL 模式：请更新显卡驱动，或关闭光影后重试。"),
        ("glfw error", "图形驱动报错（GLFW）：请更新显卡驱动，或降低画质/关闭光影后重试。"),
        ("opengl error", "图形驱动报错（OpenGL）：请更新显卡驱动，或降低画质/关闭光影后重试。"),
        ("exit code -1073741819", "游戏进程异常终止（0xC0000005 访问冲突）：多半是模组冲突、显卡驱动或内存问题。"),
        ("exit code -1073740791", "游戏进程异常终止（0xC0000409 堆栈溢出）：多半是模组冲突或内存不足。"),
    };

    /// <summary>把异常翻译成一句中文说明；已经很友好的中文消息原样返回。</summary>
    public static string Translate(Exception ex) => Translate(ex.Message);

    public static string Translate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "启动器遇到未知错误，请打开日志查看详细信息后再试。";

        var text = raw.Trim();
        foreach (var (needle, translated) in Rules)
        {
            if (text.Contains(needle, StringComparison.OrdinalIgnoreCase))
                return translated;
        }

        if (ContainsChinese(text))
            return text;

        var firstLine = FirstLine(text);
        return "启动器遇到未预期的错误：" + firstLine + "。可尝试一键修复，或打开日志查看详情。";
    }

    /// <summary>面向用户的完整描述：中文说明 + 原始信息首行，方便对照日志。</summary>
    public static string Describe(Exception ex) => Describe(ex.Message);

    public static string Describe(string? raw)
    {
        var translated = Translate(raw);
        var firstLine = FirstLine(raw ?? string.Empty);
        if (string.IsNullOrWhiteSpace(firstLine)) return translated;
        if (string.Equals(translated, firstLine, StringComparison.Ordinal)) return translated;
        return translated + "\n\n原始信息：" + firstLine;
    }

    public static bool ContainsChinese(string text)
    {
        foreach (var c in text)
        {
            if (c >= 0x4E00 && c <= 0x9FFF) return true;
        }
        return false;
    }

    private static string FirstLine(string text)
    {
        var trimmed = text.Trim();
        var index = trimmed.IndexOfAny(new[] { '\r', '\n' });
        var line = index >= 0 ? trimmed[..index] : trimmed;
        return line.Length > 300 ? line[..300] + "…" : line;
    }
}
