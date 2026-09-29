namespace OracleSim.Engine;

public sealed partial class Parser
{
    public QueryExpr ParseQuery()
    {
        int startPos = Cur.Pos;
        var ctes = new List<CteDef>();
        if (Accept("WITH"))
        {
            do
            {
                var cte = new CteDef { Name = Ident() };
                if (AcceptSym("("))
                {
                    cte.Columns = new List<string>();
                    do cte.Columns.Add(Ident()); while (AcceptSym(","));
                    ExpectSym(")");
                }
                Expect("AS");
                ExpectSym("(");
                cte.Query = ParseQuery();
                ExpectSym(")");
                ctes.Add(cte);
            } while (AcceptSym(","));
        }
        var q = ParseSetExpr();
        q.With.InsertRange(0, ctes);
        // ORDER BY / OFFSET / FETCH は集合演算全体に掛かる
        if (Is("ORDER") && (IsAt(1, "BY") || IsAt(1, "SIBLINGS")))
        {
            Next();
            if (Accept("SIBLINGS") && q is SelectQuery sib) sib.OrderSiblings = true;
            Expect("BY");
            q.OrderBy = ParseOrderItems();
        }
        ParseFetch(q);
        if (q is SelectQuery sq && Is("FOR") && IsAt(1, "UPDATE")) sq.ForUpdate = ParseForUpdate();
        q.Pos = startPos;
        return q;
    }

    void ParseFetch(QueryExpr q)
    {
        if (Accept("OFFSET"))
        {
            q.Fetch ??= new FetchClause();
            q.Fetch.Offset = ParseAdditive();
            if (!Accept("ROWS")) Accept("ROW");
        }
        if (Accept("FETCH"))
        {
            q.Fetch ??= new FetchClause();
            if (Accept("APPROX") || Accept("APPROXIMATE")) q.Fetch.Approx = true;
            else Accept("EXACT");
            if (!Accept("FIRST")) Expect("NEXT");
            if (!(Is("ROW") || Is("ROWS")))
            {
                q.Fetch.Count = ParseAdditive();
                if (Accept("PERCENT")) q.Fetch.Percent = true;
            }
            else q.Fetch.Count = new Literal { Value = 1m };
            if (!Accept("ROWS")) Expect("ROW");
            if (Accept("ONLY")) { }
            else { Expect("WITH"); Expect("TIES"); q.Fetch.WithTies = true; }
            if (Accept("WITH")) { Expect("TARGET"); Expect("ACCURACY"); ParseAdditive(); }
        }
    }

    ForUpdateClause ParseForUpdate()
    {
        Next(); Next();
        var fu = new ForUpdateClause();
        if (Accept("OF"))
        {
            do fu.Columns.Add((ColumnRef)ParsePrimary()); while (AcceptSym(","));
        }
        if (Accept("NOWAIT")) fu.NoWait = true;
        else if (Accept("WAIT")) fu.Wait = IntLit();
        else if (Accept("SKIP")) { Expect("LOCKED"); fu.SkipLocked = true; }
        return fu;
    }

    QueryExpr ParseSetExpr()
    {
        var left = ParseQueryTerm();
        while (Is("UNION") || Is("INTERSECT") || Is("MINUS") || Is("EXCEPT"))
        {
            var op = Next().Text;
            if (op == "EXCEPT") op = "MINUS";
            bool all = Accept("ALL");
            if (!all) Accept("DISTINCT");
            var right = ParseQueryTerm();
            left = new SetQuery { Op = op, All = all, Left = left, Right = right };
        }
        return left;
    }

    QueryExpr ParseQueryTerm()
    {
        if (AcceptSym("("))
        {
            var q = ParseQuery();
            ExpectSym(")");
            return q;
        }
        if (Is("VALUES")) return ParseValuesQuery();
        if (!Is("SELECT")) throw At(Ora.MissingExpression());
        return ParseSelect();
    }

    ValuesQuery ParseValuesQuery()
    {
        Expect("VALUES");
        var vq = new ValuesQuery();
        do
        {
            ExpectSym("(");
            var row = new List<Expr>();
            do row.Add(ParseExpr()); while (AcceptSym(","));
            ExpectSym(")");
            vq.Rows.Add(row);
        } while (AcceptSym(","));
        return vq;
    }

    static readonly HashSet<string> ClauseStarts = new()
    {
        "FROM", "WHERE", "GROUP", "HAVING", "ORDER", "UNION", "INTERSECT", "MINUS", "EXCEPT", "FETCH", "OFFSET", "CONNECT",
        "START", "FOR", "INTO", "WINDOW", "MODEL", "PIVOT", "UNPIVOT", "BULK"
    };

    SelectQuery ParseSelect()
    {
        Expect("SELECT");
        // ヒント /*+ */ は字句解析でコメントとして除去済み
        var sq = new SelectQuery();
        if (Accept("DISTINCT") || Accept("UNIQUE")) sq.Distinct = true;
        else Accept("ALL");
        do
        {
            int st = _p;
            if (IsSym("*"))
            {
                Next();
                sq.Items.Add(new SelectItem { Expr = new StarExpr { Text = "*", Pos = _t[st].Pos } });
                continue;
            }
            if (Is("FROM")) throw At(Ora.MissingExpression());
            var e = ParseExpr();
            var item = new SelectItem { Expr = e };
            if (Accept("AS"))
            {
                item.AliasQuoted = Cur.Kind == TokKind.QuotedIdent;
                item.Alias = AnyName();
            }
            else if (Cur.Kind == TokKind.QuotedIdent || (Cur.Kind == TokKind.Ident && !Reserved.Contains(Cur.Text) && !ClauseStarts.Contains(Cur.Text)))
            {
                item.AliasQuoted = Cur.Kind == TokKind.QuotedIdent;
                item.Alias = Next().Text;
            }
            sq.Items.Add(item);
        } while (AcceptSym(","));

        if (Is("INTO"))
        {
            if (!_plsqlMode) throw At(Ora.MissingKeyword());
            return sq; // PL/SQL の SELECT INTO(呼び出し側で INTO を読んでから ParseSelectRest)
        }
        ParseSelectRest(sq);
        return sq;
    }

    void ParseSelectRest(SelectQuery sq)
    {
        if (Accept("FROM"))
        {
            do sq.From.Add(ParseTableRefWithJoins()); while (AcceptSym(","));
        }
        else if (!AtEnd && !IsSym(")") && !ClauseStarts.Contains(Cur.Text) && !Is("UNION"))
        {
            throw At(Ora.FromNotFound());
        }

        if (Accept("WHERE")) sq.Where = ParseExpr();
        // CONNECT BY は WHERE の前後どちらにも書ける
        for (int i = 0; i < 2; i++)
        {
            if (Accept("START")) { Expect("WITH"); sq.StartWith = ParseExpr(); }
            if (Is("CONNECT") && IsAt(1, "BY"))
            {
                Next(); Next();
                if (Accept("NOCYCLE")) sq.NoCycle = true;
                sq.ConnectBy = ParseExpr();
            }
        }
        if (Is("GROUP") && IsAt(1, "BY"))
        {
            Next(); Next();
            do sq.GroupBy.Add(ParseExpr()); while (AcceptSym(","));
        }
        if (Accept("HAVING")) sq.Having = ParseExpr();
    }

    TableRef ParseTableRefWithJoins()
    {
        var left = ParseTableRef();
        while (true)
        {
            int st = _p;
            string jt = null; bool natural = false;
            if (Accept("NATURAL")) natural = true;
            if (Accept("JOIN")) jt = "INNER";
            else if (Is("INNER") && IsAt(1, "JOIN")) { Next(); Next(); jt = "INNER"; }
            else if (Is("CROSS") && IsAt(1, "JOIN")) { Next(); Next(); jt = "CROSS"; }
            else if (Is("LEFT") || Is("RIGHT") || Is("FULL"))
            {
                jt = Next().Text;
                Accept("OUTER");
                Expect("JOIN");
            }
            else if (Is("CROSS") && IsAt(1, "APPLY")) { Next(); Next(); jt = "CROSS"; }
            else if (Is("OUTER") && IsAt(1, "APPLY")) { Next(); Next(); jt = "LEFT"; }
            if (jt == null) { _p = st; return left; }
            var right = ParseTableRef();
            var j = new JoinTableRef { Left = left, Right = right, JoinType = jt, Natural = natural, Pos = left.Pos };
            if (jt != "CROSS" && !natural)
            {
                if (Accept("ON")) j.On = ParseExpr();
                else if (Accept("USING"))
                {
                    ExpectSym("(");
                    j.Using = new List<string>();
                    do j.Using.Add(Ident()); while (AcceptSym(","));
                    ExpectSym(")");
                }
                else throw At(Ora.MissingKeyword());
            }
            left = j;
        }
    }

    TableRef ParseTableRef()
    {
        int pos = Cur.Pos;
        TableRef tr;
        if (IsSym("("))
        {
            Next();
            if (Is("SELECT") || Is("WITH") || Is("VALUES") || IsSym("("))
            {
                var q = ParseQuery();
                ExpectSym(")");
                tr = new SubqueryTableRef { Query = q, Pos = pos };
            }
            else
            {
                var inner = ParseTableRefWithJoins();
                ExpectSym(")");
                return inner;
            }
        }
        else if (Is("TABLE") && PeekTok().IsSym("("))
        {
            // TABLE(DBMS_XPLAN.DISPLAY) などの表関数
            Next(); Next();
            var fe = ParseExpr();
            ExpectSym(")");
            tr = new NamedTableRef { Name = "$TABLEFUNC", Schema = fe.Text, Pos = pos };
        }
        else if (Accept("LATERAL"))
        {
            ExpectSym("(");
            var q = ParseQuery();
            ExpectSym(")");
            tr = new SubqueryTableRef { Query = q, Lateral = true, Pos = pos };
        }
        else
        {
            var (schema, name) = QualifiedName();
            var nt = new NamedTableRef { Schema = schema, Name = name, Pos = pos };
            if (AcceptSym("@")) nt.DbLink = AnyName();
            if (Is("AS") && IsAt(1, "OF"))
            {
                Next(); Next();
                nt.AsOfKind = Next().Text; // SCN / TIMESTAMP
                nt.AsOf = ParseAdditive();
            }
            tr = nt;
        }
        // 別名(Oracle では表別名に AS を書けないが 23ai では許容)
        if (Accept("AS"))
        {
            tr.Alias = Ident();
        }
        else if (Cur.Kind == TokKind.QuotedIdent || (Cur.Kind == TokKind.Ident && !Reserved.Contains(Cur.Text) &&
                 !ClauseStarts.Contains(Cur.Text) && Cur.Text is not ("JOIN" or "INNER" or "LEFT" or "RIGHT" or "FULL" or "CROSS" or "NATURAL" or "OUTER" or "ON" or "USING" or "SET" or "RETURN" or "RETURNING" or "LOG" or "PARTITION" or "SAMPLE" or "WHEN" or "OFFSET" or "APPLY")))
        {
            tr.Alias = Next().Text;
        }
        if (tr is SubqueryTableRef sqr && AcceptSym("("))
        {
            // (VALUES ...) t(a, b) の列別名
            sqr.ColumnAliases = new List<string>();
            do sqr.ColumnAliases.Add(Ident()); while (AcceptSym(","));
            ExpectSym(")");
        }
        return tr;
    }

    // ---------------- DML ----------------
    Statement ParseInsert()
    {
        Expect("INSERT");
        Expect("INTO");
        var st = new InsertStmt();
        (st.Schema, st.Table) = QualifiedName();
        if (Cur.Kind == TokKind.Ident && !Reserved.Contains(Cur.Text) && Cur.Text is not ("VALUES" or "DEFAULT"))
            st.Alias = Next().Text;
        if (IsSym("(") && !(IsAt(1, "SELECT") || IsAt(1, "WITH")))
        {
            Next();
            st.Columns = new List<string>();
            do
            {
                var c = AnyName();
                if (AcceptSym(".")) c = AnyName();
                st.Columns.Add(c);
            } while (AcceptSym(","));
            ExpectSym(")");
        }
        if (Accept("VALUES"))
        {
            do
            {
                ExpectSym("(");
                var row = new List<Expr>();
                do
                {
                    if (Is("DEFAULT")) { Next(); row.Add(new FuncCall { Name = "$DEFAULT", Text = "DEFAULT" }); }
                    else row.Add(ParseExpr());
                } while (AcceptSym(","));
                ExpectSym(")");
                st.Values.Add(row);
            } while (AcceptSym(","));
        }
        else if (Is("SELECT") || Is("WITH") || IsSym("("))
        {
            st.Select = ParseQuery();
        }
        else if (Accept("DEFAULT"))
        {
            Expect("VALUES");
            st.Values.Add(new List<Expr>());
        }
        else throw At(Ora.E(926, "missing VALUES keyword"));
        ParseReturning(out st.Returning, out st.ReturningInto);
        return st;
    }

    void ParseReturning(out List<Expr> returning, out List<string> into)
    {
        returning = null; into = null;
        if (Accept("RETURNING") || Accept("RETURN"))
        {
            returning = new List<Expr>();
            do returning.Add(ParseExpr()); while (AcceptSym(","));
            if (Accept("INTO"))
            {
                into = new List<string>();
                do
                {
                    if (Cur.Kind == TokKind.BindVar) into.Add(":" + Next().Text);
                    else into.Add(Ident());
                } while (AcceptSym(","));
            }
        }
    }

    Statement ParseUpdate()
    {
        Expect("UPDATE");
        var st = new UpdateStmt();
        (st.Schema, st.Table) = QualifiedName();
        if (Cur.Kind == TokKind.Ident && !Reserved.Contains(Cur.Text)) st.Alias = Next().Text;
        Expect("SET");
        do
        {
            if (AcceptSym("("))
            {
                var cols = new List<string>();
                do cols.Add(ColName()); while (AcceptSym(","));
                ExpectSym(")");
                ExpectSym("=");
                ExpectSym("(");
                var q = ParseQuery();
                ExpectSym(")");
                st.Sets.Add((cols, new SubqueryExpr { Query = q }));
            }
            else
            {
                var c = ColName();
                ExpectSym("=");
                Expr v = Is("DEFAULT") ? (Expr)new FuncCall { Name = "$DEFAULT", Text = "DEFAULT" } : null;
                if (v != null) Next(); else v = ParseExpr();
                st.Sets.Add((new List<string> { c }, v));
            }
        } while (AcceptSym(","));
        if (Accept("FROM"))
        {
            do st.From.Add(ParseTableRefWithJoins()); while (AcceptSym(","));
        }
        if (Accept("WHERE")) st.Where = ParseExpr();
        ParseReturning(out st.Returning, out st.ReturningInto);
        return st;
    }

    string ColName()
    {
        var c = AnyName();
        while (AcceptSym(".")) c = AnyName();
        return c;
    }

    Statement ParseDelete()
    {
        Expect("DELETE");
        Accept("FROM");
        var st = new DeleteStmt();
        (st.Schema, st.Table) = QualifiedName();
        if (Cur.Kind == TokKind.Ident && !Reserved.Contains(Cur.Text) && Cur.Text is not ("RETURNING" or "RETURN")) st.Alias = Next().Text;
        if (Accept("FROM"))
        {
            do st.From.Add(ParseTableRefWithJoins()); while (AcceptSym(","));
        }
        if (Accept("WHERE")) st.Where = ParseExpr();
        ParseReturning(out st.Returning, out st.ReturningInto);
        return st;
    }

    Statement ParseMerge()
    {
        Expect("MERGE");
        Expect("INTO");
        var st = new MergeStmt();
        (st.Schema, st.Table) = QualifiedName();
        if (Cur.Kind == TokKind.Ident && !Reserved.Contains(Cur.Text) && !Is("USING")) st.Alias = Next().Text;
        Expect("USING");
        st.Source = ParseTableRef();
        Expect("ON");
        ExpectSym("(");
        st.On = ParseExpr();
        ExpectSym(")");
        while (Accept("WHEN"))
        {
            if (Accept("MATCHED"))
            {
                Expect("THEN"); Expect("UPDATE"); Expect("SET");
                st.UpdateSets = new();
                do
                {
                    var c = ColName();
                    ExpectSym("=");
                    st.UpdateSets.Add((c, ParseExpr()));
                } while (AcceptSym(","));
                if (Accept("WHERE")) st.UpdateWhere = ParseExpr();
                if (Accept("DELETE")) { Expect("WHERE"); st.DeleteWhere = ParseExpr(); }
            }
            else
            {
                Expect("NOT"); Expect("MATCHED"); Expect("THEN"); Expect("INSERT");
                if (AcceptSym("("))
                {
                    st.InsertColumns = new();
                    do st.InsertColumns.Add(ColName()); while (AcceptSym(","));
                    ExpectSym(")");
                }
                Expect("VALUES");
                ExpectSym("(");
                st.InsertValues = new();
                do st.InsertValues.Add(ParseExpr()); while (AcceptSym(","));
                ExpectSym(")");
                if (Accept("WHERE")) st.InsertWhere = ParseExpr();
            }
        }
        return st;
    }
}
