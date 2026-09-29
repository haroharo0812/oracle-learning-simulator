namespace OracleSim.Engine;

/// <summary>PL/SQL(学習用サブセット)のインタプリタ。</summary>
public sealed class Plsql
{
    readonly Executor _ex;
    Session S => _ex.Session;
    const int MaxIterations = 200000;

    public Plsql(Executor ex) { _ex = ex; }

    sealed class ExitSignal : Exception { }
    sealed class ContinueSignal : Exception { }
    sealed class ReturnSignal : Exception { public object Value; }
    sealed class UserException : Exception { public string Name; public UserException(string n) : base(n) { Name = n; } }

    internal sealed class CursorState
    {
        public QueryExpr Query;
        public List<object[]> Rows;
        public List<string> Names;
        public int Pos;
        public bool IsOpen;
        public bool? Found;
    }

    /// <summary>変数のフレーム(ブロックごと)。</summary>
    public sealed class Frame
    {
        public Frame Parent;
        public Dictionary<string, object> Vars = new();
        public Dictionary<string, DataType> Types = new();
        public Dictionary<string, Dictionary<string, object>> Records = new();
        internal Dictionary<string, CursorState> Cursors = new();
        public HashSet<string> Exceptions = new();
        public HashSet<string> Constants = new();
        public Session Session;
        public Dictionary<string, object> TriggerRows;
        public int SqlRowCount = -1;
        public OracleException CurrentError;
        public Dictionary<string, bool> TriggerFlags;

        Frame Find(string name)
        {
            for (var f = this; f != null; f = f.Parent)
                if (f.Vars.ContainsKey(name) || f.Records.ContainsKey(name) || f.Cursors.ContainsKey(name)) return f;
            return null;
        }

        public bool TryGet(List<string> parts, out object value)
        {
            value = null;
            var name = parts[0];
            if (name.StartsWith(":"))
            {
                var b = name.Substring(1);
                if (TriggerRows != null && parts.Count == 1 && TriggerRows.TryGetValue(b, out value)) return true;
                if (Session.BindVars.TryGetValue(b, out value)) return true;
                return false;
            }
            // カーソル属性
            if (parts.Count == 2 && parts[1].StartsWith("%"))
            {
                var attr = parts[1].Substring(1);
                if (name == "SQL")
                {
                    var rc = Root.SqlRowCount;
                    value = attr switch
                    {
                        "ROWCOUNT" => rc < 0 ? null : (object)(decimal)rc,
                        "FOUND" => rc < 0 ? null : (object)(rc > 0),
                        "NOTFOUND" => rc < 0 ? null : (object)(rc == 0),
                        _ => false
                    };
                    return true;
                }
                var cf = Find(name);
                if (cf != null && cf.Cursors.TryGetValue(name, out var cs))
                {
                    if (!cs.IsOpen && attr != "ISOPEN") throw Ora.E(1001, "invalid cursor");
                    value = attr switch
                    {
                        "ISOPEN" => cs.IsOpen,
                        "FOUND" => cs.Found,
                        "NOTFOUND" => cs.Found == null ? null : (object)!cs.Found.Value,
                        "ROWCOUNT" => (decimal)cs.Pos,
                        _ => null
                    };
                    return true;
                }
                return false;
            }
            // SQLERRM / SQLCODE(例外ハンドラの中で直前の例外を参照)
            if (parts.Count == 1 && name is "SQLERRM" or "SQLCODE")
            {
                OracleException err = null;
                for (var f = this; f != null && err == null; f = f.Parent) err = f.CurrentError;
                value = name == "SQLCODE" ? (object)(err == null ? 0m : -(decimal)err.Code) : (err == null ? "ORA-0000: normal, successful completion" : err.Message);
                return true;
            }
            // 条件述語(トリガー)
            if (parts.Count == 1 && TriggerFlags != null && TriggerFlags.TryGetValue(name, out var flag)) { value = flag; return true; }
            var fr = Find(name);
            if (fr == null) return false;
            if (parts.Count == 1)
            {
                if (fr.Vars.TryGetValue(name, out value)) return true;
                return false;
            }
            if (parts.Count == 2 && fr.Records.TryGetValue(name, out var rec))
            {
                if (rec.TryGetValue(parts[1], out value)) return true;
                throw Ora.E(6550, $"line 1, column 1:\nPLS-00302: component '{parts[1]}' must be declared");
            }
            return false;
        }

        public void Set(List<string> parts, object v)
        {
            var name = parts[0];
            if (name.StartsWith(":"))
            {
                var b = name.Substring(1);
                if (TriggerRows != null && parts.Count == 2)
                {
                    var key = b + "." + parts[1];
                    if (b == "OLD") throw Ora.E(4085, "cannot change the value of an OLD reference variable");
                    TriggerRows[key] = v;
                    return;
                }
                Session.BindVars[b] = v;
                return;
            }
            var fr = Find(name) ?? throw Ora.E(6550, $"line 1, column 1:\nPLS-00201: identifier '{name}' must be declared");
            if (fr.Constants.Contains(name)) throw Ora.E(6550, $"line 1, column 1:\nPLS-00363: expression '{name}' cannot be used as an assignment target");
            if (parts.Count == 1)
            {
                if (fr.Types.TryGetValue(name, out var t) && t != null) v = CoerceVar(v, t);
                fr.Vars[name] = v;
            }
            else if (fr.Records.TryGetValue(name, out var rec)) rec[parts[1]] = v;
        }

        Frame Root { get { var f = this; while (f.Parent != null) f = f.Parent; return f; } }
        public void SetRowCount(int n) { Root.SqlRowCount = n; }

        static object CoerceVar(object v, DataType t)
        {
            v = Val.Norm(v);
            if (v == null) return null;
            try
            {
                if (t.IsString && t.Length != null && v is string s && Val.ByteLen(s) > t.Length)
                    throw Ora.E(6502, "PL/SQL: value or numeric error: character string buffer too small");
                if (t.Kind == TypeKind.Number && t.Scale == 0 && t.Precision == null)
                    return Math.Round(Val.ToDecimal(v), MidpointRounding.AwayFromZero);
                return Val.Coerce(v, t, null, "", "", "");
            }
            catch (OracleException e) when (e.Code is 1722 or 12899 or 1438)
            {
                throw Ora.E(6502, e.Code == 1722 ? "PL/SQL: value or numeric error: character to number conversion error" : "PL/SQL: value or numeric error: number precision too large");
            }
        }
    }

    // ===================== エントリポイント =====================
    public void RunBlock(PlBlock b, Frame parent, ExecContext ctx)
    {
        var frame = new Frame { Parent = parent, Session = S, TriggerRows = ctx.TriggerRows ?? parent?.TriggerRows, TriggerFlags = parent?.TriggerFlags };
        Exec(b, frame, ctx);
    }

    public void RunTrigger(PlsqlUnit trg, string evt, ExecContext ctx)
    {
        var frame = new Frame
        {
            Session = S, TriggerRows = ctx.TriggerRows,
            TriggerFlags = new Dictionary<string, bool> { ["INSERTING"] = evt == "INSERT", ["UPDATING"] = evt == "UPDATE", ["DELETING"] = evt == "DELETE" }
        };
        var saved = ctx.Plsql;
        try { Exec(trg.Def.Body, frame, ctx); }
        catch (OracleException e)
        {
            e.Details.Add($"ORA-06512: at \"{trg.Owner}.{trg.Name}\", line {LineOf(trg.Source, 0)}");
            e.Details.Add($"ORA-04088: error during execution of trigger '{trg.Owner}.{trg.Name}'");
            throw;
        }
        finally { ctx.Plsql = saved; }
    }

    public object CallFunction(PlsqlUnit fn, List<object> args, ExecContext ctx)
    {
        var frame = BindParams(fn, args, null, ctx, out _);
        var saved = ctx.Plsql;
        try
        {
            Exec(fn.Def.Body, frame, ctx);
            throw Ora.E(6503, "PL/SQL: Function returned without value");
        }
        catch (ReturnSignal r) { return r.Value; }
        finally { ctx.Plsql = saved; }
    }

    /// <summary>EXEC proc(args) / CALL proc(args)。</summary>
    public void CallProcedure(FuncCall call, ExecContext ctx, Frame caller = null)
    {
        // 組み込みパッケージ
        if (TryBuiltinProcedure(call, ctx, caller)) return;
        var unit = _ex.FindPlsqlUnit(call.Schema, call.Name, null);
        if (unit == null || unit.Kind is not ("PROCEDURE" or "FUNCTION"))
        {
            var e = Ora.E(6550, $"line 1, column 7:\nPLS-00201: identifier '{(call.Schema != null ? call.Schema + "." : "")}{call.Name}' must be declared");
            e.Details.Add("ORA-06550: line 1, column 7:\nPL/SQL: Statement ignored");
            throw e;
        }
        if (!S.Server.HasObjectPriv(S.Container, S.UserName, unit, "EXECUTE")) throw Ora.E(6550, $"line 1, column 7:\nPLS-00201: identifier '{call.Name}' must be declared");
        if (unit.Status == "INVALID")
        {
            var e = Ora.E(6550, "line 1, column 7:");
            e.Details.Add($"PLS-00905: object {unit.Owner}.{unit.Name} is invalid");
            e.Details.Add("ORA-06550: line 1, column 7:");
            e.Details.Add("PL/SQL: Statement ignored");
            e.Position = 6;
            throw e;
        }
        var sc = new Scope(ctx) { };
        if (caller != null) ctx.Plsql = caller;
        var args = call.Args.Select(a => _ex.Eval(a, sc)).ToList();
        var frame = BindParams(unit, args, call.NamedArgs?.Select(n => (n.Key, _ex.Eval(n.Value, sc))).ToList(), ctx, out var outParams);
        var saved = ctx.Plsql;
        try { Exec(unit.Def.Body, frame, ctx); }
        catch (ReturnSignal) { }
        catch (OracleException e)
        {
            e.Details.Add($"ORA-06512: at \"{unit.Owner}.{unit.Name}\", line {LineOf(unit.Source, 0)}");
            throw;
        }
        finally { ctx.Plsql = saved; }
        // OUT パラメータを呼び出し元へ
        foreach (var (idx, name) in outParams)
        {
            if (idx < call.Args.Count && call.Args[idx] is ColumnRef cr && caller != null) caller.Set(cr.Parts, frame.Vars[name]);
            else if (idx < call.Args.Count && call.Args[idx] is BindExpr be) S.BindVars[be.Name] = frame.Vars[name];
        }
    }

    Frame BindParams(PlsqlUnit unit, List<object> args, List<(string, object)> named, ExecContext ctx, out List<(int, string)> outParams)
    {
        var frame = new Frame { Session = S };
        outParams = new List<(int, string)>();
        var ps = unit.Def.Params;
        if (args.Count > ps.Count) throw Ora.E(6550, $"line 1, column 7:\nPLS-00306: wrong number or types of arguments in call to '{unit.Name}'");
        for (int i = 0; i < ps.Count; i++)
        {
            object v;
            if (i < args.Count) v = args[i];
            else if (named != null && named.Any(n => n.Item1 == ps[i].Name)) v = named.First(n => n.Item1 == ps[i].Name).Item2;
            else if (ps[i].Default != null) v = _ex.Eval(ps[i].Default, new Scope(ctx));
            else if (ps[i].Mode == "OUT") v = null;
            else throw Ora.E(6550, $"line 1, column 7:\nPLS-00306: wrong number or types of arguments in call to '{unit.Name}'");
            frame.Vars[ps[i].Name] = ps[i].Mode == "OUT" ? null : v;
            frame.Types[ps[i].Name] = null;
            if (ps[i].Mode.Contains("OUT")) outParams.Add((i, ps[i].Name));
            else frame.Constants.Add(ps[i].Name);
        }
        return frame;
    }

    // ===================== ブロック実行 =====================
    void Exec(PlBlock b, Frame frame, ExecContext ctx)
    {
        var savedPl = ctx.Plsql;
        ctx.Plsql = frame;
        try
        {
            Declare(b, frame, ctx);
            try
            {
                ExecList(b.Body, frame, ctx);
            }
            catch (Exception ex) when (ex is OracleException or UserException && b.Handlers.Count > 0)
            {
                var name = ex is UserException ue ? ue.Name : ExceptionName((OracleException)ex);
                var handler = b.Handlers.FirstOrDefault(h => h.Names.Contains(name)) ;
                if (handler.Body == null) handler = b.Handlers.FirstOrDefault(h => h.Names.Contains("OTHERS"));
                if (handler.Body == null) throw;
                _lastError = ex as OracleException ?? Ora.E(6510, "PL/SQL: unhandled user-defined exception");
                frame.CurrentError = _lastError;
                ExecList(handler.Body, frame, ctx);
            }
        }
        finally { ctx.Plsql = savedPl; }
    }

    OracleException _lastError;

    static string ExceptionName(OracleException e) => e.Code switch
    {
        1403 => "NO_DATA_FOUND",
        1422 => "TOO_MANY_ROWS",
        1476 => "ZERO_DIVIDE",
        1 => "DUP_VAL_ON_INDEX",
        6502 => "VALUE_ERROR",
        1722 => "INVALID_NUMBER",
        1001 => "INVALID_CURSOR",
        6511 => "CURSOR_ALREADY_OPEN",
        6530 => "ACCESS_INTO_NULL",
        1017 => "LOGIN_DENIED",
        54 => "RESOURCE_BUSY",
        60 => "DEADLOCK_DETECTED",
        _ => "$" + e.Code
    };

    void Declare(PlBlock b, Frame frame, ExecContext ctx)
    {
        foreach (var d in b.Decls)
        {
            if (d.IsException) { frame.Exceptions.Add(d.Name); continue; }
            if (d.IsCursor) { frame.Cursors[d.Name] = new CursorState { Query = d.CursorQuery }; continue; }
            if (d.RowType)
            {
                var t = ResolveAnchorTable(d.AnchorTable, ctx);
                frame.Records[d.Name] = t.Columns.ToDictionary(c => c.Name, c => (object)null);
                continue;
            }
            DataType type = d.Type;
            if (d.AnchorColumn != null)
            {
                if (d.AnchorTable != null)
                {
                    var t = ResolveAnchorTable(d.AnchorTable, ctx);
                    type = (t.FindColumn(d.AnchorColumn) ?? throw Ora.E(6550, $"PLS-00302: component '{d.AnchorColumn}' must be declared")).Type;
                }
                else type = frame.Types.GetValueOrDefault(d.AnchorColumn);
            }
            frame.Types[d.Name] = type;
            frame.Vars[d.Name] = null;
            if (d.Init != null) frame.Set(new List<string> { d.Name }, _ex.Eval(d.Init, new Scope(ctx)));
            if (d.Constant) frame.Constants.Add(d.Name);
        }
    }

    Table ResolveAnchorTable(string name, ExecContext ctx)
    {
        var dot = name.IndexOf('.');
        var t = (dot > 0 ? _ex.ResolveObject(name.Substring(0, dot), name.Substring(dot + 1), ctx, out _) : _ex.ResolveObject(null, name, ctx, out _)) as Table;
        if (t == null) throw Ora.E(6550, $"line 2, column 3:\nPLS-00201: identifier '{name}' must be declared");
        return t;
    }

    void ExecList(List<PlStmt> list, Frame frame, ExecContext ctx)
    {
        foreach (var st in list) ExecStmt(st, frame, ctx);
    }

    /// <summary>最後に実行を始めた文の位置(ORA-06512 の行番号用)。</summary>
    public int LastPos;

    void ExecStmt(PlStmt st, Frame frame, ExecContext ctx)
    {
        LastPos = st.Pos;
        var sc = new Scope(ctx);
        switch (st)
        {
            case PlNull: return;
            case PlAssign a:
                frame.Set(a.Target, _ex.Eval(a.Value, sc));
                return;
            case PlIf i:
                foreach (var (cond, body) in i.Branches)
                    if (Val.ToBool(_ex.Eval(cond, sc)) == true) { ExecList(body, frame, ctx); return; }
                if (i.Else != null) ExecList(i.Else, frame, ctx);
                return;
            case PlCase c:
            {
                var v = c.Operand != null ? _ex.Eval(c.Operand, sc) : null;
                foreach (var (w, body) in c.Whens)
                {
                    bool hit = c.Operand != null ? Val.Equal(v, _ex.Eval(w, sc), S) : Val.ToBool(_ex.Eval(w, sc)) == true;
                    if (hit) { ExecList(body, frame, ctx); return; }
                }
                if (c.Else != null) { ExecList(c.Else, frame, ctx); return; }
                throw Ora.E(6592, "CASE not found while executing CASE statement");
            }
            case PlLoop l:
            {
                int n = 0;
                try
                {
                    while (true)
                    {
                        if (++n > MaxIterations) throw LoopLimit();
                        try { ExecList(l.Body, frame, ctx); }
                        catch (ContinueSignal) { }
                    }
                }
                catch (ExitSignal) { }
                return;
            }
            case PlWhile w:
            {
                int n = 0;
                try
                {
                    while (Val.ToBool(_ex.Eval(w.Cond, sc)) == true)
                    {
                        if (++n > MaxIterations) throw LoopLimit();
                        try { ExecList(w.Body, frame, ctx); }
                        catch (ContinueSignal) { }
                    }
                }
                catch (ExitSignal) { }
                return;
            }
            case PlForRange f:
            {
                var from = Val.ToDecimal(_ex.Eval(f.From, sc) ?? throw Ora.E(6502, "PL/SQL: value or numeric error"));
                var to = Val.ToDecimal(_ex.Eval(f.To, sc) ?? throw Ora.E(6502, "PL/SQL: value or numeric error"));
                var inner = new Frame { Parent = frame, Session = S, TriggerRows = frame.TriggerRows, TriggerFlags = frame.TriggerFlags };
                inner.Constants.Add(f.Var);
                ctx.Plsql = inner;
                try
                {
                    long lo = (long)Math.Round(from), hi = (long)Math.Round(to);
                    if (hi - lo > MaxIterations) throw LoopLimit();
                    for (long k = f.Reverse ? hi : lo; f.Reverse ? k >= lo : k <= hi; k += f.Reverse ? -1 : 1)
                    {
                        inner.Vars[f.Var] = (decimal)k;
                        try { ExecList(f.Body, inner, ctx); }
                        catch (ContinueSignal) { }
                    }
                }
                catch (ExitSignal) { }
                finally { ctx.Plsql = frame; }
                return;
            }
            case PlForQuery fq:
            {
                QueryExpr q = fq.Query;
                if (fq.CursorName != null)
                {
                    var cs = FindCursor(frame, fq.CursorName);
                    q = cs.Query;
                }
                var rs = _ex.RunQuery(q, new Scope(ctx));
                var inner = new Frame { Parent = frame, Session = S, TriggerRows = frame.TriggerRows, TriggerFlags = frame.TriggerFlags };
                ctx.Plsql = inner;
                int n = 0;
                try
                {
                    foreach (var row in rs.Rows)
                    {
                        if (++n > MaxIterations) throw LoopLimit();
                        var rec = new Dictionary<string, object>();
                        for (int i = 0; i < rs.Names.Count; i++) rec[rs.Names[i]] = row[i];
                        inner.Records[fq.Var] = rec;
                        try { ExecList(fq.Body, inner, ctx); }
                        catch (ContinueSignal) { }
                    }
                }
                catch (ExitSignal) { }
                finally { ctx.Plsql = frame; }
                return;
            }
            case PlExit ex:
                if (ex.When == null || Val.ToBool(_ex.Eval(ex.When, sc)) == true)
                    throw ex.Continue ? new ContinueSignal() : new ExitSignal();
                return;
            case PlReturn r:
                throw new ReturnSignal { Value = r.Value != null ? _ex.Eval(r.Value, sc) : null };
            case PlRaise rz:
                if (rz.Name == null)
                {
                    if (_lastError != null) throw _lastError;
                    throw Ora.E(6510, "PL/SQL: unhandled user-defined exception");
                }
                if (rz.Name == "NO_DATA_FOUND") throw Ora.NoDataFound();
                if (rz.Name == "TOO_MANY_ROWS") throw Ora.TooManyRows();
                if (rz.Name == "ZERO_DIVIDE") throw Ora.DivideByZero();
                if (rz.Name == "VALUE_ERROR") throw Ora.E(6502, "PL/SQL: value or numeric error");
                throw new UserException(rz.Name);
            case PlNested n:
            {
                var inner = new Frame { Parent = frame, Session = S, TriggerRows = frame.TriggerRows, TriggerFlags = frame.TriggerFlags };
                Exec(n.Block, inner, ctx);
                ctx.Plsql = frame;
                return;
            }
            case PlCall c:
                CallFromPlsql(c.Call, frame, ctx);
                return;
            case PlOpenFetchClose o:
            {
                var cs = FindCursor(frame, o.Cursor);
                switch (o.Action)
                {
                    case "OPEN":
                        if (cs.IsOpen) throw Ora.E(6511, "PL/SQL: cursor already open");
                        var rs = _ex.RunQuery(cs.Query, new Scope(ctx));
                        cs.Rows = rs.Rows; cs.Names = rs.Names; cs.Pos = 0; cs.IsOpen = true; cs.Found = null;
                        break;
                    case "FETCH":
                        if (!cs.IsOpen) throw Ora.E(1001, "invalid cursor");
                        if (cs.Pos < cs.Rows.Count)
                        {
                            var row = cs.Rows[cs.Pos++];
                            AssignInto(o.Into, row, cs.Names, frame);
                            cs.Found = true;
                        }
                        else cs.Found = false;
                        break;
                    case "CLOSE":
                        if (!cs.IsOpen) throw Ora.E(1001, "invalid cursor");
                        cs.IsOpen = false;
                        break;
                }
                return;
            }
            case PlExecImmediate ei:
            {
                var text = Val.ToStr(_ex.Eval(ei.Sql, sc), S);
                var stmt = Parser.ParseOne(text);
                var sub = new Executor(S);
                var saved = ctx.Plsql;
                var r = sub.Execute(stmt);
                if (ei.Into != null && r.Rows != null)
                {
                    if (r.Rows.Rows.Count == 0) throw Ora.NoDataFound();
                    if (r.Rows.Rows.Count > 1) throw Ora.TooManyRows();
                    AssignInto(ei.Into, r.Rows.Rows[0], r.Rows.Names, frame);
                }
                frame.SetRowCount(r.RowCount >= 0 ? r.RowCount : r.Rows?.Rows.Count ?? 0);
                ctx.Plsql = saved;
                return;
            }
            case PlSql ps:
            {
                if (ps.Stmt is QueryStmt qs)
                {
                    var rs = _ex.RunQuery(qs.Query, new Scope(ctx));
                    if (rs.Rows.Count == 0) throw Ora.NoDataFound();
                    if (rs.Rows.Count > 1) throw Ora.TooManyRows();
                    AssignInto(ps.Into, rs.Rows[0], rs.Names, frame);
                    frame.SetRowCount(1);
                    return;
                }
                var sub = new Executor(S);
                var subCtx = new ExecContext(S) { Plsql = frame, TriggerRows = ctx.TriggerRows };
                sub.SetContext(subCtx);
                StatementResult r = RunInnerSql(sub, ps.Stmt, subCtx);
                frame.SetRowCount(r.RowCount >= 0 ? r.RowCount : 0);
                return;
            }
        }
        throw Ora.E(6550, "PLS-00103: unsupported statement");
    }

    StatementResult RunInnerSql(Executor sub, Statement st, ExecContext ctx)
    {
        // Execute() は ExecContext を作り直すため、PL/SQL 変数を見せるには内部 API を使う
        return sub.ExecuteInPlsql(st, ctx);
    }

    static OracleException LoopLimit() =>
        Ora.E(20999, "学習シミュレーターの安全装置: ループが 200,000 回を超えたため中断しました(無限ループの可能性)");

    CursorState FindCursor(Frame f, string name)
    {
        for (var x = f; x != null; x = x.Parent)
            if (x.Cursors.TryGetValue(name, out var c)) return c;
        throw Ora.E(6550, $"PLS-00201: identifier '{name}' must be declared");
    }

    void AssignInto(List<string> targets, object[] row, List<string> names, Frame frame)
    {
        if (targets.Count == 1 && row.Length > 1)
        {
            // レコード変数に丸ごと
            var name = targets[0];
            for (var x = frame; x != null; x = x.Parent)
                if (x.Records.TryGetValue(name, out var rec))
                {
                    for (int i = 0; i < names.Count; i++) rec[names[i]] = row[i];
                    return;
                }
            throw Ora.E(6550, "PL/SQL: ORA-00947: not enough values");
        }
        if (targets.Count == 1 && row.Length == 1)
        {
            for (var x = frame; x != null; x = x.Parent)
                if (x.Records.TryGetValue(targets[0], out var rec) && !x.Vars.ContainsKey(targets[0]))
                {
                    rec[names[0]] = row[0];
                    return;
                }
        }
        if (targets.Count != row.Length)
            throw Ora.E(6550, targets.Count < row.Length ? "PL/SQL: ORA-00913: too many values" : "PL/SQL: ORA-00947: not enough values");
        for (int i = 0; i < targets.Count; i++) frame.Set(targets[i].Split('.').ToList(), row[i]);
    }

    void CallFromPlsql(FuncCall call, Frame frame, ExecContext ctx)
    {
        if (call.Schema == null && call.Name == "RAISE_APPLICATION_ERROR")
        {
            var sc = new Scope(ctx);
            int code = (int)Val.ToDecimal(_ex.Eval(call.Args[0], sc));
            var msg = Val.ToStr(_ex.Eval(call.Args[1], sc), S);
            if (code > -20000 || code < -20999) throw Ora.E(21000, $"error number argument to raise_application_error of {code} is out of range");
            throw Ora.E(-code, msg);
        }
        CallProcedure(call, ctx, frame);
        ctx.Plsql = frame;
    }

    bool TryBuiltinProcedure(FuncCall call, ExecContext ctx, Frame frame)
    {
        var sc = new Scope(ctx);
        if (frame != null) ctx.Plsql = frame;
        string Arg(int i) => i < call.Args.Count ? Val.ToStr(_ex.Eval(call.Args[i], sc), S) : null;
        switch ($"{call.Schema}.{call.Name}")
        {
            case "DBMS_OUTPUT.PUT_LINE":
                if (call.Args.Count != 1) throw Ora.E(6550, "PLS-00306: wrong number or types of arguments in call to 'PUT_LINE'");
                if (S.DbmsOutputEnabled) S.DbmsOutput.Append(Arg(0)).Append('\n');
                return true;
            case "DBMS_OUTPUT.PUT":
                if (S.DbmsOutputEnabled) S.DbmsOutput.Append(Arg(0));
                return true;
            case "DBMS_OUTPUT.NEW_LINE":
                if (S.DbmsOutputEnabled) S.DbmsOutput.Append('\n');
                return true;
            case "DBMS_OUTPUT.ENABLE": S.DbmsOutputEnabled = true; return true;
            case "DBMS_OUTPUT.DISABLE": S.DbmsOutputEnabled = false; return true;
            case "DBMS_LOCK.SLEEP": case "DBMS_SESSION.SLEEP": return true;
            case "DBMS_STATS.GATHER_TABLE_STATS":
            {
                var owner = Arg(0)?.ToUpperInvariant() ?? S.CurrentSchema;
                var name = Arg(1)?.ToUpperInvariant();
                var t = S.Container.FindUser(owner)?.Objects.GetValueOrDefault(name) as Table ?? throw Ora.E(20000, $"Unable to analyze TABLE \"{owner}\".\"{name}\", insufficient privileges or does not exist");
                t.NumRowsStat = t.Rows.Count(r => r.Latest?.Values != null);
                t.LastAnalyzed = S.Server.Now();
                S.Server.Emit("STATS", "SERVER", $"DBMS_STATS: {owner}.{name} のオプティマイザ統計を収集(NUM_ROWS={t.NumRowsStat})", S);
                return true;
            }
            case "DBMS_STATS.GATHER_SCHEMA_STATS":
            {
                var owner = Arg(0)?.ToUpperInvariant() ?? S.CurrentSchema;
                foreach (var t in S.Container.FindUser(owner)?.Objects.Values.OfType<Table>() ?? Enumerable.Empty<Table>())
                { t.NumRowsStat = t.Rows.Count(r => r.Latest?.Values != null); t.LastAnalyzed = S.Server.Now(); }
                return true;
            }
            case "DBMS_VECTOR.LOAD_ONNX_MODEL":
                S.Server.Emit("VECTOR", "SERVER", $"(学習用)ONNX モデル {Arg(2) ?? Arg(1)} の読込みをシミュレート。VECTOR_EMBEDDING では内蔵の {ToyEmbedding.ModelName} を使う", S);
                return true;
            case "DBMS_SESSION.SET_IDENTIFIER": case "DBMS_APPLICATION_INFO.SET_MODULE": case "DBMS_APPLICATION_INFO.SET_ACTION":
                return true;
            case "DBMS_FLASHBACK.ENABLE_AT_SYSTEM_CHANGE_NUMBER": case "DBMS_FLASHBACK.DISABLE":
                return true;
        }
        return false;
    }

    public static int LineOf(string source, int pos)
    {
        if (source == null || pos <= 0) return 1;
        int line = 1;
        for (int i = 0; i < pos && i < source.Length; i++) if (source[i] == '\n') line++;
        return line;
    }
}
