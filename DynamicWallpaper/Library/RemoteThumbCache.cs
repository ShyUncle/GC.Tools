using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using DynamicWallpaper.Config;

namespace DynamicWallpaper.Library;

/// <summary>
/// 远程缩略图缓存：按 URL 哈希存盘（AppData\DynamicWallpaper\ThumbCache），
/// 在线壁纸卡片直接展示 Pexels CDN 小图，无需下载完整文件。
/// </summary>
public static class RemoteThumbCache
{
    private static readonly HttpClient Http = CreateClient();

    /// <summary>同一 URL 的并发下载任务去重：多张卡片/快速刷新同时请求时只真正下载一次。</summary>
    private static readonly ConcurrentDictionary<string, Task<string?>> InFlight =
        new(StringComparer.OrdinalIgnoreCase);

    public static string Folder { get; } =
        Path.Combine(ConfigService.GetAppDataFolder(), "ThumbCache");

    /// <summary>缩略图已在磁盘缓存中时返回本地路径，否则返回 null（异步下载用 EnsureAsync）。</summary>
    public static string? TryGet(string url)
    {
        var file = GetPath(url);
        return File.Exists(file) ? file : null;
    }

    /// <summary>
    /// 确保缩略图已下载并返回本地路径；失败返回 null（卡片显示占位样式）。
    /// 同一 URL 的并发请求共享同一个下载任务，避免重复下载与多任务写同一文件。
    /// </summary>
    public static async Task<string?> EnsureAsync(string url)
    {
        var file = GetPath(url);
        if (File.Exists(file))
            return file;

        var task = InFlight.GetOrAdd(url, key => DownloadCoreAsync(key));
        try
        {
            return await task.ConfigureAwait(true);
        }
        finally
        {
            // 只移除本次 awaiting 的那个任务，避免误删后来者新建的任务；
            // 失败项也移除，允许下次卡片刷新时重试。
            InFlight.TryRemove(new KeyValuePair<string, Task<string?>>(url, task));
        }
    }

    private static async Task<string?> DownloadCoreAsync(string url)
    {
        var file = GetPath(url);
        var part = file + ".part";
        try
        {
            using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            await using (var stream = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await response.Content.CopyToAsync(stream).ConfigureAwait(false);
            }

            if (File.Exists(file))
                File.Delete(file);
            File.Move(part, file); // 原子替换，避免半成品被当成有效缓存
            return file;
        }
        catch
        {
            TryDeleteQuiet(part);
            return null;
        }
    }

    private static void TryDeleteQuiet(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // 忽略清理失败
        }
    }

    /// <summary>清空缩略图缓存目录（随「清理缓存」一起执行），返回（文件数，字节数）。</summary>
    public static (int Count, long Bytes) ClearAll()
    {
        if (!Directory.Exists(Folder))
            return (0, 0);

        long bytes = 0;
        var count = 0;

        foreach (var file in Directory.GetFiles(Folder))
        {
            try
            {
                bytes += new FileInfo(file).Length;
                File.Delete(file);
                count++;
            }
            catch
            {
                // 单个文件失败时跳过
            }
        }

        return (count, bytes);
    }

    private static string GetPath(string url)
    {
        Directory.CreateDirectory(Folder);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url)));
        return Path.Combine(Folder, hash + ".jpg");
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient();
        client.Timeout = TimeSpan.FromSeconds(15);
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) DynamicWallpaper/1.0");
        return client;
    }
}
