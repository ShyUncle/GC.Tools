using System.Windows;
using System.Windows.Input;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace DynamicWallpaper;

/// <summary>
/// 桌面预览浮窗：置顶显示在桌面之上，展示 10 秒倒计时与「结束预览」按钮。
/// 浮窗不抢焦点（ShowActivated=false），因此调用方需先「显示桌面」再 Show()，
/// 保证浮窗可见且桌面壁纸清晰可见。倒计时由宿主（PreviewWindow）驱动，
/// 通过 SetCountdown 更新；点击关闭或 Esc 触发 CloseRequested 回调立即结束预览。
/// </summary>
public partial class DesktopPreviewOverlay : Window
{
    private readonly Action _onCloseRequested;

    public DesktopPreviewOverlay(Action onCloseRequested)
    {
        InitializeComponent();
        _onCloseRequested = onCloseRequested ?? throw new ArgumentNullException(nameof(onCloseRequested));
        ShowActivated = false;

        // 定位到主屏工作区顶部居中，略微下移避免贴边。
        var work = SystemParameters.WorkArea;
        Left = work.Left + (work.Width - Width) / 2;
        Top = work.Top + 36; 
    }

    /// <summary>更新剩余秒数显示。</summary>
    public void SetCountdown(int seconds)
    {
        CountText.Text = seconds > 0 ? seconds.ToString() : "0";
        HintText.Text = seconds > 0
            ? $"{seconds} 秒后自动恢复原壁纸"
            : "正在恢复原壁纸…";
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => _onCloseRequested();

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            _onCloseRequested();
            e.Handled = true;
        }
        base.OnPreviewKeyDown(e);
    }
}
