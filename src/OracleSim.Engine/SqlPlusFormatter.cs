using System.Globalization;
using System.Text;

namespace OracleSim.Engine;

/// <summary>SQL*Plus の設定値。</summary>
public sealed class SqlPlusSettings
{
    public int LineSize = 80;
    public int PageSize = 14;
    public int Feedback = 6;     // 0 = OFF
    public bool Heading = true;
    public bool Timing;
    public bool ServerOutput;
    public bool AutoCommit;
    public int NumWidth = 10;
    public string NullText = "";
    public string ColSep = " ";
    public int Long = 80;
    public string Autotrace = "OFF"; // OFF / ON / TRACEONLY
    public bool AutotraceExplain = true, AutotraceStatistics = true;
    public bool Echo;
    public string SqlPrompt = "SQL> ";
    public Dictionary<string, ColumnFormat> Columns = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class ColumnFormat
{
    public string Format;   // a20 / 999,999.99
    public string Heading;
}

/// <summary>SQL*Plus と同じ体裁で結果・エラーを整形する。</summary>
public static class SqlPlusFormatter
{
    sealed class Col
    {
        public string Name;
        public DataType Type;
        public int Width;
        public bool Right;   // 数値は右寄せ
        public string Heading;
        public string Fmt;   // 数値書式
    }

    // ===================== エラー =====================
    /// <summary>SQL 実行エラーの表示(問題箇所の行と * 印、ERROR at line n:)。</summary>
    public static string FormatError(OracleException e, string sql, bool withLine, int lineSize = 80)
    {
        var sb = new StringBuilder();
        if (withLine && sql != null)
        {
            var text = sql.Replace("\r", "");
            int pos = Math.Max(0, Math.Min(e.Position < 0 ? 0 : e.Position, text.Length));
            int lineStart = text.LastIndexOf('\n', Math.Max(0, pos - 1)) + 1;
            if (pos == 0) lineStart = 0;
            int lineEnd = text.IndexOf('\n', lineStart);
            if (lineEnd < 0) lineEnd = text.Length;
            int lineNo = text.Take(lineStart).Count(c => c == '\n') + 1;
            var line = text.Substring(lineStart, lineEnd - lineStart).TrimEnd(';', ' ');
            sb.Append(line).Append('\n');
            sb.Append(new string(' ', Math.Max(0, pos - lineStart))).Append("*\n");
            sb.Append($"ERROR at line {lineNo}:\n");
        }
        else sb.Append("ERROR:\n");
        foreach (var l in e.Format().Split('\n')) sb.Append(Wrap(l, lineSize)).Append('\n');
        sb.Append("\n\n");
        return sb.ToString();
    }

    /// <summary>行を語境界で折り返す(SQL*Plus はエラー文を LINESIZE で折り返す)。</summary>
    public static string Wrap(string line, int width)
    {
        // 実機は LINESIZE ちょうどの長さでも折り返す(1 行は最大 LINESIZE-1 文字)
        int max = width - 1;
        if (line.Length <= max || width <= 10) return line;
        var sb = new StringBuilder();
        while (line.Length > max)
        {
            int cut = line.LastIndexOf(' ', max);
            if (cut <= 0) cut = width;
            sb.Append(line, 0, cut).Append('\n');
            line = line.Substring(cut).TrimStart(' ');
        }
        sb.Append(line);
        return sb.ToString();
    }

    // ===================== 問い合わせ結果 =====================
    public static string FormatQuery(ResultSet rs, SqlPlusSettings set, Session s)
    {
        var sb = new StringBuilder();
        if (rs.Rows.Count == 0)
        {
            sb.Append("\nno rows selected\n\n");
            return sb.ToString();
        }
        var cols = BuildColumns(rs, set, s);
        // 行ごとに、1 行のテキスト群(折返しグループ単位)を作る
        var groups = GroupColumns(cols, set.LineSize, set.ColSep.Length);
        var headLines = new List<string>();
        if (set.Heading)
        {
            foreach (var g in groups)
            {
                var h = new StringBuilder(); var u = new StringBuilder();
                for (int i = 0; i < g.Count; i++)
                {
                    var c = g[i];
                    if (i > 0) { h.Append(set.ColSep); u.Append(set.ColSep); }
                    var heading = c.Heading.Length > c.Width ? c.Heading.Substring(0, c.Width) : c.Heading;
                    h.Append(c.Right ? heading.PadLeft(c.Width) : heading.PadRight(c.Width));
                    u.Append(new string('-', c.Width));
                }
                headLines.Add(h.ToString().TrimEnd());
                headLines.Add(u.ToString());
            }
        }
        // 各レコードの物理行
        var recordLines = new List<(List<string> Lines, bool Wrapped)>();
        foreach (var row in rs.Rows)
        {
            var lines = new List<string>();
            bool wrapped = groups.Count > 1;
            foreach (var g in groups)
            {
                var cells = g.Select(c => CellLines(c, row[cols.IndexOf(c)], set, s)).ToList();
                int h = cells.Max(x => x.Count);
                if (h > 1) wrapped = true;
                for (int k = 0; k < h; k++)
                {
                    var line = new StringBuilder();
                    for (int i = 0; i < g.Count; i++)
                    {
                        if (i > 0) line.Append(set.ColSep);
                        var c = g[i];
                        var text = k < cells[i].Count ? cells[i][k] : "";
                        line.Append(Pad(text, c.Width, c.Right));
                    }
                    lines.Add(line.ToString().TrimEnd());
                }
            }
            recordLines.Add((lines, wrapped));
        }
        // ページ組み(PAGESIZE)
        var flat = new List<string>();
        foreach (var (lines, wrapped) in recordLines)
        {
            flat.AddRange(lines);
            if (wrapped) flat.Add("");  // RECSEP WRAPPED
        }
        if (set.PageSize <= 0 || !set.Heading && set.PageSize <= 0)
        {
            if (set.PageSize > 0 || set.Heading) { }
            sb.Append('\n');
            foreach (var l in flat) sb.Append(l).Append('\n');
        }
        else
        {
            int perPage = Math.Max(1, set.PageSize - 1 - (set.Heading ? headLines.Count : 0));
            int idx = 0;
            while (idx < flat.Count)
            {
                sb.Append('\n');
                if (set.Heading) foreach (var h in headLines) sb.Append(h).Append('\n');
                for (int k = 0; k < perPage && idx < flat.Count; k++, idx++) sb.Append(flat[idx]).Append('\n');
            }
        }
        if (set.Feedback > 0 && rs.Rows.Count >= set.Feedback)
            sb.Append('\n').Append(rs.Rows.Count == 1 ? "1 row selected." : $"{rs.Rows.Count} rows selected.").Append('\n');
        sb.Append('\n');
        return sb.ToString();
    }

    static List<Col> BuildColumns(ResultSet rs, SqlPlusSettings set, Session s)
    {
        var cols = new List<Col>();
        for (int i = 0; i < rs.Names.Count; i++)
        {
            var t = rs.Types[i] ?? DataType.Unknown;
            var c = new Col { Name = rs.Names[i], Type = t, Heading = rs.Names[i] };
            set.Columns.TryGetValue(rs.Names[i], out var cf);
            if (cf?.Heading != null) c.Heading = cf.Heading;
            bool numeric = t.IsNumeric || (t.Kind == TypeKind.Unknown && rs.Rows.Any(r => Val.IsNumber(r[i])));
            if (numeric)
            {
                c.Right = true;
                if (cf?.Format != null && !cf.Format.StartsWith("a", StringComparison.OrdinalIgnoreCase))
                {
                    c.Fmt = cf.Format;
                    c.Width = Math.Max(cf.Format.Length + 1, c.Heading.Length);
                }
                else c.Width = Math.Max(set.NumWidth, c.Heading.Length);
            }
            else
            {
                int w;
                if (cf?.Format != null && cf.Format.StartsWith("a", StringComparison.OrdinalIgnoreCase) && int.TryParse(cf.Format.Substring(1), out var aw)) w = aw;
                else w = t.Kind switch
                {
                    TypeKind.Date => DateWidth(s?.NlsDateFormat ?? "DD-MON-RR"),
                    TypeKind.Timestamp or TypeKind.TimestampTz or TypeKind.TimestampLtz => 75,
                    TypeKind.Boolean => 11,
                    TypeKind.Vector or TypeKind.Json or TypeKind.Clob or TypeKind.NClob or TypeKind.Long or TypeKind.Blob => set.Long,
                    TypeKind.Rowid => 18,
                    TypeKind.Raw => (t.Length ?? 16) * 2,
                    TypeKind.IntervalDS => 29,
                    TypeKind.IntervalYM => 29,
                    _ => t.Length ?? Math.Max(1, rs.Rows.Max(r => r[i] == null ? 0 : Val.ByteLen(Val.ToStr(r[i], s) ?? ""))),
                };
                if (t.Kind is TypeKind.Varchar2 or TypeKind.Char or TypeKind.NVarchar2 or TypeKind.NChar && t.CharSemantics) w = t.Length ?? w;
                c.Width = Math.Max(1, Math.Min(w, set.LineSize));
                if (t.Kind is TypeKind.Date or TypeKind.Timestamp or TypeKind.TimestampTz or TypeKind.Boolean or TypeKind.Vector or TypeKind.Json or TypeKind.Clob)
                    c.Width = Math.Max(c.Width, Math.Min(c.Heading.Length, set.LineSize));
            }
            cols.Add(c);
        }
        return cols;
    }

    static int DateWidth(string fmt)
    {
        var sample = DateFmt.Format(new DateTime(2026, 12, 31, 23, 59, 59), fmt);
        int extra = fmt.ToUpperInvariant().Contains("MON") ? 9 : 0;
        return sample.Length + extra;
    }

    static List<List<Col>> GroupColumns(List<Col> cols, int lineSize, int sepLen)
    {
        var groups = new List<List<Col>>();
        var cur = new List<Col>();
        int w = 0;
        foreach (var c in cols)
        {
            int add = (cur.Count > 0 ? sepLen : 0) + c.Width;
            if (cur.Count > 0 && w + add > lineSize)
            {
                groups.Add(cur);
                cur = new List<Col>();
                w = 0;
                add = c.Width;
            }
            cur.Add(c);
            w += add;
        }
        if (cur.Count > 0) groups.Add(cur);
        return groups;
    }

    /// <summary>1 セルの表示(列幅を超える文字列は列内で折り返す)。</summary>
    static List<string> CellLines(Col c, object v, SqlPlusSettings set, Session s)
    {
        if (v == null) return new List<string> { set.NullText.Length > c.Width ? set.NullText.Substring(0, c.Width) : set.NullText };
        if (c.Right)
        {
            if (c.Fmt != null) return new List<string> { NumFmt.Format(Val.ToDecimal(v), c.Fmt).TrimEnd() };
            return new List<string> { v is double d ? FormatDouble(d, set.NumWidth) : FormatNumber(Val.ToDecimal(v), set.NumWidth) };
        }
        string text = Val.ToStr(v, s) ?? "";
        var result = new List<string>();
        foreach (var rawLine in text.Replace("\r", "").Split('\n'))
        {
            var line = rawLine;
            if (line.Length == 0) { result.Add(""); continue; }
            while (DisplayWidth(line) > c.Width)
            {
                int cut = CutIndex(line, c.Width);
                result.Add(line.Substring(0, cut));
                line = line.Substring(cut);
            }
            result.Add(line);
        }
        return result;
    }

    /// <summary>表示幅(全角=2)で左右に詰める。</summary>
    public static string Pad(string s, int width, bool right)
    {
        int w = DisplayWidth(s);
        if (w >= width) return s;
        return right ? new string(' ', width - w) + s : s + new string(' ', width - w);
    }

    /// <summary>全角文字は 2 桁として数える(SQL*Plus は UTF-8 のバイト幅で列を決めるが、表示は端末依存)。</summary>
    public static int DisplayWidth(string s)
    {
        int w = 0;
        foreach (var ch in s) w += ch > 0x7F ? (ch >= 0xFF61 && ch <= 0xFF9F ? 1 : 2) : 1;
        return w;
    }

    static int CutIndex(string s, int width)
    {
        int w = 0;
        for (int i = 0; i < s.Length; i++)
        {
            int cw = s[i] > 0x7F ? 2 : 1;
            if (w + cw > width) return Math.Max(1, i);
            w += cw;
        }
        return s.Length;
    }

    /// <summary>NUMWIDTH に収まるよう数値を整形(収まらなければ丸め、さらに指数表記)。</summary>
    public static string FormatNumber(decimal v, int width)
    {
        var s = Val.NumToString(v);
        if (s.Length <= width) return s;
        var abs = Math.Abs(v);
        int sign = v < 0 ? 1 : 0;
        var intPart = Math.Truncate(abs).ToString(CultureInfo.InvariantCulture);
        if (abs >= 1 && intPart.Length + sign <= width)
        {
            int dec = width - sign - intPart.Length - 1;
            if (dec >= 1)
            {
                var r = Val.NumToString(Math.Round(v, dec, MidpointRounding.AwayFromZero));
                if (r.Length <= width) return r;
            }
            if (intPart.Length + sign <= width) return Val.NumToString(Math.Round(v, 0, MidpointRounding.AwayFromZero));
        }
        if (abs < 1)
        {
            // .333333333 のように小数で表せるか
            int dec = width - sign - 1;
            var r = Math.Round(v, dec, MidpointRounding.AwayFromZero);
            var rs = Val.NumToString(r);
            if (r != 0 && rs.Length <= width && SignificantDigits(rs) >= 2) return rs;
        }
        // 指数表記
        int exp = abs == 0 ? 0 : (int)Math.Floor(Math.Log10((double)abs));
        string expStr = (exp < 0 ? "-" : "+") + Math.Abs(exp).ToString("00");
        int mant = Math.Max(0, width - sign - 2 - (1 + expStr.Length));
        var m = (double)abs / Math.Pow(10, exp);
        var mstr = m.ToString("0." + new string('0', mant), CultureInfo.InvariantCulture);
        if (mstr.StartsWith("10")) { exp++; expStr = (exp < 0 ? "-" : "+") + Math.Abs(exp).ToString("00"); m /= 10; mstr = m.ToString("0." + new string('0', mant), CultureInfo.InvariantCulture); }
        if (mstr.Contains('.')) mstr = mstr.TrimEnd('0').TrimEnd('.');
        return (sign == 1 ? "-" : "") + mstr + "E" + expStr;
    }

    static int SignificantDigits(string s) => s.TrimStart('-', '.', '0').Length;

    /// <summary>BINARY_DOUBLE は指数表記(1.5E+000)。</summary>
    public static string FormatDouble(double d, int width)
    {
        if (double.IsNaN(d)) return "Nan";
        if (double.IsInfinity(d)) return d > 0 ? "Inf" : "-Inf";
        if (d == 0) return "0";
        int sign = d < 0 ? 1 : 0;
        double abs = Math.Abs(d);
        int exp = (int)Math.Floor(Math.Log10(abs));
        string ExpStr(int e) => (e < 0 ? "-" : "+") + Math.Abs(e).ToString("000");
        int mant = Math.Max(0, width - 1 - 2 - (1 + 4));
        var m = abs / Math.Pow(10, exp);
        var ms = m.ToString("0." + new string('0', mant), CultureInfo.InvariantCulture);
        if (ms.StartsWith("10")) { exp++; m /= 10; ms = m.ToString("0." + new string('0', mant), CultureInfo.InvariantCulture); }
        ms = ms.TrimEnd('0');
        if (ms.EndsWith(".")) ms += "0";
        return (sign == 1 ? "-" : "") + ms + "E" + ExpStr(exp);
    }

    // ===================== DESCRIBE =====================
    public static string FormatDescribe(IEnumerable<(string Name, bool NotNull, string Type)> cols)
    {
        var sb = new StringBuilder();
        sb.Append(" Name                                      Null?    Type\n");
        sb.Append(" ----------------------------------------- -------- ----------------------------\n");
        foreach (var (n, nn, t) in cols)
            sb.Append((" " + n.PadRight(41) + " " + (nn ? "NOT NULL" : "").PadRight(8) + " " + t).TrimEnd()).Append('\n');
        return sb.ToString();
    }
}
