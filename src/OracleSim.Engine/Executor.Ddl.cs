namespace OracleSim.Engine;

/// <summary>DDL(CREATE / ALTER / DROP / TRUNCATE / RENAME / COMMENT / FLASHBACK / PURGE)。</summary>
public sealed partial class Executor
{
    Container Con => Session.Container;

    void RequirePriv(string priv)
    {
        if (!Server.HasSysPriv(Con, Session.UserName, priv)) throw Ora.InsufficientPrivileges();
    }

    /// <summary>自スキーマなら CREATE xxx、他スキーマなら CREATE ANY xxx が必要。</summary>
    User RequireCreate(string schema, string kind)
    {
        var owner = schema ?? Session.CurrentSchema;
        var u = Con.FindUser(owner) ?? throw Ora.UserNotExist(owner);
        if (owner == Session.UserName) RequirePriv("CREATE " + kind);
        else RequirePriv("CREATE ANY " + kind);
        return u;
    }

    void CheckNameFree(User u, string name)
    {
        if (u.Objects.ContainsKey(name)) throw Ora.NameInUse();
    }

    void CheckNoOtherTxnLock(Table t)
    {
        foreach (var s in Server.Sessions)
            if (s.Txn != null && s != Session && s.Txn.TableLocks.ContainsKey(t))
                throw Ora.ResourceBusy();
        if (t.Rows.Any(r => r.PendingTxn != null && r.PendingTxn != Session.Txn)) throw Ora.ResourceBusy();
    }

    static void ValidateName(string name)
    {
        if (name.Length > 128) throw Ora.E(972, "identifier is too long");
    }

    // ===================== CREATE TABLE =====================
    string ExecCreateTable(CreateTableStmt st, ExecContext ctx)
    {
        var u = RequireCreate(st.Schema, "TABLE");
        ValidateName(st.Name);
        if (u.Objects.ContainsKey(st.Name))
        {
            if (st.IfNotExists) return "Table created.";
            throw Ora.NameInUse();
        }
        var t = new Table
        {
            Owner = u.Name, Name = st.Name, ObjectId = Con.NextObjectId++, Created = Server.Now(), LastDdl = Server.Now(), Container = Con,
            Tablespace = st.Tablespace ?? (u.Name is "SYS" or "SYSTEM" ? "SYSTEM" : u.DefaultTablespace),
            Temporary = st.GlobalTemporary, Immutable = st.Immutable, Blockchain = st.Blockchain
        };
        t.DataObjectId = t.ObjectId;
        if (st.Annotations != null) t.Annotations.AddRange(st.Annotations);
        if (!Con.Tablespaces.ContainsKey(t.Tablespace)) throw Ora.E(959, $"tablespace '{t.Tablespace}' does not exist");
        ResultSet asRs = null;
        if (st.AsSelect != null)
        {
            asRs = RunQuery(st.AsSelect, null);
            var defs = st.Columns.Count > 0 ? st.Columns : null;
            for (int i = 0; i < asRs.Names.Count; i++)
            {
                var name = defs != null && i < defs.Count ? defs[i].Name : asRs.Names[i];
                if (!IsValidColumnName(name)) throw Ora.E(998, "must name this expression with a column alias");
                var type = asRs.Types[i];
                if (type.Kind == TypeKind.Unknown) type = DataType.Str(1);
                if (type.Kind == TypeKind.Char && type.Length != null) type = new DataType { Kind = TypeKind.Char, Length = type.Length };
                t.Columns.Add(new Column { Name = name, Type = type, ColumnId = i + 1 });
            }
        }
        var constraints = new List<(ConstraintDef Def, string Col)>();
        int colId = t.Columns.Count;
        foreach (var cd in st.Columns.Where(_ => st.AsSelect == null))
        {
            if (t.FindColumn(cd.Name) != null) { var e = Ora.E(957, "duplicate column name"); throw e; }
            var col = BuildColumn(cd, u, t, ++colId);
            t.Columns.Add(col);
            foreach (var ic in cd.Inline) constraints.Add((ic, cd.Name));
        }
        if (t.Columns.Count > 1000) throw Ora.E(1792, "maximum number of columns in a table or view is 1000");
        foreach (var tc in st.Constraints) constraints.Add((tc, null));
        // 制約の検証を先に行い、成功してから登録
        var newCons = new List<Constraint>();
        var newIdx = new List<Index>();
        foreach (var (def, col) in constraints)
        {
            var c = BuildConstraint(def, t, u, newCons);
            if (c == null) continue;
            newCons.Add(c);
        }
        // 列の NOT NULL 制約(NOT NULL は SYS_C の CHECK 制約として登録される)
        foreach (var col in t.Columns.Where(c => !c.Nullable))
        {
            if (newCons.Any(c => c.IsNotNull && c.Columns[0] == col.Name)) continue;
            newCons.Add(new Constraint { Owner = u.Name, Name = NextConstraintName(), TableName = t.Name, Type = "C", Columns = { col.Name }, Generated = true, IsNotNull = true, CheckText = $"\"{col.Name}\" IS NOT NULL", LastChange = Server.Now() });
        }
        // ドメインの CHECK
        foreach (var col in t.Columns.Where(c => c.Domain != null))
        {
            var dom = FindDomain(col.DomainOwner, col.Domain);
            foreach (var (cname, chk, text) in dom.Def.Checks)
            {
                var expr = SubstituteValue(chk, col.Name);
                newCons.Add(new Constraint { Owner = u.Name, Name = NextConstraintName(), TableName = t.Name, Type = "C", Columns = { col.Name }, Generated = true, Check = expr, CheckText = text.Replace("VALUE", col.Name, StringComparison.OrdinalIgnoreCase), Domain = dom.Name, DomainOwner = dom.Owner, DomainConstraint = cname ?? $"SYS_DOMAIN_C{Con.NextConstraintNo}", LastChange = Server.Now() });
            }
        }
        foreach (var c in newCons.Where(c => c.Type is "P" or "U"))
        {
            if (c.Type == "P") foreach (var cn in c.Columns) t.FindColumn(cn).Nullable = false;
            if (!newIdx.Any(i => i.Columns.SequenceEqual(c.Columns)))
                newIdx.Add(new Index { Owner = u.Name, Name = c.Name, ObjectId = Con.NextObjectId++, TableOwner = u.Name, TableName = t.Name, Columns = c.Columns.ToList(), Unique = true, ConstraintName = c.Name, Created = Server.Now(), LastDdl = Server.Now(), Tablespace = t.Tablespace });
            c.IndexName = c.Name;
            if (u.Indexes.ContainsKey(c.Name)) throw Ora.NameInUse();
        }
        // 主キー列の NOT NULL 制約(PK 自体が NOT NULL を保証するので追加しない)
        foreach (var c in newCons) { if (u.Constraints.ContainsKey(c.Name)) throw Ora.E(2264, "name already used by an existing constraint"); }
        // 登録
        u.Objects[t.Name] = t;
        foreach (var c in newCons) u.Constraints[c.Name] = c;
        foreach (var i in newIdx) u.Indexes[i.Name] = i;
        // IDENTITY 列の順序
        foreach (var cd in st.Columns.Where(c => c.Identity))
        {
            var col = t.FindColumn(cd.Name);
            var seqName = $"ISEQ$$_{t.ObjectId}";
            u.Objects[seqName] = new Sequence { Owner = u.Name, Name = seqName, ObjectId = Con.NextObjectId++, Start = cd.IdentityStart, Increment = cd.IdentityIncrement, NextValue = cd.IdentityStart, Created = Server.Now(), LastDdl = Server.Now(), IsIdentity = true };
            col.IdentitySequence = seqName;
        }
        if (asRs != null && asRs.Rows.Count > 0)
        {
            EnsureSegment(t);
            long scn = Server.NextScn();
            foreach (var row in asRs.Rows)
            {
                var r = new Row { Id = t.NextRowId++ };
                r.Block = (int)((r.Id - 1) / t.RowsPerBlock);
                var vals = row.Select((v, i) => Val.Coerce(v, t.Columns[i].Type, Session, t.Owner, t.Name, t.Columns[i].Name)).ToArray();
                r.Versions.Add(new RowVersion { Scn = scn, Values = vals });
                t.Rows.Add(r);
            }
            Server.GenerateRedo(Session, asRs.Rows.Count * 150L, $"CREATE TABLE AS SELECT で {asRs.Rows.Count} 行をロード");
        }
        else if (Server.Param("deferred_segment_creation") == "FALSE") EnsureSegment(t);
        Server.Emit("DDL", "SERVER", $"DDL: 表 {u.Name}.{t.Name} を作成(データ・ディクショナリを更新。セグメントは最初の INSERT まで作られない=遅延セグメント作成)", Session);
        return "Table created.";
    }

    static bool IsValidColumnName(string n) => n.Length > 0 && (char.IsLetter(n[0]) || n[0] > 127) && n.All(c => char.IsLetterOrDigit(c) || c is '_' or '$' or '#' || c > 127);

    Column BuildColumn(ColumnDef cd, User u, Table t, int colId)
    {
        ValidateName(cd.Name);
        var type = cd.Type;
        string domainOwner = null;
        if (cd.Domain != null)
        {
            var dom = FindDomain(cd.DomainSchema, cd.Domain);
            domainOwner = dom.Owner;
            type ??= dom.Type;
        }
        if (type == null) throw Ora.E(902, "invalid datatype");
        if (type.Kind is TypeKind.Varchar2 or TypeKind.NVarchar2 && type.Length > 4000 && Server.Param("max_string_size") == "STANDARD")
            throw Ora.E(910, "specified length too long for its datatype");
        var col = new Column
        {
            Name = cd.Name, Type = type, Nullable = !cd.NotNull && !cd.Identity, ColumnId = colId, Default = cd.Default, DefaultText = cd.Default?.Text,
            DefaultOnNull = cd.DefaultOnNull, Identity = cd.Identity, IdentityAlways = cd.IdentityAlways, Domain = cd.Domain, DomainOwner = domainOwner,
            Invisible = cd.Invisible, Virtual = cd.Virtual, VirtualText = cd.Virtual?.Text
        };
        if (cd.Domain != null && cd.Default == null)
        {
            var dom = FindDomain(cd.DomainSchema, cd.Domain);
            if (dom.Def.Default != null) { col.Default = dom.Def.Default; col.DefaultText = dom.Def.Default.Text; }
            if (dom.Def.NotNull) col.Nullable = false;
        }
        if (cd.Annotations != null) col.Annotations.AddRange(cd.Annotations);
        return col;
    }

    Domain FindDomain(string schema, string name)
    {
        var owner = schema ?? Session.CurrentSchema;
        if (Con.FindUser(owner)?.Objects.GetValueOrDefault(name) is Domain d) return d;
        // 組み込みドメイン(23ai: email_d など)
        throw Ora.E(11502, $"The domain {name} to be associated does not exist.");
    }

    static Expr SubstituteValue(Expr e, string col)
    {
        // CHECK (VALUE > 0) の VALUE を列名に置き換えた式を作る(再解析で簡単に実現)
        var txt = e.Text;
        var replaced = System.Text.RegularExpressions.Regex.Replace(txt, @"\bVALUE\b", "\"" + col + "\"", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return Parser.ParseExpression(replaced);
    }

    string NextConstraintName() => $"SYS_C00{Con.NextConstraintNo++}";

    Constraint BuildConstraint(ConstraintDef def, Table t, User u, List<Constraint> pending)
    {
        if (def.Type == "N")
        {
            var col = t.FindColumn(def.Columns[0]);
            col.Nullable = false;
            return new Constraint { Owner = u.Name, Name = def.Name ?? NextConstraintName(), TableName = t.Name, Type = "C", Columns = def.Columns.ToList(), Generated = def.Name == null, IsNotNull = true, CheckText = $"\"{col.Name}\" IS NOT NULL", LastChange = Server.Now() };
        }
        foreach (var c in def.Columns)
            if (t.FindColumn(c) == null) throw Ora.InvalidIdentifier(c);
        var con = new Constraint
        {
            Owner = u.Name, Name = def.Name ?? NextConstraintName(), TableName = t.Name, Type = def.Type, Columns = def.Columns.ToList(),
            Generated = def.Name == null, Enabled = !def.Disabled, LastChange = Server.Now()
        };
        switch (def.Type)
        {
            case "P":
                if (pending.Any(p => p.Type == "P") || u.Constraints.Values.Any(p => p.TableName == t.Name && p.Type == "P"))
                    throw Ora.E(2260, "table can have only one primary key");
                break;
            case "C":
                con.Check = def.Check;
                con.CheckText = def.CheckText;
                break;
            case "R":
            {
                var rowner = def.RefSchema ?? u.Name;
                var ru = Con.FindUser(rowner) ?? throw Ora.TableNotExist(rowner, def.RefTable);
                Table rt = def.RefTable == t.Name && rowner == u.Name ? t : ru.Objects.GetValueOrDefault(def.RefTable) as Table;
                if (rt == null) throw Ora.TableNotExist(rowner, def.RefTable);
                var allCons = ru.Constraints.Values.Concat(rt == t ? pending : Enumerable.Empty<Constraint>());
                Constraint target;
                if (def.RefColumns == null)
                {
                    target = allCons.FirstOrDefault(c => c.TableName == rt.Name && c.Type == "P");
                    if (target == null) throw Ora.E(2268, "referenced table does not have a primary key");
                }
                else
                {
                    foreach (var rc in def.RefColumns) if (rt.FindColumn(rc) == null) throw Ora.InvalidIdentifier(rc);
                    target = allCons.FirstOrDefault(c => c.TableName == rt.Name && c.Type is "P" or "U" && c.Columns.SequenceEqual(def.RefColumns));
                    if (target == null)
                    {
                        // 型の不一致を先に検出(実機と同じ順序)
                        for (int i = 0; i < def.Columns.Count && i < def.RefColumns.Count; i++)
                            if (t.FindColumn(def.Columns[i]).Type.IsNumeric != rt.FindColumn(def.RefColumns[i]).Type.IsNumeric)
                                throw Ora.E(2267, "column type incompatible with referenced column type");
                        throw Ora.E(2270, "no matching unique or primary key for this column-list");
                    }
                }
                if (target.Columns.Count != def.Columns.Count) throw Ora.E(2256, "number of referencing columns must match referenced columns");
                for (int i = 0; i < def.Columns.Count; i++)
                    if (t.FindColumn(def.Columns[i]).Type.IsNumeric != rt.FindColumn(target.Columns[i]).Type.IsNumeric)
                        throw Ora.E(2267, "column type incompatible with referenced column type");
                if (rowner != u.Name && !Server.HasObjectPriv(Con, u.Name, rt, "REFERENCES") && !Server.HasSysPriv(Con, u.Name, "REFERENCES ANY TABLE") && u.Name != "SYS")
                    throw Ora.InsufficientPrivileges();
                con.RefOwner = rowner; con.RefTable = rt.Name; con.RefConstraint = target.Name;
                con.DeleteRule = def.OnDelete ?? "NO ACTION";
                break;
            }
        }
        return con;
    }

    // ===================== その他の CREATE =====================
    string ExecCreateView(CreateViewStmt st, ExecContext ctx)
    {
        var u = RequireCreate(st.Schema, "VIEW");
        if (u.Objects.TryGetValue(st.Name, out var existing))
        {
            if (st.IfNotExists) return "View created.";
            if (!st.OrReplace || existing is not View) throw Ora.NameInUse();
        }
        var v = new View { Owner = u.Name, Name = st.Name, ObjectId = existing?.ObjectId ?? Con.NextObjectId++, Created = existing?.Created ?? Server.Now(), LastDdl = Server.Now(), Query = st.Query, QueryText = st.QueryText, ColumnNames = st.Columns, ReadOnly = st.ReadOnly, Duality = st.Duality };
        if (!st.Force)
        {
            // 定義を検証(問い合わせを実行してみる)
            var saved = ctx.DefinerSchema;
            ctx.DefinerSchema = u.Name;
            try
            {
                var rs = v.IsDuality ? DualityQuery(v, ctx) : RunQuery(st.Query, null);
                if (st.Columns != null && st.Columns.Count != rs.Names.Count) throw Ora.E(1730, "invalid number of column names specified");
                if (st.Columns == null && rs.Names.Distinct().Count() != rs.Names.Count) throw Ora.E(957, "duplicate column name");
                if (st.Columns == null && !v.IsDuality && rs.Names.Any(n => !IsValidColumnName(n))) throw Ora.E(998, "must name this expression with a column alias");
            }
            finally { ctx.DefinerSchema = saved; }
        }
        u.Objects[st.Name] = v;
        Server.Emit("DDL", "SERVER", $"DDL: {(v.IsDuality ? "JSON リレーショナル・デュアリティ・ビュー" : "ビュー")} {u.Name}.{v.Name} を作成(定義文だけを辞書に保存。データは持たない)", Session);
        return "View created.";
    }

    string ExecCreateSequence(CreateSequenceStmt st)
    {
        var owner = st.Schema ?? Session.CurrentSchema;
        var u = Con.FindUser(owner) ?? throw Ora.UserNotExist(owner);
        if (st.IsAlter)
        {
            if (u.Objects.GetValueOrDefault(st.Name) is not Sequence s0) throw Ora.SequenceNotExist(owner, st.Name);
            s0.Increment = st.Increment; if (st.MaxValue != null) s0.MaxValue = st.MaxValue.Value; if (st.MinValue != null) s0.MinValue = st.MinValue.Value; s0.Cycle = st.Cycle; s0.Cache = st.Cache;
            s0.LastDdl = Server.Now();
            return "Sequence altered.";
        }
        RequireCreate(st.Schema, "SEQUENCE");
        if (u.Objects.ContainsKey(st.Name)) { if (st.IfNotExists) return "Sequence created."; throw Ora.NameInUse(); }
        var seq = new Sequence
        {
            Owner = u.Name, Name = st.Name, ObjectId = Con.NextObjectId++, Created = Server.Now(), LastDdl = Server.Now(),
            Start = st.Start, Increment = st.Increment, Cache = st.Cache, Cycle = st.Cycle, Order = st.Order,
            MinValue = st.MinValue ?? (st.Increment > 0 ? 1 : long.MinValue), MaxValue = st.MaxValue ?? (st.Increment > 0 ? long.MaxValue : -1),
            NextValue = st.Start
        };
        u.Objects[st.Name] = seq;
        return "Sequence created.";
    }

    string ExecCreateIndex(CreateIndexStmt st, ExecContext ctx)
    {
        var towner = st.TableSchema ?? Session.CurrentSchema;
        var tu = Con.FindUser(towner) ?? throw Ora.TableNotExist(towner, st.Table);
        var t = tu.Objects.GetValueOrDefault(st.Table) as Table ?? throw Ora.TableNotExist(towner, st.Table);
        var owner = st.Schema ?? towner;
        var u = Con.FindUser(owner);
        if (owner != Session.UserName || towner != Session.UserName) { if (!Server.HasSysPriv(Con, Session.UserName, "CREATE ANY INDEX") && !(towner == Session.UserName)) throw Ora.InsufficientPrivileges(); }
        if (u.Indexes.ContainsKey(st.Name)) { if (st.IfNotExists) return "Index created."; throw Ora.NameInUse(); }
        foreach (var c in st.Columns) if (t.FindColumn(c) == null && !c.Contains('(')) throw Ora.InvalidIdentifier(c);
        if (u.Indexes.Values.Any(i => i.TableName == t.Name && i.Columns.SequenceEqual(st.Columns) && !st.Vector))
            throw Ora.E(1408, "such column list already indexed");
        if (st.Vector)
        {
            var col = t.FindColumn(st.Columns[0]);
            if (col?.Type.Kind != TypeKind.Vector) throw Ora.E(51801, "Vector index can only be created on a VECTOR column.");
            // HNSW(INMEMORY NEIGHBOR GRAPH)は SGA のベクトル・プールに作られる。Free の既定(0)では確保できない(実機で確認)
            if ((st.VectorOrg ?? "INMEMORY NEIGHBOR GRAPH") == "INMEMORY NEIGHBOR GRAPH" && Server.VectorMemory == 0)
            {
                Server.Emit("ERROR", "SERVER", "HNSW 索引はベクトル・プール(VECTOR_MEMORY_SIZE)に作られるが、0 のため確保できない。SPFILE に設定してインスタンスを再起動する必要がある(IVF 索引ならプール不要)", Session);
                throw Ora.E(51962, "The vector memory area is out of space for the current container.");
            }
        }
        if (st.Unique)
        {
            var idx = st.Columns.Select(t.ColumnIndex).ToArray();
            var seen = new List<object[]>();
            foreach (var r in t.Rows)
            {
                var v = CurrentValues(r);
                if (v == null) continue;
                var key = idx.Select(i => v[i]).ToArray();
                if (key.All(Val.IsNull)) continue;
                if (seen.Any(k => RowEq(k, key))) throw Ora.E(1452, "cannot CREATE UNIQUE INDEX; duplicate keys found");
                seen.Add(key);
            }
        }
        u.Indexes[st.Name] = new Index
        {
            Owner = owner, Name = st.Name, ObjectId = Con.NextObjectId++, TableOwner = towner, TableName = t.Name, Columns = st.Columns.ToList(),
            Unique = st.Unique, IndexType = st.Vector ? "VECTOR" : st.Bitmap ? "BITMAP" : "NORMAL", VectorOrg = st.VectorOrg,
            Distance = st.Distance ?? (st.Vector ? "COSINE" : null), TargetAccuracy = st.TargetAccuracy, Created = Server.Now(), LastDdl = Server.Now(),
            Tablespace = st.Tablespace ?? t.Tablespace
        };
        Server.Emit("DDL", "SERVER", st.Vector
            ? $"ベクトル索引 {st.Name}({st.VectorOrg ?? "INMEMORY NEIGHBOR GRAPH"}, DISTANCE {st.Distance ?? "COSINE"}) を作成: 近似検索(FETCH APPROX)で使われる"
            : $"索引 {st.Name} を作成: {t.Name} の全行を読み、キー順に並べた B-tree セグメントを作成", Session);
        return "Index created.";
    }

    string ExecCreateDomain(CreateDomainStmt st)
    {
        var u = RequireCreate(st.Schema, "DOMAIN");
        if (u.Objects.ContainsKey(st.Name)) { if (st.IfNotExists) return "Domain created."; throw Ora.NameInUse(); }
        u.Objects[st.Name] = new Domain { Owner = u.Name, Name = st.Name, ObjectId = Con.NextObjectId++, Created = Server.Now(), LastDdl = Server.Now(), Def = st };
        return "Domain created.";
    }

    string ExecCreatePlsql(CreatePlsqlStmt st)
    {
        var owner = st.Schema ?? Session.CurrentSchema;
        var u = Con.FindUser(owner) ?? throw Ora.UserNotExist(owner);
        RequireCreate(st.Schema, st.ObjectType == "TRIGGER" ? "TRIGGER" : "PROCEDURE");
        if (u.Objects.TryGetValue(st.Name, out var ex))
        {
            if (!st.OrReplace || ex is not PlsqlUnit) throw Ora.NameInUse();
        }
        var unit = new PlsqlUnit { Owner = owner, Name = st.Name, Kind = st.ObjectType, ObjectId = ex?.ObjectId ?? Con.NextObjectId++, Created = ex?.Created ?? Server.Now(), LastDdl = Server.Now(), Def = st, Source = st.Source };
        if (st.ObjectType == "TRIGGER")
        {
            var tt = Con.FindUser(st.TriggerSchema ?? owner)?.Objects.GetValueOrDefault(st.TriggerTable) as Table;
            if (tt == null) throw Ora.TableNotExist(st.TriggerSchema ?? owner, st.TriggerTable);
        }
        u.Objects[st.Name] = unit;
        var kind = st.ObjectType switch { "PROCEDURE" => "Procedure", "FUNCTION" => "Function", _ => "Trigger" };
        // 簡易コンパイル: 未宣言の識別子があれば INVALID として作成(実機と同じ)
        unit.Errors = PlsqlChecker.Check(this, st, st.SourcePos);
        unit.Status = unit.Errors.Count > 0 ? "INVALID" : "VALID";
        if (unit.Errors.Count > 0) return $"Warning: {kind} created with compilation errors.";
        return $"{kind} created.";
    }

    // ===================== DROP =====================
    string ExecDrop(DropStmt st, ExecContext ctx)
    {
        switch (st.ObjectType)
        {
            case "USER": return DropUser(st);
            case "ROLE":
            {
                RequirePriv("DROP ANY ROLE");
                if (!Con.Roles.Remove(st.Name)) { if (st.IfExists) return "Role dropped."; throw Ora.E(1919, $"role '{st.Name}' does not exist"); }
                Con.Grants.RemoveAll(g => g.Grantee == st.Name || (g.IsRole && g.Privilege == st.Name));
                return "Role dropped.";
            }
            case "TABLESPACE": return DropTablespace(st);
            case "PLUGGABLE DATABASE": return DropPdb(st);
        }
        var owner = st.Schema ?? Session.CurrentSchema;
        var u = Con.FindUser(owner);
        if (st.ObjectType == "INDEX")
        {
            if (u == null || !u.Indexes.TryGetValue(st.Name, out var ix))
            {
                if (st.IfExists) return "Index dropped.";
                throw Ora.E(1418, "specified index does not exist");
            }
            if (ix.ConstraintName != null) throw Ora.E(2429, "cannot drop index used for enforcement of unique/primary key");
            u.Indexes.Remove(st.Name);
            return "Index dropped.";
        }
        var obj = u?.Objects.GetValueOrDefault(st.Name);
        string kindMsg = st.ObjectType switch
        {
            "TABLE" => "Table", "VIEW" => "View", "SEQUENCE" => "Sequence", "PROCEDURE" => "Procedure",
            "FUNCTION" => "Function", "TRIGGER" => "Trigger", "DOMAIN" => "Domain", _ => st.ObjectType
        };
        bool typeOk = obj != null && (obj.ObjectType == st.ObjectType || (st.ObjectType == "VIEW" && obj is View));
        if (!typeOk)
        {
            if (st.IfExists) return $"{kindMsg} dropped.";
            throw st.ObjectType switch
            {
                "TABLE" or "VIEW" => Ora.TableNotExist(owner, st.Name),
                "SEQUENCE" => Ora.SequenceNotExist(owner, st.Name),
                "DOMAIN" => Ora.E(11502, $"The domain {st.Name} to be dropped does not exist."),
                _ => Ora.E(4043, $"Object {st.Name} does not exist.")
            };
        }
        if (owner != Session.UserName) RequirePriv("DROP ANY " + (st.ObjectType == "FUNCTION" ? "PROCEDURE" : st.ObjectType));
        if (obj is Table t)
        {
            CheckNoOtherTxnLock(t);
            var refs = u.Constraints.Values.Concat(Con.Users.Values.SelectMany(x => x.Constraints.Values))
                .Where(c => c.Type == "R" && c.RefOwner == t.Owner && c.RefTable == t.Name && c.TableName != t.Name).Distinct().ToList();
            if (refs.Count > 0 && !st.Cascade) throw Ora.E(2449, "unique/primary keys in table referenced by foreign keys");
            foreach (var fk in refs) Con.FindUser(fk.Owner).Constraints.Remove(fk.Name);
            bool useBin = !st.Purge && Server.Param("recyclebin")?.ToUpperInvariant() == "ON" && t.Tablespace != "SYSTEM" && owner != "SYS";
            u.Objects.Remove(t.Name);
            var idx = u.Indexes.Values.Where(i => i.TableName == t.Name).ToList();
            var cons = u.Constraints.Values.Where(c => c.TableName == t.Name).ToList();
            foreach (var i in idx) u.Indexes.Remove(i.Name);
            foreach (var c in cons) u.Constraints.Remove(c.Name);
            if (useBin)
            {
                var bin = BinName();
                var e = new RecycleBinEntry { Owner = owner, ObjectName = bin, OriginalName = t.Name, DropTime = Server.Now(), DropScn = Server.NextScn(), Tablespace = t.Tablespace, Object = t, Indexes = idx, Constraints = cons };
                Con.RecycleBin.Add(e);
                foreach (var i in idx) Con.RecycleBin.Add(new RecycleBinEntry { Owner = owner, ObjectName = BinName(), OriginalName = i.Name, Type = "INDEX", DropTime = e.DropTime, DropScn = e.DropScn, Tablespace = i.Tablespace, CanUndrop = false, Object = i });
                t.Name = bin;
                Server.Emit("DDL", "SERVER", $"DROP TABLE: 表 {owner}.{e.OriginalName} はごみ箱(RECYCLEBIN)に {bin} として移動。領域はまだ解放されていない → FLASHBACK TABLE ... TO BEFORE DROP で復元できる", Session);
            }
            else Server.Emit("DDL", "SERVER", $"DROP TABLE {(st.Purge ? "PURGE" : "")}: 表 {owner}.{t.Name} を完全に削除し領域を解放{(owner == "SYS" || t.Tablespace == "SYSTEM" ? "(SYSTEM 表領域のオブジェクトはごみ箱に入らない)" : "")}", Session);
            // 依存するトリガーも削除
            foreach (var trg in u.Objects.Values.OfType<PlsqlUnit>().Where(p => p.Kind == "TRIGGER" && p.Def.TriggerTable == st.Name).ToList()) u.Objects.Remove(trg.Name);
            return "Table dropped.";
        }
        u.Objects.Remove(st.Name);
        if (obj is Domain)
        {
            // 列の関連付けを解除
        }
        return $"{kindMsg} dropped.";
    }

    string BinName()
    {
        var bytes = new byte[16];
        new Random().NextBytes(bytes);
        return "BIN$" + Convert.ToBase64String(bytes).Substring(0, 22) + "==$0";
    }

    string DropUser(DropStmt st)
    {
        RequirePriv("DROP USER");
        var u = Con.FindUser(st.Name);
        if (u == null) { if (st.IfExists) return "User dropped."; throw Ora.UserNotExist(st.Name); }
        if (u.OracleMaintained) throw Ora.E(28014, "cannot drop administrative user or role");
        if (Server.Sessions.Any(s => s.Container == Con && s.UserName == u.Name && s != Session))
            throw Ora.E(1940, "cannot drop a user who is currently connected");
        if ((u.Objects.Count > 0 || u.Indexes.Count > 0) && !st.Cascade)
            throw Ora.E(1922, $"CASCADE must be specified to drop '{u.Name}'");
        Con.Users.Remove(u.Name);
        Con.Grants.RemoveAll(g => g.Grantee == u.Name || g.Owner == u.Name);
        Con.RecycleBin.RemoveAll(r => r.Owner == u.Name);
        return "User dropped.";
    }

    // ===================== ALTER TABLE =====================
    string ExecAlterTable(AlterTableStmt st, ExecContext ctx)
    {
        if (st.Action is "INDEX_NOP") return "Index altered.";
        if (st.Action is "COMPILE_NOP") return "Procedure altered.";
        var owner = st.Schema ?? Session.CurrentSchema;
        var u = Con.FindUser(owner);
        if (u?.Objects.GetValueOrDefault(st.Name) is not Table t)
        {
            if (st.IfExists) return "Table altered.";
            throw Ora.TableNotExist(owner, st.Name);
        }
        if (owner != Session.UserName) RequirePriv("ALTER ANY TABLE");
        CheckNoOtherTxnLock(t);
        t.LastDdl = Server.Now();
        switch (st.Action)
        {
            case "ADD_COLUMN":
                foreach (var cd in st.Columns)
                {
                    if (t.FindColumn(cd.Name) != null)
                    {
                        if (st.IfNotExists) continue;
                        throw Ora.E(1430, "column being added already exists in table");
                    }
                    var col = BuildColumn(cd, u, t, t.Columns.Count + 1);
                    bool hasRows = t.Rows.Any(r => CurrentValues(r) != null);
                    if (!col.Nullable && hasRows && col.Default == null) throw Ora.E(1758, "table must be empty to add mandatory (NOT NULL) column");
                    t.Columns.Add(col);
                    object dv = col.Default != null ? Val.Coerce(Eval(col.Default, new Scope(ctx)), col.Type, Session, t.Owner, t.Name, col.Name) : null;
                    foreach (var r in t.Rows)
                    {
                        foreach (var v in r.Versions) if (v.Values != null) v.Values = v.Values.Append(dv).ToArray();
                        if (r.PendingValues != null) r.PendingValues = r.PendingValues.Append(dv).ToArray();
                    }
                    foreach (var ic in cd.Inline)
                    {
                        var c = BuildConstraint(ic, t, u, new List<Constraint>());
                        u.Constraints[c.Name] = c;
                    }
                    if (!col.Nullable && !u.Constraints.Values.Any(c => c.TableName == t.Name && c.IsNotNull && c.Columns[0] == col.Name))
                        u.Constraints[NextConstraintName()] = new Constraint { Owner = u.Name, Name = $"SYS_C00{Con.NextConstraintNo - 1}", TableName = t.Name, Type = "C", Columns = { col.Name }, IsNotNull = true, Generated = true, CheckText = $"\"{col.Name}\" IS NOT NULL" };
                }
                return "Table altered.";
            case "MODIFY_COLUMN":
                foreach (var cd in st.Columns)
                {
                    var col = t.FindColumn(cd.Name) ?? throw Ora.InvalidIdentifier(cd.Name);
                    if (cd.Type != null)
                    {
                        var hasData = t.Rows.Any(r => { var v = CurrentValues(r); return v != null && v[t.ColumnIndex(col.Name)] != null; });
                        if (hasData && (cd.Type.IsNumeric != col.Type.IsNumeric || cd.Type.IsDate != col.Type.IsDate))
                            throw Ora.E(1439, "column to be modified must be empty to change datatype");
                        if (hasData && cd.Type.IsString && cd.Type.Length < col.Type.Length)
                        {
                            int ci = t.ColumnIndex(col.Name);
                            if (t.Rows.Any(r => CurrentValues(r)?[ci] is string s && Val.ByteLen(s) > cd.Type.Length))
                                throw Ora.E(1441, "cannot decrease column length because some value is too big");
                        }
                        col.Type = cd.Type;
                    }
                    if (cd.Default != null) { col.Default = cd.Default; col.DefaultText = cd.Default.Text; }
                    if (cd.NotNull)
                    {
                        int ci = t.ColumnIndex(col.Name);
                        if (t.Rows.Any(r => { var v = CurrentValues(r); return v != null && Val.IsNull(v[ci]); }))
                            throw Ora.E(2296, "cannot enable (" + owner + ".) - null values found");
                        col.Nullable = false;
                        var nn = NextConstraintName();
                        u.Constraints[nn] = new Constraint { Owner = u.Name, Name = nn, TableName = t.Name, Type = "C", Columns = { col.Name }, IsNotNull = true, Generated = true, CheckText = $"\"{col.Name}\" IS NOT NULL" };
                    }
                    if (cd.Inline.Count == 0 && !cd.NotNull && cd.Type == null && cd.Default == null)
                    {
                        // MODIFY col NULL
                        col.Nullable = true;
                        foreach (var k in u.Constraints.Values.Where(c => c.TableName == t.Name && c.IsNotNull && c.Columns[0] == col.Name).ToList()) u.Constraints.Remove(k.Name);
                    }
                    if (cd.Invisible) col.Invisible = true;
                }
                return "Table altered.";
            case "DROP_COLUMN":
                foreach (var n in st.Names)
                {
                    int ci = t.ColumnIndex(n);
                    if (ci < 0) { if (st.IfExists) continue; throw Ora.InvalidIdentifier(n); }
                    if (t.Columns.Count == 1) throw Ora.E(12983, "cannot drop all columns in a table");
                    if (u.Constraints.Values.Any(c => c.TableName == t.Name && c.Type == "P" && c.Columns.Contains(n)) &&
                        Con.Users.Values.SelectMany(x => x.Constraints.Values).Any(c => c.Type == "R" && c.RefTable == t.Name))
                        throw Ora.E(12992, "cannot drop parent key column");
                    t.Columns.RemoveAt(ci);
                    for (int i = 0; i < t.Columns.Count; i++) t.Columns[i].ColumnId = i + 1;
                    foreach (var r in t.Rows)
                    {
                        foreach (var v in r.Versions) if (v.Values != null) v.Values = v.Values.Where((_, i) => i != ci).ToArray();
                        if (r.PendingValues != null) r.PendingValues = r.PendingValues.Where((_, i) => i != ci).ToArray();
                    }
                    foreach (var c in u.Constraints.Values.Where(c => c.TableName == t.Name && c.Columns.Contains(n)).ToList()) u.Constraints.Remove(c.Name);
                    foreach (var i in u.Indexes.Values.Where(i => i.TableName == t.Name && i.Columns.Contains(n)).ToList()) u.Indexes.Remove(i.Name);
                }
                return "Table altered.";
            case "ADD_CONSTRAINT":
            {
                var c = BuildConstraint(st.Constraint, t, u, new List<Constraint>());
                if (c.Name != null && u.Constraints.ContainsKey(c.Name)) throw Ora.E(2264, "name already used by an existing constraint");
                ValidateExistingData(t, c, ctx);
                u.Constraints[c.Name] = c;
                if (c.Type is "P" or "U")
                {
                    if (c.Type == "P") foreach (var cn in c.Columns) t.FindColumn(cn).Nullable = false;
                    if (!u.Indexes.Values.Any(i => i.TableName == t.Name && i.Columns.SequenceEqual(c.Columns)))
                        u.Indexes[c.Name] = new Index { Owner = u.Name, Name = c.Name, ObjectId = Con.NextObjectId++, TableOwner = u.Name, TableName = t.Name, Columns = c.Columns.ToList(), Unique = true, ConstraintName = c.Name, Created = Server.Now(), LastDdl = Server.Now() };
                    c.IndexName = c.Name;
                }
                return "Table altered.";
            }
            case "DROP_CONSTRAINT": case "DROP_PK":
            {
                var c = st.Action == "DROP_PK" ? u.Constraints.Values.FirstOrDefault(x => x.TableName == t.Name && x.Type == "P")
                                               : u.Constraints.GetValueOrDefault(st.Names[0]);
                if (c == null || c.TableName != t.Name) throw Ora.E(2443, $"Cannot drop constraint  - nonexistent constraint");
                u.Constraints.Remove(c.Name);
                if (c.IndexName != null) u.Indexes.Remove(c.IndexName);
                if (c.IsNotNull) t.FindColumn(c.Columns[0]).Nullable = true;
                return "Table altered.";
            }
            case "ENABLE_CONSTRAINT": case "DISABLE_CONSTRAINT":
            {
                var c = u.Constraints.GetValueOrDefault(st.Names[0]) ?? throw Ora.E(2431, $"cannot disable constraint ({st.Names[0]}) - no such constraint");
                if (st.Action == "ENABLE_CONSTRAINT") { ValidateExistingData(t, c, ctx); c.Enabled = true; }
                else c.Enabled = false;
                return "Table altered.";
            }
            case "RENAME_COLUMN":
            {
                var col = t.FindColumn(st.Names[0]) ?? throw Ora.InvalidIdentifier(st.Names[0]);
                if (t.FindColumn(st.NewName) != null) throw Ora.E(957, "duplicate column name");
                col.Name = st.NewName;
                foreach (var c in u.Constraints.Values.Where(c => c.TableName == t.Name)) for (int i = 0; i < c.Columns.Count; i++) if (c.Columns[i] == st.Names[0]) c.Columns[i] = st.NewName;
                foreach (var ix in u.Indexes.Values.Where(i => i.TableName == t.Name)) for (int i = 0; i < ix.Columns.Count; i++) if (ix.Columns[i] == st.Names[0]) ix.Columns[i] = st.NewName;
                return "Table altered.";
            }
            case "RENAME_CONSTRAINT":
            {
                var c = u.Constraints.GetValueOrDefault(st.Names[0]) ?? throw Ora.E(23292, "The constraint does not exist");
                u.Constraints.Remove(c.Name); c.Name = st.NewName; u.Constraints[c.Name] = c;
                return "Table altered.";
            }
            case "RENAME_TO":
                CheckNameFree(u, st.NewName);
                u.Objects.Remove(t.Name);
                RenameTableRefs(u, t.Name, st.NewName);
                t.Name = st.NewName;
                u.Objects[t.Name] = t;
                return "Table altered.";
            case "ENABLE_ROW_MOVEMENT": t.RowMovement = true; return "Table altered.";
            case "DISABLE_ROW_MOVEMENT": t.RowMovement = false; return "Table altered.";
            case "READ_ONLY": t.ReadOnly = true; return "Table altered.";
            case "READ_WRITE": t.ReadOnly = false; return "Table altered.";
            case "MOVE": case "ANNOTATIONS": return "Table altered.";
        }
        throw Ora.E(1735, "invalid ALTER TABLE option");
    }

    void RenameTableRefs(User u, string oldName, string newName)
    {
        foreach (var c in Con.Users.Values.SelectMany(x => x.Constraints.Values))
        {
            if (c.TableName == oldName && c.Owner == u.Name) c.TableName = newName;
            if (c.RefTable == oldName && c.RefOwner == u.Name) c.RefTable = newName;
        }
        foreach (var i in u.Indexes.Values.Where(i => i.TableName == oldName)) i.TableName = newName;
    }

    void ValidateExistingData(Table t, Constraint c, ExecContext ctx)
    {
        var vals = t.Rows.Select(CurrentValues).Where(v => v != null).ToList();
        switch (c.Type)
        {
            case "P": case "U":
            {
                var idx = c.Columns.Select(t.ColumnIndex).ToArray();
                var seen = new List<object[]>();
                foreach (var v in vals)
                {
                    var key = idx.Select(i => v[i]).ToArray();
                    if (c.Type == "P" && key.Any(Val.IsNull)) throw Ora.E(1449, "column contains NULL values; cannot alter to NOT NULL");
                    if (key.All(Val.IsNull)) continue;
                    if (seen.Any(k => RowEq(k, key))) throw Ora.E(2437, $"cannot validate ({c.Owner}.{c.Name}) - primary key violated");
                    seen.Add(key);
                }
                break;
            }
            case "C":
                if (c.Check == null) break;
                foreach (var v in vals)
                {
                    var src = new SourceInfo { Alias = t.Name, Columns = t.Columns.Select(x => x.Name).ToList(), Types = t.Columns.Select(x => x.Type).ToList() };
                    var r = Eval(c.Check, new Scope(ctx) { Sources = new List<SourceInfo> { src }, Values = v });
                    if (r != null && Val.ToBool(r) == false) throw Ora.E(2293, $"cannot validate ({c.Owner}.{c.Name}) - check constraint violated");
                }
                break;
            case "R":
            {
                var pt = Con.FindUser(c.RefOwner)?.Objects.GetValueOrDefault(c.RefTable) as Table;
                var pk = Con.FindUser(c.RefOwner)?.Constraints.GetValueOrDefault(c.RefConstraint);
                if (pt == null || pk == null) break;
                var ci = c.Columns.Select(t.ColumnIndex).ToArray();
                var pi = pk.Columns.Select(pt.ColumnIndex).ToArray();
                var parents = pt.Rows.Select(CurrentValues).Where(v => v != null).ToList();
                foreach (var v in vals)
                {
                    var key = ci.Select(i => v[i]).ToArray();
                    if (key.Any(Val.IsNull)) continue;
                    if (!parents.Any(p => pi.Select((x, j) => Val.Equal(p[x], key[j], Session)).All(b => b)))
                        throw Ora.E(2298, $"cannot validate ({c.Owner}.{c.Name}) - parent keys not found");
                }
                break;
            }
        }
    }

    // ===================== TRUNCATE / RENAME / COMMENT =====================
    string ExecTruncate(TruncateStmt st)
    {
        var owner = st.Schema ?? Session.CurrentSchema;
        var u = Con.FindUser(owner);
        if (u?.Objects.GetValueOrDefault(st.Name) is not Table t) throw Ora.TableNotExist(owner, st.Name);
        if (owner != Session.UserName) RequirePriv("DROP ANY TABLE");
        CheckNoOtherTxnLock(t);
        if (Con.Users.Values.SelectMany(x => x.Constraints.Values).Any(c => c.Type == "R" && c.Enabled && c.RefTable == t.Name && c.RefOwner == t.Owner && c.TableName != t.Name))
            throw Ora.E(2266, "unique/primary keys in table referenced by enabled foreign keys");
        int n = t.Rows.Count;
        t.Rows.Clear();
        t.DataObjectId = Con.NextObjectId++;
        t.LastDdl = Server.Now();
        Server.GenerateRedo(Session, 400, "TRUNCATE(行ごとの UNDO は生成しない。データ・オブジェクト番号を変えて HWM を戻す)");
        Server.Emit("DDL", "SERVER", $"TRUNCATE TABLE {owner}.{t.Name}: 行単位の UNDO を作らずセグメントを初期化({n} 行)。ロールバックもフラッシュバック問合せもできない", Session);
        return "Table truncated.";
    }

    string ExecRename(RenameStmt st)
    {
        var u = Con.FindUser(Session.CurrentSchema);
        var obj = u.Objects.GetValueOrDefault(st.From) ?? throw Ora.TableNotExist(u.Name, st.From);
        CheckNameFree(u, st.To);
        u.Objects.Remove(st.From);
        if (obj is Table) RenameTableRefs(u, st.From, st.To);
        obj.Name = st.To;
        obj.LastDdl = Server.Now();
        u.Objects[st.To] = obj;
        return "Table renamed.";
    }

    string ExecComment(CommentStmt st)
    {
        var owner = st.Schema ?? Session.CurrentSchema;
        var t = Con.FindUser(owner)?.Objects.GetValueOrDefault(st.Table) as Table ?? throw Ora.TableNotExist(owner, st.Table);
        if (st.OnColumn) (t.FindColumn(st.Column) ?? throw Ora.InvalidIdentifier(st.Column)).Comment = st.Text;
        else t.Comment = st.Text;
        return "Comment created.";
    }

    // ===================== FLASHBACK / PURGE =====================
    string ExecFlashback(FlashbackStmt st, ExecContext ctx)
    {
        if (st.Database) return FlashbackDatabase(st, ctx);
        var owner = st.Schema ?? Session.CurrentSchema;
        var u = Con.FindUser(owner) ?? throw Ora.UserNotExist(owner);
        if (st.BeforeDrop)
        {
            // BIN$ 名でも元の名前でも指定できる(同名が複数あれば最新)
            var entry = Con.RecycleBin.Where(e => e.Owner == owner && e.Type == "TABLE" && (e.OriginalName == st.Table || e.ObjectName == st.Table)).OrderByDescending(e => e.DropTime).FirstOrDefault();
            if (entry == null) throw Ora.E(38305, "object not in RECYCLE BIN");
            var newName = st.RenameTo ?? entry.OriginalName;
            if (u.Objects.ContainsKey(newName)) throw Ora.E(38312, "original name is used by an existing object");
            var t = (Table)entry.Object;
            t.Name = newName;
            u.Objects[newName] = t;
            // 索引・制約は BIN$ の名前のまま戻る(実機と同じ挙動)
            foreach (var i in entry.Indexes)
            {
                var ie = Con.RecycleBin.FirstOrDefault(e => e.Object == i);
                var binIdx = ie?.ObjectName ?? i.Name;
                i.Name = binIdx; i.TableName = newName;
                u.Indexes[i.Name] = i;
                if (ie != null) Con.RecycleBin.Remove(ie);
            }
            foreach (var c in entry.Constraints)
            {
                c.TableName = newName;
                if (!c.IsNotNull && c.Type != "C") { var old = c.Name; c.Name = BinName(); if (c.IndexName != null) c.IndexName = entry.Indexes.FirstOrDefault(i => i.ConstraintName == old)?.Name ?? c.IndexName; }
                foreach (var i in entry.Indexes.Where(i => i.ConstraintName != null)) { }
                u.Constraints[c.Name] = c;
            }
            Con.RecycleBin.Remove(entry);
            Server.Emit("FLASHBACK", "SERVER", $"FLASHBACK TABLE ... TO BEFORE DROP: ごみ箱の {entry.ObjectName} を {owner}.{newName} として復元。索引と制約の名前は BIN$... のまま戻るので必要なら ALTER INDEX/ALTER TABLE で改名する", Session);
            return "Flashback complete.";
        }
        var tbl = u.Objects.GetValueOrDefault(st.Table) as Table ?? throw Ora.TableNotExist(owner, st.Table);
        if (!tbl.RowMovement) throw Ora.E(8189, "cannot flashback the table because row movement is not enabled");
        long scn;
        var v = Eval(st.To, new Scope(ctx));
        if (st.ToKind == "SCN") scn = (long)Val.ToDecimal(v);
        else if (st.ToKind == "RESTORE POINT") scn = Server.RestorePoints.FirstOrDefault(r => r.Name == Val.ToStr(v)).Scn;
        else scn = Server.ScnAtTime(Val.ToDateTime(v, Session));
        CheckNoOtherTxnLock(tbl);
        // その時点のイメージへ戻す(DML として UNDO/REDO を生成し、コミットする)
        var tx = Session.BeginTxn();
        int changed = 0;
        foreach (var r in tbl.Rows.ToList())
        {
            var past = VisibleValues(r, scn, true);
            var now = CurrentValues(r);
            if (past == null && now == null) continue;
            if (past == null) { ModifyRow(tbl, r, null, true); changed++; }
            else if (now == null || !RowEq(past, now)) { ModifyRow(tbl, r, past, false); changed++; }
        }
        Server.Commit(Session);
        Server.Emit("FLASHBACK", "SERVER", $"FLASHBACK TABLE ... TO {st.ToKind}: UNDO を使って {changed} 行を SCN {scn} 時点の内容に戻した(内部的には DML として実行されコミットされる)", Session);
        return "Flashback complete.";
    }

    string FlashbackDatabase(FlashbackStmt st, ExecContext ctx)
    {
        if (Server.State != InstanceState.Mount) throw Ora.E(38757, "Database must be mounted and not open to FLASHBACK.");
        if (!Server.FlashbackOn && !Server.RestorePoints.Any(r => r.Guarantee)) throw Ora.E(38726, "Flashback database logging is not on.");
        long scn = st.ToKind == "RESTORE POINT"
            ? Server.RestorePoints.FirstOrDefault(r => r.Name == Val.ToStr(((Literal)st.To).Value)).Scn
            : st.ToKind == "SCN" ? (long)Val.ToDecimal(Eval(st.To, new Scope(ctx))) : Server.ScnAtTime(Val.ToDateTime(Eval(st.To, new Scope(ctx)), Session));
        if (scn == 0) throw Ora.E(38780, "Restore point not found");
        int n = Server.RewindTo(scn);
        Server.NeedsResetlogs = true;
        Server.Emit("FLASHBACK", "RVWR", $"FLASHBACK DATABASE: フラッシュバック・ログを使ってデータベース全体を SCN {scn} に巻き戻した({n} 行分の変更を取り消し)。OPEN RESETLOGS が必要", Session);
        return "Flashback complete.";
    }

    string ExecPurge(PurgeStmt st)
    {
        switch (st.What)
        {
            case "RECYCLEBIN":
                Con.RecycleBin.RemoveAll(e => e.Owner == Session.UserName);
                return "Recyclebin purged.";
            case "DBA_RECYCLEBIN":
                if (!Session.IsSysdba) RequirePriv("PURGE DBA_RECYCLEBIN");
                Con.RecycleBin.Clear();
                return "DBA Recyclebin purged.";
            case "TABLE":
            {
                var owner = st.Schema ?? Session.CurrentSchema;
                var e = Con.RecycleBin.Where(x => x.Owner == owner && (x.OriginalName == st.Name || x.ObjectName == st.Name) && x.Type == "TABLE").OrderBy(x => x.DropTime).FirstOrDefault();
                if (e == null) throw Ora.E(38307, "object not in RECYCLE BIN");
                Con.RecycleBin.Remove(e);
                Con.RecycleBin.RemoveAll(x => e.Indexes.Contains(x.Object as Index));
                return "Table purged.";
            }
            default:
                return "Tablespace purged.";
        }
    }
}
