namespace OracleSim.Engine;

/// <summary>FROM 句の 1 つの行ソース(表・ビュー・副問合せ)。</summary>
public sealed class SourceInfo
{
    public string Alias;          // 参照名(別名、なければ表名)
    public string TableName;
    public string Schema;
    public List<string> Columns = new();
    public List<DataType> Types = new();
    public List<bool> Hidden = new();   // INVISIBLE 列(* に含めない)
    public int Offset;
    public Table Table;
    public bool IsDual;
    public HashSet<string> UsingColumns; // JOIN USING/NATURAL で統合された列
}

/// <summary>結果セット。</summary>
public sealed class ResultSet
{
    public List<string> Names = new();
    public List<DataType> Types = new();
    public List<object[]> Rows = new();
    public List<Row[]> RowRefs;      // FOR UPDATE / ROWID 用
    public List<bool> Hidden;
    public int Count => Rows.Count;
}

/// <summary>1 文の実行文脈(スナップショット SCN、CTE、PL/SQL 変数など)。</summary>
public sealed class ExecContext
{
    public Session Session;
    public DbServer Server => Session.Server;
    public long SnapshotScn;
    public Dictionary<string, ResultSet> Ctes = new(StringComparer.Ordinal);
    public Dictionary<string, (List<string> Cols, QueryExpr Query)> CteDefs = new(StringComparer.Ordinal);
    public Plsql.Frame Plsql;          // PL/SQL 実行中の変数
    public Dictionary<string, object> TriggerRows; // :NEW / :OLD
    public bool ForModification;
    public int Depth;
    public Dictionary<string, decimal> NextvalCache = new(); // 同一行内の NEXTVAL は同じ値
    public string DefinerSchema;       // ビュー展開中の所有者

    public ExecContext(Session s)
    {
        Session = s;
        SnapshotScn = s.Txn != null && s.Txn.Serializable ? s.Txn.StartScn : s.Server.Scn;
    }

    public Container Container => Session.Container;
    public string CurrentSchema => DefinerSchema ?? Session.CurrentSchema;
}

/// <summary>式評価のスコープ(現在行・親スコープ・グループ)。</summary>
public sealed class Scope
{
    public ExecContext Ctx;
    public Scope Parent;
    public List<SourceInfo> Sources = new();
    public object[] Values = Array.Empty<object>();
    public Row[] RowRefs;
    public List<Scope> GroupRows;     // 集計対象の行(グループ)
    public bool Grouped;
    public long Rownum;
    public int Level;
    public Scope Prior;               // CONNECT BY の親行
    public Scope Root;                // CONNECT BY の根
    public bool IsLeaf;
    public List<string> Path;         // SYS_CONNECT_BY_PATH 用(祖先の Scope)
    public List<Scope> Ancestors;
    public Dictionary<Expr, object> Computed; // ウィンドウ関数の結果
    public Dictionary<string, object> Aliases; // ORDER BY で使う選択リストの別名

    public Scope(ExecContext ctx, Scope parent = null) { Ctx = ctx; Parent = parent; }

    public Scope CloneWith(object[] values, Row[] refs)
    {
        return new Scope(Ctx, Parent) { Sources = Sources, Values = values, RowRefs = refs };
    }
}
