using System.Text;

namespace OracleSim.Engine;

/// <summary>
/// 学習用の簡易オプティマイザ。文の形(索引の有無・結合・並べ替え・集計)から
/// Oracle の代表的な実行計画の形(TABLE ACCESS FULL / INDEX UNIQUE SCAN / HASH JOIN など)を組み立てる。
/// </summary>
public static class Planner
{
    public sealed class PlanLine
    {
        public int Id;
        public int Depth;
        public string Operation;
        public string Name;
        public long Rows;
        public long Bytes;
        public int Cost;
        public string Predicate;
    }

    static readonly Dictionary<Session, List<PlanLine>> Plans = new();

    public static void Explain(Executor ex, Statement st, ExecContext ctx)
    {
        Plans[ex.Session] = Build(ex, st, ctx);
    }

    public static List<PlanLine> Build(Executor ex, Statement st, ExecContext ctx)
    {
        var lines = new List<PlanLine>();
        string stmtOp = st switch
        {
            QueryStmt => "SELECT STATEMENT",
            InsertStmt => "INSERT STATEMENT",
            UpdateStmt => "UPDATE STATEMENT",
            DeleteStmt => "DELETE STATEMENT",
            MergeStmt => "MERGE STATEMENT",
            _ => "SELECT STATEMENT"
        };
        var root = new PlanLine { Operation = stmtOp };
        lines.Add(root);
        switch (st)
        {
            case QueryStmt q: PlanQuery(ex, q.Query, ctx, lines, 1); break;
            case UpdateStmt u:
                lines.Add(new PlanLine { Operation = "UPDATE", Name = u.Table, Depth = 1 });
                PlanAccess(ex, u.Schema, u.Table, u.Where, ctx, lines, 2);
                break;
            case DeleteStmt d:
                lines.Add(new PlanLine { Operation = "DELETE", Name = d.Table, Depth = 1 });
                PlanAccess(ex, d.Schema, d.Table, d.Where, ctx, lines, 2);
                break;
            case InsertStmt i:
                lines.Add(new PlanLine { Operation = "LOAD TABLE CONVENTIONAL", Name = i.Table, Depth = 1 });
                if (i.Select != null) PlanQuery(ex, i.Select, ctx, lines, 2);
                break;
        }
        for (int k = 0; k < lines.Count; k++) lines[k].Id = k;
        // コストと行数を下から積み上げる
        for (int k = lines.Count - 1; k >= 0; k--)
        {
            var children = lines.Skip(k + 1).TakeWhile(l => l.Depth > lines[k].Depth).Where(l => l.Depth == lines[k].Depth + 1).ToList();
            if (children.Count > 0)
            {
                if (lines[k].Rows == 0) lines[k].Rows = lines[k].Operation.Contains("JOIN") || lines[k].Operation.Contains("NESTED") ? Math.Max(children.Max(c => c.Rows), 1) : children[0].Rows;
                lines[k].Cost = Math.Max(lines[k].Cost, children.Sum(c => c.Cost) + (lines[k].Operation.StartsWith("SORT") || lines[k].Operation.StartsWith("HASH") ? 1 : 0));
                if (lines[k].Bytes == 0) lines[k].Bytes = children.Sum(c => c.Bytes);
            }
            if (lines[k].Operation.Contains("COUNT STOPKEY") || lines[k].Operation.StartsWith("SORT AGGREGATE")) lines[k].Rows = 1;
        }
        return lines;
    }

    static void PlanQuery(Executor ex, QueryExpr q, ExecContext ctx, List<PlanLine> lines, int depth)
    {
        if (q is SetQuery sq)
        {
            lines.Add(new PlanLine { Operation = sq.Op == "UNION" && sq.All ? "UNION-ALL" : sq.Op == "UNION" ? "SORT UNIQUE" : sq.Op == "INTERSECT" ? "INTERSECTION" : "MINUS", Depth = depth });
            if (sq.Op == "UNION" && !sq.All) { lines.Add(new PlanLine { Operation = "UNION-ALL", Depth = depth + 1 }); depth++; }
            PlanQuery(ex, sq.Left, ctx, lines, depth + 1);
            PlanQuery(ex, sq.Right, ctx, lines, depth + 1);
            return;
        }
        if (q is not SelectQuery s)
        {
            lines.Add(new PlanLine { Operation = "FAST DUAL", Depth = depth, Rows = 1, Cost = 2 });
            return;
        }
        // 上から: FETCH → SORT ORDER BY → GROUP BY → 結合/アクセス
        if (s.Fetch != null)
        {
            bool approx = s.Fetch.Approx && s.OrderBy.Any(o => o.Expr is FuncCall { Name: "VECTOR_DISTANCE" });
            lines.Add(new PlanLine { Operation = "COUNT STOPKEY", Depth = depth++, Predicate = "filter(ROWNUM<=" + (s.Fetch.Count?.Text ?? "?") + ")" });
            lines.Add(new PlanLine { Operation = "VIEW", Depth = depth++ });
            if (approx && HasVectorIndex(ex, s, ctx, out var vidx))
            {
                lines.Add(new PlanLine { Operation = "SORT ORDER BY STOPKEY", Depth = depth++ });
                lines.Add(new PlanLine { Operation = "TABLE ACCESS BY INDEX ROWID", Name = TableName(s), Depth = depth++, Cost = 2 });
                lines.Add(new PlanLine { Operation = "VECTOR INDEX HNSW SCAN", Name = vidx, Depth = depth, Cost = 1, Rows = 5 });
                return;
            }
        }
        if (s.OrderBy.Count > 0) lines.Add(new PlanLine { Operation = s.Fetch != null ? "SORT ORDER BY STOPKEY" : "SORT ORDER BY", Depth = depth++ });
        bool agg = s.GroupBy.Count > 0 || s.Items.Any(i => Executor.ContainsAggregate(i.Expr));
        if (agg) lines.Add(new PlanLine { Operation = s.GroupBy.Count > 0 ? "HASH GROUP BY" : "SORT AGGREGATE", Depth = depth++ });
        if (s.Distinct) lines.Add(new PlanLine { Operation = "HASH UNIQUE", Depth = depth++ });
        if (s.ConnectBy != null) lines.Add(new PlanLine { Operation = "CONNECT BY WITH FILTERING", Depth = depth++ });
        var refs = new List<TableRef>();
        foreach (var f in s.From) Flatten(f, refs);
        if (refs.Count == 0) { lines.Add(new PlanLine { Operation = "FAST DUAL", Depth = depth, Rows = 1, Cost = 2 }); return; }
        if (refs.Count == 1) { PlanRef(ex, refs[0], s.Where, ctx, lines, depth); return; }
        // 結合: 小さな表同士は HASH JOIN、索引付き等価結合は NESTED LOOPS
        var joinLine = new PlanLine { Operation = "HASH JOIN", Depth = depth, Predicate = JoinPredicate(s) };
        bool nl = refs.Count == 2 && refs[1] is NamedTableRef rn && HasIndexOnJoin(ex, rn, s, ctx);
        if (nl) joinLine.Operation = "NESTED LOOPS";
        if (s.From.Any(f => f is JoinTableRef j && j.JoinType is "LEFT" or "RIGHT")) joinLine.Operation += " OUTER";
        lines.Add(joinLine);
        for (int i = 0; i < refs.Count; i++) PlanRef(ex, refs[i], i == 0 ? s.Where : null, ctx, lines, depth + 1, nl && i == 1);
    }

    static void Flatten(TableRef t, List<TableRef> list)
    {
        if (t is JoinTableRef j) { Flatten(j.Left, list); Flatten(j.Right, list); }
        else list.Add(t);
    }

    static string TableName(SelectQuery s) => s.From.FirstOrDefault() is NamedTableRef n ? n.Name : null;

    static string JoinPredicate(SelectQuery s)
    {
        foreach (var f in s.From) if (f is JoinTableRef j && j.On != null) return "access(" + j.On.Text + ")";
        return s.Where != null ? "access(" + s.Where.Text + ")" : null;
    }

    static bool HasVectorIndex(Executor ex, SelectQuery s, ExecContext ctx, out string name)
    {
        name = null;
        if (s.From.FirstOrDefault() is not NamedTableRef n) return false;
        var t = ex.ResolveObject(n.Schema, n.Name, ctx, out _) as Table;
        var owner = ctx.Container.FindUser(t?.Owner ?? "");
        var idx = owner?.Indexes.Values.FirstOrDefault(i => i.TableName == t?.Name && i.IndexType == "VECTOR");
        name = idx?.Name;
        return idx != null;
    }

    static bool HasIndexOnJoin(Executor ex, NamedTableRef r, SelectQuery s, ExecContext ctx)
    {
        var t = ex.ResolveObject(r.Schema, r.Name, ctx, out _) as Table;
        if (t == null) return false;
        var owner = ctx.Container.FindUser(t.Owner);
        var joinText = JoinPredicate(s) ?? "";
        return owner.Indexes.Values.Any(i => i.TableName == t.Name && i.Columns.Count == 1 && joinText.Contains(i.Columns[0]));
    }

    static void PlanRef(Executor ex, TableRef tr, Expr where, ExecContext ctx, List<PlanLine> lines, int depth, bool inner = false)
    {
        if (tr is NamedTableRef n) { PlanAccess(ex, n.Schema, n.Name, where, ctx, lines, depth, inner); return; }
        if (tr is SubqueryTableRef sq)
        {
            lines.Add(new PlanLine { Operation = "VIEW", Name = sq.Alias, Depth = depth });
            PlanQuery(ex, sq.Query, ctx, lines, depth + 1);
        }
    }

    static void PlanAccess(Executor ex, string schema, string name, Expr where, ExecContext ctx, List<PlanLine> lines, int depth, bool inner = false)
    {
        Table t = null;
        try { t = ex.ResolveObject(schema, name, ctx, out var dict) as Table; if (dict != null) { lines.Add(new PlanLine { Operation = "FIXED TABLE FULL", Name = "X$" + name.Replace("V$", "K"), Depth = depth, Rows = dict.Rows.Count, Cost = 0 }); return; } }
        catch { }
        if (name == "DUAL") { lines.Add(new PlanLine { Operation = "FAST DUAL", Depth = depth, Rows = 1, Cost = 2 }); return; }
        if (t == null) { lines.Add(new PlanLine { Operation = "VIEW", Name = name, Depth = depth, Cost = 3 }); return; }
        var owner = ctx.Container.FindUser(t.Owner);
        long rows = t.NumRowsStat >= 0 ? t.NumRowsStat : t.Rows.Count(r => r.Latest?.Values != null);
        // WHERE 句の等価条件で使える索引を探す
        var eqCols = new List<string>();
        CollectEquality(where, eqCols);
        var idx = owner.Indexes.Values.Where(i => i.TableName == t.Name && i.IndexType != "VECTOR" && i.Columns.All(c => eqCols.Contains(c)))
            .OrderByDescending(i => i.Unique).ThenByDescending(i => i.Columns.Count).FirstOrDefault();
        var rangeIdx = idx == null ? owner.Indexes.Values.FirstOrDefault(i => i.TableName == t.Name && i.IndexType != "VECTOR" && where != null && where.Text.Contains(i.Columns[0]) && (where.Text.Contains('<') || where.Text.Contains('>') || where.Text.Contains("BETWEEN"))) : null;
        if (idx != null || rangeIdx != null)
        {
            var ix = idx ?? rangeIdx;
            bool unique = idx != null && ix.Unique;
            long r = unique ? 1 : Math.Max(1, rows / 4);
            lines.Add(new PlanLine { Operation = "TABLE ACCESS BY INDEX ROWID" + (unique ? "" : " BATCHED"), Name = t.Name, Depth = depth, Rows = r, Bytes = r * 38, Cost = unique ? 1 : 2 });
            lines.Add(new PlanLine { Operation = unique ? "INDEX UNIQUE SCAN" : "INDEX RANGE SCAN", Name = ix.Name, Depth = depth + 1, Rows = r, Cost = unique ? 0 : 1, Predicate = "access(" + where?.Text + ")" });
            return;
        }
        long outRows = where == null ? rows : Math.Max(1, rows / 3);
        lines.Add(new PlanLine { Operation = "TABLE ACCESS FULL", Name = t.Name, Depth = depth, Rows = outRows, Bytes = outRows * 38, Cost = 3 + (int)(rows / 200), Predicate = where != null ? "filter(" + where.Text + ")" : null });
    }

    static void CollectEquality(Expr e, List<string> cols)
    {
        switch (e)
        {
            case BinaryExpr { Op: "AND" } b: CollectEquality(b.Left, cols); CollectEquality(b.Right, cols); break;
            case BinaryExpr { Op: "=" } b:
                if (b.Left is ColumnRef l) cols.Add(l.Name);
                if (b.Right is ColumnRef r) cols.Add(r.Name);
                break;
            case InExpr { Operand: ColumnRef c }: cols.Add(c.Name); break;
        }
    }

    /// <summary>DBMS_XPLAN.DISPLAY 形式の文字列。</summary>
    public static string Format(List<PlanLine> lines, string sqlText = null)
    {
        var sb = new StringBuilder();
        long hash = 0;
        foreach (var l in lines) hash = hash * 31 + (l.Operation + l.Name).GetHashCode();
        sb.AppendLine($"Plan hash value: {Math.Abs(hash % 4000000000)}");
        sb.AppendLine();
        int opW = Math.Max(26, lines.Max(l => l.Depth + l.Operation.Length) + 1);
        int nameW = Math.Max(4, lines.Max(l => (l.Name ?? "").Length));
        string sep = "-" + new string('-', 5) + "-" + new string('-', opW + 2) + "-" + new string('-', nameW + 2) + "-" + new string('-', 7) + "-" + new string('-', 7) + "-" + new string('-', 13) + "-" + new string('-', 10) + "-";
        sb.AppendLine(sep);
        sb.AppendLine($"| Id  | {"Operation".PadRight(opW)} | {"Name".PadRight(nameW)} | Rows  | Bytes | Cost (%CPU)| Time     |");
        sb.AppendLine(sep);
        foreach (var l in lines)
        {
            string id = (l.Predicate != null ? "*" : " ") + l.Id.ToString().PadLeft(3);
            string op = (new string(' ', l.Depth) + l.Operation).PadRight(opW);
            string rows = l.Rows > 0 ? FormatK(l.Rows) : "";
            string bytes = l.Bytes > 0 ? FormatK(l.Bytes) : "";
            string cost = $"{Math.Max(l.Cost, 1)}   (0)";
            sb.AppendLine($"|{id} | {op} | {(l.Name ?? "").PadRight(nameW)} | {rows,5} | {bytes,5} | {cost,10}| 00:00:01 |");
        }
        sb.AppendLine(sep);
        var preds = lines.Where(l => l.Predicate != null).ToList();
        if (preds.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Predicate Information (identified by operation id):");
            sb.AppendLine("---------------------------------------------------");
            sb.AppendLine();
            foreach (var l in preds) sb.AppendLine($"{l.Id,4} - {l.Predicate}");
        }
        return sb.ToString().TrimEnd();
    }

    static string FormatK(long v) => v >= 100000 ? (v / 1000) + "K" : v.ToString();

    public static ResultSet PlanTable(Session s)
    {
        var rs = new ResultSet();
        foreach (var (n, t) in new[] { ("ID", DataType.Number), ("OPERATION", DataType.Str(30)), ("OPTIONS", DataType.Str(255)), ("OBJECT_NAME", DataType.Str(128)), ("DEPTH", DataType.Number), ("CARDINALITY", DataType.Number), ("COST", DataType.Number) })
        { rs.Names.Add(n); rs.Types.Add(t); }
        if (!Plans.TryGetValue(s, out var lines)) return rs;
        foreach (var l in lines)
        {
            var parts = l.Operation.Split(' ', 2);
            rs.Rows.Add(new object[] { (decimal)l.Id, parts[0], parts.Length > 1 ? parts[1] : null, l.Name, (decimal)l.Depth, (decimal)l.Rows, (decimal)l.Cost });
        }
        return rs;
    }

    public static string DisplayLast(Session s) =>
        Plans.TryGetValue(s, out var lines) ? Format(lines) : "Error: cannot fetch last explain plan from PLAN_TABLE";
}
