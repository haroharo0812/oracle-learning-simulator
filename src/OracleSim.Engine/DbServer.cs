using System.Globalization;

namespace OracleSim.Engine;

public enum InstanceState { Shutdown, NoMount, Mount, Open }

/// <summary>
/// シミュレーション上の Oracle インスタンス＋データベース。
/// インスタンスの状態遷移、SCN、トランザクション、REDO/UNDO、ロック待ち、アラートログを管理する。
/// </summary>
public sealed partial class DbServer
{
    public const string Version = "23.26.3.0.0";
    public const string Banner = "Oracle AI Database 26ai Free Release 23.26.3.0.0 - Develop, Learn, and Run for Free";
    public const string OraHome = "/opt/oracle/product/26ai/dbhomeFree";
    public const string OraData = "/opt/oracle/oradata/FREE";
    public const string HostName = "oracle-sim";

    public string DbName = "FREE";
    public long Dbid = 1514744670;
    public InstanceState State { get; private set; } = InstanceState.Shutdown;
    public bool RestrictedSession;
    public long Scn = 2294292;
    public long ResetlogsId = 1208532245;
    public DateTime? StartupTime;
    public bool ArchiveLogMode;
    public bool FlashbackOn;
    public bool ForceLogging;
    public bool ReadOnlyOpen;
    public bool NeedsCrashRecovery;   // SHUTDOWN ABORT などで異常終了した
    public bool NeedsResetlogs;
    public long CheckpointScn;
    public DateTime CheckpointTime;
    public long RedoBufferBytes;      // ログバッファ内の未書き出し REDO
    public long RedoSinceCheckpoint;

    public List<Container> Containers = new();
    public List<Datafile> Datafiles = new();
    public List<ControlFile> ControlFiles = new();
    public List<RedoGroup> RedoGroups = new();
    public List<ArchivedLog> ArchivedLogs = new();
    public Dictionary<string, Parameter> Parameters = new();
    public List<AlertEntry> AlertLog = new();
    public List<Session> Sessions = new();
    public List<(long Scn, DateTime Time)> ScnTimes = new();
    public Dictionary<string, long> SysStats = new();
    public List<(string Name, long Scn, DateTime Time, bool Guarantee)> RestorePoints = new();
    public RmanCatalog Rman;

    // バッファキャッシュ(学習用の簡易モデル): キー = "オブジェクトID/ブロック"
    public HashSet<string> CachedBlocks = new();
    public HashSet<string> DirtyBlocks = new();
    public int UndoDirtyBlocks;

    public Func<DateTime> Clock = () => DateTime.Now;
    public DateTime Now() => Clock();

    /// <summary>アーキテクチャ図に流すイベント。</summary>
    public event Action<ArchEvent> Activity;
    /// <summary>ロック待ちから再開したセッションの出力。</summary>
    public event Action<Session, string> SessionResumed;
    /// <summary>状態(インスタンス状態・辞書)が変わったことの通知。</summary>
    public event Action Changed;

    long _nextTxnId = 1;
    int _nextSid = 20;
    int _undoSlot = 3;
    readonly Random _rng = new(26);

    public DbServer(bool startOpen = true)
    {
        InitParameters();
        InitPhysical();
        InitContainers();
        Rman = new RmanCatalog(this);
        if (startOpen)
        {
            // 起動済みの状態から始める(ログは起動処理と同じものを残す)
            Startup("OPEN", quiet: true);
        }
    }

    public Container Root => Containers[0];
    public Container FindContainer(string name) => Containers.FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
    public Container FindContainer(int id) => Containers.FirstOrDefault(c => c.ConId == id);

    public void NotifyChanged() => Changed?.Invoke();

    (string Kind, string Message, DateTime Time) _lastEmit;

    public void Emit(string kind, string process, string message, Session s = null, long amount = 0)
    {
        var now = Now();
        // 1 つの文の中で同じ説明が何度も出ないようにする
        if (_lastEmit.Kind == kind && _lastEmit.Message == message && (now - _lastEmit.Time).TotalMilliseconds < 800) return;
        _lastEmit = (kind, message, now);
        Activity?.Invoke(new ArchEvent { Time = now, Kind = kind, Process = process, Message = message, SessionSid = s?.Sid ?? 0, Amount = amount });
    }

    public void Alert(string text, string source = null)
    {
        AlertLog.Add(new AlertEntry { Time = Now(), Text = text, Source = source });
        if (AlertLog.Count > 3000) AlertLog.RemoveRange(0, 500);
    }

    public void SysStat(string name, long delta)
    {
        SysStats.TryGetValue(name, out var v);
        SysStats[name] = v + delta;
    }

    public long NextScn()
    {
        Scn += 1 + _rng.Next(0, 3);
        var t = Now();
        if (ScnTimes.Count == 0 || ScnTimes[^1].Time < t.AddMilliseconds(-1)) ScnTimes.Add((Scn, t));
        else ScnTimes[^1] = (Scn, ScnTimes[^1].Time);
        return Scn;
    }

    public long ScnAtTime(DateTime t)
    {
        long best = -1;
        foreach (var (scn, time) in ScnTimes)
        {
            if (time <= t) best = scn; else break;
        }
        if (best < 0) throw Ora.E(8180, "no snapshot found based on specified time");
        return best;
    }

    public DateTime TimeAtScn(long scn)
    {
        DateTime best = ScnTimes.Count > 0 ? ScnTimes[0].Time : Now();
        foreach (var (s, time) in ScnTimes) { if (s <= scn) best = time; else break; }
        return best;
    }

    // ===================== セッション =====================
    public Session NewSession(string label = null)
    {
        var s = new Session(this) { Sid = _nextSid, Serial = 1000 + _rng.Next(1, 60000), Label = label };
        _nextSid += 1 + _rng.Next(0, 17);
        return s;
    }

    /// <summary>接続する。sysdba=true なら OS 認証(/ as sysdba)を想定。</summary>
    public void Connect(Session s, string user, string password, bool sysdba, string service)
    {
        if (s.Connected) Disconnect(s);
        user = user?.Trim().Trim('"');
        if (sysdba)
        {
            if (!string.IsNullOrEmpty(user) && user.ToUpperInvariant() != "SYS" && user != "/")
            {
                // SYSDBA は SYS として接続
                var u0 = Root.FindUser(user.ToUpperInvariant());
                if (u0 == null || u0.Password != password) throw Ora.InvalidLogon();
            }
            s.UserName = "SYS";
            s.CurrentSchema = "SYS";
            s.IsSysdba = true;
            s.Container = Root;
            if (!string.IsNullOrEmpty(service))
            {
                var pdb = FindContainer(ServiceToContainer(service));
                if (pdb == null) throw Ora.E(12514, "Cannot connect to database. Service " + service + " is not registered with the listener at host " + HostName + " port 1521.");
                if (State != InstanceState.Open) throw Ora.E(12514, "Cannot connect to database. Service " + service + " is not registered with the listener at host " + HostName + " port 1521.");
                s.Container = pdb;
            }
            s.Connected = true;
            s.LogonTime = Now();
            if (!Sessions.Contains(s)) Sessions.Add(s);
            s.Sid = s.Sid == 0 ? _nextSid++ : s.Sid;
            return;
        }
        if (State == InstanceState.Shutdown) throw Ora.NotAvailable();
        if (State != InstanceState.Open)
            throw Ora.E(1033, "ORACLE initialization or shutdown in progress");
        var con = string.IsNullOrEmpty(service) ? Root : FindContainer(ServiceToContainer(service));
        if (con == null)
            throw Ora.E(12514, "Cannot connect to database. Service " + service + " is not registered with the listener at host " + HostName + " port 1521.");
        if (!con.IsOpen)
            throw Ora.E(1109, "database not open");
        var u = con.FindUser(user?.ToUpperInvariant() ?? "");
        if (u == null || u.NoAuthentication || u.Password != password)
            throw Ora.InvalidLogon();
        if (u.AccountStatus.Contains("LOCKED")) throw Ora.E(28000, "The account is locked; login denied.");
        if (!HasSysPriv(con, u.Name, "CREATE SESSION"))
            throw Ora.E(1045, $"Login denied. User {u.Name} does not have CREATE SESSION privilege.");
        if (RestrictedSession && !HasSysPriv(con, u.Name, "RESTRICTED SESSION"))
            throw Ora.E(1035, "Oracle only available to users with RESTRICTED SESSION privilege");
        s.UserName = u.Name;
        s.CurrentSchema = u.Name;
        s.IsSysdba = false;
        s.Container = con;
        s.Connected = true;
        s.LogonTime = Now();
        u.LastLogin = Now();
        if (!Sessions.Contains(s)) Sessions.Add(s);
    }

    public static string ServiceToContainer(string service)
    {
        var sv = service.Trim().ToUpperInvariant();
        int at = sv.LastIndexOf('/');
        if (at >= 0) sv = sv.Substring(at + 1);
        int dot = sv.IndexOf('.');
        if (dot >= 0) sv = sv.Substring(0, dot);
        return sv == "FREE" ? "CDB$ROOT" : sv;
    }

    public void Disconnect(Session s)
    {
        if (!s.Connected) return;
        if (s.Txn != null)
        {
            // SQL*Plus は EXIT/DISCONNECT 時に既定でコミットする(EXITCOMMIT ON)
            Commit(s);
        }
        s.Wait = null;
        s.Connected = false;
        Sessions.Remove(s);
    }

    // ===================== トランザクション =====================
    public Transaction NewTransaction(Session s)
    {
        _undoSlot = (_undoSlot % 10) + 1;
        var t = new Transaction
        {
            Id = _nextTxnId++,
            Usn = _undoSlot,
            Slot = _rng.Next(0, 33),
            Sqn = 1500 + _rng.Next(0, 9000),
            Session = s,
            StartScn = Scn,
            StartTime = Now(),
            Serializable = s.IsolationSerializable
        };
        Emit("TXN_BEGIN", "SERVER", $"トランザクション開始 XID={t.Xid}(UNDO セグメント _SYSSMU{t.Usn}$ にスロットを確保)", s);
        return t;
    }

    public void Commit(Session s)
    {
        var t = s.Txn;
        if (t == null) { s.Stat("user commits"); return; }
        long commitScn = NextScn();
        foreach (var rec in t.Undo)
        {
            var r = rec.Row;
            if (r.PendingTxn != t) continue;
            if (!r.LockedOnly)
            {
                r.Versions.Add(new RowVersion { Scn = commitScn, Values = r.PendingDeleted ? null : r.PendingValues, TxnId = t.Id });
            }
            r.PendingTxn = null;
            r.PendingValues = null;
            r.PendingDeleted = false;
            r.LockedOnly = false;
        }
        // 削除済みで誰も参照しない行は物理的に片付ける(フラッシュバック用に版は残す)
        long redo = 100 + t.RedoBytes / 20;
        GenerateRedo(s, redo, "COMMIT レコード");
        // LGWR: コミット時にログバッファを REDO ログファイルへ書き出す
        FlushRedo(s, $"COMMIT(SCN={commitScn})によりログバッファの REDO をオンライン REDO ログへ書き出し");
        s.Txn = null;
        s.Stat("user commits");
        Emit("COMMIT", "SERVER", $"コミット完了 SCN={commitScn}。UNDO は保持期間(undo_retention)の間、読み取り一貫性とフラッシュバックに使われる", s);
        ReleaseWaiters(t);
        NotifyChanged();
    }

    public void Rollback(Session s, string savepoint = null)
    {
        var t = s.Txn;
        if (t == null)
        {
            if (savepoint != null) throw Ora.E(1086, $"savepoint '{savepoint}' never established in this session or is invalid");
            s.Stat("user rollbacks");
            return;
        }
        int target = 0;
        if (savepoint != null)
        {
            if (!t.Savepoints.TryGetValue(savepoint, out target))
                throw Ora.E(1086, $"savepoint '{savepoint}' never established in this session or is invalid");
        }
        UndoTo(t, target);
        if (savepoint == null)
        {
            s.Txn = null;
            s.Stat("user rollbacks");
            Emit("ROLLBACK", "SERVER", $"ロールバック完了: UNDO の前イメージで {t.Undo.Count} 件の変更を元に戻した", s);
            ReleaseWaiters(t);
        }
        else
        {
            foreach (var k in t.Savepoints.Where(kv => kv.Value > target).Select(kv => kv.Key).ToList()) t.Savepoints.Remove(k);
            Emit("ROLLBACK", "SERVER", $"セーブポイント {savepoint} までロールバック", s);
        }
        NotifyChanged();
    }

    /// <summary>UNDO レコードを逆順に適用して count 件目まで戻す(文レベルロールバックにも使用)。</summary>
    public void UndoTo(Transaction t, int count)
    {
        for (int i = t.Undo.Count - 1; i >= count; i--)
        {
            var u = t.Undo[i];
            var r = u.Row;
            if (u.RowWasInserted)
            {
                u.Table.Rows.Remove(r);
            }
            else
            {
                r.PendingTxn = u.PrevTxn;
                r.PendingValues = u.PrevValues;
                r.PendingDeleted = u.PrevDeleted;
                r.LockedOnly = u.PrevLockedOnly;
            }
            GenerateRedo(t.Session, 60, null);
            t.Undo.RemoveAt(i);
        }
        if (count == 0) t.TableLocks.Clear();
    }

    // ===================== ロック待ち =====================
    /// <summary>行ロックの競合を検出したときに呼ぶ。デッドロックなら相手側の文を ORA-00060 で失敗させる。</summary>
    public void RegisterWait(Session s, Transaction holder, Func<string> retry, string evt, Table table = null)
    {
        // デッドロック検出: holder の持ち主が(連鎖的に)自分を待っているか
        var cur = holder.Session;
        int guard = 0;
        while (cur?.Wait != null && guard++ < 20)
        {
            if (cur.Wait.Holder == s.Txn)
            {
                // 先に待っていた側(cur)が ORA-00060 を受け取り、その文だけがロールバックされる
                var victim = cur;
                victim.Wait = null;
                var err = Ora.Deadlock();
                Alert($"Errors in file {OraHome.Replace("product/26ai/dbhomeFree", "diag/rdbms/free/FREE/trace")}/FREE_ora_{victim.Sid * 97}.trc:\nORA-00060: Deadlock detected. See Note 60.1 at My Oracle Support for Troubleshooting ORA-60 Errors. More info in file ... .trc.");
                Emit("DEADLOCK", "SERVER", $"デッドロック検出: セッション {victim.Label ?? victim.Sid.ToString()} の文が ORA-00060 で失敗(トランザクションは継続)", victim);
                SessionResumed?.Invoke(victim, SqlPlusFormatter.FormatError(err, victim.LastSql, true));
                break;
            }
            cur = cur.Wait.Holder?.Session;
        }
        s.Wait = new PendingWait { Holder = holder, Event = evt, Since = Now(), Retry = retry, Table = table };
        Emit("LOCK_WAIT", "SERVER", $"セッション {s.Label ?? s.Sid.ToString()} が {evt} で待機中(ブロッカー: セッション {holder.Session?.Label ?? holder.Session?.Sid.ToString()})", s);
        NotifyChanged();
    }

    void ReleaseWaiters(Transaction t)
    {
        foreach (var w in Sessions.Where(x => x.Wait != null && x.Wait.Holder == t).ToList())
        {
            var retry = w.Wait.Retry;
            w.Wait = null;
            Emit("LOCK_RELEASE", "SERVER", $"ロック解放: セッション {w.Label ?? w.Sid.ToString()} の待機中の文を再実行", w);
            string output;
            try { output = retry(); }
            catch (OracleException ex) { output = SqlPlusFormatter.FormatError(ex, w.LastSql, true); }
            if (w.Wait == null) SessionResumed?.Invoke(w, output);
        }
    }

    /// <summary>セッションの待機を取り消す(Ctrl+C 相当)。</summary>
    public void CancelWait(Session s)
    {
        if (s.Wait == null) return;
        s.Wait = null;
        SessionResumed?.Invoke(s, SqlPlusFormatter.FormatError(Ora.E(1013, "User requested cancel of current operation."), null, false));
        NotifyChanged();
    }

    // ===================== REDO・バッファ =====================
    public void GenerateRedo(Session s, long bytes, string what)
    {
        if (bytes <= 0) return;
        RedoBufferBytes += bytes;
        RedoSinceCheckpoint += bytes;
        s?.Stat("redo size", bytes);
        s?.Stat("redo entries");
        if (s?.Txn != null) s.Txn.RedoBytes += bytes;
        if (what != null) Emit("REDO_GEN", "SERVER", $"REDO エントリ生成({what}): {bytes} バイトをログバッファへ", s, bytes);
        // ログバッファの 1/3 が埋まったら LGWR が書き出す(簡易化)
        if (RedoBufferBytes > 4530176 / 3) FlushRedo(s, "ログバッファが 1/3 に達したため LGWR が書き出し");
    }

    public void FlushRedo(Session s, string reason)
    {
        if (RedoBufferBytes == 0) return;
        var cur = RedoGroups.FirstOrDefault(g => g.Status == "CURRENT");
        long bytes = RedoBufferBytes;
        RedoBufferBytes = 0;
        if (cur != null)
        {
            cur.Used += bytes;
            Emit("LGWR", "LGWR", $"{reason}: {bytes} バイト → {cur.Member}(グループ {cur.Group}・順序番号 {cur.Sequence})", s, bytes);
            SysStat("redo writes", 1);
            if (cur.Used >= cur.Bytes) SwitchLogfile(s, auto: true);
        }
    }

    public void TouchBlock(Session s, Table t, Row r, bool modify)
    {
        var key = $"{t.ObjectId}/{r.Block}";
        if (!CachedBlocks.Contains(key))
        {
            CachedBlocks.Add(key);
            s?.Stat("physical reads");
            Emit("SERVER_READ", "SERVER", $"{t.Owner}.{t.Name} のブロック {r.Block} をデータファイルからバッファキャッシュへ読み込み(物理読込み)", s);
        }
        if (modify)
        {
            s?.Stat("db block gets");
            s?.Stat("db block changes");
            if (DirtyBlocks.Add(key))
                Emit("BUFFER_DIRTY", "SERVER", $"バッファキャッシュ上の {t.Owner}.{t.Name} ブロック {r.Block} を変更(ダーティ・バッファ)", s);
            UndoDirtyBlocks++;
        }
        else s?.Stat("consistent gets");
    }

    public void Checkpoint(Session s, string reason)
    {
        FlushRedo(s, "チェックポイント前の REDO 書き出し");
        int dirty = DirtyBlocks.Count + Math.Min(UndoDirtyBlocks, 50);
        DirtyBlocks.Clear();
        UndoDirtyBlocks = 0;
        CheckpointScn = NextScn();
        CheckpointTime = Now();
        RedoSinceCheckpoint = 0;
        foreach (var df in Datafiles.Where(d => d.Exists && d.Status != "OFFLINE" && !d.NeedsRecovery)) df.CheckpointScn = CheckpointScn;
        foreach (var g in RedoGroups.Where(g => g.Status == "ACTIVE")) g.Status = "INACTIVE";
        Emit("DBWR", "DBW0", $"DBWn がダーティ・バッファ {dirty} ブロックをデータファイルへ書き出し({reason})", s, dirty);
        Emit("CKPT", "CKPT", $"CKPT が制御ファイルと全データファイルのヘッダーにチェックポイント SCN={CheckpointScn} を記録", s);
        SysStat("DBWR checkpoints", 1);
    }

    public void SwitchLogfile(Session s, bool auto = false)
    {
        FlushRedo(s, "ログ・スイッチ前の書き出し");
        var cur = RedoGroups.First(g => g.Status == "CURRENT");
        int idx = RedoGroups.IndexOf(cur);
        var next = RedoGroups[(idx + 1) % RedoGroups.Count];
        if (next.Status == "ACTIVE")
        {
            Alert($"Thread 1 cannot allocate new log, sequence {cur.Sequence + 1}\nCheckpoint not complete\n  Current log# {cur.Group} seq# {cur.Sequence} mem# 0: {cur.Member}");
            Checkpoint(s, "Checkpoint not complete のため強制チェックポイント");
        }
        if (ArchiveLogMode && !next.Archived && next.Status != "UNUSED")
        {
            // 通常は ARCn が先に済ませている
            ArchiveGroup(next, s);
        }
        long scn = NextScn();
        cur.Status = "ACTIVE";
        cur.NextChange = scn;
        next.Status = "CURRENT";
        next.Sequence = cur.Sequence + 1;
        next.Used = 0;
        next.FirstChange = scn;
        next.FirstTime = Now();
        next.NextChange = long.MaxValue;
        next.Archived = false;
        Alert($"Thread 1 advanced to log sequence {next.Sequence} (LGWR switch){(auto ? "" : ",  current SCN: " + scn)}\n  Current log# {next.Group} seq# {next.Sequence} mem# 0: {next.Member}");
        Emit("LOG_SWITCH", "LGWR", $"ログ・スイッチ: グループ {cur.Group}(順序 {cur.Sequence}) → グループ {next.Group}(順序 {next.Sequence})。旧グループは ACTIVE(チェックポイント完了まで)", s);
        SysStat("redo log switches", 1);
        if (ArchiveLogMode) ArchiveGroup(cur, s);
        // ログ・スイッチはチェックポイントを誘発する(完了すると ACTIVE→INACTIVE)
        Checkpoint(s, "ログ・スイッチによるチェックポイント");
        NotifyChanged();
    }

    public string ArchiveDest()
    {
        var fra = Param("db_recovery_file_dest");
        return string.IsNullOrEmpty(fra) ? OraHome + "/dbs/arch" : fra;
    }

    void ArchiveGroup(RedoGroup g, Session s)
    {
        if (g.Archived) return;
        var dest = ArchiveDest();
        var name = string.IsNullOrEmpty(Param("db_recovery_file_dest"))
            ? $"{dest}1_{g.Sequence}_{ResetlogsId}.dbf"
            : $"{dest}/FREE/archivelog/{Now():yyyy_MM_dd}/o1_mf_1_{g.Sequence}_{RandomTag()}_.arc";
        ArchivedLogs.Add(new ArchivedLog
        {
            Recid = ArchivedLogs.Count + 1,
            Name = name,
            Sequence = g.Sequence,
            FirstChange = g.FirstChange,
            NextChange = g.NextChange == long.MaxValue ? Scn : g.NextChange,
            FirstTime = g.FirstTime,
            CompletionTime = Now(),
            Blocks = Math.Max(1, g.Used / 512),
            ResetlogsId = ResetlogsId
        });
        g.Archived = true;
        Emit("ARCH", "ARC0", $"ARCn がオンライン REDO ログ グループ {g.Group}(順序 {g.Sequence})をアーカイブ: {name}", s);
    }

    public string RandomTag()
    {
        const string cs = "abcdefghijklmnopqrstuvwxyz0123456789";
        var a = new char[8];
        for (int i = 0; i < 8; i++) a[i] = cs[_rng.Next(cs.Length)];
        return new string(a);
    }

    // ===================== パラメータ =====================
    public string Param(string name) => Parameters.TryGetValue(name.ToLowerInvariant(), out var p) ? p.Value : null;

    public long ParamBytes(string name)
    {
        var v = Param(name);
        return ParseBytes(v);
    }

    public static long ParseBytes(string v)
    {
        if (string.IsNullOrWhiteSpace(v)) return 0;
        v = v.Trim().ToUpperInvariant();
        long mult = 1;
        if (v.EndsWith("K")) { mult = 1024; v = v[..^1]; }
        else if (v.EndsWith("M")) { mult = 1024 * 1024; v = v[..^1]; }
        else if (v.EndsWith("G")) { mult = 1024L * 1024 * 1024; v = v[..^1]; }
        else if (v.EndsWith("T")) { mult = 1024L * 1024 * 1024 * 1024; v = v[..^1]; }
        return decimal.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? (long)(d * mult) : 0;
    }

    // ===================== 権限 =====================
    public bool HasSysPriv(Container con, string user, string priv)
    {
        if (user == "SYS") return true;
        // DBA ロールはほぼすべてのシステム権限を含む(SYSDBA 相当の操作を除く)
        if (priv is not ("SYSDBA" or "SYSOPER") && HasRole(con, user, "DBA")) return true;
        return HasPrivRecursive(con, user, priv, new HashSet<string>());
    }

    bool HasPrivRecursive(Container con, string grantee, string priv, HashSet<string> seen)
    {
        if (!seen.Add(grantee)) return false;
        foreach (var g in con.Grants.Where(g => g.Grantee == grantee && g.ObjectName == null && g.Schema == null))
        {
            if (!g.IsRole && g.Privilege == priv) return true;
            if (g.IsRole && HasPrivRecursive(con, g.Privilege, priv, seen)) return true;
        }
        // PUBLIC
        if (grantee != "PUBLIC" && seen.Count == 1) return HasPrivRecursive(con, "PUBLIC", priv, seen);
        return false;
    }

    public bool HasRole(Container con, string user, string role)
    {
        var seen = new HashSet<string>();
        var stack = new Stack<string>();
        stack.Push(user);
        while (stack.Count > 0)
        {
            var g = stack.Pop();
            if (!seen.Add(g)) continue;
            foreach (var gr in con.Grants.Where(x => x.Grantee == g && x.IsRole))
            {
                if (gr.Privilege == role) return true;
                stack.Push(gr.Privilege);
            }
        }
        return false;
    }

    /// <summary>オブジェクト権限(SELECT/INSERT/UPDATE/DELETE/EXECUTE)の判定。所有者・ANY 権限・23ai スキーマ権限も考慮。</summary>
    public bool HasObjectPriv(Container con, string user, DbObject obj, string priv)
    {
        if (user == "SYS" || obj.Owner == user) return true;
        var anyPriv = priv switch
        {
            "SELECT" => obj is Sequence ? "SELECT ANY SEQUENCE" : "SELECT ANY TABLE",
            "READ" => "READ ANY TABLE",
            "INSERT" => "INSERT ANY TABLE",
            "UPDATE" => "UPDATE ANY TABLE",
            "DELETE" => "DELETE ANY TABLE",
            "EXECUTE" => "EXECUTE ANY PROCEDURE",
            _ => null
        };
        if (anyPriv != null && HasSysPriv(con, user, anyPriv)) return true;
        if (priv == "SELECT" && HasSysPriv(con, user, "READ ANY TABLE") && obj is not Sequence) return true;
        var principals = PrincipalsOf(con, user);
        foreach (var g in con.Grants)
        {
            if (!principals.Contains(g.Grantee)) continue;
            if (g.ObjectName != null && g.Owner == obj.Owner && g.ObjectName == obj.Name &&
                (g.Privilege == priv || g.Privilege == "ALL" || (priv == "SELECT" && g.Privilege == "READ")))
                return true;
            if (g.Schema != null && g.Schema == obj.Owner && anyPriv != null && (g.Privilege == anyPriv || (priv == "SELECT" && g.Privilege == "READ ANY TABLE")))
                return true;
        }
        return false;
    }

    public HashSet<string> PrincipalsOf(Container con, string user)
    {
        var set = new HashSet<string> { user, "PUBLIC" };
        var stack = new Stack<string>(set);
        while (stack.Count > 0)
        {
            var g = stack.Pop();
            foreach (var gr in con.Grants.Where(x => x.Grantee == g && x.IsRole))
                if (set.Add(gr.Privilege)) stack.Push(gr.Privilege);
        }
        return set;
    }
}
