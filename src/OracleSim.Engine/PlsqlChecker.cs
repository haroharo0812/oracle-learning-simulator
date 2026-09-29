namespace OracleSim.Engine;

/// <summary>
/// PL/SQL の簡易コンパイル・チェック。宣言されていない識別子(呼び出し先・代入先)を PLS-00201 として検出する。
/// 実機と同じく、エラーがあってもオブジェクトは INVALID として作成される。
/// </summary>
public static class PlsqlChecker
{
    static readonly HashSet<string> BuiltinPackages = new()
    {
        "DBMS_OUTPUT", "DBMS_LOCK", "DBMS_SESSION", "DBMS_STATS", "DBMS_VECTOR", "DBMS_APPLICATION_INFO", "DBMS_FLASHBACK", "DBMS_RANDOM", "DBMS_UTILITY"
    };

    public static List<(int Line, int Col, string Text)> Check(Executor ex, CreatePlsqlStmt st, int sourceOffset)
    {
        var errors = new List<(int, int, string)>();
        var declared = new HashSet<string>(st.Params.Select(p => p.Name));
        var text = st.Source ?? "";
        (int, int) Pos(int absPos)
        {
            int rel = Math.Max(0, absPos - sourceOffset);
            int line = 1, col = 1;
            for (int i = 0; i < rel && i < text.Length; i++) { if (text[i] == '\n') { line++; col = 1; } else col++; }
            return (line, col);
        }
        void Block(PlBlock b, HashSet<string> scope)
        {
            var s = new HashSet<string>(scope);
            foreach (var d in b.Decls) s.Add(d.Name);
            List(b.Body, s);
            foreach (var h in b.Handlers) List(h.Body, s);
        }
        void List(List<PlStmt> list, HashSet<string> scope)
        {
            foreach (var p in list) Stmt(p, scope);
        }
        void Undeclared(PlStmt p, string name)
        {
            var (l, c) = Pos(p.Pos);
            errors.Add((l, c, "PL/SQL: Statement ignored"));
            errors.Add((l, c, $"PLS-00201: identifier '{name}' must be declared"));
        }
        void Stmt(PlStmt p, HashSet<string> scope)
        {
            switch (p)
            {
                case PlAssign a:
                    if (!a.Target[0].StartsWith(":") && !scope.Contains(a.Target[0])) Undeclared(p, string.Join(".", a.Target));
                    break;
                case PlCall c:
                {
                    var call = c.Call;
                    if (call.Schema == null)
                    {
                        if (call.Name is "RAISE_APPLICATION_ERROR" || call.Name == st.Name) break;
                        if (ex.FindPlsqlUnit(st.Schema, call.Name, null) == null) Undeclared(p, call.Name);
                    }
                    else if (!BuiltinPackages.Contains(call.Schema) && ex.FindPlsqlUnit(call.Schema, call.Name, null) == null)
                        Undeclared(p, $"{call.Schema}.{call.Name}");
                    break;
                }
                case PlIf i:
                    foreach (var (_, body) in i.Branches) List(body, scope);
                    if (i.Else != null) List(i.Else, scope);
                    break;
                case PlCase cs:
                    foreach (var (_, body) in cs.Whens) List(body, scope);
                    if (cs.Else != null) List(cs.Else, scope);
                    break;
                case PlLoop l: List(l.Body, scope); break;
                case PlWhile w: List(w.Body, scope); break;
                case PlForRange f: List(f.Body, new HashSet<string>(scope) { f.Var }); break;
                case PlForQuery f: List(f.Body, new HashSet<string>(scope) { f.Var }); break;
                case PlNested n: Block(n.Block, scope); break;
            }
        }
        if (st.Body != null) Block(st.Body, declared);
        return errors;
    }
}
