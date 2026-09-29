namespace OracleSim.Engine;

/// <summary>1 文の実行結果。</summary>
public sealed class StatementResult
{
    public string Message;       // "Table created." など(問い合わせは null)
    public ResultSet Rows;       // 問い合わせ結果
    public int RowCount = -1;    // DML の行数
    public string Verb;          // created / updated / deleted / merged
    public Statement Statement;
    public string Feedback => RowCount < 0 ? Message : $"{RowCount} row{(RowCount == 1 ? "" : "s")} {Verb}.";
}

public sealed partial class Executor
{
    static bool IsDdl(Statement st) => st is CreateTableStmt or CreateViewStmt or CreateSequenceStmt or CreateIndexStmt or DropStmt or AlterTableStmt
        or TruncateStmt or RenameStmt or CommentStmt or CreateUserStmt or GrantStmt or CreateDomainStmt or CreatePlsqlStmt or PurgeStmt
        or TablespaceStmt or CreateRestorePointStmt or AnalyzeStmt
        || (st is FlashbackStmt f && !f.Database) || (st is PdbStmt p && p.Action is "CREATE" or "CLONE");

    /// <summary>SQL 文(解析済み)を実行する。</summary>
    public StatementResult Execute(Statement st)
    {
        var s = Session;
        if (!s.Connected) throw Ora.E(1012, "not logged on");
        s.LastSql = st.Sql;
        s.Stat("execute count");
        s.Stat("parse count (total)");
        // インスタンス停止中は SYSDBA の一部操作以外はできない
        if (Server.State == InstanceState.Shutdown)
        {
            var e = Ora.NotAvailable();
            e.Details.Add("Process ID: 0");
            e.Details.Add("Session ID: 0 Serial number: 0");
            throw e;
        }
        bool admin = st is AlterSystemStmt or AlterDatabaseStmt or AlterSessionStmt || st is PdbStmt { Action: not ("CREATE" or "CLONE") } || st is FlashbackStmt { Database: true } || st is CreateRestorePointStmt;
        if (!admin && st is not QueryStmt && Server.State != InstanceState.Open)
            throw Server.State == InstanceState.NoMount ? Ora.NotMounted() : Ora.NotOpen();
        if (!admin && st is not QueryStmt && !s.Container.IsOpen)
            throw Ora.NotOpen();

        _ctx = new ExecContext(s);
        if (IsDdl(st))
        {
            if (s.Container.OpenMode == "READ ONLY" && st is not GrantStmt)
                throw Ora.E(16000, "Attempting to modify database or pluggable database that is open for read-only access.");
            // DDL は実行前と実行後に暗黙コミットする
            if (s.Txn != null)
            {
                Server.Emit("IMPLICIT_COMMIT", "SERVER", "DDL の実行前に暗黙のコミットが行われた(それまでの DML は確定し、ロールバックできなくなる)", s);
                Server.Commit(s);
            }
            var msg = ExecuteDdl(st, _ctx);
            s.Stat("DDL statements");
            Server.NextScn();
            Server.NotifyChanged();
            return new StatementResult { Message = msg, Statement = st };
        }
        var tx = s.Txn;
        int mark = tx?.Undo.Count ?? 0;
        bool startedHere = tx == null;
        try
        {
            var r = ExecuteCore(st, _ctx);
            r.Statement = st;
            return r;
        }
        catch
        {
            // 文レベル・ロールバック(文の途中までの変更だけを取り消す)
            if (s.Txn != null)
            {
                Server.UndoTo(s.Txn, startedHere ? 0 : mark);
                if (startedHere && s.Txn.Undo.Count == 0) s.Txn = null;
            }
            throw;
        }
    }

    /// <summary>PL/SQL 内の SQL を、PL/SQL 変数が見える文脈で実行する。</summary>
    public StatementResult ExecuteInPlsql(Statement st, ExecContext ctx)
    {
        _ctx = ctx;
        var tx = Session.Txn;
        int mark = tx?.Undo.Count ?? 0;
        bool startedHere = tx == null;
        try { return ExecuteCore(st, ctx); }
        catch
        {
            if (Session.Txn != null)
            {
                Server.UndoTo(Session.Txn, startedHere ? 0 : mark);
                if (startedHere && Session.Txn.Undo.Count == 0) Session.Txn = null;
            }
            throw;
        }
    }

    string ExecuteDdl(Statement st, ExecContext ctx) => st switch
    {
        CreateTableStmt c => ExecCreateTable(c, ctx),
        CreateViewStmt v => ExecCreateView(v, ctx),
        CreateSequenceStmt q => ExecCreateSequence(q),
        CreateIndexStmt i => ExecCreateIndex(i, ctx),
        DropStmt d => ExecDrop(d, ctx),
        AlterTableStmt a => ExecAlterTable(a, ctx),
        TruncateStmt t => ExecTruncate(t),
        RenameStmt r => ExecRename(r),
        CommentStmt c => ExecComment(c),
        CreateUserStmt u => ExecCreateUser(u),
        GrantStmt g => ExecGrant(g),
        CreateDomainStmt d => ExecCreateDomain(d),
        CreatePlsqlStmt p => ExecCreatePlsql(p),
        FlashbackStmt f => ExecFlashback(f, ctx),
        PurgeStmt p => ExecPurge(p),
        TablespaceStmt t => ExecTablespace(t),
        CreateRestorePointStmt r => ExecRestorePoint(r),
        PdbStmt p => ExecPdb(p),
        AnalyzeStmt a => "Table analyzed.",
        _ => throw Ora.InvalidSql()
    };

    StatementResult ExecuteCore(Statement st, ExecContext ctx)
    {
        switch (st)
        {
            case QueryStmt q:
            {
                var rs = RunQuery(q.Query, null);
                Session.Stat("rows processed", rs.Rows.Count);
                if (Server.State == InstanceState.Open && rs.Rows.Count > 0 && (q.Query as SelectQuery)?.ForUpdate == null) { }
                return new StatementResult { Rows = rs };
            }
            case InsertStmt i: return new StatementResult { RowCount = ExecInsert(i, ctx), Verb = "created" };
            case UpdateStmt u: return new StatementResult { RowCount = ExecUpdate(u, ctx), Verb = "updated" };
            case DeleteStmt d: return new StatementResult { RowCount = ExecDelete(d, ctx), Verb = "deleted" };
            case MergeStmt m: return new StatementResult { RowCount = ExecMerge(m, ctx), Verb = "merged" };
            case TransactionStmt t:
                switch (t.Action)
                {
                    case "COMMIT":
                        Server.Commit(Session);
                        return new StatementResult { Message = "Commit complete." };
                    case "ROLLBACK":
                        Server.Rollback(Session, t.Savepoint);
                        return new StatementResult { Message = "Rollback complete." };
                    case "SAVEPOINT":
                    {
                        var tx = Session.BeginTxn();
                        tx.Savepoints[t.Savepoint] = tx.Undo.Count;
                        return new StatementResult { Message = "Savepoint created." };
                    }
                    case "SET_TRANSACTION":
                    {
                        if (Session.Txn != null && Session.Txn.Undo.Count > 0) throw Ora.E(1453, "SET TRANSACTION must be first statement of transaction");
                        var tx = Session.BeginTxn();
                        tx.ReadOnly = t.ReadOnly;
                        tx.Serializable = t.Isolation == "SERIALIZABLE" || t.ReadOnly;
                        return new StatementResult { Message = "Transaction set." };
                    }
                }
                break;
            case AlterSessionStmt a: return new StatementResult { Message = ExecAlterSession(a) };
            case AlterSystemStmt a: return new StatementResult { Message = ExecAlterSystem(a) };
            case AlterDatabaseStmt a: return new StatementResult { Message = ExecAlterDatabase(a) };
            case PdbStmt p: return new StatementResult { Message = ExecPdb(p) };
            case FlashbackStmt f: return new StatementResult { Message = ExecFlashback(f, ctx) };
            case CreateRestorePointStmt r: return new StatementResult { Message = ExecRestorePoint(r) };
            case LockTableStmt l: return new StatementResult { Message = ExecLockTable(l, ctx) };
            case PlsqlBlockStmt b:
            {
                var pl = new Plsql(this);
                try { pl.RunBlock(b.Block, null, ctx); }
                catch (OracleException e) when (e.Prefix == "ORA" && !e.Details.Any(d => d.StartsWith("ORA-06512")))
                {
                    e.Details.Add($"ORA-06512: at line {Plsql.LineOf(b.Sql ?? b.Source, pl.LastPos)}");
                    throw;
                }
                catch (Exception e) when (e.GetType().Name == "UserException")
                {
                    var err = Ora.E(6510, "PL/SQL: unhandled user-defined exception");
                    err.Details.Add($"ORA-06512: at line {Plsql.LineOf(b.Sql ?? b.Source, pl.LastPos)}");
                    throw err;
                }
                return new StatementResult { Message = "PL/SQL procedure successfully completed." };
            }
            case CallStmt c:
                new Plsql(this).CallProcedure(c.Call, ctx);
                return new StatementResult { Message = "Call completed." };
            case ExplainStmt e:
                Planner.Explain(this, e.Target, ctx);
                return new StatementResult { Message = "Explained." };
        }
        throw Ora.InvalidSql();
    }

    // ===================== PL/SQL 連携 =====================
    public PlsqlUnit FindPlsqlUnit(string schema, string name, string kind)
    {
        var owner = schema ?? Ctx.CurrentSchema;
        var u = Session.Container.FindUser(owner);
        if (u?.Objects.GetValueOrDefault(name) is PlsqlUnit p && (kind == null || p.Kind == kind)) return p;
        return null;
    }

    object CallUserFunction(PlsqlUnit fn, List<object> args, Scope sc)
    {
        if (!Server.HasObjectPriv(Session.Container, Session.UserName, fn, "EXECUTE")) throw Ora.InvalidIdentifier(fn.Name);
        return new Plsql(this).CallFunction(fn, args, sc.Ctx);
    }

    object EvalPackageFunc(FuncCall f, Scope sc)
    {
        var pkg = f.Schema;
        var args = f.Args.Select(a => Eval(a, sc)).ToList();
        switch ($"{pkg}.{f.Name}")
        {
            case "DBMS_RANDOM.VALUE":
            {
                var r = new Random();
                if (args.Count == 2) { var lo = Val.ToDouble(args[0]); var hi = Val.ToDouble(args[1]); return RoundSig((decimal)(lo + r.NextDouble() * (hi - lo))); }
                return RoundSig((decimal)r.NextDouble());
            }
            case "DBMS_RANDOM.STRING":
            {
                var r = new Random(); int n = (int)Val.ToDecimal(args[1]);
                const string up = "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
                return new string(Enumerable.Range(0, n).Select(_ => up[r.Next(up.Length)]).ToArray());
            }
            case "DBMS_FLASHBACK.GET_SYSTEM_CHANGE_NUMBER": return (decimal)Server.Scn;
            case "DBMS_UTILITY.GET_TIME": return (decimal)(Environment.TickCount64 / 10 % 2147483647);
            case "DBMS_METADATA.GET_DDL": return MetadataDdl(Val.ToStr(args[0]), Val.ToStr(args[1]), args.Count > 2 ? Val.ToStr(args[2]) : null);
            case "DBMS_VECTOR.UTL_TO_EMBEDDING": case "DBMS_VECTOR_CHAIN.UTL_TO_EMBEDDING":
                return ToyEmbedding.Embed(Val.ToStr(args[0], Session));
            case "SYS.DBMS_FLASHBACK.GET_SYSTEM_CHANGE_NUMBER": return (decimal)Server.Scn;
        }
        // スキーマ付きユーザー関数
        var fn = FindPlsqlUnit(pkg, f.Name, "FUNCTION");
        if (fn != null) return CallUserFunction(fn, args, sc);
        throw Ora.InvalidIdentifier($"{pkg}\".\"{f.Name}");
    }

    /// <summary>DBMS_METADATA.GET_DDL の簡易版(表のみ詳細)。</summary>
    string MetadataDdl(string type, string name, string schema)
    {
        var owner = schema ?? Session.CurrentSchema;
        var u = Session.Container.FindUser(owner) ?? throw Ora.UserNotExist(owner);
        var obj = u.Objects.GetValueOrDefault(name);
        if (obj == null) throw Ora.E(31603, $"object \"{name}\" of type {type} not found in schema \"{owner}\"");
        var sb = new System.Text.StringBuilder();
        switch (obj)
        {
            case Table t:
                sb.Append($"\n  CREATE TABLE \"{owner}\".\"{t.Name}\" \n   (");
                var parts = new List<string>();
                foreach (var c in t.Columns)
                    parts.Add($"\t\"{c.Name}\" {c.Type.Display()}{(c.DefaultText != null ? " DEFAULT " + c.DefaultText : "")}{(c.Nullable ? "" : " NOT NULL ENABLE")}");
                foreach (var k in u.Constraints.Values.Where(k => k.TableName == t.Name && !k.IsNotNull))
                {
                    var body = k.Type switch
                    {
                        "P" => $"PRIMARY KEY ({string.Join(", ", k.Columns.Select(x => "\"" + x + "\""))})\n  USING INDEX  ENABLE",
                        "U" => $"UNIQUE ({string.Join(", ", k.Columns.Select(x => "\"" + x + "\""))})\n  USING INDEX  ENABLE",
                        "C" => $"CHECK ({k.CheckText}) ENABLE",
                        "R" => $"FOREIGN KEY ({string.Join(", ", k.Columns.Select(x => "\"" + x + "\""))})\n\t  REFERENCES \"{k.RefOwner}\".\"{k.RefTable}\" ENABLE",
                        _ => ""
                    };
                    parts.Add($"\t CONSTRAINT \"{k.Name}\" {body}");
                }
                sb.Append(string.Join(",\n", parts));
                sb.Append($"\n   ) SEGMENT CREATION {(t.SegmentCreated ? "IMMEDIATE" : "DEFERRED")}\n  TABLESPACE \"{t.Tablespace}\" ");
                return sb.ToString();
            case View v:
                return $"\n  CREATE OR REPLACE FORCE EDITIONABLE VIEW \"{owner}\".\"{v.Name}\" AS \n  {v.QueryText}";
            case Sequence s:
                return $"\n   CREATE SEQUENCE  \"{owner}\".\"{s.Name}\"  MINVALUE {s.MinValue} MAXVALUE {(s.MaxValue == long.MaxValue ? "9999999999999999999999999999" : s.MaxValue.ToString())} INCREMENT BY {s.Increment} START WITH {s.NextValue} CACHE {s.Cache} NOORDER  {(s.Cycle ? "CYCLE" : "NOCYCLE")}  NOKEEP  NOSCALE  GLOBAL ";
            case PlsqlUnit p:
                return "\n  CREATE OR REPLACE EDITIONABLE " + p.Source;
        }
        return "";
    }

    // ===================== トリガー =====================
    object[] FireRowTriggers(Table t, string timing, string evt, object[] oldVals, object[] newVals, ExecContext ctx)
    {
        var owner = (t.Container ?? Session.Container).FindUser(t.Owner);
        var triggers = (t.Container ?? Session.Container).Users.Values.SelectMany(u => u.Objects.Values.OfType<PlsqlUnit>())
            .Where(p => p.Kind == "TRIGGER" && p.Def.TriggerTable == t.Name && (p.Def.TriggerSchema ?? p.Owner) == t.Owner
                        && p.Def.TriggerTiming == timing && p.Def.TriggerEvents.Contains(evt) && p.Status == "VALID").ToList();
        if (triggers.Count == 0) return null;
        var result = newVals;
        foreach (var trg in triggers)
        {
            var rows = new Dictionary<string, object>();
            for (int i = 0; i < t.Columns.Count; i++)
            {
                rows["NEW." + t.Columns[i].Name] = result?[i];
                rows["OLD." + t.Columns[i].Name] = oldVals?[i];
            }
            var saved = ctx.TriggerRows;
            ctx.TriggerRows = rows;
            try
            {
                new Plsql(this).RunTrigger(trg, evt, ctx);
            }
            finally { ctx.TriggerRows = saved; }
            if (timing == "BEFORE" && result != null)
            {
                result = (object[])result.Clone();
                for (int i = 0; i < t.Columns.Count; i++)
                    result[i] = Val.Coerce(rows["NEW." + t.Columns[i].Name], t.Columns[i].Type, Session, t.Owner, t.Name, t.Columns[i].Name);
            }
            Server.Emit("TRIGGER", "SERVER", $"トリガー {trg.Name}({timing} {evt} ON {t.Name} FOR EACH ROW)を実行", Session);
        }
        return result;
    }
}
