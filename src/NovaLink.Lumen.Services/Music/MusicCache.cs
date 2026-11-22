using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using NovaLink.Lumen.Core;

namespace NovaLink.Lumen.Services.Music;

/// <summary>
/// 在线曲目的本地缓存：播过的歌落盘到 <c>music\cache\{provider}-{id}{ext}</c>，
/// 没网时直接播缓存（音质按当初下载时的档位）。
/// </summary>
public static class MusicCache
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromMinutes(5),
    };

    private static string? _root;

    /// <summary>运行时装一次数据根目录（支持 --data-root）。</summary>
    public static void Configure(string dataRoot) => _root = Path.Combine(dataRoot, "music", "cache");

    private static string RootDirectory => _root ?? Path.Combine(AppPaths.DefaultRoot, "music", "cache");

    /// <summary>缓存目录（供设置页显示占用）。</summary>
    public static string CacheDirectory => RootDirectory;

    /// <summary>找已缓存的曲目；命中返回本地路径。</summary>
    public static bool TryGet(string provider, string id, out string path)
    {
        path = string.Empty;
        try
        {
            if (!System.IO.Directory.Exists(RootDirectory)) return false;
            var prefix = Safe(provider) + "-" + Safe(id) + ".";
            foreach (var file in System.IO.Directory.EnumerateFiles(RootDirectory, prefix + "*"))
            {
                if (!file.EndsWith(".part", StringComparison.OrdinalIgnoreCase) && new FileInfo(file).Length > 1024)
                {
                    path = file;
                    return true;
                }
            }
        }
        catch
        {
            // 缓存目录不可读就当没缓存。
        }
        return false;
    }

    /// <summary>把直链下到缓存（已有就跳过）；返回本地路径，失败返回 null。</summary>
    public static async Task<string?> DownloadAsync(string provider, string id, string url, CancellationToken ct = default)
    {
        if (TryGet(provider, id, out var cached)) return cached;
        try
        {
            System.IO.Directory.CreateDirectory(RootDirectory);
            var target = Path.Combine(RootDirectory, Safe(provider) + "-" + Safe(id) + GuessExtension(url));
            var temp = target + ".part";
            using (var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                if (!response.IsSuccessStatusCode) return null;
                await using (var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                await using (var output = File.Create(temp))
                {
                    await input.CopyToAsync(output, ct).ConfigureAwait(false);
                }
            }
            if (new FileInfo(temp).Length < 1024)
            {
                File.Delete(temp);
                return null;
            }
            if (File.Exists(target)) File.Delete(target);
            File.Move(temp, target);
            AppLog.Info("music", "已缓存：" + Path.GetFileName(target));
            return target;
        }
        catch (Exception ex)
        {
            AppLog.Warn("music", "缓存失败：" + ex.Message);
            return null;
        }
    }

    private static string GuessExtension(string url)
    {
        try
        {
            var path = new Uri(url).AbsolutePath;
            var ext = Path.GetExtension(path);
            if (!string.IsNullOrEmpty(ext) && ext.Length <= 6) return ext.ToLowerInvariant();
        }
        catch
        {
            // URL 不合法就按 mp3 处理。
        }
        return ".mp3";
    }

    private static string Safe(string value)
    {
        foreach (var ch in Path.GetInvalidFileNameChars()) value = value.Replace(ch, '_');
        return value.Length > 64 ? value[..64] : value;
    }
}