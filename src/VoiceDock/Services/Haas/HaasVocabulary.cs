using System.Text;

namespace VoiceDock.Services.Haas;

/// <summary>前もって伝える言葉。Written は出したい表記、Reading はその読み（無ければ空）。</summary>
public readonly record struct HaasWord(string Written, string Reading);

/// <summary>
/// 前もって伝える言葉の一覧と、認識した文章からそれを見つける処理。
/// Haas-ASR（Third Intelligence、Apache License 2.0）の ondevice/onnx/boosting.py を C# に書き直したもの。
///
/// 見つけるときは、全角と半角、英字の大小、言葉の間の空白を区別しない。英字とカタカナは語の途中には当てない
/// （「ラフ」を「グラフ」の中に見つけない）。カタカナの読みはカタカナだけ、ひらがなの読みは両方に当たる。
/// </summary>
public sealed class HaasVocabulary
{
    /// <param name="Gaps">空白が入っていてもよい位置</param>
    /// <param name="IsWritten">読みではなく、出したい表記そのものか</param>
    private sealed record Form(string Chars, HashSet<int> Gaps, string Written, bool IsWritten);

    public readonly record struct Found(int Start, int End, string Written, bool IsWritten);

    private readonly Dictionary<char, List<Form>> _forms = new();
    private readonly Dictionary<string, List<string>> _words = new(StringComparer.Ordinal);

    /// <summary>モデルが書きうる綴り（これを出やすくする）。</summary>
    public IReadOnlyList<string> Spellings { get; }

    /// <summary>出やすくする強さ。言葉が多いほど誤って当たりやすいため、弱める。</summary>
    public double Alpha { get; }

    public HaasVocabulary(IEnumerable<HaasWord> words)
    {
        foreach (var word in words)
        {
            var written = word.Written.Trim().Normalize(NormalizationForm.FormC);
            var reading = word.Reading.Trim().Normalize(NormalizationForm.FormC);
            // 1 文字の言葉は、どこにでも当たってしまうため伝えない
            if (written.Length == 0 || (reading.Length == 0 ? written : reading).Length < 2) continue;
            if (!_words.TryGetValue(written, out var readings)) _words[written] = readings = new List<string>();
            if (reading.Length > 0 && reading != written && !readings.Contains(reading)) readings.Add(reading);
        }

        var spellings = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void AddSpelling(string s)
        {
            s = s.ToLowerInvariant();
            if (s.Length >= 2 && seen.Add(s)) spellings.Add(s);
        }
        var forms = new Dictionary<(string, string), Form>();
        void AddForm(string spelling, string written, bool isWritten)
        {
            var form = MakeForm(spelling, written, isWritten);
            if (form.Chars.Length > 0) forms[(form.Chars, written)] = form;
        }
        foreach (var (written, readings) in _words)
        {
            foreach (var reading in readings)
            {
                AddSpelling(reading);
                AddForm(reading, written, false);
                if (!reading.All(IsKana)) continue;
                AddSpelling(ToKatakana(reading));
                AddForm(ToKatakana(reading), written, false);
            }
            AddSpelling(written);
            AddForm(written, written, true);
        }
        Spellings = spellings;

        foreach (var form in forms.Values.OrderByDescending(f => f.Chars.Length))
        {
            if (!_forms.TryGetValue(form.Chars[0], out var list)) _forms[form.Chars[0]] = list = new List<Form>();
            list.Add(form);
        }
        Alpha = DefaultAlpha(_words.Count);
    }

    public int Count => _words.Count;
    public bool IsEmpty => _words.Count == 0;

    /// <summary>その表記の読みのうち、いちばん長いものの文字数（無ければ 0）。</summary>
    public int LongestReading(string written) =>
        _words.TryGetValue(written, out var readings) && readings.Count > 0 ? readings.Max(r => r.Length) : 0;

    public static double DefaultAlpha(int count)
    {
        if (count <= 20) return 2.0;
        double t = Math.Log(count / 20.0) / Math.Log(500.0 / 20.0);
        double raw = Math.Max(1.25, 2.0 - 0.75 * Math.Min(t, 1.0));
        return Math.Floor(raw * 100.0 + 0.5) / 100.0;
    }

    public List<Found> Find(string text)
    {
        var folded = text.Select(Fold).ToArray();
        var found = new List<Found>();
        for (int i = 0; i < text.Length;)
        {
            int end = -1;
            if (_forms.TryGetValue(folded[i], out var forms))
            {
                foreach (var form in forms)
                {
                    end = Match(text, folded, i, form);
                    if (end <= i) continue;
                    found.Add(new Found(i, end, form.Written, form.IsWritten));
                    break;
                }
            }
            i = end > i ? end : i + 1;
        }
        return found;
    }

    /// <summary>
    /// 英字の大小や全角・半角が違うだけの言葉を、登録した表記にそろえる。
    /// 読みから表記への置き換えはしない（辞書が行う。二重に置き換えないため）。
    /// </summary>
    public string FormatWritten(string text)
    {
        var result = new StringBuilder();
        int last = 0;
        foreach (var f in Find(text).Where(f => f.IsWritten))
        {
            result.Append(text, last, f.Start - last).Append(f.Written);
            last = f.End;
        }
        return result.Append(text, last, text.Length - last).ToString();
    }

    private static Form MakeForm(string spelling, string written, bool isWritten)
    {
        var chars = new StringBuilder();
        var gaps = new HashSet<int>();
        foreach (var c in spelling)
        {
            if (char.IsWhiteSpace(c))
            {
                if (chars.Length > 0) gaps.Add(chars.Length);
                continue;
            }
            var f = Fold(c);
            if (chars.Length > 0 && Script(chars[^1]) != Script(f)) gaps.Add(chars.Length);
            chars.Append(f);
        }
        return new Form(chars.ToString(), gaps, written, isWritten);
    }

    private static int Match(string text, char[] folded, int i, Form form)
    {
        if (IsLatin(form.Chars[0]) && i > 0 && IsLatin(folded[i - 1])) return -1;
        if (IsKatakanaLetter(form.Chars[0]) && i > 0 && IsKatakanaBase(folded, i - 1)) return -1;
        int j = i;
        for (int k = 0; k < form.Chars.Length; k++)
        {
            if (form.Gaps.Contains(k))
                while (j < text.Length && char.IsWhiteSpace(text[j])) j++;
            if (j >= text.Length || folded[j] != form.Chars[k]) return -1;
            j++;
        }
        if (IsLatin(form.Chars[^1]) && j < text.Length && IsLatin(folded[j])) return -1;
        if (IsKatakanaBase(folded, j - 1) && j < text.Length && (IsKatakanaLetter(folded[j]) || folded[j] == 'ー')) return -1;
        return j;
    }

    private static char Fold(char c)
    {
        if (c is >= '\uFF01' and <= '\uFF5E') c = (char)(c - 0xFEE0);
        return c == '\u3000' ? ' ' : char.ToLowerInvariant(c);
    }

    private static int Script(char c)
    {
        if (IsLatin(c)) return -1;
        if (char.IsDigit(c)) return -2;
        if (IsKana(c)) return -3;
        if (IsKanji(c)) return -4;
        return c;
    }

    private static bool IsLatin(char c) => char.ToLowerInvariant(c) is >= 'a' and <= 'z';
    private static bool IsKana(char c) => c is >= '\u3040' and <= '\u30FF';
    internal static bool IsKanji(char c) => c is >= '\u3400' and <= '\u9FFF' or '々';
    private static bool IsKatakanaLetter(char c) => c is >= '\u30A1' and <= '\u30FA';

    private static bool IsKatakanaBase(char[] chars, int index)
    {
        while (index >= 0 && chars[index] == 'ー') index--;
        return index >= 0 && IsKatakanaLetter(chars[index]);
    }

    private static string ToKatakana(string text) =>
        string.Concat(text.Select(c => c is >= '\u3041' and <= '\u3096' ? (char)(c + 0x60) : c));
}
