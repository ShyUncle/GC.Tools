using System.IO;
using System.Text.Json;
using System.Threading;
using DynamicWallpaper.Logging;

namespace DynamicWallpaper.Config;

/// <summary>
/// JSON 配置/元数据的统一写入器：
/// 1) 原子写入——先写 .tmp 临时文件，再 File.Move 覆盖目标，避免写到一半时程序退出导致 JSON 损坏；
/// 2) 后台节流——同一路径短时间内的多次写入合并为一次，且磁盘 I/O 放到线程池执行，
///    不阻塞 UI 线程（收藏、按需下载等高频操作不再同步写大文件）；
/// 3) 退出兜底——程序退出前调用 FlushAll() 强制落盘，保证节流窗口内的数据不丢失。
///
/// 序列化仍由调用方在调用线程完成并传入字符串：这样对象状态在修改点即时固定，
/// 避免把仍在被 UI 修改的共享集合交给后台线程序列化而产生并发问题。
/// </summary>
public static class JsonFileStore
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, string> Pending =
        new(StringComparer.OrdinalIgnoreCase);
    private static Timer? _timer;
    private const int DebounceMs = 400;

    /// <summary>调度一次写入：合并同一路径的待写内容，并在防抖窗口后后台落盘。</summary>
    public static void Schedule(string path, string json)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        lock (Gate)
        {
            Pending[path] = json;
            _timer ??= new Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
            _timer.Change(DebounceMs, Timeout.Infinite);
        }
    }

    /// <summary>立即写出所有待写内容（退出前调用，保证数据落盘）。</summary>
    public static void FlushAll() => Flush();

    /// <summary>丢弃某路径的待写内容（如重置分页缓存时，避免旧内容在删除后又写回）。</summary>
    public static void Cancel(string path)
    {
        lock (Gate)
        {
            Pending.Remove(path);
        }
    }

    private static void Flush()
    {
        // 在锁内完成写盘：文件都很小（KB~数百 KB），耗时可忽略；
        // 串行化可保证后写入的内容不会覆盖更新的内容，也避免与 Schedule 颈轧。
        lock (Gate)
        {
            if (Pending.Count == 0)
                return;

            _timer?.Change(Timeout.Infinite, Timeout.Infinite);
            foreach (var kv in Pending)
                WriteAtomic(kv.Key, kv.Value);
            Pending.Clear();
        }
    }

    /// <summary>原子写入单个文件：写临时文件成功后整体替换目标。</summary>
    private static void WriteAtomic(string path, string json)
    {
        var tmp = path + ".tmp";
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            File.WriteAllText(tmp, json);
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            ErrorLogger.Log(ex, "JSON 写入失败：" + path);
            TryDeleteQuiet(tmp);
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
}
