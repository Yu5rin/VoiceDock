using System.IO;
using System.Text;
using System.Text.Json;

namespace VoiceDock.Services.Haas;

/// <summary>
/// 言葉をモデルの番号の列に直す（SentencePiece の BPE）。前もって伝える言葉を準備するときに使う。
/// Haas-ASR（Third Intelligence、Apache License 2.0）の ondevice/onnx/boosting.py を C# に書き直したもの。
/// </summary>
public sealed class HaasTextEncoder
{
    private const char WordStart = '▁';

    private readonly List<string> _pieces = new();
    private readonly List<double> _scores = new();
    private readonly Dictionary<string, int> _normal = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _reserved = new(StringComparer.Ordinal);
    private readonly int _unknown = -1;
    private readonly uint[] _units = Array.Empty<uint>();   // 文字をそろえる表（double array）
    private readonly byte[] _strings = Array.Empty<byte>();

    public HaasTextEncoder(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var root = doc.RootElement;
        // 作りの違うモデルに差し替わったときに、黙って誤った番号を作らない
        if (root.GetProperty("model_type").GetString() != "bpe" || !root.GetProperty("add_dummy_prefix").GetBoolean() ||
            root.GetProperty("remove_extra_whitespaces").GetBoolean() || !root.GetProperty("escape_whitespaces").GetBoolean())
            throw new InvalidDataException("tokenizer.json の形式に対応していません。");

        foreach (var item in root.GetProperty("pieces").EnumerateArray())
        {
            int id = _pieces.Count;
            var piece = item[0].GetString()!;
            _pieces.Add(piece);
            _scores.Add(item[1].GetDouble());
            var type = item[2].GetString();
            if (type == "normal") _normal[piece] = id;
            else _reserved[piece] = id;
            if (type == "unknown") _unknown = id;
        }

        var blob = Convert.FromBase64String(root.GetProperty("precompiled_charsmap").GetString() ?? "");
        if (blob.Length < 4) return;
        int size = BitConverter.ToInt32(blob, 0);
        if (size < 0 || size % 4 != 0 || 4 + size > blob.Length) throw new InvalidDataException("tokenizer.json の表が壊れています。");
        _units = new uint[size / 4];
        Buffer.BlockCopy(blob, 4, _units, 0, size);
        _strings = blob[(4 + size)..];
    }

    public List<int> Encode(string text)
    {
        var ids = new List<int>();
        if (text.Length == 0) return ids;

        var symbols = Normalize(text).EnumerateRunes().Select(r => r.ToString()).ToArray();
        int count = symbols.Length;
        var previous = Enumerable.Range(-1, count).ToArray();
        var next = Enumerable.Range(1, count).ToArray();
        next[^1] = -1;

        // 点の高い組から順につなぐ。同点なら左から
        var queue = new PriorityQueue<(int Left, int Right, int Size), (double, int)>();
        void Push(int left, int right)
        {
            if (left < 0 || right < 0) return;
            var merged = symbols[left] + symbols[right];
            if (_normal.TryGetValue(merged, out int id)) queue.Enqueue((left, right, merged.Length), (-_scores[id], left));
        }
        for (int i = 1; i < count; i++) Push(i - 1, i);
        while (queue.TryDequeue(out var pair, out _))
        {
            var (left, right, size) = pair;
            if (symbols[left].Length == 0 || symbols[right].Length == 0 ||
                symbols[left].Length + symbols[right].Length != size) continue;
            symbols[left] += symbols[right];
            symbols[right] = "";
            next[left] = next[right];
            if (next[right] >= 0) previous[next[right]] = left;
            Push(previous[left], left);
            Push(left, next[left]);
        }

        for (int i = 0; i >= 0; i = next[i])
        {
            if (PieceId(symbols[i]) is { } id && id != _unknown) ids.Add(id);
            else
                foreach (var b in Encoding.UTF8.GetBytes(symbols[i]))
                    ids.Add(_reserved.GetValueOrDefault($"<0x{b:X2}>", _unknown));
        }
        return ids;
    }

    /// <summary>
    /// 言葉の番号の列を、文の途中に出る形と、文の先頭に出る形で返す。
    /// 先頭にだけ語の始まりの印が付くため、片方だけでは先頭か途中のどちらかでしか効かない。
    /// </summary>
    public List<List<int>> WordForms(string word)
    {
        var ids = Encode(word);
        if (ids.Count == 0) return new();
        var first = _pieces[ids[0]];
        if (first[0] != WordStart) return new() { ids };

        var rest = first[1..];
        var inside = new List<int>();
        if (rest.Length > 0)
        {
            if (PieceId(rest) is { } one) inside.Add(one);
            else
                foreach (var rune in rest.EnumerateRunes())
                {
                    if (PieceId(rune.ToString()) is not { } id) return new() { ids };
                    inside.Add(id);
                }
        }
        inside.AddRange(ids.Skip(1));
        return inside.Count == 0 ? new() { ids } : new() { inside, ids };
    }

    private int? PieceId(string piece) =>
        _reserved.TryGetValue(piece, out int id) || _normal.TryGetValue(piece, out id) ? id : null;

    private string Normalize(string text)
    {
        var raw = Encoding.UTF8.GetBytes(text);
        var result = new List<byte>(raw.Length + 3);
        for (int pos = 0; pos < raw.Length;)
        {
            if (LongestMatch(raw, pos) is { } match)
            {
                for (int i = match.Offset; i < _strings.Length && _strings[i] != 0; i++) result.Add(_strings[i]);
                pos += match.Length;
                continue;
            }
            int size = raw[pos] < 0x80 ? 1 : raw[pos] >> 5 == 0x6 ? 2 : raw[pos] >> 4 == 0xE ? 3 : 4;
            for (int end = Math.Min(raw.Length, pos + size); pos < end; pos++) result.Add(raw[pos]);
        }
        return WordStart + Encoding.UTF8.GetString(result.ToArray()).Replace(' ', WordStart);
    }

    private (int Length, int Offset)? LongestMatch(byte[] data, int pos)
    {
        if (_units.Length == 0) return null;
        static uint Offset(uint unit) => (unit >> 10) << (int)((unit & (1u << 9)) >> 6);

        (int, int)? best = null;
        uint position = Offset(_units[0]);
        for (int i = pos; i < data.Length; i++)
        {
            position ^= data[i];
            if (position >= _units.Length) break;
            uint unit = _units[position];
            if ((unit & ((1u << 31) | 0xFF)) != data[i]) break;
            position ^= Offset(unit);
            if (((unit >> 8) & 1) != 0 && position < _units.Length)
                best = (i - pos + 1, (int)(_units[position] & 0x7FFFFFFF));
        }
        return best is { } b && b.Item2 < _strings.Length ? best : null;
    }
}
