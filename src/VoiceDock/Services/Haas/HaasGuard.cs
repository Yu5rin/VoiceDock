using System.Text;

namespace VoiceDock.Services.Haas;

/// <summary>
/// 言葉を伝えずに読んだ文章と、伝えて読んだ文章から、採用する文章を決める。
/// 伝えた言葉が丸ごと入った変更だけを採り、声に無い言葉が書かれたり、周りの文が消えたりするのを防ぐ。
/// Haas-ASR（Third Intelligence、Apache License 2.0）の ondevice/onnx/boosting.py を C# に書き直したもの。
/// </summary>
public static class HaasGuard
{
    private const string Punctuation = "、。？！?!,.";
    private const int MaxWholeInsert = 2;
    private const int MaxExtraBoost = 3;
    private const int MaxExtraPlain = 4;

    public enum Tag { Equal, Replace, Delete, Insert }
    public readonly record struct Op(Tag Tag, int I1, int I2, int J1, int J2);

    public static string Choose(string plain, string boosted, HaasVocabulary vocabulary, bool speech) =>
        vocabulary.FormatWritten(plain == boosted || !speech ? plain : Guarded(plain, boosted, vocabulary));

    /// <summary>30 ミリ秒のどこかに、声と言える大きさの音があるか。</summary>
    public static bool HasSpeech(ReadOnlySpan<float> audio)
    {
        const int frame = 480;
        for (int start = 0; start < audio.Length; start += frame)
        {
            double sum = 0;
            foreach (var s in audio.Slice(start, Math.Min(frame, audio.Length - start))) sum += s * (double)s;
            if (Math.Sqrt(sum / frame) >= 0.012) return true;
        }
        return false;
    }

    public static string Guarded(string plain, string boosted, HaasVocabulary vocabulary)
    {
        var ops = Opcodes(plain, boosted);

        // 見つけた言葉ごとに、関わる変更の範囲をまとめる
        var ranges = new List<(int Low, int High, List<HaasVocabulary.Found> Words)>();
        foreach (var word in vocabulary.Find(boosted))
        {
            int low = -1, high = -1;
            for (int k = 0; k < ops.Count; k++)
            {
                var (tag, i1, i2, j1, j2) = ops[k];
                bool touches = tag switch
                {
                    Tag.Replace or Tag.Insert => word.Start < j2 && word.End > j1,
                    Tag.Delete => (word.Start < j1 && j1 < word.End) ||
                                  (i2 - i1 <= 1 && (j1 == word.Start || j1 == word.End)),
                    _ => false,
                };
                if (!touches) continue;
                if (low < 0) low = k;
                high = k;
            }
            if (low < 0) continue;
            ranges.Add((low, high, new List<HaasVocabulary.Found> { word }));
        }
        var merged = new List<(int Low, int High, List<HaasVocabulary.Found> Words)>();
        foreach (var range in ranges.OrderBy(r => r.Low))
        {
            if (merged.Count > 0 && range.Low <= merged[^1].High)
            {
                var last = merged[^1];
                last.Words.AddRange(range.Words);
                merged[^1] = (last.Low, Math.Max(last.High, range.High), last.Words);
            }
            else merged.Add(range);
        }

        var result = new StringBuilder();
        int next = 0;
        for (int k = 0; k < ops.Count; k++)
        {
            if (next < merged.Count && merged[next].Low == k)
            {
                var (_, high, words) = merged[next++];
                int i1 = ops[k].I1, i2 = ops[high].I2, j1 = ops[k].J1, j2 = ops[high].J2;
                var before = plain[i1..i2];
                var after = boosted[j1..j2];
                result.Append(Accept(before, after, j1, j2, words, vocabulary) ? after : before);
                k = high;
                continue;
            }
            var op = ops[k];
            result.Append(plain, op.I1, op.I2 - op.I1);
        }
        return result.ToString();
    }

    private static bool Accept(string before, string after, int j1, int j2,
        List<HaasVocabulary.Found> words, HaasVocabulary vocabulary)
    {
        // 句読点をまたいで、前後の文をのみ込んでいる
        if (HasInnerPunctuation(before) && !after.Any(c => Punctuation.Contains(c))) return false;
        // 声に無い言葉を、丸ごと書き足している
        if (before.Length == 0 && j2 - j1 > MaxWholeInsert && words.Any(w => w.Start >= j1 && w.End <= j2)) return false;
        if (after.Length - SpokenLength(before) > MaxExtraBoost) return false;
        int expected = Math.Max(Math.Max(after.Length, SpokenLength(after)),
            words.Sum(w => Math.Max(w.End - w.Start, vocabulary.LongestReading(w.Written))));
        return before.Length - expected <= MaxExtraPlain;
    }

    private static bool HasInnerPunctuation(string s)
    {
        for (int i = 1; i < s.Length - 1; i++)
        {
            if (!Punctuation.Contains(s[i])) continue;
            if (s[i] is '.' or ',' && char.IsAsciiDigit(s[i - 1]) && char.IsAsciiDigit(s[i + 1])) continue; // 1.5 や 1,000
            return true;
        }
        return false;
    }

    /// <summary>かなで話したときの、おおよその長さ。</summary>
    private static int SpokenLength(string s) => s.Sum(c =>
        char.IsAsciiLetter(c) || c is >= 'Ａ' and <= 'Ｚ' or >= 'ａ' and <= 'ｚ' ? 3 : HaasVocabulary.IsKanji(c) ? 2 : 1);

    /// <summary>2 つの文章の違いを並べる（Python の difflib.SequenceMatcher と同じ決め方）。</summary>
    public static List<Op> Opcodes(string a, string b)
    {
        var positions = new Dictionary<char, List<int>>();
        for (int j = 0; j < b.Length; j++)
        {
            if (!positions.TryGetValue(b[j], out var list)) positions[b[j]] = list = new List<int>();
            list.Add(j);
        }

        (int I, int J, int Size) Longest(int aLow, int aHigh, int bLow, int bHigh)
        {
            int bestI = aLow, bestJ = bLow, bestSize = 0;
            var lengths = new Dictionary<int, int>();
            for (int i = aLow; i < aHigh; i++)
            {
                var current = new Dictionary<int, int>();
                if (positions.TryGetValue(a[i], out var list))
                {
                    foreach (int j in list)
                    {
                        if (j < bLow) continue;
                        if (j >= bHigh) break;
                        int size = current[j] = lengths.GetValueOrDefault(j - 1) + 1;
                        if (size > bestSize) (bestI, bestJ, bestSize) = (i - size + 1, j - size + 1, size);
                    }
                }
                lengths = current;
            }
            return (bestI, bestJ, bestSize);
        }

        var blocks = new List<(int I, int J, int Size)>();
        var pending = new Stack<(int, int, int, int)>();
        pending.Push((0, a.Length, 0, b.Length));
        while (pending.TryPop(out var range))
        {
            var (aLow, aHigh, bLow, bHigh) = range;
            var block = Longest(aLow, aHigh, bLow, bHigh);
            if (block.Size == 0) continue;
            blocks.Add(block);
            pending.Push((aLow, block.I, bLow, block.J));
            pending.Push((block.I + block.Size, aHigh, block.J + block.Size, bHigh));
        }
        blocks.Sort();
        blocks.Add((a.Length, b.Length, 0));

        var ops = new List<Op>();
        int x = 0, y = 0;
        foreach (var (i, j, size) in blocks)
        {
            if (x < i || y < j)
                ops.Add(new Op(x < i && y < j ? Tag.Replace : x < i ? Tag.Delete : Tag.Insert, x, i, y, j));
            if (size > 0)
            {
                // 隣り合う一致は 1 つにまとめる
                if (ops.Count > 0 && ops[^1].Tag == Tag.Equal) ops[^1] = ops[^1] with { I2 = i + size, J2 = j + size };
                else ops.Add(new Op(Tag.Equal, i, i + size, j, j + size));
            }
            (x, y) = (i + size, j + size);
        }
        return ops;
    }
}
