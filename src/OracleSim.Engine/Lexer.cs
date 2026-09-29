using System.Text;

namespace OracleSim.Engine;

public enum TokKind { Ident, QuotedIdent, String, NString, Number, Symbol, BindVar, EOF }

public sealed class Token
{
    public TokKind Kind;
    public string Text;      // 識別子は大文字化済み(引用符付きはそのまま)
    public string Raw;       // 元の表記
    public string Suffix;    // 数値リテラルの D/F 接尾辞
    public int Pos;
    public override string ToString() => Raw ?? Text;

    public bool Is(string kw) => (Kind == TokKind.Ident) && Text == kw;
    public bool IsSym(string s) => Kind == TokKind.Symbol && Text == s;
}

/// <summary>SQL/PLSQL の字句解析。</summary>
public static class Lexer
{
    public static List<Token> Tokenize(string sql)
    {
        var list = new List<Token>();
        int i = 0, n = sql.Length;
        while (i < n)
        {
            char c = sql[i];
            if (char.IsWhiteSpace(c) || c == '﻿') { i++; continue; }
            if (c == '-' && i + 1 < n && sql[i + 1] == '-')
            {
                while (i < n && sql[i] != '\n') i++;
                continue;
            }
            if (c == '/' && i + 1 < n && sql[i + 1] == '*')
            {
                int e = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = e < 0 ? n : e + 2;
                continue;
            }
            int start = i;
            // q'[...]' 代替引用符
            if ((c == 'q' || c == 'Q') && i + 2 < n && sql[i + 1] == '\'')
            {
                char open = sql[i + 2];
                char close = open switch { '[' => ']', '{' => '}', '(' => ')', '<' => '>', _ => open };
                int e = sql.IndexOf(close + "'", i + 3, StringComparison.Ordinal);
                if (e < 0) throw Err(Ora.QuotedStringNotTerminated(), start);
                var val = sql.Substring(i + 3, e - i - 3);
                i = e + 2;
                list.Add(new Token { Kind = TokKind.String, Text = val, Raw = sql.Substring(start, i - start), Pos = start });
                continue;
            }
            if ((c == 'n' || c == 'N') && i + 1 < n && sql[i + 1] == '\'')
            {
                i++;
                var s = ReadString(sql, ref i, start);
                list.Add(new Token { Kind = TokKind.String, Text = s, Raw = sql.Substring(start, i - start), Pos = start });
                continue;
            }
            if (c == '\'')
            {
                var s = ReadString(sql, ref i, start);
                list.Add(new Token { Kind = TokKind.String, Text = s, Raw = sql.Substring(start, i - start), Pos = start });
                continue;
            }
            if (c == '"')
            {
                int e = sql.IndexOf('"', i + 1);
                if (e < 0) throw Err(Ora.E(1740, "missing double quote in identifier"), start);
                var id = sql.Substring(i + 1, e - i - 1);
                if (id.Length == 0) throw Err(Ora.E(1741, "illegal zero-length identifier"), start);
                i = e + 1;
                list.Add(new Token { Kind = TokKind.QuotedIdent, Text = id, Raw = sql.Substring(start, i - start), Pos = start });
                continue;
            }
            if (char.IsDigit(c) || (c == '.' && i + 1 < n && char.IsDigit(sql[i + 1])))
            {
                while (i < n && char.IsDigit(sql[i])) i++;
                if (i < n && sql[i] == '.' && !(i + 1 < n && sql[i + 1] == '.'))
                {
                    i++;
                    while (i < n && char.IsDigit(sql[i])) i++;
                }
                if (i < n && (sql[i] == 'e' || sql[i] == 'E') && i + 1 < n &&
                    (char.IsDigit(sql[i + 1]) || ((sql[i + 1] == '+' || sql[i + 1] == '-') && i + 2 < n && char.IsDigit(sql[i + 2]))))
                {
                    i += 2;
                    while (i < n && char.IsDigit(sql[i])) i++;
                }
                // 1.5f / 1.5d (BINARY_FLOAT/DOUBLE リテラル)
                string suffix = null;
                if (i < n && (sql[i] == 'd' || sql[i] == 'D' || sql[i] == 'f' || sql[i] == 'F') && !(i + 1 < n && IsIdentChar(sql[i + 1])))
                { suffix = sql[i].ToString().ToUpperInvariant(); i++; }
                var txt = sql.Substring(start, i - start);
                list.Add(new Token { Kind = TokKind.Number, Text = suffix == null ? txt : txt.Substring(0, txt.Length - 1), Raw = txt, Suffix = suffix, Pos = start });
                continue;
            }
            if (IsIdentStart(c))
            {
                while (i < n && IsIdentChar(sql[i])) i++;
                var raw = sql.Substring(start, i - start);
                list.Add(new Token { Kind = TokKind.Ident, Text = raw.ToUpperInvariant(), Raw = raw, Pos = start });
                continue;
            }
            if (c == ':' && i + 1 < n && (IsIdentStart(sql[i + 1]) || char.IsDigit(sql[i + 1])))
            {
                i++;
                while (i < n && IsIdentChar(sql[i])) i++;
                var raw = sql.Substring(start, i - start);
                list.Add(new Token { Kind = TokKind.BindVar, Text = raw.Substring(1).ToUpperInvariant(), Raw = raw, Pos = start });
                continue;
            }
            string[] multi = { "||", "<=", ">=", "<>", "!=", "^=", ":=", "=>", "..", "**" };
            string sym = null;
            foreach (var m in multi)
                if (i + m.Length <= n && string.CompareOrdinal(sql, i, m, 0, m.Length) == 0) { sym = m; break; }
            if (sym == null)
            {
                if ("(),;.+-*/=<>%@:|[]{}!".IndexOf(c) < 0) throw Err(Ora.InvalidCharacter(), start);
                sym = c.ToString();
            }
            if (sym == "^=" || sym == "!=") sym = "<>";
            i += sym.Length;
            list.Add(new Token { Kind = TokKind.Symbol, Text = sym, Raw = sym, Pos = start });
        }
        list.Add(new Token { Kind = TokKind.EOF, Text = "", Raw = "", Pos = n });
        return list;
    }

    static OracleException Err(OracleException e, int pos) { e.Position = pos; return e; }

    static string ReadString(string sql, ref int i, int start)
    {
        var sb = new StringBuilder();
        i++; // 開始 '
        while (true)
        {
            if (i >= sql.Length) throw Err(Ora.QuotedStringNotTerminated(), start);
            if (sql[i] == '\'')
            {
                if (i + 1 < sql.Length && sql[i + 1] == '\'') { sb.Append('\''); i += 2; continue; }
                i++;
                break;
            }
            sb.Append(sql[i++]);
        }
        return sb.ToString();
    }

    public static bool IsIdentStart(char c) => char.IsLetter(c) || c > 0x7F && !char.IsWhiteSpace(c) && !char.IsPunctuation(c);
    public static bool IsIdentChar(char c) => IsIdentStart(c) || char.IsDigit(c) || c == '_' || c == '$' || c == '#';
}
