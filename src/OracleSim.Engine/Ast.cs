namespace OracleSim.Engine;

// ===================== 式 =====================
public abstract class Expr
{
    public int Pos = -1;
    /// <summary>列見出しに使う元の式テキスト(空白を除いたもの)。</summary>
    public string Text;
}

public sealed class Literal : Expr { public object Value; public DataType Type; }
public sealed class ColumnRef : Expr
{
    public List<string> Parts = new();          // [schema.]table.column / alias.column / column
    public string Name => Parts[^1];
    public string Qualifier => Parts.Count >= 2 ? Parts[^2] : null;
    public string Schema => Parts.Count >= 3 ? Parts[^3] : null;
}
public sealed class StarExpr : Expr { public string Qualifier; }
public sealed class UnaryExpr : Expr { public string Op; public Expr Operand; }
public sealed class BinaryExpr : Expr { public string Op; public Expr Left, Right; public int OpPos = -1; }
public sealed class IsNullExpr : Expr { public Expr Operand; public bool Not; }
public sealed class IsBoolExpr : Expr { public Expr Operand; public bool Not; public bool Value; }
public sealed class BetweenExpr : Expr { public Expr Operand, Low, High; public bool Not; }
public sealed class LikeExpr : Expr { public Expr Operand, Pattern, Escape; public bool Not; }
public sealed class InExpr : Expr { public Expr Operand; public List<Expr> List; public QueryExpr Subquery; public bool Not; }
public sealed class ExistsExpr : Expr { public QueryExpr Subquery; public bool Not; }
public sealed class QuantifiedExpr : Expr { public Expr Left; public string Op; public bool All; public QueryExpr Subquery; public List<Expr> List; }
public sealed class SubqueryExpr : Expr { public QueryExpr Query; }
public sealed class CaseExpr : Expr { public Expr Operand; public List<(Expr When, Expr Then)> Whens = new(); public Expr Else; }
public sealed class CastExpr : Expr { public Expr Operand; public DataType Type; }
public sealed class BindExpr : Expr { public string Name; }
public sealed class TupleExpr : Expr { public List<Expr> Items = new(); }
public sealed class IntervalExpr : Expr { public Expr Value; public string Unit; public string ToUnit; }

public sealed class OverClause
{
    public List<Expr> PartitionBy = new();
    public List<OrderItem> OrderBy = new();
    public bool HasWindow; // ROWS/RANGE 句(簡略化: 指定があれば先頭〜現在行)
}

public sealed class FuncCall : Expr
{
    public string Schema;   // pkg.func の pkg、または schema
    public string Name;
    public List<Expr> Args = new();
    public bool Distinct;
    public bool Star;       // COUNT(*)
    public OverClause Over;
    public List<OrderItem> WithinGroup; // LISTAGG ... WITHIN GROUP (ORDER BY)
    public List<(string Key, Expr Value)> NamedArgs; // JSON_OBJECT('k' VALUE v)
    public string Keyword;  // EXTRACT(YEAR FROM ..) の YEAR / VECTOR_DISTANCE の距離指標など
    public DataType Returning;
    public bool IsAggregate;
}

// ===================== 問い合わせ =====================
public abstract class QueryExpr
{
    public List<OrderItem> OrderBy = new();
    public FetchClause Fetch;
    public List<CteDef> With = new();
    public int Pos;
}

public sealed class CteDef { public string Name; public List<string> Columns; public QueryExpr Query; }

public sealed class SelectItem { public Expr Expr; public string Alias; public bool AliasQuoted; }

public sealed class SelectQuery : QueryExpr
{
    public bool Distinct;
    public List<SelectItem> Items = new();
    public List<TableRef> From = new();
    public Expr Where;
    public List<Expr> GroupBy = new();
    public Expr Having;
    public Expr StartWith, ConnectBy;
    public bool NoCycle;
    public bool OrderSiblings;
    public ForUpdateClause ForUpdate;
}

public sealed class SetQuery : QueryExpr { public string Op; public bool All; public QueryExpr Left, Right; }
public sealed class ValuesQuery : QueryExpr { public List<List<Expr>> Rows = new(); }

public sealed class OrderItem { public Expr Expr; public bool Desc; public bool? NullsFirst; }
public sealed class FetchClause { public Expr Offset; public Expr Count; public bool Percent; public bool WithTies; public bool Approx; }
public sealed class ForUpdateClause { public bool NoWait; public int? Wait; public bool SkipLocked; public List<ColumnRef> Columns = new(); }

public abstract class TableRef { public string Alias; public int Pos; }
public sealed class NamedTableRef : TableRef
{
    public string Schema, Name;
    public string AsOfKind; public Expr AsOf; // SCN / TIMESTAMP
    public string DbLink;
}
public sealed class SubqueryTableRef : TableRef { public QueryExpr Query; public List<string> ColumnAliases; public bool Lateral; }
public sealed class JoinTableRef : TableRef
{
    public TableRef Left, Right;
    public string JoinType; // INNER, LEFT, RIGHT, FULL, CROSS
    public Expr On;
    public List<string> Using;
    public bool Natural;
}

// ===================== 文 =====================
public abstract class Statement
{
    public string Sql;
    public int Pos;
    public virtual string Kind => GetType().Name.Replace("Stmt", "");
}

public sealed class QueryStmt : Statement { public QueryExpr Query; }

public sealed class InsertStmt : Statement
{
    public string Schema, Table, Alias;
    public List<string> Columns;
    public List<List<Expr>> Values = new();
    public QueryExpr Select;
    public List<Expr> Returning; public List<string> ReturningInto;
}
public sealed class UpdateStmt : Statement
{
    public string Schema, Table, Alias;
    public List<(List<string> Cols, Expr Value)> Sets = new();
    public List<TableRef> From = new(); // 23ai: UPDATE ... FROM
    public Expr Where;
    public List<Expr> Returning; public List<string> ReturningInto;
}
public sealed class DeleteStmt : Statement
{
    public string Schema, Table, Alias;
    public List<TableRef> From = new();
    public Expr Where;
    public List<Expr> Returning; public List<string> ReturningInto;
}
public sealed class MergeStmt : Statement
{
    public string Schema, Table, Alias;
    public TableRef Source;
    public Expr On;
    public List<(string Col, Expr Value)> UpdateSets;
    public Expr UpdateWhere, DeleteWhere;
    public List<string> InsertColumns;
    public List<Expr> InsertValues;
    public Expr InsertWhere;
}

public sealed class ColumnDef
{
    public string Name;
    public DataType Type;
    public Expr Default;
    public bool DefaultOnNull;
    public bool NotNull;
    public bool Identity; public bool IdentityAlways; public long IdentityStart = 1, IdentityIncrement = 1;
    public string Domain; public string DomainSchema;
    public List<ConstraintDef> Inline = new();
    public List<(string Name, string Value)> Annotations;
    public bool Invisible;
    public Expr Virtual;
}

public sealed class ConstraintDef
{
    public string Name;
    public string Type; // P, U, R, C, N
    public List<string> Columns = new();
    public string RefSchema, RefTable;
    public List<string> RefColumns;
    public string OnDelete; // CASCADE / SET NULL
    public Expr Check;
    public string CheckText;
    public bool Disabled;
}

public sealed class CreateTableStmt : Statement
{
    public string Schema, Name;
    public bool IfNotExists;
    public List<ColumnDef> Columns = new();
    public List<ConstraintDef> Constraints = new();
    public QueryExpr AsSelect;
    public string Tablespace;
    public bool GlobalTemporary;
    public bool Immutable, Blockchain;
    public List<(string Name, string Value)> Annotations;
}

public sealed class CreateViewStmt : Statement
{
    public bool OrReplace, IfNotExists, Force;
    public string Schema, Name;
    public List<string> Columns;
    public QueryExpr Query;
    public string QueryText;
    public bool ReadOnly;
    public bool JsonDuality;
    public DualityDef Duality;
}

/// <summary>JSON リレーショナル・デュアリティ・ビューの定義(簡略)。</summary>
public sealed class DualityDef
{
    public string Table, Schema, Alias;
    public List<(string Key, string Column, DualityDef Nested, bool IsArray)> Fields = new();
    public List<string> Tags = new(); // INSERT UPDATE DELETE
    public List<string> JoinColumns; // 子の結合(親キー = 子列)
}

public sealed class CreateSequenceStmt : Statement
{
    public string Schema, Name; public bool IfNotExists;
    public long Start = 1, Increment = 1, Cache = 20; public long? MinValue, MaxValue; public bool Cycle; public bool Order;
    public bool IsAlter;
}
public sealed class CreateIndexStmt : Statement
{
    public string Schema, Name, TableSchema, Table; public bool Unique, Bitmap, IfNotExists;
    public List<string> Columns = new(); public List<string> ColumnTexts = new();
    public bool Vector; public string VectorOrg; public string Distance; public int? TargetAccuracy;
    public string Tablespace;
}
public sealed class DropStmt : Statement
{
    public string ObjectType; // TABLE VIEW SEQUENCE INDEX USER ROLE TABLESPACE SYNONYM PROCEDURE FUNCTION DOMAIN PLUGGABLE DATABASE
    public string Schema, Name; public bool IfExists, Cascade, Purge, IncludingContents, IncludingDatafiles, Force;
    public bool KeepDatafiles;
}
public sealed class TruncateStmt : Statement { public string Schema, Name; }
public sealed class RenameStmt : Statement { public string From, To; }
public sealed class CommentStmt : Statement { public string Schema, Table, Column; public string Text; public bool OnColumn; }

public sealed class AlterTableStmt : Statement
{
    public string Schema, Name;
    public string Action; // ADD_COLUMN, MODIFY_COLUMN, DROP_COLUMN, ADD_CONSTRAINT, DROP_CONSTRAINT, RENAME_COLUMN, RENAME_TO, ENABLE_ROW_MOVEMENT, DISABLE_ROW_MOVEMENT, READ_ONLY, READ_WRITE, SET_UNUSED, ENABLE_CONSTRAINT, DISABLE_CONSTRAINT, MOVE, ANNOTATIONS
    public List<ColumnDef> Columns = new();
    public List<string> Names = new();
    public ConstraintDef Constraint;
    public string NewName;
    public bool IfExists, IfNotExists;
}

public sealed class CreateUserStmt : Statement
{
    public bool IsAlter, IfNotExists;
    public string Name; public string Password; public bool NoAuthentication;
    public string DefaultTablespace, TempTablespace;
    public List<(string Ts, long? Bytes)> Quotas = new(); // null = UNLIMITED
    public bool? Lock; public bool ExpirePassword;
    public string Container; // ALL / CURRENT
    public bool IsRole; public string Profile;
}
public sealed class GrantStmt : Statement
{
    public bool Revoke;
    public List<string> Privileges = new();       // SELECT, CREATE SESSION, DBA ...
    public List<List<string>> PrivColumns = new();
    public string OnSchema, OnObject; // ON obj
    public bool OnSchemaGrant;        // 23ai スキーマ権限 ON SCHEMA hr
    public List<string> Grantees = new();
    public bool WithAdmin, WithGrant;
    public string Container;
}

public sealed class TransactionStmt : Statement { public string Action; public string Savepoint; public bool Force; public string Isolation; public bool ReadOnly; }
public sealed class AlterSessionStmt : Statement { public string Param; public string Value; public bool Advise; }
public sealed class AlterSystemStmt : Statement
{
    public string Action; // SET, RESET, SWITCH_LOGFILE, CHECKPOINT, ARCHIVE_LOG_CURRENT, FLUSH, KILL_SESSION, REGISTER
    public string Param; public string Value; public string Scope; public string Sid; public string Target;
    public bool Deferred;
}
public sealed class AlterDatabaseStmt : Statement
{
    public string Action; // MOUNT, OPEN, OPEN_READ_ONLY, OPEN_RESETLOGS, ARCHIVELOG, NOARCHIVELOG, FLASHBACK_ON, FLASHBACK_OFF, DATAFILE_ONLINE, DATAFILE_OFFLINE, DATAFILE_RESIZE, ADD_LOGFILE, DROP_LOGFILE, FORCE_LOGGING, CLOSE, DEFAULT_TABLESPACE, BACKUP_CONTROLFILE
    public string Target; public long? Size; public int? Group;
}
public sealed class PdbStmt : Statement
{
    public string Action; // CREATE, OPEN, CLOSE, SAVE_STATE, DISCARD_STATE, DROP, CLONE, UNPLUG, PLUG
    public string Name; public bool All; public bool Except; public List<string> Names = new();
    public string AdminUser, AdminPassword, From; public bool ReadOnly, Force, Immediate, IncludingDatafiles;
    public string FileNameConvertFrom, FileNameConvertTo, XmlFile;
    public bool Instances;
}
public sealed class TablespaceStmt : Statement
{
    public string Action; // CREATE, ALTER_ADD_DATAFILE, ALTER_OFFLINE, ALTER_ONLINE, ALTER_READ_ONLY, ALTER_READ_WRITE, RESIZE
    public string Name; public string Datafile; public long Size; public bool Autoextend; public bool Temporary, Undo, Bigfile;
    public bool IfNotExists;
}
public sealed class FlashbackStmt : Statement
{
    public string Schema, Table; public bool BeforeDrop; public string RenameTo;
    public string ToKind; public Expr To; // SCN / TIMESTAMP / RESTORE POINT
    public bool Database;
}
public sealed class PurgeStmt : Statement { public string What; public string Schema, Name; }
public sealed class CreateDomainStmt : Statement
{
    public bool IfNotExists; public string Schema, Name; public DataType Type; public Expr Default;
    public bool NotNull; public List<(string Name, Expr Check, string Text)> Checks = new(); public string DisplayText; public Expr Display;
    public List<(string Name, string Value)> Annotations;
}
public sealed class CreateRestorePointStmt : Statement { public string Name; public bool Guarantee; public bool Drop; }
public sealed class LockTableStmt : Statement { public string Schema, Table; public string Mode; public bool NoWait; }
public sealed class ExplainStmt : Statement { public Statement Target; }
public sealed class AnalyzeStmt : Statement { public string Schema, Table; }

// ===================== PL/SQL =====================
public sealed class PlsqlBlockStmt : Statement { public PlBlock Block; public string Source; }
public sealed class CreatePlsqlStmt : Statement
{
    public bool OrReplace; public string Schema, Name, ObjectType; // PROCEDURE / FUNCTION / TRIGGER
    public List<PlParam> Params = new(); public DataType ReturnType; public PlBlock Body; public string Source;
    public string TriggerTiming, TriggerTable, TriggerSchema; public List<string> TriggerEvents; public bool ForEachRow;
}
public sealed class CallStmt : Statement { public FuncCall Call; }

public sealed class PlParam { public string Name; public string Mode = "IN"; public DataType Type; public Expr Default; }
public sealed class PlVarDecl { public string Name; public DataType Type; public Expr Init; public bool Constant; public string AnchorTable, AnchorColumn; public bool RowType; public bool IsCursor; public QueryExpr CursorQuery; public bool IsException; }
public sealed class PlBlock
{
    public List<PlVarDecl> Decls = new();
    public List<PlStmt> Body = new();
    public List<(List<string> Names, List<PlStmt> Body)> Handlers = new();
    public string Label;
}
public abstract class PlStmt { public int Pos; }
public sealed class PlAssign : PlStmt { public List<string> Target; public Expr Value; }
public sealed class PlIf : PlStmt { public List<(Expr Cond, List<PlStmt> Body)> Branches = new(); public List<PlStmt> Else; }
public sealed class PlLoop : PlStmt { public List<PlStmt> Body = new(); public string Label; }
public sealed class PlWhile : PlStmt { public Expr Cond; public List<PlStmt> Body = new(); }
public sealed class PlForRange : PlStmt { public string Var; public Expr From, To; public bool Reverse; public List<PlStmt> Body = new(); }
public sealed class PlForQuery : PlStmt { public string Var; public QueryExpr Query; public string CursorName; public List<PlStmt> Body = new(); }
public sealed class PlExit : PlStmt { public Expr When; public bool Continue; }
public sealed class PlSql : PlStmt { public Statement Stmt; public List<string> Into; }
public sealed class PlCall : PlStmt { public FuncCall Call; }
public sealed class PlReturn : PlStmt { public Expr Value; }
public sealed class PlRaise : PlStmt { public string Name; }
public sealed class PlNull : PlStmt { }
public sealed class PlNested : PlStmt { public PlBlock Block; }
public sealed class PlExecImmediate : PlStmt { public Expr Sql; public List<string> Into; }
public sealed class PlCase : PlStmt { public Expr Operand; public List<(Expr When, List<PlStmt> Body)> Whens = new(); public List<PlStmt> Else; }
public sealed class PlOpenFetchClose : PlStmt { public string Action; public string Cursor; public List<string> Into; }
