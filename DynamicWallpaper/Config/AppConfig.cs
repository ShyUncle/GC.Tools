using System.IO;
using System.Text.Json;

namespace DynamicWallpaper.Config
{
    public class AppConfig
    {
        public int RotationIntervalSeconds { get; set; } = 60;
        public bool AutoStartRotation { get; set; }
        public bool MinimizeToTray { get; set; } = true;

        /// <summary>
        /// 上次显示的壁纸路径，启动时自动恢复；路径失效时不接管桌面、保持系统原壁纸可见
        /// （不会回退到库中其它壁纸）。
        /// </summary>
        public string? LastWallpaperPath { get; set; }

        public string ThumbnailCacheFolder { get; set; } = "thumbnails";
        public string ConfigPath { get; set; } = "config.json";

        /// <summary>
        /// 应用自有壁纸库文件夹名称（位于 AppData\DynamicWallpaper 下）。
        /// 通过“导入图片/视频”按钮选中的文件会被复制进这里，与用户添加的外部文件夹区分开。
        /// </summary>
        public string LibraryFolderName { get; set; } = "WallpaperLibrary";

        /// <summary>图库存储地址自定义覆盖（设置页可修改）；为空时使用 AppData 默认位置。</summary>
        public string? LibraryFolderPath { get; set; }

        /// <summary>
        /// Pexels API Key（https://www.pexels.com/api/ 免费申请）。
        /// 在线壁纸完全基于 Pexels（分类 + 分页浏览），请求时放在 Authorization 请求头中。
        /// </summary>
        public string PexelsApiKey { get; set; } = "";

        /// <summary>轮换范围：favorites(我的收藏)/uploads(我的壁纸)。旧值 dynamic/static 会自动迁移到 favorites。</summary>
        public string RotationScope { get; set; } = "favorites";
    }
    public static class ConfigService
    {
        public static string GetAppDataFolder()
        {
            var folder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "DynamicWallpaper");

            Directory.CreateDirectory(folder);
            return folder;
        }

        public static string GetConfigPath()
        {
            return Path.Combine(GetAppDataFolder(), "config.json");
        }

        /// <summary>
        /// 获取应用自有壁纸库的绝对路径。
        /// </summary>
        public static string GetLibraryFolder(AppConfig? config = null)
        {
            // 设置页配置的自定义存储地址优先
            var custom = config?.LibraryFolderPath;
            if (!string.IsNullOrWhiteSpace(custom) && Path.IsPathRooted(custom))
                return custom;

            var name = config?.LibraryFolderName;
            if (string.IsNullOrWhiteSpace(name))
                name = "WallpaperLibrary";

            return Path.Combine(GetAppDataFolder(), name);
        }

        public static AppConfig Load()
        {
            var path = GetConfigPath();

            if (!File.Exists(path))
                return new AppConfig { ConfigPath = path };

            try
            {
                var json = File.ReadAllText(path);
                var config = JsonSerializer.Deserialize<AppConfig>(json);
                if (config != null)
                {
                    config.ConfigPath = path;
                    return config;
                }
            }
            catch (Exception ex)
            {
                // 配置损坏时返回默认配置；记录日志便于发现配置异常
                Logging.ErrorLogger.Log(ex, "读取 config.json 失败");
            }

            return new AppConfig { ConfigPath = path };
        }

        public static void Save(AppConfig config)
        {
            try
            {
                var json = JsonSerializer.Serialize(config, new JsonSerializerOptions
                {
                    WriteIndented = true
                });

                // 原子写入 + 后台节流：配置较小但保存频繁（每次改设置/轮换开关），
                // 避免同步磁盘 I/O 阻塞 UI，退出前由 App.OnExit 统一 FlushAll 落盘。
                JsonFileStore.Schedule(config.ConfigPath, json);
            }
            catch
            {
                // 序列化失败时不阻断程序运行
            }
        }
    }
}
