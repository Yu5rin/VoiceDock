using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using VoiceDock.Models;
using VoiceDock.Services;
using VoiceDock.Services.Haas;
using InputMethod = VoiceDock.Models.InputMethod;

namespace VoiceDock.UI;

/// <summary>
/// 設定画面（ダークテーマ固定・タブ形式・即時反映）。
/// </summary>
public partial class SettingsWindow : Window
{
    private readonly SettingsService _settings;
    private readonly BackupService _backup;
    private readonly ISpeechEngine? _bridge;
    private readonly SettingsHost _host;
    private bool _initializing = true;

    /// <summary>利用者がブラウザの選択を変えて、まだ確定していないか。</summary>
    private bool _browserPending;

    /// <summary>exe の場所に書き込めるか（自動で入れ替えられるか）。開いたときに一度だけ確かめる。</summary>
    private readonly bool _canUpdateInPlace = UpdateService.CanWriteToInstallDir(out _);

    /// <summary>いまキーの入力を待っているホットキーの欄（待っていなければ null）。</summary>
    private TextBox? _capturing;

    /// <summary>マイクの選択肢（先頭は「Windows の既定」＝装置 ID が空）。</summary>
    private readonly List<MicrophoneDevice> _micChoices = new();

    /// <summary>一覧を作り直している間は、選択の変化を設定に書かない。</summary>
    private bool _buildingMicList;

    /// <summary>選んでいるマイクが、一覧に見つからないか。</summary>
    private bool _micMissing;

    /// <summary>上部の「確認する」で移る先（タブと、その中の部品）。</summary>
    private (int Tab, FrameworkElement Target) _statusJump;

    /// <summary>最後に開いていたタブ（開き直したときに、同じ場所を出す）。</summary>
    private static int _lastTab;

    /// <summary>開いたときの設定。「開いたときの状態に戻す」に使う。</summary>
    private readonly AppSettings _opened;
    private string _openedKey;

    /// <summary>実際の状態（ホットキー・ブラウザ・認識の方式）を映し直すタイマー。</summary>
    private readonly DispatcherTimer _statusTimer;

    public SettingsWindow(SettingsService settings, BackupService backup, ISpeechEngine? bridge, SettingsHost host)
    {
        InitializeComponent();
        WindowBehavior.Attach(this, "Settings", closeOnEscape: false);   // Esc は「閉じる」ボタン（IsCancel）が受ける
        _settings = settings;
        _backup = backup;
        _bridge = bridge;
        _host = host;
        // 作業領域より高いと下の帯がタスクバーに隠れるため、開くときに高さを抑える
        Height = Math.Max(MinHeight, Math.Min(Height, SystemParameters.WorkArea.Height));
        _opened = settings.Current.Clone();
        _openedKey = ComparisonKey(_opened);

        // ホットキーの入力を待っている途中で、閉じる・別の画面へ移る・別の場所を押すと、待つのをやめる
        Closed += (_, _) => EndCapture();
        Deactivated += (_, _) => EndCapture();
        PreviewMouseDown += Window_PreviewMouseDown;

        BuildMicList(bridge?.Microphones ?? Array.Empty<MicrophoneDevice>());
        if (bridge != null)
        {
            bridge.MicrophonesReported += OnMicrophonesReported;
            Closed += (_, _) => bridge.MicrophonesReported -= OnMicrophonesReported;
            if (bridge.IsConnected)
            {
                _micListEngine = settings.Current.SpeechEngine;
                _ = bridge.RequestMicrophonesAsync();
            }
        }

        HotkeyBox.Text = HotkeySpec.Display(settings.Current.Hotkey);
        UndoHotkeyBox.Text = HotkeySpec.Display(settings.Current.UndoHotkey);
        StartupCheck.IsChecked = settings.Current.StartupEnabled;

        HotkeyModeCombo.Items.Add("押すたびに開始・停止を切り替える");
        HotkeyModeCombo.Items.Add("押している間だけ音声入力する");
        HotkeyModeCombo.SelectedIndex = settings.Current.HotkeyMode == HotkeyMode.PushToTalk ? 1 : 0;

        foreach (var sec in AppSettings.SilenceAutoStopChoices)
            SilenceCombo.Items.Add(sec == 0 ? "自動では止めない" : $"{sec} 秒");
        SilenceCombo.SelectedIndex = Math.Max(0,
            Array.IndexOf(AppSettings.SilenceAutoStopChoices, settings.Current.SilenceAutoStopSeconds));

        OverlayCombo.Items.Add("画面の下・中央");
        OverlayCombo.Items.Add("画面の上・中央");
        OverlayCombo.Items.Add("画面の右下");
        OverlayCombo.Items.Add("表示しない");
        OverlayCombo.SelectedIndex = settings.Current.OverlayPosition switch
        {
            OverlayPosition.TopCenter => 1,
            OverlayPosition.BottomRight => 2,
            OverlayPosition.Hidden => 3,
            _ => 0,
        };

        WidthCombo.Items.Add("認識結果のまま");
        WidthCombo.Items.Add("半角にそろえる（例: ３時 → 3時）");
        WidthCombo.Items.Add("全角にそろえる（例: 3時 → ３時）");
        WidthCombo.SelectedIndex = settings.Current.CharacterWidth switch
        {
            CharacterWidth.Half => 1,
            CharacterWidth.Full => 2,
            _ => 0,
        };

        NewlineCombo.Items.Add("Shift+Enter（おすすめ。ほとんどのアプリで改行になります）");
        NewlineCombo.Items.Add("Enter（Shift+Enter が効かないアプリ向け）");
        NewlineCombo.Items.Add("Alt+Enter（Excel のセル内改行）");
        NewlineCombo.SelectedIndex = settings.Current.NewlineMode switch
        {
            NewlineMode.Enter => 1,
            NewlineMode.AltEnter => 2,
            _ => 0,
        };

        foreach (var (_, label) in RecognitionLanguages.All)
            LanguageCombo.Items.Add(label);
        LanguageCombo.SelectedIndex = Math.Max(0,
            RecognitionLanguages.All.ToList().FindIndex(l => l.Code == settings.Current.RecognitionLanguage));

        EngineCombo.Items.Add("ブラウザ（Edge / Chrome の音声認識）");
        EngineCombo.Items.Add("Haas（この PC の中で認識。日本語のみ）");
        EngineCombo.SelectedIndex = settings.Current.SpeechEngine == SpeechEngineKind.Haas ? 1 : 0;
        ModelManualText.Text = $"配布ページ: {HaasModelStore.SourcePage}\n置き場所: {host.Installer.Store.Directory}";

        BrowserCombo.Items.Add("既定のブラウザに合わせる");
        BrowserCombo.Items.Add("Microsoft Edge");
        BrowserCombo.Items.Add("Google Chrome");
        BrowserCombo.SelectedIndex = settings.Current.Browser switch
        {
            BrowserChoice.Edge => 1,
            BrowserChoice.Chrome => 2,
            _ => 0,
        };

        KeepPunctuationCheck.IsChecked = !settings.Current.RemoveRecognizerPunctuation;
        AutoPeriodCheck.IsChecked = settings.Current.AutoPeriod;

        InputMethodCombo.Items.Add("キー入力として送る（おすすめ）");
        InputMethodCombo.Items.Add("貼り付けで入れる（クリップボードを使う）");
        InputMethodCombo.SelectedIndex = settings.Current.InputMethod == InputMethod.Clipboard ? 1 : 0;

        RemoveSpacesCheck.IsChecked = settings.Current.RemoveSpaces;
        QuestionCheck.IsChecked = settings.Current.QuestionByIntonation;
        KanjiNumberCheck.IsChecked = settings.Current.KanjiToArabic;
        AutoUpdateCheck.IsChecked = settings.Current.AutoApplyUpdate;
        VoiceCommandsCheck.IsChecked = settings.Current.VoiceCommandsEnabled;
        KeyCommandsCheck.IsChecked = settings.Current.KeyCommandsEnabled;
        RemoveFillersCheck.IsChecked = settings.Current.RemoveFillers;
        SnippetsCheck.IsChecked = settings.Current.SnippetsEnabled;
        UndoCheck.IsChecked = settings.Current.UndoEnabled;
        SuggestUndoCheck.IsChecked = settings.Current.SuggestFrequentUndo;
        HoldTextCheck.IsChecked = settings.Current.HoldTextWithoutInputField;
        SoundCheck.IsChecked = settings.Current.SoundFeedback;
        LocalRecognitionCheck.IsChecked = settings.Current.PreferLocalRecognition;
        LogRecognitionCheck.IsChecked = settings.Current.LogRecognitionText;

        UpdateModeCombo.Items.Add("起動のたびに確認する（おすすめ）");
        UpdateModeCombo.Items.Add("起動時に確認する（1 日 1 回まで）");
        UpdateModeCombo.Items.Add("自動では確認しない（手動のみ）");
        UpdateModeCombo.SelectedIndex = settings.Current.UpdateCheckMode switch
        {
            UpdateCheckMode.DailyOnStartup => 1,
            UpdateCheckMode.Manual => 2,
            _ => 0,
        };
        // どこへ通信するのかが利用者から見えるようにする
        UpdateUrlText.Text = "・音声の認識: ブラウザの音声認識サービス（この PC の中での認識に切り替えられます）\n" +
                             "　Haas を選んでいる間は、音声を外部へ送りません\n" +
                             $"・Haas のモデルのダウンロード（選んだときだけ）: {HaasModelStore.SourcePage}\n" +
                             $"・新しい版の確認とダウンロード: {settings.Current.UpdateApiUrl}";

        DataFolderText.Text = AppPaths.Root + (AppPaths.IsPortable
            ? "\nVoiceDock.exe とこのフォルダーを一緒に写すと、別の PC へ引っ越せます"
            : "\nVoiceDock.exe の場所に書き込めないため、ここに保存しています");

        VersionText.Text = $"VoiceDock v{UpdateService.CurrentVersion}";

        BrowserCombo.SelectionChanged += BrowserCombo_SelectionChanged;
        BrowserCombo.DropDownClosed += (_, _) => CommitBrowser();
        BrowserCombo.IsKeyboardFocusWithinChanged += (_, _) =>
        {
            if (!BrowserCombo.IsKeyboardFocusWithin && !BrowserCombo.IsDropDownOpen) CommitBrowser();
        };
        BrowserCombo.PreviewKeyDown += (_, e) => { if (e.Key == Key.Enter) CommitBrowser(); };
        Closed += (_, _) => CommitBrowser();

        Tabs.SelectedIndex = _lastTab;
        Closed += (_, _) => _lastTab = Tabs.SelectedIndex;

        // 読み上げソフトに、各項目の下の説明も伝える
        AutomationProperties.SetHelpText(InputMethodCombo, "文字が入らないアプリでは、貼り付けで入れるをお試しください");
        // F19: Alt+1〜6 でタブを切り替える
        PreviewKeyDown += (_, e) =>
        {
            if (Keyboard.Modifiers != ModifierKeys.Alt || _capturing != null) return;
            int index = e.SystemKey - Key.D1;
            if (index < 0 || index >= Tabs.Items.Count) return;
            Tabs.SelectedIndex = index;
            ((TabItem)Tabs.Items[index]).Focus();
            e.Handled = true;
        };
        for (int i = 0; i < Tabs.Items.Count; i++)
        {
            // ToolTip を TabItem に付けると、タブの中身のどこでも出てしまうため、見出しの文字に付ける
            var tab = (TabItem)Tabs.Items[i];
            var name = (string)tab.Header;
            tab.Header = new TextBlock { Text = name, ToolTip = $"Alt+{i + 1}" };
            AutomationProperties.SetName(tab, name);
        }
        AutomationProperties.SetHelpText(NewlineCombo, "Shift+Enter は、Enter で送信するチャットでも誤って送信しません");

        UpdateHotkeyButtonNames();
        UpdateDependentItems();
        RefreshStatus();
        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _statusTimer.Tick += (_, _) => RefreshStatus();
        _statusTimer.Start();
        Closed += (_, _) => _statusTimer.Stop();

        _initializing = false;

        // トレイメニューから認識言語を切り替えた場合も、開いている画面の表示を合わせる
        _settings.Changed += OnSettingsChanged;
        Closed += (_, _) => _settings.Changed -= OnSettingsChanged;
    }

    // ───────── 実際の状態と、項目どうしの関係 ─────────

    /// <summary>ほかの項目や状況によって働かない項目を、選べなくして理由を出す。</summary>
    private void UpdateDependentItems()
    {
        var s = _settings.Current;
        bool japanese = s.RecognitionLanguage == RecognitionLanguages.Japanese;

        bool haas = s.SpeechEngine == SpeechEngineKind.Haas;
        SetVisible(BrowserPanel, !haas);
        LanguageCombo.IsEnabled = !haas;
        QuestionCheck.IsEnabled = !haas;   // 声の高さは認識用ブラウザのページで調べている
        EngineNote.Text = haas
            ? "音声は外部へ送りません。ブラウザも起動しません。メモリを約 1GB 使います"
            : "Haas は音声を外部へ送らずに認識します。使うには、モデル（約 690MB）のダウンロードが必要です";

        UndoOptions.IsEnabled = s.UndoEnabled;
        UndoHotkeyLabel.Opacity = s.UndoEnabled ? 1 : 0.5;

        JapaneseOnly.IsEnabled = japanese;
        WidthLabel.Opacity = japanese ? 1 : 0.5;
        SetVisible(JapaneseOnlyNote, !japanese);
        SetVisible(PunctuationWarning, japanese && !s.VoiceCommandsEnabled && s.RemoveRecognizerPunctuation && !s.AutoPeriod);
        KeepPunctuationCheck.IsEnabled = japanese;
        SetVisible(KeepPunctuationNote, !japanese);
        var example = japanese
            ? "今日は雨ですが" + (s.RemoveRecognizerPunctuation ? "" : "、") + "行きます" + (s.AutoPeriod ? "。" : "")
            : "It is raining" + (s.AutoPeriod ? "." : "");
        PunctuationExample.Text = japanese
            ? $"例: 「今日は雨ですが、行きます。」と認識されると「{example}」と入ります"
            : $"例: 「It is raining.」と認識されると「{example}」と入ります";

        // 認識言語に合わせて、話す言葉を書き換える
        UndoCheck.Content = japanese ? "取り消しを使う（「とりけし」「戻して」と話すか、ホットキーで）"
            : "取り消しを使う（「undo」「scratch that」と話すか、ホットキーで）";
        VoiceCommandsCheck.Content = japanese ? "記号・改行と、音声入力を止める言葉（「終了」など）を使う"
            : "記号・改行と、音声入力を止める言葉（「stop listening」など）を使う";
        KeyCommandsCheck.Content = japanese ? "キー操作の言葉（「送信」で Enter など）を使う"
            : "キー操作の言葉（「send」で Enter など）を使う";
        VoiceCommandExpander.Header = "記号・改行の言葉を見る" + (s.VoiceCommandsEnabled ? "" : "（いまはオフ）");
        KeyCommandExpander.Header = "キー操作の言葉を見る" + (s.KeyCommandsEnabled ? "" : "（いまはオフ）");

        int rules = s.AppInputMethods.Keys.Concat(s.AppNewlineModes.Keys).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        AppRulesNote.Text = rules == 0 ? "特定のアプリだけ、文字の入れ方と改行のキーを変えられます"
            : $"{rules} 個のアプリは、ここと別の設定で動きます";

        LogNote.Style = (Style)FindResource(s.LogRecognitionText ? "WarnText" : "SubText");
        LogNote.Text = s.LogRecognitionText
            ? "注意: 入力した内容そのもの（顧客名なども）が、30 日間ファイルに残ります"
            : "オンにすると入力した内容がファイルに残ります。以前の記録はログの画面で消せます";

        var key = HotkeySpec.Display(s.Hotkey);
        TryNote.Text = s.HotkeyMode == HotkeyMode.PushToTalk
            ? $"この欄をクリックし、{key} を押している間だけ話します。離すと止まります"
            : $"この欄をクリックし、{key} を押して話します。もう一度押すと止まります";

        BuildCommandTables(japanese);

        string? why = s.UpdateCheckMode == UpdateCheckMode.Manual ? "新しい版を自動では確認しないため、選べません"
            : !_canUpdateInPlace ? "VoiceDock.exe の場所に書き込めないため、選べません"
            : null;
        AutoUpdateCheck.IsEnabled = why == null;
        AutoUpdateNote.Text = why ?? "音声入力をせず、PC の操作が 2 分以上無いときに入れ替えます";

        // 読み上げソフトに、各項目の下の説明や、選べない理由も伝える（F16）
        AutomationProperties.SetHelpText(AutoUpdateCheck, AutoUpdateNote.Text);
        AutomationProperties.SetHelpText(TryBox, TryNote.Text);
        AutomationProperties.SetHelpText(KeepPunctuationCheck,
            japanese ? PunctuationExample.Text : KeepPunctuationNote.Text + "。" + PunctuationExample.Text);
        AutomationProperties.SetHelpText(AutoPeriodCheck, PunctuationExample.Text);
        AutomationProperties.SetHelpText(LogRecognitionCheck, LogNote.Text);
        AutomationProperties.SetHelpText(LocalRecognitionCheck, LocalNote(s));
        AutomationProperties.SetHelpText(KanjiNumberCheck, japanese ? "" : JapaneseOnlyNote.Text);
        AutomationProperties.SetHelpText(QuestionCheck, "声の高さはこの PC の中で調べます。付かないことや、余分に付くことがあります");
        AutomationProperties.SetHelpText(SnippetsCheck, "辞書は誤認識を直し、定型文は短い言葉を話すと長い文章を入れます");

        SetVisible(RevertButton, ComparisonKey(s) != _openedKey);
    }

    /// <summary>2 つの設定で違っている項目の、画面上の名前。</summary>
    private static List<string> ChangedItems(AppSettings before, AppSettings after)
    {
        var names = new Dictionary<string, string>
        {
            [nameof(AppSettings.Hotkey)] = "音声入力のホットキー",
            [nameof(AppSettings.HotkeyMode)] = "ホットキーの動作",
            [nameof(AppSettings.UndoHotkey)] = "取り消しのホットキー",
            [nameof(AppSettings.UndoEnabled)] = "取り消し",
            [nameof(AppSettings.HoldTextWithoutInputField)] = "入力欄をクリックしたときに入れる",
            [nameof(AppSettings.SuggestFrequentUndo)] = "辞書への登録の提案",
            [nameof(AppSettings.MicrophoneDeviceId)] = "マイク",
            [nameof(AppSettings.MicrophoneLabel)] = "マイク",
            [nameof(AppSettings.RecognitionLanguage)] = "認識言語",
            [nameof(AppSettings.SilenceAutoStopSeconds)] = "自動で止めるまでの時間",
            [nameof(AppSettings.OverlayPosition)] = "表示の位置",
            [nameof(AppSettings.SoundFeedback)] = "操作音",
            [nameof(AppSettings.InputMethod)] = "文字の入れ方",
            [nameof(AppSettings.NewlineMode)] = "改行のキー",
            [nameof(AppSettings.AppInputMethods)] = "アプリ別の設定",
            [nameof(AppSettings.AppNewlineModes)] = "アプリ別の設定",
            [nameof(AppSettings.RemoveRecognizerPunctuation)] = "句読点",
            [nameof(AppSettings.AutoPeriod)] = "句読点",
            [nameof(AppSettings.QuestionByIntonation)] = "語尾の「？」",
            [nameof(AppSettings.KanjiToArabic)] = "漢数字",
            [nameof(AppSettings.RemoveSpaces)] = "半角スペース",
            [nameof(AppSettings.RemoveFillers)] = "つなぎ言葉",
            [nameof(AppSettings.CharacterWidth)] = "英数字の幅",
            [nameof(AppSettings.VoiceCommandsEnabled)] = "音声コマンド",
            [nameof(AppSettings.KeyCommandsEnabled)] = "キー操作の言葉",
            [nameof(AppSettings.SnippetsEnabled)] = "定型文を使うか",
            [nameof(AppSettings.SpeechEngine)] = "認識方式",
            [nameof(AppSettings.Browser)] = "使うブラウザ",
            [nameof(AppSettings.PreferLocalRecognition)] = "この PC の中での認識",
            [nameof(AppSettings.LogRecognitionText)] = "ログへの記録",
            [nameof(AppSettings.StartupEnabled)] = "自動起動",
            [nameof(AppSettings.UpdateCheckMode)] = "新しい版の確認",
            [nameof(AppSettings.AutoApplyUpdate)] = "自動での入れ替え",
        };
        var changed = new List<string>();
        foreach (var (property, label) in names)
        {
            var info = typeof(AppSettings).GetProperty(property)!;
            if (System.Text.Json.JsonSerializer.Serialize(info.GetValue(before)) !=
                System.Text.Json.JsonSerializer.Serialize(info.GetValue(after)) && !changed.Contains(label))
                changed.Add(label);
        }
        if (changed.Count == 0) changed.Add("その他の設定");
        return changed;
    }

    /// <summary>「開いたときから変わったか」を比べるための文字列（画面の位置や確認の日時は含めない）。</summary>
    private static string ComparisonKey(AppSettings settings)
    {
        var copy = settings.Clone();
        copy.WindowPlacements = new();
        copy.LastUpdateCheckUtc = null;
        copy.SkippedVersion = null;   // 更新の画面で選ぶもので、この画面では変えない
        return System.Text.Json.JsonSerializer.Serialize(copy);
    }

    private bool? _commandTableJapanese;

    private void BuildCommandTables(bool japanese)
    {
        if (_commandTableJapanese == japanese) return;
        _commandTableJapanese = japanese;

        FillTable(VoiceCommandTable, japanese
            ? new[]
            {
                ("改行／スペース／タブ", "改行・空白・タブ"),
                ("まる／てん", "。／、"),
                ("びっくり／はてな", "！／？"),
                ("アットマーク／コロン／スラッシュ／ハイフン", "@ : / -"),
                ("アンダーバー／ドット／かっこ／矢印 など", "記号"),
                ("終了／音声入力終了／ストップ", "音声入力を止める"),
            }
            : new[]
            {
                ("new line / new paragraph", "改行"),
                ("period / comma / question mark", ". , ?"),
                ("stop listening / stop dictation", "音声入力を止める"),
            });
        FillTable(KeyCommandTable, japanese
            ? new[]
            {
                ("送信／エンター", "Enter"),
                ("全選択", "Ctrl+A"),
                ("コピー／切り取り／貼り付け", "Ctrl+C / X / V"),
                ("一文字消す／バックスペース", "BackSpace"),
            }
            : new[]
            {
                ("press enter / send", "Enter"),
                ("select all", "Ctrl+A"),
                ("copy / cut / paste", "Ctrl+C / X / V"),
                ("backspace", "BackSpace"),
            });
    }

    /// <summary>「話す言葉 → 入るもの」の 2 列の表を作る。</summary>
    private void FillTable(Grid table, (string Say, string Result)[] rows)
    {
        table.Children.Clear();
        table.RowDefinitions.Clear();
        table.ColumnDefinitions.Clear();
        table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
        table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        void Add(string text, int row, int column, string style)
        {
            var block = new TextBlock { Text = text, Style = (Style)FindResource(style), Margin = new Thickness(0, 2, 12, 2), TextWrapping = TextWrapping.Wrap };
            Grid.SetRow(block, row);
            Grid.SetColumn(block, column);
            table.Children.Add(block);
        }

        table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Add("話す言葉", 0, 0, "FieldLabel");
        Add("入るもの", 0, 1, "FieldLabel");
        for (int i = 0; i < rows.Length; i++)
        {
            table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Add(rows[i].Say, i + 1, 0, "SubText");
            Add(rows[i].Result, i + 1, 1, "SubText");
        }
    }

    private void RefreshStatus()
    {
        var s = _settings.Current;
        var status = _host.GetStatus();

        // 入力を待っている間は、登録をいったん外しているため判定しない
        if (_capturing == null)
        {
            SetVisible(HotkeyStatus, !status.HotkeyRegistered);
            SetVisible(UndoHotkeyStatus, s.UndoEnabled && !status.UndoHotkeyRegistered);
        }

        var mic = _bridge?.CurrentMicrophone;
        SetText(MicrophoneText, mic is { Length: > 0 } ? $"最後に使ったマイク: {mic}" : "最後に使ったマイク: 音声入力を一度行うと表示されます");

        var wanted = s.Browser switch { BrowserChoice.Edge => "Microsoft Edge", BrowserChoice.Chrome => "Google Chrome", _ => null };
        SetText(BrowserStatus, status.Restarting ? "ブラウザを起動し直しています…"
            : status.BrowserName == null ? "いま使っているブラウザ: なし"
            : wanted != null && wanted != status.BrowserName ? $"{wanted} が見つからないため、{status.BrowserName} を使っています"
            : $"いま使っているブラウザ: {status.BrowserName}");
        // 認識方式を切り替えたら、その方式から見えるマイクの一覧に入れ替える
        if (_bridge is { IsConnected: true } && _micListEngine != s.SpeechEngine)
        {
            _micListEngine = s.SpeechEngine;
            _ = _bridge.RequestMicrophonesAsync();
        }
        UpdateModelState(s);
        UpdateMicWarning();
        UpdateReadyState(s, status);

        // 認識用ページから返事が無いまま「調べています」が残らないようにする
        if (_micRefreshRequested && DateTime.UtcNow - _micRefreshStarted > TimeSpan.FromSeconds(8))
        {
            _micRefreshRequested = false;
            SetText(MicRefreshNote, MicRefreshFailed);
        }
        SetText(LocalNoteText, LocalNote(s));

        var mode = _bridge?.LastRecognitionMode;
        SetText(ModeStatus, mode == null ? "実際の認識の方式: 音声入力を一度行うと表示されます"
            : mode == "local" ? "前回の音声入力: この PC の中で認識しました"
            : "前回の音声入力: クラウドで認識しました");
        var cloudReason = mode switch
        {
            "downloading" => "言語パックを取得中のため、音声はクラウドへ送られています。",
            "unsupported" => "このブラウザや言語は対応していないため、音声はクラウドへ送られています。",
            _ => null,
        };
        if (cloudReason != null) SetText(ModeWarning, cloudReason);
        SetVisible(ModeWarning, s.PreferLocalRecognition && cloudReason != null);
    }

    /// <summary>
    /// 上部の「話せます」の欄。どのタブにいても問題に気づけるように、ほかのタブに出している注意も
    /// ここに 1 行で示し、該当する項目へ移れるようにする。
    /// </summary>
    private void UpdateReadyState(AppSettings s, SettingsStatus status)
    {
        var problems = new List<(string Text, int Tab, FrameworkElement Target)>();
        bool ready = !status.Restarting && !status.EngineFailed && _bridge is { IsConnected: true };
        bool haas = s.SpeechEngine == SpeechEngineKind.Haas;
        var engineName = haas ? "Haas" : "音声認識（Edge / Chrome）";
        if (haas && status.EngineFailed)
            problems.Add((_host.Installer.Store.IsInstalled ? HaasEngine.RuntimeMissing ? "使えません: Visual C++ 再頒布可能パッケージ（x64）が必要です" : "使えません: Haas のモデルを読み込めません"
                : "使えません: Haas のモデルがありません", PrivacyTab, ModelButton));
        if (ready)
        {
            var micError = _bridge?.LastMicError;
            if (micError == "audio-capture")
                problems.Add(("話せません: マイクから音声を取り込めません", VoiceTab, MicCombo));
            else if (micError != null)
                problems.Add(("話せません: マイクの使用が許可されていません", VoiceTab, MicCombo));
            if (!status.HotkeyRegistered && _capturing == null)
                problems.Add(("ホットキーが使えません（トレイメニューからは始められます）", VoiceTab, HotkeyChangeButton));
            if (micError == null && _micMissing)
                problems.Add(("話せますが、選んだマイクが見つからないため、既定のマイクを使います", VoiceTab, MicCombo));
            if (s.UndoEnabled && !status.UndoHotkeyRegistered && _capturing == null)
                problems.Add(("話せますが、取り消しのホットキーが使えません", InputTab, UndoHotkeyChangeButton));
            if (!haas && s.PreferLocalRecognition && _bridge?.LastRecognitionMode is "downloading" or "unsupported")
                problems.Add(("話せますが、音声はクラウドへ送られています", PrivacyTab, LocalRecognitionCheck));
        }

        var key = HotkeySpec.Display(s.Hotkey);
        var before = ReadyText.Text;
        SetText(ReadyText, status.Restarting ? $"{engineName}を準備しています…"
            : status.EngineFailed && !haas ? "使えません: 音声認識（Edge / Chrome）を起動できていません"
            : !ready && !status.EngineFailed ? $"{engineName}を準備しています…"
            : problems.Count > 0 ? problems[0].Text + (problems.Count > 1 ? $"（ほか {problems.Count - 1} 件）" : "")
            : s.HotkeyMode == HotkeyMode.PushToTalk ? $"話せます。{key} を押している間、音声入力します"
            : $"話せます。{key} で音声入力を始めます");
        ReadyText.Foreground = (System.Windows.Media.Brush)FindResource(
            status.Restarting ? "SubFgBrush"
            : status.EngineFailed || problems.Count > 0 ? "WarnBrush"
            : ready ? "SuccessBrush" : "SubFgBrush");
        SetVisible(RestartEngineButton, status.EngineFailed && !status.Restarting);
        SetVisible(StatusJumpButton, problems.Count > 0);
        if (problems.Count > 0)
        {
            _statusJump = (problems[0].Tab, problems[0].Target);
            AutomationProperties.SetName(StatusJumpButton, "確認する: " + problems[0].Text);
        }
        if (ReadyText.Text != before) Announce(ReadyText);
    }

    // タブの並び順（XAML と合わせる）
    private const int VoiceTab = 0;
    private const int InputTab = 1;
    private const int PrivacyTab = 4;

    private void StatusJump_Click(object sender, RoutedEventArgs e)
    {
        var (tab, target) = _statusJump;
        Tabs.SelectedIndex = tab;
        // タブの中身が組み立てられてから、項目まで送る
        Dispatcher.BeginInvoke(() =>
        {
            target.BringIntoView();
            target.Focus();
        }, DispatcherPriority.Loaded);
    }

    /// <summary>マイクの欄の下の注意（使えない・見つからない）。</summary>
    private void UpdateMicWarning()
    {
        var text = _bridge?.LastMicError switch
        {
            "audio-capture" => "マイクから音声を取り込めません。マイクの接続と、Windows のサウンド設定を確認してください。",
            "not-allowed" or "service-not-allowed" =>
                "マイクの使用が許可されていません。Windows の設定（プライバシーとセキュリティ → マイク）と、認識用ブラウザのマイクの許可を確認してください。",
            _ => _micMissing
                ? "選んでいたマイクが見つかりません。つなぎ直すか、別のマイクを選んでください（それまでは Windows の既定のマイクで認識します）。"
                : null,
        };
        if (text != null) SetText(MicWarning, text);
        SetVisible(MicWarning, text != null);
    }

    /// <summary>内容が変わったことを読み上げソフトに知らせる（WPF は自動では知らせない）。</summary>
    private static void Announce(UIElement element) =>
        UIElementAutomationPeer.CreatePeerForElement(element)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);

    private static void SetText(TextBlock block, string text)
    {
        if (block.Text != text) block.Text = text;
    }

    /// <summary>表示を切り替える。注意の文が現れたときは、読み上げソフトに知らせる。</summary>
    private static void SetVisible(UIElement element, bool visible)
    {
        var wanted = visible ? Visibility.Visible : Visibility.Collapsed;
        if (element.Visibility == wanted) return;
        element.Visibility = wanted;
        if (visible && element is TextBlock block && AutomationProperties.GetLiveSetting(block) != AutomationLiveSetting.Off)
        {
            UIElementAutomationPeer.CreatePeerForElement(block)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }
    }

    /// <summary>マイクの一覧を最後に頼んだ認識方式。</summary>
    private SpeechEngineKind? _micListEngine;

    /// <summary>Haas のモデルの状態（あるか、ダウンロードの進み具合）を映す。</summary>
    private void UpdateModelState(AppSettings s)
    {
        var installer = _host.Installer;
        bool installed = installer.Store.IsInstalled;
        const double mb = 1_000_000;
        if (installer.IsDownloading)
        {
            var p = installer.Progress;
            ModelProgress.Maximum = Math.Max(1, p.Total);
            ModelProgress.Value = p.Received;
            // 毎秒変わる数字は、読み上げソフトには知らせない
            SetText(ModelStatus, $"Haas のモデルをダウンロードしています… {p.Received / mb:F0} / {p.Total / mb:F0} MB" +
                                 (installer.SwitchWhenDone ? "（終わると Haas に切り替わります）" : ""));
        }
        else
        {
            SetText(ModelStatus, installed ? $"Haas のモデル: 入っています（{HaasModelStore.TotalBytes / mb:F0} MB）" : "Haas のモデル: 入っていません");
        }
        SetVisible(ModelProgress, installer.IsDownloading);
        if (installer.Error != null) SetText(ModelError, $"ダウンロードできませんでした。{installer.Error}もう一度押すと、続きから始めます。");
        SetVisible(ModelError, installer.Error != null && !installer.IsDownloading && !installed);
        var label = installer.IsDownloading ? "ダウンロードを中止" : installed ? "モデルを削除…" : "モデルをダウンロード";
        if (!Equals(ModelButton.Content, label)) ModelButton.Content = label;

        // ダウンロードが終わって切り替わったときや、削除で戻ったときに、選択を合わせる
        int index = s.SpeechEngine == SpeechEngineKind.Haas ? 1 : 0;
        if (EngineCombo.SelectedIndex == index || EngineCombo.IsDropDownOpen) return;
        bool before = _initializing;
        _initializing = true;
        EngineCombo.SelectedIndex = index;
        _initializing = before;
    }

    private void EngineCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        var kind = EngineCombo.SelectedIndex == 1 ? SpeechEngineKind.Haas : SpeechEngineKind.Browser;
        if (kind == _settings.Current.SpeechEngine) return;
        if (kind == SpeechEngineKind.Browser || _host.Installer.Store.IsInstalled)
        {
            _settings.Update(s => s.SpeechEngine = kind);
            return;
        }
        // 一覧が閉じてから確認を出す
        Dispatcher.BeginInvoke(() =>
        {
            if (_host.Installer.IsDownloading || MessageDialog.Show(this, "Haas のモデルのダウンロード",
                    "Haas を使うには、モデル（約 690MB）を Hugging Face からダウンロードします。\n" +
                    "終わると自動で Haas に切り替わります。それまでは、いまの方式で音声入力できます。",
                    MessageDialogKind.Info, "ダウンロードする", "キャンセル"))
                _host.Installer.Start(switchWhenDone: true);
            RefreshStatus();
        }, DispatcherPriority.Background);
    }

    private void ModelButton_Click(object sender, RoutedEventArgs e)
    {
        var installer = _host.Installer;
        if (installer.IsDownloading) installer.Cancel();
        else if (!installer.Store.IsInstalled) installer.Start(switchWhenDone: false);
        else if (MessageDialog.Show(this, "Haas のモデルの削除",
                     "Haas のモデルを削除します。もう一度使うには、ダウンロードし直す必要があります。" +
                     (_settings.Current.SpeechEngine == SpeechEngineKind.Haas
                         ? "\n認識方式は「ブラウザ」に戻り、音声はブラウザの音声認識サービスへ送られるようになります。" : ""),
                     MessageDialogKind.Danger, "削除する", "キャンセル"))
            _host.DeleteModel();
        RefreshStatus();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void OpenDataFolder_Click(object sender, RoutedEventArgs e) => _host.OpenDataFolder();

    private void Help_Click(object sender, RoutedEventArgs e) => _host.OpenHelp();

    private void Diagnostics_Click(object sender, RoutedEventArgs e) => _host.OpenDiagnostics();

    private void RestartEngine_Click(object sender, RoutedEventArgs e) => _host.RestartBrowser();

    private void OverlayCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        var position = OverlayCombo.SelectedIndex switch
        {
            1 => OverlayPosition.TopCenter,
            2 => OverlayPosition.BottomRight,
            3 => OverlayPosition.Hidden,
            _ => OverlayPosition.BottomCenter,
        };
        _settings.Update(s => s.OverlayPosition = position);
    }

    private void OnSettingsChanged(AppSettings s) => Dispatcher.BeginInvoke(() =>
    {
        UpdateDependentItems();
        RefreshStatus();
        int index = RecognitionLanguages.All.ToList().FindIndex(l => l.Code == s.RecognitionLanguage);
        if (index < 0 || LanguageCombo.SelectedIndex == index) return;
        _initializing = true;
        LanguageCombo.SelectedIndex = index;
        _initializing = false;
    });

    /// <summary>
    /// ブラウザの切り替えは認識エンジンの再起動を伴うため、矢印キーで見て回る間は確定しない。
    /// 一覧を閉じた・Enter を押した・別の項目へ移ったときに確定する。
    /// </summary>
    private void BrowserCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        _browserPending = true;
        if (!BrowserCombo.IsDropDownOpen && !BrowserCombo.IsKeyboardFocusWithin) CommitBrowser();
    }

    private void CommitBrowser()
    {
        // 利用者が選び直したときだけ書く（初期化などで設定が変わった後に、画面の古い値を書き戻さないように）
        if (_initializing || !_browserPending) return;
        _browserPending = false;
        var choice = BrowserCombo.SelectedIndex switch
        {
            1 => BrowserChoice.Edge,
            2 => BrowserChoice.Chrome,
            _ => BrowserChoice.Auto,
        };
        if (choice == _settings.Current.Browser) return;
        _settings.Update(s => s.Browser = choice);
        // アプリを再起動させずにその場で切り替える
        _host.RestartBrowser();
    }

    private void LanguageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing || LanguageCombo.SelectedIndex < 0) return;
        var code = RecognitionLanguages.All[LanguageCombo.SelectedIndex].Code;
        _settings.Update(s => s.RecognitionLanguage = code);
    }

    private void InputMethodCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        _settings.Update(s => s.InputMethod =
            InputMethodCombo.SelectedIndex == 1 ? InputMethod.Clipboard : InputMethod.SendInput);
    }

    private void Option_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        _settings.Update(s =>
        {
            s.RemoveSpaces = RemoveSpacesCheck.IsChecked == true;
            s.QuestionByIntonation = QuestionCheck.IsChecked == true;
            s.KanjiToArabic = KanjiNumberCheck.IsChecked == true;
            s.RemoveRecognizerPunctuation = KeepPunctuationCheck.IsChecked != true;
            s.AutoPeriod = AutoPeriodCheck.IsChecked == true;
            s.AutoApplyUpdate = AutoUpdateCheck.IsChecked == true;
            s.VoiceCommandsEnabled = VoiceCommandsCheck.IsChecked == true;
            s.KeyCommandsEnabled = KeyCommandsCheck.IsChecked == true;
            s.RemoveFillers = RemoveFillersCheck.IsChecked == true;
            s.SnippetsEnabled = SnippetsCheck.IsChecked == true;
            s.UndoEnabled = UndoCheck.IsChecked == true;
            s.SuggestFrequentUndo = SuggestUndoCheck.IsChecked == true;
            s.HoldTextWithoutInputField = HoldTextCheck.IsChecked == true;
            s.SoundFeedback = SoundCheck.IsChecked == true;
            s.PreferLocalRecognition = LocalRecognitionCheck.IsChecked == true;
            s.LogRecognitionText = LogRecognitionCheck.IsChecked == true;
        });
    }

    private void SilenceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing || SilenceCombo.SelectedIndex < 0) return;
        var seconds = AppSettings.SilenceAutoStopChoices[SilenceCombo.SelectedIndex];
        _settings.Update(s => s.SilenceAutoStopSeconds = seconds);
    }

    private void WidthCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        var width = WidthCombo.SelectedIndex switch
        {
            1 => CharacterWidth.Half,
            2 => CharacterWidth.Full,
            _ => CharacterWidth.AsIs,
        };
        _settings.Update(s => s.CharacterWidth = width);
    }

    private void NewlineCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        var mode = NewlineCombo.SelectedIndex switch
        {
            1 => NewlineMode.Enter,
            2 => NewlineMode.AltEnter,
            _ => NewlineMode.ShiftEnter,
        };
        _settings.Update(s => s.NewlineMode = mode);
    }

    private void HotkeyModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        var mode = HotkeyModeCombo.SelectedIndex == 1 ? HotkeyMode.PushToTalk : HotkeyMode.Toggle;
        _settings.Update(s => s.HotkeyMode = mode);
    }

    private void OnMicrophonesReported(IReadOnlyList<MicrophoneDevice> list) =>
        Dispatcher.BeginInvoke(() =>
        {
            // 空の一覧は、調べるのに失敗したとみなす（今の一覧と「見つかりません」の注意はそのまま残す）
            if (list.Count > 0) BuildMicList(list);
            if (!_micRefreshRequested) return;
            _micRefreshRequested = false;
            SetText(MicRefreshNote, list.Count > 0 ? $"一覧を更新しました（{list.Count} 台）" : MicRefreshFailed);
            Announce(MicRefreshNote);
        });

    /// <summary>
    /// マイクの選択肢を作り直す。選んでいるマイクは装置 ID で探し、見つからなければ名前で探す
    /// （抜き差しで装置 ID が変わることがあるため。名前で見つかったら新しい ID に置き換える）。
    /// どちらでも見つからなければ「（見つかりません）」として残し、勝手に既定へ戻さない。
    /// </summary>
    private void BuildMicList(IReadOnlyList<MicrophoneDevice> devices)
    {
        _buildingMicList = true;
        try
        {
            var s = _settings.Current;
            _micChoices.Clear();
            MicCombo.Items.Clear();
            _micChoices.Add(new MicrophoneDevice("", "Windows の既定のマイク"));
            MicCombo.Items.Add("Windows の既定のマイク");
            foreach (var d in devices)
            {
                _micChoices.Add(d);
                MicCombo.Items.Add(d.Label);
            }

            int index = 0;
            bool missing = false;
            if (s.MicrophoneDeviceId.Length > 0)
            {
                index = _micChoices.FindIndex(d => d.Id == s.MicrophoneDeviceId);
                if (index < 0 && s.MicrophoneLabel.Length > 0)
                {
                    index = _micChoices.FindIndex(d => d.Id.Length > 0 && d.Label == s.MicrophoneLabel);
                    // ブラウザは名前の後ろに「(046d:0825)」のような番号を付けることがある
                    if (index < 0)
                        index = _micChoices.FindIndex(d => d.Id.Length > 0 && d.Label.Length > 0 &&
                            (d.Label.StartsWith(s.MicrophoneLabel + " (", StringComparison.Ordinal) ||
                             s.MicrophoneLabel.StartsWith(d.Label + " (", StringComparison.Ordinal)));
                    if (index > 0)
                    {
                        var found = _micChoices[index];
                        // 装置 ID の追いかけは利用者の変更ではないため、「開いたときの状態」も合わせて書き換える
                        if (_opened.MicrophoneLabel == s.MicrophoneLabel)
                        {
                            _opened.MicrophoneDeviceId = found.Id;
                            _opened.MicrophoneLabel = found.Label;
                            _openedKey = ComparisonKey(_opened);
                        }
                        _settings.Update(x => { x.MicrophoneDeviceId = found.Id; x.MicrophoneLabel = found.Label; });
                    }
                }
                if (index < 0)
                {
                    var label = s.MicrophoneLabel.Length > 0 ? s.MicrophoneLabel : "選んでいたマイク";
                    _micChoices.Add(new MicrophoneDevice(s.MicrophoneDeviceId, s.MicrophoneLabel));
                    MicCombo.Items.Add(devices.Count > 0 ? $"{label}（見つかりません）" : label);
                    index = _micChoices.Count - 1;
                    missing = devices.Count > 0;
                }
            }
            MicCombo.SelectedIndex = index;
            _micMissing = missing;
            UpdateMicWarning();
        }
        finally
        {
            _buildingMicList = false;
        }
    }

    private void MicCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing || _buildingMicList || MicCombo.SelectedIndex < 0) return;
        var chosen = _micChoices[MicCombo.SelectedIndex];
        if (chosen.Id == _settings.Current.MicrophoneDeviceId) return;
        // 選び直したので、前のマイクの注意は消す
        _micMissing = false;
        _bridge?.ClearMicError();
        UpdateMicWarning();
        _settings.Update(s =>
        {
            s.MicrophoneDeviceId = chosen.Id;
            s.MicrophoneLabel = chosen.Id.Length > 0 ? chosen.Label : "";
        });
    }

    private void RefreshMic_Click(object sender, RoutedEventArgs e)
    {
        if (_bridge is not { IsConnected: true } && _settings.Current.SpeechEngine == SpeechEngineKind.Haas)
        {
            ToastWindow.Show("Haas の準備ができていません。画面上部の表示を確かめてから、もう一度押してください。");
            return;
        }
        if (_bridge is not { IsConnected: true })
        {
            ToastWindow.Show(_host.GetStatus().EngineFailed
                ? "音声認識（Edge / Chrome）を起動できていません。画面上部の「音声認識を再起動」を押してください。"
                : "音声認識（Edge / Chrome）の準備中です。数秒待ってからもう一度押してください。");
            return;
        }
        _micRefreshRequested = true;
        _micRefreshStarted = DateTime.UtcNow;
        MicRefreshNote.Text = "マイクを調べています…";
        SetVisible(MicRefreshNote, true);
        _ = _bridge.RequestMicrophonesAsync();
    }

    /// <summary>「一覧を更新」を押した後か（結果を知らせるため）。</summary>
    private bool _micRefreshRequested;
    private DateTime _micRefreshStarted;

    private const string MicRefreshFailed = "マイクを調べられませんでした。接続と、マイクの使用許可を確かめてください";

    private static string LocalNote(AppSettings s) => s.PreferLocalRecognition
        ? "オン: この PC で認識できないときは、クラウドで認識します"
        : "オフ: 音声はブラウザの音声認識サービス（クラウド）へ送られます";

    private void OpenLog_Click(object sender, RoutedEventArgs e) => _host.OpenLog();

    private void UpdateModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        var mode = UpdateModeCombo.SelectedIndex switch
        {
            1 => UpdateCheckMode.DailyOnStartup,
            2 => UpdateCheckMode.Manual,
            _ => UpdateCheckMode.EveryStartup,
        };
        _settings.Update(s => s.UpdateCheckMode = mode);
    }

    private void CheckUpdate_Click(object sender, RoutedEventArgs e) => _host.CheckUpdate();

    private void SaveBackup_Click(object sender, RoutedEventArgs e) => SaveBackup();

    /// <summary>バックアップを保存する。取りやめた・失敗したときは false。</summary>
    private bool SaveBackup()
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "バックアップを保存",
            Filter = "VoiceDock バックアップ (*.json)|*.json",
            FileName = $"voicedock-backup-{DateTime.Now:yyyyMMdd}.json",
        };
        if (dialog.ShowDialog(this) != true) return false;

        try
        {
            _backup.Save(dialog.FileName);
            ToastWindow.Show("バックアップを保存しました。辞書や定型文の内容が含まれるため、取り扱いに注意してください。", ToastKind.Warning);
            return true;
        }
        catch (Exception ex)
        {
            ToastWindow.Show($"バックアップを保存できませんでした。{UserMessage.Describe(ex)}", ToastKind.Error);
            return false;
        }
    }

    private void RestoreBackup_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "バックアップから復元",
            Filter = "VoiceDock バックアップ (*.json)|*.json|すべてのファイル (*.*)|*.*",
        };
        if (dialog.ShowDialog(this) != true) return;

        BackupContents contents;
        try
        {
            contents = BackupService.Load(dialog.FileName);
        }
        catch (System.IO.InvalidDataException ex)
        {
            ToastWindow.Show(ex.Message, ToastKind.Error);
            return;
        }
        catch (Exception ex)
        {
            ToastWindow.Show($"バックアップを読み込めませんでした。{UserMessage.Describe(ex)}", ToastKind.Error);
            return;
        }

        // すべてを置き換えるため取り消しがきかない。何が入っているかを見せてから確認する
        var created = contents.CreatedAt is { } t ? t.ToString("yyyy/MM/dd HH:mm") : "不明";
        var (words, snippets) = _backup.CurrentCounts;
        var answer = MessageDialog.ShowChoice(this, "バックアップから復元",
            "このバックアップで、今の設定・辞書・定型文をすべて置き換えます。\n\n" +
            $"作成日時: {created}\n" +
            $"作成したバージョン: {contents.AppVersion ?? "不明"}\n" +
            $"辞書: 今の {words} 件 → {contents.Dictionary.Count} 件\n" +
            $"定型文: 今の {snippets} 件 → {contents.Snippets.Count} 件\n\n" +
            "この操作は取り消せません。",
            MessageDialogKind.Danger, "置き換える", "バックアップを保存してから置き換える", "キャンセル");
        if (answer == MessageDialogResult.Cancel) return;
        if (answer == MessageDialogResult.Secondary && !SaveBackup()) return;

        _browserPending = false;
        if (!_host.RestoreBackup(contents)) return;

        ToastWindow.Show($"バックアップから復元しました（辞書 {contents.Dictionary.Count} 件・定型文 {contents.Snippets.Count} 件）。");
        // この画面は復元前の設定を表示しているため、開き直して新しい内容を見せる
        Close();
        _host.Reopen();
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        var answer = MessageDialog.ShowChoice(this, "設定の初期化",
            "次の項目を含め、すべての設定を初期状態に戻します。\n" +
            "・ホットキーとアプリ別の設定\n・マイクと認識言語\n・更新とログの設定\n・Windows 起動時の自動起動（オンに戻ります）\n\n" +
            "辞書と定型文は消えません。この操作は取り消せません。",
            MessageDialogKind.Danger, "初期状態に戻す", "バックアップを保存してから戻す", "キャンセル");
        if (answer == MessageDialogResult.Cancel) return;
        if (answer == MessageDialogResult.Secondary && !SaveBackup()) return;
        if (!_host.CloseRelatedWindows()) return;

        _browserPending = false;
        _settings.ResetToDefaults();
        ToastWindow.Show("設定を初期状態に戻しました。");
        Close();
        _host.Reopen();
    }

    private void Revert_Click(object sender, RoutedEventArgs e)
    {
        var changed = ChangedItems(_opened, _settings.Current);
        if (!MessageDialog.Show(this, "開いたときの状態に戻す",
                "この画面を開いた後に変えた、次の項目を戻します。\n\n・" + string.Join("\n・", changed) +
                "\n\n辞書と定型文は変わりません。",
                MessageDialogKind.Warning, "戻す", "キャンセル"))
            return;
        if (!_host.CloseRelatedWindows()) return;
        var restored = _opened.Clone();
        restored.WindowPlacements = _settings.Current.Clone().WindowPlacements;
        restored.LastUpdateCheckUtc = _settings.Current.LastUpdateCheckUtc;
        restored.SkippedVersion = _settings.Current.SkippedVersion;
        _browserPending = false;
        _settings.Restore(restored, "設定画面を開いたときの状態に戻しました");
        ToastWindow.Show("設定を、この画面を開いたときの状態に戻しました。");
        Close();
        _host.Reopen();
    }

    private void OpenSnippets_Click(object sender, RoutedEventArgs e) => _host.OpenSnippets();

    private void OpenAppRules_Click(object sender, RoutedEventArgs e) => _host.OpenAppRules();

    // ───────── ホットキーの変更 ─────────
    //
    // 欄をクリックするか「変更…」を押すと、キーの入力を待つ。待っている間だけキーを受け取るので、
    // ふだんは Tab や Esc がそのまま働く（以前は欄にフォーカスがあるだけで、すべてのキーを飲み込んでいた）。
    // 待っている間は、いま登録しているホットキーを止める（止めないと、今のホットキーを押し直したときに
    // 音声入力が始まってしまい、同じキーを選び直すこともできない）。

    private void HotkeyChange_Click(object sender, RoutedEventArgs e)
    {
        var box = ReferenceEquals(sender, HotkeyChangeButton) ? HotkeyBox : UndoHotkeyBox;
        if (ReferenceEquals(_capturing, box)) EndCapture();   // 「取りやめ」
        else BeginCapture(box);
    }

    /// <summary>「変更…」の読み上げ名に、いまのキーを入れる。入力待ちの間は「取りやめ」にする。</summary>
    private void UpdateHotkeyButtonNames()
    {
        var s = _settings.Current;
        AutomationProperties.SetName(HotkeyChangeButton, ReferenceEquals(_capturing, HotkeyBox)
            ? "取りやめ（音声入力のホットキーの変更）"
            : $"音声入力のホットキーを変更（現在は {HotkeySpec.Display(s.Hotkey)}）");
        AutomationProperties.SetName(UndoHotkeyChangeButton, ReferenceEquals(_capturing, UndoHotkeyBox)
            ? "取りやめ（取り消しのホットキーの変更）"
            : $"取り消しのホットキーを変更（現在は {HotkeySpec.Display(s.UndoHotkey)}）");
    }

    private Button ButtonFor(TextBox box) => ReferenceEquals(box, HotkeyBox) ? HotkeyChangeButton : UndoHotkeyChangeButton;

    private void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_capturing is not { } box) return;
        if (box.IsMouseOver || ButtonFor(box).IsMouseOver) return;
        EndCapture();
    }

    private void HotkeyBox_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not TextBox box) return;
        e.Handled = true;
        BeginCapture(box);
    }

    private void HotkeyBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        // 「取りやめ」ボタンへ移った場合は、ボタンの側で終える（ここで終えると、直後の Click でまた待ち始める）
        if (ReferenceEquals(sender, _capturing) && !ReferenceEquals(e.NewFocus, ButtonFor(_capturing!))) EndCapture();
    }

    private void BeginCapture(TextBox box)
    {
        if (ReferenceEquals(_capturing, box)) return;
        EndCapture();
        _capturing = box;
        box.Text = "キーを押してください（Esc で取りやめ）";
        ButtonFor(box).Content = "取りやめ";
        UpdateHotkeyButtonNames();
        WarningFor(box).Visibility = Visibility.Collapsed;
        _host.SetHotkeyCapture(true);
        box.Focus();
        Keyboard.Focus(box);
    }

    /// <summary>キーの入力待ちをやめ、欄の表示を今の設定に戻す。</summary>
    private void EndCapture()
    {
        if (_capturing is not { } box) return;
        _capturing = null;
        box.Text = HotkeySpec.Display(ReferenceEquals(box, HotkeyBox) ? _settings.Current.Hotkey : _settings.Current.UndoHotkey);
        ButtonFor(box).Content = "変更…";
        UpdateHotkeyButtonNames();
        WarningFor(box).Visibility = Visibility.Collapsed;
        _host.SetHotkeyCapture(false);
    }

    private TextBlock WarningFor(TextBox box) => ReferenceEquals(box, HotkeyBox) ? HotkeyWarning : UndoHotkeyWarning;

    private void HotkeyBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox box || !ReferenceEquals(box, _capturing)) return;
        var key = ResolveKey(e);
        // Tab はふだんどおり次の項目へ移る（キーボードだけでも、この欄から出られるように）
        if (key == Key.Tab && (Keyboard.Modifiers is ModifierKeys.None or ModifierKeys.Shift))
        {
            EndCapture();
            return;
        }
        e.Handled = true;

        // 修飾キー単独は確定しない
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
            return;

        bool isUndo = ReferenceEquals(box, UndoHotkeyBox);
        var changeButton = ButtonFor(box);
        if (key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None)
        {
            EndCapture();
            changeButton.Focus();
            return;
        }

        // Keyboard.Modifiers は Win キーを返さないため、押されているかを別に確かめる
        var modifiers = Keyboard.Modifiers;
        if (Keyboard.IsKeyDown(Key.LWin) || Keyboard.IsKeyDown(Key.RWin)) modifiers |= ModifierKeys.Windows;
        var spec = new HotkeySpec(modifiers, key);
        var warning = WarningFor(box);
        // 取り消しをオフにしていても照合する（オンに戻したときにぶつからないように）
        var other = isUndo ? _settings.Current.Hotkey : _settings.Current.UndoHotkey;
        if (WhyUnusable(spec, other, isUndo) is { } reason)
        {
            warning.Text = reason;
            SetVisible(warning, true);
            return;
        }

        // いったん入力待ちをやめて（止めていたホットキーが戻る）、新しいキーを登録する
        EndCapture();
        bool applied = isUndo ? _host.ApplyUndoHotkey(spec) : _host.ApplyHotkey(spec);
        if (applied)
        {
            _settings.Update(s =>
            {
                if (isUndo) s.UndoHotkey = spec.ToString();
                else s.Hotkey = spec.ToString();
            });
            box.Text = spec.ToDisplayString();
            UpdateHotkeyButtonNames();
            warning.Visibility = Visibility.Collapsed;
        }
        else
        {
            // 他アプリとの衝突。元のホットキーを復元登録済み（App 側）なので表示は変えない
            warning.Text = $"{spec.ToDisplayString()} は、他のアプリが使っているため登録できませんでした。Ctrl+Alt+V や F9 などをお試しください。";
            SetVisible(warning, true);
        }
        changeButton.Focus();
    }

    /// <summary>ホットキーに使えない組み合わせなら、その理由を返す。使えるなら null。</summary>
    private static string? WhyUnusable(HotkeySpec spec, string otherHotkey, bool isUndo)
    {
        bool functionKey = spec.Key is >= Key.F1 and <= Key.F24 or Key.Pause or Key.Scroll;
        if (spec.Modifiers == ModifierKeys.None && !functionKey)
            return "Ctrl・Alt・Shift・Win のどれかと組み合わせてください（F1〜F12 などは単独でも使えます）。";
        if (spec.Modifiers == ModifierKeys.Shift && !functionKey)
            return "Shift だけとの組み合わせは、文字の入力とぶつかるため使えません。Ctrl や Alt と組み合わせてください。";

        bool reserved = (spec.Modifiers, spec.Key) switch
        {
            (ModifierKeys.Alt, Key.F4 or Key.Tab or Key.Space or Key.Escape) => true,
            (ModifierKeys.Control, Key.C or Key.V or Key.X or Key.Z or Key.Y or Key.A or Key.S or Key.Escape) => true,
            (ModifierKeys.Control, Key.W or Key.F or Key.P or Key.N or Key.O or Key.T) => true,
            (ModifierKeys.Control or ModifierKeys.Alt or ModifierKeys.Shift, Key.Return) => true,
            (ModifierKeys.Control | ModifierKeys.Shift, Key.Escape or Key.T) => true,
            (ModifierKeys.Control | ModifierKeys.Alt, Key.Delete) => true,
            (ModifierKeys.Windows, Key.L or Key.D or Key.E or Key.R or Key.Tab) => true,
            _ => false,
        };
        if (reserved)
            return $"{spec.ToDisplayString()} は、多くのアプリや Windows の操作に使われているため選べません。Ctrl+Alt+V や F9 などをお試しください。";

        if (HotkeySpec.TryParse(otherHotkey, out var other) && other == spec)
            return isUndo
                ? "音声入力のホットキーと同じキーは使えません。"
                : "取り消しのホットキーと同じキーは使えません。";
        return null;
    }

    /// <summary>
    /// 押されたキーを取り出す。Alt との組み合わせは SystemKey、
    /// IME がオンのときは ImeProcessedKey に入るため、そのまま e.Key を見ると
    /// 「Ctrl+ImeProcessed」のような意味のない指定になってしまう。
    /// </summary>
    private static Key ResolveKey(KeyEventArgs e) => e.Key switch
    {
        Key.System => e.SystemKey,
        Key.ImeProcessed => e.ImeProcessedKey,
        _ => e.Key,
    };

    private void StartupCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        bool enabled = StartupCheck.IsChecked == true;
        try
        {
            StartupManager.SetEnabled(enabled);
        }
        catch (Exception ex)
        {
            // 登録できなかったのに、できたように見せない
            _initializing = true;
            StartupCheck.IsChecked = !enabled;
            _initializing = false;
            StartupWarning.Text = $"自動起動の設定を変えられませんでした。{UserMessage.Describe(ex)}";
            SetVisible(StartupWarning, true);
            return;
        }
        SetVisible(StartupWarning, false);
        _settings.Update(s => s.StartupEnabled = enabled);
    }

    private void OpenDictionaryButton_Click(object sender, RoutedEventArgs e) => _host.OpenDictionary();
}
