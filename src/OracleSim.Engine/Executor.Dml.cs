using System.Text.Json.Nodes;

namespace OracleSim.Engine;

/// <summary>DML(INSERT / UPDATE / DELETE / MERGE)。</summary>
public sealed partial class Executor
{
    // ===================== 対象表の解決 =====================
    Table ResolveDmlTable(string schema, string name, string priv, ExecContext ctx, out View view)
    {
        view = null;
        var obj = ResolveObject(schema, name, ctx, out var dict);
        if (dict != null)
        {
            if (Session.IsSysdba) throw Ora.E(2030, "can only select from fixed tables/views");
            throw Ora.InsufficientPrivileges();
        }
        if (obj is View v)
        {
            if (!Server.HasObjectPriv(ctx.Container, Session.UserName, v, priv))
            {
                if (!Server.HasObjectPriv(ctx.Container, Session.UserName, v, "SELECT")) throw Ora.TableNotExist(schema ?? ctx.CurrentSchema, name);
                throw Ora.InsufficientPrivileges();
            }
            view = v;
            if (v.IsDuality) return null;
            // 単純ビュー(1 表・列参照のみ)は更新可能
            if (v.ReadOnly) throw Ora.E(42399, "cannot perform a DML operation on a read-only view");
            if (v.Query is SelectQuery sq && sq.From.Count == 1 && sq.From[0] is NamedTableRef nt && sq.GroupBy.Count == 0 && !sq.Distinct
                && sq.Items.All(i => i.Expr is ColumnRef || i.Expr is StarExpr))
            {
                var saved = ctx.DefinerSchema;
                ctx.DefinerSchema = v.Owner;
                try { return ResolveDmlTable(nt.Schema, nt.Name, priv, ctx, out _); }
                finally { ctx.DefinerSchema = saved; }
            }
            throw Ora.E(1732, "data manipulation operation not legal on this view");
        }
        if (obj is not Table t)
        {
            if (obj is Sequence) throw Ora.E(2201, "sequence not allowed here");
            throw Ora.TableNotExist(schema ?? ctx.CurrentSchema, name);
        }
        if (ctx.DefinerSchema == null && !Server.HasObjectPriv(ctx.Container, Session.UserName, t, priv))
        {
            if (!Server.HasObjectPriv(ctx.Container, Session.UserName, t, "SELECT")) throw Ora.TableNotExist(schema ?? ctx.CurrentSchema, name);
            throw Ora.InsufficientPrivileges();
        }
        CheckTableAccessible(t, priv);
        if (t.Immutable || t.Blockchain)
        {
            if (priv == "UPDATE") throw Ora.E(5715, "operation not allowed on the blockchain or immutable table");
            if (priv == "DELETE") throw Ora.E(5715, "operation not allowed on the blockchain or immutable table");
        }
        return t;
    }

    void TakeTableLock(Table t, int mode)
    {
        var tx = Session.BeginTxn();
        foreach (var other in Server.Sessions.Where(s => s.Txn != null && s.Txn != tx))
        {
            if (other.Txn.TableLocks.TryGetValue(t, out var m))
            {
                // RX(3) 同士は両立。S(4)/X(6) とは両立しない
                bool conflict = m == 6 || mode == 6 || (m == 4 && mode == 3) || (m == 3 && mode == 4);
                if (conflict) throw new LockWaitException(other.Txn, "enq: TM - contention");
            }
        }
        tx.TableLocks[t] = Math.Max(tx.TableLocks.GetValueOrDefault(t), mode);
    }

    /// <summary>最初の INSERT でセグメントを作る(遅延セグメント作成)。ここで表領域割当て制限を確認する。</summary>
    void EnsureSegment(Table t)
    {
        if (t.SegmentCreated) return;
        var con = t.Container ?? Session.Container;
        var owner = con.FindUser(t.Owner);
        bool ok = t.Owner is "SYS" or "SYSTEM" || owner == null
            || Server.HasSysPriv(con, t.Owner, "UNLIMITED TABLESPACE")
            || owner.Quotas.ContainsKey(t.Tablespace) && owner.Quotas[t.Tablespace] != 0;
        if (!ok)
        {
            Server.Emit("ERROR", "SERVER", $"遅延セグメント作成: 最初の INSERT で {t.Owner}.{t.Name} のセグメント(エクステント)を {t.Tablespace} に確保しようとしたが、{t.Owner} に割当て制限(QUOTA)がない", Session);
            throw Ora.E(1950, $"The user {t.Owner} has insufficient quota on tablespace {t.Tablespace}.");
        }
        t.SegmentCreated = true;
        Server.Emit("SEGMENT", "SERVER", $"遅延セグメント作成: {t.Owner}.{t.Name} の最初のエクステントを表領域 {t.Tablespace} に割り当て", Session);
    }

    // ===================== 行操作の基本 =====================
    Row NewRow(Table t, object[] vals)
    {
        var tx = Session.BeginTxn();
        var r = new Row { Id = t.NextRowId++ };
        r.Block = (int)((r.Id - 1) / t.RowsPerBlock);
        r.PendingTxn = tx;
        r.PendingValues = vals;
        t.Rows.Add(r);
        tx.Undo.Add(new UndoRecord { Table = t, Row = r, RowWasInserted = true, Op = "INSERT" });
        tx.TouchedRows.Add(r);
        Server.TouchBlock(Session, t, r, true);
        Server.GenerateRedo(Session, 120 + RowBytes(vals), null);
        Session.Stat("undo change vector size", 60);
        return r;
    }

    void ModifyRow(Table t, Row r, object[] newVals, bool delete)
    {
        var tx = Session.BeginTxn();
        tx.Undo.Add(new UndoRecord
        {
            Table = t, Row = r, PrevTxn = r.PendingTxn, PrevValues = r.PendingValues, PrevDeleted = r.PendingDeleted,
            PrevLockedOnly = r.LockedOnly, Op = delete ? "DELETE" : "UPDATE"
        });
        var before = CurrentValues(r);
        r.PendingTxn = tx;
        r.LockedOnly = false;
        if (delete) { r.PendingDeleted = true; r.PendingValues = before; }
        else { r.PendingDeleted = false; r.PendingValues = newVals; }
        tx.TouchedRows.Add(r);
        Server.TouchBlock(Session, t, r, true);
        Server.GenerateRedo(Session, 100 + RowBytes(delete ? before : newVals) + RowBytes(before) / 2, null);
        Session.Stat("undo change vector size", 40 + RowBytes(before));
    }

    static long RowBytes(object[] vals)
    {
        if (vals == null) return 0;
        long n = 0;
        foreach (var v in vals)
            n += v switch { null => 1, string s => s.Length + 1, OraVector ov => ov.Values.Length * 4 + 4, OraJson j => j.Text.Length, _ => 8 };
        return n;
    }

    /// <summary>他トランザクションが行をロックしていれば待機。</summary>
    void CheckRowLock(Row r)
    {
        var tx = Session.Txn;
        if (r.PendingTxn != null && r.PendingTxn != tx)
            throw new LockWaitException(r.PendingTxn);
    }

    // ===================== INSERT =====================
    int ExecInsert(InsertStmt st, ExecContext ctx)
    {
        var t = ResolveDmlTable(st.Schema, st.Table, "INSERT", ctx, out var view);
        if (view != null && view.IsDuality) return DualityInsert(view, st, ctx);
        List<string> colNames;
        if (st.Columns != null)
        {
            colNames = st.Columns;
            if (view != null) colNames = MapViewColumns(view, colNames);
            foreach (var c in colNames)
                if (t.FindColumn(c) == null) throw Ora.InvalidIdentifier(c);
            if (colNames.Distinct().Count() != colNames.Count) throw Ora.E(957, "duplicate column name");
        }
        else colNames = (view != null ? MapViewColumns(view, null) : t.Columns.Where(c => !c.Invisible && c.Virtual == null).Select(c => c.Name).ToList());

        var rowsToInsert = new List<List<object>>();
        var scope = new Scope(ctx);
        if (st.Select != null)
        {
            var rs = RunQuery(st.Select, null);
            if (rs.Names.Count > colNames.Count) throw Ora.E(913, "too many values");
            if (rs.Names.Count < colNames.Count) throw Ora.E(947, "not enough values");
            rowsToInsert.AddRange(rs.Rows.Select(r => r.ToList()));
        }
        else
        {
            foreach (var rowExprs in st.Values)
            {
                if (rowExprs.Count == 0) { rowsToInsert.Add(new List<object>()); continue; } // DEFAULT VALUES
                if (rowExprs.Count > colNames.Count) throw Ora.E(913, "too many values");
                if (rowExprs.Count < colNames.Count) throw Ora.E(947, "not enough values");
                ctx.NextvalCache.Clear();
                var vals = new List<object>();
                foreach (var e in rowExprs) vals.Add(e is FuncCall { Name: "$DEFAULT" } ? DefaultMarker.Instance : Eval(e, scope));
                rowsToInsert.Add(vals);
            }
        }
        TakeTableLock(t, 3);
        EnsureSegment(t);
        int count = 0;
        foreach (var provided in rowsToInsert)
        {
            ctx.NextvalCache.Clear();
            var full = new object[t.Columns.Count];
            var explicitSet = new bool[t.Columns.Count];
            for (int i = 0; i < full.Length; i++) full[i] = DefaultMarker.Instance;
            for (int k = 0; k < provided.Count; k++)
            {
                int ci = t.ColumnIndex(colNames[k]);
                full[ci] = provided[k];
                explicitSet[ci] = provided[k] is not DefaultMarker;
            }
            for (int i = 0; i < full.Length; i++)
            {
                var col = t.Columns[i];
                if (col.Virtual != null)
                {
                    if (explicitSet[i]) throw Ora.E(54013, "INSERT operation disallowed on virtual columns");
                    full[i] = null;
                    continue;
                }
                if (col.Identity && col.IdentityAlways && explicitSet[i]) throw Ora.E(32795, "cannot insert into a generated always identity column");
                if (full[i] is DefaultMarker || (col.DefaultOnNull && Val.IsNull(full[i])) || (col.Identity && !col.IdentityAlways && Val.IsNull(full[i]) && !explicitSet[i]))
                    full[i] = ColumnDefault(t, col, ctx);
                full[i] = Val.Coerce(full[i], col.Type, Session, t.Owner, t.Name, col.Name);
            }
            full = FireRowTriggers(t, "BEFORE", "INSERT", null, full, ctx) ?? full;
            ValidateRow(t, full, null, ctx);
            var row = NewRow(t, full);
            FireRowTriggers(t, "AFTER", "INSERT", null, full, ctx);
            count++;
        }
        if (count > 0) Server.Emit("DML", "SERVER", $"INSERT {count} 行: {t.Owner}.{t.Name} のブロックをバッファキャッシュ上で変更し、変更前情報を UNDO に、変更内容を REDO ログバッファに記録", Session, count);
        ReturnInto(st.Returning, st.ReturningInto, t, ctx, count > 0 ? t.Rows[^1] : null);
        return count;
    }

    List<string> MapViewColumns(View v, List<string> cols)
    {
        var sq = (SelectQuery)v.Query;
        var map = new Dictionary<string, string>();
        var names = v.ColumnNames;
        for (int i = 0; i < sq.Items.Count; i++)
        {
            if (sq.Items[i].Expr is ColumnRef cr)
            {
                var vn = names != null && i < names.Count ? names[i] : (sq.Items[i].Alias ?? cr.Name);
                map[vn] = cr.Name;
            }
        }
        if (cols == null) return map.Values.ToList();
        return cols.Select(c => map.TryGetValue(c, out var bc) ? bc : throw Ora.InvalidIdentifier(c)).ToList();
    }

    sealed class DefaultMarker { public static readonly DefaultMarker Instance = new(); }

    object ColumnDefault(Table t, Column col, ExecContext ctx)
    {
        if (col.Identity)
        {
            var seq = (t.Container ?? Session.Container).FindUser(t.Owner)?.Objects.GetValueOrDefault(col.IdentitySequence) as Sequence;
            if (seq != null) return NextSequenceValue(seq);
        }
        if (col.Default != null) return Eval(col.Default, new Scope(ctx));
        return null;
    }

    /// <summary>NOT NULL・CHECK・一意・参照整合性の検査。oldVals は UPDATE 時の更新前。</summary>
    void ValidateRow(Table t, object[] vals, Row self, ExecContext ctx)
    {
        var con = t.Container ?? Session.Container;
        var owner = con.FindUser(t.Owner);
        for (int i = 0; i < t.Columns.Count; i++)
        {
            var c = t.Columns[i];
            if (!c.Nullable && Val.IsNull(vals[i]))
            {
                if (self == null) throw Ora.CannotInsertNull(t.Owner, t.Name, c.Name);
                throw Ora.CannotUpdateToNull(t.Owner, t.Name, c.Name);
            }
        }
        var cons = owner.Constraints.Values.Where(x => x.TableName == t.Name && x.Enabled).ToList();
        foreach (var k in cons.Where(x => x.Type == "C" && !x.IsNotNull))
        {
            var src = new SourceInfo { Alias = t.Name, TableName = t.Name, Columns = t.Columns.Select(c => c.Name).ToList(), Types = t.Columns.Select(c => c.Type).ToList() };
            var sc = new Scope(ctx) { Sources = new List<SourceInfo> { src }, Values = vals };
            var r = Eval(k.Check, sc);
            if (r != null && Val.ToBool(r) == false)
            {
                if (k.Domain != null)
                    throw Ora.E(11534, $"check constraint ({k.Owner}.{k.Name}) involving column {k.Columns.FirstOrDefault()} due to domain constraint {k.DomainOwner}.{k.DomainConstraint} of domain {k.DomainOwner}.{k.Domain} violated");
                throw Ora.E(2290, $"check constraint ({k.Owner}.{k.Name}) violated");
            }
        }
        foreach (var k in cons.Where(x => x.Type is "P" or "U"))
        {
            var idx = k.Columns.Select(t.ColumnIndex).ToArray();
            var key = idx.Select(i => vals[i]).ToArray();
            if (key.All(Val.IsNull)) continue;
            foreach (var r in t.Rows)
            {
                if (r == self) continue;
                bool Match(object[] v) => v != null && idx.Select((ci, j) => (ci, j)).All(p => !Val.IsNull(v[p.ci]) && Val.Equal(v[p.ci], key[p.j], Session) || (Val.IsNull(v[p.ci]) && Val.IsNull(key[p.j]) && false));
                if (r.PendingTxn != null && r.PendingTxn != Session.Txn && !r.LockedOnly)
                {
                    if (Match(r.PendingDeleted ? null : r.PendingValues) || Match(r.Latest?.Values))
                    {
                        Server.Emit("LOCK_WAIT", "SERVER", $"一意キー {k.Name} の値が他のトランザクションの未コミット変更と重なるため、その確定(コミット/ロールバック)を待つ", Session);
                        throw new LockWaitException(r.PendingTxn, "enq: TX - row lock contention");
                    }
                    continue;
                }
                if (Match(CurrentValues(r)))
                {
                    var e = Ora.E(1, $"unique constraint ({k.Owner}.{k.Name}) violated on table {t.Owner}.{t.Name} columns ({string.Join(", ", k.Columns)})");
                    e.Details.Add($"ORA-03301: (ORA-00001 details) row with column values ({string.Join(", ", k.Columns.Select((c, j) => $"{c}:{FormatKeyValue(key[j])}"))}) already exists");
                    throw e;
                }
            }
        }
        foreach (var k in cons.Where(x => x.Type == "R"))
        {
            var idx = k.Columns.Select(t.ColumnIndex).ToArray();
            var key = idx.Select(i => vals[i]).ToArray();
            if (key.Any(Val.IsNull)) continue;
            var pcon = con.FindUser(k.RefOwner)?.Constraints.GetValueOrDefault(k.RefConstraint);
            var pt = con.FindUser(k.RefOwner)?.Objects.GetValueOrDefault(k.RefTable) as Table;
            if (pcon == null || pt == null) continue;
            var pidx = pcon.Columns.Select(pt.ColumnIndex).ToArray();
            bool found = false;
            foreach (var r in pt.Rows)
            {
                bool Match(object[] v) => v != null && pidx.Select((ci, j) => (ci, j)).All(p => Val.Equal(v[p.ci], key[p.j], Session));
                if (r.PendingTxn != null && r.PendingTxn != Session.Txn && !r.LockedOnly)
                {
                    if (Match(r.PendingValues) || Match(r.Latest?.Values)) throw new LockWaitException(r.PendingTxn);
                    continue;
                }
                if (Match(CurrentValues(r))) { found = true; break; }
            }
            if (!found)
            {
                var e = Ora.E(2291, $"integrity constraint ({k.Owner}.{k.Name}) violated - parent key not found");
                throw e;
            }
        }
    }

    static string FormatKeyValue(object v) => v switch
    {
        null => "NULL",
        string s => "'" + s + "'",
        decimal d => Val.NumToString(d),
        _ => Val.ToStr(v)
    };

    /// <summary>親キーの削除・更新時の子表チェック(ON DELETE CASCADE / SET NULL)。</summary>
    void CheckChildren(Table parent, Row r, object[] oldVals, object[] newVals, ExecContext ctx)
    {
        var con = parent.Container ?? Session.Container;
        var pkeys = con.Users.Values.SelectMany(u => u.Constraints.Values)
            .Where(c => c.Owner == parent.Owner && c.TableName == parent.Name && c.Type is "P" or "U").ToList();
        foreach (var pk in pkeys)
        {
            var pidx = pk.Columns.Select(parent.ColumnIndex).ToArray();
            var oldKey = pidx.Select(i => oldVals[i]).ToArray();
            if (newVals != null && pidx.All(i => Val.Equal(oldVals[i], newVals[i], Session) || (Val.IsNull(oldVals[i]) && Val.IsNull(newVals[i])))) continue;
            foreach (var fk in con.Users.Values.SelectMany(u => u.Constraints.Values).Where(c => c.Type == "R" && c.RefOwner == pk.Owner && c.RefConstraint == pk.Name && c.Enabled).ToList())
            {
                var ct = con.FindUser(fk.Owner)?.Objects.GetValueOrDefault(fk.TableName) as Table;
                if (ct == null) continue;
                var cidx = fk.Columns.Select(ct.ColumnIndex).ToArray();
                foreach (var cr in ct.Rows.ToList())
                {
                    if (cr.PendingTxn != null && cr.PendingTxn != Session.Txn && !cr.LockedOnly)
                    {
                        if (cidx.Select((ci, j) => (ci, j)).All(p => Val.Equal(cr.PendingValues?[p.ci], oldKey[p.j], Session))) throw new LockWaitException(cr.PendingTxn);
                        continue;
                    }
                    var cv = CurrentValues(cr);
                    if (cv == null) continue;
                    if (!cidx.Select((ci, j) => (ci, j)).All(p => Val.Equal(cv[p.ci], oldKey[p.j], Session))) continue;
                    if (newVals == null && fk.DeleteRule == "CASCADE")
                    {
                        CheckChildren(ct, cr, cv, null, ctx);
                        ModifyRow(ct, cr, null, true);
                        continue;
                    }
                    if (newVals == null && fk.DeleteRule == "SET NULL")
                    {
                        var nv = (object[])cv.Clone();
                        foreach (var ci in cidx) nv[ci] = null;
                        ModifyRow(ct, cr, nv, false);
                        continue;
                    }
                    throw Ora.E(2292, $"integrity constraint ({fk.Owner}.{fk.Name}) violated - child record found");
                }
            }
        }
    }

    // ===================== UPDATE =====================
    int ExecUpdate(UpdateStmt st, ExecContext ctx)
    {
        var t = ResolveDmlTable(st.Schema, st.Table, "UPDATE", ctx, out var view);
        if (view != null && view.IsDuality) return DualityUpdate(view, st, ctx);
        var alias = st.Alias ?? (view != null ? view.Name : t.Name);
        var targets = CollectTargets(t, alias, st.From, st.Where, ctx, view);
        var setCols = new List<(int[] Idx, Expr Value)>();
        foreach (var (cols, e) in st.Sets)
        {
            var mapped = view != null ? MapViewColumns(view, cols) : cols;
            var idx = mapped.Select(c =>
            {
                int i = t.ColumnIndex(c);
                if (i < 0) throw Ora.InvalidIdentifier(c);
                var col = t.Columns[i];
                if (col.Identity && col.IdentityAlways) throw Ora.E(32796, "cannot update a generated always identity column");
                if (col.Virtual != null) throw Ora.E(54017, "UPDATE operation disallowed on virtual columns");
                return i;
            }).ToArray();
            setCols.Add((idx, e));
        }
        // 先に全対象行のロックを確認(文の原子性)
        foreach (var (r, _) in targets) CheckRowLock(r);
        TakeTableLock(t, 3);
        int count = 0;
        foreach (var (r, sc) in targets)
        {
            ctx.NextvalCache.Clear();
            var old = CurrentValues(r);
            if (old == null) continue;
            var nv = (object[])old.Clone();
            foreach (var (idx, e) in setCols)
            {
                if (idx.Length > 1)
                {
                    var rs = RunQuery(((SubqueryExpr)e).Query, sc);
                    if (rs.Rows.Count > 1) throw Ora.E(1427, "single-row subquery returns more than one row");
                    for (int k = 0; k < idx.Length; k++) nv[idx[k]] = rs.Rows.Count == 0 ? null : rs.Rows[0][k];
                }
                else
                {
                    var col = t.Columns[idx[0]];
                    nv[idx[0]] = e is FuncCall { Name: "$DEFAULT" } ? ColumnDefault(t, col, ctx) : Eval(e, sc);
                }
            }
            for (int i = 0; i < nv.Length; i++)
                nv[i] = t.Columns[i].Virtual != null ? null : Val.Coerce(nv[i], t.Columns[i].Type, Session, t.Owner, t.Name, t.Columns[i].Name);
            nv = FireRowTriggers(t, "BEFORE", "UPDATE", old, nv, ctx) ?? nv;
            ValidateRow(t, nv, r, ctx);
            CheckChildren(t, r, old, nv, ctx);
            ModifyRow(t, r, nv, false);
            FireRowTriggers(t, "AFTER", "UPDATE", old, nv, ctx);
            count++;
        }
        if (count > 0) Server.Emit("DML", "SERVER", $"UPDATE {count} 行: 行ロック(TX)を取得し、変更前の値を UNDO に保存してからバッファ上のブロックを変更。REDO は変更後と UNDO の両方を記録", Session, count);
        ReturnInto(st.Returning, st.ReturningInto, t, ctx, targets.Count > 0 ? targets[^1].Row : null);
        return count;
    }

    /// <summary>UPDATE/DELETE の対象行を集める(23ai の FROM 句による結合にも対応)。</summary>
    List<(Row Row, Scope Sc)> CollectTargets(Table t, string alias, List<TableRef> from, Expr where, ExecContext ctx, View view)
    {
        var src = new SourceInfo
        {
            Alias = alias, TableName = t.Name, Schema = t.Owner, Table = t,
            Columns = t.Columns.Select(c => c.Name).ToList(), Types = t.Columns.Select(c => c.Type).ToList(), Hidden = t.Columns.Select(c => c.Invisible).ToList()
        };
        if (view != null)
        {
            // ビュー列名 → 基表列名の別名を追加(簡易)
            src.Alias = alias;
        }
        var extraSources = new List<SourceInfo>();
        List<RowItem> extraRows = null;
        foreach (var f in from)
        {
            var (ss, items) = BuildFrom(f, null, ctx);
            int off = t.Columns.Count + extraSources.Sum(s => s.Columns.Count);
            foreach (var s in ss) s.Offset += off;
            extraSources.AddRange(ss);
            if (extraRows == null) extraRows = items;
            else extraRows = extraRows.SelectMany(a => items.Select(b => new RowItem { Values = a.Values.Concat(b.Values).ToArray(), Refs = a.Refs.Concat(b.Refs).ToArray() })).ToList();
        }
        var sources = new List<SourceInfo> { src };
        sources.AddRange(extraSources);
        var result = new List<(Row, Scope)>();
        foreach (var r in t.Rows.ToList())
        {
            var cur = CurrentValues(r);
            if (r.PendingTxn != null && r.PendingTxn != Session.Txn && !r.LockedOnly)
            {
                // 他トランザクションが変更中の行: 確定済みの値で条件を評価し、該当すれば待機
                cur = r.Latest?.Values;
            }
            if (cur == null) continue;
            var combos = extraRows == null ? new List<RowItem> { new RowItem { Values = Array.Empty<object>(), Refs = Array.Empty<Row>() } } : extraRows;
            foreach (var ex in combos)
            {
                var sc = new Scope(ctx) { Sources = sources, Values = cur.Concat(ex.Values).ToArray(), RowRefs = new[] { r }.Concat(ex.Refs).ToArray() };
                if (where == null || Val.ToBool(Eval(where, sc)) == true)
                {
                    Server.TouchBlock(Session, t, r, false);
                    result.Add((r, sc));
                    break;
                }
            }
        }
        return result;
    }

    // ===================== DELETE =====================
    int ExecDelete(DeleteStmt st, ExecContext ctx)
    {
        var t = ResolveDmlTable(st.Schema, st.Table, "DELETE", ctx, out var view);
        if (view != null && view.IsDuality) return DualityDelete(view, st, ctx);
        var targets = CollectTargets(t, st.Alias ?? (view?.Name ?? t.Name), st.From, st.Where, ctx, view);
        foreach (var (r, _) in targets) CheckRowLock(r);
        TakeTableLock(t, 3);
        int count = 0;
        foreach (var (r, _) in targets)
        {
            var old = CurrentValues(r);
            if (old == null) continue;
            FireRowTriggers(t, "BEFORE", "DELETE", old, null, ctx);
            CheckChildren(t, r, old, null, ctx);
            ModifyRow(t, r, null, true);
            FireRowTriggers(t, "AFTER", "DELETE", old, null, ctx);
            count++;
        }
        if (count > 0) Server.Emit("DML", "SERVER", $"DELETE {count} 行: 行全体の変更前イメージを UNDO に保存(ロールバックとフラッシュバックに使える)", Session, count);
        return count;
    }

    // ===================== MERGE =====================
    int ExecMerge(MergeStmt st, ExecContext ctx)
    {
        var t = ResolveDmlTable(st.Schema, st.Table, "UPDATE", ctx, out _);
        var alias = st.Alias ?? t.Name;
        var (ssrc, srows) = BuildFrom(st.Source, null, ctx);
        var tsrc = new SourceInfo { Alias = alias, TableName = t.Name, Schema = t.Owner, Table = t, Columns = t.Columns.Select(c => c.Name).ToList(), Types = t.Columns.Select(c => c.Type).ToList() };
        foreach (var s in ssrc) s.Offset += t.Columns.Count;
        var sources = new List<SourceInfo> { tsrc };
        sources.AddRange(ssrc);
        TakeTableLock(t, 3);
        int count = 0;
        var touched = new HashSet<Row>();
        foreach (var s in srows)
        {
            Row match = null; Scope msc = null;
            foreach (var r in t.Rows.ToList())
            {
                var cur = CurrentValues(r);
                if (cur == null) continue;
                var sc = new Scope(ctx) { Sources = sources, Values = cur.Concat(s.Values).ToArray() };
                if (Val.ToBool(Eval(st.On, sc)) == true)
                {
                    if (match != null) throw Ora.E(30926, "unable to get a stable set of rows in the source tables");
                    match = r; msc = sc;
                }
            }
            if (match != null && st.UpdateSets != null)
            {
                if (!touched.Add(match)) throw Ora.E(30926, "unable to get a stable set of rows in the source tables");
                if (st.UpdateWhere != null && Val.ToBool(Eval(st.UpdateWhere, msc)) != true) continue;
                CheckRowLock(match);
                var old = CurrentValues(match);
                var nv = (object[])old.Clone();
                foreach (var (c, e) in st.UpdateSets)
                {
                    int i = t.ColumnIndex(c);
                    if (i < 0) throw Ora.InvalidIdentifier(c);
                    if (st.On.Text.Contains(c)) { }
                    nv[i] = Val.Coerce(Eval(e, msc), t.Columns[i].Type, Session, t.Owner, t.Name, c);
                }
                ValidateRow(t, nv, match, ctx);
                ModifyRow(t, match, nv, false);
                count++;
                if (st.DeleteWhere != null)
                {
                    var dsc = new Scope(ctx) { Sources = sources, Values = nv.Concat(s.Values).ToArray() };
                    if (Val.ToBool(Eval(st.DeleteWhere, dsc)) == true) ModifyRow(t, match, null, true);
                }
            }
            else if (match == null && st.InsertValues != null)
            {
                var sc = new Scope(ctx) { Sources = sources, Values = new object[t.Columns.Count].Concat(s.Values).ToArray() };
                if (st.InsertWhere != null && Val.ToBool(Eval(st.InsertWhere, sc)) != true) continue;
                var cols = st.InsertColumns ?? t.Columns.Select(c => c.Name).ToList();
                if (cols.Count != st.InsertValues.Count) throw Ora.E(cols.Count > st.InsertValues.Count ? 947 : 913, cols.Count > st.InsertValues.Count ? "not enough values" : "too many values");
                var full = new object[t.Columns.Count];
                for (int i = 0; i < full.Length; i++) full[i] = ColumnDefault(t, t.Columns[i], ctx);
                for (int k = 0; k < cols.Count; k++)
                {
                    int ci = t.ColumnIndex(cols[k]);
                    if (ci < 0) throw Ora.InvalidIdentifier(cols[k]);
                    full[ci] = Eval(st.InsertValues[k], sc);
                }
                for (int i = 0; i < full.Length; i++) full[i] = Val.Coerce(full[i], t.Columns[i].Type, Session, t.Owner, t.Name, t.Columns[i].Name);
                EnsureSegment(t);
                ValidateRow(t, full, null, ctx);
                NewRow(t, full);
                count++;
            }
        }
        if (count > 0) Server.Emit("DML", "SERVER", $"MERGE {count} 行: 一致した行は UPDATE、一致しない行は INSERT", Session, count);
        return count;
    }

    void ReturnInto(List<Expr> returning, List<string> into, Table t, ExecContext ctx, Row last)
    {
        if (returning == null || into == null || last == null) return;
        var vals = CurrentValues(last);
        if (vals == null) return;
        var src = new SourceInfo { Alias = t.Name, Columns = t.Columns.Select(c => c.Name).ToList(), Types = t.Columns.Select(c => c.Type).ToList() };
        var sc = new Scope(ctx) { Sources = new List<SourceInfo> { src }, Values = vals };
        for (int i = 0; i < returning.Count && i < into.Count; i++)
        {
            var v = Eval(returning[i], sc);
            if (into[i].StartsWith(":")) Session.BindVars[into[i].Substring(1)] = v;
            else ctx.Plsql?.Set(new List<string>(into[i].Split('.')), v);
        }
    }

    // ===================== 順序 =====================
    object SequenceValue(string schema, string name, bool next, ExecContext ctx)
    {
        var owner = schema ?? ctx.CurrentSchema;
        var seq = ctx.Container.FindUser(owner)?.Objects.GetValueOrDefault(name) as Sequence;
        if (seq == null) throw Ora.SequenceNotExist(owner, name);
        if (!Server.HasObjectPriv(ctx.Container, Session.UserName, seq, "SELECT")) throw Ora.SequenceNotExist(owner, name);
        var key = seq.Owner + "." + seq.Name;
        if (next)
        {
            if (ctx.NextvalCache.TryGetValue(key, out var cached)) return cached;
            var v = NextSequenceValue(seq);
            ctx.NextvalCache[key] = v;
            return v;
        }
        if (!Session.SeqCurrval.TryGetValue(key, out var cur))
            throw Ora.E(8002, $"Sequence {seq.Name}.CURRVAL is not yet defined in this session.");
        return cur;
    }

    decimal NextSequenceValue(Sequence seq)
    {
        var v = seq.NextValue;
        if ((seq.Increment > 0 && v > seq.MaxValue) || (seq.Increment < 0 && v < seq.MinValue))
        {
            if (!seq.Cycle) throw Ora.E(8004, $"sequence {seq.Name}.NEXTVAL exceeds MAXVALUE and cannot be instantiated");
            v = seq.Increment > 0 ? seq.MinValue : seq.MaxValue;
        }
        seq.NextValue = v + seq.Increment;
        if (seq.Cache > 0 && Math.Abs(seq.NextValue - seq.Start) % (seq.Cache * Math.Abs(seq.Increment)) == 0) { }
        Session.SeqCurrval[seq.Owner + "." + seq.Name] = v;
        return v;
    }

    // ===================== JSON デュアリティ・ビュー =====================
    ResultSet DualityQuery(View v, ExecContext ctx)
    {
        var d = v.Duality;
        var t = ResolveDualityTable(d, v.Owner, ctx);
        var rs = new ResultSet { Names = { "DATA" }, Types = { DataType.Json } };
        foreach (var r in t.Rows)
        {
            var vals = VisibleValues(r, ctx.SnapshotScn);
            if (vals == null) continue;
            rs.Rows.Add(new object[] { new OraJson(JsonUtil.ToText(BuildDualityDoc(d, t, vals, v.Owner, ctx))) });
        }
        return rs;
    }

    Table ResolveDualityTable(DualityDef d, string owner, ExecContext ctx)
    {
        var t = ctx.Container.FindUser(d.Schema ?? owner)?.Objects.GetValueOrDefault(d.Table) as Table;
        if (t == null) throw Ora.TableNotExist(d.Schema ?? owner, d.Table);
        return t;
    }

    JsonObject BuildDualityDoc(DualityDef d, Table t, object[] vals, string owner, ExecContext ctx, bool root = true)
    {
        var o = new JsonObject();
        foreach (var (key, col, nested, isArray) in d.Fields)
        {
            if (col != null)
            {
                int i = t.ColumnIndex(col);
                o[key] = i >= 0 ? JsonUtil.ToNode(vals[i]) : null;
                // 実機と同じく、最上位の文書では _id の直後に _metadata(etag と asof)が入る
                if (root && key == "_id")
                    o["_metadata"] = new JsonObject { ["etag"] = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join("|", vals.Select(x => Val.ToStr(x)))))), ["asof"] = Server.Scn.ToString("X16") };
                continue;
            }
            var ct = ResolveDualityTable(nested, owner, ctx);
            var (pcol, ccol) = DualityJoin(nested, t, ct, ctx);
            int pi = t.ColumnIndex(pcol), ci = ct.ColumnIndex(ccol);
            var children = new JsonArray();
            JsonObject single = null;
            foreach (var r in ct.Rows)
            {
                var cv = VisibleValues(r, ctx.SnapshotScn);
                if (cv == null || pi < 0 || ci < 0 || !Val.Equal(cv[ci], vals[pi], Session)) continue;
                var doc = BuildDualityDoc(nested, ct, cv, owner, ctx, false);
                if (isArray) children.Add(doc); else single = doc;
            }
            o[key] = isArray ? children : single;
        }
        return o;
    }

    (string ParentCol, string ChildCol) DualityJoin(DualityDef child, Table parent, Table ct, ExecContext ctx)
    {
        if (child.JoinColumns != null) return (child.JoinColumns[0], child.JoinColumns[1]);
        // 外部キーから推定
        var con = ctx.Container;
        foreach (var fk in con.Users.Values.SelectMany(u => u.Constraints.Values).Where(c => c.Type == "R"))
        {
            if (fk.TableName == ct.Name && fk.RefTable == parent.Name)
            {
                var pk = con.FindUser(fk.RefOwner)?.Constraints.GetValueOrDefault(fk.RefConstraint);
                return (pk?.Columns[0], fk.Columns[0]);
            }
        }
        var common = parent.Columns.Select(c => c.Name).Intersect(ct.Columns.Select(c => c.Name)).FirstOrDefault();
        return (common, common);
    }

    int DualityInsert(View v, InsertStmt st, ExecContext ctx)
    {
        var d = v.Duality;
        if (!d.Tags.Contains("INSERT")) throw Ora.E(40940, $"Cannot insert into JSON Relational Duality View '{v.Name}': Missing INSERT annotation.");
        int n = 0;
        foreach (var rowExprs in st.Values)
        {
            var val = Eval(rowExprs[0], new Scope(ctx));
            var doc = JsonUtil.ParseNode(val is OraJson j ? j.Text : Val.ToStr(val, Session)) as JsonObject
                      ?? throw Ora.E(40441, "JSON syntax error");
            InsertDualityDoc(d, doc, v.Owner, ctx, null, null);
            n++;
        }
        return n;
    }

    void InsertDualityDoc(DualityDef d, JsonObject doc, string owner, ExecContext ctx, string fkCol, object fkVal)
    {
        var t = ResolveDualityTable(d, owner, ctx);
        var full = new object[t.Columns.Count];
        for (int i = 0; i < full.Length; i++) full[i] = ColumnDefault(t, t.Columns[i], ctx);
        foreach (var (key, col, nested, _) in d.Fields)
        {
            if (col == null) continue;
            int i = t.ColumnIndex(col);
            if (i >= 0 && doc.TryGetPropertyValue(key, out var node) && node != null)
                full[i] = node is JsonValue ? JsonUtil.ToScalar(node) : new OraJson(JsonUtil.ToText(node));
        }
        if (fkCol != null) { int fi = t.ColumnIndex(fkCol); if (fi >= 0) full[fi] = fkVal; }
        for (int i = 0; i < full.Length; i++) full[i] = Val.Coerce(full[i], t.Columns[i].Type, Session, t.Owner, t.Name, t.Columns[i].Name);
        TakeTableLock(t, 3);
        EnsureSegment(t);
        ValidateRow(t, full, null, ctx);
        NewRow(t, full);
        foreach (var (key, col, nested, isArray) in d.Fields)
        {
            if (nested == null || !doc.TryGetPropertyValue(key, out var node) || node == null) continue;
            var ct = ResolveDualityTable(nested, owner, ctx);
            var (pcol, ccol) = DualityJoin(nested, t, ct, ctx);
            var pv = full[t.ColumnIndex(pcol)];
            if (node is JsonArray arr) foreach (var item in arr.OfType<JsonObject>()) InsertDualityDoc(nested, item, owner, ctx, ccol, pv);
            else if (node is JsonObject obj) InsertDualityDoc(nested, obj, owner, ctx, ccol, pv);
        }
    }

    int DualityUpdate(View v, UpdateStmt st, ExecContext ctx)
    {
        var d = v.Duality;
        if (!d.Tags.Contains("UPDATE")) throw Ora.E(40940, $"Cannot update JSON Relational Duality View '{v.Name}': Missing UPDATE annotation.");
        var t = ResolveDualityTable(d, v.Owner, ctx);
        int n = 0;
        foreach (var r in t.Rows.ToList())
        {
            var vals = CurrentValues(r);
            if (vals == null) continue;
            var docNode = BuildDualityDoc(d, t, vals, v.Owner, ctx);
            var src = new SourceInfo { Alias = st.Alias ?? v.Name, Columns = { "DATA" }, Types = { DataType.Json } };
            var sc = new Scope(ctx) { Sources = new List<SourceInfo> { src }, Values = new object[] { new OraJson(JsonUtil.ToText(docNode)) } };
            if (st.Where != null && Val.ToBool(Eval(st.Where, sc)) != true) continue;
            var nvj = Eval(st.Sets[0].Value, sc);
            var nd = JsonUtil.ParseNode(nvj is OraJson j ? j.Text : Val.ToStr(nvj, Session)) as JsonObject;
            if (nd == null) continue;
            CheckRowLock(r);
            var nv = (object[])vals.Clone();
            foreach (var (key, col, nested, _) in d.Fields)
            {
                if (col == null || !nd.TryGetPropertyValue(key, out var node)) continue;
                int i = t.ColumnIndex(col);
                nv[i] = Val.Coerce(node == null ? null : JsonUtil.ToScalar(node), t.Columns[i].Type, Session, t.Owner, t.Name, col);
            }
            TakeTableLock(t, 3);
            ValidateRow(t, nv, r, ctx);
            ModifyRow(t, r, nv, false);
            n++;
        }
        return n;
    }

    int DualityDelete(View v, DeleteStmt st, ExecContext ctx)
    {
        var d = v.Duality;
        if (!d.Tags.Contains("DELETE")) throw Ora.E(40940, $"Cannot delete from JSON Relational Duality View '{v.Name}': Missing DELETE annotation.");
        var t = ResolveDualityTable(d, v.Owner, ctx);
        int n = 0;
        foreach (var r in t.Rows.ToList())
        {
            var vals = CurrentValues(r);
            if (vals == null) continue;
            var src = new SourceInfo { Alias = st.Alias ?? v.Name, Columns = { "DATA" }, Types = { DataType.Json } };
            var sc = new Scope(ctx) { Sources = new List<SourceInfo> { src }, Values = new object[] { new OraJson(JsonUtil.ToText(BuildDualityDoc(d, t, vals, v.Owner, ctx))) } };
            if (st.Where != null && Val.ToBool(Eval(st.Where, sc)) != true) continue;
            CheckRowLock(r);
            TakeTableLock(t, 3);
            // 子の配列も削除
            foreach (var (key, col, nested, _) in d.Fields.Where(f => f.Nested != null))
            {
                var ct = ResolveDualityTable(nested, v.Owner, ctx);
                var (pcol, ccol) = DualityJoin(nested, t, ct, ctx);
                int pi = t.ColumnIndex(pcol), ci = ct.ColumnIndex(ccol);
                foreach (var cr in ct.Rows.ToList())
                {
                    var cv = CurrentValues(cr);
                    if (cv != null && Val.Equal(cv[ci], vals[pi], Session)) { CheckRowLock(cr); ModifyRow(ct, cr, null, true); }
                }
            }
            CheckChildren(t, r, vals, null, ctx);
            ModifyRow(t, r, null, true);
            n++;
        }
        return n;
    }
}
