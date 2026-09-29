namespace OracleSim.Engine;

/// <summary>問い合わせ(SELECT)の実行。</summary>
public sealed partial class Executor
{
    sealed class RowItem
    {
        public object[] Values;
        public Row[] Refs;
    }

    ExecContext _ctx;
    public ExecContext Ctx => _ctx ??= new ExecContext(Session);
    public void SetContext(ExecContext c) => _ctx = c;

    /// <summary>問い合わせを実行して結果セットを返す。parent は相関副問合せ用の外側スコープ。</summary>
    public ResultSet RunQuery(QueryExpr q, Scope parent, int limitHint = 0)
    {
        var ctx = parent?.Ctx ?? Ctx;
        if (++ctx.Depth > 60) { ctx.Depth--; throw Ora.E(1706, "user function result value was too large"); }
        try
        {
            foreach (var cte in q.With) ctx.CteDefs[cte.Name] = (cte.Columns, cte.Query);
            ResultSet rs = q switch
            {
                SelectQuery sq => RunSelect(sq, parent, ctx),
                SetQuery st => RunSet(st, parent, ctx),
                ValuesQuery vq => RunValues(vq, parent, ctx),
                _ => throw Ora.InvalidSql()
            };
            if (q is not SelectQuery)
            {
                if (q.OrderBy.Count > 0) rs = OrderResultByPosition(rs, q.OrderBy, parent, ctx);
                if (q.Fetch != null) rs = ApplyFetch(rs, q.Fetch, parent, ctx);
            }
            return rs;
        }
        finally { ctx.Depth--; }
    }

    ResultSet RunValues(ValuesQuery vq, Scope parent, ExecContext ctx)
    {
        var rs = new ResultSet();
        var sc = new Scope(ctx, parent);
        int width = vq.Rows[0].Count;
        foreach (var row in vq.Rows)
        {
            if (row.Count != width) throw Ora.E(1789, "query block has incorrect number of result columns");
            rs.Rows.Add(row.Select(e => Val.Norm(Eval(e, sc))).ToArray());
        }
        for (int i = 0; i < width; i++)
        {
            rs.Names.Add("COLUMN" + (i + 1));
            rs.Types.Add(InferResultType(rs, i, vq.Rows[0][i], null));
        }
        return rs;
    }

    ResultSet RunSet(SetQuery st, Scope parent, ExecContext ctx)
    {
        var l = RunQuery(st.Left, parent);
        var r = RunQuery(st.Right, parent);
        if (l.Names.Count != r.Names.Count) throw Ora.E(1789, "query block has incorrect number of result columns");
        for (int i = 0; i < l.Types.Count; i++)
        {
            var a = l.Types[i]; var b = r.Types[i];
            if (a.Kind != TypeKind.Unknown && b.Kind != TypeKind.Unknown && (a.IsNumeric != b.IsNumeric || a.IsDate != b.IsDate) && !(a.IsString && b.IsString))
                throw Ora.E(1790, "expression must have same datatype as corresponding expression");
            if (a.IsString && b.IsString && (b.Length ?? 0) > (a.Length ?? 0)) l.Types[i] = b;
            if (a.Kind == TypeKind.Unknown) l.Types[i] = b;
        }
        var rs = new ResultSet { Names = l.Names, Types = l.Types };
        switch (st.Op)
        {
            case "UNION":
                rs.Rows.AddRange(l.Rows);
                rs.Rows.AddRange(r.Rows);
                if (!st.All) rs.Rows = SortRows(DistinctRows(rs.Rows));
                break;
            case "INTERSECT":
                rs.Rows = SortRows(DistinctRows(l.Rows.Where(x => r.Rows.Any(y => RowEq(x, y))).ToList()));
                break;
            case "MINUS":
                rs.Rows = SortRows(DistinctRows(l.Rows.Where(x => !r.Rows.Any(y => RowEq(x, y))).ToList()));
                break;
        }
        return rs;
    }

    List<object[]> SortRows(List<object[]> rows)
    {
        // UNION/INTERSECT/MINUS は重複排除のためにソートされる(Oracle の実行計画 SORT UNIQUE 相当)
        rows.Sort((a, b) =>
        {
            for (int i = 0; i < a.Length; i++)
            {
                int c = CompareForSort(a[i], b[i], new OrderItem());
                if (c != 0) return c;
            }
            return 0;
        });
        return rows;
    }

    bool RowEq(object[] a, object[] b)
    {
        for (int i = 0; i < a.Length; i++)
        {
            if (Val.IsNull(a[i]) && Val.IsNull(b[i])) continue;
            if (Val.IsNull(a[i]) || Val.IsNull(b[i])) return false;
            if (Val.Compare(a[i], b[i], Session) != 0) return false;
        }
        return true;
    }

    List<object[]> DistinctRows(List<object[]> rows)
    {
        var res = new List<object[]>();
        var seen = new HashSet<string>();
        foreach (var r in rows)
        {
            var key = string.Join("\u0001", r.Select(v => v == null ? "\u0000" : Val.TypeName(v) == "NUMBER" ? Val.NumToString(Val.ToDecimal(v)) : Val.ToStr(v, Session)));
            if (seen.Add(key)) res.Add(r);
        }
        return res;
    }

    ResultSet OrderResultByPosition(ResultSet rs, List<OrderItem> order, Scope parent, ExecContext ctx)
    {
        var sources = new List<SourceInfo> { new SourceInfo { Alias = "", Columns = rs.Names.ToList(), Types = rs.Types.ToList(), Offset = 0 } };
        var items = rs.Rows.Select(r => new Scope(ctx, parent) { Sources = sources, Values = r }).ToList();
        var keyed = new List<(object[] Row, object[] Keys)>();
        foreach (var sc in items)
        {
            var keys = order.Select(o =>
            {
                if (o.Expr is Literal { Value: decimal pos })
                {
                    int p = (int)pos;
                    if (p < 1 || p > rs.Names.Count) throw Ora.E(1785, "ORDER BY item must be the number of a SELECT-list expression");
                    return sc.Values[p - 1];
                }
                return Val.Norm(Eval(o.Expr, sc));
            }).ToArray();
            keyed.Add((sc.Values, keys));
        }
        var idx = Enumerable.Range(0, keyed.Count).ToList();
        idx.Sort((a, b) =>
        {
            for (int i = 0; i < order.Count; i++)
            {
                int c = CompareForSort(keyed[a].Keys[i], keyed[b].Keys[i], order[i]);
                if (c != 0) return c;
            }
            return a.CompareTo(b);
        });
        rs.Rows = idx.Select(i => keyed[i].Row).ToList();
        return rs;
    }

    ResultSet ApplyFetch(ResultSet rs, FetchClause f, Scope parent, ExecContext ctx, List<object[]> tieKeys = null)
    {
        var sc = new Scope(ctx, parent);
        long offset = f.Offset != null ? (long)Math.Max(0, Val.ToDecimal(Eval(f.Offset, sc) ?? 0m)) : 0;
        var rows = rs.Rows.Skip((int)Math.Min(offset, int.MaxValue)).ToList();
        List<object[]> keys = tieKeys?.Skip((int)Math.Min(offset, int.MaxValue)).ToList();
        if (f.Count != null)
        {
            var cv = Eval(f.Count, sc);
            if (cv != null)
            {
                decimal c = Val.ToDecimal(cv);
                long n = f.Percent ? (long)Math.Ceiling(rs.Rows.Count * c / 100m) : (long)Math.Floor(c);
                if (n < 0) n = 0;
                if (rows.Count > n)
                {
                    int take = (int)n;
                    if (f.WithTies && keys != null && take > 0)
                    {
                        while (take < rows.Count && RowEq(keys[take], keys[take - 1])) take++;
                    }
                    rows = rows.Take(take).ToList();
                }
            }
        }
        var res = new ResultSet { Names = rs.Names, Types = rs.Types, Rows = rows };
        if (rs.RowRefs != null) res.RowRefs = rs.RowRefs.Skip((int)offset).Take(rows.Count).ToList();
        return res;
    }

    // ===================== SELECT =====================
    ResultSet RunSelect(SelectQuery sq, Scope parent, ExecContext ctx)
    {
        // ---- FROM ----
        var sources = new List<SourceInfo>();
        List<RowItem> rows;
        if (sq.From.Count == 0)
        {
            rows = new List<RowItem> { new RowItem { Values = Array.Empty<object>(), Refs = Array.Empty<Row>() } };
        }
        else
        {
            rows = null;
            foreach (var tr in sq.From)
            {
                var (srcs, items) = BuildFrom(tr, parent, ctx);
                if (rows == null) { sources.AddRange(srcs); rows = items; continue; }
                int offset = sources.Sum(s => s.Columns.Count);
                foreach (var s in srcs) s.Offset += offset;
                sources.AddRange(srcs);
                var combined = new List<RowItem>();
                foreach (var l in rows)
                    foreach (var r in items)
                        combined.Add(new RowItem { Values = l.Values.Concat(r.Values).ToArray(), Refs = l.Refs.Concat(r.Refs).ToArray() });
                rows = combined;
            }
            CheckDuplicateAliases(sources);
        }

        Scope MakeScope(RowItem ri) => new(ctx, parent) { Sources = sources, Values = ri.Values, RowRefs = ri.Refs };
        ValidateColumnRefs(sq, sources, parent, ctx);

        // ---- CONNECT BY(階層問合せ)----
        List<Scope> scopes;
        if (sq.ConnectBy != null)
            scopes = RunHierarchy(sq, rows.Select(MakeScope).ToList());
        else
            scopes = rows.Select(MakeScope).ToList();

        // ---- WHERE(ROWNUM は条件を満たした行に順に振られる)----
        var filtered = new List<Scope>();
        long rownum = 0;
        bool hasGroup = sq.GroupBy.Count > 0 || sq.Having != null || sq.Items.Any(i => ContainsAggregate(i.Expr)) ||
                        sq.OrderBy.Any(o => ContainsAggregate(o.Expr));
        if (sq.Where != null && ContainsAggregate(sq.Where)) throw Ora.GroupFunctionNotAllowed();
        foreach (var sc in scopes)
        {
            sc.Rownum = rownum + 1;
            if (sq.Where != null)
            {
                var w = Eval(sq.Where, sc);
                if (!(Val.ToBool(w) == true)) continue;
            }
            rownum++;
            filtered.Add(sc);
        }

        // ---- GROUP BY ----
        List<Scope> outScopes;
        if (hasGroup)
        {
            ValidateGrouping(sq, sources);
            var groups = new List<(object[] Key, List<Scope> Rows)>();
            if (sq.GroupBy.Count == 0)
            {
                groups.Add((Array.Empty<object>(), filtered));
            }
            else
            {
                var map = new Dictionary<string, int>();
                foreach (var sc in filtered)
                {
                    var key = sq.GroupBy.Select(g => Val.Norm(EvalGroupExpr(g, sc, sq))).ToArray();
                    var ks = string.Join("\u0001", key.Select(v => v == null ? "\u0000" : Val.IsNumber(v) ? Val.NumToString(Val.ToDecimal(v)) : Val.ToStr(v, Session)));
                    if (!map.TryGetValue(ks, out var gi)) { gi = groups.Count; map[ks] = gi; groups.Add((key, new List<Scope>())); }
                    groups[gi].Rows.Add(sc);
                }
            }
            outScopes = new List<Scope>();
            foreach (var (key, grows) in groups)
            {
                var rep = grows.Count > 0 ? grows[0] : new Scope(ctx, parent) { Sources = sources, Values = new object[sources.Sum(s => s.Columns.Count)] };
                var gsc = new Scope(ctx, parent) { Sources = sources, Values = rep.Values, RowRefs = rep.RowRefs, GroupRows = grows, Grouped = true };
                if (sq.Having != null && !(Val.ToBool(Eval(sq.Having, gsc)) == true)) continue;
                outScopes.Add(gsc);
            }
        }
        else outScopes = filtered;

        // ---- ウィンドウ関数 ----
        var windowFuncs = new List<FuncCall>();
        foreach (var it in sq.Items) CollectWindow(it.Expr, windowFuncs);
        foreach (var o in sq.OrderBy) CollectWindow(o.Expr, windowFuncs);
        if (windowFuncs.Count > 0) ComputeWindows(windowFuncs, outScopes);

        // ---- 選択リスト ----
        var (names, exprs, quotedAlias) = ExpandSelectList(sq, sources);
        var rs = new ResultSet { Names = names };
        var outRows = new List<(object[] Row, Scope Sc, Row[] Refs)>();
        foreach (var sc in outScopes)
        {
            var vals = new object[exprs.Count];
            for (int i = 0; i < exprs.Count; i++) vals[i] = Val.Norm(exprs[i] is Expr ex ? Eval(ex, sc) : sc.Values[(int)exprs[i]]);
            outRows.Add((vals, sc, sc.RowRefs));
        }
        for (int i = 0; i < exprs.Count; i++)
            rs.Types.Add(exprs[i] is Expr ex ? InferType(ex, sources, outRows.Select(r => r.Row[i])) : SourceType(sources, (int)exprs[i]));

        // ---- DISTINCT ----
        if (sq.Distinct)
        {
            var seen = new HashSet<string>();
            outRows = outRows.Where(r => seen.Add(string.Join("\u0001", r.Row.Select(v => v == null ? "\u0000" : Val.IsNumber(v) ? Val.NumToString(Val.ToDecimal(v)) : Val.ToStr(v, Session))))).ToList();
        }

        // ---- ORDER BY ----
        List<object[]> tieKeys = null;
        if (sq.OrderBy.Count > 0 && !sq.OrderSiblings)
        {
            var keyed = new List<(object[] Row, Scope Sc, Row[] Refs, object[] Keys)>();
            foreach (var (row, sc, refs) in outRows)
            {
                var keys = new object[sq.OrderBy.Count];
                for (int k = 0; k < sq.OrderBy.Count; k++)
                    keys[k] = OrderKey(sq.OrderBy[k].Expr, row, names, sc, sq);
                keyed.Add((row, sc, refs, keys));
            }
            var idx = Enumerable.Range(0, keyed.Count).ToList();
            idx.Sort((a, b) =>
            {
                for (int k = 0; k < sq.OrderBy.Count; k++)
                {
                    int c = CompareForSort(keyed[a].Keys[k], keyed[b].Keys[k], sq.OrderBy[k]);
                    if (c != 0) return c;
                }
                return a.CompareTo(b);
            });
            outRows = idx.Select(i => (keyed[i].Row, keyed[i].Sc, keyed[i].Refs)).ToList();
            tieKeys = idx.Select(i => keyed[i].Keys).ToList();
        }
        rs.Rows = outRows.Select(r => r.Row).ToList();
        rs.RowRefs = outRows.Select(r => r.Refs).ToList();
        if (sq.Fetch != null) rs = ApplyFetch(rs, sq.Fetch, parent, ctx, tieKeys);

        // ---- FOR UPDATE ----
        if (sq.ForUpdate != null) LockRowsForUpdate(sq, sources, rs, ctx);
        return rs;
    }

    static readonly HashSet<string> Pseudo = new()
    {
        "ROWNUM", "LEVEL", "SYSDATE", "SYSTIMESTAMP", "CURRENT_TIMESTAMP", "LOCALTIMESTAMP", "CURRENT_DATE", "USER", "UID",
        "SESSIONTIMEZONE", "DBTIMEZONE", "CONNECT_BY_ISLEAF", "CONNECT_BY_ISCYCLE", "ROWID", "ORA_ROWSCN"
    };

    /// <summary>行が 0 件でも列名の誤りを ORA-00904 にする(実機は解析時に検出する)。</summary>
    void ValidateColumnRefs(SelectQuery sq, List<SourceInfo> sources, Scope parent, ExecContext ctx)
    {
        var probe = new Scope(ctx, parent) { Sources = sources, Values = new object[sources.Sum(s => s.Columns.Count)], RowRefs = new Row[Math.Max(1, sources.Count)] };
        var aliases = new HashSet<string>(sq.Items.Where(i => i.Alias != null).Select(i => i.Alias));
        void Check(Expr e, bool allowAlias)
        {
            if (e == null) return;
            Walk(e, x =>
            {
                if (x is not ColumnRef cr) return;
                if (cr.Parts.Count >= 2 && cr.Name is "NEXTVAL" or "CURRVAL") return;
                if (cr.Parts.Count == 2 && IsNoArgPackageFunc(cr.Parts[0], cr.Parts[1])) return;
                if (cr.Parts.Count == 1 && Pseudo.Contains(cr.Name)) return;
                if (cr.Parts.Any(p => p.StartsWith("%"))) return;
                if (allowAlias && cr.Parts.Count == 1 && aliases.Contains(cr.Name)) return;
                for (var s = probe; s != null; s = s.Parent)
                    if (TryResolveInScope(cr.Parts, s, out _)) return;
                if (ctx.Plsql != null && ctx.Plsql.TryGet(cr.Parts, out _)) return;
                if (cr.Parts.Count <= 2 && FindPlsqlUnit(cr.Parts.Count == 2 ? cr.Parts[0] : null, cr.Name, "FUNCTION") != null) return;
                throw InvalidId(cr);
            }, false);
        }
        foreach (var it in sq.Items) if (it.Expr is not StarExpr) Check(it.Expr, false);
        Check(sq.Where, false);
        foreach (var g in sq.GroupBy) Check(g, true);
        Check(sq.Having, true);
        foreach (var o in sq.OrderBy) if (o.Expr is not Literal) Check(o.Expr, true);
    }

    object OrderKey(Expr e, object[] row, List<string> names, Scope sc, SelectQuery sq)
    {
        if (e is Literal { Value: decimal pos })
        {
            int p = (int)pos;
            if (p < 1 || p > row.Length) throw Ora.E(1785, "ORDER BY item must be the number of a SELECT-list expression");
            return row[p - 1];
        }
        if (e is ColumnRef { Parts.Count: 1 } cr)
        {
            int i = names.IndexOf(cr.Name);
            if (i >= 0 && names.LastIndexOf(cr.Name) == i)
            {
                // 別名と同名の元列がある場合も Oracle は選択リストを優先
                return row[i];
            }
        }
        // 選択リストの式と同じテキストなら計算済みの値を使う
        for (int i = 0; i < sq.Items.Count && i < row.Length; i++)
            if (sq.Items[i].Expr is not StarExpr && sq.Items[i].Expr.Text == e.Text && e is not Literal) return row[i];
        return Val.Norm(Eval(e, sc));
    }

    static void CheckDuplicateAliases(List<SourceInfo> sources)
    {
        // 同じ別名の重複は ORA-00918 を列参照時に出すので、ここでは何もしない
    }

    object EvalGroupExpr(Expr g, Scope sc, SelectQuery sq)
    {
        // 23ai: GROUP BY で選択リストの別名が使える
        if (g is ColumnRef { Parts.Count: 1 } cr && !TryResolveInScopeQuiet(cr, sc))
        {
            var item = sq.Items.FirstOrDefault(i => i.Alias == cr.Name);
            if (item != null) return Eval(item.Expr, sc);
        }
        return Eval(g, sc);
    }

    bool TryResolveInScopeQuiet(ColumnRef cr, Scope sc)
    {
        foreach (var s in sc.Sources) if (s.Columns.Contains(cr.Name)) return true;
        return false;
    }

    // ===================== 集計の検証 =====================
    public static bool ContainsAggregate(Expr e)
    {
        bool found = false;
        Walk(e, x => { if (x is FuncCall f && f.IsAggregate) found = true; }, stopAtAggregate: true);
        return found;
    }

    static void CollectWindow(Expr e, List<FuncCall> list)
    {
        Walk(e, x => { if (x is FuncCall f && f.Over != null && !list.Contains(f)) list.Add(f); }, stopAtAggregate: false);
    }

    /// <summary>式木をたどる(副問合せの中には入らない)。</summary>
    public static void Walk(Expr e, Action<Expr> visit, bool stopAtAggregate)
    {
        if (e == null) return;
        visit(e);
        switch (e)
        {
            case UnaryExpr u: Walk(u.Operand, visit, stopAtAggregate); break;
            case BinaryExpr b: Walk(b.Left, visit, stopAtAggregate); Walk(b.Right, visit, stopAtAggregate); break;
            case IsNullExpr n: Walk(n.Operand, visit, stopAtAggregate); break;
            case IsBoolExpr ib: Walk(ib.Operand, visit, stopAtAggregate); break;
            case BetweenExpr bt: Walk(bt.Operand, visit, stopAtAggregate); Walk(bt.Low, visit, stopAtAggregate); Walk(bt.High, visit, stopAtAggregate); break;
            case LikeExpr lk: Walk(lk.Operand, visit, stopAtAggregate); Walk(lk.Pattern, visit, stopAtAggregate); break;
            case InExpr ie: Walk(ie.Operand, visit, stopAtAggregate); if (ie.List != null) foreach (var x in ie.List) Walk(x, visit, stopAtAggregate); break;
            case QuantifiedExpr q: Walk(q.Left, visit, stopAtAggregate); break;
            case CaseExpr c:
                Walk(c.Operand, visit, stopAtAggregate);
                foreach (var (w, t) in c.Whens) { Walk(w, visit, stopAtAggregate); Walk(t, visit, stopAtAggregate); }
                Walk(c.Else, visit, stopAtAggregate);
                break;
            case CastExpr ce: Walk(ce.Operand, visit, stopAtAggregate); break;
            case TupleExpr t: foreach (var x in t.Items) Walk(x, visit, stopAtAggregate); break;
            case FuncCall f:
                if (stopAtAggregate && f.IsAggregate) break;
                foreach (var a in f.Args) Walk(a, visit, stopAtAggregate);
                if (f.NamedArgs != null) foreach (var (_, v) in f.NamedArgs) Walk(v, visit, stopAtAggregate);
                break;
        }
    }

    void ValidateGrouping(SelectQuery sq, List<SourceInfo> sources)
    {
        var groupTexts = new HashSet<string>(sq.GroupBy.Select(g => g.Text));
        var groupAliases = new HashSet<string>(sq.GroupBy.OfType<ColumnRef>().Select(c => c.Name));
        foreach (var item in sq.Items)
        {
            if (item.Expr is StarExpr)
            {
                if (sq.GroupBy.Count == 0) throw Ora.NotSingleGroup();
                var e = new OracleException(979, "not a GROUP BY expression");
                throw e;
            }
            if (item.Alias != null && groupAliases.Contains(item.Alias)) continue;
            CheckGroupExpr(item.Expr, groupTexts, sq.GroupBy.Count == 0, sources);
        }
        if (sq.Having != null) CheckGroupExpr(sq.Having, groupTexts, sq.GroupBy.Count == 0, sources);
    }

    void CheckGroupExpr(Expr e, HashSet<string> groupTexts, bool noGroupBy, List<SourceInfo> sources)
    {
        if (e == null) return;
        if (groupTexts.Contains(e.Text)) return;
        switch (e)
        {
            case FuncCall f when f.IsAggregate: return;
            case FuncCall f when f.Over != null: return;
            case ColumnRef cr:
            {
                bool isColumn = sources.Any(s => s.Columns.Contains(cr.Name) && (cr.Parts.Count == 1 || s.Alias == cr.Qualifier));
                if (!isColumn) return; // 疑似列・PL/SQL 変数など
                if (groupTexts.Contains(cr.Name) || groupTexts.Any(t => t.EndsWith("." + cr.Name) && cr.Parts.Count == 1)) return;
                if (noGroupBy) { var ex = Ora.NotSingleGroup(); ex.Position = cr.Pos; throw ex; }
                var err = Ora.NotGroupByExpr(cr.Parts.Count == 1 ? cr.Name : string.Join("\".\"", cr.Parts));
                err.Position = cr.Pos;
                throw err;
            }
            case Literal: case BindExpr: return;
            case SubqueryExpr: case ExistsExpr: return;
        }
        // 子要素を検査
        switch (e)
        {
            case UnaryExpr u: CheckGroupExpr(u.Operand, groupTexts, noGroupBy, sources); break;
            case BinaryExpr b: CheckGroupExpr(b.Left, groupTexts, noGroupBy, sources); CheckGroupExpr(b.Right, groupTexts, noGroupBy, sources); break;
            case IsNullExpr n: CheckGroupExpr(n.Operand, groupTexts, noGroupBy, sources); break;
            case BetweenExpr bt: CheckGroupExpr(bt.Operand, groupTexts, noGroupBy, sources); CheckGroupExpr(bt.Low, groupTexts, noGroupBy, sources); CheckGroupExpr(bt.High, groupTexts, noGroupBy, sources); break;
            case LikeExpr lk: CheckGroupExpr(lk.Operand, groupTexts, noGroupBy, sources); break;
            case InExpr ie: CheckGroupExpr(ie.Operand, groupTexts, noGroupBy, sources); break;
            case CaseExpr c:
                CheckGroupExpr(c.Operand, groupTexts, noGroupBy, sources);
                foreach (var (w, t) in c.Whens) { CheckGroupExpr(w, groupTexts, noGroupBy, sources); CheckGroupExpr(t, groupTexts, noGroupBy, sources); }
                CheckGroupExpr(c.Else, groupTexts, noGroupBy, sources);
                break;
            case CastExpr ce: CheckGroupExpr(ce.Operand, groupTexts, noGroupBy, sources); break;
            case FuncCall f: foreach (var a in f.Args) CheckGroupExpr(a, groupTexts, noGroupBy, sources); break;
        }
    }

    // ===================== ウィンドウ関数 =====================
    void ComputeWindows(List<FuncCall> funcs, List<Scope> scopes)
    {
        foreach (var sc in scopes) sc.Computed ??= new Dictionary<Expr, object>();
        foreach (var f in funcs)
        {
            var parts = new Dictionary<string, List<Scope>>();
            var order = new List<string>();
            foreach (var sc in scopes)
            {
                var key = string.Join("\u0001", f.Over.PartitionBy.Select(p => Val.ToStr(Val.Norm(Eval(p, sc)), Session) ?? "\u0000"));
                if (!parts.TryGetValue(key, out var list)) { list = new List<Scope>(); parts[key] = list; order.Add(key); }
                list.Add(sc);
            }
            foreach (var key in order)
            {
                var p = parts[key];
                if (f.Over.OrderBy.Count > 0) p = SortByOrderItems(p, x => x, f.Over.OrderBy);
                var okeys = p.Select(sc => f.Over.OrderBy.Select(o => Val.Norm(Eval(o.Expr, sc))).ToArray()).ToList();
                bool Peer(int a, int b) => RowEq(okeys[a], okeys[b]);
                int n = p.Count;
                for (int i = 0; i < n; i++)
                {
                    object v;
                    switch (f.Name)
                    {
                        case "ROW_NUMBER": v = (decimal)(i + 1); break;
                        case "RANK":
                        {
                            int r = i;
                            while (r > 0 && Peer(r, r - 1)) r--;
                            v = (decimal)(r + 1);
                            break;
                        }
                        case "DENSE_RANK":
                        {
                            int dr = 1;
                            for (int k = 1; k <= i; k++) if (!Peer(k, k - 1)) dr++;
                            v = (decimal)dr;
                            break;
                        }
                        case "NTILE":
                        {
                            int buckets = (int)Val.ToDecimal(Eval(f.Args[0], p[i]));
                            v = (decimal)(i * buckets / n + 1);
                            break;
                        }
                        case "PERCENT_RANK":
                        {
                            int r = i; while (r > 0 && Peer(r, r - 1)) r--;
                            v = n <= 1 ? 0m : (decimal)r / (n - 1);
                            break;
                        }
                        case "CUME_DIST":
                        {
                            int last = i; while (last + 1 < n && Peer(last + 1, i)) last++;
                            v = RoundSig((decimal)(last + 1) / n);
                            break;
                        }
                        case "LAG": case "LEAD":
                        {
                            int off = f.Args.Count > 1 ? (int)Val.ToDecimal(Eval(f.Args[1], p[i])) : 1;
                            int j = f.Name == "LAG" ? i - off : i + off;
                            v = j >= 0 && j < n ? Val.Norm(Eval(f.Args[0], p[j])) : (f.Args.Count > 2 ? Eval(f.Args[2], p[i]) : null);
                            break;
                        }
                        case "FIRST_VALUE": v = Val.Norm(Eval(f.Args[0], p[0])); break;
                        case "LAST_VALUE":
                        {
                            int last = f.Over.OrderBy.Count > 0 && !f.Over.HasWindow ? i : n - 1;
                            while (f.Over.OrderBy.Count > 0 && !f.Over.HasWindow && last + 1 < n && Peer(last + 1, i)) last++;
                            v = Val.Norm(Eval(f.Args[0], p[last]));
                            break;
                        }
                        case "RATIO_TO_REPORT":
                        {
                            var total = p.Sum(x => Val.ToDecimal(Val.Norm(Eval(f.Args[0], x)) ?? 0m));
                            var cur = Val.Norm(Eval(f.Args[0], p[i]));
                            v = cur == null || total == 0 ? null : RoundSig(Val.ToDecimal(cur) / total);
                            break;
                        }
                        default:
                        {
                            // 集計関数の分析版: ORDER BY があれば先頭〜現在行(同順位を含む)の累計
                            int end = n - 1;
                            if (f.Over.OrderBy.Count > 0) { end = i; while (end + 1 < n && Peer(end + 1, i)) end++; }
                            var frame = p.Take(end + 1).ToList();
                            var gsc = new Scope(p[i].Ctx, p[i].Parent) { Sources = p[i].Sources, Values = p[i].Values, GroupRows = frame, Grouped = true };
                            var agg = new FuncCall { Name = f.Name, Args = f.Args, Distinct = f.Distinct, Star = f.Star, IsAggregate = true, WithinGroup = f.WithinGroup };
                            v = Aggregate(agg, gsc);
                            break;
                        }
                    }
                    p[i].Computed[f] = v;
                }
            }
        }
    }

    // ===================== 階層問合せ =====================
    List<Scope> RunHierarchy(SelectQuery sq, List<Scope> all)
    {
        var result = new List<Scope>();
        var roots = sq.StartWith == null ? all : all.Where(s => Val.ToBool(Eval(sq.StartWith, s)) == true).ToList();
        // PRIOR を含まない CONNECT BY(例: CONNECT BY LEVEL <= 10)は行の生成に使われ、ループ検出をしない
        bool usesPrior = false;
        Walk(sq.ConnectBy, x => { if (x is UnaryExpr { Op: "PRIOR" }) usesPrior = true; }, false);
        void Visit(Scope node, Scope parentNode, int level, Scope root, List<Scope> ancestors, HashSet<Scope> path)
        {
            if (level > 100000 || result.Count > 200000) throw Ora.E(30009, "Not enough memory for CONNECT BY operation");
            var copy = new Scope(node.Ctx, node.Parent) { Sources = node.Sources, Values = node.Values, RowRefs = node.RowRefs, Level = level, Prior = parentNode, Root = root ?? node, Ancestors = ancestors };
            result.Add(copy);
            var children = new List<Scope>();
            foreach (var cand in all)
            {
                var test = new Scope(cand.Ctx, cand.Parent) { Sources = cand.Sources, Values = cand.Values, RowRefs = cand.RowRefs, Prior = copy, Level = level + 1 };
                if (Val.ToBool(Eval(sq.ConnectBy, test)) == true)
                {
                    if (usesPrior && path.Contains(cand))
                    {
                        if (sq.NoCycle) continue;
                        throw Ora.E(1436, "CONNECT BY loop in user data");
                    }
                    children.Add(cand);
                }
            }
            copy.IsLeaf = children.Count == 0;
            if (sq.OrderSiblings && children.Count > 1) children = SortByOrderItems(children, x => x, sq.OrderBy);
            var anc = new List<Scope>(ancestors) { copy };
            foreach (var ch in children)
            {
                path.Add(ch);
                Visit(ch, copy, level + 1, copy.Root, anc, path);
                path.Remove(ch);
            }
        }
        foreach (var r in roots) Visit(r, null, 1, null, new List<Scope>(), new HashSet<Scope> { r });
        return result;
    }

    // ===================== 選択リストの展開 =====================
    (List<string> Names, List<object> Exprs, List<bool> Quoted) ExpandSelectList(SelectQuery sq, List<SourceInfo> sources)
    {
        var names = new List<string>();
        var exprs = new List<object>(); // Expr または 元列のインデックス(int)
        var quoted = new List<bool>();
        foreach (var item in sq.Items)
        {
            if (item.Expr is StarExpr star)
            {
                if (star.Qualifier == null && sources.Count == 0) throw Ora.MissingExpression();
                bool any = false;
                foreach (var src in sources)
                {
                    if (star.Qualifier != null && src.Alias != star.Qualifier) continue;
                    any = true;
                    for (int i = 0; i < src.Columns.Count; i++)
                    {
                        if (src.Hidden.Count > i && src.Hidden[i]) continue;
                        if (star.Qualifier == null && src.UsingColumns != null && src.UsingColumns.Contains(src.Columns[i]) && src != sources.First(s => s.Columns.Contains(src.Columns[i]))) continue;
                        names.Add(src.Columns[i]);
                        exprs.Add(src.Offset + i);
                        quoted.Add(false);
                    }
                }
                if (!any) throw Ora.InvalidIdentifier(star.Qualifier);
                continue;
            }
            string name;
            if (item.Alias != null) name = item.Alias;
            else if (item.Expr is ColumnRef cr) name = cr.Name;
            else name = item.Expr.Text;
            if (name.Length > 128) name = name.Substring(0, 128);
            names.Add(name);
            exprs.Add(item.Expr);
            quoted.Add(item.AliasQuoted);
        }
        return (names, exprs, quoted);
    }

    static DataType SourceType(List<SourceInfo> sources, int idx)
    {
        foreach (var s in sources)
            if (idx >= s.Offset && idx < s.Offset + s.Columns.Count) return s.Types[idx - s.Offset];
        return DataType.Unknown;
    }

    DataType InferResultType(ResultSet rs, int col, Expr e, List<SourceInfo> sources) =>
        InferType(e, sources ?? new List<SourceInfo>(), rs.Rows.Select(r => r[col]));

    // ===================== FOR UPDATE =====================
    void LockRowsForUpdate(SelectQuery sq, List<SourceInfo> sources, ResultSet rs, ExecContext ctx)
    {
        var tx = Session.BeginTxn();
        var tables = sources.Where(s => s.Table != null).ToList();
        // まず競合を確認(NOWAIT なら ORA-00054、SKIP LOCKED なら除外)
        var keep = new List<int>();
        for (int i = 0; i < rs.RowRefs.Count; i++)
        {
            bool skip = false;
            foreach (var r in rs.RowRefs[i])
            {
                if (r == null) continue;
                if (r.PendingTxn != null && r.PendingTxn != tx)
                {
                    if (sq.ForUpdate.SkipLocked) { skip = true; break; }
                    if (sq.ForUpdate.NoWait || sq.ForUpdate.Wait == 0) throw Ora.ResourceBusy();
                    throw new LockWaitException(r.PendingTxn);
                }
            }
            if (!skip) keep.Add(i);
        }
        if (sq.ForUpdate.SkipLocked)
        {
            rs.Rows = keep.Select(i => rs.Rows[i]).ToList();
            rs.RowRefs = keep.Select(i => rs.RowRefs[i]).ToList();
        }
        foreach (var refs in rs.RowRefs)
        {
            for (int k = 0; k < refs.Length; k++)
            {
                var r = refs[k];
                if (r == null || r.PendingTxn == tx) continue;
                var t = tables.FirstOrDefault(s => s.Table.Rows.Contains(r))?.Table;
                tx.Undo.Add(new UndoRecord { Table = t, Row = r, PrevTxn = null, PrevValues = null, PrevDeleted = false, PrevLockedOnly = false, Op = "LOCK" });
                r.PendingTxn = tx;
                r.PendingValues = r.Latest?.Values;
                r.LockedOnly = true;
                if (t != null) { tx.TableLocks[t] = Math.Max(tx.TableLocks.GetValueOrDefault(t), 3); Server.TouchBlock(Session, t, r, true); }
            }
        }
        Server.GenerateRedo(Session, 80L * rs.Rows.Count, rs.Rows.Count > 0 ? $"SELECT FOR UPDATE による行ロック {rs.Rows.Count} 行(ITL に XID を記録)" : null);
    }
}
