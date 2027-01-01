using System.Text;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using VoiceDock.Models;
using VoiceDock.Services;

namespace VoiceDock.UI;

/// <summary>
/// 動作チェック画面。「文字が入らない」「認識しない」ときに、原因の見当を付けるため、
/// 認識エンジン・マイク・ホットキー・入力先アプリの設定と IME の状態を一覧にする。
/// テスト入力で、音声入力と同じ経路で実際に文字を入れて確かめることもできる。
/// </summary>
public partial class DiagnosticsWindow : Window
{
    private const int CountdownSeconds = 5;
    private const string TestText = "VoiceDock のテスト入力です。123 ABC";

    private readonly SettingsService _settings;
    private readonly ISpeechEngine? _bridge;
    private readonly BrowserLauncher? _browser;
    private readonly HotkeyManager? _hotkey;
    private readonly RecordingController _controller;
    private readonly Action _showLog;
    private readonly Action _openMicSettings;
    private readonly Action<string> _openAppRules;

    /// <summary>直近に調べた入力先のアプリ（「アプリ別の設定」を開くときに使う）。</summary>
    private string _lastApp = "";

    /// <summary>残り秒数を、入力先の上にも見えるように出す小さな表示。</summary>
    private CountdownWindow? _countdownWindow;

    /// <summary>カウントダウンを動かしたボタンと、元の表示（中止に変えるため）。</summary>
    private Button? _runningButton;
    private object? _runningContent;

    /// <summary>「結果をコピー」で書き出す内容（区分ごと）。</summary>
    private readonly StringBuilder _statusReport = new();
    private readonly StringBuilder _probeReport = new();
    private string _testReport = "";

    private DispatcherTimer? _countdown;

    public DiagnosticsWindow(SettingsService settings, ISpeechEngine? bridge, BrowserLauncher? browser,
        HotkeyManager? hotkey, RecordingController controller, Action showLog,
        Action openMicSettings, Action<string> openAppRules)
    {
        InitializeComponent();
        WindowBehavior.Attach(this, "Diagnostics", closeOnEscape: false);   // Esc は「閉じる」ボタン（IsCancel）が受ける
        // 設定を変えて戻ってきたときなどに、古い状態を見せたままにしない
        Activated += (_, _) => RefreshStatus();
        _settings = settings;
        _bridge = bridge;
        _browser = browser;
        _hotkey = hotkey;
        _controller = controller;
        _showLog = showLog;
        _openMicSettings = openMicSettings;
        _openAppRules = openAppRules;
        RefreshStatus();
    }

    // ───────────── VoiceDock の状態 ─────────────

    private void Refresh_Click(object sender, RoutedEventArgs e) => RefreshStatus();

    private void RefreshStatus()
    {
        var s = _settings.Current;
        ProblemPanel.Children.Clear();
        DetailPanel.Children.Clear();
        _statusReport.Clear();

        AddStatus("バージョン", $"v{UpdateService.CurrentVersion}", null);
        AddStatus("保存先",
            AppPaths.Root + (AppPaths.IsPortable ? "" : "（exe の場所に書き込めないため、こちらに保存しています）"), null);

        bool connected = _bridge?.IsConnected == true;
        AddStatus("認識エンジン",
            connected ? "つながっています" : "つながっていません（起動直後なら数秒待って［最新の状態にする］。続くときは、トレイメニューの「トラブル解決 → 認識エンジンを再起動」）",
            connected);
        bool haas = s.SpeechEngine == SpeechEngineKind.Haas;
        AddStatus("認識方式", haas ? "Haas（この PC の中）" : "ブラウザ", null);
        // Haas では認識用ブラウザを使わない
        if (!haas)
            AddStatus("認識用ブラウザ", _browser?.LaunchedBrowserName ?? "起動していません",
                _browser?.LaunchedBrowserName != null ? null : false);

        if (_bridge?.LastRecognitionError is { } error)
            AddStatus("直近の認識エラー", $"{RecognitionErrorLabel(error.Detail)}（{error.At:H:mm}）", false);

        var mic = _bridge?.CurrentMicrophone;
        AddStatus("最後に使ったマイク",
            mic ?? "まだ分かりません（音声入力を一度行うと表示されます）", null);

        AddStatus("設定で選んだマイク",
            s.MicrophoneDeviceId.Length > 0 ? s.MicrophoneLabel : "Windows の既定のマイク", null);
        AddStatus("認識言語",
            RecognitionLanguages.LabelOf(s.RecognitionLanguage) + (!haas && s.PreferLocalRecognition ? "（できるだけ、この PC の中で認識）" : ""), null);

        var mode = s.HotkeyMode == HotkeyMode.PushToTalk ? "押している間だけ" : "押すたびに開始・停止";
        bool recordOk = _hotkey?.IsRecordRegistered == true;
        AddStatus("音声入力のホットキー",
            $"{HotkeySpec.Display(s.Hotkey)}（{mode}）— " + (recordOk ? "使えます" : "他のアプリが使っているため、登録できていません。設定で別のキーにしてください"),
            recordOk);

        if (s.UndoEnabled)
        {
            bool undoOk = _hotkey?.IsUndoRegistered == true;
            AddStatus("取り消しのホットキー",
                $"{HotkeySpec.Display(s.UndoHotkey)} — " + (undoOk ? "使えます" : "他のアプリが使っているため、登録できていません。設定で別のキーにしてください"), undoOk);
        }
        else
        {
            AddStatus("取り消しのホットキー", "取り消しはオフにしています", null);
        }

        AddStatus("文字の入れ方", MethodLabel(s.InputMethod), null);
        AddStatus("改行のキー", NewlineLabel(s.NewlineMode), null);
        int appRules = s.AppInputMethods.Keys.Concat(s.AppNewlineModes.Keys).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        AddStatus("アプリ別の設定", appRules == 0 ? "なし" : $"{appRules} 件", null);
        AddStatus("音声入力", _controller.IsListening ? "入力中" : "停止中", null);

        int problems = ProblemPanel.Children.Count;
        ProblemSummary.Text = problems > 0 ? $"問題: {problems} 件" : "VoiceDock の状態に、問題は見つかりません。";
        ProblemSummary.Foreground = (Brush)FindResource(problems > 0 ? "WarnBrush" : "FgBrush");
    }

    /// <summary>⚠ の項目は先頭にまとめ、ほかは畳んだ中に並べる。</summary>
    private void AddStatus(string label, string value, bool? ok) =>
        AddRow(ok == false ? ProblemPanel : DetailPanel, _statusReport, label, value, ok);

    private static string RecognitionErrorLabel(string detail) => detail switch
    {
        "not-allowed" or "service-not-allowed" => "マイクの使用が許可されていません。Windows のマイク設定を確認してください",
        "audio-capture" => "マイクから音を取り込めません。接続と、選んでいるマイクを確認してください",
        "haas-runtime" => "Microsoft Visual C++ 再頒布可能パッケージ（x64）が入っていません。入れてから VoiceDock を起動し直してください",
        "haas-load" => "Haas のモデルを読み込めません。設定の「認識方式」で、モデルを削除してダウンロードし直してください",
        "network" => "認識サービスと通信できません。ネットワークの接続を確認してください",
        "language-not-supported" => "選んだ認識言語に対応していません。設定で認識言語を変えてください",
        "speech-unsupported" => "認識用ブラウザが音声認識に対応していません。Edge か Chrome を使ってください",
        _ => "認識に失敗しました。詳しくはログを確認してください",
    };

    private void MicSettings_Click(object sender, RoutedEventArgs e) => _openMicSettings();

    private void WindowsMic_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ms-settings:privacy-microphone")
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            ToastWindow.Show($"Windows の設定を開けませんでした。{UserMessage.Describe(ex)}", ToastKind.Error);
        }
    }

    // ───────────── 入力先のアプリ ─────────────

    private void Probe_Click(object sender, RoutedEventArgs e) =>
        StartCountdown(ProbeButton, ProbeCountdown, "調べたいアプリの入力欄をクリックしてください", () =>
        {
            Probe();
            BringBack();
        });

    /// <summary>前面のアプリを調べて表示する。戻り値は、管理者権限のため入力できないアプリかどうか。</summary>
    private bool Probe()
    {
        var s = _settings.Current;
        ProbePanel.Children.Clear();
        _probeReport.Clear();
        _lastApp = "";
        ProbeRuleButton.Visibility = Visibility.Collapsed;
        TestRuleButton.Visibility = Visibility.Collapsed;

        if (IsSelfForeground())
        {
            AddRow(ProbePanel, _probeReport, "前面のアプリ",
                "この画面が前面のままでした。ボタンを押した後、5 秒以内に調べたいアプリの入力欄をクリックしてください。", false);
            return false;
        }

        var app = TextInjector.GetForegroundProcessName();
        var target = ForegroundAppInfo.Inspect(app);
        AddRow(ProbePanel, _probeReport, "前面のアプリ",
            app.Length == 0 ? "取得できませんでした" : AppLabel(target.DisplayName, app), app.Length > 0 ? null : false);
        _lastApp = app;
        if (app.Length > 0) ProbeRuleButton.Visibility = Visibility.Visible;

        bool blocked = target.HigherPrivilege == true;
        AddRow(ProbePanel, _probeReport, "権限",
            target.HigherPrivilege switch
            {
                true => "管理者として実行中のため入力できません。そのアプリを通常の権限で開き直してください",
                false => "管理者権限による制限はありません",
                null => "確認できませんでした",
            },
            target.HigherPrivilege switch { true => false, false => true, null => null });

        bool hasFocus = TextInjector.HasTextInputFocus();
        var focus = FocusProbe.Probe();
        var verdict = hasFocus ? FocusClassifier.Classify(focus) : FocusVerdict.NotEditable;
        AddRow(ProbePanel, _probeReport, "入力欄",
            verdict switch
            {
                FocusVerdict.Editable => "文字を入力できる欄です",
                FocusVerdict.Password => "パスワードの欄です",
                FocusVerdict.NotEditable => "見つかりません（文字を入力できる欄をクリックしてから試してください）",
                _ => "キー入力の行き先はあります（文字を入力できる欄かどうかは確認できません）",
            },
            verdict switch { FocusVerdict.Editable => true, FocusVerdict.NotEditable => false, _ => null });
        // 見分けを誤ったときに原因を調べられるよう、もとの答えも残す
        AddRow(ProbePanel, _probeReport, "欄の種類",
            focus.Obtained
                ? $"{focus.ControlType} / {(focus.FrameworkId.Length > 0 ? focus.FrameworkId : "不明")}" +
                  $"（値: {(!focus.HasValue ? "なし" : focus.ValueReadOnly ? "読み取り専用" : "書き換え可")}、" +
                  $"文字の情報: {(focus.HasText ? "あり" : "なし")}、{focus.ElapsedMs} ミリ秒）"
                : "取得できませんでした", null);

        bool methodOverride = app.Length > 0 && s.AppInputMethods.ContainsKey(app);
        AddRow(ProbePanel, _probeReport, "文字の入れ方",
            MethodLabel(_controller.ResolveInputMethod(app)) + (methodOverride ? "（アプリ別の設定）" : "（共通の設定）"), null);

        bool newlineOverride = app.Length > 0 && s.AppNewlineModes.ContainsKey(app);
        AddRow(ProbePanel, _probeReport, "改行のキー",
            NewlineLabel(_controller.ResolveNewlineMode(app)) + (newlineOverride ? "（アプリ別の設定）" : "（共通の設定）"), null);

        var ime = TextInjector.GetForegroundImeOpen();
        AddRow(ProbePanel, _probeReport, "IME",
            ime switch
            {
                true => "オン（音声入力の間は自動でオフにし、止めた後に戻します）",
                false => "オフ",
                null => "取得できませんでした（IME を使わないアプリか、入力欄が無い）",
            }, null);

        return blocked;
    }

    private static string AppLabel(string displayName, string processName) =>
        displayName.Length > 0 ? $"{displayName}（{processName}）" : processName;

    private void AppRule_Click(object sender, RoutedEventArgs e)
    {
        if (_lastApp.Length > 0) _openAppRules(_lastApp);
    }

    // ───────────── テスト入力 ─────────────

    private void Test_Click(object sender, RoutedEventArgs e) =>
        StartCountdown(TestButton, TestCountdown, "試したいアプリの入力欄をクリックしてください", RunTest);

    private void RunTest()
    {
        if (IsSelfForeground())
        {
            ShowTestResult("⚠ この画面が前面のままでした。ボタンを押した後、5 秒以内に試したいアプリの入力欄をクリックしてください。", warn: true);
            return;
        }

        // 入力すると IME の状態などが変わるため、先に入力先を調べる
        bool blocked = Probe();
        var app = _controller.InjectTest(TestText);

        // 入力した欄を隠さないよう、この画面は前に出さず、通知で知らせる
        if (blocked)
        {
            ShowTestResult("⚠ 入力先が管理者として実行中のため、入力できません。そのアプリを通常の権限で開き直してください。", warn: true);
        }
        else if (app.Length > 0)
        {
            ShowTestResult($"テスト文を送りました。入力先に「{TestText}」がそのまま入ったか確認してください。" +
                           "入らない・崩れるときは、このアプリの入れ方を変えてみてください。", warn: false);
            TestRuleButton.Visibility = Visibility.Visible;
        }
        else
        {
            ShowTestResult("⚠ 入力欄が見つからず、入力できませんでした。文字を入力できる欄をクリックしてから試してください。", warn: true);
        }
        ToastWindow.Show(!blocked && app.Length > 0 ? "テスト文を送りました。入力先をご確認ください。" : "テスト入力できませんでした。",
            !blocked && app.Length > 0 ? ToastKind.Info : ToastKind.Warning,
            onClick: BringBack, actionHint: "クリックすると動作チェックに戻ります");
    }

    private void ShowTestResult(string text, bool warn)
    {
        TestResult.Foreground = (Brush)FindResource(warn ? "WarnBrush" : "FgBrush");
        TestResult.Text = text;
        _testReport = "テスト入力: " + text;
        Announce(TestResult);
    }

    // ───────────── 共通 ─────────────

    /// <summary>
    /// 数秒の猶予を置いてから処理する。その間に利用者が調べたいアプリへ切り替えられるようにするため。
    /// 数えている間は、押したボタンが「中止」になる。
    /// </summary>
    private void StartCountdown(Button button, TextBlock label, string message, Action action)
    {
        if (_runningButton != null)
        {
            // 「中止」を押した
            StopCountdown();
            label.Text = "中止しました。";
            Announce(label);
            return;
        }

        ProbeCountdown.Text = "";
        TestCountdown.Text = "";
        _runningButton = button;
        _runningContent = button.Content;
        button.Content = "中止";
        ProbeButton.IsEnabled = button == ProbeButton;
        TestButton.IsEnabled = button == TestButton;

        int remaining = CountdownSeconds;
        void ShowRemaining()
        {
            var text = $"あと {remaining} 秒。{message}";
            label.Text = text;
            (_countdownWindow ??= new CountdownWindow()).ShowText(text);
        }
        ShowRemaining();
        Announce(label);
        _countdown = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _countdown.Tick += (_, _) =>
        {
            remaining--;
            if (remaining > 0)
            {
                ShowRemaining();
                return;
            }
            StopCountdown();
            label.Text = "";
            action();
        };
        _countdown.Start();
    }

    private void StopCountdown()
    {
        _countdown?.Stop();
        _countdownWindow?.Hide();
        if (_runningButton != null) _runningButton.Content = _runningContent;
        _runningButton = null;
        ProbeButton.IsEnabled = true;
        TestButton.IsEnabled = true;
    }

    /// <summary>差し替えた文字を、読み上げソフトへ知らせる。</summary>
    private static void Announce(TextBlock block) =>
        UIElementAutomationPeer.CreatePeerForElement(block)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);

    /// <summary>前面が VoiceDock 自身（この画面など）のままかどうか。</summary>
    private static bool IsSelfForeground() =>
        string.Equals(TextInjector.GetForegroundProcessName(),
            System.Diagnostics.Process.GetCurrentProcess().ProcessName, StringComparison.OrdinalIgnoreCase);

    /// <summary>結果を見てもらえるよう、この画面を前に戻す（戻せない場合はタスクバーで点滅する）。</summary>
    private void BringBack()
    {
        if (!IsLoaded) return;
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private void AddRow(Panel panel, StringBuilder report, string label, string value, bool? ok)
    {
        var grid = new Grid { Margin = new Thickness(0, 3, 0, 3) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var mark = ok switch { true => "✓ ", false => "⚠ ", null => "" };
        var labelBlock = new TextBlock { Text = label, Foreground = (Brush)FindResource("SubFgBrush"), TextWrapping = TextWrapping.Wrap };
        var valueBlock = new TextBlock { TextWrapping = TextWrapping.Wrap };
        if (mark.Length > 0)
        {
            valueBlock.Inlines.Add(new System.Windows.Documents.Run(mark)
            {
                Foreground = (Brush)FindResource(ok == true ? "SuccessBrush" : "WarnBrush"),
            });
        }
        valueBlock.Inlines.Add(new System.Windows.Documents.Run(value)
        {
            Foreground = (Brush)FindResource(ok == false ? "WarnBrush" : "FgBrush"),
        });
        Grid.SetColumn(valueBlock, 1);
        grid.Children.Add(labelBlock);
        grid.Children.Add(valueBlock);
        panel.Children.Add(grid);

        report.AppendLine($"{label}: {mark}{value}");
    }

    private static string MethodLabel(InputMethod method) =>
        method == InputMethod.Clipboard ? "貼り付けで入れる（クリップボードを使う）" : "キー入力として送る";

    private static string NewlineLabel(NewlineMode mode) => mode switch
    {
        NewlineMode.Enter => "Enter",
        NewlineMode.AltEnter => "Alt+Enter",
        _ => "Shift+Enter",
    };

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"VoiceDock 動作チェック（{DateTime.Now:yyyy/MM/dd HH:mm}）");
        sb.AppendLine();
        sb.Append(_statusReport);
        if (_probeReport.Length > 0)
        {
            sb.AppendLine();
            sb.AppendLine("[入力先のアプリ]");
            sb.Append(_probeReport);
        }
        if (_testReport.Length > 0)
        {
            sb.AppendLine();
            sb.AppendLine(_testReport);
        }
        // Windows のユーザー名が、保存先のパスから伝わらないようにする
        var text = sb.ToString();
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (profile.Length > 0)
            text = text.Replace(profile, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
        if (ClipboardText.TrySet(text) is { } reason)
            ToastWindow.Show($"コピーできませんでした。{reason}", ToastKind.Error);
        else
            ToastWindow.Show("動作チェックの結果をコピーしました。マイクの名前が含まれるので、人に送る前にご確認ください。");
    }

    private void ShowLog_Click(object sender, RoutedEventArgs e) => _showLog();

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_Closed(object sender, EventArgs e)
    {
        _countdown?.Stop();
        _countdownWindow?.Close();
    }
}
