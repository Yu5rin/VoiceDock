using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace VoiceDock.UI;

public enum ToastKind { Info, Warning, Error }

/// <summary>
/// アプリ固有のトースト風ポップアップ（Windows 標準のバルーン通知は使用しない）。
/// 画面右下に数秒表示してフェードアウトする。
/// </summary>
public partial class ToastWindow : Window
{
    private static readonly TimeSpan Duration = TimeSpan.FromSeconds(4);

    /// <summary>同時に出す上限。これを超えたら古いものから閉じる。</summary>
    private const int MaxVisible = 4;

    /// <summary>表示中のトースト。同じ位置に重ねないよう、下から順に積むために保持する。</summary>
    private static readonly List<ToastWindow> Visible = new();

    /// <summary>右下に出しているオーバーレイの範囲（ピクセル）。通知はその上に積む。</summary>
    private static System.Drawing.Rectangle? _overlayBounds;

    private readonly ToastKind _kind;

    /// <summary>クリックで行う操作（無ければ null）。</summary>
    private readonly Action? _onClick;

    /// <summary>利用者が閉じたときに行うこと。</summary>
    private Action? _onDismissed;

    /// <summary>利用者が閉じるまで残すか。</summary>
    private bool _persistent;

    private bool _dismissed;

    private ToastWindow(string message, ToastKind kind, Action? onClick = null, string? actionHint = null)
    {
        InitializeComponent();
        _kind = kind;
        _onClick = onClick;

        // Windows の「テキストのサイズ」に合わせる
        double textScale = WindowBehavior.TextScale();
        if (textScale > 1 && Content is FrameworkElement content)
        {
            content.LayoutTransform = new ScaleTransform(textScale, textScale);
            MaxWidth *= textScale;
        }
        MessageText.Text = message;
        AccentBar.Background = (Brush)FindResource(kind switch
        {
            ToastKind.Error => "DangerBrush",
            ToastKind.Warning => "WarnBrush",
            _ => "AccentBrush",
        });

        // 読んでいる途中で消えないよう、マウスを載せている間は消すのを待つ
        MouseEnter += (_, _) => _timer?.Stop();
        MouseLeave += (_, _) => _timer?.Start();

        // 大事な知らせは、目を離している間に消えてしまわないようにする
        if (kind == ToastKind.Warning) TitleText.Text = "VoiceDock — 注意";
        if (kind == ToastKind.Error)
        {
            TitleText.Text = "VoiceDock — 確認してください";
            DismissHint.Visibility = Visibility.Visible;
        }

        // 操作を伴う通知は、クリックでその操作を行う（案内を添えて、押せることが分かるようにする）
        if (onClick != null)
        {
            DismissHint.Text = actionHint ?? "クリックすると開きます";
            DismissHint.Visibility = Visibility.Visible;
        }

        // どの通知もクリックで閉じられるようにする。「×」は操作を実行せずに閉じる
        MouseLeftButtonDown += (_, _) => Dismiss(runAction: true);
        CloseButton.Click += (_, _) => Dismiss(runAction: false);

        SourceInitialized += (_, _) => ApplyNoActivateStyle();
    }

    /// <summary>トーストを表示する。UI スレッド以外から呼んでもよい。</summary>
    public static void Show(string message, ToastKind kind = ToastKind.Info) =>
        Show(message, kind, onClick: null, actionHint: null);

    /// <summary>
    /// クリックで操作を行うトーストを表示する。actionHint は押すと何が起きるかの案内。
    /// 読んでから押せるよう、表示時間は通常より長くする。
    /// </summary>
    public static void Show(string message, ToastKind kind, Action? onClick, string? actionHint,
        bool persistent = false, Action? onDismissed = null)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null) return;
        dispatcher.BeginInvoke(() =>
        {
            // 同じ知らせがもう出ているなら、重ねて出さずに表示時間を延ばす
            // （同じエラーが続いたときに、同じ通知で画面が埋まらないようにする）
            var same = Visible.FirstOrDefault(t => t._kind == kind && t.MessageText.Text == message);
            if (same != null)
            {
                if (same._timer is { } running) { running.Stop(); running.Start(); }
                return;
            }
            var toast = new ToastWindow(message, kind, onClick, actionHint)
            {
                _persistent = persistent,
                _onDismissed = onDismissed,
            };
            toast.ShowToast();
        });
    }

    /// <summary>通知が出ているか（トレイメニュー用。UI スレッドで呼ぶ）。</summary>
    public static bool HasVisible => Visible.Count > 0;

    /// <summary>操作のある通知が出ているか（UI スレッドで呼ぶ）。</summary>
    public static bool HasAction => Visible.Any(t => t._onClick != null && !t._dismissed);

    /// <summary>いちばん新しい通知の操作を実行する（キーボードで操作できるよう、トレイメニューから呼ぶ）。</summary>
    public static void RunLatestAction() =>
        Visible.LastOrDefault(t => t._onClick != null && !t._dismissed)?.Dismiss(runAction: true);

    /// <summary>出ている通知をすべて閉じる。</summary>
    public static void CloseAll()
    {
        foreach (var toast in Visible.ToList()) toast.Dismiss(runAction: false);
    }

    /// <summary>右下のオーバーレイの範囲を伝える（出ていなければ null）。通知が重ならないよう積み直す。</summary>
    public static void SetOverlayBounds(System.Drawing.Rectangle? bounds)
    {
        _overlayBounds = bounds;
        if (Visible.Count > 0) Restack();
    }

    private void Dismiss(bool runAction)
    {
        if (_dismissed) return;
        _dismissed = true;
        _timer?.Stop();
        _timer = null;
        _onDismissed?.Invoke();
        FadeOutAndClose();
        if (runAction) _onClick?.Invoke();
    }

    /// <summary>自動で消すためのタイマー（エラーの通知は自動で消さないので null）。</summary>
    private DispatcherTimer? _timer;

    private void ShowToast()
    {
        // 同時に出しすぎると読めないため、お知らせ、次に注意の古いものから閉じる。
        // 読んでいないエラーと、閉じるまで残す案内は閉じない
        while (Visible.Count >= MaxVisible)
        {
            var oldest = Visible.FirstOrDefault(t => t._kind == ToastKind.Info && !t._persistent)
                         ?? Visible.FirstOrDefault(t => t._kind == ToastKind.Warning && !t._persistent);
            if (oldest == null) break;
            Visible.Remove(oldest);
            try { oldest.Close(); } catch { /* 既に閉じている場合は無視 */ }
        }

        Show();
        UpdateLayout();
        Visible.Add(this);
        Closed += (_, _) =>
        {
            Visible.Remove(this);
            Restack();
        };

        Restack();

        BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)) { EasingFunction = new QuadraticEase() });

        Announce();

        // エラーは自動で消さない。見落とすと原因が分からないまま使い続けることになる
        if (_kind == ToastKind.Error || _persistent) return;

        // 長い文章ほど読む時間が要るため、文字数に応じて表示時間を伸ばす
        var duration = Duration + TimeSpan.FromMilliseconds(Math.Min(4000, MessageText.Text.Length * 60));
        if (_onClick != null) duration += TimeSpan.FromSeconds(4);
        var timer = new DispatcherTimer { Interval = duration };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            FadeOutAndClose();
        };
        _timer = timer;
        timer.Start();
    }

    /// <summary>フォーカスを奪わないまま、スクリーンリーダーに内容を知らせる。</summary>
    private void Announce()
    {
        try
        {
            UIElementAutomationPeer.CreatePeerForElement(this)?.RaiseNotificationEvent(
                AutomationNotificationKind.Other,
                _kind == ToastKind.Error
                    ? AutomationNotificationProcessing.ImportantAll
                    : AutomationNotificationProcessing.All,
                $"{TitleText.Text}。{MessageText.Text}",
                "VoiceDockToast");
        }
        catch
        {
            // 対応していない環境では読み上げないだけ
        }
    }

    private void FadeOutAndClose()
    {
        var fadeOut = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(300));
        fadeOut.Completed += (_, _) =>
        {
            try { Close(); } catch { /* 既に閉じている場合は無視 */ }
        };
        BeginAnimation(OpacityProperty, fadeOut);
    }

    /// <summary>
    /// 表示中のトーストを、作業中のモニターの右下から上へ順に積み直す。
    ///
    /// SystemParameters.WorkArea は主モニターの領域しか返さないため、
    /// マルチモニターでは別の画面で作業していても主モニターに出てしまう。
    /// オーバーレイと同じく、前面ウィンドウ（無ければマウスカーソル）のある
    /// モニターへ出す。
    /// </summary>
    private static void Restack()
    {
        var area = GetTargetWorkingArea(out var anchor);
        double scale = GetScaleForPoint(anchor.X, anchor.Y);
        int margin = (int)Math.Round(16 * scale);
        int gap = (int)Math.Round(8 * scale);
        int bottom = area.Bottom - margin;
        // 右下のオーバーレイがあるモニターでは、認識中の文字を隠さないようその上に積む
        if (_overlayBounds is { } overlay && overlay.IntersectsWith(area))
            bottom = Math.Min(bottom, overlay.Top - gap);

        // 新しいものが下に来るよう、末尾から積む
        for (int i = Visible.Count - 1; i >= 0; i--)
        {
            var toast = Visible[i];
            if (!toast.IsLoaded) continue;

            int widthPx = (int)Math.Round(toast.ActualWidth * scale);
            int heightPx = (int)Math.Round(toast.ActualHeight * scale);
            int x = area.Right - widthPx - margin;
            int y = bottom - heightPx;

            var hwnd = new WindowInteropHelper(toast).Handle;
            if (hwnd == IntPtr.Zero) continue;
            // 大きさは内容にあわせて WPF が決めるため、位置だけを動かす
            SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0, SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOSIZE);

            bottom -= heightPx + gap;
        }
    }

    /// <summary>前面ウィンドウ（無ければカーソル）のあるモニターの作業領域をピクセルで返す。</summary>
    private static System.Drawing.Rectangle GetTargetWorkingArea(out System.Drawing.Point anchor)
    {
        var hwnd = GetForegroundWindow();
        if (hwnd != IntPtr.Zero && GetWindowRect(hwnd, out var rect))
        {
            anchor = new System.Drawing.Point((rect.left + rect.right) / 2, (rect.top + rect.bottom) / 2);
            return System.Windows.Forms.Screen.FromPoint(anchor).WorkingArea;
        }
        anchor = System.Windows.Forms.Cursor.Position;
        return System.Windows.Forms.Screen.FromPoint(anchor).WorkingArea;
    }

    /// <summary>モニターごとの拡大率（WPF 単位 → ピクセル）。</summary>
    private static double GetScaleForPoint(int x, int y)
    {
        try
        {
            var monitor = MonitorFromPoint(new POINT { x = x, y = y }, MONITOR_DEFAULTTONEAREST);
            if (GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, out uint dpiX, out _) == 0)
                return dpiX / 96.0;
        }
        catch
        {
            // shcore が無い環境ではシステム DPI にフォールバック
        }
        return 1.0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int left, top, right, bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int x, y; }

    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const int MDT_EFFECTIVE_DPI = 0;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_NOSIZE = 0x0001;

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
        int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    private void ApplyNoActivateStyle()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
        SetWindowLong(hwnd, GWL_EXSTYLE, ex | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
    }

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
}
