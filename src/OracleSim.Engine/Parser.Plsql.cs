namespace OracleSim.Engine;

/// <summary>PL/SQL(学習用サブセット)の構文解析。</summary>
public sealed partial class Parser
{
    bool _plsqlMode;

    Statement ParsePlsqlBlockStmt()
    {
        int s = _p;
        _plsqlMode = true;
        var block = ParseBlock();
        _plsqlMode = false;
        return new PlsqlBlockStmt { Block = block, Source = SourceText(s, _p) };
    }

    PlBlock ParseBlock()
    {
        var b = new PlBlock();
        if (IsSym("<") && PeekTok().IsSym("<"))
        {
            Next(); Next();
            b.Label = Ident();
            ExpectSym(">"); ExpectSym(">");
        }
        if (Accept("DECLARE")) ParseDecls(b);
        ParseBody(b);
        return b;
    }

    void ParseDecls(PlBlock b)
    {
        while (!Is("BEGIN") && Cur.Kind != TokKind.EOF)
        {
            if (Accept("PRAGMA")) { while (!IsSym(";")) Next(); Next(); continue; }
            if (Accept("CURSOR"))
            {
                var d = new PlVarDecl { Name = Ident(), IsCursor = true };
                if (AcceptSym("(")) { while (!AcceptSym(")")) Next(); }
                Expect("IS");
                d.CursorQuery = ParseQuery();
                ExpectSym(";");
                b.Decls.Add(d);
                continue;
            }
            if (Is("TYPE") || Is("SUBTYPE"))
                throw At(PlsErr(103, "Encountered the symbol \"TYPE\" (この学習シミュレーターでは TYPE 宣言は未対応です)"));
            if (Is("PROCEDURE") || Is("FUNCTION"))
                throw At(PlsErr(103, "ローカルのプロシージャ/ファンクション宣言は未対応です。CREATE PROCEDURE を使ってください"));
            var v = new PlVarDecl { Name = Ident() };
            if (Accept("EXCEPTION")) { v.IsException = true; ExpectSym(";"); b.Decls.Add(v); continue; }
            if (Accept("CONSTANT")) v.Constant = true;
            ParsePlType(v);
            if (Accept("NOT")) Expect("NULL");
            if (AcceptSym(":=") || Accept("DEFAULT")) v.Init = ParseExpr();
            ExpectSym(";");
            b.Decls.Add(v);
        }
    }

    void ParsePlType(PlVarDecl v)
    {
        // [schema.]tab.col%TYPE / [schema.]tab%ROWTYPE / var%TYPE / 通常の型
        if (Cur.Kind is TokKind.Ident or TokKind.QuotedIdent && (PeekTok().IsSym("%") || (PeekTok().IsSym(".") && PeekTok(3).IsSym("%")) || (PeekTok().IsSym(".") && PeekTok(3).IsSym(".") && PeekTok(5).IsSym("%"))))
        {
            var parts = new List<string> { Next().Text };
            while (AcceptSym(".")) parts.Add(AnyName());
            ExpectSym("%");
            var kind = Next().Text;
            if (kind == "ROWTYPE") { v.RowType = true; v.AnchorTable = string.Join(".", parts); }
            else
            {
                v.AnchorColumn = parts[^1];
                v.AnchorTable = parts.Count > 1 ? string.Join(".", parts.Take(parts.Count - 1)) : null;
            }
            return;
        }
        v.Type = ParseDataType();
    }

    void ParseBody(PlBlock b)
    {
        Expect("BEGIN");
        b.Body = ParsePlStmts("EXCEPTION", "END");
        if (Accept("EXCEPTION"))
        {
            while (Accept("WHEN"))
            {
                var names = new List<string>();
                do names.Add(Ident()); while (Accept("OR"));
                Expect("THEN");
                var body = ParsePlStmts("WHEN", "END");
                b.Handlers.Add((names, body));
            }
        }
        Expect("END");
        if (Cur.Kind == TokKind.Ident && !Is("LOOP") && !Is("IF")) Next(); // END label
        AcceptSym(";");
    }

    List<PlStmt> ParsePlStmts(params string[] terminators)
    {
        var list = new List<PlStmt>();
        while (Cur.Kind != TokKind.EOF)
        {
            if (Cur.Kind == TokKind.Ident && terminators.Contains(Cur.Text)) break;
            list.Add(ParsePlStmt());
        }
        if (list.Count == 0) throw At(PlsErr(103, $"Encountered the symbol \"{Cur.Raw}\" when expecting one of the following: statement"));
        return list;
    }

    static OracleException PlsErr(int code, string msg) => new(code, msg, "PLS");

    PlStmt ParsePlStmt()
    {
        int pos = Cur.Pos;
        PlStmt st = ParsePlStmtCore();
        st.Pos = pos;
        return st;
    }

    PlStmt ParsePlStmtCore()
    {
        string label = null;
        if (IsSym("<") && PeekTok().IsSym("<"))
        {
            Next(); Next(); label = Ident(); ExpectSym(">"); ExpectSym(">");
        }
        var t = Cur;
        if (t.Kind == TokKind.Ident)
        {
            switch (t.Text)
            {
                case "NULL": Next(); ExpectSym(";"); return new PlNull();
                case "BEGIN": case "DECLARE":
                    return new PlNested { Block = ParseBlock() };
                case "IF":
                {
                    Next();
                    var st = new PlIf();
                    var c = ParseExpr();
                    Expect("THEN");
                    st.Branches.Add((c, ParsePlStmts("ELSIF", "ELSE", "END")));
                    while (Accept("ELSIF"))
                    {
                        var c2 = ParseExpr();
                        Expect("THEN");
                        st.Branches.Add((c2, ParsePlStmts("ELSIF", "ELSE", "END")));
                    }
                    if (Accept("ELSE")) st.Else = ParsePlStmts("END");
                    Expect("END"); Expect("IF"); ExpectSym(";");
                    return st;
                }
                case "CASE":
                {
                    Next();
                    var st = new PlCase();
                    if (!Is("WHEN")) st.Operand = ParseExpr();
                    while (Accept("WHEN"))
                    {
                        var w = ParseExpr();
                        Expect("THEN");
                        st.Whens.Add((w, ParsePlStmts("WHEN", "ELSE", "END")));
                    }
                    if (Accept("ELSE")) st.Else = ParsePlStmts("END");
                    Expect("END"); Expect("CASE"); ExpectSym(";");
                    return st;
                }
                case "LOOP":
                {
                    Next();
                    var st = new PlLoop { Label = label, Body = ParsePlStmts("END") };
                    Expect("END"); Expect("LOOP");
                    if (Cur.Kind == TokKind.Ident) Next();
                    ExpectSym(";");
                    return st;
                }
                case "WHILE":
                {
                    Next();
                    var st = new PlWhile { Cond = ParseExpr() };
                    Expect("LOOP");
                    st.Body = ParsePlStmts("END");
                    Expect("END"); Expect("LOOP");
                    if (Cur.Kind == TokKind.Ident) Next();
                    ExpectSym(";");
                    return st;
                }
                case "FOR":
                {
                    Next();
                    var v = Ident();
                    Expect("IN");
                    PlStmt result;
                    if (IsSym("("))
                    {
                        Next();
                        var q = ParseQuery();
                        ExpectSym(")");
                        var fq = new PlForQuery { Var = v, Query = q };
                        Expect("LOOP");
                        fq.Body = ParsePlStmts("END");
                        result = fq;
                    }
                    else
                    {
                        bool rev = Accept("REVERSE");
                        // カーソル名 or 範囲
                        if (Cur.Kind == TokKind.Ident && PeekTok().Is("LOOP"))
                        {
                            var fq = new PlForQuery { Var = v, CursorName = Next().Text };
                            Expect("LOOP");
                            fq.Body = ParsePlStmts("END");
                            result = fq;
                        }
                        else
                        {
                            var from = ParseAdditive();
                            ExpectSym("..");
                            var to = ParseAdditive();
                            Expect("LOOP");
                            result = new PlForRange { Var = v, From = from, To = to, Reverse = rev, Body = ParsePlStmts("END") };
                        }
                    }
                    Expect("END"); Expect("LOOP");
                    if (Cur.Kind == TokKind.Ident) Next();
                    ExpectSym(";");
                    return result;
                }
                case "EXIT": case "CONTINUE":
                {
                    bool cont = Next().Text == "CONTINUE";
                    if (Cur.Kind == TokKind.Ident && !Is("WHEN")) Next(); // label
                    Expr when = null;
                    if (Accept("WHEN")) when = ParseExpr();
                    ExpectSym(";");
                    return new PlExit { When = when, Continue = cont };
                }
                case "RETURN":
                {
                    Next();
                    Expr v = IsSym(";") ? null : ParseExpr();
                    ExpectSym(";");
                    return new PlReturn { Value = v };
                }
                case "RAISE":
                {
                    Next();
                    string name = IsSym(";") ? null : Ident();
                    ExpectSym(";");
                    return new PlRaise { Name = name };
                }
                case "OPEN": case "CLOSE":
                {
                    var a = Next().Text;
                    var c = Ident();
                    ExpectSym(";");
                    return new PlOpenFetchClose { Action = a, Cursor = c };
                }
                case "FETCH":
                {
                    Next();
                    var c = Ident();
                    Expect("INTO");
                    var into = new List<string>();
                    do into.Add(Ident()); while (AcceptSym(","));
                    ExpectSym(";");
                    return new PlOpenFetchClose { Action = "FETCH", Cursor = c, Into = into };
                }
                case "EXECUTE":
                {
                    Next(); Expect("IMMEDIATE");
                    var e = ParseExpr();
                    List<string> into = null;
                    if (Accept("INTO")) { into = new(); do into.Add(Ident()); while (AcceptSym(",")); }
                    if (Accept("USING")) { do ParseExpr(); while (AcceptSym(",")); }
                    ExpectSym(";");
                    return new PlExecImmediate { Sql = e, Into = into };
                }
                case "SELECT": case "WITH":
                {
                    int s = _p;
                    var sq = ParseSelect();
                    List<string> into = null;
                    if (Accept("INTO"))
                    {
                        into = new List<string>();
                        do into.Add(IdentPath()); while (AcceptSym(","));
                    }
                    else throw At(PlsErr(428, "an INTO clause is expected in this SELECT statement"));
                    ParseSelectRest(sq);
                    if (Is("ORDER") && IsAt(1, "BY")) { Next(); Next(); sq.OrderBy = ParseOrderItems(); }
                    ParseFetch(sq);
                    if (Is("FOR") && IsAt(1, "UPDATE")) sq.ForUpdate = ParseForUpdate();
                    ExpectSym(";");
                    return new PlSql { Stmt = new QueryStmt { Query = sq, Sql = SourceText(s, _p - 1) }, Into = into };
                }
                case "INSERT": case "UPDATE": case "DELETE": case "MERGE": case "COMMIT": case "ROLLBACK": case "SAVEPOINT": case "LOCK": case "SET":
                {
                    int s = _p;
                    var st = ParseStatement();
                    List<string> into = st switch
                    {
                        InsertStmt i => i.ReturningInto,
                        UpdateStmt u => u.ReturningInto,
                        DeleteStmt d => d.ReturningInto,
                        _ => null
                    };
                    st.Sql = SourceText(s, _p);
                    ExpectSym(";");
                    return new PlSql { Stmt = st, Into = into };
                }
            }
        }
        // 代入 or 呼び出し
        if (t.Kind is TokKind.Ident or TokKind.QuotedIdent or TokKind.BindVar)
        {
            int s = _p;
            var target = new List<string>();
            if (t.Kind == TokKind.BindVar) { target.Add(":" + Next().Text); }
            else target.Add(Next().Text);
            while (AcceptSym(".")) target.Add(AnyName());
            if (AcceptSym(":="))
            {
                var v = ParseExpr();
                ExpectSym(";");
                return new PlAssign { Target = target, Value = v };
            }
            _p = s;
            var e = ParsePrimary();
            FuncCall fc = e switch
            {
                FuncCall f => f,
                ColumnRef cr => new FuncCall { Name = cr.Name, Schema = cr.Parts.Count > 1 ? string.Join(".", cr.Parts.Take(cr.Parts.Count - 1)) : null },
                _ => throw At(PlsErr(103, $"Encountered the symbol \"{Cur.Raw}\""))
            };
            ExpectSym(";");
            return new PlCall { Call = fc };
        }
        throw At(PlsErr(103, $"Encountered the symbol \"{t.Raw}\" when expecting one of the following"));
    }

    string IdentPath()
    {
        var s = Cur.Kind == TokKind.BindVar ? ":" + Next().Text : Ident();
        while (AcceptSym(".")) s += "." + AnyName();
        return s;
    }

    Statement ParseCreatePlsql(bool orReplace)
    {
        _plsqlMode = true;
        int srcStart = _p;
        var st = new CreatePlsqlStmt { OrReplace = orReplace, SourcePos = Cur.Pos, ObjectType = Next().Text };
        (st.Schema, st.Name) = QualifiedName();
        if (st.ObjectType == "TRIGGER")
        {
            // BEFORE/AFTER INSERT OR UPDATE ON t FOR EACH ROW
            st.TriggerTiming = Next().Text;
            st.TriggerEvents = new List<string>();
            do
            {
                st.TriggerEvents.Add(Next().Text);
                if (Accept("OF")) { do Ident(); while (AcceptSym(",")); }
            } while (Accept("OR"));
            Expect("ON");
            (st.TriggerSchema, st.TriggerTable) = QualifiedName();
            if (Accept("FOR")) { Expect("EACH"); Expect("ROW"); st.ForEachRow = true; }
            if (Accept("WHEN")) { ExpectSym("("); ParseExpr(); ExpectSym(")"); }
            st.Body = ParseBlock();
            st.Source = SourceText(srcStart, _p);
            _plsqlMode = false;
            return st;
        }
        if (AcceptSym("("))
        {
            do
            {
                var p = new PlParam { Name = Ident() };
                if (Accept("IN")) { p.Mode = Accept("OUT") ? "IN OUT" : "IN"; }
                else if (Accept("OUT")) p.Mode = "OUT";
                Accept("NOCOPY");
                var tmp = new PlVarDecl();
                ParsePlType(tmp);
                p.Type = tmp.Type ?? DataType.Varchar;
                if (AcceptSym(":=") || Accept("DEFAULT")) p.Default = ParseExpr();
                st.Params.Add(p);
            } while (AcceptSym(","));
            ExpectSym(")");
        }
        if (st.ObjectType == "FUNCTION")
        {
            Expect("RETURN");
            var tmp = new PlVarDecl();
            ParsePlType(tmp);
            st.ReturnType = tmp.Type ?? DataType.Varchar;
            while (Accept("DETERMINISTIC") || Accept("PARALLEL_ENABLE") || Accept("RESULT_CACHE")) { }
        }
        if (Accept("AUTHID")) Next();
        if (!Accept("IS")) Expect("AS");
        var b = new PlBlock();
        ParseDecls(b);
        ParseBody(b);
        st.Body = b;
        st.Source = SourceText(srcStart, _p);
        _plsqlMode = false;
        return st;
    }
}
