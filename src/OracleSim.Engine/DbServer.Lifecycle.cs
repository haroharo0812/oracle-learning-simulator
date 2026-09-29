using System.Text;

namespace OracleSim.Engine;

/// <summary>インスタンスの起動・停止(STARTUP / SHUTDOWN / ALTER DATABASE MOUNT・OPEN)。</summary>
public sealed partial class DbServer
{
    public static readonly (string Name, string Desc)[] CoreBackgroundProcesses =
    {
        ("PMON", "process cleanup"), ("CLMN", "process cleanup"), ("PSP0", "process spawner 0"), ("VKTM", "Virtual Keeper of TiMe process"),
        ("GEN0", "generic0"), ("MMAN", "Memory Manager"), ("DIAG", "diagnosibility process"), ("DBRM", "DataBase Resource Manager"),
        ("DIA0", "diagnosibility process 0"), ("DBW0", "db writer process 0"), ("LGWR", "Redo etc."), ("CKPT", "checkpoint"),
        ("SMON", "System Monitor Process"), ("SMCO", "Space Manager Process"), ("RECO", "distributed recovery"), ("LREG", "Listener Registration"),
        ("PXMN", "PX Monitor"), ("MMON", "Manageability Monitor Process"), ("MMNL", "Manageability Monitor Process 2"), ("TMON", "Transport Monitor"),
        ("CJQ0", "Job Queue Coordinator"), ("AQPC", "AQ Process Coord")
    };

    /// <summary>起動時に確保したベクトル・メモリ(VECTOR_MEMORY_SIZE は OPEN 中に 0 から増やせない)。</summary>
    public long VectorMemory;

    public long SgaTotal => 1603398928;
    public long SgaFixed => 5033232;
    // 実機: VECTOR_MEMORY_SIZE=256M で Variable Size が 48MB、Database Buffers が 208MB 減る
    public long SgaVariable => 436207616 - VectorMemory * 3 / 16;
    public long SgaBuffers => 1157627904 - VectorMemory * 13 / 16;
    public long SgaRedo => 4530176;

    public string SgaSummary()
    {
        var sb = new StringBuilder();
        sb.Append('\n');
        sb.Append($"Total System Global Area {SgaTotal,10} bytes\n");
        sb.Append($"Fixed Size               {SgaFixed,10} bytes\n");
        sb.Append($"Variable Size            {SgaVariable,10} bytes\n");
        sb.Append($"Database Buffers         {SgaBuffers,10} bytes\n");
        sb.Append($"Redo Buffers             {SgaRedo,10} bytes");
        if (VectorMemory > 0) sb.Append($"\nVector Memory Area       {VectorMemory,10} bytes");
        return sb.ToString();
    }

    /// <summary>STARTUP [NOMOUNT|MOUNT|OPEN] [FORCE] [RESTRICT]。SQL*Plus に表示する文字列を返す。</summary>
    public string Startup(string mode = "OPEN", bool force = false, bool restrict = false, bool quiet = false, Session by = null)
    {
        var sb = new StringBuilder();
        if (State != InstanceState.Shutdown)
        {
            if (!force) throw Ora.E(1081, "cannot start already-running ORACLE - shut it down first");
            Shutdown("ABORT", by, quietOutput: true);
            if (!quiet) sb.Append("ORACLE instance shut down.\n");
        }
        // ---- NOMOUNT ----
        Alert($"Starting ORACLE instance (normal) (OS id: {4000 + new Random().Next(1000)})");
        Alert("************************************************************\nInstance SGA_TARGET = 1536 MB and SGA_MAX_SIZE = 1536 MB\n************************************************************");
        Alert($"Using parameter settings in server-side spfile {Param("spfile")}");
        var nd = Parameters.Values.Where(p => !p.IsDefault).OrderBy(p => p.Name).ToList();
        if (nd.Count > 0)
            Alert("System parameters with non-default values:\n" + string.Join("\n", nd.Select(p => $"  {p.Name,-24} = \"{p.Value}\"")));
        // SPFILE の内容でパラメータを初期化(SCOPE=SPFILE で変えた値はここで有効になる)
        foreach (var p in Parameters.Values) { p.Value = p.SpfileValue; p.IsDefault = p.Value == p.DefaultValue; }
        VectorMemory = ParamBytes("vector_memory_size");
        State = InstanceState.NoMount;
        StartupTime = Now();
        RestrictedSession = restrict;
        CachedBlocks.Clear(); DirtyBlocks.Clear(); UndoDirtyBlocks = 0; RedoBufferBytes = 0;
        Emit("STARTUP", "SERVER", "STARTUP NOMOUNT: パラメータファイル(SPFILE)を読み込み、SGA を割り当ててバックグラウンド・プロセスを起動", by);
        int pid = 2;
        foreach (var (n, _) in CoreBackgroundProcesses)
            Alert($"{n} started with pid={pid++}, OS id={3900 + pid * 7}");
        if (ArchiveLogMode) Alert("ARC0 started with pid=" + pid++);
        Emit("PHASE", "PMON", "バックグラウンド・プロセス(PMON/DBW0/LGWR/CKPT/SMON など)が起動した", by);
        if (!quiet) sb.Append("ORACLE instance started.\n").Append(SgaSummary()).Append('\n');
        if (mode == "NOMOUNT") return sb.ToString().TrimEnd('\n');
        // ---- MOUNT ----
        try { MountDatabase(by); }
        catch (OracleException ex)
        {
            sb.Append(ex.Format());
            return sb.ToString();
        }
        if (!quiet) sb.Append("Database mounted.\n");
        if (mode == "MOUNT") return sb.ToString().TrimEnd('\n');
        // ---- OPEN ----
        try { OpenDatabase(by, false); }
        catch (OracleException ex)
        {
            sb.Append(ex.Format());
            return sb.ToString();
        }
        if (!quiet) sb.Append("Database opened.");
        return sb.ToString().TrimEnd('\n');
    }

    public void MountDatabase(Session by)
    {
        if (State == InstanceState.Shutdown) throw Ora.NotAvailable();
        if (State != InstanceState.NoMount) throw Ora.E(1100, "database already mounted");
        Alert("ALTER DATABASE   MOUNT");
        var missing = ControlFiles.FirstOrDefault(c => !c.Exists);
        if (missing != null)
        {
            Alert($"ORA-00210: cannot open the specified control file\nORA-00202: control file: '{missing.Name}'\nORA-27037: unable to obtain file status\nLinux-x86_64 Error: 2: No such file or directory\nORA-205 signalled during: ALTER DATABASE   MOUNT...");
            Emit("ERROR", "SERVER", $"制御ファイル {missing.Name} が見つからないためマウントできない(制御ファイルは多重化された全コピーが必要)", by);
            throw Ora.E(205, "error in identifying control file, check alert log for more info");
        }
        State = InstanceState.Mount;
        var cur = RedoGroups.First(g => g.Status == "CURRENT");
        Alert($"Successful mount of redo thread 1, Reference Log Seq {cur.Sequence}\nDatabase mounted in Exclusive Mode\nCompleted: ALTER DATABASE   MOUNT");
        Emit("MOUNT", "CKPT", $"MOUNT: 制御ファイル({ControlFiles.Count} 多重化)を読み込み、データファイルと REDO ログの位置を把握", by);
        foreach (var c in Containers) c.OpenMode = "MOUNTED";
        NotifyChanged();
    }

    public void OpenDatabase(Session by, bool resetlogs, bool readOnly = false)
    {
        if (State == InstanceState.Shutdown) throw Ora.NotAvailable();
        if (State == InstanceState.NoMount) throw Ora.NotMounted();
        if (State == InstanceState.Open) throw Ora.E(1531, "a database already open by the instance");
        Alert(resetlogs ? "ALTER DATABASE OPEN RESETLOGS" : "ALTER DATABASE OPEN");
        if (NeedsResetlogs && !resetlogs)
            throw Ora.E(1589, "must use RESETLOGS or NORESETLOGS option for database open");
        if (!NeedsResetlogs && resetlogs)
            throw Ora.E(1139, "RESETLOGS option only valid after an incomplete database recovery");
        // ルート(CON_ID=1)のデータファイルを確認
        foreach (var df in Datafiles.Where(d => !d.Temp && d.ConId == 1 && d.Status != "OFFLINE"))
        {
            if (!df.Exists)
            {
                var e = Ora.E(1157, $"cannot identify/lock data file {df.FileNo} - see DBWR trace file");
                e.Details.Add($"ORA-01110: data file {df.FileNo}: '{df.Name}'");
                Alert($"Errors in file .../FREE_dbw0_{4100}.trc:\nORA-01157: cannot identify/lock data file {df.FileNo} - see DBWR trace file\nORA-01110: data file {df.FileNo}: '{df.Name}'\nORA-27037: unable to obtain file status\nLinux-x86_64 Error: 2: No such file or directory");
                Emit("ERROR", "DBW0", $"データファイル {df.FileNo} が見つからないため OPEN できない → RMAN で RESTORE/RECOVER が必要", by);
                throw e;
            }
            if (df.NeedsRecovery)
            {
                var e = Ora.E(1113, $"file {df.FileNo} needs media recovery");
                e.Details.Add($"ORA-01110: data file {df.FileNo}: '{df.Name}'");
                throw e;
            }
        }
        if (NeedsCrashRecovery)
        {
            var cur = RedoGroups.First(g => g.Status == "CURRENT");
            long kb = Math.Max(1, RedoSinceCheckpoint / 1024 + 37);
            int blocks = Math.Max(3, (int)(RedoSinceCheckpoint / 900) + 12);
            Alert($"Beginning crash recovery of 1 threads\n parallel recovery started with 2 processes\n Thread 1: Recovery starting at checkpoint rba (logseq {cur.Sequence} block 2), scn {CheckpointScn}\nStarted redo scan\nCompleted redo scan\n read {kb} KB redo, {blocks} data blocks need recovery\nStarted redo application at\n Thread 1: logseq {cur.Sequence}, block 2, offset 0\nRecovery of Online Redo Log: Thread 1 Group {cur.Group} Seq {cur.Sequence} Reading mem 0\n  Mem# 0: {cur.Member}\nCompleted redo application of {kb / 1024.0:0.00}MB\nCompleted crash recovery at\n Thread 1: RBA {cur.Sequence}.{kb * 2}.16, nab {kb * 2}, scn 0x{Scn + 5:x16}\n {blocks} data blocks read, {blocks} data blocks written, {kb} redo k-bytes read");
            Emit("SMON", "SMON", $"インスタンス・リカバリ(ロールフォワード): オンライン REDO ログから {kb} KB の REDO を適用し、チェックポイント以降の変更を復元", by);
            NeedsCrashRecovery = false;
        }
        // 未コミットのままインスタンスが落ちたトランザクションを SMON がロールバック(トランザクション・リカバリ)
        int rolled = RecoverDeadTransactions();
        if (rolled > 0)
        {
            Alert($"SMON: enabling tx recovery\nSMON: Parallel transaction recovery tried\n{rolled} dead transaction(s) rolled back");
            Emit("SMON", "SMON", $"トランザクション・リカバリ(ロールバック): 異常終了時に未コミットだった {rolled} 件の変更を UNDO で取り消し", by);
        }
        if (resetlogs)
        {
            ResetlogsId++;
            foreach (var g in RedoGroups) { g.Sequence = 0; g.Status = "UNUSED"; g.Used = 0; g.Archived = false; }
            RedoGroups[0].Status = "CURRENT"; RedoGroups[0].Sequence = 1; RedoGroups[0].FirstChange = Scn; RedoGroups[0].FirstTime = Now();
            NeedsResetlogs = false;
            Alert($"RESETLOGS after incomplete recovery UNTIL CHANGE {Scn}\nOnline log {RedoGroups[0].Member}: Thread 1 Group 1 was previously cleared\nNew incarnation created. Resetlogs ID {ResetlogsId}");
            Emit("PHASE", "SERVER", "OPEN RESETLOGS: REDO ログ順序番号を 1 にリセットし、新しいインカネーションを作成", by);
        }
        State = InstanceState.Open;
        ReadOnlyOpen = readOnly;
        Root.OpenMode = readOnly ? "READ ONLY" : "READ WRITE";
        foreach (var c in Containers.Where(c => !c.IsRoot))
        {
            if (c.IsSeed) { c.OpenMode = "READ ONLY"; continue; }
            if (c.SavedState)
            {
                try { OpenPdb(c, false, by, quiet: true); }
                catch (OracleException ex)
                {
                    Alert($"{c.Name}({c.ConId}):Pluggable database {c.Name} open failed: {ex.Message}");
                }
            }
        }
        var curg = RedoGroups.First(g => g.Status == "CURRENT");
        Alert($"Opening redo thread 1, sequence {curg.Sequence}\nThread 1 opened at log sequence {curg.Sequence}\n  Current log# {curg.Group} seq# {curg.Sequence} mem# 0: {curg.Member}\nSMON: enabling cache recovery\nDatabase Characterset is AL32UTF8\nCompleted: ALTER DATABASE OPEN");
        Emit("OPEN", "SMON", "OPEN: 全データファイルとオンライン REDO ログを開き、データベースを利用可能にした", by);
        NextScn();
        NotifyChanged();
    }

    int RecoverDeadTransactions()
    {
        int n = 0;
        foreach (var c in Containers)
            foreach (var u in c.Users.Values)
                foreach (var t in u.Objects.Values.OfType<Table>())
                {
                    for (int i = t.Rows.Count - 1; i >= 0; i--)
                    {
                        var r = t.Rows[i];
                        if (r.PendingTxn == null) continue;
                        if (r.PendingTxn.Session != null && r.PendingTxn.Session.Connected && r.PendingTxn.Session.Txn == r.PendingTxn) continue;
                        n++;
                        if (r.Versions.Count == 0) t.Rows.RemoveAt(i);
                        else { r.PendingTxn = null; r.PendingValues = null; r.PendingDeleted = false; r.LockedOnly = false; }
                    }
                }
        return n;
    }

    public void OpenPdb(Container c, bool readOnly, Session by, bool quiet = false)
    {
        if (State != InstanceState.Open) throw Ora.NotOpen();
        if (c.IsSeed) throw Ora.E(65017, "seed pluggable database may not be dropped or altered");
        if (c.IsOpen) throw Ora.E(65019, "pluggable database " + c.Name + " already open");
        foreach (var df in Datafiles.Where(d => !d.Temp && d.ConId == c.ConId && d.Status != "OFFLINE"))
        {
            if (!df.Exists)
            {
                var e = Ora.E(1157, $"cannot identify/lock data file {df.FileNo} - see DBWR trace file");
                e.Details.Add($"ORA-01110: data file {df.FileNo}: '{df.Name}'");
                Emit("ERROR", "DBW0", $"PDB {c.Name} のデータファイル {df.FileNo} が見つからない → RMAN で RESTORE/RECOVER するか、ファイルを OFFLINE にしてから OPEN", by);
                throw e;
            }
            if (df.NeedsRecovery)
            {
                var e = Ora.E(1113, $"file {df.FileNo} needs media recovery");
                e.Details.Add($"ORA-01110: data file {df.FileNo}: '{df.Name}'");
                throw e;
            }
        }
        c.OpenMode = readOnly ? "READ ONLY" : "READ WRITE";
        Alert($"{c.Name}({c.ConId}):Opening pdb with Resource Manager plan: DEFAULT_PLAN\nCompleted: Pluggable database {c.Name} opened {(readOnly ? "read only" : "read write")}");
        if (!quiet) Emit("PDB", "SERVER", $"PDB {c.Name} を {c.OpenMode} でオープン", by);
        NotifyChanged();
    }

    public void ClosePdb(Container c, bool immediate, Session by)
    {
        if (c.IsSeed) throw Ora.E(65017, "seed pluggable database may not be dropped or altered");
        if (!c.IsOpen)
        {
            throw Ora.E(65020, "pluggable database " + c.Name + " already closed");
        }
        foreach (var s in Sessions.Where(s => s.Container == c && s != by && !s.IsSysdba).ToList())
        {
            if (s.Txn != null) Rollback(s);
            s.Connected = false;
            s.Killed = "ORA-03113";
            Sessions.Remove(s);
        }
        foreach (var s in Sessions.Where(s => s.Container == c && s.IsSysdba && s != by)) { if (s.Txn != null) Rollback(s); }
        c.OpenMode = "MOUNTED";
        Alert($"ALTER PLUGGABLE DATABASE {c.Name} CLOSE{(immediate ? " IMMEDIATE" : "")}\n{c.Name}({c.ConId}):Pluggable database {c.Name} closing\nPluggable database {c.Name} closed\nCompleted: ALTER PLUGGABLE DATABASE {c.Name} CLOSE{(immediate ? " IMMEDIATE" : "")}");
        Emit("PDB", "SERVER", $"PDB {c.Name} をクローズ(MOUNTED)", by);
        NotifyChanged();
    }

    /// <summary>SHUTDOWN NORMAL/TRANSACTIONAL/IMMEDIATE/ABORT。</summary>
    public string Shutdown(string mode, Session by, bool quietOutput = false)
    {
        mode = (mode ?? "NORMAL").ToUpperInvariant();
        if (State == InstanceState.Shutdown)
        {
            var e = Ora.NotAvailable();
            e.Details.Add("ORA-27101: shared memory realm does not exist");
            e.Details.Add("Linux-x86_64 Error: 2: No such file or directory");
            e.Details.Add("Additional information: 4376");
            e.Details.Add("Additional information: -1880318719");
            throw e;
        }
        var others = Sessions.Where(s => s != by && s.Connected).ToList();
        if (mode == "NORMAL" && others.Any(s => !s.IsBackground))
        {
            var names = string.Join(", ", others.Select(s => s.Label ?? s.Sid.ToString()));
            throw new ShutdownWaitException("NORMAL", $"SHUTDOWN NORMAL は新規接続を禁止し、既存セッション({names})の切断を待ち続けます。");
        }
        if (mode == "TRANSACTIONAL" && others.Any(s => s.Txn != null))
        {
            var names = string.Join(", ", others.Where(s => s.Txn != null).Select(s => s.Label ?? s.Sid.ToString()));
            throw new ShutdownWaitException("TRANSACTIONAL", $"SHUTDOWN TRANSACTIONAL はアクティブなトランザクション(セッション {names})の終了を待ちます。");
        }
        var sb = new StringBuilder();
        Alert($"Shutting down ORACLE instance (" + mode.ToLowerInvariant() + ") (OS id: 4321)\nShutdown is initiated by sqlplus@" + HostName + " (TNS V1-V3).");
        if (mode == "ABORT")
        {
            // チェックポイントを取らずに即停止 → 次回起動時にインスタンス・リカバリ
            foreach (var s in others) { s.Connected = false; s.Killed = "ORA-03113"; s.Wait = null; Sessions.Remove(s); }
            NeedsCrashRecovery = RedoSinceCheckpoint > 0 || DirtyBlocks.Count > 0 || AnyPending();
            if (by?.Txn != null) by.Txn = null; // 自分の未コミット分も死んだトランザクションとして残る
            Alert("Shutting down instance (abort) (OS id: 4321)\nLicense high water mark = 3\nUSER (ospid: 4321): terminating the instance\nInstance terminated by USER, pid = 4321\nInstance shutdown complete (OS id: 4321)");
            Emit("SHUTDOWN", "PMON", $"SHUTDOWN ABORT: チェックポイントもロールバックもせず即座に停止。ダーティ・バッファ {DirtyBlocks.Count} ブロックはデータファイルに書かれていない → 次回 STARTUP で SMON がインスタンス・リカバリ", by);
            DirtyBlocks.Clear();
            RedoBufferBytes = 0;
            State = InstanceState.Shutdown;
            foreach (var c in Containers) c.OpenMode = "MOUNTED";
            if (!quietOutput) sb.Append("ORACLE instance shut down.");
            NotifyChanged();
            return sb.ToString();
        }
        // IMMEDIATE / TRANSACTIONAL / NORMAL: 他セッションの未コミットをロールバックして切断
        foreach (var s in others)
        {
            if (s.Txn != null) Rollback(s);
            s.Connected = false; s.Killed = "ORA-03113"; s.Wait = null;
            Sessions.Remove(s);
        }
        if (by?.Txn != null) Rollback(by);
        if (State == InstanceState.Open)
        {
            Checkpoint(by, "SHUTDOWN によるチェックポイント");
            foreach (var c in Containers.Where(c => !c.IsRoot && c.IsOpen)) c.OpenMode = "MOUNTED";
            Root.OpenMode = "MOUNTED";
            State = InstanceState.Mount;
            Alert("Stopping background process SMCO\nShutting down archive processes\nArchiving is disabled\nALTER DATABASE CLOSE NORMAL\nCompleted: ALTER DATABASE CLOSE NORMAL");
            sb.Append("Database closed.\n");
            Emit("SHUTDOWN", "CKPT", "データベースをクローズ: チェックポイントでダーティ・バッファを書き出し、データファイルを整合性のある状態で閉じた", by);
        }
        if (State == InstanceState.Mount)
        {
            State = InstanceState.NoMount;
            Alert("ALTER DATABASE DISMOUNT\nCompleted: ALTER DATABASE DISMOUNT");
            sb.Append("Database dismounted.\n");
            Emit("SHUTDOWN", "SERVER", "ディスマウント: 制御ファイルを閉じた", by);
        }
        else if (State == InstanceState.NoMount)
        {
            sb.Append("ORA-01507: database not mounted\n\n\n");
        }
        State = InstanceState.Shutdown;
        NeedsCrashRecovery = false;
        RedoSinceCheckpoint = 0;
        Alert("Instance shutdown complete (OS id: 4321)");
        Emit("SHUTDOWN", "PMON", "インスタンス停止: バックグラウンド・プロセスを終了し SGA を解放", by);
        sb.Append("ORACLE instance shut down.");
        NotifyChanged();
        return quietOutput ? "" : sb.ToString();
    }

    bool AnyPending() =>
        Containers.SelectMany(c => c.Users.Values).SelectMany(u => u.Objects.Values.OfType<Table>()).Any(t => t.Rows.Any(r => r.PendingTxn != null));
}

/// <summary>SHUTDOWN NORMAL/TRANSACTIONAL が他セッション待ちになる状況。</summary>
public sealed class ShutdownWaitException : Exception
{
    public string Mode { get; }
    public ShutdownWaitException(string mode, string msg) : base(msg) { Mode = mode; }
}
