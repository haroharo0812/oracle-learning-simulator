using System.Text;
using System.Text.RegularExpressions;

namespace OracleSim.Engine;

/// <summary>SQL 実行エンジン(式の評価)。</summary>
public sealed partial class Executor
{
    public DbServer Server { get; }
    public Session Session { get; }

    public Executor(Session s)
    {
        Session = s;
        Server = s.Server;
    }

    // ===================== 式の評価 =====================
    public object Eval(Expr e, Scope sc)
    {
        switch (e)
        {
            case Literal l: return l.Value;
            case ColumnRef cr: return ResolveColumn(cr, sc);
            case BindExpr b: return ResolveBind(b.Name, sc);
            case UnaryExpr u: return EvalUnary(u, sc);
            case BinaryExpr b: return EvalBinary(b, sc);
            case IsNullExpr n:
            {
                var v = Eval(n.Operand, sc);
                bool isNull = Val.IsNull(v);
                return n.Not ? !isNull : isNull;
            }
            case IsBoolExpr ib:
            {
                var v = Val.ToBool(Eval(ib.Operand, sc));
                bool r = v == ib.Value;
                return ib.Not ? !r : r;
            }
            case BetweenExpr bt:
            {
                var v = Eval(bt.Operand, sc);
                var lo = Eval(bt.Low, sc);
                var hi = Eval(bt.High, sc);
                var r = And(Cmp(">=", v, lo), Cmp("<=", v, hi));
                return bt.Not ? Not(r) : r;
            }
            case LikeExpr lk:
            {
                var v = Eval(lk.Operand, sc);
                var p = Eval(lk.Pattern, sc);
                if (Val.IsNull(v) || Val.IsNull(p)) return null;
                char? esc = null;
                if (lk.Escape != null)
                {
                    var es = Val.ToStr(Eval(lk.Escape, sc), Session);
                    if (es == null || es.Length != 1) throw Ora.E(1425, "escape character must be character string of length 1");
                    esc = es[0];
                }
                bool m = LikeMatch(Val.ToStr(v, Session), Val.ToStr(p, Session), esc);
                return lk.Not ? !m : m;
            }
            case InExpr ie: return EvalIn(ie, sc);
            case ExistsExpr ex:
            {
                var rs = RunQuery(ex.Subquery, sc, 1);
                bool any = rs.Rows.Count > 0;
                return ex.Not ? !any : any;
            }
            case QuantifiedExpr q: return EvalQuantified(q, sc);
            case SubqueryExpr sq:
            {
                var rs = RunQuery(sq.Query, sc, 2);
                if (rs.Names.Count > 1 && !(sq.Query is SelectQuery)) throw Ora.E(913, "too many values");
                if (rs.Rows.Count == 0) return null;
                if (rs.Rows.Count > 1) throw Ora.E(1427, "single-row subquery returns more than one row");
                if (rs.Names.Count > 1) throw Ora.E(913, "too many values");
                return rs.Rows[0][0];
            }
            case CaseExpr c:
            {
                if (c.Operand != null)
                {
                    var v = Eval(c.Operand, sc);
                    foreach (var (w, t) in c.Whens)
                        if (Val.Equal(v, Eval(w, sc), Session)) return Eval(t, sc);
                }
                else
                {
                    foreach (var (w, t) in c.Whens)
                        if (Val.ToBool(Eval(w, sc)) == true) return Eval(t, sc);
                }
                return c.Else != null ? Eval(c.Else, sc) : null;
            }
            case CastExpr ce:
            {
                var v = Eval(ce.Operand, sc);
                return Val.Coerce(v, ce.Type, Session, null, null, null);
            }
            case IntervalExpr iv:
            {
                var s = Val.ToStr(Eval(iv.Value, sc), Session);
                return MakeInterval(s, iv.Unit, iv.ToUnit);
            }
            case FuncCall f: return EvalFunc(f, sc);
            case TupleExpr t: return t.Items.Select(i => Eval(i, sc)).ToArray();
            case StarExpr: throw Ora.MissingExpression();
            default: throw Ora.E(600, "internal error: unknown expression " + e.GetType().Name);
        }
    }

    public static bool? Not(object v)
    {
        var b = v as bool?;
        if (v == null) return null;
        return !(bool)v;
    }

    public static object And(object a, object b)
    {
        var x = a == null ? (bool?)null : Val.ToBool(a);
        var y = b == null ? (bool?)null : Val.ToBool(b);
        if (x == false || y == false) return false;
        if (x == null || y == null) return null;
        return true;
    }

    public static object Or(object a, object b)
    {
        var x = a == null ? (bool?)null : Val.ToBool(a);
        var y = b == null ? (bool?)null : Val.ToBool(b);
        if (x == true || y == true) return true;
        if (x == null || y == null) return null;
        return false;
    }

    object EvalUnary(UnaryExpr u, Scope sc)
    {
        switch (u.Op)
        {
            case "NOT":
            {
                var v = Eval(u.Operand, sc);
                return v == null ? null : !Val.ToBool(v);
            }
            case "-":
            {
                var v = Eval(u.Operand, sc);
                if (Val.IsNull(v)) return null;
                if (v is double d) return -d;
                return -Val.ToDecimal(v);
            }
            case "+": return Eval(u.Operand, sc);
            case "PRIOR":
                if (sc.Prior == null) return null;
                return Eval(u.Operand, sc.Prior);
            case "CONNECT_BY_ROOT":
                return Eval(u.Operand, sc.Root ?? sc);
        }
        throw Ora.MissingExpression();
    }

    public object Cmp(string op, object a, object b)
    {
        a = Val.Norm(a); b = Val.Norm(b);
        if (a == null || b == null) return null;
        if (a is object[] ta && b is object[] tb)
        {
            if (ta.Length != tb.Length) throw Ora.E(920, "invalid relational operator");
            if (op == "=") { object r = true; for (int i = 0; i < ta.Length; i++) r = And(r, Cmp("=", ta[i], tb[i])); return r; }
            if (op == "<>") { object r = false; for (int i = 0; i < ta.Length; i++) r = Or(r, Cmp("<>", ta[i], tb[i])); return r; }
            throw Ora.E(920, "invalid relational operator");
        }
        if (a is bool && !(b is bool)) b = Val.ToBool(b);
        if (b is bool && !(a is bool)) a = Val.ToBool(a);
        if ((a is OraJson || b is OraJson) && op is "=" or "<>")
            throw Ora.E(40796, "invalid comparison operation involving JSON type value");
        int c = Val.Compare(a, b, Session);
        return op switch
        {
            "=" => c == 0,
            "<>" => c != 0,
            "<" => c < 0,
            ">" => c > 0,
            "<=" => c <= 0,
            ">=" => c >= 0,
            _ => throw Ora.E(920, "invalid relational operator")
        };
    }

    object EvalBinary(BinaryExpr b, Scope sc)
    {
        switch (b.Op)
        {
            case "AND":
            {
                var l = Eval(b.Left, sc);
                if (l is bool lb && !lb) return false;
                return And(l, Eval(b.Right, sc));
            }
            case "OR":
            {
                var l = Eval(b.Left, sc);
                if (l is bool lb && lb) return true;
                return Or(l, Eval(b.Right, sc));
            }
            case "=": case "<>": case "<": case ">": case "<=": case ">=":
                return Cmp(b.Op, Eval(b.Left, sc), Eval(b.Right, sc));
            case "||":
            {
                var l = Eval(b.Left, sc);
                var r = Eval(b.Right, sc);
                var s = (Val.ToStr(l, Session) ?? "") + (Val.ToStr(r, Session) ?? "");
                return s.Length == 0 ? null : s;
            }
        }
        var x = Val.Norm(Eval(b.Left, sc));
        var y = Val.Norm(Eval(b.Right, sc));
        if (x == null || y == null) return null;
        try { return Arith(b.Op, x, y); }
        catch (OracleException e) when (e.Position < 0)
        {
            e.Position = e.Code == 1476 && b.OpPos >= 0 ? b.OpPos : b.Pos;
            throw;
        }
    }

    public object Arith(string op, object x, object y)
    {
        // 日付演算
        if (Val.IsDateLike(x) || Val.IsDateLike(y))
        {
            if (op == "+" )
            {
                if (Val.IsDateLike(x) && Val.IsDateLike(y)) throw Ora.E(975, "date + date not allowed");
                var d = Val.IsDateLike(x) ? x : y;
                var n = Val.IsDateLike(x) ? y : x;
                return AddToDate(d, n, 1);
            }
            if (op == "-")
            {
                if (Val.IsDateLike(x) && Val.IsDateLike(y))
                {
                    if (x is OraTimestamp || y is OraTimestamp)
                        return new OraInterval(Val.ToDateTime(x) - Val.ToDateTime(y));
                    return (decimal)(Val.ToDateTime(x) - Val.ToDateTime(y)).TotalDays;
                }
                if (Val.IsDateLike(x)) return AddToDate(x, y, -1);
            }
            throw Ora.InconsistentTypes("NUMBER", "DATE");
        }
        if (x is OraInterval || y is OraInterval)
        {
            if (x is OraInterval ix && y is OraInterval iy)
                return new OraInterval(op == "+" ? ix.Value + iy.Value : ix.Value - iy.Value);
            if (x is OraInterval i1 && Val.IsNumber(y) && (op == "*" || op == "/"))
                return new OraInterval(TimeSpan.FromTicks((long)(op == "*" ? i1.Value.Ticks * Val.ToDouble(y) : i1.Value.Ticks / Val.ToDouble(y))));
            throw Ora.InconsistentTypes("INTERVAL", "NUMBER");
        }
        if (x is OraVector || y is OraVector)
        {
            if (x is OraVector va && y is OraVector vb && (op == "+" || op == "-" || op == "*"))
            {
                if (va.Values.Length != vb.Values.Length) throw Ora.E(51808, "vector dimension mismatch");
                var r = new double[va.Values.Length];
                for (int i = 0; i < r.Length; i++) r[i] = op == "+" ? va.Values[i] + vb.Values[i] : op == "-" ? va.Values[i] - vb.Values[i] : va.Values[i] * vb.Values[i];
                return new OraVector(r, va.Format);
            }
            throw Ora.InconsistentTypes("NUMBER", "VECTOR");
        }
        if (x is bool || y is bool) throw Ora.InconsistentTypes("NUMBER", "BOOLEAN");
        if (x is double || y is double)
        {
            double a = Val.ToDouble(x), c = Val.ToDouble(y);
            return op switch
            {
                "+" => a + c, "-" => a - c, "*" => a * c,
                "/" => a / c,
                "**" => Math.Pow(a, c),
                _ => throw Ora.MissingExpression()
            };
        }
        decimal m = Val.ToDecimal(x), n2 = Val.ToDecimal(y);
        try
        {
            switch (op)
            {
                case "+": return m + n2;
                case "-": return m - n2;
                case "*": return m * n2;
                case "/":
                    if (n2 == 0) throw Ora.DivideByZero();
                    return RoundSig(m / n2);
                case "**": return (decimal)Math.Pow((double)m, (double)n2);
            }
        }
        catch (OverflowException) { throw Ora.E(1426, "numeric overflow"); }
        throw Ora.MissingExpression();
    }

    /// <summary>Oracle NUMBER は 38 桁精度。decimal(28 桁)の末尾誤差を丸める。</summary>
    public static decimal RoundSig(decimal d)
    {
        var r = Math.Round(d, 26);
        return r / 1.000000000000000000000000000000m;
    }

    object AddToDate(object d, object n, int sign)
    {
        var dt = Val.ToDateTime(d);
        if (n is OraInterval iv) { var r = sign > 0 ? dt + iv.Value : dt - iv.Value; return d is OraTimestamp ? new OraTimestamp(r) : r; }
        if (n is OraIntervalYM ym) { var r = dt.AddMonths(sign * ym.Months); return d is OraTimestamp ? new OraTimestamp(r) : r; }
        var days = Val.ToDouble(n) * sign;
        var res = dt.AddSeconds(Math.Round(days * 86400));
        return res; // DATE +数値 の結果は DATE
    }

    object MakeInterval(string s, string unit, string toUnit)
    {
        if (s == null) return null;
        s = s.Trim();
        switch (unit)
        {
            case "YEAR":
            {
                if (toUnit == "MONTH")
                {
                    var p = s.Split('-');
                    return new OraIntervalYM(int.Parse(p[0]) * 12 + (p.Length > 1 ? int.Parse(p[1]) : 0));
                }
                return new OraIntervalYM(int.Parse(s) * 12);
            }
            case "MONTH": return new OraIntervalYM(int.Parse(s));
            case "DAY":
                if (toUnit != null && s.Contains(' '))
                {
                    var p = s.Split(' ', 2);
                    var ts = TimeSpan.Parse(p[1], System.Globalization.CultureInfo.InvariantCulture);
                    return new OraInterval(TimeSpan.FromDays(double.Parse(p[0], System.Globalization.CultureInfo.InvariantCulture)) + ts);
                }
                return new OraInterval(TimeSpan.FromDays(double.Parse(s, System.Globalization.CultureInfo.InvariantCulture)));
            case "HOUR": return new OraInterval(TimeSpan.FromHours(double.Parse(s, System.Globalization.CultureInfo.InvariantCulture)));
            case "MINUTE": return new OraInterval(TimeSpan.FromMinutes(double.Parse(s, System.Globalization.CultureInfo.InvariantCulture)));
            case "SECOND": return new OraInterval(TimeSpan.FromSeconds(double.Parse(s, System.Globalization.CultureInfo.InvariantCulture)));
        }
        throw Ora.E(1867, "the interval is invalid");
    }

    object EvalIn(InExpr ie, Scope sc)
    {
        var v = Eval(ie.Operand, sc);
        IEnumerable<object> values;
        if (ie.Subquery != null)
        {
            var rs = RunQuery(ie.Subquery, sc, 0);
            int width = ie.Operand is TupleExpr te ? te.Items.Count : 1;
            if (rs.Names.Count != width) throw Ora.E(width < rs.Names.Count ? 913 : 947, width < rs.Names.Count ? "too many values" : "not enough values");
            values = rs.Rows.Select(r => width == 1 ? r[0] : (object)r);
        }
        else values = ie.List.Select(x => Eval(x, sc));
        object result = false;
        foreach (var item in values)
        {
            var c = Cmp("=", v, item);
            if (c is bool cb && cb) { result = true; break; }
            if (c == null) result = null;
        }
        return ie.Not ? (result == null ? null : (object)!(bool)result) : result;
    }

    object EvalQuantified(QuantifiedExpr q, Scope sc)
    {
        var v = Eval(q.Left, sc);
        IEnumerable<object> values = q.Subquery != null
            ? RunQuery(q.Subquery, sc, 0).Rows.Select(r => r[0])
            : q.List.Select(x => Eval(x, sc));
        object result = q.All ? true : false;
        foreach (var item in values)
        {
            var c = Cmp(q.Op, v, item);
            result = q.All ? And(result, c) : Or(result, c);
        }
        return result;
    }

    public static bool LikeMatch(string s, string pattern, char? esc)
    {
        var sb = new StringBuilder("^");
        for (int i = 0; i < pattern.Length; i++)
        {
            char c = pattern[i];
            if (esc != null && c == esc && i + 1 < pattern.Length)
            {
                sb.Append(Regex.Escape(pattern[++i].ToString()));
                continue;
            }
            if (c == '%') sb.Append(".*");
            else if (c == '_') sb.Append('.');
            else sb.Append(Regex.Escape(c.ToString()));
        }
        sb.Append('$');
        return Regex.IsMatch(s, sb.ToString(), RegexOptions.Singleline);
    }

    // ===================== 列の解決 =====================
    public object ResolveColumn(ColumnRef cr, Scope sc)
    {
        if (TryResolveColumn(cr, sc, out var v)) return v;
        throw InvalidId(cr);
    }

    static OracleException InvalidId(ColumnRef cr)
    {
        var name = string.Join(".", cr.Parts.Select(p => "\"" + p + "\""));
        var e = new OracleException(904, $"{name}: invalid identifier");
        e.Position = cr.Pos;
        return e;
    }

    public bool TryResolveColumn(ColumnRef cr, Scope sc, out object value)
    {
        var parts = cr.Parts;
        // 1) 現在スコープ → 親スコープ(相関副問合せ)
        for (var s = sc; s != null; s = s.Parent)
        {
            if (TryResolveInScope(parts, s, out value)) return true;
        }
        // 2) 疑似列・引数なし関数
        if (parts.Count == 1)
        {
            switch (parts[0])
            {
                case "ROWNUM": value = (decimal)sc.Rownum; return true;
                case "LEVEL": value = (decimal)(FindLevelScope(sc)?.Level ?? 0); return true;
                case "SYSDATE": value = TruncSeconds(Server.Now()); return true;
                case "SYSTIMESTAMP": case "CURRENT_TIMESTAMP":
                    value = new OraTimestamp(Server.Now(), TimeZoneInfo.Local.GetUtcOffset(Server.Now())); return true;
                case "LOCALTIMESTAMP": value = new OraTimestamp(Server.Now()); return true;
                case "CURRENT_DATE": value = TruncSeconds(Server.Now()); return true;
                case "USER": value = Session.UserName; return true;
                case "UID": value = (decimal)(Session.Container.FindUser(Session.UserName)?.UserId ?? 0); return true;
                case "SESSIONTIMEZONE": case "DBTIMEZONE":
                {
                    var o = TimeZoneInfo.Local.GetUtcOffset(Server.Now());
                    value = parts[0] == "DBTIMEZONE" ? "+00:00" : $"{(o < TimeSpan.Zero ? "-" : "+")}{Math.Abs(o.Hours):D2}:{Math.Abs(o.Minutes):D2}";
                    return true;
                }
                case "CONNECT_BY_ISLEAF": value = (decimal)((FindLevelScope(sc)?.IsLeaf ?? false) ? 1 : 0); return true;
                case "CONNECT_BY_ISCYCLE": value = 0m; return true;
                case "ROWID":
                {
                    var r = sc.RowRefs?.FirstOrDefault(x => x != null);
                    var src = sc.Sources.FirstOrDefault(x => x.Table != null);
                    if (r == null || src == null) throw Ora.E(1446, "cannot select ROWID from, or sample, a view with DISTINCT, GROUP BY, etc.");
                    value = MakeRowid(src.Table, r); return true;
                }
                case "ORA_ROWSCN":
                {
                    var r = sc.RowRefs?.FirstOrDefault(x => x != null);
                    value = r?.Latest != null ? (decimal)r.Latest.Scn : null; return true;
                }
            }
        }
        // 3) 順序 seq.NEXTVAL / seq.CURRVAL
        if (parts.Count >= 2 && (parts[^1] == "NEXTVAL" || parts[^1] == "CURRVAL"))
        {
            value = SequenceValue(parts.Count == 3 ? parts[0] : null, parts[^2], parts[^1] == "NEXTVAL", sc.Ctx);
            return true;
        }
        // 4) PL/SQL 変数
        if (sc.Ctx.Plsql != null && sc.Ctx.Plsql.TryGet(parts, out value)) return true;
        // 5) 括弧なしで呼べるパッケージ関数(DBMS_FLASHBACK.GET_SYSTEM_CHANGE_NUMBER など)
        if (parts.Count == 2 && IsNoArgPackageFunc(parts[0], parts[1]))
        {
            value = EvalPackageFunc(new FuncCall { Schema = parts[0], Name = parts[1] }, sc);
            return true;
        }
        // 5) 引数なしのユーザー定義関数
        if (parts.Count <= 2)
        {
            var fn = FindPlsqlUnit(parts.Count == 2 ? parts[0] : null, parts[^1], "FUNCTION");
            if (fn != null)
            {
                value = CallUserFunction(fn, new List<object>(), sc);
                return true;
            }
        }
        value = null;
        return false;
    }

    public static bool IsNoArgPackageFunc(string pkg, string name) => $"{pkg}.{name}" is
        "DBMS_FLASHBACK.GET_SYSTEM_CHANGE_NUMBER" or "DBMS_RANDOM.VALUE" or "DBMS_UTILITY.GET_TIME" or "DBMS_RANDOM.RANDOM";

    static Scope FindLevelScope(Scope sc)
    {
        for (var s = sc; s != null; s = s.Parent) if (s.Level > 0) return s;
        return null;
    }

    static DateTime TruncSeconds(DateTime d) => new(d.Year, d.Month, d.Day, d.Hour, d.Minute, d.Second);

    bool TryResolveInScope(List<string> parts, Scope s, out object value)
    {
        value = null;
        if (s.Sources.Count == 0) return false;
        if (parts.Count == 1)
        {
            var name = parts[0];
            int found = -1; string foundIn = null; int hits = 0;
            foreach (var src in s.Sources)
            {
                int i = src.Columns.IndexOf(name);
                if (i < 0) continue;
                if (src.UsingColumns != null && src.UsingColumns.Contains(name) && found >= 0) continue; // USING 列は 1 つにまとめる
                hits++;
                if (hits == 1) { found = src.Offset + i; foundIn = src.Alias; }
                else
                {
                    var e = new OracleException(918, $"column ambiguously specified - appears in {foundIn} and {src.Alias}");
                    throw e;
                }
            }
            if (found >= 0) { value = found < s.Values.Length ? s.Values[found] : null; return true; }
            return false;
        }
        // alias.col / schema.table.col
        if (parts.Count >= 2)
        {
            SourceInfo src = null;
            int colIdx = -1;
            if (parts.Count >= 3)
            {
                src = s.Sources.FirstOrDefault(x => x.Alias == parts[^2] && (x.Schema == parts[^3]));
                if (src != null) colIdx = src.Columns.IndexOf(parts[^1]);
            }
            if (src == null)
            {
                src = s.Sources.FirstOrDefault(x => x.Alias == parts[0]);
                if (src != null)
                {
                    colIdx = src.Columns.IndexOf(parts[1]);
                    if (colIdx >= 0 && parts.Count > 2)
                    {
                        // alias.jsoncol.field のドット記法
                        value = JsonDot(s.Values[src.Offset + colIdx], parts.Skip(2).ToList());
                        return true;
                    }
                }
            }
            if (src != null && colIdx >= 0)
            {
                value = s.Values[src.Offset + colIdx];
                return true;
            }
            if (src != null && colIdx < 0 && parts.Count == 2) return false;
            // JSON 列のドット記法 col.field(表別名なし)
            foreach (var sr in s.Sources)
            {
                int i = sr.Columns.IndexOf(parts[0]);
                if (i >= 0 && sr.Types[i].Kind == TypeKind.Json)
                {
                    value = JsonDot(s.Values[sr.Offset + i], parts.Skip(1).ToList());
                    return true;
                }
            }
        }
        return false;
    }

    object JsonDot(object json, List<string> path)
    {
        if (json == null) return null;
        var node = JsonUtil.ParseNode(json is OraJson j ? j.Text : Val.ToStr(json));
        foreach (var p in path)
        {
            if (node is System.Text.Json.Nodes.JsonObject o)
            {
                var hit = o.FirstOrDefault(kv => kv.Key.Equals(p, StringComparison.OrdinalIgnoreCase));
                node = hit.Key == null ? null : hit.Value;
            }
            else return null;
        }
        if (node == null) return null;
        if (node is System.Text.Json.Nodes.JsonValue) return JsonUtil.ToScalar(node) is var sv && sv is string str ? str : JsonUtil.ToScalar(node);
        return new OraJson(JsonUtil.ToText(node));
    }

    object ResolveBind(string name, Scope sc)
    {
        var ctx = sc.Ctx;
        if (ctx.TriggerRows != null)
        {
            var key = name.ToUpperInvariant();
            if (ctx.TriggerRows.TryGetValue(key, out var tv)) return tv;
        }
        if (ctx.Plsql != null && ctx.Plsql.TryGet(new List<string> { ":" + name }, out var pv)) return pv;
        if (Session.BindVars.TryGetValue(name, out var v)) return v;
        throw Ora.E(1008, "value for bind variable placeholder \"" + name + "\" is not set");
    }

    public static string MakeRowid(Table t, Row r)
    {
        // OOOOOO FFF BBBBBB RRR の 18 文字(Base64)
        const string b64 = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
        string Enc(long v, int len)
        {
            var c = new char[len];
            for (int i = len - 1; i >= 0; i--) { c[i] = b64[(int)(v & 63)]; v >>= 6; }
            return new string(c);
        }
        int file = t.Tablespace == "SYSTEM" ? 1 : 12;
        return Enc(t.DataObjectId, 6) + Enc(file, 3) + Enc(131 + r.Block, 6) + Enc((r.Id - 1) % t.RowsPerBlock, 3);
    }
}

/// <summary>INTERVAL YEAR TO MONTH。</summary>
public sealed record OraIntervalYM(int Months)
{
    public override string ToString() => $"{(Months < 0 ? "-" : "+")}{Math.Abs(Months) / 12:D2}-{Math.Abs(Months) % 12:D2}";
}
