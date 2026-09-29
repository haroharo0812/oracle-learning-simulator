using System.Globalization;
using System.Text;

namespace OracleSim.Engine;

/// <summary>SQL 構文解析器(基盤部分)。式・問い合わせ・DDL・PL/SQL は partial クラスの別ファイル。</summary>
public sealed partial class Parser
{
    readonly List<Token> _t;
    readonly string _sql;
    int _p;

    /// <summary>識別子として使えない予約語(Oracle の予約語の主なもの)。</summary>
    static readonly HashSet<string> Reserved = new(StringComparer.Ordinal)
    {
        "ACCESS","ADD","ALL","ALTER","AND","ANY","AS","ASC","AUDIT","BETWEEN","BY","CHAR","CHECK","CLUSTER","COLUMN",
        "COMMENT","COMPRESS","CONNECT","CREATE","CURRENT","DATE","DECIMAL","DEFAULT","DELETE","DESC","DISTINCT","DROP",
        "ELSE","EXCLUSIVE","EXISTS","FILE","FLOAT","FOR","FROM","GRANT","GROUP","HAVING","IDENTIFIED","IMMEDIATE","IN",
        "INCREMENT","INDEX","INITIAL","INSERT","INTEGER","INTERSECT","INTO","IS","LEVEL","LIKE","LOCK","LONG","MAXEXTENTS",
        "MINUS","MLSLABEL","MODE","MODIFY","NOAUDIT","NOCOMPRESS","NOT","NOWAIT","NULL","NUMBER","OF","OFFLINE","ON",
        "ONLINE","OPTION","OR","ORDER","PCTFREE","PRIOR","PUBLIC","RAW","RENAME","RESOURCE","REVOKE","ROW","ROWID",
        "ROWNUM","ROWS","SELECT","SESSION","SET","SHARE","SIZE","SMALLINT","START","SUCCESSFUL","SYNONYM","SYSDATE",
        "TABLE","THEN","TO","TRIGGER","UID","UNION","UNIQUE","UPDATE","USER","VALIDATE","VALUES","VARCHAR","VARCHAR2",
        "VIEW","WHENEVER","WHERE","WITH"
    };

    public Parser(string sql)
    {
        _sql = sql;
        _t = Lexer.Tokenize(sql);
    }

    // ---------- トークン操作 ----------
    Token Cur => _t[_p];
    Token PeekTok(int k = 1) => _t[Math.Min(_p + k, _t.Count - 1)];
    Token Next() { var t = _t[_p]; if (_p < _t.Count - 1) _p++; return t; }
    bool AtEnd => Cur.Kind == TokKind.EOF || Cur.IsSym(";");

    bool Is(string kw) => Cur.Kind == TokKind.Ident && Cur.Text == kw;
    bool IsAt(int k, string kw) => PeekTok(k).Kind == TokKind.Ident && PeekTok(k).Text == kw;
    bool IsSym(string s) => Cur.IsSym(s);
    bool Accept(string kw) { if (Is(kw)) { Next(); return true; } return false; }
    bool AcceptSeq(params string[] kws)
    {
        for (int i = 0; i < kws.Length; i++) if (!IsAt(i, kws[i])) return false;
        _p += kws.Length;
        return true;
    }
    bool AcceptSym(string s) { if (IsSym(s)) { Next(); return true; } return false; }

    OracleException At(OracleException e, Token t = null) { e.Position = (t ?? Cur).Pos; return e; }

    void Expect(string kw)
    {
        if (!Accept(kw)) throw At(ExpectedError(kw));
    }

    OracleException ExpectedError(string kw) => kw switch
    {
        "FROM" => Ora.FromNotFound(),
        "INTO" => Ora.E(925, "missing INTO keyword"),
        "SET" => Ora.E(971, "missing SET keyword"),
        "VALUES" => Ora.E(926, "missing VALUES keyword"),
        "BY" => Ora.MissingKeyword(),
        "THEN" => Ora.MissingKeyword(),
        "END" => Ora.MissingKeyword(),
        _ => Ora.MissingKeyword()
    };

    void ExpectSym(string s)
    {
        if (AcceptSym(s)) return;
        throw At(s switch
        {
            ")" => Ora.MissingRightParen(),
            "(" => Ora.MissingLeftParen(),
            "," => Ora.E(917, "missing comma"),
            "=" => Ora.E(927, "missing equal sign"),
            _ => Ora.MissingExpression()
        });
    }

    bool IsIdentTok(Token t) => t.Kind == TokKind.QuotedIdent || (t.Kind == TokKind.Ident && !Reserved.Contains(t.Text));

    /// <summary>識別子を読む(予約語は不可)。</summary>
    string Ident(OracleException err = null)
    {
        var t = Cur;
        if (t.Kind == TokKind.QuotedIdent) { Next(); return t.Text; }
        if (t.Kind == TokKind.Ident && !Reserved.Contains(t.Text)) { Next(); return t.Text; }
        throw At(err ?? Ora.InvalidIdentifier(t.Raw ?? ""));
    }

    /// <summary>予約語も許して名前を読む(列名・パラメータ名など)。</summary>
    string AnyName()
    {
        var t = Cur;
        if (t.Kind is TokKind.QuotedIdent or TokKind.Ident) { Next(); return t.Text; }
        throw At(Ora.InvalidIdentifier(t.Raw ?? ""));
    }

    /// <summary>[schema.]name を読む。</summary>
    (string Schema, string Name) QualifiedName()
    {
        var a = Ident(Ora.E(903, "invalid table name"));
        if (IsSym(".") && PeekTok().Kind is TokKind.Ident or TokKind.QuotedIdent)
        {
            Next();
            var b = AnyName();
            return (a, b);
        }
        return (null, a);
    }

    string SourceText(int fromTok, int toTokExclusive)
    {
        if (toTokExclusive <= fromTok) return "";
        int s = _t[fromTok].Pos;
        var last = _t[toTokExclusive - 1];
        int e = last.Pos + (last.Kind == TokKind.QuotedIdent ? last.Text.Length + 2 : last.Raw.Length);
        if (last.Kind == TokKind.Number && last.Suffix != null) e += 1;
        return _sql.Substring(s, Math.Min(e, _sql.Length) - s);
    }

    /// <summary>式から列見出しを作る(Oracle は空白を除き大文字化する)。</summary>
    string HeadingText(int fromTok, int toTokExclusive)
    {
        var sb = new StringBuilder();
        for (int i = fromTok; i < toTokExclusive; i++)
        {
            var t = _t[i];
            if (t.Kind == TokKind.String) sb.Append(t.Raw.ToUpperInvariant());
            else if (t.Kind == TokKind.QuotedIdent) sb.Append(t.Text);
            else sb.Append((t.Raw ?? t.Text).ToUpperInvariant());
            if (t.Kind == TokKind.Number && t.Suffix != null) sb.Append(t.Suffix);
        }
        return new string(sb.ToString().Where(c => !char.IsWhiteSpace(c)).ToArray());
    }

    // ---------- エントリポイント ----------
    public static Statement ParseOne(string sql)
    {
        var p = new Parser(sql);
        var st = p.ParseStatement();
        p.AcceptSym(";");
        if (p.Cur.Kind != TokKind.EOF) throw p.At(Ora.NotProperlyEnded());
        st.Sql = sql;
        return st;
    }

    public static Expr ParseExpression(string text)
    {
        var p = new Parser(text);
        var e = p.ParseExpr();
        if (p.Cur.Kind != TokKind.EOF) throw p.At(Ora.NotProperlyEnded());
        return e;
    }

    public Statement ParseStatement()
    {
        int start = _p;
        var st = ParseStatementCore();
        st.Pos = _t[start].Pos;
        return st;
    }

    Statement ParseStatementCore()
    {
        var t = Cur;
        if (t.Kind == TokKind.EOF) throw At(Ora.InvalidSql());
        if (t.IsSym("(")) return new QueryStmt { Query = ParseQuery() };
        if (t.Kind != TokKind.Ident) throw At(Ora.InvalidSql());
        switch (t.Text)
        {
            case "SELECT": case "WITH": case "VALUES":
                return new QueryStmt { Query = ParseQuery() };
            case "INSERT": return ParseInsert();
            case "UPDATE": return ParseUpdate();
            case "DELETE": return ParseDelete();
            case "MERGE": return ParseMerge();
            case "CREATE": return ParseCreate();
            case "DROP": return ParseDrop();
            case "ALTER": return ParseAlter();
            case "GRANT": return ParseGrant(false);
            case "REVOKE": return ParseGrant(true);
            case "COMMIT":
                Next(); Accept("WORK");
                return new TransactionStmt { Action = "COMMIT" };
            case "ROLLBACK":
            {
                Next(); Accept("WORK");
                if (Accept("TO")) { Accept("SAVEPOINT"); return new TransactionStmt { Action = "ROLLBACK", Savepoint = Ident() }; }
                return new TransactionStmt { Action = "ROLLBACK" };
            }
            case "SAVEPOINT":
                Next();
                return new TransactionStmt { Action = "SAVEPOINT", Savepoint = Ident() };
            case "SET":
            {
                Next();
                if (Accept("TRANSACTION"))
                {
                    var ts = new TransactionStmt { Action = "SET_TRANSACTION" };
                    if (AcceptSeq("READ", "ONLY")) ts.ReadOnly = true;
                    else if (AcceptSeq("READ", "WRITE")) { }
                    else if (AcceptSeq("ISOLATION", "LEVEL"))
                    {
                        if (Accept("SERIALIZABLE")) ts.Isolation = "SERIALIZABLE";
                        else { Expect("READ"); Expect("COMMITTED"); ts.Isolation = "READ COMMITTED"; }
                    }
                    if (Accept("NAME")) Next();
                    return ts;
                }
                throw At(Ora.InvalidSql());
            }
            case "TRUNCATE":
            {
                Next(); Expect("TABLE");
                var (s, n) = QualifiedName();
                while (!AtEnd) Next(); // DROP STORAGE など
                return new TruncateStmt { Schema = s, Name = n };
            }
            case "RENAME":
            {
                Next(); var f = Ident(); Expect("TO"); var to = Ident();
                return new RenameStmt { From = f, To = to };
            }
            case "COMMENT": return ParseComment();
            case "FLASHBACK": return ParseFlashback();
            case "PURGE": return ParsePurge();
            case "LOCK": return ParseLockTable();
            case "EXPLAIN":
            {
                Next(); Expect("PLAN");
                if (Accept("SET")) { Expect("STATEMENT_ID"); ExpectSym("="); Next(); }
                if (Accept("INTO")) QualifiedName();
                Expect("FOR");
                return new ExplainStmt { Target = ParseStatement() };
            }
            case "BEGIN": case "DECLARE":
                return ParsePlsqlBlockStmt();
            case "CALL":
            {
                Next();
                var e = ParsePrimary();
                if (e is not FuncCall fc) { if (e is ColumnRef cr) fc = new FuncCall { Name = cr.Name, Schema = cr.Qualifier }; else throw At(Ora.InvalidSql()); }
                return new CallStmt { Call = fc };
            }
            case "ANALYZE":
            {
                Next(); Expect("TABLE"); var (s, n) = QualifiedName();
                while (!AtEnd) Next();
                return new AnalyzeStmt { Schema = s, Table = n };
            }
            default:
                if (Cur.Kind == TokKind.Ident && PeekTok().IsSym("<") && PeekTok(2).IsSym("<"))
                    return ParsePlsqlBlockStmt();
                throw At(Ora.InvalidSql());
        }
    }

    // ---------- データ型 ----------
    public DataType ParseDataType()
    {
        var name = Cur.Kind == TokKind.Ident ? Cur.Text : throw At(Ora.E(902, "invalid datatype"));
        Next();
        int? P1() { ExpectSym("("); var v = IntLit(); return v; }
        switch (name)
        {
            case "NUMBER": case "NUMERIC": case "DECIMAL": case "DEC":
            {
                int? p = null, s = null;
                if (AcceptSym("("))
                {
                    if (AcceptSym("*")) p = null; else p = IntLit();
                    if (AcceptSym(",")) s = SignedIntLit();
                    ExpectSym(")");
                    if (p != null && (p < 1 || p > 38)) throw At(Ora.E(1727, "numeric precision specifier is out of range (1 to 38)"));
                }
                if (name != "NUMBER" && p != null && s == null) s = 0;
                return new DataType { Kind = TypeKind.Number, Precision = p, Scale = s };
            }
            case "INTEGER": case "INT": case "SMALLINT":
                return new DataType { Kind = TypeKind.Number, Precision = null, Scale = 0 };
            case "PLS_INTEGER": case "BINARY_INTEGER": case "NATURAL": case "POSITIVE": case "SIMPLE_INTEGER":
                return new DataType { Kind = TypeKind.Number, Precision = null, Scale = 0 };
            case "FLOAT": case "REAL": case "DOUBLE":
                if (name == "DOUBLE") Accept("PRECISION");
                if (AcceptSym("(")) { IntLit(); ExpectSym(")"); }
                return new DataType { Kind = TypeKind.Number };
            case "BINARY_FLOAT": return new DataType { Kind = TypeKind.BinaryFloat };
            case "BINARY_DOUBLE": return new DataType { Kind = TypeKind.BinaryDouble };
            case "VARCHAR2": case "VARCHAR": case "NVARCHAR2": case "CHAR": case "NCHAR": case "CHARACTER": case "RAW":
            {
                var kind = name switch
                {
                    "NVARCHAR2" => TypeKind.NVarchar2, "CHAR" or "CHARACTER" => TypeKind.Char, "NCHAR" => TypeKind.NChar,
                    "RAW" => TypeKind.Raw, _ => TypeKind.Varchar2
                };
                if (kind == TypeKind.Char && Accept("VARYING")) kind = TypeKind.Varchar2;
                int? len = null; bool charSem = false;
                if (AcceptSym("("))
                {
                    len = IntLit();
                    if (Accept("CHAR")) charSem = true; else Accept("BYTE");
                    ExpectSym(")");
                }
                else if (kind is TypeKind.Char or TypeKind.NChar) len = 1;
                else if (kind == TypeKind.Varchar2) len = 4000; // PL/SQL 用(列定義では必須)
                if (len > 32767 || (len == 0)) throw At(Ora.E(910, "specified length too long for its datatype"));
                return new DataType { Kind = kind, Length = len, CharSemantics = charSem };
            }
            case "CLOB": return new DataType { Kind = TypeKind.Clob };
            case "NCLOB": return new DataType { Kind = TypeKind.NClob };
            case "BLOB": return new DataType { Kind = TypeKind.Blob };
            case "LONG": if (Accept("RAW")) return new DataType { Kind = TypeKind.Raw, Length = 2000 }; return new DataType { Kind = TypeKind.Long };
            case "DATE": return DataType.Date;
            case "TIMESTAMP":
            {
                int frac = 6;
                if (AcceptSym("(")) { frac = IntLit(); ExpectSym(")"); }
                if (Accept("WITH"))
                {
                    bool local = Accept("LOCAL");
                    Expect("TIME"); Expect("ZONE");
                    return new DataType { Kind = local ? TypeKind.TimestampLtz : TypeKind.TimestampTz, FracDigits = frac };
                }
                return new DataType { Kind = TypeKind.Timestamp, FracDigits = frac };
            }
            case "INTERVAL":
                if (Accept("DAY")) { if (AcceptSym("(")) { IntLit(); ExpectSym(")"); } Expect("TO"); Expect("SECOND"); if (AcceptSym("(")) { IntLit(); ExpectSym(")"); } return new DataType { Kind = TypeKind.IntervalDS }; }
                Expect("YEAR"); if (AcceptSym("(")) { IntLit(); ExpectSym(")"); } Expect("TO"); Expect("MONTH");
                return new DataType { Kind = TypeKind.IntervalYM };
            case "BOOLEAN": case "BOOL": return DataType.Boolean;
            case "JSON": return DataType.Json;
            case "ROWID": case "UROWID": return DataType.Rowid;
            case "VECTOR":
            {
                int? dims = null; string fmt = null; bool sparse = false;
                if (AcceptSym("("))
                {
                    if (!AcceptSym("*")) dims = IntLit();
                    if (AcceptSym(","))
                    {
                        if (!AcceptSym("*"))
                        {
                            fmt = Cur.Text; Next();
                            if (fmt is not ("FLOAT32" or "FLOAT64" or "INT8" or "BINARY")) throw At(Ora.E(51801, "Vector format is not valid."));
                        }
                        if (AcceptSym(","))
                        {
                            if (Accept("SPARSE")) sparse = true; else Expect("DENSE");
                        }
                    }
                    ExpectSym(")");
                    if (dims != null && (dims < 1 || dims > 65535)) throw At(Ora.E(51801, "VECTOR dimension count must be between 1 and 65535."));
                }
                return new DataType { Kind = TypeKind.Vector, VectorDims = dims, VectorFormat = fmt, VectorSparse = sparse };
            }
            case "XMLTYPE": return new DataType { Kind = TypeKind.Clob };
            default:
                throw At(Ora.E(902, "invalid datatype"), _t[_p - 1]);
        }
    }

    int IntLit()
    {
        if (Cur.Kind != TokKind.Number) throw At(Ora.MissingExpression());
        return (int)decimal.Parse(Next().Text, CultureInfo.InvariantCulture);
    }

    int SignedIntLit()
    {
        bool neg = AcceptSym("-");
        var v = IntLit();
        return neg ? -v : v;
    }

    long LongLit()
    {
        bool neg = AcceptSym("-");
        if (Cur.Kind != TokKind.Number) throw At(Ora.MissingExpression());
        var v = (long)decimal.Parse(Next().Text, CultureInfo.InvariantCulture);
        return neg ? -v : v;
    }

    /// <summary>100M / 1G / 500K などのサイズ指定をバイトに。</summary>
    long SizeLit()
    {
        if (Cur.Kind == TokKind.Number)
        {
            var v = decimal.Parse(Next().Text, CultureInfo.InvariantCulture);
            if (Cur.Kind == TokKind.Ident && Cur.Text.Length == 1 && "KMGT".Contains(Cur.Text))
            {
                var u = Next().Text;
                v *= u switch { "K" => 1024m, "M" => 1024m * 1024, "G" => 1024m * 1024 * 1024, _ => 1024m * 1024 * 1024 * 1024 };
            }
            return (long)v;
        }
        // 100M のように数字と単位が一続きに書かれた場合(字句解析上は数値+識別子になる)
        if (Cur.Kind == TokKind.Ident)
        {
            var s = Next().Text;
            if (s == "UNLIMITED") return -1;
        }
        throw At(Ora.MissingExpression());
    }

    string StringLit()
    {
        if (Cur.Kind != TokKind.String) throw At(Ora.MissingExpression());
        return Next().Text;
    }

    List<(string, string)> ParseAnnotations()
    {
        // ANNOTATIONS ( [ADD|DROP] name ['value'], ... )
        var list = new List<(string, string)>();
        ExpectSym("(");
        do
        {
            Accept("ADD"); Accept("DROP"); Accept("REPLACE");
            var name = AnyName();
            string val = Cur.Kind == TokKind.String ? Next().Text : null;
            list.Add((name, val));
        } while (AcceptSym(","));
        ExpectSym(")");
        return list;
    }
}
