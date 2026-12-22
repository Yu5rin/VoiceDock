using System.IO;
using System.Text;

namespace VoiceDock.Services;

/// <summary>
/// CSV や貼り付けの内容を調べた結果。<paramref name="Entries"/> は取り込める項目、
/// <paramref name="Skipped"/> は必要な列がそろわずに飛ばした行の数（見出し行は数えない）。
/// </summary>
public sealed record ParsedTable<T>(IReadOnlyList<T> Entries, int Skipped);

/// <summary>
/// 辞書・定型文の CSV 入出力に使う最小限の読み書き。
/// Excel で開いて編集できるよう、UTF-8（BOM 付き）で書き出し、
/// 引用符で囲んだセル内の改行・カンマ・引用符に対応する。
/// </summary>
internal static class Csv
{
    /// <summary>1 行目を見出しとして、行の一覧を CSV ファイルに書き出す。</summary>
    public static void Write(string path, IReadOnlyList<string> headers, IEnumerable<IReadOnlyList<string>> rows)
    {
        var sb = new StringBuilder();
        AppendRow(sb, headers);
        foreach (var row in rows) AppendRow(sb, row);
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
    }

    /// <summary>CSV ファイルを読み、すべて空の行を除いた行の一覧を返す。</summary>
    public static List<List<string>> ReadRows(string path)
    {
        var text = ReadText(path);
        // 文字でないファイル（Excel のブックなど）は、化けた内容を取り込まないように断る
        if (text.Contains('\0'))
            throw new InvalidDataException("CSV ファイルではありません。Excel からは「CSV」の形式で保存してください。");
        return Parse(text).Where(row => row.Any(c => c.Trim().Length > 0)).ToList();
    }

    /// <summary>
    /// CSV を文字として読む。UTF-8 として読めなければ、Excel が保存する Shift-JIS として読み直す
    /// （UTF-8 と決めつけて読むと、Excel で保存し直した CSV が文字化けしたまま取り込まれ、
    /// 辞書がまるごと化けた内容に置き換わってしまう）。
    /// </summary>
    internal static string ReadText(string path)
    {
        var bytes = File.ReadAllBytes(path);
        try
        {
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                .GetString(bytes).TrimStart('\uFEFF');
        }
        catch (DecoderFallbackException)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(932).GetString(bytes);
        }
    }

    private static void AppendRow(StringBuilder sb, IReadOnlyList<string> cells)
    {
        for (int i = 0; i < cells.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(Escape(cells[i]));
        }
        sb.Append("\r\n");
    }

    private static string Escape(string s)
    {
        if (s.Contains(',') || s.Contains('"') || s.Contains('\n') || s.Contains('\r'))
            return $"\"{s.Replace("\"", "\"\"")}\"";
        return s;
    }

    private static List<List<string>> Parse(string text)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        bool inQuotes = false;

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                    else inQuotes = false;
                }
                else field.Append(c);
            }
            else
            {
                switch (c)
                {
                    case '"': inQuotes = true; break;
                    case ',': row.Add(field.ToString()); field.Clear(); break;
                    case '\r': break;
                    case '\n':
                        row.Add(field.ToString()); field.Clear();
                        rows.Add(row); row = new List<string>();
                        break;
                    default: field.Append(c); break;
                }
            }
        }
        if (field.Length > 0 || row.Count > 0)
        {
            row.Add(field.ToString());
            rows.Add(row);
        }
        return rows;
    }
}
