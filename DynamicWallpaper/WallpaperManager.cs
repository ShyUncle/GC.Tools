using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Threading;
using DynamicWallpaper.Config;
using DynamicWallpaper.Library;
using DynamicWallpaper.Models;
using DynamicWallpaper.Wallpaper;
using Timer = System.Windows.Threading.DispatcherTimer;


namespace DynamicWallpaper;

public class WallpaperManager : IDisposable
{
    private readonly WallpaperLibrary _library;
    private readonly AppConfig _config;
    // 非 readonly：WebView2 进程/壁纸窗口被系统回收后需要重建实例。
    private WallpaperForm _wallpaperForm;
    private Timer? _rotationTimer;
    private WallpaperItem? _current;
    private bool _windowShown;
    private PreviewBackup? _previewBackup;

    /// <summary>临时预览时保存的桌面视觉状态（不触碰 _current 与持久化配置）。</summary>
    private sealed record PreviewBackup(string NativeWallpaper, WallpaperItem? CurrentItem, bool WasRotating);

    /// <summary>是否正在进行「桌面 10 秒预览」。</summary>
    public bool IsPreviewing => _previewBackup != null;

    /// <summary>壁纸窗口的桌面挂载诊断信息。</summary>
    public string AttachStatus => _wallpaperForm.AttachStatus;

    /// <summary>壁纸窗口原生句柄（显示桌面时排除它，避免被误最小化）。</summary>
    public IntPtr WallpaperWindowHandle => _wallpaperForm.Handle;

    /// <summary>当前使用中的壁纸（启动恢复/手动应用/轮换后更新）。</summary>
    public WallpaperItem? CurrentItem => _current;

    /// <summary>轮换范围：favorites（我的收藏）/ uploads（我的壁纸）（其他值=全部壁纸）。</summary>
    public string RotationScope { get; set; } = "favorites";

    /// <summary>自动轮换是否正在进行中（用于设置页开关状态同步）。</summary>
    public bool IsRotating => _rotationTimer != null;

    /// <summary>
    /// 按需下载委托（由 MainWindow 注入 OnlineWallpaperService.EnsureDownloadedAsync）。
    /// 轮换到未下载的在线壁纸时用它把完整文件取到本地；为 null 时跳过未下载项。
    /// </summary>
    public Func<WallpaperItem, Task<bool>>? DownloadAsync { get; set; }

    private bool _rotationBusy;

    public WallpaperManager(WallpaperLibrary library, AppConfig config)
    {
        _library = library ?? throw new ArgumentNullException(nameof(library));
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _wallpaperForm = new WallpaperForm();
    }

    /// <summary>
    /// 程序启动时调用：优先恢复上次壁纸；没有任何可用壁纸时不显示壁纸窗口，
    /// 让系统原有壁纸保持可见（不接管桌面）。
    /// 原生壁纸设置走后台线程，避免启动阶段 SystemParametersInfo 广播阻塞 UI。
    /// </summary>
    /// <returns>实际应用的壁纸；无壁纸时返回 null。</returns>
    public async Task<WallpaperItem?> ShowAsync()
    {
        var item = ResolveStartupWallpaper();
        if (item == null)
            return null;

        await ApplyAsync(item).ConfigureAwait(true);
        return item;
    }

    /// <summary>
    /// 解析启动壁纸：只认配置中记忆的路径。
    /// 未设置过壁纸或记忆文件已不存在时返回 null —— 表示不修改桌面，保持系统原壁纸可见，
    /// 绝不回退到库中其他壁纸。
    /// </summary>
    private WallpaperItem? ResolveStartupWallpaper()
    {
        var last = _config.LastWallpaperPath;
        if (string.IsNullOrWhiteSpace(last) || !File.Exists(last))
            return null;

        // 记忆路径有效即恢复（即使该项已不在当前壁纸库列表中）；类型按扩展名推断
        return new WallpaperItem
        {
            Path = last,
            Type = IsVideoFile(last) ? WallpaperType.Video : WallpaperType.Image
        };
    }

    private static bool IsVideoFile(string path) =>
        Path.GetExtension(path).Equals(".mp4", StringComparison.OrdinalIgnoreCase) ||
        Path.GetExtension(path).Equals(".webm", StringComparison.OrdinalIgnoreCase) ||
        Path.GetExtension(path).Equals(".avi", StringComparison.OrdinalIgnoreCase) ||
        Path.GetExtension(path).Equals(".mkv", StringComparison.OrdinalIgnoreCase) ||
        Path.GetExtension(path).Equals(".mov", StringComparison.OrdinalIgnoreCase) ||
        Path.GetExtension(path).Equals(".wmv", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 应用壁纸并记住当前选择：
    /// 图片走系统原生 SystemParametersInfo API（后台线程调用，避免广播阻塞 UI 消息循环）；
    /// 视频走 WebView2 壁纸窗口（懒启动并嵌入桌面，需在 UI 线程）。
    /// 手动设壁纸、启动恢复、自动轮换统一走此异步入口。
    /// </summary>
    public async Task ApplyAsync(WallpaperItem? item)
    {
        if (item == null)
            return;

        _current = item;

        await ApplyVisualAsync(item).ConfigureAwait(true);

        // 记忆当前壁纸，供下次启动自动恢复。
        _config.LastWallpaperPath = item.Path;
        ConfigService.Save(_config);
    }

    /// <summary>仅把壁纸显示到桌面，不改 _current / 配置（临时预览与恢复共用）。</summary>
    private void ApplyVisual(WallpaperItem item)
    {
        if (item.Type == WallpaperType.Video)
        {
            EnsureWindowShown();
            _wallpaperForm.SetVideoWallpaper(item.Path);
        }
        else
        {
            HideWallpaperWindow();

            if (NativeWallpaper.SetImageWallpaper(item.Path))
                _wallpaperForm.AttachStatus = "图片壁纸：已设为系统桌面壁纸（原生显示）";
            else
                _wallpaperForm.AttachStatus = "图片壁纸：系统 API 设置失败";
        }
    }

    /// <summary>
    /// 开始「桌面 10 秒预览」：临时把指定壁纸应用到桌面，不改记忆壁纸、不写配置、不动 _current。
    /// 预览期间保留原壁纸状态，结束时由 EndPreviewAsync 精确还原。
    /// 图片壁纸的 SystemParametersInfo 在后台线程执行，避免阻塞 WPF 消息循环。
    /// </summary>
    public async Task BeginPreviewAsync(WallpaperItem item)
    {
        if (item == null || string.IsNullOrWhiteSpace(item.Path) || !File.Exists(item.Path))
            return;

        // 已在预览中则先还原，避免状态叠加。
        if (_previewBackup != null)
            await EndPreviewAsync().ConfigureAwait(true);

        _previewBackup = new PreviewBackup(
            NativeWallpaper.GetImageWallpaper(),
            _current,
            IsRotating);

        // 预览期间暂停自动轮换，避免倒计时内壁纸被轮换覆盖；结束预览后恢复原轮换状态。
        StopRotation();

        await ApplyVisualAsync(item).ConfigureAwait(true);
    }

    /// <summary>
    /// 视频壁纸专用：预览期间若壁纸窗口曾被最小化/隐藏（显示桌面时可能发生），强制把它带回桌面最前。
    /// 仅在当前预览项确为视频时调用。
    /// </summary>
    public void EnsurePreviewVideoVisible()
    {
        if (_wallpaperForm == null)
            return;
        try
        {
            // 首次设视频壁纸时挂载可能尚未完成，先确保挂载被触发/重试。
            _wallpaperForm.AttachToDesktop();
            // 即使已挂载（_attached=true）也强制 ShowWindow + 重排 z 序，
            // 否则 AttachToDesktop 的 _attached 守卫会直接返回，无法恢复被最小化的窗口。
            _wallpaperForm.ForceShowOnDesktop();
            DynamicWallpaper.Logging.ErrorLogger.Log("EnsurePreviewVideoVisible："
                + $"句柄={_wallpaperForm.Handle} 挂载={_wallpaperForm.AttachStatus} "
                + $"可见={_wallpaperForm.IsVisible} 状态={_wallpaperForm.WindowState}");
        }
        catch (Exception ex)
        {
            DynamicWallpaper.Logging.ErrorLogger.Log(ex, "EnsurePreviewVideoVisible");
        }
    }

    /// <summary>
    /// 图片壁纸异步显示：窗口显隐仍在 UI 线程操作，原生 SPI 调用放到后台线程。
    /// </summary>
    private async Task ApplyVisualAsync(WallpaperItem item)
    {
        if (item.Type == WallpaperType.Video)
        {
            ApplyVisual(item);
            return;
        }

        HideWallpaperWindow();
        var success = await NativeWallpaper.SetImageWallpaperAsync(item.Path).ConfigureAwait(true);
        _wallpaperForm.AttachStatus = success
            ? "图片壁纸：已设为系统桌面壁纸（原生显示）"
            : "图片壁纸：系统 API 设置失败";
    }

    /// <summary>
    /// 结束临时预览，还原到预览前的壁纸与轮换状态。
    /// 原生壁纸还原在后台执行，调用方可在等待期间继续处理托盘、窗口等 UI 消息。
    /// </summary>
    public async Task EndPreviewAsync()
    {
        var backup = _previewBackup;
        if (backup == null)
            return;
        _previewBackup = null;

        if (backup.CurrentItem == null)
        {
            // 预览前没有壁纸：撤掉壁纸窗口，恢复系统原生壁纸。
            if (_windowShown)
            {
                HideWallpaperWindow();
                _windowShown = false;
            }
            if (!string.IsNullOrWhiteSpace(backup.NativeWallpaper))
                await NativeWallpaper.SetImageWallpaperAsync(backup.NativeWallpaper).ConfigureAwait(true);
        }
        else
        {
            // 预览前有壁纸（图片或视频），重新应用它（不改 _current 因为从未变过，也不写配置）。
            await ApplyVisualAsync(backup.CurrentItem).ConfigureAwait(true);
        }

        if (backup.WasRotating)
            StartRotation();
    }

    /// <summary>
    /// 确保壁纸窗口及其 WebView2 内核可用。两种失效情形都要重建实例：
    /// 1) 窗口被关闭/句柄失效——WPF 不允许对已关闭窗口 Show()；
    /// 2) Chromium 内核进程被系统回收或手动结束——窗口还在、CoreWebView2 对象也还在，
    ///    但浏览器进程已死，导航静默失败，且 _initStarted/_webReady 无法从外部复位，
    ///    只能重建整个窗口获得全新的 WebView2。
    /// </summary>
    private void EnsureWallpaperFormAvailable()
    {
        if (_wallpaperForm != null && !_wallpaperForm.IsClosed && _wallpaperForm.IsWebViewAlive)
            return;

        var reason = _wallpaperForm?.IsClosed == true ? "窗口已关闭" : "WebView2 内核进程已失效";

        // 旧窗口若仍在显示（仅内核死了、窗口本身没关），必须先关闭释放，
        // 否则新旧两个壁纸窗口会同时挂在桌面上。
        if (_wallpaperForm != null && !_wallpaperForm.IsClosed)
        {
            try { _wallpaperForm.Close(); }
            catch (Exception ex) { DynamicWallpaper.Logging.ErrorLogger.Log(ex, "关闭失效壁纸窗口"); }
        }

        _wallpaperForm = new WallpaperForm();
        _windowShown = false;
        DynamicWallpaper.Logging.ErrorLogger.Log($"壁纸窗口已回收（{reason}），已重建新实例");
    }

    /// <summary>确保壁纸窗口已显示并嵌入桌面；图片壁纸不需要窗口。</summary>
    private void EnsureWindowShown()
    {
        // 每次显示前先确认窗口实例有效（视频壁纸路径都会经过这里）。
        EnsureWallpaperFormAvailable();

        if (_windowShown)
        {
            if (!_wallpaperForm.IsVisible)
                _wallpaperForm.Show();
            _wallpaperForm.AttachToDesktop();
            return;
        }

        _wallpaperForm.Show();
        _wallpaperForm.AttachToDesktop();
        _windowShown = true;
    }

    /// <summary>图片壁纸不需要覆盖层窗口，隐藏并脱离桌面，让原生壁纸直接可见。</summary>
    private void HideWallpaperWindow()
    {
        if (!_windowShown)
            return;

        _wallpaperForm.DetachFromDesktop();
        if (_wallpaperForm.IsVisible)
            _wallpaperForm.Hide();

        // 图片壁纸不需要视频继续解码。仅 Hide 窗口不会停止 WebView2 中的 video，
        // 会持续占用 CPU/GPU 和内存；切回视频时 SetVideoWallpaper 会重新加载并播放。
        _wallpaperForm.StopContent();
    }

    public void StartRotation()
    {
        StopRotation();

        if (_config.RotationIntervalSeconds <= 0)
            return;

        _rotationTimer = new Timer();
        _rotationTimer.Interval = TimeSpan.FromSeconds(_config.RotationIntervalSeconds);
        _rotationTimer.Tick += OnRotationTick;
        _rotationTimer.Start();
    }

    public void StopRotation()
    {
        if (_rotationTimer != null)
        {
            _rotationTimer.Stop();
            _rotationTimer = null;
        }
    }

    /// <summary>
    /// 轮换进行中修改间隔：直接调整现有定时器的 Interval，不 Stop/Start 重建，
    /// 避免计时周期意外重置。未启用轮换时无需处理。
    /// </summary>
    public void UpdateRotationInterval()
    {
        if (_rotationTimer == null)
            return;
        if (_config.RotationIntervalSeconds <= 0)
        {
            StopRotation();
            return;
        }
        _rotationTimer.Interval = TimeSpan.FromSeconds(_config.RotationIntervalSeconds);
    }

    /// <summary>
    /// 切换到轮换范围内的下一张壁纸（按设置页配置的一级/二级范围过滤）。
    /// 范围内的在线壁纸即使尚未下载也会参与——轮到时按需下载；下载失败的项自动跳过。
    /// 用 _rotationBusy 防止下载期间定时器再次触发造成重叠。
    /// </summary>
    public void Next()
    {
        if (_rotationBusy)
            return;
        _ = NextCoreAsync();
    }

    private async Task NextCoreAsync()
    {
        _rotationBusy = true;
        try
        {
            var items = GetRotationItems();
            if (items.Count == 0)
                return;

            WallpaperItem? next = null;
            int start;
            if (_current == null)
            {
                start = 0;
            }
            else
            {
                var index = items.FindIndex(x =>
                    string.Equals(RotationKey(x), RotationKey(_current), StringComparison.OrdinalIgnoreCase));
                start = index < 0 ? 0 : index + 1;
            }

            // 从起始项开始尝试，最多绕一圈；未下载项先下载，失败则继续找下一张可用项。
            for (var offset = 0; offset < items.Count; offset++)
            {
                var candidate = items[(start + offset) % items.Count];
                if (await EnsureRotatableAsync(candidate))
                {
                    next = candidate;
                    break;
                }
            }

            if (next != null)
                await ApplyAsync(next).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            DynamicWallpaper.Logging.ErrorLogger.Log(ex, "自动轮换下一张");
        }
        finally
        {
            _rotationBusy = false;
        }
    }

    /// <summary>确保该项可作为壁纸应用：在线未下载项按需下载，成功返回 true。</summary>
    private async Task<bool> EnsureRotatableAsync(WallpaperItem item)
    {
        if (!string.IsNullOrWhiteSpace(item.Path) && File.Exists(item.Path))
            return true;
        if (DownloadAsync == null)
            return false;
        try
        {
            return await DownloadAsync(item);
        }
        catch (Exception ex)
        {
            DynamicWallpaper.Logging.ErrorLogger.Log(ex, "轮换壁纸按需下载");
            return false;
        }
    }

    /// <summary>轮换项的稳定身份：在线壁纸用来源 URL（未下载时 Path 为空），否则用本地路径。</summary>
    private static string RotationKey(WallpaperItem item)
        => item.IsOnline && !string.IsNullOrWhiteSpace(item.SourceUrl)
            ? item.SourceUrl!
            : item.Path;

    /// <summary>
    /// 按轮换范围（一级分类 + 二级分类）过滤可用壁纸。
    /// 在线壁纸不再因"尚未下载（Path 为空）"被排除——收藏的在线壁纸大多只浏览/加星未下载，
    /// 它们应同样进入轮换池，由 Next 轮到时按需下载。本地壁纸仍要求文件存在。
    /// </summary>
    private List<WallpaperItem> GetRotationItems()
    {
        IEnumerable<WallpaperItem> query = _library.Items.Where(i =>
            i.IsOnline
                ? !string.IsNullOrWhiteSpace(i.SourceUrl)
                : !string.IsNullOrWhiteSpace(i.Path) && File.Exists(i.Path));

        query = RotationScope switch
        {
            "favorites" => query.Where(i => i.IsFavorite),
            "uploads" => query.Where(i => !i.IsOnline),
            _ => query
        };

        return query.ToList();
    }

    private void OnRotationTick(object? sender, EventArgs e)
    {
        Next();
    }

    public void Dispose()
    {
        StopRotation();
        // 退出时不恢复原壁纸：最后设置的壁纸保留为桌面壁纸（下次启动也会按记忆自动恢复同一张）。
        if (_windowShown)
            _wallpaperForm.DetachFromDesktop();
        _wallpaperForm.Close();
    }
}
