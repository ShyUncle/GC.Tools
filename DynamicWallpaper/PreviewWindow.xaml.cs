using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DynamicWallpaper.Config;
using DynamicWallpaper.Logging;
using DynamicWallpaper.Models;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace DynamicWallpaper;

/// <summary>
/// 壁纸预览窗口：图片显示大图；视频使用 WebView2（Chromium）播放——
/// 与壁纸播放同一引擎，解码能力一致，保证「能预览的必然能设为壁纸播放」。
/// 窗口内提供「设为壁纸」操作（通过 ApplyRequested 事件交回主窗口执行转正与应用）。
/// 采用非模态显示：桌面预览时可自由隐藏/恢复本窗口，避免 ShowDialog 模态窗在「显示桌面」时
/// 无法最小化、滞留在桌面遮挡壁纸的问题。
/// </summary>
public partial class PreviewWindow : Window
{
    public WallpaperItem Item { get; }

    /// <summary>用户在预览中点击了「设为壁纸」，参数为当前壁纸项。</summary>
    public event Action<WallpaperItem>? ApplyRequested;

    private readonly WallpaperManager? _manager;
    private DispatcherTimer? _previewTimer;
    private DesktopPreviewOverlay? _desktopOverlay;
    private int _previewSecondsLeft;
    private bool _desktopPreviewActive;
    private bool _previewClosing;
    private bool _windowClosed;
    private List<IntPtr> _minimizedWindows = new();
    private const int PreviewSeconds = 10;

    public PreviewWindow(WallpaperItem item, Func<WallpaperItem, Task<bool>>? downloadAsync = null,
        WallpaperManager? manager = null)
    {
        InitializeComponent();
        Item = item ?? throw new ArgumentNullException(nameof(item));
        _manager = manager;

        TitleText.Text = Item.Title is { Length: > 0 } title
            ? title
            : Path.GetFileName(Item.Path);

        // 尺寸约为主工作区 86%，居中显示
        var work = SystemParameters.WorkArea;
        Width = Math.Min(1280, work.Width * 0.86);
        Height = Math.Min(820, work.Height * 0.88);

        // 在线内容未下载时：预览窗立即显示，下载在窗内进行（加载遮罩），完成后自动展示
        if (downloadAsync != null && Item.IsOnline &&
            (string.IsNullOrEmpty(Item.Path) || !File.Exists(Item.Path)))
        {
            ApplyBtn.IsEnabled = false;
            TryRunBtn.IsEnabled = false;
            LoadingOverlay.Visibility = Visibility.Visible;
            _ = PrepareContentAsync(downloadAsync);
        }
        else
        {
            LoadContent();
        }

        Closed += (_, _) => StopVideoPreview();
    }

    /// <summary>按类型加载内容：视频用 WebView2 播放，图片显示大图。</summary>
    private void LoadContent()
    {
        if (Item.Type == WallpaperType.Video)
        {
            PreviewImage.Visibility = Visibility.Collapsed;
            PreviewVideoView.Visibility = Visibility.Visible;
            _ = InitVideoPreviewAsync();
        }
        else
        {
            PreviewVideoView.Visibility = Visibility.Collapsed;
            PreviewImage.Source = LoadImage(Item.Path);
        }
    }

    /// <summary>后台下载完整文件，成功后加载内容；失败在遮罩上提示（仍可关闭窗口）。</summary>
    private async Task PrepareContentAsync(Func<WallpaperItem, Task<bool>> downloadAsync)
    {
        var ok = false;
        try
        {
            ok = await downloadAsync(Item).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            ErrorLogger.Log(ex, "预览内容下载");
        }

        if (!ok)
        {
            LoadingGlyph.Text = "\uE783"; // 错误图标
            LoadingGlyph.Foreground = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0xE7, 0x83, 0x6A));
            LoadingText.Text = "内容下载失败，请检查网络后重试";
            LoadingBar.Visibility = Visibility.Collapsed;
            return;
        }

        LoadingOverlay.Visibility = Visibility.Collapsed;
        ApplyBtn.IsEnabled = true;
        TryRunBtn.IsEnabled = true;
        LoadContent();
    }

    private static BitmapImage? LoadImage(string path)
    {
        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            // 解码宽度限制在 1920：Pexels 原图可达 5K+，全尺寸解码单张就占 30~80MB 内存
            bitmap.DecodePixelWidth = 1920;
            bitmap.UriSource = new Uri(path);
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch
        {
            return null;
        }
    }

    // ---------- 视频预览（WebView2） ----------

    /// <summary>初始化 WebView2 并加载视频播放页（静音、循环、等比铺满）。</summary>
    private async Task InitVideoPreviewAsync()
    {
        try
        {
            // 使用「独立」UserDataFolder：壁纸窗口的 WebView2 已占用 WebView2 目录，
            // 两个独立环境争用同一目录会导致壁纸窗口初始化失败（视频黑屏）。
            PreviewVideoView.CreationProperties = new CoreWebView2CreationProperties
            {
                UserDataFolder = Path.Combine(ConfigService.GetAppDataFolder(), "WebView2Preview")
            };
            await PreviewVideoView.EnsureCoreWebView2Async();
            if (_windowClosed)
                return;

            var settings = PreviewVideoView.CoreWebView2.Settings;
            settings.AreDevToolsEnabled = false;
            settings.AreDefaultContextMenusEnabled = false;
            settings.IsStatusBarEnabled = false;
            settings.AreBrowserAcceleratorKeysEnabled = false;
            settings.IsZoomControlEnabled = false;

            // 页面里 video 加载失败时通过 postMessage 通知宿主，显示回退文案
            PreviewVideoView.CoreWebView2.WebMessageReceived += OnVideoErrorReceived;

            var file = Path.Combine(ConfigService.GetAppDataFolder(), "preview.html");
            File.WriteAllText(file, BuildVideoHtml(Item.Path));
            PreviewVideoView.CoreWebView2.Navigate(new Uri(file).AbsoluteUri);
        }
        catch (Exception ex)
        {
            if (_windowClosed)
                return;
            ErrorLogger.Log(ex, "预览视频 WebView2 初始化");
            ShowVideoFail();
        }
    }

    private static string BuildVideoHtml(string filePath)
    {
        var uri = new Uri(filePath).AbsoluteUri;
        return $$"""
            <!DOCTYPE html><html><head><meta charset="utf-8"><style>
            html,body{margin:0;padding:0;width:100%;height:100%;background:#000;overflow:hidden}
            video{width:100%;height:100%;object-fit:contain;display:block}
            </style></head><body>
            <video id="v" src="{{uri}}" autoplay loop muted playsinline></video>
            <script>
            var v=document.getElementById('v');
            if (v.play) v.play().catch(function(){});
            v.addEventListener('error',function(){
              window.chrome.webview.postMessage('video-error');
            });
            </script>
            </body></html>
            """;
    }

    private void OnVideoErrorReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (e.TryGetWebMessageAsString() == "video-error")
            ShowVideoFail();
    }

    private void ShowVideoFail()
    {
        PreviewVideoView.Visibility = Visibility.Collapsed;
        VideoFailText.Visibility = Visibility.Visible;
    }

    /// <summary>关闭预览时停止播放并释放 WebView2（终止 Chromium 进程，回收约 100~150MB 内存；
    /// 若壁纸窗口仍在共享同一浏览器进程，则该进程由壁纸窗口继续持有，不受影响）。</summary>
    private void StopVideoPreview()
    {
        try
        {
            if (PreviewVideoView.CoreWebView2 != null)
            {
                PreviewVideoView.CoreWebView2.WebMessageReceived -= OnVideoErrorReceived;
                PreviewVideoView.CoreWebView2.Navigate("about:blank");
            }
        }
        catch
        {
            // 窗口关闭阶段 WebView2 可能已释放
        }

        try
        {
            PreviewVideoView.Dispose();
        }
        catch
        {
            // 已释放时忽略
        }
    }

    // ---------- 通用交互 ----------

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    private void OnApply(object sender, RoutedEventArgs e)
    {
        ApplyRequested?.Invoke(Item);
        Close();
    }
    // ---------- 桌面 10 秒预览（OnTryRun） ----------

    /// <summary>
    /// 「预览」按钮：临时把当前图片/视频应用到桌面并最小化本程序窗口以展示桌面，
    /// 桌面浮窗显示 10 秒倒计时；到时或点击「结束预览」后立即还原原壁纸并回到本预览窗。
    /// 全程不改记忆壁纸、不写配置。
    /// </summary>
    private async void OnTryRun(object sender, RoutedEventArgs e)
    {
        if (_manager == null || _desktopPreviewActive || _previewClosing)
            return;

        // 在线内容未就绪时不允许预览（文件必须已下载到本地）。
        if (string.IsNullOrWhiteSpace(Item.Path) || !File.Exists(Item.Path))
        {
            MessageBox.Show(this, "内容尚未下载完成，请稍后再预览。", "桌面预览",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _desktopPreviewActive = true;
        TryRunBtn.IsEnabled = false;

        try
        {
            // 1) 临时应用壁纸（保存原状态，不写配置，不动 _current）。
            //    图片设置走后台线程，避免 SystemParametersInfo 同步广播堵住 UI 消息循环。
            await _manager.BeginPreviewAsync(Item);

            // 诊断：确认壁纸是否真正应用到桌面。
            ErrorLogger.Log($"桌面预览启动：类型={Item.Type} 路径={Item.Path} "
                + $"壁纸窗句柄={_manager.WallpaperWindowHandle} 挂载状态={_manager.AttachStatus}");

            // 2) 显示桌面：隐藏本程序窗口 + 收起其它遮挡窗口，露出壁纸。
            ShowDesktop();

            // 3) 视频壁纸：确保宿主窗口在桌面最前（收起其它窗口后重新钉回 z 序）。
            if (Item.Type == Models.WallpaperType.Video)
                _manager.EnsurePreviewVideoVisible();

            _desktopOverlay = new DesktopPreviewOverlay(EndTryRun);
            _desktopOverlay.Closed += (_, _) => _desktopOverlay = null;
            _desktopOverlay.Show();

            // 4) 启动 10 秒倒计时（UI 线程 DispatcherTimer，倒计时结束回到主线程还原）。
            _previewSecondsLeft = PreviewSeconds;
            _desktopOverlay.SetCountdown(_previewSecondsLeft);
            _previewTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _previewTimer.Tick += OnPreviewTick;
            _previewTimer.Start();
        }
        catch (Exception ex)
        {
            ErrorLogger.Log(ex, "桌面预览启动");
            await EndTryRunCoreAsync(); // 出错立即还原，避免停留在预览态
            MessageBox.Show(this, "无法进入桌面预览：" + ex.Message, "桌面预览",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnPreviewTick(object? sender, EventArgs e)
    {
        _previewSecondsLeft--;
        if (_previewSecondsLeft <= 0)
        {
            EndTryRun();
            return;
        }
        _desktopOverlay?.SetCountdown(_previewSecondsLeft);
    }

    /// <summary>
    /// 结束桌面预览：停表、关浮窗、先恢复程序窗口，再异步还原原壁纸。可重复调用（幂等）。
    /// 关键：SystemParametersInfo 可能同步等待其它窗口处理广播消息，绝不能堵住 WPF UI 线程；
    /// 因此先恢复主窗/预览窗和托盘可响应状态，再在后台等待原生壁纸还原。
    /// </summary>
    private async void EndTryRun() => await EndTryRunCoreAsync();

    private async Task EndTryRunCoreAsync()
    {
        if (!_desktopPreviewActive)
            return;
        if (_previewClosing)
            return;
        _previewClosing = true;

        try
        {
            _previewTimer?.Stop();
            _previewTimer = null;

            var overlay = _desktopOverlay;
            _desktopOverlay = null;
            if (overlay != null && overlay.IsLoaded)
                overlay.Close();

            // 先恢复窗口与消息循环，保证即使原生壁纸 API 耗时，托盘和界面仍可响应。
            RestoreFromDesktop();

            if (_manager != null)
                await _manager.EndPreviewAsync();
        }
        catch (Exception ex)
        {
            ErrorLogger.Log(ex, "桌面预览结束");
        }
        finally
        {
            _desktopPreviewActive = false;
            _previewClosing = false;
            TryRunBtn.IsEnabled = true;
        }
    }

    /// <summary>
    /// 露出桌面：① 收起其它遮挡窗口（用 Win32 精确最小化，排除壁纸窗与本程序窗口）；
    /// ② 隐藏本程序主窗与预览窗。刻意不用 Shell.MinimizeAll——它是全局 toggle，
    /// 会连壁纸窗口一起收起、且 UndoMinimizeAll 恢复不稳定。
    /// </summary>
    private void ShowDesktop()
    {
        // 1) 收起其它遮挡窗口。排除：壁纸窗口（否则视频壁纸会一起被最小化）、
        //    本程序主窗/预览窗（随后由 Hide 处理）、托盘消息窗口（无标题，天然被跳过）。
        var exclude = new List<IntPtr>();
        exclude.Add(new System.Windows.Interop.WindowInteropHelper(this).Handle);
        if (Owner != null)
            exclude.Add(new System.Windows.Interop.WindowInteropHelper(Owner).Handle);
        var wallpaperHandle = _manager?.WallpaperWindowHandle ?? IntPtr.Zero;
        if (wallpaperHandle != IntPtr.Zero)
            exclude.Add(wallpaperHandle);
        _minimizedWindows = DesktopWindowController.MinimizeOthers(exclude);

        // 2) 隐藏本程序窗口。
        if (Owner != null && Owner.IsVisible)
            Owner.Hide();
        if (IsVisible)
            Hide();
    }

    /// <summary>从桌面还原：恢复其它窗口与本程序窗口，并把预览窗带回前台。</summary>
    private void RestoreFromDesktop()
    {
        // 1) 恢复被收起的其它窗口（精确还原到最小化前的状态）。
        if (_minimizedWindows.Count > 0)
        {
            DesktopWindowController.Restore(_minimizedWindows);
            _minimizedWindows.Clear();
        }

        // 2) 恢复主窗：用 MainWindow 专用方法，先脱离 Minimized 再 Show，
        //    避免 Show 触发 OnStateChanged 时又把它 Hide 回托盘。
        if (Owner is MainWindow main)
            main.RestoreFromDesktopPreview();
        else if (Owner != null)
        {
            if (Owner.WindowState == WindowState.Minimized)
                Owner.WindowState = WindowState.Normal;
            if (!Owner.IsVisible)
                Owner.Show();
        }

        // 3) 恢复预览窗并带回前台。若预览窗已关闭（例如关闭过程中触发兜底还原），
        //    不能再 Show，但仍需继续完成壁纸还原。
        if (!_windowClosed)
        {
            if (!IsVisible)
                Show();
            if (WindowState == WindowState.Minimized)
                WindowState = WindowState.Normal;
            Activate();
        }
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (_desktopPreviewActive)
                EndTryRun();       // 预览中按 Esc 先结束桌面预览
            else
                Close();
            e.Handled = true;
        }

        base.OnPreviewKeyDown(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        // 预览窗被关闭时若仍处在桌面预览态，确保还原壁纸与窗口，避免残留。
        _windowClosed = true;
        EndTryRun();
        base.OnClosed(e);
    }
}
