using System.Globalization;

namespace OracleSim.Engine;

public sealed partial class Parser
{
    static readonly HashSet<string> AggregateNames = new()
    {
        "COUNT", "SUM", "AVG", "MIN", "MAX", "LISTAGG", "STDDEV", "VARIANCE", "MEDIAN", "JSON_ARRAYAGG", "JSON_OBJECTAGG",
        "COLLECT", "STDDEV_POP", "VAR_POP", "ANY_VALUE", "BOOLEAN_AND", "BOOLEAN_OR", "CHECKSUM"
    };
    static readonly HashSet<string> WindowOnly = new()
    {
        "ROW_NUMBER", "RANK", "DENSE_RANK", "LAG", "LEAD", "FIRST_VALUE", "LAST_VALUE", "NTILE", "PERCENT_RANK", "CUME_DIST", "RATIO_TO_REPORT"
    };

    /// <summary>引数なしで呼べる組み込み関数・疑似列。</summary>
    static readonly HashSet<string> NoArgFuncs = new()
    {
        "SYSDATE", "SYSTIMESTAMP", "CURRENT_DATE", "CURRENT_TIMESTAMP", "LOCALTIMESTAMP", "USER", "UID", "ROWNUM", "LEVEL",
        "SESSIONTIMEZONE", "DBTIMEZONE", "ORA_ROWSCN", "CONNECT_BY_ISLEAF", "CONNECT_BY_ISCYCLE"
    };

    public Expr ParseExpr()
    {
        int s = _p;
        var e = ParseOr();
        if (e.Text == null) e.Text = HeadingText(s, _p);
        if (e.Pos < 0) e.Pos = _t[s].Pos;
        return e;
    }

    Expr Wrap(Expr e, int startTok)
    {
        e.Text ??= HeadingText(startTok, _p);
        if (e.Pos < 0) e.Pos = _t[startTok].Pos;
        return e;
    }

    Expr ParseOr()
    {
        int s = _p;
        var l = ParseAnd();
        while (Is("OR"))
        {
            Next();
            var r = ParseAnd();
            l = Wrap(new BinaryExpr { Op = "OR", Left = l, Right = r }, s);
        }
        return l;
    }

    Expr ParseAnd()
    {
        int s = _p;
        var l = ParseNot();
        while (Is("AND"))
        {
            Next();
            var r = ParseNot();
            l = Wrap(new BinaryExpr { Op = "AND", Left = l, Right = r }, s);
        }
        return l;
    }

    Expr ParseNot()
    {
        int s = _p;
        if (Is("NOT") && !IsAt(1, "EXISTS") || (Is("NOT") && IsAt(1, "EXISTS") && false))
        {
            Next();
            var o = ParseNot();
            return Wrap(new UnaryExpr { Op = "NOT", Operand = o }, s);
        }
        return ParseComparison();
    }

    static readonly HashSet<string> CompOps = new() { "=", "<>", "<", ">", "<=", ">=" };

    Expr ParseComparison()
    {
        int s = _p;
        if (Is("NOT") && IsAt(1, "EXISTS"))
        {
            Next(); Next();
            ExpectSym("(");
            var q = ParseQuery();
            ExpectSym(")");
            return Wrap(new ExistsExpr { Subquery = q, Not = true }, s);
        }
        var l = ParseAdditive();
        while (true)
        {
            if (Cur.Kind == TokKind.Symbol && CompOps.Contains(Cur.Text))
            {
                var op = Next().Text;
                if (Is("ANY") || Is("SOME") || Is("ALL"))
                {
                    bool all = Next().Text == "ALL";
                    ExpectSym("(");
                    var qe = new QuantifiedExpr { Left = l, Op = op, All = all };
                    if (Is("SELECT") || Is("WITH")) qe.Subquery = ParseQuery();
                    else { qe.List = new List<Expr>(); do qe.List.Add(ParseExpr()); while (AcceptSym(",")); }
                    ExpectSym(")");
                    l = Wrap(qe, s);
                    continue;
                }
                var r = ParseAdditive();
                l = Wrap(new BinaryExpr { Op = op, Left = l, Right = r }, s);
                continue;
            }
            if (Is("IS"))
            {
                Next();
                bool not = Accept("NOT");
                if (Accept("NULL")) { l = Wrap(new IsNullExpr { Operand = l, Not = not }, s); continue; }
                if (Accept("TRUE")) { l = Wrap(new IsBoolExpr { Operand = l, Not = not, Value = true }, s); continue; }
                if (Accept("FALSE")) { l = Wrap(new IsBoolExpr { Operand = l, Not = not, Value = false }, s); continue; }
                if (Accept("JSON")) { l = Wrap(new FuncCall { Name = not ? "$IS_NOT_JSON" : "$IS_JSON", Args = { l } }, s); continue; }
                throw At(Ora.MissingKeyword());
            }
            bool neg = false;
            int save = _p;
            if (Is("NOT") && (IsAt(1, "BETWEEN") || IsAt(1, "LIKE") || IsAt(1, "IN"))) { Next(); neg = true; }
            if (Accept("BETWEEN"))
            {
                var lo = ParseAdditive();
                Expect("AND");
                var hi = ParseAdditive();
                l = Wrap(new BetweenExpr { Operand = l, Low = lo, High = hi, Not = neg }, s);
                continue;
            }
            if (Accept("LIKE") || Accept("LIKEC"))
            {
                var pat = ParseAdditive();
                Expr esc = null;
                if (Accept("ESCAPE")) esc = ParseAdditive();
                l = Wrap(new LikeExpr { Operand = l, Pattern = pat, Escape = esc, Not = neg }, s);
                continue;
            }
            if (Accept("IN"))
            {
                ExpectSym("(");
                var ie = new InExpr { Operand = l, Not = neg };
                if (Is("SELECT") || Is("WITH")) ie.Subquery = ParseQuery();
                else { ie.List = new List<Expr>(); do ie.List.Add(ParseExpr()); while (AcceptSym(",")); }
                ExpectSym(")");
                l = Wrap(ie, s);
                continue;
            }
            _p = save;
            return l;
        }
    }

    Expr ParseAdditive()
    {
        int s = _p;
        var l = ParseMul();
        while (IsSym("+") || IsSym("-") || IsSym("||"))
        {
            var op = Next().Text;
            var r = ParseMul();
            l = Wrap(new BinaryExpr { Op = op, Left = l, Right = r }, s);
        }
        return l;
    }

    Expr ParseMul()
    {
        int s = _p;
        var l = ParseUnary();
        while (IsSym("*") || IsSym("/") || IsSym("**"))
        {
            int opPos = Cur.Pos;
            var op = Next().Text;
            var r = ParseUnary();
            l = Wrap(new BinaryExpr { Op = op, Left = l, Right = r, OpPos = opPos }, s);
        }
        return l;
    }

    Expr ParseUnary()
    {
        int s = _p;
        if (IsSym("-") || IsSym("+"))
        {
            var op = Next().Text;
            var o = ParseUnary();
            if (op == "-" && o is Literal lit && lit.Value is decimal d) return Wrap(new Literal { Value = -d, Type = DataType.Number }, s);
            if (op == "-" && o is Literal lit2 && lit2.Value is double db) return Wrap(new Literal { Value = -db, Type = DataType.BinaryDouble }, s);
            return Wrap(new UnaryExpr { Op = op, Operand = o }, s);
        }
        if (Is("PRIOR"))
        {
            Next();
            var o = ParseUnary();
            return Wrap(new UnaryExpr { Op = "PRIOR", Operand = o }, s);
        }
        if (Is("CONNECT_BY_ROOT"))
        {
            Next();
            var o = ParseUnary();
            return Wrap(new UnaryExpr { Op = "CONNECT_BY_ROOT", Operand = o }, s);
        }
        return ParsePostfix();
    }

    Expr ParsePostfix()
    {
        int s = _p;
        var e = ParsePrimary();
        // 日付 AT TIME ZONE など(簡略)
        if (Is("AT") && IsAt(1, "TIME"))
        {
            Next(); Next(); Expect("ZONE");
            var tz = ParsePrimary();
            e = Wrap(new FuncCall { Name = "$AT_TIME_ZONE", Args = { e, tz } }, s);
        }
        return e;
    }

    public Expr ParsePrimary()
    {
        int s = _p;
        var t = Cur;
        switch (t.Kind)
        {
            case TokKind.Number:
            {
                Next();
                if (t.Suffix == "D") return Wrap(new Literal { Value = double.Parse(t.Text, CultureInfo.InvariantCulture), Type = DataType.BinaryDouble }, s);
                if (t.Suffix == "F") return Wrap(new Literal { Value = (double)float.Parse(t.Text, CultureInfo.InvariantCulture), Type = new DataType { Kind = TypeKind.BinaryFloat } }, s);
                decimal d;
                if (!decimal.TryParse(t.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out d))
                    return Wrap(new Literal { Value = double.Parse(t.Text, CultureInfo.InvariantCulture), Type = DataType.BinaryDouble }, s);
                return Wrap(new Literal { Value = d, Type = DataType.Number }, s);
            }
            case TokKind.String:
                Next();
                return Wrap(new Literal { Value = Val.Norm(t.Text), Type = new DataType { Kind = TypeKind.Char, Length = Math.Max(1, Val.ByteLen(t.Text)) } }, s);
            case TokKind.BindVar:
            {
                Next();
                var bname = t.Text;
                // :NEW.col / :OLD.col(トリガー)
                while (IsSym(".") && PeekTok().Kind is TokKind.Ident or TokKind.QuotedIdent) { Next(); bname += "." + Next().Text; }
                return Wrap(new BindExpr { Name = bname }, s);
            }
            case TokKind.Symbol:
                if (t.IsSym("("))
                {
                    Next();
                    if (Is("SELECT") || Is("WITH"))
                    {
                        var q = ParseQuery();
                        ExpectSym(")");
                        return Wrap(new SubqueryExpr { Query = q }, s);
                    }
                    var first = ParseExpr();
                    if (AcceptSym(","))
                    {
                        var tup = new TupleExpr();
                        tup.Items.Add(first);
                        do tup.Items.Add(ParseExpr()); while (AcceptSym(","));
                        ExpectSym(")");
                        return Wrap(tup, s);
                    }
                    ExpectSym(")");
                    // 括弧付きの式は見出しに括弧も含む
                    var copy = first;
                    copy.Text = HeadingText(s, _p);
                    return copy;
                }
                if (t.IsSym("[")) // ベクトルリテラルの便宜(JSON 風 [1,2,3])
                {
                    throw At(Ora.MissingExpression());
                }
                throw At(Ora.MissingExpression());
            case TokKind.QuotedIdent:
            case TokKind.Ident:
                return ParseIdentPrimary(s);
            default:
                throw At(Ora.MissingExpression());
        }
    }

    Expr ParseIdentPrimary(int s)
    {
        var t = Cur;
        if (t.Kind == TokKind.Ident)
        {
            switch (t.Text)
            {
                case "NULL": Next(); return Wrap(new Literal { Value = null, Type = DataType.Unknown }, s);
                case "TRUE": Next(); return Wrap(new Literal { Value = true, Type = DataType.Boolean }, s);
                case "FALSE": Next(); return Wrap(new Literal { Value = false, Type = DataType.Boolean }, s);
                case "DATE" when PeekTok().Kind == TokKind.String:
                {
                    Next();
                    var lit = Next();
                    DateTime d;
                    try { d = DateFmt.Parse(lit.Text, lit.Text.Contains(':') ? "YYYY-MM-DD HH24:MI:SS" : "YYYY-MM-DD"); }
                    catch (OracleException) { throw At(Ora.E(1841, "(full) year must be between -4713 and +9999, and not be 0"), lit); }
                    return Wrap(new Literal { Value = d, Type = DataType.Date }, s);
                }
                case "TIMESTAMP" when PeekTok().Kind == TokKind.String:
                {
                    Next();
                    var lit = Next();
                    var txt = lit.Text.Trim();
                    TimeSpan? off = null;
                    var m = System.Text.RegularExpressions.Regex.Match(txt, @"\s*([+-]\d{1,2}:\d{2})$");
                    if (m.Success) { off = TimeSpan.Parse(m.Groups[1].Value.TrimStart('+'), CultureInfo.InvariantCulture); if (m.Groups[1].Value.StartsWith("-")) off = -TimeSpan.Parse(m.Groups[1].Value.Substring(1)); txt = txt.Substring(0, m.Index); }
                    var fmt = txt.Contains('.') ? "YYYY-MM-DD HH24:MI:SS.FF" : txt.Contains(':') ? "YYYY-MM-DD HH24:MI:SS" : "YYYY-MM-DD";
                    var d = DateFmt.Parse(txt, fmt);
                    return Wrap(new Literal { Value = new OraTimestamp(d, off), Type = off != null ? DataType.TimestampTz : DataType.Timestamp }, s);
                }
                case "INTERVAL" when PeekTok().Kind == TokKind.String:
                {
                    Next();
                    var lit = new Literal { Value = Next().Text, Type = DataType.Varchar };
                    var unit = Next().Text;
                    if (AcceptSym("(")) { IntLit(); ExpectSym(")"); }
                    string to = null;
                    if (Accept("TO")) { to = Next().Text; if (AcceptSym("(")) { IntLit(); ExpectSym(")"); } }
                    return Wrap(new IntervalExpr { Value = lit, Unit = unit, ToUnit = to }, s);
                }
                case "CASE": return ParseCase(s);
                case "CAST":
                {
                    Next(); ExpectSym("(");
                    var e = ParseExpr();
                    Expect("AS");
                    var dt = ParseDataType();
                    ExpectSym(")");
                    return Wrap(new CastExpr { Operand = e, Type = dt }, s);
                }
                case "EXISTS":
                {
                    Next(); ExpectSym("(");
                    var q = ParseQuery();
                    ExpectSym(")");
                    return Wrap(new ExistsExpr { Subquery = q }, s);
                }
                case "JSON" when PeekTok().IsSym("{"):
                    return ParseJsonConstructor(s);
                case "JSON" when PeekTok().IsSym("["):
                    return ParseJsonArrayConstructor(s);
            }
            if (Reserved.Contains(t.Text) && !NoArgFuncs.Contains(t.Text) && t.Text is not ("ROWID" or "USER" or "UID" or "LEVEL" or "SYSDATE" or "ROWNUM"))
                throw At(Ora.MissingExpression());
        }

        // 識別子の連鎖 a.b.c
        var parts = new List<string> { t.Kind == TokKind.QuotedIdent ? t.Text : t.Text };
        Next();
        while (IsSym(".") && (PeekTok().Kind is TokKind.Ident or TokKind.QuotedIdent || PeekTok().IsSym("*")))
        {
            if (PeekTok().IsSym("*"))
            {
                // t.* (選択リスト内のみ)
                Next(); Next();
                return Wrap(new StarExpr { Qualifier = parts[^1] }, s);
            }
            Next();
            parts.Add(Next().Text);
        }
        // カーソル属性 c%FOUND / SQL%ROWCOUNT(PL/SQL)
        if (_plsqlMode && IsSym("%") && PeekTok().Kind == TokKind.Ident && PeekTok().Text is "FOUND" or "NOTFOUND" or "ROWCOUNT" or "ISOPEN")
        {
            Next();
            parts.Add("%" + Next().Text);
            return Wrap(new ColumnRef { Parts = parts }, s);
        }
        if (IsSym("(") && !(parts.Count == 1 && t.Kind == TokKind.QuotedIdent))
        {
            return ParseFunctionCall(parts, s);
        }
        return Wrap(new ColumnRef { Parts = parts }, s);
    }

    Expr ParseCase(int s)
    {
        Next();
        var ce = new CaseExpr();
        if (!Is("WHEN")) ce.Operand = ParseExpr();
        if (!Is("WHEN")) throw At(Ora.MissingKeyword());
        while (Accept("WHEN"))
        {
            var w = ParseExpr();
            Expect("THEN");
            var th = ParseExpr();
            ce.Whens.Add((w, th));
        }
        if (Accept("ELSE")) ce.Else = ParseExpr();
        Expect("END");
        return Wrap(ce, s);
    }

    Expr ParseJsonConstructor(int s)
    {
        // JSON { 'k' : v, ... } (23ai の JSON コンストラクタ)
        Next(); ExpectSym("{");
        var fc = new FuncCall { Name = "JSON_OBJECT", NamedArgs = new() };
        if (!IsSym("}"))
        {
            do
            {
                string key;
                if (Cur.Kind == TokKind.String) key = Next().Text;
                else key = AnyName();
                if (!AcceptSym(":")) Expect("VALUE");
                Expr v = IsSym("{") ? ParseNestedJson() : ParseExpr();
                fc.NamedArgs.Add((key, v));
            } while (AcceptSym(","));
        }
        ExpectSym("}");
        return Wrap(fc, s);
    }

    Expr ParseNestedJson()
    {
        int s = _p;
        // JSON { ... } の中の { ... }
        var fc = new FuncCall { Name = "JSON_OBJECT", NamedArgs = new() };
        ExpectSym("{");
        if (!IsSym("}"))
        {
            do
            {
                string key = Cur.Kind == TokKind.String ? Next().Text : AnyName();
                if (!AcceptSym(":")) Expect("VALUE");
                Expr v = IsSym("{") ? ParseNestedJson() : ParseExpr();
                fc.NamedArgs.Add((key, v));
            } while (AcceptSym(","));
        }
        ExpectSym("}");
        return Wrap(fc, s);
    }

    Expr ParseJsonArrayConstructor(int s)
    {
        Next(); ExpectSym("[");
        var fc = new FuncCall { Name = "JSON_ARRAY" };
        if (!IsSym("]")) do fc.Args.Add(ParseExpr()); while (AcceptSym(","));
        ExpectSym("]");
        return Wrap(fc, s);
    }

    Expr ParseFunctionCall(List<string> parts, int s)
    {
        var fc = new FuncCall { Name = parts[^1], Schema = parts.Count > 1 ? string.Join(".", parts.Take(parts.Count - 1)) : null };
        ExpectSym("(");
        var name = fc.Name;
        if (fc.Schema == null)
        {
            switch (name)
            {
                case "EXTRACT":
                {
                    fc.Keyword = Next().Text; // YEAR/MONTH/DAY/HOUR...
                    Expect("FROM");
                    fc.Args.Add(ParseExpr());
                    ExpectSym(")");
                    return Wrap(fc, s);
                }
                case "TRIM":
                {
                    if (Is("LEADING") || Is("TRAILING") || Is("BOTH"))
                    {
                        fc.Keyword = Next().Text;
                        if (!Is("FROM")) fc.Args.Add(ParseExpr()); else fc.Args.Add(new Literal { Value = " " });
                        Expect("FROM");
                        fc.Args.Add(ParseExpr());
                    }
                    else
                    {
                        var a = ParseExpr();
                        if (Accept("FROM")) { fc.Keyword = "BOTH"; fc.Args.Add(a); fc.Args.Add(ParseExpr()); }
                        else fc.Args.Add(a);
                    }
                    ExpectSym(")");
                    return Wrap(fc, s);
                }
                case "JSON_OBJECT":
                {
                    fc.NamedArgs = new();
                    if (!IsSym(")"))
                    {
                        do
                        {
                            Accept("KEY");
                            string key;
                            if (Cur.Kind == TokKind.String) key = Next().Text; else key = AnyName();
                            if (!AcceptSym(":")) Expect("VALUE");
                            var v = ParseExpr();
                            if (Accept("FORMAT")) Expect("JSON");
                            fc.NamedArgs.Add((key, v));
                        } while (AcceptSym(","));
                    }
                    SkipJsonClauses(fc);
                    ExpectSym(")");
                    return Wrap(fc, s);
                }
                case "JSON_VALUE": case "JSON_QUERY": case "JSON_EXISTS": case "JSON_SERIALIZE":
                {
                    fc.Args.Add(ParseExpr());
                    if (AcceptSym(",")) fc.Args.Add(ParseExpr());
                    SkipJsonClauses(fc);
                    ExpectSym(")");
                    return Wrap(fc, s);
                }
                case "VECTOR_DISTANCE":
                {
                    fc.Args.Add(ParseExpr());
                    ExpectSym(",");
                    fc.Args.Add(ParseExpr());
                    if (AcceptSym(",")) fc.Keyword = Next().Text;
                    ExpectSym(")");
                    return Wrap(fc, s);
                }
                case "VECTOR_EMBEDDING":
                {
                    var model = AnyName();
                    Expect("USING");
                    var arg = ParseExpr();
                    if (Accept("AS")) AnyName();
                    ExpectSym(")");
                    fc.Args.Add(new Literal { Value = model });
                    fc.Args.Add(arg);
                    return Wrap(fc, s);
                }
                case "TO_VECTOR": case "VECTOR":
                {
                    fc.Name = "TO_VECTOR";
                    fc.Args.Add(ParseExpr());
                    if (AcceptSym(","))
                    {
                        if (AcceptSym("*")) fc.Args.Add(new Literal { Value = null }); else fc.Args.Add(ParseExpr());
                        if (AcceptSym(",")) { if (AcceptSym("*")) fc.Keyword = null; else fc.Keyword = Next().Text; }
                    }
                    ExpectSym(")");
                    return Wrap(fc, s);
                }
            }
        }
        if (AcceptSym("*"))
        {
            fc.Star = true;
        }
        else if (!IsSym(")"))
        {
            if (Accept("DISTINCT") || Accept("UNIQUE")) fc.Distinct = true;
            else Accept("ALL");
            do
            {
                // 名前付き引数 p => v
                if (Cur.Kind is TokKind.Ident && PeekTok().IsSym("=>"))
                {
                    fc.NamedArgs ??= new();
                    var key = Next().Text; Next();
                    fc.NamedArgs.Add((key, ParseExpr()));
                    continue;
                }
                var arg = ParseExpr();
                if (Accept("DEFAULT")) { ParseExpr(); Expect("ON"); Expect("CONVERSION"); Expect("ERROR"); }
                fc.Args.Add(arg);
            } while (AcceptSym(","));
            if (name == "LISTAGG" && Accept("ON")) { Expect("OVERFLOW"); while (!IsSym(")")) Next(); }
        }
        ExpectSym(")");
        if (Accept("WITHIN"))
        {
            Expect("GROUP"); ExpectSym("("); Expect("ORDER"); Expect("BY");
            fc.WithinGroup = ParseOrderItems();
            ExpectSym(")");
        }
        if (Is("OVER"))
        {
            Next();
            fc.Over = ParseOver();
        }
        fc.IsAggregate = fc.Schema == null && AggregateNames.Contains(name) && fc.Over == null;
        if (fc.Schema == null && WindowOnly.Contains(name) && fc.Over == null)
            throw At(Ora.E(30484, "missing window specification for this function"));
        return Wrap(fc, s);
    }

    void SkipJsonClauses(FuncCall fc)
    {
        // RETURNING 型 / ERROR ON ERROR / PRETTY / ABSENT ON NULL など
        while (!IsSym(")") && !AtEnd)
        {
            if (Accept("RETURNING")) { fc.Returning = ParseDataType(); continue; }
            if (Accept("PRETTY")) { fc.Keyword = "PRETTY"; continue; }
            if (Accept("ABSENT")) { Expect("ON"); Expect("NULL"); fc.Keyword = "ABSENT"; continue; }
            Next();
        }
    }

    OverClause ParseOver()
    {
        var oc = new OverClause();
        ExpectSym("(");
        if (Accept("PARTITION"))
        {
            Expect("BY");
            do oc.PartitionBy.Add(ParseExpr()); while (AcceptSym(","));
        }
        if (Accept("ORDER"))
        {
            Expect("BY");
            oc.OrderBy = ParseOrderItems();
        }
        if (Is("ROWS") || Is("RANGE"))
        {
            oc.HasWindow = true;
            int depth = 0;
            while (!(depth == 0 && IsSym(")")))
            {
                if (IsSym("(")) depth++;
                if (IsSym(")")) depth--;
                Next();
            }
        }
        ExpectSym(")");
        return oc;
    }

    List<OrderItem> ParseOrderItems()
    {
        var list = new List<OrderItem>();
        do
        {
            var oi = new OrderItem { Expr = ParseExpr() };
            if (Accept("DESC")) oi.Desc = true; else Accept("ASC");
            if (Accept("NULLS"))
            {
                if (Accept("FIRST")) oi.NullsFirst = true;
                else { Expect("LAST"); oi.NullsFirst = false; }
            }
            list.Add(oi);
        } while (AcceptSym(","));
        return list;
    }
}
