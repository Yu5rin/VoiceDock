using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using VoiceDock.Services;

namespace VoiceDock.UI;

/// <summary>
/// ログ表示画面。エラー・動作ログ・認識結果テキストの履歴を一覧表示し、リアルタイムに追記する。
/// 種別と文字での絞り込み、選択行のコピーに対応する。
/// </summary>
public partial class LogWindow : Window
{
    /// <summary>画面に保持する最大件数。開きっぱなしでも際限なく増えないようにする。</summary>
    private const int MaxEntries = 2000;

    private readonly LogService _log;
    private readonly List<LogEntry> _entries = new();
    private string _filter = "すべて";
    private string _search = "";

    /// <summary>末尾を見ているか。上へスクロールして読んでいる間は false。</summary>
    private bool _follow = true;

    private ScrollViewer? _scroll;

    public LogWindow(LogService log)
    {
        InitializeComponent();
        WindowBehavior.Attach(this, "Log");
        _log = log;

        DescriptionText.Text = "起動してからの記録です。以前の分は保存先のファイルにあります（30 日分）。" +
            (log.PersistRecognitionText ? "話した内容もファイルに残しています。" : "話した内容はファイルに残しません。");

        foreach (var label in new[] { "すべて", "認識のみ", "エラー・警告のみ", "動作のみ" })
            FilterCombo.Items.Add(label);

        _entries.AddRange(log.Snapshot());
        FilterCombo.SelectedIndex = 0;   // 選ぶと一覧が作られる

        _log.EntryAdded += OnEntryAdded;
    }

    private void OnEntryAdded(LogEntry entry)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _entries.Add(entry);

            // 上限を超えたら古い方をまとめて捨てる。1 件ずつ削ると
            // そのたびに一覧を作り直すことになり、動作が重くなる。
            if (_entries.Count > MaxEntries)
            {
                _entries.RemoveRange(0, _entries.Count - MaxEntries * 9 / 10);
                Rebuild();
                return;
            }

            // 末尾への追従は LogList_ScrollChanged が行う
            if (Matches(entry)) LogList.Items.Add(MakeItem(entry));
            UpdateEmptyState();
        });
    }

    private bool Matches(LogEntry e)
    {
        bool kind = _filter switch
        {
            "認識のみ" => e.Level == LogLevel.Recognition,
            "エラー・警告のみ" => e.Level is LogLevel.Error or LogLevel.Warn,
            "動作のみ" => e.Level == LogLevel.Info,
            _ => true,
        };
        return kind && (_search.Length == 0 || e.ToString().Contains(_search, StringComparison.CurrentCultureIgnoreCase));
    }

    /// <summary>一覧を作り直す。選んでいた行や読んでいた位置は、できるだけ残す。</summary>
    private void Rebuild()
    {
        var selected = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var item in LogList.SelectedItems.OfType<ListBoxItem>()) selected.Add(item.Tag);
        var anchor = LogList.SelectedItems.OfType<ListBoxItem>().FirstOrDefault()?.Tag as LogEntry
                     ?? (_follow ? null : FirstVisibleEntry());

        LogList.Items.Clear();
        foreach (var e in _entries.Where(Matches))
        {
            var item = MakeItem(e);
            LogList.Items.Add(item);
            if (selected.Contains(e)) item.IsSelected = true;
        }
        UpdateEmptyState();

        // その行が絞り込みで消えた場合は、時刻の近い行を出す
        var target = anchor == null ? null
            : LogList.Items.OfType<ListBoxItem>().FirstOrDefault(i => ReferenceEquals(i.Tag, anchor))
              ?? LogList.Items.OfType<ListBoxItem>().FirstOrDefault(i => ((LogEntry)i.Tag).Time >= anchor.Time);
        _follow = target == null;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (target != null) LogList.ScrollIntoView(target);
            else _scroll?.ScrollToEnd();
        });
    }

    private LogEntry? FirstVisibleEntry() =>
        LogList.Items.OfType<ListBoxItem>()
            .FirstOrDefault(i => i.IsVisible &&
                                 i.TransformToAncestor(LogList).Transform(new Point(0, i.ActualHeight)).Y > 0)
            ?.Tag as LogEntry;

    /// <summary>1 件ぶんの表示。エラーと警告は色で見分けられるようにし、例外の詳しい内容は畳んでおく。</summary>
    private ListBoxItem MakeItem(LogEntry entry)
    {
        var text = entry.ToString();
        int newline = text.IndexOf('\n');
        // 認識した文章は、複数行でもそのまま出す
        bool fold = newline >= 0 && entry.Level != LogLevel.Recognition;
        var summary = fold ? text[..newline].TrimEnd() : text;

        object content = new TextBlock { Text = summary, TextWrapping = TextWrapping.Wrap };
        if (fold)
        {
            var panel = new StackPanel();
            panel.Children.Add((UIElement)content);
            panel.Children.Add(new Expander
            {
                Header = "詳しい内容",
                Content = new TextBlock { Text = text[(newline + 1)..], TextWrapping = TextWrapping.Wrap },
            });
            content = panel;
        }

        var item = new ListBoxItem { Content = content, Tag = entry };
        System.Windows.Automation.AutomationProperties.SetName(item, summary);
        if (entry.Level == LogLevel.Error) item.Foreground = (System.Windows.Media.Brush)FindResource("DangerBrush");
        else if (entry.Level == LogLevel.Warn) item.Foreground = (System.Windows.Media.Brush)FindResource("WarnBrush");
        return item;
    }

    private void UpdateEmptyState()
    {
        bool empty = LogList.Items.Count == 0;
        EmptyText.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        EmptyText.Text = _entries.Count == 0
            ? "まだログがありません。音声入力を使うとここに記録されます。"
            : _search.Length > 0 ? "当てはまる行はありません。" : "この種類のログはありません。";
        HelpText.Visibility = _entries.Any(e => e.Level == LogLevel.Error) ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool Following => _follow && LogList.SelectedItems.Count == 0;

    private void LogList_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.OriginalSource is not ScrollViewer scroll) return;
        _scroll = scroll;
        bool atEnd = scroll.VerticalOffset >= scroll.ScrollableHeight - 2;
        if (atEnd) _follow = true;
        else if (e.VerticalChange < 0) _follow = false;
        else if (e.VerticalChange > 0 && e.ExtentHeightChange == 0) _follow = false;
        else if (Following) scroll.ScrollToEnd();   // 行が増えた・高さが変わった
        UpdateLatestButton();
    }

    private void LogList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateLatestButton();

    private void UpdateLatestButton()
    {
        bool away = _scroll != null && _scroll.VerticalOffset < _scroll.ScrollableHeight - 2;
        LatestButton.Visibility = away && !Following ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Latest_Click(object sender, RoutedEventArgs e)
    {
        LogList.UnselectAll();
        _follow = true;
        _scroll?.ScrollToEnd();
    }

    private void DeleteLogs_Click(object sender, RoutedEventArgs e)
    {
        if (!MessageDialog.Show(this, "ログをすべて消す",
                "保存されているログファイルをすべて消します。この操作は取り消せません。",
                MessageDialogKind.Danger, "すべて消す", "キャンセル"))
            return;

        int deleted = _log.DeleteAllLogFiles(out int failed);
        _log.ClearMemory();
        _entries.Clear();
        LogList.UnselectAll();
        _follow = true;
        Rebuild();
        if (failed > 0)
            ToastWindow.Show($"消せなかったログファイルがあります（{failed} 件）。［ログの保存先を開く］で確かめてください。", ToastKind.Warning);
        else
            ToastWindow.Show(deleted > 0 ? $"ログを削除しました（{deleted} ファイル）。" : "消すログファイルはありませんでした。");
    }

    private void FilterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (FilterCombo.SelectedItem is not string f) return;
        _filter = f;
        Rebuild();
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _search = SearchBox.Text.Trim();
        SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Rebuild();
    }

    /// <summary>絞り込みの欄の Esc は、まず入力した文字を消す（もう一度押すと画面を閉じる）。</summary>
    private void SearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || SearchBox.Text.Length == 0) return;
        e.Handled = true;
        SearchBox.Clear();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.F || Keyboard.Modifiers != ModifierKeys.Control) return;
        e.Handled = true;
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    private void LogList_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.C || Keyboard.Modifiers != ModifierKeys.Control) return;
        e.Handled = true;
        CopySelected_Click(sender, e);
    }

    private void CopySelected_Click(object sender, RoutedEventArgs e)
    {
        bool hasSelection = LogList.SelectedItems.Count > 0;
        // 選んだ順ではなく、表示されている順にコピーする
        var items = LogList.Items.OfType<ListBoxItem>()
            .Where(i => !hasSelection || i.IsSelected)
            .Select(i => (LogEntry)i.Tag)
            .ToList();

        // 問い合わせに貼り付けても話した内容が外へ出ないよう、まとめてのコピーからは除く
        bool exclude = !hasSelection && _filter != "認識のみ";
        int excluded = exclude ? items.RemoveAll(x => x.Level == LogLevel.Recognition) : 0;
        if (items.Count == 0)
        {
            if (excluded > 0) ToastWindow.Show("コピーする行がありません（話した内容は除きます）。");
            return;
        }

        try
        {
            Clipboard.SetDataObject(string.Join(Environment.NewLine, items), true);
            var message = hasSelection
                ? $"{items.Count} 行をコピーしました。"
                : $"表示中の {items.Count} 行をコピーしました。";
            if (excluded > 0) message += "話した内容は除きました。";
            else if (items.Any(x => x.Level == LogLevel.Recognition)) message += "話した内容が含まれています。";
            ToastWindow.Show(message);
        }
        catch (Exception ex)
        {
            _log.Error($"ログのコピーに失敗しました: {ex}");
            ToastWindow.Show($"コピーできませんでした。{UserMessage.Describe(ex)}", ToastKind.Error);
        }
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            AppPaths.EnsureDirectories();
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{AppPaths.LogsDir}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _log.Error($"ログフォルダを開けませんでした: {ex}");
            ToastWindow.Show($"フォルダを開けませんでした。{UserMessage.Describe(ex)}", ToastKind.Error);
        }
    }

    private void Window_Closed(object sender, EventArgs e)
    {
        _log.EntryAdded -= OnEntryAdded;
    }
}
