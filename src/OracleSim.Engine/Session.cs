using System.Text;

namespace OracleSim.Engine;

/// <summary>UNDO レコード(ロールバックで行を元に戻すための前イメージ)。</summary>
public sealed class UndoRecord
{
    public Table Table;
    public Row Row;
    public bool RowWasInserted;    // この操作で新規に作った行
    public Transaction PrevTxn;
    public object[] PrevValues;
    public bool PrevDeleted;
    public bool PrevLockedOnly;
    public string Op;              // INSERT / UPDATE / DELETE / LOCK
}

public sealed class Transaction
{
    public long Id;
    public int Usn, Slot, Sqn;
    public Session Session;
    public long StartScn;
    public DateTime StartTime;
    public List<UndoRecord> Undo = new();
    public Dictionary<string, int> Savepoints = new();
    public Dictionary<Table, int> TableLocks = new(); // TM ロックのモード(3=RX, 4=S, 6=X)
    public long RedoBytes;
    public bool ReadOnly;
    public bool Serializable;
    public string Xid => $"{Usn}.{Slot}.{Sqn}";
    public string XidHex => $"{Usn:X4}{Slot:X4}{Sqn:X8}";
    public int UsedUrec => Undo.Count;
    public int UsedUblk => Math.Max(1, (Undo.Count + 29) / 30);
    public HashSet<Row> TouchedRows = new();
}

/// <summary>ロック待ちで止まっている文。保持者のコミット/ロールバック後に再実行する。</summary>
public sealed class PendingWait
{
    public Transaction Holder;
    public string Event;
    public DateTime Since;
    public Func<string> Retry;       // 再実行して出力テキストを返す
    public Table Table;
}

public sealed class Session
{
    public int Sid;
    public int Serial;
    public DbServer Server;
    public string UserName;          // ログインユーザー(SYS など)
    public string CurrentSchema;
    public Container Container;
    public bool IsSysdba;
    public bool Connected;
    public string Killed;            // インスタンス停止などで切断された(次の操作で ORA-03113)
    public bool IsBackground;
    public Transaction Txn;
    public string Label;             // 画面上のセッション名(A / B)
    public DateTime LogonTime;
    public string Program = "sqlplus@oracle-sim (TNS V1-V3)";
    public string Machine = "oracle-sim";
    public string Status => Wait != null ? "ACTIVE" : "INACTIVE";
    public PendingWait Wait;
    public string LastSql;
    public string LastSqlId;

    // NLS
    public string NlsDateFormat = "DD-MON-RR";
    public string NlsTimestampFormat = "DD-MON-RR HH.MI.SSXFF AM";
    public string NlsTimestampTzFormat = "DD-MON-RR HH.MI.SSXFF AM TZR";
    public string NlsLanguage = "AMERICAN";
    public string NlsTerritory = "AMERICA";
    public string NlsSort = "BINARY";

    public Dictionary<string, decimal> SeqCurrval = new();
    public Dictionary<string, object> BindVars = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, DataType> BindTypes = new(StringComparer.OrdinalIgnoreCase);
    public StringBuilder DbmsOutput = new();
    public bool DbmsOutputEnabled;
    public bool IsolationSerializable;

    // 統計(V$MYSTAT / AUTOTRACE 用)
    public Dictionary<string, long> Stats = new();
    public void Stat(string name, long delta = 1)
    {
        Stats.TryGetValue(name, out var v);
        Stats[name] = v + delta;
        Server.SysStat(name, delta);
    }

    public string ConName => Container?.Name ?? "CDB$ROOT";
    public int ConId => Container?.ConId ?? 1;

    public Session(DbServer server) { Server = server; }

    /// <summary>トランザクションを開始(まだなければ)。</summary>
    public Transaction BeginTxn()
    {
        if (Txn != null) return Txn;
        Txn = Server.NewTransaction(this);
        return Txn;
    }
}
