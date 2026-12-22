using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using Microsoft.Win32;
using VoiceDock.Models;
using VoiceDock.Services;

namespace VoiceDock.UI;

/// <summary>
/// 定型文の管理画面。上のフォームで 1 件ずつ登録・編集し、下の一覧で確認・検索・削除する。
///
/// 以前は表のセルを直接編集する作りで、本文が 1 行の入力欄だったため、
/// 住所や署名のような改行を含む本文がまともに登録できなかった。
/// 本文は複数行の入力欄にしている。変更は操作のたびに即時保存する。
/// </summary>
public partial class SnippetWindow : Window
{
    private readonly SnippetService _snippets;
    private readonly LogService _log;
    private readonly ObservableCollection<SnippetEntry> _rows;
    private readonly ICollectionView _view;

    /// <summary>フォームで編集中の項目。null なら新規登録の状態。</summary>
    private SnippetEntry? _editing;

    /// <summary>フォームへ読み込んでいる最中は、選択変更などの連鎖を無視する。</summary>
    private bool _loadingForm;

    private readonly Action _openSettings;

    public SnippetWindow(SnippetService snippets, LogService log, Action openSettings)
    {
        InitializeComponent();
        WindowBehavior.Attach(this, "Snippets");
        _snippets = snippets;
        _openSettings = openSettings;

        // 定型文をオフにしたまま登録しても働かない。気づけるように知らせる
        void ShowDisabledWarning() => DisabledPanel.Visibility =
            WindowBehavior.Settings?.Current.SnippetsEnabled == false ? Visibility.Visible : Visibility.Collapsed;
        ShowDisabledWarning();
        Activated += (_, _) => ShowDisabledWarning();
        _log = log;

        _rows = new ObservableCollection<SnippetEntry>(snippets.Entries);
        _view = CollectionViewSource.GetDefaultView(_rows);
        _view.Filter = o => o is SnippetEntry e && MatchesSearch(e);
        Grid.ItemsSource = _view;
        _rows.CollectionChanged += (_, _) => UpdateListState();

        PhraseBox.KeyDown += PhraseBox_KeyDown;
        ExpansionBox.PreviewKeyDown += ExpansionBox_PreviewKeyDown;
        Grid.PreviewKeyDown += Grid_PreviewKeyDown;
        PreviewKeyDown += Window_PreviewKeyDown;

        ListWindowParts.FitToViewport(Scroller, RootGrid, ListRow);

        ClearForm();
        UpdateListState();
        if (_snippets.LoadFailed) ShowLoadFailed();
        Loaded += (_, _) => PhraseBox.Focus();
    }

    private void OpenSettings_Click(object sender, RoutedEventArgs e) => _openSettings();

    // ───────────── フォーム ─────────────

    private void PhraseBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        // 本文は改行を含められるため、話す言葉の欄の Enter は本文の欄へ進むだけにする
        ExpansionBox.Focus();
        ExpansionBox.CaretIndex = ExpansionBox.Text.Length;
    }

    private void ExpansionBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // 本文の欄では Enter が改行になるため、登録は Ctrl+Enter にする
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            Submit();
        }
    }

    private void Primary_Click(object sender, RoutedEventArgs e) => Submit();

    private void New_Click(object sender, RoutedEventArgs e)
    {
        _loadingForm = true;
        Grid.UnselectAll();
        _loadingForm = false;
        ClearForm();
        PhraseBox.Focus();
    }

    /// <summary>フォームの内容で追加（新規）または更新（編集中）する。</summary>
    private void Submit()
    {
        if (_snippets.LoadFailed) return;
        var phrase = PhraseBox.Text.Trim();
        // 本文は前後の空白や改行も意図したものである可能性があるため、そのまま使う。
        // ただし改行コードは LF にそろえる
        var expansion = ExpansionBox.Text.Replace("\r\n", "\n").Replace('\r', '\n');

        if (phrase.Length == 0)
        {
            ListWindowParts.Report(FormStatus, "話す言葉を入力してください。", error: true);
            PhraseBox.Focus();
            return;
        }
        if (expansion.Trim().Length == 0)
        {
            ListWindowParts.Report(FormStatus, "入力する本文を入力してください。", error: true);
            ExpansionBox.Focus();
            return;
        }

        // コマンドは定型文より先に判定されるため、同じ言葉は登録しても働かない
        if (WindowBehavior.Settings?.Current is { } settings && TextProcessor.IsCommandWord(phrase, settings))
        {
            ListWindowParts.Report(FormStatus, $"「{phrase}」は音声コマンドとして使われているため、定型文にできません。別の言葉にしてください。", error: true);
            PhraseBox.Focus();
            return;
        }

        // 照合はひらがな・カタカナを区別しないため、重複もその基準で判定する
        var key = KanaNormalizer.NormalizeKey(phrase);
        var duplicate = _rows.FirstOrDefault(r => !ReferenceEquals(r, _editing) &&
                                                  KanaNormalizer.NormalizeKey(r.Phrase) == key);
        if (duplicate != null)
        {
            var current = duplicate.Expansion.Length > 80 ? duplicate.Expansion[..80] + "…" : duplicate.Expansion;
            bool replace = MessageDialog.Show(this, "同じ言葉の登録があります",
                $"「{duplicate.Phrase}」は既に登録されています。\n" +
                "（ひらがな・カタカナの違いは同じ言葉として扱います）\n\n" +
                $"いまの本文:\n{current}\n\n" +
                "この本文を、いま入力した本文に置き換えますか？",
                MessageDialogKind.Danger, "置き換える", "キャンセル");
            if (!replace) return;
        }
        var before = _rows.ToList();
        if (duplicate != null)
        {
            _loadingForm = true;   // 自分で一覧を書き換える間は、選択の変化に反応しない
            _rows.Remove(duplicate);
        }

        var entry = new SnippetEntry { Phrase = phrase, Expansion = expansion };
        bool updated = _editing != null;
        _loadingForm = true;   // 自分で一覧を書き換える間は、選択の変化に反応しない（最後の ClearForm で戻る）
        if (_editing != null && _rows.IndexOf(_editing) is var index and >= 0)
            _rows[index] = entry;
        else
            _rows.Add(entry);

        bool saved = Persist();
        ForgetUndo();
        // 別の項目を上書きした場合は、消えた内容を戻せるようにする
        if (duplicate != null)
        {
            RememberForUndo(before);
            ListWindowParts.Report(ListStatus, "同じ言葉の登録を上書きしました。");
        }
        _loadingForm = true;
        Grid.UnselectAll();
        _loadingForm = false;
        ClearForm();
        // 検索で絞り込んでいると、いま登録した項目が一覧に出ず、登録できたのか分からない
        if (!MatchesSearch(entry)) SearchBox.Text = "";
        Grid.ScrollIntoView(entry);
        Report(FormStatus, saved, updated || duplicate != null
            ? $"「{phrase}」を更新しました。"
            : $"「{phrase}」を登録しました。");
        PhraseBox.Focus();
    }

    private void ClearForm()
    {
        _loadingForm = true;
        _editing = null;
        PhraseBox.Text = "";
        ExpansionBox.Text = "";
        PrimaryButton.Content = "追加";
        FormStatus.Text = "";
        _loadingForm = false;
    }

    private void LoadIntoForm(SnippetEntry entry)
    {
        _loadingForm = true;
        _editing = entry;
        PhraseBox.Text = entry.Phrase;
        ExpansionBox.Text = entry.Expansion;
        PrimaryButton.Content = "更新";
        ListWindowParts.Report(FormStatus, "選んだ項目を書き直せます。新しく登録するときは［入力欄を空にする］を押してください。");
        _loadingForm = false;
    }

    /// <summary>フォームに、まだ登録していない入力が残っているか。</summary>
    private bool HasUnsavedInput()
    {
        var phrase = PhraseBox.Text.Trim();
        var expansion = ExpansionBox.Text.Replace("\r\n", "\n").Replace('\r', '\n');
        if (_editing == null) return phrase.Length > 0 || expansion.Trim().Length > 0;
        return phrase != _editing.Phrase || expansion != _editing.Expansion;
    }

    // ───────────── 一覧 ─────────────

    /// <summary>入力欄の、まだ登録していない内容を捨ててよいかを確かめる。</summary>
    private bool ConfirmDiscard() =>
        MessageDialog.Show(this, "登録していない入力があります",
            "入力欄の内容は、まだ登録されていません。登録せずに捨てますか？",
            MessageDialogKind.Danger, "捨てる", "入力に戻る");

    private void Grid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        DeleteButton.IsEnabled = Grid.SelectedItems.Count > 0 && !_snippets.LoadFailed;
        if (_loadingForm) return;

        // 書きかけの内容があるのに別の項目を選んだら、黙って上書きせずに確かめる
        bool wouldReplaceForm = Grid.SelectedItems.Count <= 1 && !ReferenceEquals(Grid.SelectedItem, _editing);
        if (wouldReplaceForm && HasUnsavedInput())
        {
            // 確かめるのは、表が選択の処理を終えてから（処理の途中で選択を戻すと、色の付く行と実際の選択がずれる）
            if (_confirmPending) return;
            _confirmPending = true;
            Dispatcher.BeginInvoke(() =>
            {
                _confirmPending = false;
                if (!HasUnsavedInput() || ConfirmDiscard())
                {
                    ApplySelectionToForm();
                    return;
                }
                _loadingForm = true;
                if (_editing != null && _rows.Contains(_editing)) Grid.SelectedItem = _editing;
                else Grid.UnselectAll();
                _loadingForm = false;
                DeleteButton.IsEnabled = Grid.SelectedItems.Count > 0;
            });
            return;
        }
        ApplySelectionToForm();
    }

    /// <summary>捨ててよいかの確認を出す予約をしているか（重ねて出さないため）。</summary>
    private bool _confirmPending;

    /// <summary>一覧で選んだ項目を入力欄へ読み込む（1 件だけ選んだとき）。選択が無くなったら入力欄を空にする。</summary>
    private void ApplySelectionToForm()
    {

        if (Grid.SelectedItems.Count == 1 && Grid.SelectedItem is SnippetEntry entry)
            LoadIntoForm(entry);
        else if (Grid.SelectedItems.Count == 0 && _editing != null)
            ClearForm();
    }

    private void Grid_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (ListWindowParts.LeaveGridByTab(e)) return;

        if (e.Key == Key.Delete)
        {
            e.Handled = true;
            DeleteSelectedRows();
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            SearchBox.Focus();
            SearchBox.SelectAll();
        }
        else if (e.Key == Key.Escape && SearchBox.IsKeyboardFocused && SearchBox.Text.Length > 0)
        {
            // 検索中の Esc は、画面を閉じる前にまず検索を消す
            e.Handled = true;
            SearchBox.Text = "";
        }
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        // 絞り込みで編集中の行が隠れても、入力欄はそのまま保つ
        _loadingForm = true;
        _view.Refresh();
        if (_editing != null && _rows.Contains(_editing) && MatchesSearch(_editing)) Grid.SelectedItem = _editing;
        _loadingForm = false;
        DeleteButton.IsEnabled = Grid.SelectedItems.Count > 0 && !_snippets.LoadFailed;
        UpdateListState();
    }

    private bool MatchesSearch(SnippetEntry entry)
    {
        var query = KanaNormalizer.NormalizeKey(SearchBox?.Text);
        if (query.Length == 0) return true;
        return KanaNormalizer.NormalizeKey(entry.Phrase).Contains(query, StringComparison.Ordinal) ||
               KanaNormalizer.NormalizeKey(entry.Expansion).Contains(query, StringComparison.Ordinal);
    }

    private void UpdateListState()
    {
        int total = _rows.Count;
        int shown = _rows.Count(MatchesSearch);
        CountText.Text = shown == total ? $"{total} 件" : $"{shown} / {total} 件";

        if (_snippets.LoadFailed)
        {
            EmptyText.Visibility = Visibility.Collapsed;
        }
        else if (total == 0)
        {
            EmptyText.Text = "まだ登録がありません。上の欄に入力して［追加］を押してください。";
            EmptyText.Visibility = Visibility.Visible;
        }
        else if (shown == 0)
        {
            EmptyText.Text = "検索に一致する項目がありません。";
            EmptyText.Visibility = Visibility.Visible;
        }
        else
        {
            EmptyText.Visibility = Visibility.Collapsed;
        }
    }

    private void DeleteRows_Click(object sender, RoutedEventArgs e) => DeleteSelectedRows();

    /// <summary>直前の削除や上書きをする前の一覧（元に戻すためのもの）。null なら戻すものが無い。</summary>
    private List<SnippetEntry>? _undoRows;

    private void RememberForUndo(List<SnippetEntry> before)
    {
        _undoRows = before;
        UndoButton.Visibility = Visibility.Visible;
    }

    private void ForgetUndo()
    {
        _undoRows = null;
        UndoButton.Visibility = Visibility.Collapsed;
        ListStatus.Text = "";
    }

    private void Undo_Click(object sender, RoutedEventArgs e)
    {
        if (_undoRows == null) return;
        var before = _undoRows;
        ForgetUndo();
        bool saved = ReplaceRows(before);
        Report(ListStatus, saved, "元に戻しました。");
    }

    /// <summary>一覧をまるごと入れ替えて保存する。入力欄の書きかけは消さない。</summary>
    private bool ReplaceRows(IReadOnlyList<SnippetEntry> rows)
    {
        bool dirty = HasUnsavedInput();
        _loadingForm = true;   // 自分で一覧を書き換える間は、選択の変化に反応しない
        Grid.UnselectAll();
        _rows.Clear();
        foreach (var row in rows) _rows.Add(row);
        bool saved = Persist();
        _loadingForm = false;
        DeleteButton.IsEnabled = false;
        RebindForm(dirty);
        return saved;
    }

    /// <summary>一覧を入れ替えた後、編集中だった項目を入れ替え後の項目に結び直す。</summary>
    private void RebindForm(bool dirty)
    {
        if (_editing == null) return;
        var key = KanaNormalizer.NormalizeKey(_editing.Phrase);
        var match = _rows.FirstOrDefault(r => KanaNormalizer.NormalizeKey(r.Phrase) == key);
        if (dirty)
        {
            _editing = match;
            PrimaryButton.Content = match == null ? "追加" : "更新";
        }
        else if (match != null) LoadIntoForm(match);
        else ClearForm();
    }

    /// <summary>保存の成否に合わせて、結果を表示する。</summary>
    private static void Report(TextBlock target, bool saved, string message) =>
        ListWindowParts.Report(target,
            saved ? message : "保存できませんでした。いまの変更は、VoiceDock を終了すると失われます。", error: !saved);

    /// <summary>ファイルを読み取れなかったときは、理由と対処を出し続け、変更できないようにする。</summary>
    private void ShowLoadFailed()
    {
        LoadFailedText.Text =
            "定型文のファイルを読み取れなかったため、ここでは何も変更できません（中身を失わないための措置です）。\n" +
            "設定の「全般」にある「バックアップから復元…」で戻すか、VoiceDock を終了して次のファイルを直してから起動し直してください。\n" +
            AppPaths.SnippetsFile;
        LoadFailedBanner.Visibility = Visibility.Visible;
        FormPanel.IsEnabled = false;
        ImportButton.IsEnabled = false;
        ExportButton.IsEnabled = false;
        EmptyText.Visibility = Visibility.Collapsed;
    }

    private void DeleteSelectedRows()
    {
        if (_snippets.LoadFailed) return;
        var targets = Grid.SelectedItems.OfType<SnippetEntry>().ToList();
        if (targets.Count == 0)
        {
            ListWindowParts.Report(ListStatus, "削除する項目を一覧から選んでください。", error: true);
            return;
        }

        // 複数件を一度に消す場合は、消す前に確かめる
        if (targets.Count > 1 &&
            !MessageDialog.Show(this, "定型文の削除", $"選んだ {targets.Count} 件を削除します。",
                MessageDialogKind.Danger, "削除する", "キャンセル"))
            return;

        var before = _rows.ToList();
        // 消す項目と関係のない書きかけは残す（Ctrl+A などで複数を選んだときは、捨てる確認を通っていない）
        bool keepForm = HasUnsavedInput() && (_editing == null || !targets.Contains(_editing));
        // 自分で一覧を書き換える間は、選択の変化を「別の項目を選んだ」と取り違えない
        _loadingForm = true;
        foreach (var t in targets) _rows.Remove(t);
        bool saved = Persist();
        _loadingForm = true;
        Grid.UnselectAll();
        _loadingForm = false;
        if (!keepForm) ClearForm();
        RememberForUndo(before);
        DeleteButton.IsEnabled = false;
        Report(ListStatus, saved, targets.Count == 1
            ? $"「{targets[0].Phrase}」を削除しました。"
            : $"{targets.Count} 件を削除しました。");
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "定型文を CSV に書き出す",
            Filter = "CSV ファイル (*.csv)|*.csv",
            FileName = "voicedock-snippets.csv",
        };
        if (dialog.ShowDialog(this) != true) return;

        try
        {
            _snippets.ExportCsv(dialog.FileName);
            ToastWindow.Show("定型文を CSV に書き出しました。住所などの個人情報が含まれる場合は取り扱いに注意してください。", ToastKind.Warning);
        }
        catch (Exception ex)
        {
            _log.Error($"定型文の書き出しに失敗しました: {ex}");
            ToastWindow.Show($"書き出せませんでした。{UserMessage.Describe(ex)}", ToastKind.Error);
        }
    }

    private void Import_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "CSV から定型文を読み込む",
            Filter = "CSV ファイル (*.csv)|*.csv|すべてのファイル (*.*)|*.*",
        };
        if (dialog.ShowDialog(this) != true) return;

        try
        {
            // 先に中身を調べ、読み込めないファイルでは何も変えない
            var table = _snippets.ReadCsv(dialog.FileName);
            var skipped = table.Skipped > 0 ? $"話す言葉か本文が無い {table.Skipped} 行は飛ばします。" : "";
            if (_rows.Count > 0 &&
                !MessageDialog.Show(this, "CSV から読み込む",
                    $"いま登録されている {_rows.Count} 件をすべて消して、ファイルの {table.Entries.Count} 件に置き換えます。{skipped}\n" +
                    "置き換えた直後は「元に戻す」で戻せます（この画面を閉じるまで）。",
                    MessageDialogKind.Danger, "置き換える", "キャンセル"))
                return;

            var before = _rows.ToList();
            ForgetUndo();
            bool saved = ReplaceRows(table.Entries);
            RememberForUndo(before);
            _log.Info($"定型文を CSV からインポートしました: {dialog.FileName} ({table.Entries.Count} 件)");
            Report(ListStatus, saved, $"CSV から {table.Entries.Count} 件を読み込みました。{skipped.Replace("飛ばします", "飛ばしました")}");
        }
        catch (InvalidDataException ex)
        {
            _log.Warn($"定型文の CSV を読み込めませんでした: {ex.Message}");
            ListWindowParts.Report(ListStatus, $"読み込めませんでした。{ex.Message}", error: true);
        }
        catch (Exception ex)
        {
            _log.Error($"定型文の読み込みに失敗しました: {ex}");
            ListWindowParts.Report(ListStatus, $"読み込めませんでした。{UserMessage.Describe(ex)}", error: true);
        }
    }

    // ───────────── 保存・終了 ─────────────

    private bool Persist() => _snippets.Replace(_rows);

    private void Window_Closing(object sender, CancelEventArgs e)
    {
        // 更新で入れ替えた後の終了は取りやめられないので、答えを生かせない確認は出さない
        if (!HasUnsavedInput() || WindowBehavior.ForceClosing) return;
        if (!MessageDialog.Show(this, "登録していない入力があります",
                "入力欄の内容は、まだ登録されていません。登録せずに閉じますか？",
                MessageDialogKind.Danger, "登録せずに閉じる", "入力に戻る"))
            e.Cancel = true;
    }
}
