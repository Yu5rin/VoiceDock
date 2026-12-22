using System.Drawing;
using System.Windows.Forms;
using VoiceDock.Models;

namespace VoiceDock.UI;

/// <summary>
/// タスクトレイ常駐アイコン。状態に応じて色を変え、右クリックメニューを提供する。
///
/// メニューは「よく使う順」に並べる。
/// ・いちばん上: 音声入力の開始/停止、直前の入力の取り消し・辞書登録、認識言語
/// ・次: 中身を育てる画面（辞書・定型文・認識履歴）
/// ・次: 設定
/// ・下: たまにしか使わないもの（トラブル解決・ヘルプ）はサブメニューにまとめる
/// 画面が開く項目には「…」を付け、その場で実行される項目と見分けられるようにする。
/// </summary>
public sealed class TrayIconController : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly ToolStripMenuItem _recordItem;
    private readonly ToolStripMenuItem _undoItem;
    private readonly ToolStripMenuItem _registerItem;
    private readonly ToolStripMenuItem _updateAvailableItem;
    private readonly ToolStripSeparator _updateAvailableSeparator;
    private readonly ToolStripMenuItem _languageItem;
    private readonly ToolStripMenuItem _toastActionItem;
    private readonly ToolStripMenuItem _toastCloseItem;
    // Windows の「テキストのサイズ」に合わせた大きさにする
    private readonly Font _menuFont = new("Yu Gothic UI", (float)(9 * WindowBehavior.TextScale()));
    private readonly Font _menuFontBold = new("Yu Gothic UI", (float)(9 * WindowBehavior.TextScale()), FontStyle.Bold);
    private readonly ContextMenuStrip _menu;
    /// <summary>左クリックとダブルクリックを区別するための待ち時間。</summary>
    private readonly System.Windows.Forms.Timer _clickTimer = new() { Interval = SystemInformation.DoubleClickTime };
    private bool _listening;
    private TrayState _state = TrayState.Preparing;

    /// <summary>メニューなどを開く前に使っていたウィンドウ（メニューから開始したときの入力先）。</summary>
    private IntPtr _lastAppWindow;
    private readonly WinEventDelegate _foregroundHandler;
    private readonly IntPtr _foregroundHook;

    /// <summary>メニューから開始/停止を選んだ。引数は、直前まで使っていたウィンドウ。</summary>
    public event Action<IntPtr>? RecordToggleRequested;
    public event Action? UndoRequested;
    public event Action? RegisterLastToDictionaryRequested;
    public event Action? HistoryRequested;
    public event Action<string>? LanguageSelected;
    public event Action? SettingsRequested;
    public event Action? AppRulesRequested;
    public event Action? DictionaryRequested;
    public event Action? SnippetRequested;
    public event Action? LogRequested;
    public event Action? RestartEngineRequested;
    public event Action? DiagnosticsRequested;
    public event Action? OpenDataFolderRequested;
    public event Action? HelpRequested;
    public event Action? AboutRequested;
    public event Action? UpdateCheckRequested;
    public event Action? ExitRequested;

    /// <summary>メニューを開くときに、いまの状態を問い合わせる口（開始できるか・取り消せるか・履歴があるか）。</summary>
    public Func<bool>? CanStart { get; set; }
    public Func<bool>? CanUndo { get; set; }
    public Func<bool>? HasHistory { get; set; }
    /// <summary>認識エンジンを起動できていないか（開始できない理由を項目名に出すため）。</summary>
    public Func<bool>? EngineFailed { get; set; }

    public TrayIconController()
    {
        var menu = _menu = new ContextMenuStrip
        {
            Renderer = new DarkMenuRenderer(),
            ShowImageMargin = false,
            Font = _menuFont,
        };

        // 新しい版が見つかっているときだけ、いちばん上に出す
        _updateAvailableItem = CreateItem("新しい版があります。更新する…", () => UpdateCheckRequested?.Invoke());
        _updateAvailableItem.Font = _menuFontBold;
        _updateAvailableItem.Visible = false;
        _updateAvailableSeparator = new ToolStripSeparator { Visible = false };
        menu.Items.Add(_updateAvailableItem);
        menu.Items.Add(_updateAvailableSeparator);

        _recordItem = CreateItem("音声入力を開始", () => RecordToggleRequested?.Invoke(_lastAppWindow));
        _recordItem.Font = _menuFontBold;
        menu.Items.Add(_recordItem);
        _undoItem = CreateItem("直前の入力を取り消す", () => UndoRequested?.Invoke());
        menu.Items.Add(_undoItem);
        // 誤認識に気づいたその場で辞書に登録できるようにする（辞書は育ててこそ効く）
        _registerItem = CreateItem("直前の入力を辞書に登録…", () => RegisterLastToDictionaryRequested?.Invoke());
        menu.Items.Add(_registerItem);

        // 認識言語。英文メールなどを書くときにすぐ切り替えられるよう、トレイから選べるようにする
        _languageItem = new ToolStripMenuItem("認識言語");
        foreach (var (code, label) in RecognitionLanguages.All)
        {
            var item = new ToolStripMenuItem(label) { Tag = code };
            item.Click += (_, _) => LanguageSelected?.Invoke(code);
            _languageItem.DropDownItems.Add(item);
        }
        ApplyDarkTheme(_languageItem);
        // 選んでいる言語の印を出す場所を確保する
        ((ToolStripDropDownMenu)_languageItem.DropDown).ShowCheckMargin = true;
        menu.Items.Add(_languageItem);

        // 通知はフォーカスを受けないため、キーボードではここから操作する（出ているときだけ表示）
        _toastActionItem = CreateItem("いちばん新しい通知の操作を実行", ToastWindow.RunLatestAction);
        _toastActionItem.Visible = false;
        menu.Items.Add(_toastActionItem);
        _toastCloseItem = CreateItem("通知をすべて閉じる", ToastWindow.CloseAll);
        _toastCloseItem.Visible = false;
        menu.Items.Add(_toastCloseItem);

        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(CreateItem("辞書…", () => DictionaryRequested?.Invoke()));
        menu.Items.Add(CreateItem("定型文…", () => SnippetRequested?.Invoke()));
        menu.Items.Add(CreateItem("認識履歴…", () => HistoryRequested?.Invoke()));

        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(CreateItem("設定…", () => SettingsRequested?.Invoke()));
        menu.Items.Add(CreateItem("アプリ別の設定…", () => AppRulesRequested?.Invoke()));

        menu.Items.Add(new ToolStripSeparator());
        // 文字が入らない・認識しないときに使うものをまとめる
        var trouble = new ToolStripMenuItem("トラブル解決");
        trouble.DropDownItems.Add(CreateItem("動作チェック…", () => DiagnosticsRequested?.Invoke()));
        trouble.DropDownItems.Add(CreateItem("ログ…", () => LogRequested?.Invoke()));
        // ブラウザが落ちたまま戻らないときに、アプリを再起動せず立て直せるようにする
        trouble.DropDownItems.Add(CreateItem("認識エンジンを再起動", () => RestartEngineRequested?.Invoke()));
        trouble.DropDownItems.Add(new ToolStripSeparator());
        trouble.DropDownItems.Add(CreateItem("データの保存先を開く", () => OpenDataFolderRequested?.Invoke()));
        ApplyDarkTheme(trouble);
        menu.Items.Add(trouble);

        var help = new ToolStripMenuItem("ヘルプ");
        help.DropDownItems.Add(CreateItem("使い方（ブラウザで開く）", () => HelpRequested?.Invoke()));
        help.DropDownItems.Add(CreateItem("更新を確認…", () => UpdateCheckRequested?.Invoke()));
        help.DropDownItems.Add(new ToolStripSeparator());
        help.DropDownItems.Add(CreateItem("VoiceDock について…", () => AboutRequested?.Invoke()));
        ApplyDarkTheme(help);
        menu.Items.Add(help);

        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(CreateItem("VoiceDock を終了", () => ExitRequested?.Invoke()));

        // 開くたびに、いま使える項目だけを押せるようにする
        menu.Opening += (_, _) => RefreshAvailability();

        _notifyIcon = new NotifyIcon
        {
            Icon = IconFactory.Get(TrayState.Preparing),
            Text = "VoiceDock - 準備中…",
            Visible = true,
            ContextMenuStrip = menu,
        };
        // 左クリックでも同じメニューを開く。ダブルクリック（設定を開く）と区別するため、少し待ってから開く
        _clickTimer.Tick += (_, _) =>
        {
            _clickTimer.Stop();
            ShowMenu();
        };
        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button != MouseButtons.Left) return;
            _clickTimer.Stop();
            _clickTimer.Start();
        };
        _notifyIcon.MouseDoubleClick += (_, e) =>
        {
            if (e.Button != MouseButtons.Left) return;
            _clickTimer.Stop();
            SettingsRequested?.Invoke();
        };

        // メニューを開くと前面がタスクバーに移るため、それまで使っていたウィンドウを覚えておく
        _foregroundHandler = (_, _, hwnd, _, _, _, _) => RememberAppWindow(hwnd);
        _foregroundHook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero,
            _foregroundHandler, 0, 0, WINEVENT_OUTOFCONTEXT);
        RememberAppWindow(GetForegroundWindow());

        // Windows の配色（タスクバーの明暗）を変えたら、アイコンを描き直す
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
    }

    private void OnUserPreferenceChanged(object? sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
    {
        if (e.Category != Microsoft.Win32.UserPreferenceCategory.General) return;
        try { _notifyIcon.Icon = IconFactory.Get(_state); } catch { /* 描き直せなくても動作に影響しない */ }
    }

    private void ShowMenu()
    {
        // NotifyIcon は右クリックでしかメニューを出さないため、同じ出し方（外側を押すと閉じる）を呼び出す
        var show = typeof(NotifyIcon).GetMethod("ShowContextMenu",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        if (show != null) show.Invoke(_notifyIcon, null);
        else _menu.Show(Cursor.Position);
    }

    /// <summary>タスクバー・通知領域・デスクトップ・このメニュー以外のウィンドウを覚える。</summary>
    private void RememberAppWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !IsWindowVisible(hwnd)) return;
        var name = new System.Text.StringBuilder(128);
        GetClassName(hwnd, name, name.Capacity);
        var cls = name.ToString();
        if (cls is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "NotifyIconOverflowWindow"
            or "TopLevelWindowForOverflowXamlIsland" or "Progman" or "WorkerW") return;
        GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == (uint)Environment.ProcessId && cls.StartsWith("WindowsForms", StringComparison.Ordinal)) return;
        _lastAppWindow = hwnd;
    }

    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;

    private delegate void WinEventDelegate(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild,
        uint thread, uint time);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr module, WinEventDelegate callback,
        uint processId, uint threadId, uint flags);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hook);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, System.Text.StringBuilder name, int maxCount);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    private static ToolStripMenuItem CreateItem(string text, Action onClick)
    {
        var item = new ToolStripMenuItem(text);
        item.Click += (_, _) => onClick();
        return item;
    }

    /// <summary>サブメニューは親の描画設定を引き継がないため、ダーク表示を明示する。</summary>
    private void ApplyDarkTheme(ToolStripMenuItem parent)
    {
        parent.DropDown.Renderer = new DarkMenuRenderer();
        parent.DropDown.Font = _menuFont;
        if (parent.DropDown is ToolStripDropDownMenu dropDown) dropDown.ShowImageMargin = false;
    }

    private void RefreshAvailability()
    {
        try
        {
            // 止めるのはいつでもできる。始めるのは認識エンジンの準備ができてから
            bool canStart = CanStart?.Invoke() ?? true;
            _recordItem.Enabled = _listening || canStart;
            // 押せないときは、理由を項目名で示す
            _recordItem.Text = _listening ? "音声入力を停止"
                : canStart ? "音声入力を開始"
                : EngineFailed?.Invoke() == true ? "音声入力を開始（使えません）"
                : "音声入力を開始（準備中…）";
            _toastActionItem.Visible = ToastWindow.HasAction;
            _toastCloseItem.Visible = ToastWindow.HasVisible;
            _undoItem.Enabled = CanUndo?.Invoke() ?? true;
            _registerItem.Enabled = HasHistory?.Invoke() ?? true;
        }
        catch
        {
            // 状態を読めなくてもメニューは開く
        }
    }

    /// <summary>状態に応じてメニューの「音声入力を開始/停止」表記を切り替える。</summary>
    public void SetListening(bool listening)
    {
        _listening = listening;
        _recordItem.Text = listening ? "音声入力を停止" : "音声入力を開始";
    }

    /// <summary>ホットキーをメニューの右側に表示する（覚えていなくても確かめられるように）。</summary>
    public void SetHotkeys(string record, string? undo)
    {
        _recordItem.ShortcutKeyDisplayString = record;
        _undoItem.ShortcutKeyDisplayString = undo ?? "";
    }

    /// <summary>選択中の認識言語をメニューに反映する。印は暗い背景で見えるように自前で描く。</summary>
    public void SetLanguage(string code)
    {
        _languageItem.Text = $"認識言語: {RecognitionLanguages.LabelOf(code)}";
        foreach (ToolStripMenuItem item in _languageItem.DropDownItems)
        {
            item.Text = RecognitionLanguages.LabelOf((string)item.Tag!);
            item.Checked = (string)item.Tag! == code;
        }
    }

    /// <summary>更新が見つかっていることをメニュー上で示す。</summary>
    public void SetUpdateAvailable(bool available, string? version = null)
    {
        _updateAvailableItem.Text = version != null
            ? $"新しい版 v{version} があります。更新する…"
            : "新しい版があります。更新する…";
        _updateAvailableItem.Visible = available;
        _updateAvailableSeparator.Visible = available;
    }

    public void SetState(TrayState state)
    {
        // 監視から何度も呼ばれるため、変わらないときは何もしない
        if (state == _state) return;
        _state = state;
        _notifyIcon.Icon = IconFactory.Get(state);
        _notifyIcon.Text = state switch
        {
            TrayState.Recording => "VoiceDock - 音声入力中",
            TrayState.Error => "VoiceDock - エラー（右クリック → トラブル解決）",
            TrayState.Preparing => "VoiceDock - 準備中…",
            _ => "VoiceDock - 待機中",
        };
    }

    public void Dispose()
    {
        Microsoft.Win32.SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        if (_foregroundHook != IntPtr.Zero) UnhookWinEvent(_foregroundHook);
        _clickTimer.Dispose();
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _menuFont.Dispose();
        _menuFontBold.Dispose();
    }

    /// <summary>ダークテーマに合わせた右クリックメニューの描画。</summary>
    private sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
    {
        private static readonly Color Fg = Color.FromArgb(232, 232, 234);
        private static readonly Color DisabledFg = Color.FromArgb(124, 124, 134);

        public DarkMenuRenderer() : base(new DarkColorTable()) { }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? Fg : DisabledFg;
            base.OnRenderItemText(e);
        }

        /// <summary>選択中の印。標準の描画は暗い背景で見えないため、明るい線で描く。</summary>
        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            var r = e.ImageRectangle;
            using var pen = new Pen(Fg, Math.Max(1.5f, r.Width / 9f));
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            e.Graphics.DrawLines(pen, new[]
            {
                new PointF(r.Left + r.Width * 0.2f, r.Top + r.Height * 0.52f),
                new PointF(r.Left + r.Width * 0.42f, r.Top + r.Height * 0.74f),
                new PointF(r.Left + r.Width * 0.82f, r.Top + r.Height * 0.3f),
            });
        }

        /// <summary>サブメニューの矢印。標準の色は黒で、暗い背景では見えない。</summary>
        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = e.Item is { Enabled: false } ? DisabledFg : Fg;
            base.OnRenderArrow(e);
        }

        /// <summary>押せない項目は、マウスを載せても選択中の色にしない。</summary>
        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Enabled) return;
            base.OnRenderMenuItemBackground(e);
        }
    }

    private sealed class DarkColorTable : ProfessionalColorTable
    {
        private static readonly Color Bg = Color.FromArgb(35, 35, 40);
        private static readonly Color Hover = Color.FromArgb(55, 55, 62);
        private static readonly Color Border = Color.FromArgb(60, 60, 68);

        public override Color ToolStripDropDownBackground => Bg;
        public override Color ImageMarginGradientBegin => Bg;
        public override Color ImageMarginGradientMiddle => Bg;
        public override Color ImageMarginGradientEnd => Bg;
        public override Color MenuItemSelected => Hover;
        public override Color MenuItemSelectedGradientBegin => Hover;
        public override Color MenuItemSelectedGradientEnd => Hover;
        public override Color MenuItemPressedGradientBegin => Hover;
        public override Color MenuItemPressedGradientMiddle => Hover;
        public override Color MenuItemPressedGradientEnd => Hover;
        // キーボードで選んでいる位置が分かるよう、輪郭は Guide Blue にする
        public override Color MenuItemBorder => Color.FromArgb(106, 165, 255);
        public override Color MenuBorder => Border;
        public override Color SeparatorDark => Border;
        public override Color SeparatorLight => Border;
    }
}
