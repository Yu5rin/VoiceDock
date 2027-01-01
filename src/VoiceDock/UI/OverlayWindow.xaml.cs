using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace VoiceDock.UI;

/// <summary>
/// 録音中オーバーレイ。マウスカーソルがあるモニターの下部中央に表示し、
/// マイクアイコンと音量に応じて動く波形（赤系一色）を描画する。
/// フェードイン/フェードアウトで表示を切り替え、クリックは透過する。
/// </summary>
public partial class OverlayWindow : Window
{
    // 36 本が波形の枠（132px）に収まる太さと間隔にする
    private const int BarCount = 36;
    private const double BarWidth = 2;
    private const double BarGap = 1.7;
    private const double BaseWidth = 480;
    private const double BaseHeight = 52;

    /// <summary>マイクが開いた知らせが来なくても、この時間で「話してください」に切り替える。</summary>
    private static readonly TimeSpan PreparingLimit = TimeSpan.FromSeconds(3);

    /// <summary>停止のあと、最後の確定テキストを待って「入力中…」を残す時間。</summary>
    private static readonly TimeSpan FinishingLimit = TimeSpan.FromSeconds(3);

    /// <summary>表示する位置（設定で選ぶ）。Hidden のときは表示しない。</summary>
    public Models.OverlayPosition Position { get; set; } = Models.OverlayPosition.BottomCenter;

    private readonly Rectangle[] _bars = new Rectangle[BarCount];
    private readonly double[] _levels = new double[BarCount];
    private readonly DispatcherTimer _renderTimer;

    /// <summary>お知らせや「入力中…」を一定の時間で片付けるタイマー。</summary>
    private readonly DispatcherTimer _holdTimer;

    private volatile float _currentLevel;
    private volatile bool _levelReceived;
    private bool _visible;
    private bool _listening;
    private bool _preparing;
    private bool _hasPartial;
    private bool _finishing;
    private bool _noticing;
    private long _shownAtTick;

    public OverlayWindow()
    {
        InitializeComponent();

        for (int i = 0; i < BarCount; i++)
        {
            var bar = new Rectangle
            {
                Width = BarWidth,
                Height = 3,
                RadiusX = 1,
                RadiusY = 1,
                Fill = (Brush)FindResource("RecordBrush"),
            };
            _bars[i] = bar;
            WaveCanvas.Children.Add(bar);
        }

        _renderTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(40),
        };
        _renderTimer.Tick += (_, _) => RenderWave();

        _holdTimer = new DispatcherTimer();
        _holdTimer.Tick += (_, _) =>
        {
            _holdTimer.Stop();
            ReturnToNormal();
        };

        SourceInitialized += (_, _) => ApplyClickThroughStyles();
    }

    /// <summary>録音レベル (RMS 0..1) を反映する。どのスレッドから呼んでもよい。</summary>
    public void UpdateLevel(float rms)
    {
        _currentLevel = rms;
        _levelReceived = true;   // 音量が届くのは、マイクが開いてから
    }

    /// <summary>認識中（暫定）テキストを表示する。どのスレッドから呼んでもよい。</summary>
    public void SetPartialText(string text)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!_listening || text.Length == 0) return;
            if (_noticing)
            {
                _holdTimer.Stop();
                SetNoticeLayout(false);
            }
            _preparing = false;
            _hasPartial = true;
            PartialTextBlock.Foreground = (Brush)FindResource("FgBrush");
            PartialTextBlock.Text = FitTail(text.Replace("\r", "").Replace('\n', ' '));
        });
    }

    /// <summary>文字が確定したので、認識途中の表示を消す。どのスレッドから呼んでもよい。</summary>
    public void ClearPartialText()
    {
        // UI スレッドではすぐに消す（後回しにすると、直後に出すお知らせまで消してしまう）
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(ClearPartialText));
            return;
        }
        _hasPartial = false;
        if (_noticing) return;
        if (_finishing || (_pendingNotice != null && !_preparing)) ReturnToNormal();
        else if (!_preparing) PartialTextBlock.Text = "";
    }

    /// <summary>音声入力中の表示を出す。</summary>
    public void ShowOverlay()
    {
        if (_listening || Position == Models.OverlayPosition.Hidden) return;
        _holdTimer.Stop();
        _listening = true;
        _finishing = false;
        _hasPartial = false;
        _preparing = true;
        _levelReceived = false;
        _shownAtTick = Environment.TickCount64;
        _currentLevel = 0;
        Array.Clear(_levels);
        SetNoticeLayout(false);
        SetMic(listening: true);
        SetStatus("準備中…");
        Appear();
        _renderTimer.Start();
        if (_pendingNotice != null) ReturnToNormal();
    }

    /// <summary>入力待ちの案内。null なら出さない。</summary>
    private string? _pendingNotice;

    /// <summary>
    /// 入力待ちの案内を出す・片付ける。時間では消えず、音声入力を止めた後も残る。
    /// 話している間は認識途中の文字を優先する。UI スレッドで呼ぶこと。
    /// </summary>
    public void SetPendingNotice(string? text)
    {
        if (_pendingNotice == null && text == null) return;
        _pendingNotice = text;
        // ほかのお知らせや、認識途中の文字が出ている間は、それが済んでから出す
        if (_holdTimer.IsEnabled && _noticing) return;
        if (_listening && _hasPartial) return;
        if (_finishing && text == null) return;
        ReturnToNormal();
    }

    /// <summary>お知らせなどが済んだ後の表示に戻す。</summary>
    private void ReturnToNormal()
    {
        bool pending = _pendingNotice != null && Position != Models.OverlayPosition.Hidden;
        if (!_listening && !pending)
        {
            HideOverlay();
            return;
        }
        _holdTimer.Stop();
        _finishing = false;
        SetNoticeLayout(pending);
        if (!pending)
        {
            SetStatus("");
            return;
        }
        _preparing = false;
        SetMic(_listening);
        SetStatus(_pendingNotice!, strong: true);
        if (!_visible) Appear();
    }

    /// <summary>準備中の言葉を、次の操作の案内に差し替える。</summary>
    public void ShowHint(string text)
    {
        if (!_listening || _hasPartial || _pendingNotice != null) return;
        _preparing = false;
        SetStatus(text);
    }

    /// <summary>音声入力を止めたときの片付け。確定していない文字があれば「入力中…」を短く残す。</summary>
    public void FinishListening()
    {
        if (!_listening || !_hasPartial)
        {
            _listening = false;
            _renderTimer.Stop();
            ReturnToNormal();
            return;
        }
        _listening = false;
        _finishing = true;
        _renderTimer.Stop();
        SetMic(listening: false);
        WaveCanvas.Visibility = Visibility.Hidden;
        SetStatus("入力中…");
        Hold(FinishingLimit);
    }

    /// <summary>短いお知らせを出す。音声入力中でなければ、時間が来たら消える。UI スレッドで呼ぶこと。</summary>
    public void ShowNotice(string text, TimeSpan duration)
    {
        if (Position == Models.OverlayPosition.Hidden) return;
        _finishing = false;
        _preparing = false;
        SetMic(_listening);
        SetNoticeLayout(true);
        SetStatus(text, strong: true);
        if (!_visible) Appear();
        Hold(duration);
    }

    public void HideOverlay()
    {
        _listening = false;
        _finishing = false;
        _holdTimer.Stop();
        _renderTimer.Stop();
        ToastWindow.SetOverlayBounds(null);
        if (!_visible) return;
        _visible = false;

        var fadeOut = new DoubleAnimation(Opacity, 0, TimeSpan.FromMilliseconds(200))
        {
            EasingFunction = new QuadraticEase(),
        };
        fadeOut.Completed += (_, _) =>
        {
            if (!_visible)
            {
                Hide();
                Array.Clear(_levels);
                _currentLevel = 0;
                PartialTextBlock.Text = "";
            }
        };
        BeginAnimation(OpacityProperty, fadeOut);
    }

    private void Appear()
    {
        ApplyTextScale();
        bool wasVisible = _visible;
        _visible = true;
        PositionToCursorMonitor();
        Show();
        // 隠れている間に倍率が変わっていると Show() で大きさが変わることがあるため、もう一度置き直す
        PositionToCursorMonitor();
        if (wasVisible) return;
        BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)) { EasingFunction = new QuadraticEase() });
    }

    /// <summary>
    /// 表示中に倍率が変わったら置き直す。WPF はこのあと推奨の大きさを当てはめることがあるので、後回しにする。
    /// </summary>
    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        if (!_visible) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (_visible) PositionToCursorMonitor();
        });
    }

    private void Hold(TimeSpan duration)
    {
        _holdTimer.Stop();
        _holdTimer.Interval = duration;
        _holdTimer.Start();
    }

    /// <summary>Windows の「テキストのサイズ」に合わせて、中身と大きさを広げる。</summary>
    private void ApplyTextScale()
    {
        double scale = WindowBehavior.TextScale();
        if (Content is FrameworkElement content) content.LayoutTransform = new ScaleTransform(scale, scale);
        Width = BaseWidth * scale;
        Height = BaseHeight * scale;
    }

    /// <summary>赤は録音中だけに使う。止まっている間は灰色にする。</summary>
    private void SetMic(bool listening)
    {
        var brush = (Brush)FindResource(listening ? "RecordBrush" : "SubFgBrush");
        MicBody.Fill = brush;
        MicStand.Stroke = brush;
    }

    /// <summary>お知らせのときは波形を隠し、言葉を広く使う。</summary>
    private void SetNoticeLayout(bool notice)
    {
        _noticing = notice;
        WaveCanvas.Visibility = notice ? Visibility.Hidden : Visibility.Visible;
        System.Windows.Controls.Grid.SetColumn(TextHost, notice ? 1 : 2);
        System.Windows.Controls.Grid.SetColumnSpan(TextHost, notice ? 2 : 1);
        TextHost.Margin = new Thickness(notice ? 0 : 14, 0, 0, 0);
    }

    private void SetStatus(string text, bool strong = false)
    {
        PartialTextBlock.Foreground = (Brush)FindResource(strong ? "FgBrush" : "SubFgBrush");
        PartialTextBlock.Text = text;
    }

    /// <summary>枠に収まらない長い発話は、実際の幅を測って末尾（直近の部分）を残す。</summary>
    private string FitTail(string text)
    {
        double available = TextHost.ActualWidth > 0 ? TextHost.ActualWidth : 262;
        if (Measure(text) <= available) return text;

        // 絵文字や結合文字の途中で切らないよう、文字の区切りで探す
        var starts = StringInfo.ParseCombiningCharacters(text);
        int low = 1, high = starts.Length - 1, best = high;
        while (low <= high)
        {
            int mid = (low + high) / 2;
            if (Measure("…" + text[starts[mid]..]) <= available) { best = mid; high = mid - 1; }
            else low = mid + 1;
        }
        return "…" + text[starts[best]..];
    }

    private double Measure(string text) =>
        new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface(PartialTextBlock.FontFamily, PartialTextBlock.FontStyle,
                PartialTextBlock.FontWeight, PartialTextBlock.FontStretch),
            PartialTextBlock.FontSize, Brushes.White, VisualTreeHelper.GetDpi(this).PixelsPerDip)
            .WidthIncludingTrailingWhitespace;

    private void RenderWave()
    {
        if (_preparing && (_levelReceived || Environment.TickCount64 - _shownAtTick > PreparingLimit.TotalMilliseconds))
        {
            _preparing = false;
            SetStatus("話してください");
        }

        // 最新レベルを右端に積み、左へ流す
        Array.Copy(_levels, 1, _levels, 0, BarCount - 1);
        // RMS は小さい値になりがちなので視認しやすい値へ増幅
        _levels[BarCount - 1] = Math.Clamp(_currentLevel * 9.0, 0.04, 1.0);

        double canvasH = WaveCanvas.ActualHeight;
        double canvasW = WaveCanvas.ActualWidth;
        double totalW = BarCount * (BarWidth + BarGap) - BarGap;
        double left = Math.Max(0, (canvasW - totalW) / 2);

        for (int i = 0; i < BarCount; i++)
        {
            double h = Math.Max(3, _levels[i] * canvasH);
            _bars[i].Height = h;
            System.Windows.Controls.Canvas.SetLeft(_bars[i], left + i * (BarWidth + BarGap));
            System.Windows.Controls.Canvas.SetTop(_bars[i], (canvasH - h) / 2);
        }
    }

    /// <summary>
    /// 入力先（前面ウィンドウ）があるモニターの下部中央に配置する。
    /// カーソル位置を基準にすると、入力先が別モニターにある場合に
    /// 関係ないモニターへ出てしまうため、前面ウィンドウを優先する。
    /// </summary>
    private void PositionToCursorMonitor()
    {
        var screen = GetTargetScreen(out var anchor);
        var area = screen.WorkingArea;

        // モニターごとの DPI で WPF 単位 → ピクセルに換算する
        double scale = GetScaleForPoint(anchor.X, anchor.Y);
        int margin = (int)Math.Round(24 * scale);
        // Width・Height は、倍率の違うモニターへ移ると WPF が書き換えるので、元の大きさから毎回計算する
        double textScale = WindowBehavior.TextScale();
        int widthPx = Math.Min((int)Math.Round(BaseWidth * textScale * scale), area.Width - margin * 2);
        int heightPx = (int)Math.Round(BaseHeight * textScale * scale);
        int x = Position == Models.OverlayPosition.BottomRight
            ? area.Right - widthPx - margin
            : area.Left + (area.Width - widthPx) / 2;
        int y = Position == Models.OverlayPosition.TopCenter
            ? area.Top + margin
            : area.Bottom - heightPx - margin;

        var hwnd = new WindowInteropHelper(this).EnsureHandle();
        // 先に移動だけを済ませる。移動と大きさの指定を一度に行うと、倍率の違うモニターへ移ったときに
        // WPF が指定した大きさをさらに拡大・縮小し、半分や 2 倍の大きさで表示されてしまう
        SetWindowPos(hwnd, IntPtr.Zero, area.Left, area.Top, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
        SetWindowPos(hwnd, IntPtr.Zero, x, y, widthPx, heightPx, SWP_NOZORDER | SWP_NOACTIVATE);
        ToastWindow.SetOverlayBounds(Position == Models.OverlayPosition.BottomRight
            ? new System.Drawing.Rectangle(x, y, widthPx, heightPx)
            : null);
    }

    /// <summary>前面ウィンドウのあるモニターを返す。取得できない場合はカーソル位置で代用する。</summary>
    private static System.Windows.Forms.Screen GetTargetScreen(out System.Drawing.Point anchor)
    {
        var hwnd = GetForegroundWindow();
        if (hwnd != IntPtr.Zero && GetWindowRect(hwnd, out var rect))
        {
            anchor = new System.Drawing.Point((rect.left + rect.right) / 2, (rect.top + rect.bottom) / 2);
            return System.Windows.Forms.Screen.FromPoint(anchor);
        }
        anchor = System.Windows.Forms.Cursor.Position;
        return System.Windows.Forms.Screen.FromPoint(anchor);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int left, top, right, bottom; }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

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

    /// <summary>クリック透過・非アクティブ化・Alt+Tab 非表示のウィンドウスタイルを適用する。</summary>
    private void ApplyClickThroughStyles()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
        SetWindowLong(hwnd, GWL_EXSTYLE, ex | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
    }

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const int MDT_EFFECTIVE_DPI = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int x, y; }

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
        int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);
}
