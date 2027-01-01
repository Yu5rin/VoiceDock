using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using VoiceDock.Services;

namespace VoiceDock.UI;

/// <summary>
/// 認識履歴の画面。直近の発話を一覧し、もう一度入力・コピー・辞書への登録ができる。
/// 「よく取り消す文章」のタブでは、取り消した文章を回数順に並べ、辞書への登録につなげる。
/// 履歴と集計は RecordingController がメモリにだけ持っており、この画面は表示するだけ。
/// </summary>
public partial class HistoryWindow : Window
{
    /// <summary>今日の分は時刻だけ、日をまたいだ分は日付も表示する（起動したまま何日も使うため）。</summary>
    private static string FormatTime(DateTime time) =>
        time.Date == DateTime.Today ? time.ToString("HH:mm:ss") : time.ToString("M/d HH:mm");

    /// <summary>「よく取り消す文章」の一覧の 1 行。</summary>
    public sealed record UndoneRow(string Text, int Count, DateTime LastTime)
    {
        public string TimeLabel => FormatTime(LastTime);
    }

    /// <summary>一覧の 1 行（入力先が空のときに分かる表示を添える）。</summary>
    public sealed record Row(DateTime Time, string Text, string App, long Id, bool Pending)
    {
        public string AppLabel => App.Length > 0 ? App : Pending ? "（入力待ち）" : "（入らなかった）";

        public string TimeLabel => FormatTime(Time);
    }

    private readonly RecordingController _controller;
    private readonly Action<string> _registerToDictionary;
    private readonly ObservableCollection<Row> _rows = new();
    private readonly ObservableCollection<UndoneRow> _undoneRows = new();

    public HistoryWindow(RecordingController controller, Action<string> registerToDictionary)
    {
        InitializeComponent();
        WindowBehavior.Attach(this, "History");
        _controller = controller;
        _registerToDictionary = registerToDictionary;

        foreach (var r in controller.History) _rows.Add(ToRow(r));
        Grid.ItemsSource = _rows;
        _rows.CollectionChanged += (_, _) => UpdateState();

        _controller.HistoryAdded += OnHistoryAdded;
        _controller.HistoryCleared += OnHistoryCleared;
        _controller.HistoryChanged += OnHistoryChanged;

        UndoneGrid.ItemsSource = _undoneRows;
        _controller.UndoneChanged += OnUndoneChanged;
        ReloadUndone();

        UpdateState();
        if (_rows.Count > 0) Grid.SelectedIndex = 0;
    }

    private void OnUndoneChanged() => Dispatcher.BeginInvoke(ReloadUndone);

    /// <summary>集計を読み直す。選んでいた文章は、並びが変わっても選んだままにする。</summary>
    private void ReloadUndone()
    {
        var selectedText = (UndoneGrid.SelectedItem as UndoneRow)?.Text;
        _undoneRows.Clear();
        foreach (var u in _controller.UndoneTexts) _undoneRows.Add(new UndoneRow(u.Text, u.Count, u.LastTime));
        UndoneGrid.SelectedItem = _undoneRows.FirstOrDefault(u => u.Text == selectedText) ?? _undoneRows.FirstOrDefault();
        UpdateUndoneState();
    }

    private UndoneRow? SelectedUndone => UndoneGrid.SelectedItem as UndoneRow;

    private void UpdateUndoneState()
    {
        UndoneEmptyText.Visibility = _undoneRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        bool has = SelectedUndone != null;
        UndoneRegisterButton.IsEnabled = has;
        UndoneCopyButton.IsEnabled = has;
        ShowDetail(UndoneDetailBox, SelectedUndone?.Text);
        ClearButton.IsEnabled = _rows.Count > 0 || _undoneRows.Count > 0;
    }

    private void UndoneGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateUndoneState();

    private void UndoneGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source) return;
        if (ItemsControl.ContainerFromElement(UndoneGrid, source) is not DataGridRow) return;
        UndoneRegister_Click(sender, e);
    }

    private void UndoneRegister_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedUndone is { } u) _registerToDictionary(u.Text);
    }

    private void UndoneCopy_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedUndone is { } u) CopyText(u.Text);
    }

    private static Row ToRow(RecognitionRecord r) => new(r.Time, r.Text, r.App, r.Id, r.Pending);

    private void OnHistoryAdded(RecognitionRecord record) =>
        Dispatcher.BeginInvoke(() =>
        {
            // 利用者が古い行を選び直していなければ、選択も新しい行へ移す
            bool followNewest = Grid.SelectedIndex <= 0;
            _rows.Insert(0, ToRow(record));
            while (_rows.Count > RecordingController.MaxHistory) _rows.RemoveAt(_rows.Count - 1);
            if (followNewest)
            {
                Grid.SelectedIndex = 0;
                Grid.ScrollIntoView(_rows[0]);
            }
            UpdateState();
        });

    /// <summary>入力待ちだった行の入力先を、決まった内容に差し替える。選んでいる行は選んだままにする。</summary>
    private void OnHistoryChanged() =>
        Dispatcher.BeginInvoke(() =>
        {
            var latest = _controller.History.ToDictionary(r => r.Id);
            for (int i = 0; i < _rows.Count; i++)
            {
                if (!latest.TryGetValue(_rows[i].Id, out var record)) continue;
                var row = ToRow(record);
                if (row == _rows[i]) continue;
                bool selected = Grid.SelectedIndex == i;
                _rows[i] = row;
                if (selected) Grid.SelectedIndex = i;
            }
            UpdateState();
        });

    private void OnHistoryCleared() => Dispatcher.BeginInvoke(() => _rows.Clear());

    private Row? Selected => Grid.SelectedItem as Row;

    private void UpdateState()
    {
        EmptyText.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        bool has = Selected != null;
        ReinjectButton.IsEnabled = has && _controller.LastTargetApp.Length > 0;
        ShowDetail(DetailBox, Selected?.Text);
        CopyButton.IsEnabled = has;
        RegisterButton.IsEnabled = has;
        ClearButton.IsEnabled = _rows.Count > 0 || _undoneRows.Count > 0;
        UpdateTarget();
    }

    private void UpdateTarget()
    {
        var app = _controller.LastTargetApp;
        TargetText.Text = app.Length > 0
            ? $"「もう一度入力」の入力先: {app}（最後に音声入力したアプリ）"
            : "「もう一度入力」は、音声入力で一度文字を入力すると押せるようになります。";
    }

    /// <summary>全文の欄を更新する。同じ内容なら触らない（選んでいる範囲が消えないように）。</summary>
    private static void ShowDetail(TextBox box, string? text)
    {
        if (box.Text != (text ?? "")) box.Text = text ?? "";
    }

    private void Window_Activated(object? sender, EventArgs e) => UpdateState();

    private void Grid_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateState();

    /// <summary>
    /// Enter と Ctrl+C は文章だけをコピーする（表の標準のコピーだと、時刻や入力先も一緒に入ってしまう）。
    /// Tab はセルを順にたどらず、表から抜ける。
    /// </summary>
    private void Grid_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (LeaveGridByTab(e, DetailBox)) return;
        if (!IsCopyKey(e)) return;
        e.Handled = true;
        Copy_Click(sender, e);
    }

    private void UndoneGrid_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (LeaveGridByTab(e, UndoneDetailBox)) return;
        if (!IsCopyKey(e)) return;
        e.Handled = true;
        UndoneCopy_Click(sender, e);
    }

    private static bool IsCopyKey(KeyEventArgs e) =>
        (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None) ||
        (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control);

    /// <summary>表の中の Tab は、次は全文の欄へ、Shift+Tab はタブの見出しへ移す。</summary>
    private bool LeaveGridByTab(KeyEventArgs e, TextBox next)
    {
        if (e.Key != Key.Tab || (Keyboard.Modifiers & ~ModifierKeys.Shift) != ModifierKeys.None) return false;
        e.Handled = true;
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) (Tabs.SelectedItem as TabItem)?.Focus();
        else next.Focus();
        return true;
    }

    private void Grid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // ダブルクリックは「開く」つもりで押されやすいので、他のアプリへは入力せずコピーにする。
        // 見出しやスクロールバーのダブルクリックには反応しない
        if (e.OriginalSource is not DependencyObject source) return;
        if (ItemsControl.ContainerFromElement(Grid, source) is not DataGridRow) return;
        Copy_Click(sender, e);
    }

    private async void Reinject_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } row) return;
        if (!await _controller.ReinjectAsync(row.Text, row.Id))
        {
            ToastWindow.Show("入力できませんでした（入力先のウィンドウか入力欄が見つかりません）。［コピー］して貼り付けてください。", ToastKind.Warning);
        }
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } row || !CopyText(row.Text)) return;
        // コピーして自分で貼るつもりなので、後から自動で入らないようにする
        _controller.TakeOverPending(row.Id);
    }

    private static bool CopyText(string text)
    {
        if (ClipboardText.TrySet(text) is { } reason)
        {
            ToastWindow.Show($"コピーできませんでした。{reason}", ToastKind.Error);
            return false;
        }
        ToastWindow.Show("コピーしました。");
        return true;
    }

    private void Register_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is { } row) _registerToDictionary(row.Text);
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        if (_rows.Count == 0 && _undoneRows.Count == 0) return;
        if (MessageDialog.Show(this, "履歴をすべて消す",
                "認識履歴と、よく取り消す文章の集計をすべて消します。この操作は取り消せません。",
                MessageDialogKind.Danger, "すべて消す", "キャンセル"))
            _controller.ClearHistory();
    }

    private void Window_Closed(object sender, EventArgs e)
    {
        _controller.HistoryAdded -= OnHistoryAdded;
        _controller.HistoryCleared -= OnHistoryCleared;
        _controller.HistoryChanged -= OnHistoryChanged;
        _controller.UndoneChanged -= OnUndoneChanged;
    }
}
