using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using VoiceDock.Models;
using VoiceDock.Services;
using InputMethod = VoiceDock.Models.InputMethod;   // System.Windows.Input の同名の型と区別する

namespace VoiceDock.UI;

/// <summary>
/// アプリ（プロセス名）ごとに、入力方式と「改行」の送り方を上書きする画面。変更は即時保存する。
/// </summary>
public partial class AppRulesWindow : Window
{
    /// <summary>入力方式の選択肢（先頭は「既定に従う」）。</summary>
    private static readonly InputMethod?[] MethodChoices = { null, InputMethod.SendInput, InputMethod.Clipboard };

    private static readonly string[] MethodLabels = { "共通の設定に従う", "キー入力として送る", "貼り付けで入れる" };

    /// <summary>改行の送り方の選択肢（先頭は「既定に従う」）。</summary>
    private static readonly NewlineMode?[] NewlineChoices =
        { null, NewlineMode.ShiftEnter, NewlineMode.Enter, NewlineMode.AltEnter };

    private static readonly string[] NewlineLabels = { "共通の設定に従う", "Shift+Enter", "Enter", "Alt+Enter" };

    /// <summary>1 行ぶんの表示用モデル。選択の変更を即座に保存へ反映する。</summary>
    public sealed class Row : INotifyPropertyChanged
    {
        private int _methodIndex;
        private int _newlineIndex;

        public required string AppName { get; init; }

        /// <summary>画面に出す名前。分かるときはアプリの表示名を併記する。</summary>
        public required string Label { get; init; }

        public string MethodAutomationName => $"{Label} の文字の入れ方";

        public string NewlineAutomationName => $"{Label} の改行のキー";

        /// <summary>どちらも「共通の設定に従う」で、保存されない状態か。</summary>
        public bool IsUnset => _methodIndex <= 0 && _newlineIndex <= 0;

        /// <summary>0 = 既定に従う / 1 = 直接キー入力 / 2 = クリップボード貼り付け</summary>
        public int MethodIndex
        {
            get => _methodIndex;
            set => Set(ref _methodIndex, value, nameof(MethodIndex));
        }

        /// <summary>0 = 既定に従う / 1 = Shift+Enter / 2 = Enter / 3 = Alt+Enter</summary>
        public int NewlineIndex
        {
            get => _newlineIndex;
            set => Set(ref _newlineIndex, value, nameof(NewlineIndex));
        }

        /// <summary>選択が変更されたときに呼ばれる（保存用）。引数は行と、変わった項目の名前。</summary>
        public Action<Row, string>? Changed { get; init; }

        public event PropertyChangedEventHandler? PropertyChanged;

        private void Set(ref int field, int value, string name)
        {
            if (field == value) return;
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsUnset)));
            Changed?.Invoke(this, name);
        }
    }

    /// <summary>追加欄の候補 1 件。</summary>
    private sealed record Candidate(string ProcessName, string DisplayName)
    {
        public string Label => LabelFor(ProcessName, DisplayName);

        public override string ToString() => Label;
    }

    private readonly SettingsService _settings;
    private readonly IReadOnlyList<string> _knownApps;
    private readonly ObservableCollection<Row> _rows = new();

    /// <summary>直前に削除した行と元の位置（「元に戻す」用）。</summary>
    private readonly List<(int Index, Row Row)> _deleted = new();

    /// <summary>起動中のアプリ（プロセス名 → 表示名）。候補を開くたびに調べ直す。</summary>
    private Dictionary<string, string> _running = new(StringComparer.OrdinalIgnoreCase);

    private bool _loading = true;

    public AppRulesWindow(SettingsService settings, IReadOnlyList<string> knownApps)
    {
        InitializeComponent();
        WindowBehavior.Attach(this, "AppRules", closeOnEscape: false);   // Esc は「閉じる」ボタン（IsCancel）が受ける
        _settings = settings;
        _knownApps = knownApps;
        _running = RunningApps();

        var s = settings.Current;
        var apps = s.AppInputMethods.Keys.Concat(s.AppNewlineModes.Keys)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(a => a, StringComparer.OrdinalIgnoreCase);
        foreach (var app in apps)
        {
            var row = CreateRow(app);
            row.MethodIndex = s.AppInputMethods.TryGetValue(app, out var m) ? Array.IndexOf(MethodChoices, m) : 0;
            row.NewlineIndex = s.AppNewlineModes.TryGetValue(app, out var n) ? Array.IndexOf(NewlineChoices, n) : 0;
            _rows.Add(row);
        }
        Grid.ItemsSource = _rows;
        _rows.CollectionChanged += (_, _) => UpdateEmptyState();

        FillCandidates();

        _loading = false;
        UpdateEmptyState();
    }

    private static string LabelFor(string processName, string displayName) =>
        displayName.Length == 0 || string.Equals(displayName, processName, StringComparison.OrdinalIgnoreCase)
            ? processName
            : $"{displayName}（{processName}）";

    /// <summary>ウィンドウを出しているアプリを調べる。表示名が読めないアプリは、プロセス名だけにする。</summary>
    private static Dictionary<string, string> RunningApps()
    {
        var apps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var process in Process.GetProcesses())
            {
                using (process)
                {
                    try
                    {
                        if (process.MainWindowHandle == IntPtr.Zero || process.Id == Environment.ProcessId) continue;
                        var name = process.ProcessName;
                        var display = "";
                        try { display = process.MainModule?.FileVersionInfo.FileDescription?.Trim() ?? ""; }
                        catch { /* 管理者として動いているアプリなどは読めない */ }
                        apps[name] = display;
                    }
                    catch
                    {
                        // 調べている間に終了したアプリは飛ばす
                    }
                }
            }
        }
        catch
        {
            // 一覧が取れなくても、手入力はできる
        }
        return apps;
    }

    private string DisplayNameOf(string app) => _running.TryGetValue(app, out var d) ? d : "";

    /// <summary>起動中のアプリと、入力先になったことのあるアプリを候補に並べる（一覧に無いものだけ）。</summary>
    private void FillCandidates()
    {
        var text = AppCombo.Text;
        AppCombo.Items.Clear();
        var candidates = _running.Keys.Concat(_knownApps)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(a => !_rows.Any(r => string.Equals(r.AppName, a, StringComparison.OrdinalIgnoreCase)))
            .Select(a => new Candidate(a, DisplayNameOf(a)))
            .OrderBy(c => c.Label, StringComparer.CurrentCultureIgnoreCase);
        foreach (var candidate in candidates)
            AppCombo.Items.Add(candidate);
        AppCombo.Text = text;
    }

    private void AppCombo_DropDownOpened(object sender, EventArgs e)
    {
        _running = RunningApps();
        FillCandidates();
    }

    private void UpdateEmptyState() =>
        EmptyText.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    private Row CreateRow(string appName) =>
        new() { AppName = appName, Label = LabelFor(appName, DisplayNameOf(appName)), Changed = OnRowChanged };

    private void SetStatus(string text, bool warn = false, bool canUndo = false)
    {
        StatusText.Text = text;
        StatusText.Foreground = (Brush)FindResource(warn ? "WarnBrush" : "SubFgBrush");
        UndoButton.Visibility = canUndo ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        var typed = (AppCombo.Text ?? "").Trim();
        if (typed.Length == 0) return;

        // 候補の表示（「表示名（プロセス名）」）や表示名だけで指定されたら、プロセス名に直す
        var candidates = AppCombo.Items.OfType<Candidate>().ToList();
        var match = candidates.FirstOrDefault(c => string.Equals(c.Label, typed, StringComparison.OrdinalIgnoreCase))
                    ?? candidates.FirstOrDefault(c => string.Equals(c.ProcessName, typed, StringComparison.OrdinalIgnoreCase))
                    ?? candidates.FirstOrDefault(c => string.Equals(c.DisplayName, typed, StringComparison.OrdinalIgnoreCase));

        var name = match?.ProcessName ?? typed;
        // 「.exe」付きで入力された場合に備えて取り除く
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            name = name[..^4];

        if (_rows.Any(r => string.Equals(r.AppName, name, StringComparison.OrdinalIgnoreCase)))
        {
            SetStatus($"「{name}」は既に一覧にあります。");
            return;
        }

        // 何を変えたいかはアプリによって違うため、どちらも「既定に従う」で追加し、選んでもらう
        var row = CreateRow(name);
        _rows.Add(row);
        AppCombo.Text = "";
        FillCandidates();

        bool found = _running.ContainsKey(name) || _knownApps.Contains(name, StringComparer.OrdinalIgnoreCase);
        if (found)
            SetStatus($"「{row.Label}」を追加しました。文字の入れ方か改行のキーを選ぶと保存します。");
        else
            SetStatus($"「{name}」を追加しましたが、この名前のアプリは見つかっていません。名前が違うと効きません。" +
                      "そのアプリを起動して ▼ から選ぶと確実です。", warn: true);

        Grid.SelectedItem = row;
        Grid.ScrollIntoView(row);
    }

    private void AppCombo_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        Add_Click(sender, e);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Grid_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        DeleteButton.IsEnabled = Grid.SelectedItems.Count > 0;

    private void Grid_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // 表の標準の削除に任せると、画面からは消えても保存されず、開き直すと戻ってしまう。
        // 選択肢にいるときの Delete は、行を消すつもりとは限らないので無視する
        if (e.Key != Key.Delete || e.OriginalSource is TextBox) return;
        e.Handled = true;
        if (e.OriginalSource is ComboBox or ComboBoxItem) return;
        Delete_Click(sender, e);
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        var targets = Grid.SelectedItems.OfType<Row>().ToList();
        if (targets.Count == 0) return;
        _deleted.Clear();
        _deleted.AddRange(targets.Select(r => (_rows.IndexOf(r), r)).OrderBy(x => x.Item1));
        foreach (var row in targets) _rows.Remove(row);
        Persist();
        // 消したアプリは、また候補から選べるようにする
        FillCandidates();
        SetStatus(targets.Count == 1
            ? $"「{targets[0].Label}」の設定を削除しました（共通の設定で動きます）。"
            : $"{targets.Count} 件の設定を削除しました（共通の設定で動きます）。", canUndo: true);
    }

    private void Undo_Click(object sender, RoutedEventArgs e)
    {
        foreach (var (index, row) in _deleted)
        {
            if (_rows.Any(r => string.Equals(r.AppName, row.AppName, StringComparison.OrdinalIgnoreCase))) continue;
            _rows.Insert(Math.Min(index, _rows.Count), row);
        }
        _deleted.Clear();
        Persist();
        FillCandidates();
        SetStatus("削除を元に戻しました。");
    }

    private void OnRowChanged(Row row, string property)
    {
        if (_loading) return;
        Persist();
        if (row.IsUnset)
        {
            SetStatus($"「{row.Label}」はどちらも「共通の設定に従う」のため、保存する設定はありません（開き直すと一覧から消えます）。");
            return;
        }
        var (item, value) = property == nameof(Row.MethodIndex)
            ? ("文字の入れ方", MethodLabels.ElementAtOrDefault(row.MethodIndex))
            : ("改行のキー", NewlineLabels.ElementAtOrDefault(row.NewlineIndex));
        SetStatus($"「{row.Label}」の{item}を「{value}」にして保存しました。");
    }

    private void Persist()
    {
        if (_loading) return;
        var methods = new Dictionary<string, InputMethod>(StringComparer.OrdinalIgnoreCase);
        var newlines = new Dictionary<string, NewlineMode>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in _rows)
        {
            if (MethodChoices.ElementAtOrDefault(r.MethodIndex) is { } m) methods[r.AppName] = m;
            if (NewlineChoices.ElementAtOrDefault(r.NewlineIndex) is { } n) newlines[r.AppName] = n;
        }
        _settings.Update(s =>
        {
            s.AppInputMethods = methods;
            s.AppNewlineModes = newlines;
        });
    }
}
