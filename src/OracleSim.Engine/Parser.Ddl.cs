namespace OracleSim.Engine;

public sealed partial class Parser
{
    bool ParseIfNotExists()
    {
        if (Is("IF") && IsAt(1, "NOT") && IsAt(2, "EXISTS")) { _p += 3; return true; }
        return false;
    }
    bool ParseIfExists()
    {
        if (Is("IF") && IsAt(1, "EXISTS")) { _p += 2; return true; }
        return false;
    }

    Statement ParseCreate()
    {
        Expect("CREATE");
        bool orReplace = false, force = false;
        if (Accept("OR")) { Expect("REPLACE"); orReplace = true; }
        if (Accept("NO")) Expect("FORCE");
        if (Accept("FORCE")) force = true;
        Accept("EDITIONABLE"); Accept("NONEDITIONABLE");

        if (Is("TABLE") || Is("GLOBAL") || Is("PRIVATE") || Is("IMMUTABLE") || Is("BLOCKCHAIN") || Is("SHARDED") || Is("DUPLICATED"))
            return ParseCreateTable();
        if (Is("VIEW")) return ParseCreateView(orReplace, force);
        if (Is("JSON"))
        {
            Next();
            if (Accept("RELATIONAL")) { Expect("DUALITY"); }
            else Expect("DUALITY");
            return ParseCreateDualityView(orReplace);
        }
        if (Is("MATERIALIZED")) throw At(Ora.E(439, "feature not enabled: Materialized view rewrite")); // 学習範囲外
        if (Accept("SEQUENCE")) return ParseSequence(false);
        if (Is("UNIQUE") || Is("BITMAP") || Is("INDEX") || Is("VECTOR") || Is("MULTIVALUE") || Is("SEARCH"))
            return ParseCreateIndex();
        if (Accept("USER")) return ParseUser(false);
        if (Accept("ROLE"))
        {
            var ifne = ParseIfNotExists();
            var name = Ident();
            var st = new CreateUserStmt { Name = name, IsRole = true, IfNotExists = ifne };
            if (Accept("NOT")) Expect("IDENTIFIED");
            if (Accept("CONTAINER")) { ExpectSym("="); st.Container = Next().Text; }
            return st;
        }
        if (Is("BIGFILE") || Is("SMALLFILE") || Is("TABLESPACE") || Is("TEMPORARY") || Is("UNDO"))
            return ParseCreateTablespace();
        if (Is("PLUGGABLE")) { Next(); Expect("DATABASE"); return ParseCreatePdb(); }
        if (Is("DOMAIN") || (Is("USECASE") && IsAt(1, "DOMAIN")) || (Is("MULTI") && IsAt(1, "COLUMN")))
            return ParseCreateDomain();
        if (Is("PROCEDURE") || Is("FUNCTION") || Is("TRIGGER"))
            return ParseCreatePlsql(orReplace);
        if (Is("RESTORE"))
        {
            Next(); Expect("POINT");
            var name = Ident();
            bool g = false;
            if (Accept("GUARANTEE")) { Expect("FLASHBACK"); Expect("DATABASE"); g = true; }
            return new CreateRestorePointStmt { Name = name, Guarantee = g };
        }
        if (Is("PUBLIC") || Is("SYNONYM")) throw At(Ora.E(439, "feature not enabled: synonyms (学習シミュレーターでは未対応)"));
        throw At(Ora.InvalidSql());
    }

    Statement ParseCreateTable()
    {
        var st = new CreateTableStmt();
        if (Accept("GLOBAL")) { Expect("TEMPORARY"); st.GlobalTemporary = true; }
        if (Accept("PRIVATE")) { Expect("TEMPORARY"); st.GlobalTemporary = true; }
        if (Accept("IMMUTABLE")) st.Immutable = true;
        if (Accept("BLOCKCHAIN")) st.Blockchain = true;
        Accept("SHARDED"); Accept("DUPLICATED");
        Expect("TABLE");
        st.IfNotExists = ParseIfNotExists();
        (st.Schema, st.Name) = QualifiedName();
        if (AcceptSym("("))
        {
            do
            {
                if (Is("CONSTRAINT") || Is("PRIMARY") || Is("UNIQUE") || Is("FOREIGN") || Is("CHECK"))
                    st.Constraints.Add(ParseTableConstraint());
                else
                    st.Columns.Add(ParseColumnDef(requireType: true));
            } while (AcceptSym(","));
            ExpectSym(")");
        }
        // 物理属性などの読み飛ばし
        while (!AtEnd && !Is("AS"))
        {
            if (Accept("TABLESPACE")) { st.Tablespace = Ident(); continue; }
            if (Accept("ANNOTATIONS")) { st.Annotations = ParseAnnotations(); continue; }
            if (Accept("ON")) { Expect("COMMIT"); Next(); Expect("ROWS"); continue; }
            if (Accept("NO")) { Accept("DROP"); Accept("DELETE"); continue; }
            if (AcceptSym("(")) { int d = 1; while (d > 0 && !AtEnd) { if (IsSym("(")) d++; if (IsSym(")")) d--; Next(); } continue; }
            Next();
        }
        if (Accept("AS"))
        {
            st.AsSelect = ParseQuery();
        }
        if (st.Columns.Count == 0 && st.AsSelect == null) throw At(Ora.MissingLeftParen());
        return st;
    }

    ColumnDef ParseColumnDef(bool requireType)
    {
        var cd = new ColumnDef { Name = Ident() };
        // 型(ドメイン指定だけで型を省略することも可)
        if (Is("DOMAIN"))
        {
            Next();
            var (ds, dn) = QualifiedName();
            cd.Domain = dn; cd.DomainSchema = ds;
        }
        else if (Cur.Kind == TokKind.Ident && !IsColumnConstraintStart())
        {
            cd.Type = ParseDataType();
            if (Accept("DOMAIN")) { var (ds, dn) = QualifiedName(); cd.Domain = dn; cd.DomainSchema = ds; }
        }
        else if (requireType && !Is("GENERATED")) throw At(Ora.E(902, "invalid datatype"));

        while (true)
        {
            if (Accept("DEFAULT"))
            {
                if (Accept("ON")) { Expect("NULL"); cd.DefaultOnNull = true; if (Accept("FOR")) { Expect("INSERT"); Accept("ONLY"); Accept("AND"); Accept("UPDATE"); } }
                cd.Default = ParseExpr();
                continue;
            }
            if (Accept("GENERATED"))
            {
                if (Accept("ALWAYS")) cd.IdentityAlways = true;
                else if (Accept("BY")) { Expect("DEFAULT"); if (Accept("ON")) Expect("NULL"); }
                Expect("AS");
                if (Accept("IDENTITY"))
                {
                    cd.Identity = true; cd.NotNull = true;
                    if (AcceptSym("("))
                    {
                        while (!IsSym(")"))
                        {
                            if (Accept("START")) { Expect("WITH"); cd.IdentityStart = LongLit(); }
                            else if (Accept("INCREMENT")) { Expect("BY"); cd.IdentityIncrement = LongLit(); }
                            else Next();
                        }
                        ExpectSym(")");
                    }
                    cd.Type ??= new DataType { Kind = TypeKind.Number };
                }
                else
                {
                    ExpectSym("(");
                    cd.Virtual = ParseExpr();
                    ExpectSym(")");
                    Accept("VIRTUAL");
                }
                continue;
            }
            if (Accept("VISIBLE")) continue;
            if (Accept("INVISIBLE")) { cd.Invisible = true; continue; }
            if (Accept("ANNOTATIONS")) { cd.Annotations = ParseAnnotations(); continue; }
            if (IsColumnConstraintStart())
            {
                var c = ParseInlineConstraint(cd.Name);
                if (c == null) continue;
                if (c.Type == "N") cd.NotNull = true;
                cd.Inline.Add(c);
                continue;
            }
            break;
        }
        return cd;
    }

    bool IsColumnConstraintStart() =>
        Is("CONSTRAINT") || Is("NOT") || Is("NULL") || Is("PRIMARY") || Is("UNIQUE") || Is("REFERENCES") || Is("CHECK");

    ConstraintDef ParseInlineConstraint(string col)
    {
        string name = null;
        if (Accept("CONSTRAINT")) name = Ident();
        var c = new ConstraintDef { Name = name, Columns = { col } };
        if (Accept("NOT")) { Expect("NULL"); c.Type = "N"; }
        else if (Accept("NULL")) return null;
        else if (Accept("PRIMARY")) { Expect("KEY"); c.Type = "P"; }
        else if (Accept("UNIQUE")) c.Type = "U";
        else if (Accept("REFERENCES"))
        {
            c.Type = "R";
            (c.RefSchema, c.RefTable) = QualifiedName();
            if (AcceptSym("("))
            {
                c.RefColumns = new List<string>();
                do c.RefColumns.Add(Ident()); while (AcceptSym(","));
                ExpectSym(")");
            }
            ParseOnDelete(c);
        }
        else if (Accept("CHECK"))
        {
            c.Type = "C";
            ExpectSym("(");
            int s = _p;
            c.Check = ParseExpr();
            c.CheckText = SourceText(s, _p);
            ExpectSym(")");
        }
        else throw At(Ora.MissingKeyword());
        ParseConstraintState(c);
        return c;
    }

    void ParseOnDelete(ConstraintDef c)
    {
        if (Accept("ON"))
        {
            Expect("DELETE");
            if (Accept("CASCADE")) c.OnDelete = "CASCADE";
            else { Expect("SET"); Expect("NULL"); c.OnDelete = "SET NULL"; }
        }
    }

    void ParseConstraintState(ConstraintDef c)
    {
        while (true)
        {
            if (Accept("ENABLE") || Accept("VALIDATE") || Accept("NOVALIDATE") || Accept("RELY") || Accept("NORELY")) continue;
            if (Accept("DISABLE")) { c.Disabled = true; continue; }
            if (Accept("DEFERRABLE") || (Is("NOT") && IsAt(1, "DEFERRABLE") && _p++ >= 0 && Accept("DEFERRABLE"))) continue;
            if (Accept("INITIALLY")) { Next(); continue; }
            if (Accept("USING")) { Expect("INDEX"); if (AcceptSym("(")) { int d = 1; while (d > 0 && !AtEnd) { if (IsSym("(")) d++; if (IsSym(")")) d--; Next(); } } else if (Accept("TABLESPACE")) Ident(); continue; }
            break;
        }
    }

    ConstraintDef ParseTableConstraint()
    {
        string name = null;
        if (Accept("CONSTRAINT")) name = Ident();
        var c = new ConstraintDef { Name = name };
        if (Accept("PRIMARY")) { Expect("KEY"); c.Type = "P"; c.Columns = ParseColumnList(); }
        else if (Accept("UNIQUE")) { c.Type = "U"; c.Columns = ParseColumnList(); }
        else if (Accept("FOREIGN"))
        {
            Expect("KEY");
            c.Type = "R";
            c.Columns = ParseColumnList();
            Expect("REFERENCES");
            (c.RefSchema, c.RefTable) = QualifiedName();
            if (IsSym("(")) c.RefColumns = ParseColumnList();
            ParseOnDelete(c);
        }
        else if (Accept("CHECK"))
        {
            c.Type = "C";
            ExpectSym("(");
            int s = _p;
            c.Check = ParseExpr();
            c.CheckText = SourceText(s, _p);
            ExpectSym(")");
        }
        else throw At(Ora.MissingKeyword());
        ParseConstraintState(c);
        return c;
    }

    List<string> ParseColumnList()
    {
        ExpectSym("(");
        var list = new List<string>();
        do list.Add(Ident()); while (AcceptSym(","));
        ExpectSym(")");
        return list;
    }

    Statement ParseCreateView(bool orReplace, bool force)
    {
        Expect("VIEW");
        var st = new CreateViewStmt { OrReplace = orReplace, Force = force };
        st.IfNotExists = ParseIfNotExists();
        (st.Schema, st.Name) = QualifiedName();
        if (AcceptSym("("))
        {
            st.Columns = new List<string>();
            do st.Columns.Add(Ident()); while (AcceptSym(","));
            ExpectSym(")");
        }
        if (Accept("ANNOTATIONS")) ParseAnnotations();
        Expect("AS");
        int s = _p;
        st.Query = ParseQuery();
        st.QueryText = SourceText(s, _p);
        if (Accept("WITH"))
        {
            if (Accept("READ")) { Expect("ONLY"); st.ReadOnly = true; }
            else { Expect("CHECK"); Expect("OPTION"); }
            if (Accept("CONSTRAINT")) Ident();
        }
        return st;
    }

    /// <summary>
    /// CREATE JSON RELATIONAL DUALITY VIEW v AS
    ///   SELECT JSON {'_id': d.deptno, 'name': d.dname, 'emps': [SELECT JSON {'id': e.empno} FROM emp e WITH INSERT WHERE e.deptno = d.deptno]}
    ///   FROM dept d WITH INSERT UPDATE DELETE;
    /// または GraphQL 風  dept @insert @update { _id: deptno, name: dname, emps: emp @insert [ { id: empno } ] }
    /// </summary>
    Statement ParseCreateDualityView(bool orReplace)
    {
        Expect("VIEW");
        var st = new CreateViewStmt { OrReplace = orReplace, JsonDuality = true };
        st.IfNotExists = ParseIfNotExists();
        (st.Schema, st.Name) = QualifiedName();
        Expect("AS");
        int s = _p;
        if (Is("SELECT")) st.Duality = ParseDualitySql();
        else st.Duality = ParseDualityGraphQl();
        st.QueryText = SourceText(s, _p);
        return st;
    }

    DualityDef ParseDualitySql()
    {
        Expect("SELECT");
        Expect("JSON");
        var def = new DualityDef();
        ExpectSym("{");
        ParseDualityFields(def);
        ExpectSym("}");
        Expect("FROM");
        var (sch, tab) = QualifiedName();
        def.Schema = sch; def.Table = tab;
        if (Cur.Kind == TokKind.Ident && !Reserved.Contains(Cur.Text)) def.Alias = Next().Text;
        if (Accept("WITH"))
        {
            while (Is("INSERT") || Is("UPDATE") || Is("DELETE") || Is("CHECK") || Is("NOINSERT") || Is("NOUPDATE") || Is("NODELETE"))
                def.Tags.Add(Next().Text);
        }
        if (Accept("WHERE"))
        {
            // 子: WHERE e.deptno = d.deptno
            var cond = ParseExpr();
            if (cond is BinaryExpr { Op: "=" } be && be.Left is ColumnRef l && be.Right is ColumnRef r)
                def.JoinColumns = new List<string> { r.Name, l.Name }; // 親列, 子列
        }
        return def;
    }

    void ParseDualityFields(DualityDef def)
    {
        do
        {
            string key = Cur.Kind == TokKind.String ? Next().Text : AnyName();
            if (!AcceptSym(":")) Expect("VALUE");
            if (AcceptSym("["))
            {
                var child = ParseDualitySql();
                ExpectSym("]");
                def.Fields.Add((key, null, child, true));
            }
            else if (IsSym("("))
            {
                Next();
                var child = ParseDualitySql();
                ExpectSym(")");
                def.Fields.Add((key, null, child, false));
            }
            else
            {
                var e = ParsePrimary();
                var col = e is ColumnRef cr ? cr.Name : throw At(Ora.E(42647, "Missing '_id' field at the root level for JSON-relational duality view."));
                def.Fields.Add((key, col, null, false));
            }
        } while (AcceptSym(","));
    }

    DualityDef ParseDualityGraphQl()
    {
        var def = new DualityDef();
        var (sch, tab) = QualifiedName();
        def.Schema = sch; def.Table = tab;
        ParseGraphQlTags(def);
        ExpectSym("{");
        ParseGraphQlFields(def);
        ExpectSym("}");
        return def;
    }

    void ParseGraphQlTags(DualityDef def)
    {
        while (AcceptSym("@"))
        {
            var tag = Next().Text;
            if (tag == "LINK") { ExpectSym("("); int d = 1; while (d > 0) { if (IsSym("(")) d++; if (IsSym(")")) d--; Next(); } continue; }
            def.Tags.Add(tag);
        }
    }

    void ParseGraphQlFields(DualityDef def)
    {
        while (!IsSym("}"))
        {
            string key = Cur.Kind == TokKind.String ? Next().Text : AnyName();
            ExpectSym(":");
            var name = AnyName();
            var probe = new DualityDef();
            ParseGraphQlTags(probe);
            if (AcceptSym("["))
            {
                probe.Table = name;
                ExpectSym("{");
                ParseGraphQlFields(probe);
                ExpectSym("}");
                ExpectSym("]");
                def.Fields.Add((key, null, probe, true));
            }
            else if (AcceptSym("{"))
            {
                probe.Table = name;
                ParseGraphQlFields(probe);
                ExpectSym("}");
                def.Fields.Add((key, null, probe, false));
            }
            else def.Fields.Add((key, name, null, false));
            AcceptSym(",");
        }
    }

    Statement ParseSequence(bool alter)
    {
        var st = new CreateSequenceStmt { IsAlter = alter };
        if (!alter) st.IfNotExists = ParseIfNotExists();
        (st.Schema, st.Name) = QualifiedName();
        while (!AtEnd)
        {
            if (Accept("START")) { Expect("WITH"); st.Start = LongLit(); }
            else if (Accept("INCREMENT")) { Expect("BY"); st.Increment = LongLit(); }
            else if (Accept("MAXVALUE")) st.MaxValue = LongLit();
            else if (Accept("MINVALUE")) st.MinValue = LongLit();
            else if (Accept("NOMAXVALUE") || Accept("NOMINVALUE")) { }
            else if (Accept("CYCLE")) st.Cycle = true;
            else if (Accept("NOCYCLE")) st.Cycle = false;
            else if (Accept("CACHE")) st.Cache = LongLit();
            else if (Accept("NOCACHE")) st.Cache = 0;
            else if (Accept("ORDER")) st.Order = true;
            else if (Accept("NOORDER") || Accept("KEEP") || Accept("NOKEEP") || Accept("SCALE") || Accept("NOSCALE") || Accept("SESSION") || Accept("GLOBAL") || Accept("EXTEND") || Accept("NOEXTEND")) { }
            else throw At(Ora.E(933, "SQL command not properly ended"));
        }
        return st;
    }

    Statement ParseCreateIndex()
    {
        var st = new CreateIndexStmt();
        if (Accept("UNIQUE")) st.Unique = true;
        if (Accept("BITMAP")) st.Bitmap = true;
        if (Accept("VECTOR")) st.Vector = true;
        Accept("MULTIVALUE"); Accept("SEARCH");
        Expect("INDEX");
        st.IfNotExists = ParseIfNotExists();
        (st.Schema, st.Name) = QualifiedName();
        Expect("ON");
        (st.TableSchema, st.Table) = QualifiedName();
        ExpectSym("(");
        do
        {
            int s = _p;
            var e = ParseExpr();
            st.ColumnTexts.Add(SourceText(s, _p));
            st.Columns.Add(e is ColumnRef cr ? cr.Name : e.Text);
            Accept("ASC"); Accept("DESC");
        } while (AcceptSym(","));
        ExpectSym(")");
        while (!AtEnd)
        {
            if (Accept("ORGANIZATION"))
            {
                if (Accept("INMEMORY")) { Expect("NEIGHBOR"); Expect("GRAPH"); st.VectorOrg = "INMEMORY NEIGHBOR GRAPH"; }
                else { Expect("NEIGHBOR"); Expect("PARTITIONS"); st.VectorOrg = "NEIGHBOR PARTITIONS"; }
                continue;
            }
            if (Accept("DISTANCE")) { st.Distance = Next().Text; continue; }
            if (Accept("WITH")) { Expect("TARGET"); Expect("ACCURACY"); st.TargetAccuracy = IntLit(); continue; }
            if (Accept("TABLESPACE")) { st.Tablespace = Ident(); continue; }
            if (AcceptSym("(")) { int d = 1; while (d > 0 && !AtEnd) { if (IsSym("(")) d++; if (IsSym(")")) d--; Next(); } continue; }
            Next();
        }
        return st;
    }

    Statement ParseUser(bool alter)
    {
        var st = new CreateUserStmt { IsAlter = alter };
        if (!alter) st.IfNotExists = ParseIfNotExists();
        st.Name = Ident();
        while (!AtEnd)
        {
            if (Accept("IDENTIFIED"))
            {
                if (Accept("BY"))
                {
                    st.Password = Cur.Kind is TokKind.QuotedIdent or TokKind.Ident or TokKind.Number or TokKind.String ? (Cur.Kind == TokKind.Ident ? Next().Raw : Next().Text) : throw At(Ora.MissingExpression());
                    if (Cur.Kind == TokKind.Ident && PeekTok(-1) != null) { }
                }
                else if (Accept("EXTERNALLY") || Accept("GLOBALLY")) { if (Accept("AS")) Next(); }
                continue;
            }
            if (Accept("NO")) { Expect("AUTHENTICATION"); st.NoAuthentication = true; continue; }
            if (Accept("DEFAULT")) { if (Accept("TABLESPACE")) st.DefaultTablespace = Ident(); else { Expect("ROLE"); while (!AtEnd && !Is("QUOTA")) Next(); } continue; }
            if (Accept("TEMPORARY")) { Expect("TABLESPACE"); st.TempTablespace = Ident(); continue; }
            if (Accept("QUOTA"))
            {
                long? bytes;
                if (Accept("UNLIMITED")) bytes = null; else bytes = SizeLit();
                Expect("ON");
                st.Quotas.Add((Ident(), bytes));
                continue;
            }
            if (Accept("ACCOUNT")) { if (Accept("LOCK")) st.Lock = true; else { Expect("UNLOCK"); st.Lock = false; } continue; }
            if (Accept("PASSWORD")) { Expect("EXPIRE"); st.ExpirePassword = true; continue; }
            if (Accept("PROFILE")) { st.Profile = Ident(); continue; }
            if (Accept("CONTAINER")) { ExpectSym("="); st.Container = Next().Text; continue; }
            if (Accept("REPLACE")) { Next(); continue; }
            throw At(Ora.E(922, "missing or invalid option"));
        }
        return st;
    }

    Statement ParseCreateTablespace()
    {
        var st = new TablespaceStmt { Action = "CREATE" };
        if (Accept("BIGFILE")) st.Bigfile = true;
        else if (Accept("SMALLFILE")) st.Bigfile = false;
        else st.Bigfile = true; // 23ai 以降は BIGFILE が既定
        if (Accept("TEMPORARY")) st.Temporary = true;
        if (Accept("UNDO")) st.Undo = true;
        Expect("TABLESPACE");
        st.IfNotExists = ParseIfNotExists();
        st.Name = Ident();
        while (!AtEnd)
        {
            if (Accept("DATAFILE") || Accept("TEMPFILE"))
            {
                if (Cur.Kind == TokKind.String) st.Datafile = Next().Text;
                if (Accept("SIZE")) st.Size = SizeLit();
                if (Accept("REUSE")) { }
                continue;
            }
            if (Accept("AUTOEXTEND")) { if (Accept("ON")) st.Autoextend = true; else Expect("OFF"); continue; }
            if (Accept("SIZE")) { st.Size = SizeLit(); continue; }
            Next();
        }
        if (st.Size == 0) st.Size = 100L * 1024 * 1024;
        return st;
    }

    Statement ParseCreatePdb()
    {
        var st = new PdbStmt { Action = "CREATE", Name = Ident() };
        while (!AtEnd)
        {
            if (Accept("ADMIN")) { Expect("USER"); st.AdminUser = Ident(); Expect("IDENTIFIED"); Expect("BY"); st.AdminPassword = Cur.Kind == TokKind.Ident ? Next().Raw : Next().Text; continue; }
            if (Accept("FROM")) { st.From = Ident(); st.Action = "CLONE"; continue; }
            if (Accept("USING")) { st.XmlFile = StringLit(); st.Action = "PLUG"; continue; }
            if (Accept("FILE_NAME_CONVERT"))
            {
                ExpectSym("=");
                if (Accept("NONE")) continue;
                ExpectSym("(");
                st.FileNameConvertFrom = StringLit(); ExpectSym(","); st.FileNameConvertTo = StringLit();
                while (AcceptSym(",")) Next();
                ExpectSym(")");
                continue;
            }
            if (Accept("CREATE_FILE_DEST")) { ExpectSym("="); Next(); continue; }
            if (Accept("ROLES")) { ExpectSym("="); ExpectSym("("); while (!AcceptSym(")")) Next(); continue; }
            if (AcceptSym("(")) { int d = 1; while (d > 0 && !AtEnd) { if (IsSym("(")) d++; if (IsSym(")")) d--; Next(); } continue; }
            Next();
        }
        return st;
    }

    Statement ParseCreateDomain()
    {
        var st = new CreateDomainStmt();
        Accept("USECASE");
        if (Accept("MULTI")) { Expect("COLUMN"); }
        Expect("DOMAIN");
        st.IfNotExists = ParseIfNotExists();
        (st.Schema, st.Name) = QualifiedName();
        Accept("AS");
        st.Type = ParseDataType();
        while (!AtEnd)
        {
            if (Accept("DEFAULT")) { if (Accept("ON")) Expect("NULL"); st.Default = ParseExpr(); continue; }
            if (Accept("NOT")) { Expect("NULL"); st.NotNull = true; continue; }
            if (Accept("NULL")) continue;
            if (Is("CONSTRAINT") || Is("CHECK"))
            {
                string name = null;
                if (Accept("CONSTRAINT")) name = Ident();
                if (Accept("NOT")) { Expect("NULL"); st.NotNull = true; continue; }
                Expect("CHECK");
                ExpectSym("(");
                int s = _p;
                var e = ParseExpr();
                var txt = SourceText(s, _p);
                ExpectSym(")");
                st.Checks.Add((name, e, txt));
                continue;
            }
            if (Accept("DISPLAY")) { int s = _p; st.Display = ParseExpr(); st.DisplayText = SourceText(s, _p); continue; }
            if (Accept("ORDER")) { ParseExpr(); continue; }
            if (Accept("ANNOTATIONS")) { st.Annotations = ParseAnnotations(); continue; }
            if (Accept("COLLATE")) { Next(); continue; }
            throw At(Ora.MissingKeyword());
        }
        return st;
    }

    // ---------------- DROP ----------------
    Statement ParseDrop()
    {
        Expect("DROP");
        var st = new DropStmt();
        if (Accept("PLUGGABLE"))
        {
            Expect("DATABASE");
            st.ObjectType = "PLUGGABLE DATABASE";
            st.Name = Ident();
            if (Accept("INCLUDING")) { Expect("DATAFILES"); st.IncludingDatafiles = true; }
            else if (Accept("KEEP")) { Expect("DATAFILES"); st.KeepDatafiles = true; }
            return st;
        }
        if (Accept("RESTORE")) { Expect("POINT"); return new CreateRestorePointStmt { Name = Ident(), Drop = true }; }
        var type = Next().Text;
        if (type is "MATERIALIZED" or "PUBLIC") { type += " " + Next().Text; }
        if (type == "UNIQUE" || type == "USECASE") { Expect("DOMAIN"); type = "DOMAIN"; }
        st.ObjectType = type;
        if (type is not ("TABLE" or "VIEW" or "SEQUENCE" or "INDEX" or "USER" or "ROLE" or "TABLESPACE" or "PROCEDURE" or "FUNCTION" or "TRIGGER" or "DOMAIN" or "SYNONYM"))
            throw At(Ora.InvalidSql());
        st.IfExists = ParseIfExists();
        if (type is "USER" or "ROLE" or "TABLESPACE") st.Name = Ident();
        else (st.Schema, st.Name) = QualifiedName();
        while (!AtEnd)
        {
            if (Accept("CASCADE")) { st.Cascade = true; Accept("CONSTRAINTS"); continue; }
            if (Accept("PURGE")) { st.Purge = true; continue; }
            if (Accept("FORCE")) { st.Force = true; continue; }
            if (Accept("INCLUDING"))
            {
                Expect("CONTENTS"); st.IncludingContents = true;
                if (Accept("AND")) { Expect("DATAFILES"); st.IncludingDatafiles = true; }
                if (Accept("CASCADE")) Expect("CONSTRAINTS");
                continue;
            }
            if (Accept("KEEP")) { Expect("DATAFILES"); continue; }
            throw At(Ora.NotProperlyEnded());
        }
        return st;
    }

    // ---------------- ALTER ----------------
    Statement ParseAlter()
    {
        Expect("ALTER");
        if (Accept("TABLE")) return ParseAlterTable();
        if (Accept("SESSION")) return ParseAlterSession();
        if (Accept("SYSTEM")) return ParseAlterSystem();
        if (Accept("DATABASE")) return ParseAlterDatabase();
        if (Accept("PLUGGABLE")) { Expect("DATABASE"); return ParseAlterPdb(); }
        if (Accept("USER")) return ParseUser(true);
        if (Accept("SEQUENCE")) return ParseSequence(true);
        if (Accept("TABLESPACE")) return ParseAlterTablespace();
        if (Accept("INDEX"))
        {
            var (s, n) = QualifiedName();
            while (!AtEnd) Next();
            return new AlterTableStmt { Action = "INDEX_NOP", Schema = s, Name = n };
        }
        if (Accept("PROCEDURE") || Accept("FUNCTION") || Accept("TRIGGER") || Accept("VIEW"))
        {
            var (s, n) = QualifiedName();
            while (!AtEnd) Next();
            return new AlterTableStmt { Action = "COMPILE_NOP", Schema = s, Name = n };
        }
        throw At(Ora.InvalidSql());
    }

    Statement ParseAlterTable()
    {
        var st = new AlterTableStmt();
        st.IfExists = ParseIfExists();
        (st.Schema, st.Name) = QualifiedName();
        if (Accept("ADD"))
        {
            if (Is("CONSTRAINT") || Is("PRIMARY") || Is("UNIQUE") || Is("FOREIGN") || Is("CHECK"))
            {
                st.Action = "ADD_CONSTRAINT";
                st.Constraint = ParseTableConstraint();
                return st;
            }
            st.Action = "ADD_COLUMN";
            st.IfNotExists = ParseIfNotExists();
            if (AcceptSym("("))
            {
                do
                {
                    if (Is("CONSTRAINT") || Is("PRIMARY") || Is("UNIQUE") || Is("FOREIGN") || Is("CHECK"))
                    { st.Action = "ADD_CONSTRAINT"; st.Constraint = ParseTableConstraint(); }
                    else st.Columns.Add(ParseColumnDef(true));
                } while (AcceptSym(","));
                ExpectSym(")");
            }
            else st.Columns.Add(ParseColumnDef(true));
            return st;
        }
        if (Accept("MODIFY"))
        {
            if (Accept("CONSTRAINT"))
            {
                st.Names.Add(Ident());
                st.Action = Accept("DISABLE") ? "DISABLE_CONSTRAINT" : (Expect2("ENABLE") ? "ENABLE_CONSTRAINT" : "");
                return st;
            }
            st.Action = "MODIFY_COLUMN";
            if (AcceptSym("("))
            {
                do st.Columns.Add(ParseColumnDef(false)); while (AcceptSym(","));
                ExpectSym(")");
            }
            else st.Columns.Add(ParseColumnDef(false));
            return st;
        }
        if (Accept("DROP"))
        {
            if (Accept("CONSTRAINT")) { st.Action = "DROP_CONSTRAINT"; st.Names.Add(Ident()); Accept("CASCADE"); return st; }
            if (Accept("PRIMARY")) { Expect("KEY"); st.Action = "DROP_PK"; Accept("CASCADE"); return st; }
            st.Action = "DROP_COLUMN";
            if (Accept("COLUMN")) { st.IfExists = ParseIfExists() || st.IfExists; st.Names.Add(Ident()); }
            else
            {
                ExpectSym("(");
                do st.Names.Add(Ident()); while (AcceptSym(","));
                ExpectSym(")");
            }
            Accept("CASCADE"); Accept("CONSTRAINTS");
            return st;
        }
        if (Accept("RENAME"))
        {
            if (Accept("COLUMN")) { st.Action = "RENAME_COLUMN"; st.Names.Add(Ident()); Expect("TO"); st.NewName = Ident(); return st; }
            if (Accept("CONSTRAINT")) { st.Action = "RENAME_CONSTRAINT"; st.Names.Add(Ident()); Expect("TO"); st.NewName = Ident(); return st; }
            Expect("TO"); st.Action = "RENAME_TO"; st.NewName = Ident(); return st;
        }
        if (Accept("ENABLE"))
        {
            if (Accept("ROW")) { Expect("MOVEMENT"); st.Action = "ENABLE_ROW_MOVEMENT"; return st; }
            Accept("VALIDATE"); Accept("NOVALIDATE");
            Expect("CONSTRAINT"); st.Action = "ENABLE_CONSTRAINT"; st.Names.Add(Ident()); return st;
        }
        if (Accept("DISABLE"))
        {
            if (Accept("ROW")) { Expect("MOVEMENT"); st.Action = "DISABLE_ROW_MOVEMENT"; return st; }
            Accept("VALIDATE"); Accept("NOVALIDATE");
            Expect("CONSTRAINT"); st.Action = "DISABLE_CONSTRAINT"; st.Names.Add(Ident()); Accept("CASCADE"); return st;
        }
        if (Accept("READ"))
        {
            if (Accept("ONLY")) st.Action = "READ_ONLY"; else { Expect("WRITE"); st.Action = "READ_WRITE"; }
            return st;
        }
        if (Accept("SET"))
        {
            Expect("UNUSED");
            st.Action = "DROP_COLUMN";
            if (Accept("COLUMN")) st.Names.Add(Ident());
            else { ExpectSym("("); do st.Names.Add(Ident()); while (AcceptSym(",")); ExpectSym(")"); }
            return st;
        }
        if (Accept("MOVE") || Accept("SHRINK") || Accept("ALLOCATE") || Accept("DEALLOCATE") || Accept("COMPRESS") || Accept("NOCOMPRESS"))
        {
            while (!AtEnd) Next();
            st.Action = "MOVE";
            return st;
        }
        if (Accept("ANNOTATIONS")) { ParseAnnotations(); st.Action = "ANNOTATIONS"; return st; }
        throw At(Ora.E(1735, "invalid ALTER TABLE option"));
    }

    bool Expect2(string kw) { Expect(kw); return true; }

    Statement ParseAlterSession()
    {
        var st = new AlterSessionStmt();
        if (Accept("SET"))
        {
            st.Param = AnyName();
            ExpectSym("=");
            st.Value = Cur.Kind == TokKind.String ? Next().Text : Next().Text;
            if (st.Param == "CONTAINER" && Accept("SERVICE")) { ExpectSym("="); Next(); }
            while (!AtEnd) Next();
            return st;
        }
        if (Accept("ENABLE") || Accept("DISABLE") || Accept("FORCE") || Accept("ADVISE") || Accept("CLOSE"))
        {
            while (!AtEnd) Next();
            st.Param = "NOP";
            return st;
        }
        throw At(Ora.E(922, "missing or invalid option"));
    }

    Statement ParseAlterSystem()
    {
        var st = new AlterSystemStmt();
        if (Accept("SET"))
        {
            st.Action = "SET";
            st.Param = AnyName().ToLowerInvariant();
            ExpectSym("=");
            var vals = new List<string>();
            do
            {
                if (Cur.Kind == TokKind.String) vals.Add(Next().Text);
                else
                {
                    var sb = new System.Text.StringBuilder();
                    sb.Append(Next().Text);
                    // 1G のような数値+単位
                    if (Cur.Kind == TokKind.Ident && Cur.Text.Length == 1 && "KMGT".Contains(Cur.Text)) sb.Append(Next().Text);
                    vals.Add(sb.ToString());
                }
            } while (AcceptSym(","));
            st.Value = string.Join(", ", vals);
            while (!AtEnd)
            {
                if (Accept("SCOPE")) { ExpectSym("="); st.Scope = Next().Text; continue; }
                if (Accept("SID")) { ExpectSym("="); st.Sid = Next().Text; continue; }
                if (Accept("DEFERRED")) { st.Deferred = true; continue; }
                if (Accept("CONTAINER")) { ExpectSym("="); Next(); continue; }
                if (Accept("COMMENT")) { ExpectSym("="); Next(); continue; }
                throw At(Ora.E(922, "missing or invalid option"));
            }
            return st;
        }
        if (Accept("RESET"))
        {
            st.Action = "RESET";
            st.Param = AnyName().ToLowerInvariant();
            while (!AtEnd) { if (Accept("SCOPE")) { ExpectSym("="); st.Scope = Next().Text; } else Next(); }
            return st;
        }
        if (Accept("SWITCH")) { Expect("LOGFILE"); st.Action = "SWITCH_LOGFILE"; return st; }
        if (Accept("CHECKPOINT")) { Accept("GLOBAL"); Accept("LOCAL"); st.Action = "CHECKPOINT"; return st; }
        if (Accept("ARCHIVE")) { Expect("LOG"); if (Accept("CURRENT")) { } else while (!AtEnd) Next(); st.Action = "ARCHIVE_LOG_CURRENT"; return st; }
        if (Accept("FLUSH")) { st.Action = "FLUSH"; st.Target = Next().Text; while (!AtEnd) Next(); return st; }
        if (Accept("KILL") || Accept("DISCONNECT"))
        {
            Expect("SESSION");
            st.Action = "KILL_SESSION";
            st.Target = StringLit();
            while (!AtEnd) Next();
            return st;
        }
        if (Accept("REGISTER")) { st.Action = "REGISTER"; return st; }
        if (Accept("ENABLE") || Accept("DISABLE"))
        {
            if (Accept("RESTRICTED")) { Expect("SESSION"); st.Action = _t[_p - 3].Text == "ENABLE" ? "RESTRICT_ON" : "RESTRICT_OFF"; return st; }
            while (!AtEnd) Next();
            st.Action = "NOP"; return st;
        }
        throw At(Ora.E(2065, "illegal option for ALTER SYSTEM"));
    }

    Statement ParseAlterDatabase()
    {
        var st = new AlterDatabaseStmt();
        if (Cur.Kind == TokKind.Ident && !Is("MOUNT") && !Is("OPEN") && !Is("ARCHIVELOG") && !Is("NOARCHIVELOG") && !Is("FLASHBACK")
            && !Is("DATAFILE") && !Is("ADD") && !Is("DROP") && !Is("FORCE") && !Is("NO") && !Is("CLOSE") && !Is("DEFAULT") && !Is("BACKUP")
            && !Is("CLEAR") && !Is("RECOVER") && !Is("TEMPFILE") && !Is("RENAME") && !Is("SET") && !Is("ENABLE") && !Is("DISABLE") && !Is("COMMIT"))
            Next(); // データベース名
        if (Accept("MOUNT")) { st.Action = "MOUNT"; return st; }
        if (Accept("OPEN"))
        {
            st.Action = "OPEN";
            if (Accept("READ")) { if (Accept("ONLY")) st.Action = "OPEN_READ_ONLY"; else Expect("WRITE"); }
            if (Accept("RESETLOGS")) st.Action = "OPEN_RESETLOGS";
            Accept("NORESETLOGS");
            return st;
        }
        if (Accept("CLOSE")) { st.Action = "CLOSE"; return st; }
        if (Accept("ARCHIVELOG")) { st.Action = "ARCHIVELOG"; return st; }
        if (Accept("NOARCHIVELOG")) { st.Action = "NOARCHIVELOG"; return st; }
        if (Accept("FLASHBACK")) { st.Action = Accept("ON") ? "FLASHBACK_ON" : (Expect2("OFF") ? "FLASHBACK_OFF" : ""); return st; }
        if (Accept("FORCE")) { Expect("LOGGING"); st.Action = "FORCE_LOGGING"; return st; }
        if (Accept("NO")) { Expect("FORCE"); Expect("LOGGING"); st.Action = "NO_FORCE_LOGGING"; return st; }
        if (Accept("DATAFILE") || Accept("TEMPFILE"))
        {
            st.Target = Cur.Kind == TokKind.String ? Next().Text : Next().Text;
            if (Accept("ONLINE")) st.Action = "DATAFILE_ONLINE";
            else if (Accept("OFFLINE")) { st.Action = "DATAFILE_OFFLINE"; Accept("DROP"); }
            else if (Accept("RESIZE")) { st.Action = "DATAFILE_RESIZE"; st.Size = SizeLit(); }
            else if (Accept("AUTOEXTEND")) { st.Action = "NOP"; while (!AtEnd) Next(); }
            else throw At(Ora.E(922, "missing or invalid option"));
            return st;
        }
        if (Accept("ADD"))
        {
            if (Accept("SUPPLEMENTAL")) { while (!AtEnd) Next(); st.Action = "NOP"; return st; }
            Accept("STANDBY");
            Expect("LOGFILE");
            st.Action = "ADD_LOGFILE";
            if (Accept("GROUP")) st.Group = IntLit();
            if (AcceptSym("(")) { st.Target = StringLit(); while (AcceptSym(",")) Next(); ExpectSym(")"); }
            else if (Cur.Kind == TokKind.String) st.Target = Next().Text;
            if (Accept("SIZE")) st.Size = SizeLit();
            return st;
        }
        if (Accept("DROP")) { Expect("LOGFILE"); Expect("GROUP"); st.Action = "DROP_LOGFILE"; st.Group = IntLit(); return st; }
        if (Accept("DEFAULT")) { Accept("TEMPORARY"); Expect("TABLESPACE"); st.Action = "DEFAULT_TABLESPACE"; st.Target = Ident(); return st; }
        if (Accept("BACKUP")) { Expect("CONTROLFILE"); Expect("TO"); st.Action = "BACKUP_CONTROLFILE"; st.Target = Next().Text; while (!AtEnd) Next(); return st; }
        while (!AtEnd) Next();
        st.Action = "NOP";
        return st;
    }

    Statement ParseAlterPdb()
    {
        var st = new PdbStmt();
        if (Accept("ALL"))
        {
            st.All = true;
            if (Accept("EXCEPT")) { st.Except = true; do st.Names.Add(Ident()); while (AcceptSym(",")); }
        }
        else if (!(Is("OPEN") || Is("CLOSE") || Is("SAVE") || Is("DISCARD") || Is("UNPLUG")))
        {
            do st.Names.Add(Ident()); while (AcceptSym(","));
            st.Name = st.Names[0];
        }
        if (Accept("DATAFILE"))
        {
            // ALTER PLUGGABLE DATABASE p DATAFILE n OFFLINE/ONLINE(PDB 内でのみ可)
            st.Action = "DATAFILE";
            st.From = Cur.Kind == TokKind.String ? Next().Text : Next().Text;
            if (Accept("OFFLINE")) st.Force = false; else { Expect("ONLINE"); st.Force = true; }
            return st;
        }
        if (Accept("OPEN"))
        {
            st.Action = "OPEN";
            if (Accept("READ")) { if (Accept("ONLY")) st.ReadOnly = true; else Expect("WRITE"); }
            if (Accept("FORCE")) st.Force = true;
            Accept("RESTRICTED");
            if (Accept("INSTANCES")) { ExpectSym("="); Next(); }
            return st;
        }
        if (Accept("CLOSE"))
        {
            st.Action = "CLOSE";
            if (Accept("IMMEDIATE")) st.Immediate = true;
            if (Accept("ABORT")) st.Immediate = true;
            if (Accept("INSTANCES")) { ExpectSym("="); Next(); }
            return st;
        }
        if (Accept("SAVE")) { Expect("STATE"); st.Action = "SAVE_STATE"; return st; }
        if (Accept("DISCARD")) { Expect("STATE"); st.Action = "DISCARD_STATE"; return st; }
        if (Accept("UNPLUG")) { Expect("INTO"); st.Action = "UNPLUG"; st.XmlFile = StringLit(); return st; }
        if (Accept("RENAME")) { Expect("GLOBAL_NAME"); Expect("TO"); st.Action = "RENAME"; st.From = Ident(); return st; }
        if (Accept("DEFAULT") || Accept("STORAGE") || Accept("SET"))
        {
            while (!AtEnd) Next();
            st.Action = "NOP"; return st;
        }
        throw At(Ora.E(922, "missing or invalid option"));
    }

    Statement ParseAlterTablespace()
    {
        var st = new TablespaceStmt { Name = Ident() };
        if (Accept("ADD"))
        {
            if (!Accept("DATAFILE")) Expect("TEMPFILE");
            st.Action = "ADD_DATAFILE";
            if (Cur.Kind == TokKind.String) st.Datafile = Next().Text;
            if (Accept("SIZE")) st.Size = SizeLit();
            while (!AtEnd) Next();
            if (st.Size == 0) st.Size = 100L * 1024 * 1024;
            return st;
        }
        if (Accept("OFFLINE")) { st.Action = "OFFLINE"; Accept("NORMAL"); Accept("IMMEDIATE"); return st; }
        if (Accept("ONLINE")) { st.Action = "ONLINE"; return st; }
        if (Accept("READ")) { st.Action = Accept("ONLY") ? "READ_ONLY" : (Expect2("WRITE") ? "READ_WRITE" : ""); return st; }
        if (Accept("RESIZE")) { st.Action = "RESIZE"; st.Size = SizeLit(); return st; }
        if (Accept("BEGIN")) { Expect("BACKUP"); st.Action = "BEGIN_BACKUP"; return st; }
        if (Accept("END")) { Expect("BACKUP"); st.Action = "END_BACKUP"; return st; }
        while (!AtEnd) Next();
        st.Action = "NOP";
        return st;
    }

    // ---------------- GRANT / REVOKE ----------------
    Statement ParseGrant(bool revoke)
    {
        Next();
        var st = new GrantStmt { Revoke = revoke };
        do
        {
            var words = new List<string>();
            while (Cur.Kind == TokKind.Ident && !Is("ON") && !Is("TO") && !Is("FROM") || Cur.Kind == TokKind.QuotedIdent)
            {
                words.Add(Next().Text);
                if (IsSym(",") || IsSym("(")) break;
            }
            if (words.Count == 0) throw At(Ora.E(990, "missing or invalid privilege"));
            var priv = string.Join(" ", words);
            if (priv == "ALL PRIVILEGES") priv = "ALL";
            st.Privileges.Add(priv);
            List<string> cols = null;
            if (AcceptSym("("))
            {
                cols = new List<string>();
                do cols.Add(Ident()); while (AcceptSym(","));
                ExpectSym(")");
            }
            st.PrivColumns.Add(cols);
        } while (AcceptSym(","));
        if (Accept("ON"))
        {
            if (Accept("SCHEMA")) { st.OnSchemaGrant = true; st.OnSchema = Ident(); }
            else
            {
                Accept("DIRECTORY"); Accept("DOMAIN");
                (st.OnSchema, st.OnObject) = QualifiedName();
            }
        }
        if (revoke) Expect("FROM"); else Expect("TO");
        do
        {
            if (Accept("PUBLIC")) st.Grantees.Add("PUBLIC");
            else st.Grantees.Add(Ident());
        } while (AcceptSym(","));
        while (!AtEnd)
        {
            if (Accept("WITH"))
            {
                if (Accept("ADMIN")) st.WithAdmin = true;
                else if (Accept("GRANT")) st.WithGrant = true;
                else { Next(); }
                Expect("OPTION");
                continue;
            }
            if (Accept("CONTAINER")) { ExpectSym("="); st.Container = Next().Text; continue; }
            if (Accept("CASCADE")) { Accept("CONSTRAINTS"); continue; }
            if (Accept("FORCE")) continue;
            throw At(Ora.NotProperlyEnded());
        }
        return st;
    }

    Statement ParseComment()
    {
        Expect("COMMENT");
        Expect("ON");
        var st = new CommentStmt();
        if (Accept("TABLE")) { (st.Schema, st.Table) = QualifiedName(); }
        else
        {
            Expect("COLUMN");
            st.OnColumn = true;
            var a = Ident(); Expect2Sym("."); var b = AnyName();
            if (AcceptSym(".")) { st.Schema = a; st.Table = b; st.Column = AnyName(); }
            else { st.Table = a; st.Column = b; }
        }
        Expect("IS");
        st.Text = StringLit();
        return st;
    }

    void Expect2Sym(string s) => ExpectSym(s);

    Statement ParseFlashback()
    {
        Expect("FLASHBACK");
        var st = new FlashbackStmt();
        if (Accept("DATABASE"))
        {
            st.Database = true;
            Expect("TO");
            if (Accept("RESTORE")) { Expect("POINT"); st.ToKind = "RESTORE POINT"; st.To = new Literal { Value = Ident() }; }
            else { st.ToKind = Next().Text; st.To = ParseExpr(); }
            return st;
        }
        Expect("TABLE");
        (st.Schema, st.Table) = QualifiedName();
        Expect("TO");
        if (Accept("BEFORE"))
        {
            Expect("DROP");
            st.BeforeDrop = true;
            if (Accept("RENAME")) { Expect("TO"); st.RenameTo = Ident(); }
            return st;
        }
        if (Accept("RESTORE")) { Expect("POINT"); st.ToKind = "RESTORE POINT"; st.To = new Literal { Value = Ident() }; return st; }
        st.ToKind = Next().Text; // SCN / TIMESTAMP
        if (st.ToKind is not ("SCN" or "TIMESTAMP")) throw At(Ora.MissingKeyword());
        st.To = ParseExpr();
        Accept("ENABLE"); Accept("DISABLE"); Accept("TRIGGERS");
        return st;
    }

    Statement ParsePurge()
    {
        Expect("PURGE");
        var st = new PurgeStmt();
        if (Accept("RECYCLEBIN")) st.What = "RECYCLEBIN";
        else if (Accept("DBA_RECYCLEBIN")) st.What = "DBA_RECYCLEBIN";
        else if (Accept("TABLE")) { st.What = "TABLE"; (st.Schema, st.Name) = QualifiedName(); }
        else if (Accept("INDEX")) { st.What = "INDEX"; (st.Schema, st.Name) = QualifiedName(); }
        else if (Accept("TABLESPACE")) { st.What = "TABLESPACE"; st.Name = Ident(); while (!AtEnd) Next(); }
        else throw At(Ora.InvalidSql());
        return st;
    }

    Statement ParseLockTable()
    {
        Expect("LOCK");
        Expect("TABLE");
        var st = new LockTableStmt();
        (st.Schema, st.Table) = QualifiedName();
        Expect("IN");
        var words = new List<string>();
        while (!Is("MODE") && !AtEnd) words.Add(Next().Text);
        Expect("MODE");
        st.Mode = string.Join(" ", words);
        if (Accept("NOWAIT")) st.NoWait = true;
        if (Accept("WAIT")) IntLit();
        return st;
    }
}
