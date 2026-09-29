namespace OracleSim.Engine;

// ===================== 論理構造(辞書) =====================

/// <summary>コンテナ(CDB$ROOT / PDB$SEED / PDB)。</summary>
public sealed class Container
{
    public int ConId;
    public string Name;
    public string OpenMode = "MOUNTED"; // READ WRITE / READ ONLY / MOUNTED
    public bool IsRoot => ConId == 1;
    public bool IsSeed => Name == "PDB$SEED";
    public bool SavedState;
    public bool Unplugged;
    public long Dbid;
    public string Guid;
    public DateTime Created;
    public bool Restricted;
    public Dictionary<string, User> Users = new();
    public Dictionary<string, Role> Roles = new();
    public Dictionary<string, Tablespace> Tablespaces = new();
    public List<Grant> Grants = new();
    public List<RecycleBinEntry> RecycleBin = new();
    public int NextObjectId = 73000;
    public int NextConstraintNo = 8700;
    public string DefaultTablespace = "USERS";
    public string DefaultTempTablespace = "TEMP";
    public bool IsOpen => OpenMode is "READ WRITE" or "READ ONLY";

    public User FindUser(string name) => name != null && Users.TryGetValue(name, out var u) ? u : null;
}

public sealed class User
{
    public string Name;
    public string Password;
    public int UserId;
    public string AccountStatus = "OPEN";
    public string DefaultTablespace = "USERS";
    public string TempTablespace = "TEMP";
    public DateTime Created;
    public bool Common;
    public bool OracleMaintained;
    public bool NoAuthentication;
    public string Profile = "DEFAULT";
    public Dictionary<string, long> Quotas = new(); // -1 = UNLIMITED
    public Dictionary<string, DbObject> Objects = new();   // 表・ビュー・順序・PL/SQL・ドメインの名前空間
    public Dictionary<string, Index> Indexes = new();
    public Dictionary<string, Constraint> Constraints = new();
    public DateTime? LastLogin;
}

public sealed class Role
{
    public string Name;
    public bool Common;
    public bool OracleMaintained;
}

/// <summary>権限付与(システム権限・オブジェクト権限・ロール・スキーマ権限)。</summary>
public sealed class Grant
{
    public string Grantee;
    public string Privilege;      // CREATE SESSION / SELECT / ロール名 など
    public string Owner, ObjectName; // オブジェクト権限のとき
    public string Schema;         // 23ai スキーマ権限(SELECT ANY TABLE ON SCHEMA hr)
    public bool IsRole;
    public bool AdminOption;
    public bool GrantOption;
    public string Grantor;
    public bool Common;
    public string Column;
}

public sealed class Tablespace
{
    public string Name;
    public string Contents = "PERMANENT"; // PERMANENT / UNDO / TEMPORARY
    public string Status = "ONLINE";      // ONLINE / OFFLINE / READ ONLY
    public bool Bigfile = true;
    public int BlockSize = 8192;
    public List<Datafile> Files = new();
}

public abstract class DbObject
{
    public string Owner, Name;
    public int ObjectId;
    public DateTime Created, LastDdl;
    public string Status = "VALID";
    public abstract string ObjectType { get; }
    public List<(string Name, string Value)> Annotations = new();
}

public sealed class Column
{
    public string Name;
    public DataType Type;
    public bool Nullable = true;
    public Expr Default; public string DefaultText; public bool DefaultOnNull;
    public bool Identity; public bool IdentityAlways; public string IdentitySequence;
    public string Domain;
    public string DomainOwner;
    public bool Invisible;
    public Expr Virtual; public string VirtualText;
    public string Comment;
    public int ColumnId;
    public List<(string Name, string Value)> Annotations = new();
}

public sealed class Constraint
{
    public string Owner, Name, TableName;
    public string Type; // P U R C
    public List<string> Columns = new();
    public string RefOwner, RefConstraint, RefTable;
    public string DeleteRule = "NO ACTION";
    public Expr Check; public string CheckText;
    public bool Enabled = true;
    public bool Generated; // SYS_Cnnnn
    public string IndexName;
    public DateTime LastChange;
    public bool IsNotNull; // NOT NULL 制約(CHECK "COL" IS NOT NULL)
    public string Domain;  // ドメイン由来
    public string DomainOwner, DomainConstraint;
}

/// <summary>行の確定済みバージョン(読み取り一貫性・フラッシュバック問合せ用)。Values=null は削除。</summary>
public sealed class RowVersion
{
    public long Scn;
    public object[] Values;
    public long TxnId;
}

public sealed class Row
{
    public long Id;           // ROWID の元
    public int Block;         // 所属ブロック番号(学習用の簡易モデル)
    public List<RowVersion> Versions = new();
    public Transaction PendingTxn;
    public object[] PendingValues; // 未コミットの新しい値(null で削除)
    public bool PendingDeleted;
    public bool LockedOnly;   // SELECT FOR UPDATE による行ロックのみ
    public Row() { }

    public RowVersion Latest => Versions.Count > 0 ? Versions[^1] : null;
    public bool CommittedExists => Latest != null && Latest.Values != null;
}

public sealed class Table : DbObject
{
    public override string ObjectType => "TABLE";
    public List<Column> Columns = new();
    public List<Row> Rows = new();
    public string Tablespace = "USERS";
    public bool RowMovement;
    public bool ReadOnly;
    public bool SegmentCreated;
    public bool Temporary;
    public bool Immutable, Blockchain;
    public string Comment;
    public int DataObjectId;
    public long NextRowId = 1;
    public int RowsPerBlock = 20;
    public long NumRowsStat = -1;  // 統計(DBMS_STATS で収集)
    public DateTime? LastAnalyzed;
    public Container Container;

    public Column FindColumn(string name) => Columns.FirstOrDefault(c => c.Name == name);
    public int ColumnIndex(string name) => Columns.FindIndex(c => c.Name == name);
    public IEnumerable<Column> VisibleColumns => Columns.Where(c => !c.Invisible);
}

public sealed class View : DbObject
{
    public override string ObjectType => "VIEW";
    public QueryExpr Query;
    public string QueryText;
    public List<string> ColumnNames;
    public bool ReadOnly;
    public DualityDef Duality;
    public bool IsDuality => Duality != null;
}

public sealed class Sequence : DbObject
{
    public override string ObjectType => "SEQUENCE";
    public long Start = 1, Increment = 1, Cache = 20;
    public long MinValue = 1, MaxValue = long.MaxValue; // long.MaxValue は既定(9999999999999999999999999999)として表示
    public bool Cycle, Order;
    public long NextValue;   // 次に払い出す値
    public bool IsIdentity;
}

public sealed class Index : DbObject
{
    public override string ObjectType => "INDEX";
    public string TableOwner, TableName;
    public List<string> Columns = new();
    public bool Unique;
    public string IndexType = "NORMAL"; // NORMAL / BITMAP / VECTOR
    public string VectorOrg, Distance; public int? TargetAccuracy;
    public string Tablespace = "USERS";
    public string ConstraintName;
}

public sealed class PlsqlUnit : DbObject
{
    public string Kind;
    public override string ObjectType => Kind;
    public CreatePlsqlStmt Def;
    public string Source;
    public List<(int Line, int Col, string Text)> Errors = new();
}

public sealed class Domain : DbObject
{
    public override string ObjectType => "DOMAIN";
    public CreateDomainStmt Def;
    public DataType Type => Def.Type;
}

public sealed class RecycleBinEntry
{
    public string Owner;
    public string ObjectName;   // BIN$...
    public string OriginalName;
    public string Type = "TABLE";
    public string Operation = "DROP";
    public DateTime DropTime;
    public long DropScn;
    public string Tablespace;
    public DbObject Object;
    public List<Index> Indexes = new();
    public List<Constraint> Constraints = new();
    public bool CanUndrop = true;
    public bool CanPurge = true;
}

// ===================== 物理構造 =====================

public sealed class Datafile
{
    public int FileNo;
    public int ConId;
    public string Name;
    public string Tablespace;
    public long Bytes;
    public string Status = "ONLINE"; // SYSTEM / ONLINE / OFFLINE / RECOVER
    public bool Exists = true;
    public bool NeedsRecovery;
    public long CheckpointScn;
    public bool Autoextend = true;
    public bool Temp;
    public bool IsSystemFile => Tablespace == "SYSTEM";
}

public sealed class ControlFile
{
    public string Name;
    public bool Exists = true;
}

public sealed class RedoGroup
{
    public int Group;
    public long Sequence;
    public long Bytes = 200L * 1024 * 1024;
    public long Used;
    public string Status = "INACTIVE"; // CURRENT / ACTIVE / INACTIVE / UNUSED
    public bool Archived;
    public long FirstChange;
    public DateTime FirstTime;
    public long NextChange = long.MaxValue;
    public string Member;
}

public sealed class ArchivedLog
{
    public long Recid;
    public string Name;
    public long Sequence;
    public long FirstChange, NextChange;
    public DateTime FirstTime, CompletionTime;
    public long Blocks;
    public bool Deleted;
    public long ResetlogsId;
}

public sealed class Parameter
{
    public string Name;
    public string Type; // boolean / string / integer / big integer / number
    public string Value;          // メモリ上の値
    public string SpfileValue;    // SPFILE の値
    public string DefaultValue;
    public bool IsDefault = true;
    public bool SysModifiable = true;  // ALTER SYSTEM で即時変更できるか(false=FALSE, SCOPE=SPFILE のみ)
    public bool SesModifiable;
    public bool PdbModifiable;
    public string Description;
    public bool IsBytes;
}

public sealed class AlertEntry
{
    public DateTime Time;
    public string Text;
    public string Source; // PDB 名など
}

/// <summary>アーキテクチャ図のアニメーション用イベント。</summary>
public sealed class ArchEvent
{
    public DateTime Time;
    public string Kind;    // SERVER_READ, BUFFER_DIRTY, UNDO, REDO_GEN, LGWR, DBWR, CKPT, LOG_SWITCH, ARCH, SMON, PMON, STARTUP, SHUTDOWN, PHASE
    public string Process; // SERVER, LGWR, DBW0, CKPT, ARC0, SMON, PMON ...
    public string Message;
    public int SessionSid;
    public long Amount;
}
