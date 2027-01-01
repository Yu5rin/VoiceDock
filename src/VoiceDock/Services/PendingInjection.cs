namespace VoiceDock.Services;

/// <summary>いまキー入力の行き先になっている場所が、文字の入る欄かどうか。</summary>
public enum FocusVerdict
{
    /// <summary>分からない（これまでどおり送る）。</summary>
    Unknown,
    Editable,
    NotEditable,
    Password,
}

/// <summary>いまキー入力の行き先になっている部品について、Windows（UI Automation）が答えた内容。</summary>
/// <param name="Obtained">答えが得られたか（時間切れや失敗なら false）</param>
/// <param name="ElementKey">同じ部品かどうかを見分ける値</param>
public readonly record struct FocusSnapshot(bool Obtained, string ControlType = "", string FrameworkId = "",
    bool IsPassword = false, bool IsEnabled = true, bool HasValue = false, bool ValueReadOnly = false,
    bool HasText = false, string ElementKey = "", int ElapsedMs = 0);

/// <summary>
/// 文字の入る欄かどうかの決め方。Edge・Chrome・メモ帳・エクスプローラーでの実測（2027-01-01）をもとにしている。
/// 迷うものは Unknown にして、これまでどおり送る（入るはずの欄に入らなくなるのを避けるため）。
/// </summary>
public static class FocusClassifier
{
    /// <summary>文字を入れる場所ではない部品。エクスプローラーの項目は「書き換えられる」と答えるため、種類だけで決める。</summary>
    private static readonly HashSet<string> NeverEditable = new(StringComparer.Ordinal)
    {
        "Button", "Hyperlink", "Image", "CheckBox", "RadioButton", "MenuItem", "TabItem",
        "List", "ListItem", "Tree", "TreeItem",
    };

    public static FocusVerdict Classify(FocusSnapshot s)
    {
        if (!s.Obtained) return FocusVerdict.Unknown;
        if (s.IsPassword) return FocusVerdict.Password;
        if (!s.IsEnabled || NeverEditable.Contains(s.ControlType)) return FocusVerdict.NotEditable;
        if (s.HasValue && !s.ValueReadOnly) return FocusVerdict.Editable;
        // エクスプローラーが一覧を読み込んでいる間の「読み取り専用の文字」など
        if (s.ControlType == "Text" && s.HasValue) return FocusVerdict.NotEditable;
        if (s.ControlType == "Edit") return s.HasValue ? FocusVerdict.NotEditable : FocusVerdict.Editable;
        if (IsChromium(s))
        {
            // ページの余白を押すと、ページ全体が「読み取り専用の文書」として返る
            if (s.ControlType == "Document" && s.HasValue) return FocusVerdict.NotEditable;
            // 書式つきの入力欄（contenteditable）は Group で返り、ただの枠と違って文字の情報を持つ
            if (s.ControlType == "Group" && s.HasText) return FocusVerdict.Editable;
        }
        return FocusVerdict.Unknown;
    }

    /// <summary>
    /// 入力待ちの文章を入れてよい場所か。すぐ送るときより厳しくする（入らない場所へ送ると、せっかく残した文章を失う）。
    /// </summary>
    public static bool CanRelease(FocusSnapshot s) => Classify(s) switch
    {
        FocusVerdict.Editable => true,
        // メモ帳や端末のように、書けるかどうかを答えないアプリ。「読み取り専用」と答えたものには入れない
        FocusVerdict.Unknown => s.Obtained && !IsChromium(s) && !s.HasValue &&
                                (s.HasText || s.ControlType is "Document" or "Custom"),
        _ => false,
    };

    private static bool IsChromium(FocusSnapshot s) => s.FrameworkId == "Chrome";
}

/// <summary>英語など、単語をスペースで区切る言語で、続きの入力の間にスペースが要るかの決まり。</summary>
public static class WordSpacing
{
    /// <summary>この文字の並びの後に続けるとき、スペースが要るか。</summary>
    public static bool NeededAfter(string text, bool isCommand)
    {
        if (text.Length == 0) return false;
        char last = text[^1];
        return isCommand
            // 「@」「-」「/」のように語をつなぐ記号の後には空けない。句読点の後には空ける
            ? ".,!?;:".Contains(last)
            : !char.IsWhiteSpace(last);
    }

    /// <summary>この文字の並びの前に、スペースを入れてよいか。句読点や閉じ括弧は前の語に続ける。</summary>
    public static bool AllowedBefore(string text) =>
        text.Length > 0 && !char.IsWhiteSpace(text[0]) && !".,!?;:)]}'\"".Contains(text[0]);
}

/// <summary>入力待ちの 1 件。</summary>
/// <param name="HistoryId">認識履歴の番号（記号や改行は履歴に残さないので 0）</param>
public sealed record PendingItem(string Text, bool IsCommand, long HistoryId);

/// <summary>入力待ちの文章を入れてよいかを決めるための、その時の様子。</summary>
/// <param name="IsHome">この音声入力で、最後に文字を入れられたウィンドウか</param>
public readonly record struct ReleaseProbe(IntPtr Window, string TargetKey, bool CanRelease, bool IsHome);

public enum PendingDecision { Wait, Release, Expired }

/// <summary>
/// 入力欄から外れていて入れられなかった文章の控え。入力欄がクリックされたら入れる。
/// メモリにだけ持つ。UI スレッドだけで使う。
/// </summary>
public sealed class PendingQueue
{
    public const int MaxItems = 20;

    /// <summary>最後に話してから、この時間クリックが無ければあきらめる（忘れたころに入らないように）。</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);

    private readonly List<PendingItem> _items = new();
    private DateTime _lastAdded;
    private IntPtr _clickedWindow;
    private (IntPtr Window, string Key)? _candidate;

    public int Count => _items.Count;

    /// <summary>入力待ちの文章の数（改行や記号は数えない）。</summary>
    public int TextCount => _items.Count(i => !i.IsCommand);

    /// <summary>末尾に加える。多すぎて外した古い文章があれば返す。</summary>
    public IReadOnlyList<PendingItem> Add(PendingItem item, DateTime now)
    {
        if (_items.Count == 0) ResetTarget();
        _items.Add(item);
        _lastAdded = now;
        if (_items.Count <= MaxItems) return Array.Empty<PendingItem>();
        var dropped = _items[0];
        _items.RemoveAt(0);
        return new[] { dropped };
    }

    /// <summary>いちばん新しい 1 件を外す。</summary>
    public PendingItem? PopNewest()
    {
        if (_items.Count == 0) return null;
        var item = _items[^1];
        _items.RemoveAt(_items.Count - 1);
        // 文章が無くなったら、残った改行や記号だけを入れても意味がない
        if (TextCount == 0) _items.Clear();
        return item;
    }

    /// <summary>履歴の番号で 1 件を外す（利用者がコピーなどで自分で使ったとき）。</summary>
    public PendingItem? Remove(long historyId)
    {
        var item = _items.Find(i => i.HistoryId == historyId && historyId != 0);
        if (item == null) return null;
        _items.Remove(item);
        if (TextCount == 0) _items.Clear();
        return item;
    }

    public IReadOnlyList<PendingItem> TakeAll()
    {
        var all = _items.ToArray();
        _items.Clear();
        ResetTarget();
        return all;
    }

    /// <summary>
    /// 利用者がクリックした。タスクバーで切り替えただけの窓には入れないよう、押した位置にあった窓を覚える。
    /// </summary>
    public void NoteClick(IntPtr window)
    {
        _clickedWindow = window;
        _candidate = null;
    }

    /// <summary>
    /// 入れてよいかを決める。利用者がクリックしたウィンドウか、元の入力先に戻ったときだけ入れる。
    /// クリックの直後は前の欄の答えが返ることがあるため、同じ場所で 2 回続けて条件がそろうのを待つ。
    /// </summary>
    public PendingDecision Evaluate(ReleaseProbe probe, DateTime now)
    {
        if (IsExpired(now)) return PendingDecision.Expired;

        bool chosen = probe.IsHome || (probe.Window != IntPtr.Zero && probe.Window == _clickedWindow);
        if (!probe.CanRelease || !chosen)
        {
            _candidate = null;
            return PendingDecision.Wait;
        }
        var target = (probe.Window, probe.TargetKey);
        if (_candidate == target) return PendingDecision.Release;
        _candidate = target;
        return PendingDecision.Wait;
    }

    public bool IsExpired(DateTime now) => now - _lastAdded >= Limit;

    /// <summary>1 回で送れるよう、1 つの文字列にまとめる。</summary>
    public static string Combine(IReadOnlyList<PendingItem> items, bool wordSpacing)
    {
        var result = new System.Text.StringBuilder();
        PendingItem? previous = null;
        foreach (var item in items)
        {
            if (wordSpacing && previous != null && !item.IsCommand &&
                WordSpacing.NeededAfter(previous.Text, previous.IsCommand) && WordSpacing.AllowedBefore(item.Text))
                result.Append(' ');
            result.Append(item.Text);
            previous = item;
        }
        return result.ToString();
    }

    private void ResetTarget()
    {
        _clickedWindow = IntPtr.Zero;
        _candidate = null;
    }
}
