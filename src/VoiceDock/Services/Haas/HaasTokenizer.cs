using System.IO;
using System.Text;
using System.Text.Json;

namespace VoiceDock.Services.Haas;

/// <summary>モデルが出す番号の列を文章にする（SentencePiece の書き方に合わせる）。</summary>
public sealed class HaasTokenizer
{
    private readonly string[] _pieces;
    private readonly HashSet<char> _punctuation;
    private readonly HashSet<string> _control = new(StringComparer.Ordinal) { "<s>", "</s>", "<pad>" };

    public HaasTokenizer(string directory)
    {
        _pieces = JsonSerializer.Deserialize<string[]>(File.ReadAllText(Path.Combine(directory, "vocab.json")))
                  ?? throw new InvalidDataException("vocab.json を読み取れません。");

        using var config = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "config.json")));
        _punctuation = config.RootElement.GetProperty("punctuation").EnumerateArray()
            .Select(e => e.GetString()!).Where(s => s.Length == 1).Select(s => s[0]).ToHashSet();

        var tokenizer = Path.Combine(directory, "tokenizer.json");
        if (!File.Exists(tokenizer)) return;
        using var doc = JsonDocument.Parse(File.ReadAllText(tokenizer));
        _control.Clear();
        foreach (var piece in doc.RootElement.GetProperty("pieces").EnumerateArray())
            if (piece[2].GetString() == "control") _control.Add(piece[0].GetString()!);
    }

    public string Decode(IReadOnlyList<int> ids)
    {
        var text = new StringBuilder();
        var bytes = new List<byte>(); // <0xNN> の並びは、まとめて UTF-8 として読む

        void FlushBytes()
        {
            if (bytes.Count == 0) return;
            text.Append(Encoding.UTF8.GetString(bytes.ToArray()));
            bytes.Clear();
        }

        foreach (var id in ids)
        {
            var piece = _pieces[id];
            if (piece.Length == 6 && piece.StartsWith("<0x", StringComparison.Ordinal) && piece[5] == '>')
            {
                bytes.Add(Convert.ToByte(piece.Substring(3, 2), 16));
                continue;
            }
            FlushBytes();
            if (piece == "<unk>") text.Append(" ⁇ ");
            else if (!_control.Contains(piece)) text.Append(piece.Replace('▁', ' '));
        }
        FlushBytes();

        // 句読点の前の空白は入れない
        var result = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            if (char.IsWhiteSpace(text[i]) && i + 1 < text.Length && _punctuation.Contains(text[i + 1])) continue;
            result.Append(text[i]);
        }
        return result.ToString().Trim();
    }
}
