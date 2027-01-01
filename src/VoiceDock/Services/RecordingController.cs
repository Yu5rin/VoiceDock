using System.Windows;
using System.Windows.Threading;
using VoiceDock.Models;
using VoiceDock.UI;

namespace VoiceDock.Services;

/// <summary>認識履歴の 1 件。</summary>
/// <param name="Time">認識した時刻</param>
/// <param name="Text">入力した文字（辞書の置き換え後）</param>
/// <param name="App">入力先のアプリ（プロセス名）。入力欄が無く入らなかった場合は空</param>
/// <param name="Id">起動してからの通し番号</param>
/// <param name="Pending">入力欄がクリックされるのを待っているか</param>
public sealed record RecognitionRecord(DateTime Time, string Text, string App, long Id, bool Pending = false);

/// <summary>
/// 認識の開始/停止と、認識結果の入力欄への流し込みを統括する。
/// 実際の録音・認識はブラウザ(Web Speech API)が行い、本体は
/// 確定テキストを受け取って後処理（音声コマンド・辞書置換・整形）のうえ前面アプリへ入力する。
/// ホットキーのトグル、無音が続いたときの自動停止、トレイ・オーバーレイ制御を担う。
/// </summary>
public sealed class RecordingController : IDisposable
{

    /// <summary>
    /// 音声入力を止めてから（または最後に入力してから）IME を元に戻すまでの間。
    /// 送った文字を相手のアプリが読み終える前に IME を戻すと、残りの文字が IME を通って
    /// 欠けたり入れ替わったりするため、十分に待つ。停止直後に遅れて届く確定テキストも
    /// たいていこの間に入力し終わる。
    /// </summary>
    private static readonly TimeSpan ImeRestoreDelay = TimeSpan.FromSeconds(1.5);

    /// <summary>同じ認識エラーを繰り返し通知しない間隔。</summary>
    private static readonly TimeSpan ErrorNoticeInterval = TimeSpan.FromMinutes(1);

    private readonly LogService _log;
    private readonly SettingsService _settings;
    private readonly TextProcessor _processor;
    private readonly ISpeechEngine _bridge;
    private readonly TrayIconController _tray;
    private readonly OverlayWindow _overlay;
    private readonly Dispatcher _dispatcher;

    private readonly object _sync = new();
    private bool _listening;
    private DispatcherTimer? _silenceTimer;

    /// <summary>音声入力が落ち着いたら IME を元に戻すためのタイマー。</summary>
    private readonly DispatcherTimer _imeRestoreTimer;
    private bool _localModeNotified;
    private bool _localFallbackNotified;

    /// <summary>停止した時刻。停止直後に届く確定テキストを取りこぼさないために見る。</summary>
    private DateTime _stoppedAtUtc = DateTime.MinValue;

    /// <summary>認識エラーの種類ごとの最終通知時刻。同じ内容の連発を抑える。</summary>
    private readonly Dictionary<string, DateTime> _errorNoticedAtUtc = new(StringComparer.Ordinal);

    /// <summary>エラーでトレイを赤くしているかどうか（復帰したら戻す）。</summary>
    private bool _inErrorState;

    /// <summary>
    /// 直前に入力したテキストの「見た目の文字数」（取り消し用）。0 なら取り消す対象なし。
    /// 絵文字などのサロゲートペアは 2 つの char で 1 文字のため、char 数ではなく
    /// 書記素（text element）数で数える。そうしないと BackSpace を余分に送ってしまう。
    /// </summary>
    private int _lastInjectedLength;

    /// <summary>直前に入力した先のアプリ（プロセス名）。別アプリでの誤爆を防ぐために使う。</summary>
    private string _lastInjectedApp = "";

    /// <summary>直前に入力した文章（音声コマンドで入れた記号などは空）。取り消した文章の集計に使う。</summary>
    private string _lastInjectedText = "";

    /// <summary>取り消した文章の集計。メモリにだけ持つ。</summary>
    private readonly UndoneTracker _undone = new();

    /// <summary>認識履歴として保持する最大件数。</summary>
    public const int MaxHistory = 200;

    /// <summary>
    /// 認識履歴（新しいものが先頭）。メモリにだけ持ち、ファイルには保存しない。
    /// 認識したテキストをファイルに残すかどうかの設定とは独立して、アプリの終了で消える。
    /// </summary>
    private readonly LinkedList<RecognitionRecord> _history = new();

    /// <summary>いま認識に使っている言語（認識中に設定が変わったかを判定するため）。</summary>
    private string _activeLanguage = RecognitionLanguages.Japanese;

    /// <summary>
    /// 英語など単語をスペースで区切る言語で、次の入力の前にスペースが要るかどうか。
    /// 区切りごとの認識結果をそのままつなぐと "hello" + "how are you" が
    /// "hellohow are you" になってしまうため、続きの入力にはスペースを補う。
    /// </summary>
    private bool _spaceBeforeNext;

    /// <summary><see cref="_spaceBeforeNext"/> が有効な入力先。別の入力先に移ったらリセットする。</summary>
    private IntPtr _spaceWindow;

    /// <summary>最後に文字を入力したウィンドウ。履歴から「もう一度入力」するときの入力先。</summary>
    private IntPtr _lastTargetWindow;

    /// <summary>最後に文字を入力したアプリの名前（画面表示用）。</summary>
    public string LastTargetApp { get; private set; } = "";

    /// <summary>最後に音声入力を使った時刻（開始・停止・文字の入力）。使っていないときに更新を入れ替えるために使う。</summary>
    public DateTime LastUsedUtc { get; private set; } = DateTime.UtcNow;

    /// <summary>認識履歴（新しいものが先頭）。</summary>
    public IReadOnlyList<RecognitionRecord> History
    {
        get { lock (_sync) return _history.ToList(); }
    }

    /// <summary>認識履歴に 1 件追加されたときに発火。</summary>
    public event Action<RecognitionRecord>? HistoryAdded;

    /// <summary>履歴の中身（入力先など）が後から変わったときに発火。</summary>
    public event Action? HistoryChanged;

    /// <summary>取り消した文章の集計が変わった（UI スレッドで通知）。</summary>
    public event Action? UndoneChanged;

    /// <summary>同じ文章を何度も取り消したので、辞書への登録を勧めたい（UI スレッドで通知）。</summary>
    public event Action<UndoneText>? FrequentUndoDetected;

    /// <summary>取り消した文章の集計（回数の多い順、同じ回数なら新しい順）。</summary>
    public IReadOnlyList<UndoneText> UndoneTexts => _undone.Snapshot();

    /// <summary>認識履歴を消去したときに発火。</summary>
    public event Action? HistoryCleared;

    /// <summary>入力先として観測したアプリ（プロセス名）。アプリ別設定の候補に使う。</summary>
    private readonly SortedSet<string> _seenApps = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>これまでに入力先となったアプリのプロセス名一覧。</summary>
    public IReadOnlyList<string> SeenApps
    {
        get { lock (_sync) return _seenApps.ToList(); }
    }

    /// <summary>認識エンジンを起動できていないか（App が設定する）。</summary>
    public Func<bool>? EngineFailed { get; set; }

    /// <summary>認識エンジンを再起動する（App が設定する）。通知のクリックから使う。</summary>
    public Action? RestartEngine { get; set; }

    /// <summary>
    /// トレイの状態を決めて反映する。決め方はここ 1 か所にまとめる（接続し直しで録音中やエラーの表示が消えないように）。
    /// UI スレッドで呼ぶこと。
    /// </summary>
    public void RefreshTrayState()
    {
        bool connected = _bridge.IsConnected;
        bool failed = !connected && EngineFailed?.Invoke() == true;
        _tray.SetState(failed ? TrayState.Error
            : IsListening ? TrayState.Recording
            : _inErrorState ? TrayState.Error
            : !connected ? TrayState.Preparing
            : TrayState.Idle);
    }

    /// <summary>録音状態の変化（トレイメニューの表記更新用）。</summary>
    public event Action<bool>? ListeningChanged;

    public bool IsListening
    {
        get { lock (_sync) return _listening; }
    }

    public RecordingController(LogService log, SettingsService settings, TextProcessor processor,
        ISpeechEngine bridge, TrayIconController tray, OverlayWindow overlay)
    {
        _log = log;
        _settings = settings;
        _processor = processor;
        _bridge = bridge;
        _tray = tray;
        _overlay = overlay;
        _dispatcher = Application.Current.Dispatcher;

        _imeRestoreTimer = new DispatcherTimer(DispatcherPriority.Normal, _dispatcher) { Interval = ImeRestoreDelay };
        _imeRestoreTimer.Tick += (_, _) =>
        {
            _imeRestoreTimer.Stop();
            // 音声入力を再開していたら、止めるまで IME はオフのままにする
            lock (_sync) if (_listening) return;
            TextInjector.RestoreSuppressedIme();
        };

        _pendingTimer = new DispatcherTimer(DispatcherPriority.Normal, _dispatcher) { Interval = TimeSpan.FromMilliseconds(30) };
        _pendingTimer.Tick += (_, _) => OnPendingTick();

        _bridge.FinalText += OnFinalText;
        _bridge.PartialText += _overlay.SetPartialText;
        _bridge.PartialText += OnPartialText;
        _bridge.LevelChanged += _overlay.UpdateLevel;
        _bridge.RecognitionError += OnRecognitionError;
        _bridge.RecognitionModeReported += OnRecognitionModeReported;
        _bridge.Ready += OnBridgeReady;
        _settings.Changed += s => _dispatcher.BeginInvoke(() => OnSettingsChanged(s));
    }

    /// <summary>認識中に言語が変わったら、その場で新しい言語に切り替える。</summary>
    private void OnSettingsChanged(AppSettings s)
    {
        if (!s.HoldTextWithoutInputField) DiscardPending("設定でオフにした");
        lock (_sync)
        {
            if (!_listening) return;
            bool languageChanged = s.RecognitionLanguage != _activeLanguage;
            bool micChanged = s.MicrophoneDeviceId != _activeMicrophone;
            if (!languageChanged && !micChanged) return;
            _activeLanguage = s.RecognitionLanguage;
            SendStart();
            if (languageChanged)
                _log.Info($"認識言語を切り替えました: {RecognitionLanguages.LabelOf(s.RecognitionLanguage)}");
            if (micChanged)
                _log.Info($"使うマイクを切り替えました: {(s.MicrophoneLabel.Length > 0 ? s.MicrophoneLabel : "Windows の既定")}");
        }
    }

    /// <summary>今の音声入力で使っているマイク（装置 ID。空なら既定）。設定が変わったかを見分けるために持つ。</summary>
    private string _activeMicrophone = "";

    /// <summary>今の設定（端末内認識・言語・マイク）で、認識を始めるよう伝える。何度送っても害はない。</summary>
    private void SendStart()
    {
        var s = _settings.Current;
        _activeMicrophone = s.MicrophoneDeviceId;
        _ = _bridge.StartRecognitionAsync(s.PreferLocalRecognition, _activeLanguage, s.MicrophoneDeviceId, s.MicrophoneLabel);
    }

    /// <summary>ホットキー押下時の入口。UI スレッドで呼ぶこと。</summary>
    public void Toggle()
    {
        // IME 変換中（未確定文字列がある状態）のホットキーは無視する
        if (ImeGuard.IsImeComposing())
        {
            _log.Info("IME 変換中のためホットキーを無視しました");
            return;
        }

        // ごく短い間に続けて届いた分は 1 回として扱う。キーボードやほかの常駐ソフトの都合で
        // 同じ押下が 2 回届くと、始めた直後に止まってしまう（実機ログ 2026-11-12）
        long now = Environment.TickCount64;
        if (now - _lastToggleTick < 300)
        {
            _log.Info("直前のホットキーと間隔が短すぎるため無視しました");
            return;
        }
        _lastToggleTick = now;

        lock (_sync)
        {
            if (_listening) StopListening("ホットキー");
            else StartListening();
        }
    }

    /// <summary>最後にホットキーで開始・停止を切り替えた時刻。</summary>
    private long _lastToggleTick = -1000;

    /// <summary>トレイメニューからの開始/停止。UI スレッドで呼ぶこと。</summary>
    /// <param name="target">メニューを開く前に使っていたウィンドウ。開始の前に前面へ戻す。</param>
    public async void ToggleFromMenu(IntPtr target)
    {
        int request = ++_menuRequest;
        _startedFromMenu = false;
        lock (_sync)
        {
            if (_listening)
            {
                // 止めた後に届く最後の文章が、タスクバーではなく元の入力欄に入るようにする
                TextInjector.TryActivateWindow(target);
                StopListening("トレイ");
                return;
            }
        }

        bool returned = TextInjector.TryActivateWindow(target);
        // 前面が切り替わり、入力欄にフォーカスが戻るのを待つ
        if (returned) await Task.Delay(250);
        lock (_sync)
        {
            // 待っている間に、ほかの操作で始まった・取りやめた場合は何もしない
            if (_listening || request != _menuRequest) return;
            StartListening();
            _startedFromMenu = _listening;
        }
        if (!returned) _overlay.ShowHint("入力欄をクリックしてください");
    }

    /// <summary>トレイからの操作の番号（待っている間に取りやめたかを見分ける）。UI スレッドだけで使う。</summary>
    private int _menuRequest;
    private bool _startedFromMenu;

    /// <summary>
    /// 直前のトレイからの開始を取りやめる。アイコンのダブルクリック（設定を開く）では、
    /// 1 回目のクリックで音声入力が始まっているため。UI スレッドで呼ぶこと。
    /// </summary>
    public void CancelMenuStart()
    {
        _menuRequest++;
        if (!_startedFromMenu) return;
        _startedFromMenu = false;
        lock (_sync) StopListening("ダブルクリック");
    }

    /// <summary>
    /// 押している間だけ音声入力する方式で、ホットキーが押されたときの入口。
    /// IME 変換中は無視する。
    /// </summary>
    public void BeginPushToTalk()
    {
        if (ImeGuard.IsImeComposing())
        {
            _log.Info("IME 変換中のためホットキーを無視しました");
            return;
        }

        lock (_sync)
        {
            if (!_listening) StartListening();
        }
    }

    /// <summary>押しっぱなし方式で、ホットキーが離されたときの入口。</summary>
    public void EndPushToTalk()
    {
        lock (_sync)
        {
            if (_listening) StopListening("キーを離した");
        }
    }

    private void StartListening()
    {
        if (!_bridge.IsConnected)
        {
            _log.Warn("認識ブラウザが未接続のため音声入力を開始できません");
            // 起動に失敗している場合は、待っても直らないので原因と次の操作を伝える
            if (EngineFailed?.Invoke() == true && _settings.Current.SpeechEngine == SpeechEngineKind.Haas)
                ToastWindow.Show("Haas のモデルを読み込めていないため、音声入力を開始できません。設定の「認識方式」を確認してください。",
                    ToastKind.Error, onClick: () => RestartEngine?.Invoke(), actionHint: "クリックするともう一度読み込みます");
            else if (EngineFailed?.Invoke() == true)
                ToastWindow.Show("認識エンジンを起動できていないため、音声入力を開始できません。" +
                                 "Microsoft Edge か Google Chrome が入っているか確認してください。",
                    ToastKind.Error, onClick: () => RestartEngine?.Invoke(), actionHint: "クリックすると認識エンジンを再起動します");
            else
                ToastWindow.Show("認識エンジンの準備中です。数秒待ってからお試しください。", ToastKind.Warning);
            return;
        }

        _listening = true;
        _stoppedAtUtc = DateTime.MinValue;
        LastUsedUtc = DateTime.UtcNow;
        _imeRestoreTimer.Stop();
        _activeLanguage = _settings.Current.RecognitionLanguage;
        // 前の音声入力の入力先へ、クリックなしで入れないようにする。入力待ちの文章があれば、その入力先は覚えておく
        if (_pending.Count == 0) _homeWindow = IntPtr.Zero;
        WarmUpFocusProbe();
        SendStart();
        RefreshTrayState();
        _overlay.ShowOverlay();
        ResetSilenceTimer();
        if (_settings.Current.SoundFeedback) SoundFeedback.PlayStart();
        _log.Info("音声入力を開始しました");
        ListeningChanged?.Invoke(true);
    }

    /// <summary>
    /// 認識用ページとつながり直したとき、音声入力中なら認識を続けるよう伝え直す。
    /// 一瞬の切断ならページ側は認識を続けているが、ブラウザを再起動した場合は新しいページが
    /// 何も知らないため、伝え直さないと音声入力中のまま何も入らなくなる。何度送っても害はない。
    /// </summary>
    private void OnBridgeReady()
    {
        _dispatcher.BeginInvoke(() =>
        {
            lock (_sync)
            {
                if (!_listening)
                {
                    // 切れている間に止めた場合、「止める」はページへ届いていない。伝え直さないと、
                    // こちらは停止の表示なのに、ページはマイクを開いたまま認識を続けてしまう
                    _ = _bridge.StopRecognitionAsync();
                    return;
                }
                _log.Info("認識エンジンとつながり直したため、音声入力を続けます");
                SendStart();
            }
        });
    }

    /// <summary>音声入力中なら止める（認識方式を切り替えるときに使う）。</summary>
    public void Stop(string reason)
    {
        lock (_sync) StopListening(reason);
    }

    private void StopListening(string reason)
    {
        if (!_listening) return;
        _listening = false;
        _stoppedAtUtc = DateTime.UtcNow;
        LastUsedUtc = DateTime.UtcNow;
        ScheduleImeRestore();
        _ = _bridge.StopRecognitionAsync();
        StopSilenceTimer();
        _overlay.FinishListening();
        RefreshTrayState();
        if (_settings.Current.SoundFeedback) SoundFeedback.PlayStop();
        _log.Info($"音声入力を停止しました ({reason})");
        ListeningChanged?.Invoke(false);
    }

    /// <summary>無音の自動停止を、認識途中の文字で延ばした最後の時刻（延ばしすぎないよう 1 秒に 1 回まで）。</summary>
    private long _silenceExtendedAtTick;

    /// <summary>
    /// 認識途中の文字が届いている間は、話している最中とみなして無音の自動停止を延ばす。
    /// 確定した文字は話の切れ目にしか届かないため、確定だけで判断すると、切れ目なく話し続けたときに
    /// 「無音」として止めてしまう。
    /// </summary>
    private void OnPartialText(string text)
    {
        if (text.Length == 0) return;
        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _silenceExtendedAtTick) < 1000) return;
        Interlocked.Exchange(ref _silenceExtendedAtTick, now);
        WarmUpFocusProbe();
        ResetSilenceTimer();
    }

    private void OnFinalText(string raw, bool rising)
    {
        // 認識確定から入力までの体感遅延を減らすため、通常優先度のキュー待ちを
        // 挟まず最優先(Send)で処理する。
        _dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() =>
        {
            lock (_sync)
            {
                if (_listening)
                {
                    ResetSilenceTimer();
                }
                // 話し終えてすぐキーを離すと確定が遅れて届くため、実行役ごとの猶予を置く
                else if (DateTime.UtcNow - _stoppedAtUtc > _bridge.FinalGrace)
                {
                    // 停止からだいぶ経ってから届いたものは、別の場面の取りこぼしとみなす
                    return;
                }
            }

            // 認識できているのだから、直前のエラー表示は解除してよい
            ClearErrorState();

            _overlay.ClearPartialText();

            var processed = _processor.Process(raw, rising);

            // 「取り消し」コマンド: 直前に入力した文字数ぶん削除する
            if (processed.Kind == ProcessedKind.Undo)
            {
                UndoLastInjection("音声コマンド");
                return;
            }

            // 「終了」「ストップ」: 声だけで音声入力を止める
            if (processed.Kind == ProcessedKind.Stop)
            {
                lock (_sync) StopListening("音声コマンド");
                return;
            }

            // キー操作の音声コマンド（送信・全選択など）は、文字ではなくキーを送る
            if (processed.Kind == ProcessedKind.Keys && processed.Keys is { } keys)
            {
                if (_pending.Count > 0 && !(IsUnclearField(LookAtFocus(out var focused), focused) && focused.Obtained))
                {
                    // 文章が入っていないのに「送信」などを行うと、書きかけのまま送ってしまう
                    _log.Info($"入力待ちの文章があるため音声コマンド「{processed.CommandName}」を実行しませんでした");
                    _overlay.ShowNotice($"入力待ちのため「{processed.CommandName}」は行いませんでした", TimeSpan.FromSeconds(3));
                    return;
                }
                if (TextInjector.SendKeyStroke(keys))
                {
                    _log.Info($"音声コマンド「{processed.CommandName}」を実行しました");
                    // キー操作は文字数ぶんの BackSpace では取り消せないため、取り消しの対象から外す。
                    // 送信した後の入力は新しい文になるので、英語の単語間スペースも補わない
                    _lastInjectedLength = 0;
                    _lastInjectedApp = "";
                    _lastInjectedText = "";
                    _spaceBeforeNext = false;
                    ScheduleImeRestore();
                }
                else
                {
                    _log.Info($"入力欄が見つからないため音声コマンド「{processed.CommandName}」を実行しませんでした");
                }
                return;
            }

            if (processed.Text.Length == 0) return;

            if (processed.Kind == ProcessedKind.Command)
                _log.Info($"音声コマンド「{processed.CommandName}」を実行しました");
            else
                _log.Recognition(processed.Text);

            bool isCommand = processed.Kind == ProcessedKind.Command;
            if (HoldIfNoInputField(processed.Text, isCommand)) return;

            bool spaced = RecognitionLanguages.UsesWordSpacing(_settings.Current.RecognitionLanguage);
            var window = TextInjector.GetForegroundWindowHandle();
            var output = spaced && !isCommand ? WithLeadingSpace(processed.Text, window) : processed.Text;

            var app = Inject(output, isCommand);
            if (!isCommand && _lastInjectFailed)
                _overlay.ShowNotice("入力できませんでした。認識履歴に残しています", TimeSpan.FromSeconds(4));
            if (spaced && app.Length > 0) RememberSpacing(output, isCommand, window);

            // 話した内容は、入力に失敗した場合も含めて履歴に残す。
            // 入力欄が無くて入らなかった文章も、あとから取り出せるようにするため。
            if (!isCommand) AddHistory(processed.Text, app);
        }));
    }

    /// <summary>続きの入力であれば、単語がくっつかないよう先頭にスペースを補う。</summary>
    private string WithLeadingSpace(string text, IntPtr window)
    {
        if (!_spaceBeforeNext || window != _spaceWindow) return text;
        return WordSpacing.AllowedBefore(text) ? " " + text : text;
    }

    /// <summary>入力した内容から、次の入力の前にスペースが要るかを覚えておく。</summary>
    private void RememberSpacing(string output, bool isCommand, IntPtr window)
    {
        _spaceWindow = window;
        if (output.Length == 0) return;
        _spaceBeforeNext = WordSpacing.NeededAfter(output, isCommand);
    }

    // ───────────── 入力待ち（入力欄から外れていたときに、クリックされるまで持っておく）─────────────
    // この節の状態は UI スレッドだけで使う。

    private readonly PendingQueue _pending = new();

    /// <summary>入力待ちの文章がある間だけ動かす、クリックと入力先を見るタイマー。</summary>
    private readonly DispatcherTimer _pendingTimer;

    /// <summary>この音声入力で、最後に文字を入れられたウィンドウ。</summary>
    private IntPtr _homeWindow;

    /// <summary>最後の文章を、送らずに入力待ちにしたか（取り消しが、どちらを消すかを決めるために見る）。</summary>
    private bool _pendingIsNewest;

    private bool _pendingProbing;
    private long _pendingProbedAtTick;

    /// <summary>クリックのたびに進める番号。クリックの前に始めた調べの答えを捨てるために見る。</summary>
    private int _pendingClicks;

    /// <summary>入力先を調べる間隔。</summary>
    private const int PendingProbeIntervalMs = 150;

    /// <summary>入力先の調べは、初めてだけ時間がかかる。話している間に済ませておく。どのスレッドから呼んでもよい。</summary>
    private void WarmUpFocusProbe()
    {
        if (_settings.Current.HoldTextWithoutInputField) FocusProbe.WarmUp();
    }

    /// <summary>
    /// 入力欄が無ければ入力待ちにする。入力待ちがあって、いま入力欄にいるなら、まとめて入れる。
    /// </summary>
    /// <returns>ここで扱い終えたら true。false なら、これまでどおりすぐ送る。</returns>
    private bool HoldIfNoInputField(string text, bool isCommand)
    {
        if (!_settings.Current.HoldTextWithoutInputField) return false;
        // VoiceDock 自身の画面（辞書など）へは、これまでどおり送る
        if (FocusProbe.IsSelfForeground()) return false;

        var verdict = LookAtFocus(out var focus);
        if (verdict == FocusVerdict.Password) return false;
        // 分からない場所では、入力待ちがあっても新しい文章は止めない（そのアプリで話し続けても入らなくなるため）
        if (IsUnclearField(verdict, focus)) return false;

        // 定型文もコマンドとして届くが、中身は文章なので持っておく
        isCommand = isCommand && !text.Any(char.IsLetterOrDigit);
        bool canRelease = verdict != FocusVerdict.NotEditable;
        if (_pending.Count == 0)
        {
            if (verdict != FocusVerdict.NotEditable) return false;
            if (isCommand)
            {
                // 改行や記号だけを後から入れても意味がない
                _log.Info("入力欄が見つからないため、記号や改行を入力しませんでした");
                return true;
            }
        }

        Hold(text, isCommand);
        // 入力欄に移ってから話したのなら、そこへ入れるつもりとみなす（クリックせずに移ったときに、たまり続けないように）
        if (canRelease && !ForegroundAppInfo.IsForegroundHigher()) ReleasePending();
        else ShowPending();
        return true;
    }

    /// <summary>いまのキー入力の行き先が、文字の入る欄かどうかを調べる。</summary>
    private FocusVerdict LookAtFocus(out FocusSnapshot focus)
    {
        focus = FocusProbe.Probe(patient: _pending.Count > 0);
        return TextInjector.HasTextInputFocus() ? FocusClassifier.Classify(focus) : FocusVerdict.NotEditable;
    }

    /// <summary>入る欄かどうかも、入力待ちの文章を入れてよいかも分からない場所か。</summary>
    private static bool IsUnclearField(FocusVerdict verdict, FocusSnapshot focus) =>
        verdict == FocusVerdict.Unknown && !FocusClassifier.CanRelease(focus);

    private void Hold(string text, bool isCommand)
    {
        bool first = _pending.Count == 0;
        _pendingIsNewest = true;
        long id = isCommand ? 0 : AddHistory(text, "", pending: true);
        var dropped = _pending.Add(new PendingItem(text, isCommand, id), DateTime.UtcNow);
        if (dropped.Count > 0) SettleHistory(dropped, "");
        if (!first) return;

        _log.Info("入力欄が見つからないため、文章を入力待ちにしました");
        TextInjector.GetPrimaryButton();   // 入力欄から外れたときのクリックを、ここで読み捨てる
        _pendingProbedAtTick = 0;
        _pendingTimer.Start();
    }

    private void ShowPending()
    {
        _overlay.SetPendingNotice($"入力欄をクリックすると入力します（{_pending.TextCount} 件）");
        // 画面の表示を使わない設定でも、入らなかったことに気づけるようにする
        if (_overlay.Position == OverlayPosition.Hidden && _pending.Count == 1)
            ToastWindow.Show("入力欄が見つからないため、文章を入力待ちにしました。入力欄をクリックすると入力します。");
    }

    private async void OnPendingTick()
    {
        if (_pending.Count == 0) { _pendingTimer.Stop(); return; }

        if (_pending.IsExpired(DateTime.UtcNow))
        {
            DiscardPending("時間切れ");
            _overlay.ShowNotice("入力しませんでした。認識履歴に残しています", TimeSpan.FromSeconds(4));
            return;
        }

        var (down, pressed) = TextInjector.GetPrimaryButton();
        if (pressed)
        {
            _pending.NoteClick(TextInjector.GetWindowUnderCursor());
            _pendingClicks++;
        }
        // ドラッグの途中や、押した直後の移り変わりの間は調べない
        if (down || _pendingProbing) return;
        long now = Environment.TickCount64;
        if (now - _pendingProbedAtTick < PendingProbeIntervalMs) return;
        _pendingProbedAtTick = now;

        int clicks = _pendingClicks;
        var window = TextInjector.GetForegroundWindowHandle();
        var handle = TextInjector.GetFocusedHandle();
        bool self = FocusProbe.IsSelfForeground();
        _pendingProbing = true;
        FocusSnapshot focus;
        try { focus = await FocusProbe.ProbeAsync(); }
        finally { _pendingProbing = false; }

        // 調べている間に、クリックした・移った・片付いたなら、この答えは使わない
        if (_pending.Count == 0 || clicks != _pendingClicks) return;
        if (TextInjector.GetForegroundWindowHandle() != window || TextInjector.GetFocusedHandle() != handle) return;
        if (TextInjector.GetPrimaryButton() is { Pressed: true })
        {
            _pending.NoteClick(TextInjector.GetWindowUnderCursor());
            _pendingClicks++;
            return;
        }

        bool canRelease = !self && handle != IntPtr.Zero && FocusClassifier.CanRelease(focus)
                          && !ForegroundAppInfo.IsForegroundHigher();
        var probe = new ReleaseProbe(window, $"{handle}/{focus.ElementKey}", canRelease,
            window != IntPtr.Zero && window == _homeWindow);
        if (_pending.Evaluate(probe, DateTime.UtcNow) == PendingDecision.Release) ReleasePending();
    }

    /// <summary>入力待ちの文章を、いまの入力欄へまとめて入れる。</summary>
    private void ReleasePending()
    {
        // 先に取り出す。入れるのに失敗しても戻さない（二重に入るのを防ぐ。文章は履歴に残る）
        var items = TakePending();
        if (items.Count == 0) return;

        bool spaced = RecognitionLanguages.UsesWordSpacing(_settings.Current.RecognitionLanguage);
        var window = TextInjector.GetForegroundWindowHandle();
        var output = PendingQueue.Combine(items, spaced);
        if (spaced) output = WithLeadingSpace(output, window);

        var app = Inject(output, isCommand: false);
        if (app.Length == 0 && _lastInjectFailed)
            _overlay.ShowNotice("入力できませんでした。認識履歴に残しています", TimeSpan.FromSeconds(4));
        else
            _log.Info($"入力待ちの文章を入力しました（{items.Count(i => !i.IsCommand)} 件）");
        if (spaced && app.Length > 0) RememberSpacing(output, items[^1].IsCommand, window);
        SettleHistory(items, app);
    }

    /// <summary>入力待ちの文章を、入れずに片付ける（履歴には残る）。</summary>
    private void DiscardPending(string reason)
    {
        var items = TakePending();
        if (items.Count == 0) return;
        _log.Info($"入力待ちの文章を入力せずに片付けました ({reason})");
        SettleHistory(items, "");
    }

    private IReadOnlyList<PendingItem> TakePending()
    {
        _pendingTimer.Stop();
        _overlay.SetPendingNotice(null);
        return _pending.TakeAll();
    }

    /// <summary>
    /// 履歴の文章を利用者が自分で使った（コピー・もう一度入力）ので、入力待ちなら外す。二重に入るのを防ぐ。
    /// UI スレッドで呼ぶこと。
    /// </summary>
    public void TakeOverPending(long historyId)
    {
        if (_pending.Remove(historyId) is not { } item) return;
        SettleHistory(new[] { item }, "");
        if (_pending.Count == 0) TakePending();
        else ShowPending();
    }

    /// <summary>入力待ちのいちばん新しい 1 件を取り消す。</summary>
    private void UndoPending(string reason)
    {
        if (_pending.PopNewest() is not { } item) return;
        _log.Info($"入力待ちの文章を 1 件取り消しました ({reason})");
        SettleHistory(new[] { item }, "");
        if (_pending.Count == 0) TakePending();
        else ShowPending();
        if (!item.IsCommand) RecordUndone(item.Text);
    }

    /// <summary>入力待ちだった文章の、履歴の入力先を決める。</summary>
    private void SettleHistory(IReadOnlyList<PendingItem> items, string app)
    {
        var ids = items.Where(i => i.HistoryId != 0).Select(i => i.HistoryId).ToHashSet();
        if (ids.Count == 0) return;
        lock (_sync)
        {
            for (var node = _history.First; node != null; node = node.Next)
                if (ids.Contains(node.Value.Id)) node.Value = node.Value with { App = app, Pending = false };
        }
        HistoryChanged?.Invoke();
    }

    private long _lastHistoryId;

    /// <returns>履歴の番号</returns>
    private long AddHistory(string text, string app, bool pending = false)
    {
        var record = new RecognitionRecord(DateTime.Now, text, app, ++_lastHistoryId, pending);
        lock (_sync)
        {
            _history.AddFirst(record);
            while (_history.Count > MaxHistory) _history.RemoveLast();
        }
        HistoryAdded?.Invoke(record);
        return record.Id;
    }

    /// <summary>認識履歴を消去する。取り消した文章の集計も、話した内容なので一緒に消す。</summary>
    public void ClearHistory()
    {
        DiscardPending("履歴を消した");
        lock (_sync) _history.Clear();
        _undone.Clear();
        HistoryCleared?.Invoke();
        UndoneChanged?.Invoke();
    }

    /// <summary>
    /// 取り消した文章を集計し、同じ文章を何度も取り消していれば辞書への登録を勧める。UI スレッドで呼ぶ。
    /// </summary>
    private void RecordUndone(string text)
    {
        bool suggest = _undone.Record(text, _settings.Current.SuggestFrequentUndo, out var entry);
        UndoneChanged?.Invoke();
        if (suggest) FrequentUndoDetected?.Invoke(entry);
    }

    /// <summary>
    /// 履歴の文字を、最後に音声入力したウィンドウへもう一度入力する。
    /// 履歴画面のボタンから呼ぶため、その時点では VoiceDock の画面が前面にある。
    /// 入力先を前面に戻してから送る。入力先が既に無い場合や、入力欄が無くて入らなかった場合は false。
    /// </summary>
    public async Task<bool> ReinjectAsync(string text, long historyId)
    {
        if (!TextInjector.TryActivateWindow(_lastTargetWindow)) return false;

        // 入力待ちのままだと、入力先に戻ったところで同じ文章がもう一度入ってしまう
        TakeOverPending(historyId);

        // 前面が切り替わり、入力欄にフォーカスが戻るのを待つ
        await Task.Delay(250);
        Inject(text, isCommand: false);
        // 入らなかったときは Inject が入力した文字数を 0 にする
        if (_lastInjectedLength == 0)
        {
            _log.Info("履歴の文字をもう一度入力できませんでした");
            return false;
        }
        _log.Info("履歴の文字をもう一度入力しました");
        return true;
    }

    /// <summary>直前の入力が、入力欄が無いなどで入らなかったか。</summary>
    private bool _lastInjectFailed;

    /// <summary>
    /// テキストを前面アプリへ入力する。入力方式はアプリ別設定があればそれを優先する。
    /// 入力欄が無い等で失敗した場合は何もしない（エラー通知なし）。
    /// </summary>
    /// <returns>入力できたアプリの名前。入力欄が無く入らなかった場合は空。</returns>
    private string Inject(string text, bool isCommand)
    {
        var window = TextInjector.GetForegroundWindowHandle();
        var app = TextInjector.GetForegroundProcessName();
        if (app.Length > 0)
        {
            lock (_sync) _seenApps.Add(app);
        }

        var method = ResolveInputMethod(app);

        // 改行やタブだけの操作はクリップボード貼り付けに向かないため直接入力する。
        // 定型文や記号は、直接入力を受け付けないアプリでも入るよう、選んだ入力方式に従う
        bool keysOnly = text.All(c => c is '\n' or '\r' or '\t');
        bool ok = method == InputMethod.Clipboard && !keysOnly
            ? TextInjector.SendViaClipboard(text)
            : TextInjector.SendText(text, ResolveNewlineMode(app));

        _lastInjectFailed = !ok;
        if (!ok)
        {
            _log.Info("テキスト入力欄が見つからないため流し込みをスキップしました");
            _lastInjectedLength = 0;
            _lastInjectedApp = "";
            _lastInjectedText = "";
            return "";
        }

        // 止めた後に届いた確定テキストや、履歴からの再入力でも IME をオフにしているため、
        // 入力し終えてから間を置いて戻す
        ScheduleImeRestore();

        _lastInjectedLength = CountTextElements(text);
        _lastInjectedApp = app;
        // 英語で補った先頭のスペースは、取り消した文章の集計には含めない
        _lastInjectedText = isCommand ? "" : text.Trim();
        _lastTargetWindow = window;
        _homeWindow = window;
        _pendingIsNewest = false;
        LastTargetApp = app;
        LastUsedUtc = DateTime.UtcNow;
        return app;
    }

    /// <summary>絵文字・結合文字を 1 文字として数える（BackSpace の回数に合わせるため）。</summary>
    private static int CountTextElements(string text)
    {
        var enumerator = System.Globalization.StringInfo.GetTextElementEnumerator(text);
        int count = 0;
        while (enumerator.MoveNext()) count++;
        return count;
    }

    /// <summary>
    /// 動作チェック画面のテスト入力。音声入力と同じ経路（アプリ別の入力方式・改行、IME の扱い）で
    /// 前面の入力欄へ文字を入れる。入力先のアプリ名を返す（入らなかった場合は空）。
    /// 取り消しの対象にはしない（テストの文字を「とりけし」で消せても紛らわしいため）。
    /// </summary>
    public string InjectTest(string text)
    {
        var app = Inject(text, isCommand: false);
        _lastInjectedLength = 0;
        _lastInjectedApp = "";
        _lastInjectedText = "";
        return app;
    }

    /// <summary>アプリ別の改行の送り方の上書きがあればそれを、無ければ既定の送り方を返す。</summary>
    public NewlineMode ResolveNewlineMode(string appName)
    {
        var s = _settings.Current;
        if (appName.Length > 0 && s.AppNewlineModes.TryGetValue(appName, out var perApp))
            return perApp;
        return s.NewlineMode;
    }

    /// <summary>アプリ別の入力方式の上書きがあればそれを、無ければ既定の入力方式を返す。</summary>
    public InputMethod ResolveInputMethod(string appName)
    {
        var s = _settings.Current;
        if (appName.Length > 0 && s.AppInputMethods.TryGetValue(appName, out var perApp))
            return perApp;
        return s.InputMethod;
    }

    /// <summary>取り消せる入力が残っているか（トレイメニューの表示用）。</summary>
    public bool CanUndo => _settings.Current.UndoEnabled && (_pending.Count > 0 || _lastInjectedLength > 0);

    /// <summary>直前に入力したテキストを取り消す（入力した文字数ぶん BackSpace を送る）。</summary>
    /// <param name="reactivateTarget">
    /// トレイメニューから呼ぶときは true。メニューを開いた時点で入力先のアプリは前面でなくなっているため、
    /// 入力したウィンドウを前面に戻してから取り消す。
    /// </param>
    public void UndoLastInjection(string reason, bool reactivateTarget = false)
    {
        _dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(async () =>
        {
            if (!_settings.Current.UndoEnabled) return;

            // 最後に話した文章がまだ入力待ちなら、そちらが「直前の入力」
            if (_pending.Count > 0 && (_pendingIsNewest || _lastInjectedLength == 0))
            {
                UndoPending(reason);
                return;
            }

            int count = _lastInjectedLength;
            if (count <= 0)
            {
                _log.Info("取り消せる入力がありません");
                ToastWindow.Show("取り消せる入力がありません。");
                return;
            }

            if (reactivateTarget && TextInjector.GetForegroundWindowHandle() != _lastTargetWindow)
            {
                if (!TextInjector.TryActivateWindow(_lastTargetWindow))
                {
                    ToastWindow.Show("入力したウィンドウが見つからないため、取り消せませんでした。", ToastKind.Warning);
                    return;
                }
                // 前面が切り替わり、入力欄にフォーカスが戻るのを待つ
                await Task.Delay(250);
                if (_lastInjectedLength != count) return;   // 待っている間に別の入力や取り消しがあった
            }

            // 入力した直後に別のアプリやウィンドウへ移っている場合、そこで BackSpace を送ると
            // 無関係な文字を消してしまう。入力先が変わっていたら取り消さない。
            var current = TextInjector.GetForegroundProcessName();
            bool otherApp = _lastInjectedApp.Length > 0 &&
                            !string.Equals(current, _lastInjectedApp, StringComparison.OrdinalIgnoreCase);
            bool otherWindow = _lastTargetWindow != IntPtr.Zero &&
                               TextInjector.GetForegroundWindowHandle() != _lastTargetWindow;
            if (otherApp || otherWindow)
            {
                _log.Info($"入力先が変わっているため取り消しを中止しました（入力時: {_lastInjectedApp} / 現在: {current}）");
                ToastWindow.Show(otherApp
                    ? $"入力したアプリ（{_lastInjectedApp}）が前面にないため、取り消しを中止しました。"
                    : "入力したウィンドウが前面にないため、取り消しを中止しました。", ToastKind.Warning);
                return;
            }

            bool undone = TextInjector.SendBackspaces(count);
            if (undone)
                _log.Info($"直前の入力 {count} 文字を取り消しました ({reason})");
            else
                _log.Info("取り消し先の入力欄が見つかりませんでした");

            var undoneText = _lastInjectedText;

            // 二重に取り消さないようクリアする
            _lastInjectedLength = 0;
            _lastInjectedApp = "";
            _lastInjectedText = "";

            if (undone && undoneText.Length > 0) RecordUndone(undoneText);
        }));
    }

    /// <summary>
    /// 実際の認識モードの通知。ローカル処理を希望したのに使えなかった場合は、
    /// 毎回うるさくならないよう起動後 1 回だけ通知する。
    /// </summary>
    private void OnRecognitionModeReported(string mode)
    {
        _dispatcher.BeginInvoke(() =>
        {
            switch (mode)
            {
                case "local":
                    if (!_localModeNotified)
                    {
                        _localModeNotified = true;
                        ToastWindow.Show("端末内で音声認識しています（音声はクラウドに送信されません）。");
                    }
                    _log.Info("認識モード: 端末内処理 (processLocally)");
                    break;
                case "downloading":
                    if (!_localFallbackNotified)
                    {
                        _localFallbackNotified = true;
                        ToastWindow.Show("端末内認識の言語パックを取得しています。完了までクラウド認識で動作します。", ToastKind.Warning);
                    }
                    _log.Info("認識モード: クラウド（端末内認識の言語パックを取得中）");
                    break;
                case "unsupported":
                    if (!_localFallbackNotified)
                    {
                        _localFallbackNotified = true;
                        ToastWindow.Show("このブラウザは端末内認識に対応していないため、クラウド認識で動作します。", ToastKind.Warning);
                    }
                    _log.Info("認識モード: クラウド（端末内認識は非対応）");
                    break;
                default:
                    _log.Info("認識モード: クラウド");
                    break;
            }
        });
    }

    private void OnRecognitionError(string detail)
    {
        _dispatcher.BeginInvoke(() =>
        {
            // ログには毎回残すが、通知は種類ごとに間隔を空ける。
            // 認識エンジンは同じエラーを短時間に何度も返すことがあり、
            // そのたびに通知を出すと画面が埋まってしまう。
            switch (detail)
            {
                case "not-allowed":
                case "service-not-allowed":
                    _log.Error($"マイクの使用が許可されていません ({detail})");
                    SetErrorState();
                    if (ShouldNotify(detail))
                        ToastWindow.Show("マイクの使用が許可されていません。Windows の設定（プライバシーとセキュリティ → マイク）と、" +
                                         "認識用ブラウザのマイクの許可を確認してください。", ToastKind.Error);
                    StopAfterFatalError("マイクを使えない");
                    break;
                case "audio-capture":
                    // マイクが無い・無効になっている。「入力中」の表示のまま何も入らない状態にしない
                    _log.Error("マイクから音声を取り込めません (audio-capture)");
                    SetErrorState();
                    if (ShouldNotify(detail))
                        ToastWindow.Show("マイクが見つからないか、使えない状態です。マイクの接続と、Windows のサウンド設定を確認してください。",
                            ToastKind.Error);
                    StopAfterFatalError("マイクが見つからない");
                    break;
                case "language-not-supported":
                    _log.Error("選んだ認識言語に、認識エンジンが対応していません");
                    SetErrorState();
                    if (ShouldNotify(detail))
                        ToastWindow.Show("選んだ認識言語に対応していません。設定で認識言語を変えてください。", ToastKind.Error);
                    StopAfterFatalError("言語に対応していない");
                    break;
                case "aborted":
                    // 止めた・マイクや言語を切り替えたときに出る。異常ではない
                    break;
                case "speech-unsupported":
                    _log.Error("このブラウザは Web Speech API に対応していません");
                    SetErrorState();
                    if (ShouldNotify(detail))
                        ToastWindow.Show("お使いのブラウザは音声認識に対応していません。Microsoft Edge か Google Chrome を入れてください。",
                            ToastKind.Error);
                    StopAfterFatalError("ブラウザが音声認識に対応していない");
                    break;
                case "haas-load":
                    _log.Error("Haas のモデルを読み込めませんでした");
                    SetErrorState();
                    if (ShouldNotify(detail))
                        ToastWindow.Show("Haas のモデルを読み込めませんでした。設定の「認識方式」で、モデルを削除してダウンロードし直してください。", ToastKind.Error);
                    StopAfterFatalError("モデルを読み込めない");
                    break;
                case "haas-runtime":
                    _log.Error("Visual C++ ランタイムが入っていないため、Haas を使えません");
                    SetErrorState();
                    if (ShouldNotify(detail))
                        ToastWindow.Show("Haas を使うには「Microsoft Visual C++ 再頒布可能パッケージ（x64）」が必要です。入れてから、VoiceDock を起動し直してください。", ToastKind.Error);
                    StopAfterFatalError("Visual C++ ランタイムが無い");
                    break;
                case "haas-failed":
                    _log.Error("Haas の認識に失敗しました");
                    SetErrorState();
                    if (ShouldNotify(detail))
                        ToastWindow.Show("認識に失敗しました。詳しくはログをご確認ください。", ToastKind.Error);
                    StopAfterFatalError("認識に失敗した");
                    break;
                case "network":
                    _log.Warn("認識でネットワークエラーが発生しました");
                    if (ShouldNotify(detail))
                        ToastWindow.Show("音声認識のネットワークエラーが発生しました。接続を確認してください。", ToastKind.Warning);
                    break;
                default:
                    _log.Warn($"認識エラー: {detail}");
                    break;
            }
        });
    }

    /// <summary>続けても認識できないエラーのときは、音声入力を止める（エラーの表示は残す）。</summary>
    private void StopAfterFatalError(string reason)
    {
        lock (_sync)
        {
            if (!_listening) return;
            StopListening(reason);
        }
        _overlay.HideOverlay();
        if (_pending.Count > 0) ShowPending();
    }

    /// <summary>同じ内容の通知を短時間に繰り返さないための判定。</summary>
    private bool ShouldNotify(string key)
    {
        var now = DateTime.UtcNow;
        if (_errorNoticedAtUtc.TryGetValue(key, out var last) && now - last < ErrorNoticeInterval)
            return false;
        _errorNoticedAtUtc[key] = now;
        return true;
    }

    private void SetErrorState()
    {
        _inErrorState = true;
        RefreshTrayState();
    }

    /// <summary>
    /// エラー表示を解除する。一度赤くなったまま戻らないと、
    /// 問題が解決したあとも壊れているように見えてしまう。
    /// </summary>
    private void ClearErrorState()
    {
        if (!_inErrorState) return;
        _inErrorState = false;
        _errorNoticedAtUtc.Clear();
        RefreshTrayState();
        _log.Info("認識できたため、エラー表示を解除しました");
    }

    private void ResetSilenceTimer()
    {
        _dispatcher.BeginInvoke(() =>
        {
            StopSilenceTimer();
            // 止めた後に届いた分でタイマーを作り直さない
            lock (_sync) if (!_listening) return;

            // 0 秒は「自動停止しない」
            int seconds = _settings.Current.SilenceAutoStopSeconds;
            if (seconds <= 0) return;

            _silenceTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(seconds) };
            _silenceTimer.Tick += (_, _) =>
            {
                lock (_sync)
                {
                    if (!_listening) { StopSilenceTimer(); return; }
                    _log.Info($"{seconds} 秒間無音が続いたため音声入力を自動停止します");
                    StopListening("無音自動停止");
                    // 黙って消えると、気づかず話し続けてしまう
                    _overlay.ShowNotice("無音のため停止しました", TimeSpan.FromSeconds(2));
                }
            };
            _silenceTimer.Start();
        });
    }

    private void StopSilenceTimer()
    {
        _silenceTimer?.Stop();
        _silenceTimer = null;
    }

    /// <summary>音声入力中でなければ、少し待ってから IME を元に戻すよう予約する（予約済みなら延ばす）。</summary>
    private void ScheduleImeRestore()
    {
        lock (_sync) if (_listening) return;
        _imeRestoreTimer.Stop();
        _imeRestoreTimer.Start();
    }

    public void Dispose()
    {
        StopSilenceTimer();
        _pendingTimer.Stop();
        // 終了時にオフのまま残さない
        _imeRestoreTimer.Stop();
        TextInjector.RestoreSuppressedIme();
    }
}
