using System.Text;

namespace OracleSim.Engine;

/// <summary>FROM 句(表の走査・ビュー展開・結合)。</summary>
public sealed partial class Executor
{
    (List<SourceInfo>, List<RowItem>) BuildFrom(TableRef tr, Scope parent, ExecContext ctx)
    {
        switch (tr)
        {
            case NamedTableRef nt: return ScanNamed(nt, parent, ctx);
            case SubqueryTableRef st:
            {
                var rs = RunQuery(st.Query, parent);
                var names = rs.Names.ToList();
                if (st.ColumnAliases != null)
                {
                    if (st.ColumnAliases.Count != names.Count) throw Ora.E(1789, "query block has incorrect number of result columns");
                    names = st.ColumnAliases.ToList();
                }
                var src = new SourceInfo { Alias = st.Alias, Columns = names, Types = rs.Types.ToList(), Hidden = names.Select(_ => false).ToList() };
                var items = rs.Rows.Select((r, i) => new RowItem { Values = r, Refs = new Row[] { rs.RowRefs != null && i < rs.RowRefs.Count && rs.RowRefs[i].Length == 1 ? rs.RowRefs[i][0] : null } }).ToList();
                return (new List<SourceInfo> { src }, items);
            }
            case JoinTableRef jt: return BuildJoin(jt, parent, ctx);
        }
        throw Ora.InvalidSql();
    }

    (List<SourceInfo>, List<RowItem>) BuildJoin(JoinTableRef jt, Scope parent, ExecContext ctx)
    {
        var (ls, lrows) = BuildFrom(jt.Left, parent, ctx);
        var (rsrc, rrows) = BuildFrom(jt.Right, parent, ctx);
        int lw = ls.Sum(s => s.Columns.Count), rw = rsrc.Sum(s => s.Columns.Count);
        foreach (var s in rsrc) s.Offset += lw;
        var sources = ls.Concat(rsrc).ToList();
        int lRefs = lrows.Count > 0 ? lrows[0].Refs.Length : ls.Count;
        int rRefs = rrows.Count > 0 ? rrows[0].Refs.Length : rsrc.Count;

        // USING / NATURAL の結合列
        List<string> usingCols = jt.Using;
        if (jt.Natural)
            usingCols = ls.SelectMany(s => s.Columns).Intersect(rsrc.SelectMany(s => s.Columns)).ToList();
        List<(int L, int R)> usingIdx = null;
        if (usingCols != null)
        {
            usingIdx = new();
            foreach (var c in usingCols)
            {
                int li = -1, ri = -1;
                foreach (var s in ls) { int i = s.Columns.IndexOf(c); if (i >= 0) { li = s.Offset + i; s.UsingColumns ??= new(); s.UsingColumns.Add(c); break; } }
                foreach (var s in rsrc) { int i = s.Columns.IndexOf(c); if (i >= 0) { ri = s.Offset + i; s.UsingColumns ??= new(); s.UsingColumns.Add(c); break; } }
                if (li < 0 || ri < 0) throw Ora.InvalidIdentifier(c);
                usingIdx.Add((li, ri));
            }
        }

        var result = new List<RowItem>();
        var rightMatched = new bool[rrows.Count];
        foreach (var l in lrows)
        {
            bool matched = false;
            for (int j = 0; j < rrows.Count; j++)
            {
                var r = rrows[j];
                var vals = l.Values.Concat(r.Values).ToArray();
                bool ok;
                if (jt.JoinType == "CROSS") ok = true;
                else if (usingIdx != null) ok = usingIdx.All(p => Val.Equal(vals[p.L], vals[p.R], Session));
                else
                {
                    var sc = new Scope(ctx, parent) { Sources = sources, Values = vals, RowRefs = l.Refs.Concat(r.Refs).ToArray() };
                    ok = Val.ToBool(Eval(jt.On, sc)) == true;
                }
                if (ok)
                {
                    matched = true;
                    rightMatched[j] = true;
                    result.Add(new RowItem { Values = vals, Refs = l.Refs.Concat(r.Refs).ToArray() });
                }
            }
            if (!matched && (jt.JoinType == "LEFT" || jt.JoinType == "FULL"))
                result.Add(new RowItem { Values = l.Values.Concat(new object[rw]).ToArray(), Refs = l.Refs.Concat(new Row[rRefs]).ToArray() });
        }
        if (jt.JoinType == "RIGHT" || jt.JoinType == "FULL")
        {
            for (int j = 0; j < rrows.Count; j++)
            {
                if (rightMatched[j]) continue;
                var vals = new object[lw].Concat(rrows[j].Values).ToArray();
                if (usingIdx != null) foreach (var (L, R) in usingIdx) vals[L] = vals[R];
                result.Add(new RowItem { Values = vals, Refs = new Row[lRefs].Concat(rrows[j].Refs).ToArray() });
            }
        }
        return (sources, result);
    }

    // ===================== 名前付きの表・ビュー =====================
    (List<SourceInfo>, List<RowItem>) ScanNamed(NamedTableRef nt, Scope parent, ExecContext ctx)
    {
        var alias = nt.Alias ?? nt.Name;
        if (nt.DbLink != null) throw Ora.E(2019, "connection description for remote database not found");
        // CTE
        if (nt.Schema == null && ctx.CteDefs.TryGetValue(nt.Name, out var cte))
        {
            if (!ctx.Ctes.TryGetValue(nt.Name, out var crs))
            {
                crs = MaterializeCte(nt.Name, cte.Cols, cte.Query, parent, ctx);
                ctx.Ctes[nt.Name] = crs;
            }
            var src = new SourceInfo { Alias = alias, TableName = nt.Name, Columns = crs.Names.ToList(), Types = crs.Types.ToList(), Hidden = crs.Names.Select(_ => false).ToList() };
            return (new List<SourceInfo> { src }, crs.Rows.Select(r => new RowItem { Values = r, Refs = new Row[1] }).ToList());
        }
        // 表関数 TABLE(DBMS_XPLAN.DISPLAY)
        if (nt.Name == "$TABLEFUNC")
        {
            if (!nt.Schema.StartsWith("DBMS_XPLAN.DISPLAY")) throw Ora.E(904, $"\"{nt.Schema}\": invalid identifier");
            var text = Planner.DisplayLast(Session);
            var src = new SourceInfo { Alias = alias == "$TABLEFUNC" ? "PLAN" : alias, Columns = { "PLAN_TABLE_OUTPUT" }, Types = { DataType.Str(300) }, Hidden = { false } };
            return (new List<SourceInfo> { src }, text.Replace("\r", "").Split('\n').Select(l => new RowItem { Values = new object[] { l.Length == 0 ? null : l }, Refs = new Row[1] }).ToList());
        }
        // DUAL
        if (nt.Name == "DUAL" && (nt.Schema == null || nt.Schema == "SYS"))
        {
            var src = new SourceInfo { Alias = alias, TableName = "DUAL", Schema = "SYS", Columns = { "DUMMY" }, Types = { DataType.Str(1) }, Hidden = { false }, IsDual = true };
            return (new List<SourceInfo> { src }, new List<RowItem> { new RowItem { Values = new object[] { "X" }, Refs = new Row[1] } });
        }
        var obj = ResolveObject(nt.Schema, nt.Name, ctx, out var dictRs);
        if (dictRs != null)
        {
            var src = new SourceInfo { Alias = alias, TableName = nt.Name, Schema = nt.Schema ?? "SYS", Columns = dictRs.Names.ToList(), Types = dictRs.Types.ToList(), Hidden = dictRs.Names.Select(_ => false).ToList() };
            return (new List<SourceInfo> { src }, dictRs.Rows.Select(r => new RowItem { Values = r, Refs = new Row[1] }).ToList());
        }
        switch (obj)
        {
            case Table t:
            {
                CheckTableAccessible(t, "SELECT");
                if (!Server.HasObjectPriv(ctx.Container, Session.UserName, t, "SELECT") && ctx.DefinerSchema == null)
                    throw At(Ora.TableNotExist(nt.Schema ?? ctx.CurrentSchema, nt.Name), nt.Pos);
                long snap = ctx.SnapshotScn;
                bool asOf = false;
                if (nt.AsOf != null)
                {
                    var v = Eval(nt.AsOf, new Scope(ctx, parent));
                    snap = nt.AsOfKind == "SCN" ? (long)Val.ToDecimal(v) : Server.ScnAtTime(Val.ToDateTime(v, Session));
                    asOf = true;
                    if (snap > Server.Scn) throw Ora.E(8181, "specified number is not a valid system change number");
                    if (snap < t.Created.Ticks / long.MaxValue && false) throw Ora.E(1466, "unable to read data - table definition has changed");
                    if (Server.TimeAtScn(snap) < t.LastDdl.AddSeconds(-1) && t.LastDdl > t.Created.AddSeconds(1))
                        throw Ora.E(1466, "unable to read data - table definition has changed");
                }
                var src = new SourceInfo
                {
                    Alias = alias, TableName = t.Name, Schema = t.Owner, Table = t,
                    Columns = t.Columns.Select(c => c.Name).ToList(), Types = t.Columns.Select(c => c.Type).ToList(),
                    Hidden = t.Columns.Select(c => c.Invisible).ToList()
                };
                var items = new List<RowItem>();
                bool crNoted = false;
                foreach (var r in t.Rows.ToList())
                {
                    var vals = VisibleValues(r, snap, asOf);
                    if (r.PendingTxn != null && r.PendingTxn != Session.Txn && !r.LockedOnly && !crNoted)
                    {
                        crNoted = true;
                        Session.Stat("consistent gets - examination");
                        Session.Stat("data blocks consistent reads - undo records applied");
                        Server.Emit("CR_READ", "SERVER", $"{t.Owner}.{t.Name}: 他のトランザクション(XID {r.PendingTxn.Xid})の未コミット変更があるため、UNDO から変更前イメージを取り出して読み取り一貫性のあるブロックを作成(CR ブロック)", Session);
                    }
                    if (vals == null) continue;
                    Server.TouchBlock(Session, t, r, false);
                    // 仮想列
                    if (t.Columns.Any(c => c.Virtual != null))
                    {
                        vals = (object[])vals.Clone();
                        var vsc = new Scope(ctx) { Sources = new List<SourceInfo> { src }, Values = vals };
                        for (int i = 0; i < t.Columns.Count; i++) if (t.Columns[i].Virtual != null) vals[i] = Eval(t.Columns[i].Virtual, vsc);
                    }
                    items.Add(new RowItem { Values = PadRow(vals, t.Columns.Count), Refs = new[] { r } });
                }
                if (asOf) Server.Emit("FLASHBACK_QUERY", "SERVER", $"フラッシュバック問合せ: {t.Owner}.{t.Name} を SCN {snap} 時点のイメージ(UNDO から再構成)で読み取り", Session);
                Session.Stat("table scans (short tables)");
                return (new List<SourceInfo> { src }, items);
            }
            case View v:
            {
                if (!Server.HasObjectPriv(ctx.Container, Session.UserName, v, "SELECT"))
                    throw At(Ora.TableNotExist(nt.Schema ?? ctx.CurrentSchema, nt.Name), nt.Pos);
                ResultSet rs;
                var saved = ctx.DefinerSchema;
                ctx.DefinerSchema = v.Owner;
                try { rs = v.IsDuality ? DualityQuery(v, ctx) : RunQuery(v.Query, null); }
                finally { ctx.DefinerSchema = saved; }
                var names = v.ColumnNames ?? rs.Names;
                var src = new SourceInfo { Alias = alias, TableName = v.Name, Schema = v.Owner, Columns = names.ToList(), Types = rs.Types.ToList(), Hidden = names.Select(_ => false).ToList() };
                var items = rs.Rows.Select((r, i) => new RowItem { Values = r, Refs = new Row[] { rs.RowRefs != null && i < rs.RowRefs.Count && rs.RowRefs[i].Length == 1 ? rs.RowRefs[i][0] : null } }).ToList();
                return (new List<SourceInfo> { src }, items);
            }
            case Sequence:
                throw Ora.E(2201, "sequence not allowed here");
        }
        throw At(Ora.TableNotExist(nt.Schema ?? ctx.CurrentSchema, nt.Name), nt.Pos);
    }

    static OracleException At(OracleException e, int pos)
    {
        if (e.Position < 0) e.Position = pos;
        return e;
    }

    static object[] PadRow(object[] vals, int width)
    {
        if (vals.Length >= width) return vals;
        var r = new object[width];
        Array.Copy(vals, r, vals.Length);
        return r;
    }

    /// <summary>行の可視値(読み取り一貫性)。自トランザクションの変更は見え、他の未コミットは見えない。</summary>
    public object[] VisibleValues(Row r, long snapshot, bool asOf = false)
    {
        var my = Session.Txn;
        if (!asOf && my != null && r.PendingTxn == my && !r.LockedOnly)
            return r.PendingDeleted ? null : r.PendingValues;
        for (int i = r.Versions.Count - 1; i >= 0; i--)
            if (r.Versions[i].Scn <= snapshot) return r.Versions[i].Values;
        return null;
    }

    /// <summary>最新の(自分から見える)値。DML の対象行判定用。</summary>
    public object[] CurrentValues(Row r)
    {
        var my = Session.Txn;
        if (my != null && r.PendingTxn == my && !r.LockedOnly) return r.PendingDeleted ? null : r.PendingValues;
        return r.Latest?.Values;
    }

    ResultSet MaterializeCte(string name, List<string> cols, QueryExpr q, Scope parent, ExecContext ctx)
    {
        // 再帰 WITH(UNION ALL で自分自身を参照)
        if (q is SetQuery { Op: "UNION", All: true } su && ReferencesName(su.Right, name))
        {
            var anchor = RunQuery(su.Left, parent);
            var names = cols ?? anchor.Names;
            var all = new ResultSet { Names = names.ToList(), Types = anchor.Types.ToList(), Rows = anchor.Rows.ToList() };
            var work = anchor.Rows;
            for (int iter = 0; iter < 1000 && work.Count > 0; iter++)
            {
                ctx.Ctes[name] = new ResultSet { Names = names.ToList(), Types = anchor.Types, Rows = work };
                var next = RunQuery(su.Right, parent);
                work = next.Rows;
                all.Rows.AddRange(work);
                if (iter == 999) throw Ora.E(32044, "cycle detected while executing recursive WITH query");
            }
            ctx.Ctes.Remove(name);
            return all;
        }
        var rs = RunQuery(q, parent);
        if (cols != null)
        {
            if (cols.Count != rs.Names.Count) throw Ora.E(32038, "number of WITH clause column names does not match number of elements in select list");
            rs.Names = cols.ToList();
        }
        return rs;
    }

    static bool ReferencesName(QueryExpr q, string name)
    {
        if (q is SelectQuery sq) return sq.From.Any(f => RefName(f, name));
        if (q is SetQuery st) return ReferencesName(st.Left, name) || ReferencesName(st.Right, name);
        return false;
    }

    static bool RefName(TableRef t, string name) => t switch
    {
        NamedTableRef n => n.Schema == null && n.Name == name,
        JoinTableRef j => RefName(j.Left, name) || RefName(j.Right, name),
        _ => false
    };

    /// <summary>名前解決: スキーマ内のオブジェクト、または辞書ビュー(dictRs に結果)。</summary>
    public DbObject ResolveObject(string schema, string name, ExecContext ctx, out ResultSet dictRs)
    {
        dictRs = null;
        var con = ctx.Container;
        CheckOpenForQuery(name, schema);
        var owner = schema ?? ctx.CurrentSchema;
        var u = con.FindUser(owner);
        if (u != null && u.Objects.TryGetValue(name, out var obj)) return obj;
        // 辞書ビュー(SYS 所有の公開シノニム相当)
        if (schema == null || schema == "SYS" || schema == "PUBLIC")
        {
            var rs = DictionaryViews.Get(this, name, ctx);
            if (rs != null) { dictRs = rs; return null; }
        }
        return null;
    }

    void CheckOpenForQuery(string name, string schema)
    {
        var st = Server.State;
        if (st == InstanceState.Open && Session.Container.IsOpen) return;
        bool isFixed = name.StartsWith("V$") || name.StartsWith("GV$") || name == "DUAL";
        if (st == InstanceState.NoMount)
        {
            if (isFixed && DictionaryViews.AvailableInNomount(name)) return;
            if (isFixed) throw Ora.NotMounted();
            throw Ora.E(1219, "Database or pluggable database not open. Queries allowed on fixed tables or views only.");
        }
        if (!isFixed) throw Ora.E(1219, "Database or pluggable database not open. Queries allowed on fixed tables or views only.");
    }

    /// <summary>表領域・データファイルの状態を確認(障害シミュレーション)。</summary>
    public void CheckTableAccessible(Table t, string op)
    {
        var con = t.Container ?? Session.Container;
        if (!con.Tablespaces.TryGetValue(t.Tablespace, out var ts)) return;
        if (ts.Status == "OFFLINE")
        {
            var df = ts.Files.FirstOrDefault();
            var e = Ora.E(376, $"file {df?.FileNo} cannot be read at this time");
            if (df != null) e.Details.Add($"ORA-01110: data file {df.FileNo}: '{df.Name}'");
            throw e;
        }
        foreach (var df in ts.Files)
        {
            if (df.Status == "OFFLINE" || df.NeedsRecovery)
            {
                var e = Ora.E(376, $"file {df.FileNo} cannot be read at this time");
                e.Details.Add($"ORA-01110: data file {df.FileNo}: '{df.Name}'");
                throw e;
            }
            if (!df.Exists)
            {
                var e = Ora.E(1116, $"error in opening database file {df.FileNo}");
                e.Details.Add($"ORA-01110: data file {df.FileNo}: '{df.Name}'");
                e.Details.Add("ORA-27041: unable to open file");
                e.Details.Add("Linux-x86_64 Error: 2: No such file or directory");
                e.Details.Add("Additional information: 3");
                Server.Emit("ERROR", "SERVER", $"{t.Owner}.{t.Name} の格納先データファイル {df.FileNo} が存在しない(メディア障害)。RMAN で復旧が必要", Session);
                throw e;
            }
        }
        if ((ts.Status == "READ ONLY" || t.ReadOnly) && op != "SELECT")
        {
            if (t.ReadOnly) throw Ora.E(12081, $"update operation not allowed on table \"{t.Owner}\".\"{t.Name}\"");
            var df = ts.Files.FirstOrDefault();
            var e = Ora.E(372, $"file {df?.FileNo} cannot be modified at this time");
            if (df != null) e.Details.Add($"ORA-01110: data file {df.FileNo}: '{df.Name}'");
            throw e;
        }
        if (op != "SELECT" && (con.OpenMode == "READ ONLY"))
            throw Ora.E(16000, "Attempting to modify database or pluggable database that is open for read-only access.");
    }

    // ===================== 型推論(SQL*Plus の列幅用) =====================
    public DataType InferType(Expr e, List<SourceInfo> sources, IEnumerable<object> values)
    {
        var t = InferTypeCore(e, sources);
        if (t != null && t.Kind != TypeKind.Unknown && !(t.IsString && t.Length == null)) return t;
        // 値から推定
        DataType best = t ?? DataType.Unknown;
        int maxLen = 0;
        foreach (var v in values)
        {
            if (v == null) continue;
            var vt = Val.TypeOf(v);
            if (best.Kind == TypeKind.Unknown || (best.IsString && vt.IsString)) best = vt.IsString ? DataType.Str(1) : vt;
            if (v is string s) maxLen = Math.Max(maxLen, Val.ByteLen(s));
        }
        if (best.IsString) return DataType.Str(Math.Max(1, maxLen));
        return best;
    }

    DataType InferTypeCore(Expr e, List<SourceInfo> sources)
    {
        switch (e)
        {
            case Literal l:
                if (l.Value == null) return DataType.Str(0);
                return l.Type ?? Val.TypeOf(l.Value);
            case ColumnRef cr:
            {
                if (cr.Parts.Count >= 2 && (cr.Name == "NEXTVAL" || cr.Name == "CURRVAL")) return DataType.Number;
                foreach (var s in sources)
                {
                    if (cr.Parts.Count >= 2 && s.Alias != cr.Parts[^2] && !(cr.Parts.Count >= 2 && s.Columns.Contains(cr.Parts[0]))) continue;
                    int i = s.Columns.IndexOf(cr.Name);
                    if (i >= 0) return s.Types[i];
                }
                return cr.Name switch
                {
                    "ROWNUM" or "LEVEL" or "UID" or "ORA_ROWSCN" or "CONNECT_BY_ISLEAF" => DataType.Number,
                    "SYSDATE" or "CURRENT_DATE" => DataType.Date,
                    "SYSTIMESTAMP" or "CURRENT_TIMESTAMP" => DataType.TimestampTz,
                    "LOCALTIMESTAMP" => DataType.Timestamp,
                    "USER" => DataType.Str(128),
                    "ROWID" => DataType.Rowid,
                    _ => null
                };
            }
            case BinaryExpr b:
                if (b.Op == "||")
                {
                    var l = InferTypeCore(b.Left, sources); var r = InferTypeCore(b.Right, sources);
                    return DataType.Str(Math.Min(4000, StrLen(l) + StrLen(r)));
                }
                if (b.Op is "AND" or "OR" or "=" or "<>" or "<" or ">" or "<=" or ">=") return DataType.Boolean;
                {
                    var l = InferTypeCore(b.Left, sources); var r = InferTypeCore(b.Right, sources);
                    if (l?.IsDate == true && r?.IsDate == true) return l.Kind == TypeKind.Date && r.Kind == TypeKind.Date ? DataType.Number : new DataType { Kind = TypeKind.IntervalDS };
                    if (l?.IsDate == true) return l;
                    if (r?.IsDate == true && b.Op == "+") return r;
                    if (l?.Kind == TypeKind.BinaryDouble || r?.Kind == TypeKind.BinaryDouble) return DataType.BinaryDouble;
                    return DataType.Number;
                }
            case UnaryExpr u: return u.Op == "NOT" ? DataType.Boolean : InferTypeCore(u.Operand, sources);
            case CaseExpr c:
            {
                DataType best = null;
                foreach (var (_, th) in c.Whens) best = Wider(best, InferTypeCore(th, sources));
                if (c.Else != null) best = Wider(best, InferTypeCore(c.Else, sources));
                return best;
            }
            case CastExpr ce: return ce.Type;
            case IsNullExpr or IsBoolExpr or BetweenExpr or LikeExpr or InExpr or ExistsExpr or QuantifiedExpr: return DataType.Boolean;
            case SubqueryExpr sq:
                if (sq.Query is SelectQuery s1 && s1.Items.Count == 1 && s1.Items[0].Expr is not StarExpr)
                {
                    try
                    {
                        var inner = new List<SourceInfo>();
                        return null;
                    }
                    catch { return null; }
                }
                return null;
            case FuncCall f: return InferFuncType(f, sources);
        }
        return null;
    }

    static int StrLen(DataType t)
    {
        if (t == null) return 0;
        if (t.IsString) return t.Length ?? 0;
        if (t.IsNumeric) return 40;
        if (t.IsDate) return 9;
        return 40;
    }

    static DataType Wider(DataType a, DataType b)
    {
        if (a == null) return b;
        if (b == null) return a;
        if (a.IsString && b.IsString) return (a.Length ?? 0) >= (b.Length ?? 0) ? a : b;
        return a.Kind == TypeKind.Unknown ? b : a;
    }

    DataType InferFuncType(FuncCall f, List<SourceInfo> sources)
    {
        DataType Arg(int i) => i < f.Args.Count ? InferTypeCore(f.Args[i], sources) : null;
        switch (f.Name)
        {
            case "COUNT": case "LENGTH": case "LENGTHB": case "INSTR": case "ROW_NUMBER": case "RANK": case "DENSE_RANK":
            case "NTILE": case "MOD": case "ABS": case "CEIL": case "FLOOR": case "SIGN": case "POWER": case "SQRT": case "EXTRACT":
            case "MONTHS_BETWEEN": case "TO_NUMBER": case "ASCII": case "VECTOR_DIMENSION_COUNT": case "REGEXP_COUNT": case "REGEXP_INSTR":
            case "ORA_HASH": case "TIMESTAMP_TO_SCN": case "BITAND": case "WIDTH_BUCKET": case "VSIZE":
                return DataType.Number;
            case "ROUND": case "TRUNC":
            {
                var a = Arg(0);
                return a?.IsDate == true ? DataType.Date : DataType.Number;
            }
            case "SUM": case "AVG": case "STDDEV": case "VARIANCE": case "MEDIAN":
                return Arg(0)?.Kind == TypeKind.BinaryDouble ? DataType.BinaryDouble : DataType.Number;
            case "MIN": case "MAX": case "ANY_VALUE": case "FIRST_VALUE": case "LAST_VALUE": case "LAG": case "LEAD":
                return Arg(0);
            case "UPPER": case "LOWER": case "INITCAP": case "LTRIM": case "RTRIM": case "TRIM": case "SUBSTR": case "REVERSE": case "TRANSLATE":
                return f.Name == "TRIM" && f.Keyword != null ? Arg(1) : (Arg(0)?.IsString == true ? Arg(0) : DataType.Str(StrLen(Arg(0))));
            case "LPAD": case "RPAD":
                if (f.Args.Count > 1 && f.Args[1] is Literal { Value: decimal n }) return DataType.Str((int)n);
                return null;
            case "REPLACE": case "REGEXP_REPLACE": case "REGEXP_SUBSTR": return DataType.Str(4000);
            case "CONCAT": return DataType.Str(StrLen(Arg(0)) + StrLen(Arg(1)));
            case "NVL": case "NVL2": case "COALESCE": case "DECODE": case "NULLIF": case "GREATEST": case "LEAST":
            {
                var cands = f.Name switch
                {
                    "NVL2" => f.Args.Skip(1),
                    "DECODE" => f.Args.Where((_, i) => i >= 2 && (i % 2 == 0 || i == f.Args.Count - 1)),
                    _ => f.Args
                };
                DataType best = null;
                foreach (var a in cands) best = Wider(best, InferTypeCore(a, sources));
                return best;
            }
            case "TO_CHAR":
            {
                var a = Arg(0);
                // 定数は畳み込まれて結果の長さになる(実機: TO_CHAR(123) の列幅は 3)
                if (f.Args.Count == 1 && f.Args[0] is Literal lit && lit.Value != null) return DataType.Str(Math.Max(1, Val.ToStr(lit.Value).Length));
                if (f.Args.Count > 1 && f.Args[1] is Literal { Value: string fmt })
                {
                    if (a?.IsDate == true) return DataType.Str(DateFmt.Format(new DateTime(2000, 9, 30, 23, 59, 59), fmt).Length + (fmt.ToUpperInvariant().Contains("MONTH") || fmt.ToUpperInvariant().Contains("DAY") ? 0 : 0));
                    return DataType.Str(fmt.Length + 1);
                }
                if (a?.IsDate == true) return DataType.Str(a.Kind == TypeKind.Date ? 18 : 75);
                if (a?.IsString == true) return a;
                return DataType.Str(40);
            }
            case "TO_DATE": case "ADD_MONTHS": case "LAST_DAY": case "NEXT_DAY": case "SYSDATE": return DataType.Date;
            case "TO_TIMESTAMP": return DataType.Timestamp;
            case "SCN_TO_TIMESTAMP": return DataType.Timestamp;
            case "CHR": return DataType.Str(1);
            case "LISTAGG": return DataType.Str(4000);
            case "USER": return DataType.Str(128);
            case "SYS_CONTEXT": return DataType.Str(256);
            case "SYS_GUID": return new DataType { Kind = TypeKind.Raw, Length = 16 };
            case "VECTOR_DISTANCE": case "COSINE_DISTANCE": case "L1_DISTANCE": case "L2_DISTANCE": case "INNER_PRODUCT": case "VECTOR_NORM": case "HAMMING_DISTANCE":
            case "TO_BINARY_DOUBLE":
                return DataType.BinaryDouble;
            case "TO_VECTOR": case "VECTOR_EMBEDDING": return new DataType { Kind = TypeKind.Vector };
            case "FROM_VECTOR": case "VECTOR_SERIALIZE": return DataType.Clob;
            case "JSON_OBJECT": case "JSON_ARRAY": case "JSON_ARRAYAGG": case "JSON": return DataType.Json;
            case "JSON_VALUE": return f.Returning ?? DataType.Str(4000);
            case "JSON_QUERY": case "JSON_SERIALIZE": return DataType.Str(4000);
            case "TO_BOOLEAN": case "JSON_EXISTS": case "REGEXP_LIKE": case "BOOLEAN_AND": case "BOOLEAN_OR": return DataType.Boolean;
            case "SYS_CONNECT_BY_PATH": return DataType.Str(4000);
            case "DUMP": return DataType.Str(4000);
            case "VECTOR_DIMENSION_FORMAT": return DataType.Str(8);
            case "NUMTODSINTERVAL": return new DataType { Kind = TypeKind.IntervalDS };
        }
        var fn = FindPlsqlUnit(f.Schema, f.Name, "FUNCTION");
        if (fn?.Def?.ReturnType != null) return fn.Def.ReturnType.IsString && fn.Def.ReturnType.Length == 4000 ? DataType.Str(4000) : fn.Def.ReturnType;
        return null;
    }
}
