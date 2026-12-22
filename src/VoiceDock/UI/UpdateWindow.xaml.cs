using System.Diagnostics;
using System.Text;
using System.Linq;
using System.Windows;
using System.Windows.Automation.Peers;
using VoiceDock.Models;
using VoiceDock.Services;

namespace VoiceDock.UI;

/// <summary>
/// 更新の案内と適用を行う画面。
/// ダウンロード → SHA256 検証 → 入れ替え → 再起動 までを進捗表示つきで行う。
/// </summary>
public partial class UpdateWindow : Window
{
    private readonly UpdateService _updater;
    private readonly UpdateInfo _info;
    private readonly SettingsService _settings;
    private readonly Func<bool> _confirmClose;
    private readonly Action _shutdown;

    /// <summary>ダウンロード中かどうか（多重実行と、閉じたときの中断判定に使う）。</summary>
    private bool _working;

    /// <summary>exe の入れ替え中かどうか。この間は閉じさせない。</summary>
    private bool _applying;

    /// <summary>ダウンロードの中断用。</summary>
    private CancellationTokenSource? _cts;

    /// <summary>裏で進んでいるダウンロードの表示をやめるため。</summary>
    private CancellationTokenSource? _watchCts;

    /// <summary>「この版は入れない」が押されたかどうか（呼び出し元が案内を取り下げるために見る）。</summary>
    public bool Skipped { get; private set; }

    /// <summary>このまま閉じても、使っていないときに自動で入れ替える予定か（画面の案内と同じ条件）。</summary>
    public bool AutoApplyExpected =>
        _settings.Current.AutoApplyUpdate
        && _settings.Current.UpdateCheckMode != UpdateCheckMode.Manual
        && _settings.Current.SkippedVersion != _info.Version.ToString()
        && _canWrite;

    private readonly bool _canWrite;

    public UpdateWindow(UpdateService updater, UpdateInfo info, SettingsService settings,
        Func<bool> confirmClose, Action shutdown)
    {
        InitializeComponent();
        WindowBehavior.Attach(this, "Update", closeOnEscape: false);   // Esc は「あとで」ボタン（IsCancel）が受ける
        _updater = updater;
        _info = info;
        _settings = settings;
        _confirmClose = confirmClose;
        _shutdown = shutdown;

        VersionText.Text = $"いまの版 v{UpdateService.CurrentVersion} → 新しい版 v{info.Version}\n更新すると、VoiceDock が自動で再起動します";
        var notes = FormatReleaseNotes(info.ReleaseNotes);
        NotesText.Text = notes.Length > 0 ? notes : "（変更点の説明はありません）";

        // 書き込みできない場所（Program Files 等）に置かれている場合は自動更新できない
        _canWrite = UpdateService.CanWriteToInstallDir(out var dir);
        AutoNoteText.Visibility = AutoApplyExpected ? Visibility.Visible : Visibility.Collapsed;
        if (!_canWrite)
        {
            // 進められる操作は配布ページだけなので、そちらを主ボタンにする
            UpdateButton.IsDefault = false;
            UpdateButton.Visibility = Visibility.Collapsed;
            ReleasePageButton.Style = (Style)FindResource("PrimaryButton");
            ReleasePageButton.IsDefault = true;
            SetStatus($"⚠ VoiceDock.exe のあるフォルダーに書き込めないため、ここからは更新できません（{dir}）。" +
                      "［配布ページを開く］から新しい exe をダウンロードして、差し替えてください。", "WarnBrush");
        }
        else if (updater.IsDownloaded(info))
        {
            SetStatus("ダウンロードは済んでいます。［今すぐ更新］ですぐに入れ替えます。");
        }
        else if (updater.IsDownloading(info))
        {
            _ = WatchDownloadAsync();
        }
    }

    /// <summary>裏で進んでいるダウンロードの進み具合を表示する。</summary>
    private async Task WatchDownloadAsync()
    {
        var cts = _watchCts = new CancellationTokenSource();
        Progress.Visibility = Visibility.Visible;
        SetStatus("裏でダウンロードしています…");
        var progress = new Progress<double>(p =>
        {
            if (cts.IsCancellationRequested) return;
            Progress.Value = p * 100;
            SetStatus($"裏でダウンロードしています… {p * 100:F0}%", announce: false);
        });
        try
        {
            await _updater.DownloadAsync(_info, progress, cts.Token);
            if (cts.IsCancellationRequested) return;
            cts.Cancel();   // 遅れて届く進み具合で表示を上書きしない
            Progress.Visibility = Visibility.Collapsed;
            SetStatus("ダウンロードは済んでいます。［今すぐ更新］ですぐに入れ替えます。");
        }
        catch (Exception) when (cts.IsCancellationRequested)
        {
            // 画面を閉じたか、［今すぐ更新］に引き継いだ
        }
        catch (Exception ex)
        {
            cts.Cancel();
            Progress.Visibility = Visibility.Collapsed;
            ShowFailure(ex);
        }
    }

    private async void Update_Click(object sender, RoutedEventArgs e)
    {
        if (_working || !_canWrite) return;
        if (!_confirmClose()) return;
        _working = true;

        var cts = _cts = new CancellationTokenSource();
        SetBusyUi(true);
        SetStatus("ダウンロードしています…");

        try
        {
            var progress = new Progress<double>(p =>
            {
                if (_applying || !_working || cts.IsCancellationRequested) return;
                Progress.Value = p * 100;
                SetStatus($"ダウンロードしています… {p * 100:F0}%", announce: false);
            });

            // 裏のダウンロードがあれば相乗りする（待ち受けを始めてから、表示だけの待ち受けをやめる）
            var download = _updater.DownloadAsync(_info, progress, cts.Token);
            _watchCts?.Cancel();
            var file = await download;

            // ダウンロードの間に辞書などを開いて入力していれば、もう一度確かめる
            if (!_confirmClose())
            {
                SetStatus("入力中の内容を残すため、更新を取りやめました。［今すぐ更新］でいつでもやり直せます。");
                Progress.Visibility = Visibility.Collapsed;
                return;
            }

            // ここから先は中断できない。閉じる操作もブロックする
            _applying = true;
            CloseButton.IsEnabled = false;
            SetStatus("更新を適用しています…");
            Progress.IsIndeterminate = true;

            // 数十 MB のコピーを含むため、UI スレッドを止めないよう別スレッドで行う
            bool applied = await Task.Run(() => _updater.ApplyUpdate(file));
            if (applied)
            {
                // 新しいバージョンが起動済み。こちらは速やかに終了する
                _shutdown();
                return;
            }

            SetStatus("⚠ 更新に失敗しました。元のバージョンのまま動作しています。［配布ページを開く］から新しい exe をダウンロードして、差し替えてください。",
                "DangerBrush");
            Progress.Visibility = Visibility.Collapsed;
            ToastWindow.Show("更新に失敗しました。［配布ページを開く］から新しい exe をダウンロードして、差し替えてください。", ToastKind.Error);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            SetStatus(_updater.IsDownloading(_info)
                ? "ここでの更新を中止しました。自動で入れ替えるためのダウンロードは、裏で続いています。"
                : "ダウンロードを中止しました。");
            Progress.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            Progress.Visibility = Visibility.Collapsed;
            ShowFailure(ex);
        }
        finally
        {
            _applying = false;
            _working = false;
            _cts?.Dispose();
            _cts = null;
            Progress.IsIndeterminate = false;
            SetBusyUi(false);
        }
    }

    /// <summary>失敗の理由と、次にできることを表示する。</summary>
    private void ShowFailure(Exception ex)
    {
        var text = ex switch
        {
            UpdateVerificationException =>
                "ダウンロードしたファイルが配布元のものと一致しないため、使いませんでした。もう一度試すか、［配布ページを開く］からダウンロードしてください。",
            System.Net.Http.HttpRequestException { StatusCode: System.Net.HttpStatusCode.NotFound } =>
                "配布ファイルが見つかりませんでした。［配布ページを開く］からダウンロードしてください。",
            System.Net.Http.HttpRequestException { StatusCode: { } code } =>
                $"配布元が要求を受け付けませんでした（{(int)code}）。しばらくしてから試すか、［配布ページを開く］からダウンロードしてください。",
            _ => $"更新できませんでした。{UserMessage.Describe(ex)}うまくいかないときは、［配布ページを開く］からダウンロードしてください。",
        };
        SetStatus("⚠ " + text, "DangerBrush");
    }

    /// <summary>進み具合や結果を表示する。brushKey を省くと補足の色。announce は読み上げへ知らせるか。</summary>
    private void SetStatus(string text, string? brushKey = null, bool announce = true)
    {
        StatusText.Visibility = Visibility.Visible;
        StatusText.Text = text;
        if (brushKey == null) StatusText.ClearValue(System.Windows.Controls.TextBlock.ForegroundProperty);
        else StatusText.Foreground = (System.Windows.Media.Brush)FindResource(brushKey);
        if (announce)
        {
            UIElementAutomationPeer.CreatePeerForElement(StatusText)?
                .RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }
    }

    /// <summary>ダウンロード中は他の操作を止め、「あとで」を中止ボタンに変える。</summary>
    private void SetBusyUi(bool busy)
    {
        UpdateButton.IsEnabled = !busy;
        SkipButton.IsEnabled = !busy;
        ReleasePageButton.IsEnabled = !busy;
        CloseButton.IsEnabled = true;
        CloseButton.Content = busy ? "中止" : "あとで";
        if (busy) Progress.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// ダウンロード中に閉じられたら、通信を止めて書きかけの一時ファイルを残さない。
    /// exe の入れ替え中は、途中で終了すると復旧できなくなるため閉じさせない。
    /// </summary>
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (_applying)
        {
            e.Cancel = true;
            SetStatus("更新を適用しています。完了するまでお待ちください。");
            return;
        }
        _cts?.Cancel();
        _watchCts?.Cancel();
        base.OnClosing(e);
    }

    private void ReleasePage_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(_info.ReleaseUrl) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ToastWindow.Show($"ページを開けませんでした。{UserMessage.Describe(ex)}", ToastKind.Error);
        }
    }

    private void Skip_Click(object sender, RoutedEventArgs e)
    {
        _settings.Update(s => s.SkippedVersion = _info.Version.ToString());
        Skipped = true;
        ToastWindow.Show($"v{_info.Version} は入れません。お知らせも出しません。トレイメニューの「ヘルプ → 更新を確認」からは、いつでも更新できます。");
        Close();
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        // ダウンロード中は「中止」として働き、画面は残す
        if (_working)
        {
            if (!_applying) _cts?.Cancel();
            return;
        }
        Close();
    }

    /// <summary>
    /// リリースノートの Markdown を、そのまま読める平文へ整える。
    /// 「## 見出し」「- 箇条書き」「|表|」がそのまま出ると読みにくいため。
    /// </summary>
    private static string FormatReleaseNotes(string markdown)
    {
        var sb = new StringBuilder();
        foreach (var raw in markdown.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.TrimEnd();

            // 「ダウンロード」の節（ファイル名・SHA256 の表と README への案内）は、配布ページ向けなので出さない
            if (line.StartsWith("#") && line.TrimStart('#').Trim() == "ダウンロード") break;

            // 表の区切り行（|---|---|）は読む意味がないので落とす
            if (line.StartsWith("|") && line.Trim('|', '-', ':', ' ').Length == 0) continue;

            if (line.StartsWith("#"))
            {
                var text = line.TrimStart('#').Trim();
                if (text.Length == 0) continue;
                if (sb.Length > 0) sb.AppendLine();
                sb.AppendLine("■ " + Inline(text));
                continue;
            }

            if (line.StartsWith(">"))
            {
                sb.AppendLine("  " + Inline(line.TrimStart('>').Trim()));
                continue;
            }

            if (line.StartsWith("- ") || line.StartsWith("* "))
            {
                sb.AppendLine("・" + Inline(line[2..].Trim()));
                continue;
            }

            if (line.StartsWith("|"))
            {
                var cells = line.Trim('|').Split('|').Select(c => Inline(c.Trim()));
                sb.AppendLine("  " + string.Join(" / ", cells));
                continue;
            }

            sb.AppendLine(Inline(line));
        }
        return sb.ToString().Trim();
    }

    /// <summary>行内の Markdown 記法（**強調**・`コード`・[表示](URL)）を落とす。</summary>
    private static string Inline(string text)
    {
        text = System.Text.RegularExpressions.Regex.Replace(text, @"\[([^\]]+)\]\([^)]+\)", "$1");
        return text.Replace("**", "").Replace("`", "");
    }
}
