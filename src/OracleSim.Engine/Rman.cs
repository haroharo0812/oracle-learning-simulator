using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace OracleSim.Engine;

/// <summary>RMAN のバックアップ・ピース。</summary>
public sealed class BackupPiece
{
    public int Key;
    public int Job;
    public string Kind;        // DATAFILE / ARCHIVELOG / CONTROLFILE
    public int? Level;         // null = FULL
    public DateTime Time;
    public long Scn;
    public long LogSeq;        // バックアップ時点の現行ログ順序番号
    public long Bytes;
    public string Handle;
    public string Tag;
    public bool Compressed;
    public bool Available = true;
    public List<int> FileNos = new();
    public List<long> ArchSeqs = new();
    /// <summary>(CON_ID, 表領域) ごとの表データの複製(バックアップ時点の確定済み行)。</summary>
    public Dictionary<(int, string), Dictionary<Table, List<Row>>> Data = new();
    public bool Consistent;    // MOUNT 状態で取った整合バックアップ
}

/// <summary>制御ファイルに記録される RMAN のメタデータ(バックアップ一覧・構成)。</summary>
public sealed class RmanCatalog
{
    readonly DbServer _srv;
    public List<BackupPiece> Backups = new();
    public int NextKey = 1;
    public int NextJob = 1;
    public string RetentionPolicy = "TO REDUNDANCY 1";
    public bool ControlfileAutobackup = true;
    public bool Compression;
    /// <summary>RESTORE で差し替えた「障害直前の最新データ」(RECOVER で戻す)。</summary>
    public Dictionary<(int, string), Dictionary<Table, List<Row>>> Stash = new();
    public Dictionary<(int, string), long> RestoredFromSeq = new();

    public RmanCatalog(DbServer srv) { _srv = srv; }
}

/// <summary>RMAN コマンドの解釈と実行。</summary>
public sealed class RmanSession
{
    readonly DbServer _srv;
    readonly Session _s;
    RmanCatalog Cat => _srv.Rman;
    readonly StringBuilder _out = new();
    bool _channelAllocated;
    long? _untilScn;

    public RmanSession(DbServer srv, Session s = null)
    {
        _srv = srv;
        _s = s ?? srv.NewSession("RMAN");
        if (s == null)
        {
            _s.UserName = "SYS"; _s.CurrentSchema = "SYS"; _s.IsSysdba = true; _s.Container = srv.Root; _s.Connected = true;
            _s.Program = "rman@oracle-sim (TNS V1-V3)";
        }
    }

    public string Banner()
    {
        var now = _srv.Now();
        var head = $"\nRecovery Manager: Release {DbServer.Version} - Production on {now.ToString("ddd MMM d HH:mm:ss yyyy", CultureInfo.InvariantCulture)}\nVersion {DbServer.Version}\n\nCopyright (c) 1982, 2026, Oracle and/or its affiliates.  All rights reserved.\n\n";
        return head + ConnectedLine() + "\n";
    }

    string ConnectedLine() => _srv.State switch
    {
        InstanceState.Shutdown => "connected to target database (not started)",
        InstanceState.NoMount => "connected to target database: FREE (not mounted)",
        InstanceState.Mount => $"connected to target database: FREE (DBID={_srv.Dbid}, not open)",
        _ => $"connected to target database: FREE (DBID={_srv.Dbid})"
    };

    static string D(DateTime d) => d.ToString("dd-MMM-yy", CultureInfo.InvariantCulture).ToUpperInvariant();

    void Line(string s) => _out.Append(s).Append('\n');

    bool _catalogNoted;
    /// <summary>最初に制御ファイルを使うコマンドで 1 度だけ出るメッセージ。</summary>
    void CatalogNote()
    {
        if (_catalogNoted) return;
        _catalogNoted = true;
        Line("using target database control file instead of recovery catalog");
    }

    void Channel()
    {
        if (_channelAllocated) { Line("using channel ORA_DISK_1"); return; }
        CatalogNote();
        Line("allocated channel: ORA_DISK_1");
        Line($"channel ORA_DISK_1: SID={_s.Sid} device type=DISK");
        _channelAllocated = true;
    }

    static RmanError Err(string cmd, params string[] lines) => new(cmd, lines);

    public sealed class RmanError : Exception
    {
        public string Cmd; public string[] Lines;
        public RmanError(string cmd, string[] lines) : base(string.Join("\n", lines)) { Cmd = cmd; Lines = lines; }
    }

    /// <summary>RMAN コマンド(複数可、; 区切り)を実行して出力を返す。</summary>
    public string Execute(string input)
    {
        _out.Clear();
        foreach (var cmd in Split(input))
        {
            _out.Append('\n');
            try { ExecOne(cmd); }
            catch (RmanError e)
            {
                Line("RMAN-00571: ===========================================================");
                Line("RMAN-00569: =============== ERROR MESSAGE STACK FOLLOWS ===============");
                Line("RMAN-00571: ===========================================================");
                if (e.Cmd != null) Line($"RMAN-03002: failure of {e.Cmd} command at {_srv.Now().ToString("MM/dd/yyyy HH:mm:ss", CultureInfo.InvariantCulture)}");
                foreach (var l in e.Lines) Line(l);
                _out.Append('\n');
            }
            catch (OracleException e)
            {
                Line("RMAN-00571: ===========================================================");
                Line("RMAN-00569: =============== ERROR MESSAGE STACK FOLLOWS ===============");
                Line("RMAN-00571: ===========================================================");
                Line($"RMAN-03002: failure of sql statement command at {_srv.Now().ToString("MM/dd/yyyy HH:mm:ss", CultureInfo.InvariantCulture)}");
                foreach (var l in e.Format().Split('\n')) Line(l);
                _out.Append('\n');
            }
        }
        _srv.NotifyChanged();
        return _out.ToString();
    }

    static List<string> Split(string input)
    {
        var list = new List<string>();
        var text = Regex.Replace(input, @"(?m)^\s*#.*$", "");
        // RUN { ... } はまとめて 1 コマンド
        var sb = new StringBuilder();
        int depth = 0;
        foreach (var ch in text)
        {
            if (ch == '{') depth++;
            if (ch == '}') depth--;
            if (ch == ';' && depth == 0)
            {
                if (sb.ToString().Trim().Length > 0) list.Add(sb.ToString().Trim());
                sb.Clear();
                continue;
            }
            sb.Append(ch);
        }
        if (sb.ToString().Trim().Length > 0) list.Add(sb.ToString().Trim());
        return list;
    }

    /// <summary>実行した RMAN コマンドの履歴(成功したか)。</summary>
    public List<(string Command, bool Ok, string Output)> History { get; } = new();

    void ExecOne(string cmd)
    {
        int start = _out.Length;
        bool ok = false;
        try { ExecOneCore(cmd); ok = true; }
        finally { History.Add((cmd, ok, _out.ToString(start, _out.Length - start))); }
    }

    void ExecOneCore(string cmd)
    {
        var c = Regex.Replace(cmd.Trim(), @"\s+", " ");
        var u = c.ToUpperInvariant();
        if (u.StartsWith("RUN"))
        {
            var body = c.Substring(c.IndexOf('{') + 1).TrimEnd('}');
            foreach (var sub in body.Split(';').Select(x => x.Trim()).Where(x => x.Length > 0))
            {
                var su = sub.ToUpperInvariant();
                if (su.StartsWith("ALLOCATE CHANNEL")) { Line($"allocated channel: {Regex.Match(sub, @"CHANNEL\s+(\w+)", RegexOptions.IgnoreCase).Groups[1].Value.ToUpperInvariant()}"); Line($"channel: SID={_s.Sid} device type=DISK"); _channelAllocated = true; continue; }
                if (su.StartsWith("RELEASE CHANNEL")) { continue; }
                if (su.StartsWith("SET UNTIL"))
                {
                    var m = Regex.Match(su, @"UNTIL SCN (\d+)");
                    if (m.Success) _untilScn = long.Parse(m.Groups[1].Value);
                    var t = Regex.Match(sub, @"UNTIL TIME\s+['""](.+?)['""]", RegexOptions.IgnoreCase);
                    if (t.Success) _untilScn = _srv.ScnAtTime(DateTime.Parse(t.Groups[1].Value, CultureInfo.InvariantCulture));
                    Line("\nexecuting command: SET until clause");
                    continue;
                }
                ExecOne(sub);
                _out.Append('\n');
            }
            _untilScn = null;
            return;
        }
        if (u.StartsWith("BACKUP")) { Backup(u); return; }
        if (u.StartsWith("RESTORE")) { Restore(u, c); return; }
        if (u.StartsWith("RECOVER")) { Recover(u); return; }
        if (u.StartsWith("LIST") && !u.StartsWith("LIST FAILURE")) { List(u); return; }
        if (u.StartsWith("REPORT")) { Report(u); return; }
        if (u.StartsWith("SHOW")) { ShowAll(); return; }
        if (u.StartsWith("CONFIGURE")) { Configure(u); return; }
        if (u.StartsWith("DELETE")) { Delete(u); return; }
        if (u.StartsWith("CROSSCHECK")) { Crosscheck(u); return; }
        if (u.StartsWith("VALIDATE")) { Validate(u); return; }
        if (u is "EXIT" or "QUIT") { Line("\nRecovery Manager complete."); return; }
        if (u.StartsWith("ADVISE FAILURE") || u.StartsWith("LIST FAILURE") || u.StartsWith("REPAIR FAILURE") || u.StartsWith("CHANGE FAILURE"))
        {
            // 26ai では Data Recovery Advisor が廃止され、構文そのものが無くなった(実機と同じ構文エラー)
            var verb = u.Split(' ')[0].ToLowerInvariant();
            throw Err(null, "RMAN-00558: error encountered while parsing input commands",
                verb == "list"
                    ? "RMAN-01009: syntax error: found \"failure\": expecting one of: \"all, archivelog, backed, backuppiece, backupset, backup, blocking, completed, connected_users, controlfilecopy, copy, datafilecopy, db_unique_name, device, expired, foreign, global, guid, incarnation, like, proxy, preplugin, recoverable, restore, script, tag, waiting\""
                    : $"RMAN-01009: syntax error: found \"identifier\": expecting one of: \"allocate, alter, analyze, associate statistics, audit, backup, begin, @, call, catalog, change, comment, commit, configure, connect, convert, copy, create, create catalog, create global, create or replace global, create or replace script, create script, crosscheck, declare, delete, delete from, describe, describe catalog, disassociate statistics, drop, drop catalog, drop database, duplicate, exit, explain plan, flashback, flashback table, grant, grant catalog, grant register, host, import catalog, insert, list, lock, merge, mount, open, print, purge, quit, recover, register, release, rename, repair, replace, report, representative, reset, restore, resync, revoke, rollback, run, savepoint, select, set, show, shutdown, spool, sql, startup, switch, transport, truncate, unregister, update, upgrade, upgrade catalog, validate\"",
                "RMAN-01007: at line 1 column 6 file: standard input",
                "(学習用補足) Data Recovery Advisor(LIST FAILURE / ADVISE FAILURE / REPAIR FAILURE)は Oracle AI Database 26ai で廃止されました。V$RECOVER_FILE や REPORT SCHEMA で障害ファイルを特定し、RESTORE と RECOVER を自分で実行します。");
        }
        if (u.StartsWith("STARTUP"))
        {
            var mode = u.Contains("NOMOUNT") ? "NOMOUNT" : u.Contains("MOUNT") ? "MOUNT" : "OPEN";
            try
            {
                var o = _srv.Startup(mode, u.Contains("FORCE"), false, false, _s);
                if (o.Contains("ORA-")) { Line(o.Contains("ORACLE instance started") ? "Oracle instance started" : ""); throw Err("startup", o.Split('\n').Where(l => l.StartsWith("ORA-")).ToArray()); }
                Line(_srv.State == InstanceState.Open ? "Oracle instance started\ndatabase mounted\ndatabase opened" : _srv.State == InstanceState.Mount ? "Oracle instance started\ndatabase mounted" : "Oracle instance started");
                Line(_srv.SgaSummary().Replace("Total System Global Area", "Total System Global Area    "));
            }
            catch (OracleException e) { throw Err("startup", e.Format().Split('\n')); }
            return;
        }
        if (u.StartsWith("SHUTDOWN"))
        {
            var mode = u.Contains("ABORT") ? "ABORT" : "IMMEDIATE";
            _srv.Shutdown(mode, _s, quietOutput: true);
            Line(mode == "ABORT" ? "Oracle instance shut down" : "database closed\ndatabase dismounted\nOracle instance shut down");
            return;
        }
        // SQL 'text' または SQL 文そのもの(23ai の RMAN は SQL を直接書ける)
        var sqlText = u.StartsWith("SQL ") ? Regex.Match(c, @"SQL\s+['""](.*)['""]", RegexOptions.IgnoreCase).Groups[1].Value : c;
        if (u.StartsWith("SQL ") || u.StartsWith("ALTER ") || u.StartsWith("SELECT ") || u.StartsWith("CREATE ") || u.StartsWith("DROP ") || u.StartsWith("GRANT "))
        {
            var st = Parser.ParseOne(sqlText);
            var ex = new Executor(_s);
            if (!_s.Connected) { _s.Connected = true; }
            var r = ex.Execute(st);
            if (r.Rows != null) _out.Append(SqlPlusFormatter.FormatQuery(r.Rows, new SqlPlusSettings { PageSize = 1000, LineSize = 150 }, _s));
            else Line(r.Message == "Database altered." ? "Statement processed" : r.Message == "System altered." ? "Statement processed" : "Statement processed");
            return;
        }
        throw Err(null, "RMAN-00558: error encountered while parsing input commands", $"RMAN-01009: syntax error: found \"{FirstWord(c).ToLowerInvariant()}\": expecting one of: \"backup, catalog, configure, crosscheck, delete, list, recover, report, restore, run, show, shutdown, startup, validate\"");
    }

    static string FirstWord(string s) => s.Split(' ')[0];

    void RequireMounted(string cmd)
    {
        if (_srv.State == InstanceState.Shutdown) throw Err(cmd, "RMAN-06403: could not obtain a fully authorized session", "ORA-01034: The Oracle instance is not available for use. Start the instance.");
        if (_srv.State == InstanceState.NoMount) throw Err(cmd, "RMAN-06171: not connected to target database", "ORA-01507: database not mounted");
    }

    // ===================== BACKUP =====================
    void Backup(string u)
    {
        RequireMounted("backup");
        var now = _srv.Now();
        bool open = _srv.State == InstanceState.Open;
        bool plusArch = u.Contains("PLUS ARCHIVELOG");
        bool archOnly = Regex.IsMatch(u, @"^BACKUP (AS \w+ BACKUPSET )?ARCHIVELOG");
        int? level = null;
        var lm = Regex.Match(u, @"INCREMENTAL LEVEL (\d)");
        if (lm.Success) level = int.Parse(lm.Groups[1].Value);
        bool compressed = u.Contains("COMPRESSED") || Cat.Compression;
        List<Datafile> files;
        if (archOnly) files = new List<Datafile>();
        else if (u.Contains("DATABASE") && !u.Contains("PLUGGABLE")) files = _srv.Datafiles.Where(d => !d.Temp).ToList();
        else if (u.Contains("PLUGGABLE DATABASE"))
        {
            var names = Regex.Match(u, @"PLUGGABLE DATABASE ([\w$,\s]+?)(?: PLUS|$)").Groups[1].Value.Split(',').Select(x => x.Trim()).ToList();
            files = new List<Datafile>();
            foreach (var n in names)
            {
                var con = _srv.FindContainer(n) ?? throw Err("backup", $"RMAN-06813: could not translate pluggable database {n}");
                files.AddRange(_srv.Datafiles.Where(d => !d.Temp && d.ConId == con.ConId));
            }
        }
        else if (u.Contains("TABLESPACE"))
        {
            var name = Regex.Match(u, @"TABLESPACE ([\w:$]+)").Groups[1].Value;
            var parts = name.Split(':');
            var con = parts.Length == 2 ? _srv.FindContainer(parts[0]) : _srv.Root;
            var ts = parts[^1];
            files = _srv.Datafiles.Where(d => !d.Temp && d.ConId == con?.ConId && d.Tablespace == ts).ToList();
            if (files.Count == 0) throw Err("backup", $"RMAN-20202: Tablespace not found in the recovery catalog", $"RMAN-06019: could not translate tablespace name \"{ts}\"");
        }
        else if (u.Contains("DATAFILE"))
        {
            var nums = Regex.Matches(u, @"\d+").Select(m => int.Parse(m.Value)).ToList();
            files = _srv.Datafiles.Where(d => !d.Temp && nums.Contains(d.FileNo)).ToList();
            if (files.Count == 0) throw Err("backup", $"RMAN-20201: datafile not found in the recovery catalog", $"RMAN-06010: error while looking up datafile: {nums.FirstOrDefault()}");
        }
        else throw Err(null, "RMAN-00558: error encountered while parsing input commands", "RMAN-01009: syntax error");

        if (!_srv.ArchiveLogMode && open && files.Count > 0)
        {
            Line($"Starting backup at {D(now)}");
            Channel();
            bool whole = u.Contains("DATABASE") && !u.Contains("PLUGGABLE");
            throw Err("backup", whole ? "RMAN-06149: cannot BACKUP DATABASE in NOARCHIVELOG mode" : "ORA-19602: cannot backup or copy active file in NOARCHIVELOG mode",
                "(学習用補足) NOARCHIVELOG モードでは OPEN 中のバックアップ(オンライン・バックアップ)はできません。SHUTDOWN IMMEDIATE → STARTUP MOUNT してから BACKUP DATABASE するか、ARCHIVELOG モードにします。");
        }
        if ((plusArch || archOnly) && !_srv.ArchiveLogMode)
        {
            Line($"Starting backup at {D(now)}");
            Channel();
            throw Err("backup", "RMAN-06171: not connected to target database", "(学習用補足) NOARCHIVELOG モードにはアーカイブ・ログがありません。ALTER DATABASE ARCHIVELOG で有効にしてください。");
        }
        foreach (var f in files.Where(f => !f.Exists))
            throw Err("backup", $"ORA-01157: cannot identify/lock data file {f.FileNo} - see DBWR trace file", $"ORA-01110: data file {f.FileNo}: '{f.Name}'");

        int job = Cat.NextJob++;
        string Tag() => "TAG" + _srv.Now().ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture);
        var cur = _srv.RedoGroups.First(g => g.Status == "CURRENT");
        if (plusArch || archOnly)
        {
            Line($"Starting backup at {D(now)}");
            if (open) { _srv.SwitchLogfile(_s); Line("current log archived"); }
            Channel();
            BackupArchivelogs(job, Tag());
            Line($"Finished backup at {D(now)}");
            if (archOnly) { Autobackup(job, now); return; }
            _out.Append('\n');
            Line($"Starting backup at {D(now)}");
            Channel();
        }
        else
        {
            Line($"Starting backup at {D(now)}");
            Channel();
        }
        if (open) _srv.Checkpoint(_s, "バックアップ開始時のチェックポイント");
        long scn = _srv.Scn;
        cur = _srv.RedoGroups.First(g => g.Status == "CURRENT");
        var tag = Tag();
        // 実機の順序: CDB$ROOT → 各 PDB → PDB$SEED、セット内はサイズの大きい順
        var groups = files.GroupBy(f => f.ConId).OrderBy(g => g.Key == 2 ? int.MaxValue : g.Key);
        foreach (var grp in groups)
        {
            var con = _srv.FindContainer(grp.Key);
            Line($"channel ORA_DISK_1: starting {(compressed ? "compressed " : "")}{(level != null ? $"incremental level {level} " : "full ")}datafile backup set");
            Line("channel ORA_DISK_1: specifying datafile(s) in backup set");
            foreach (var f in grp.OrderByDescending(f => f.Bytes).ThenBy(f => f.FileNo)) Line($"input datafile file number={f.FileNo:D5} name={f.Name}");
            Line($"channel ORA_DISK_1: starting piece 1 at {D(now)}");
            Line($"channel ORA_DISK_1: finished piece 1 at {D(now)}");
            var handle = PieceName(job);
            Line($"piece handle={handle} tag={tag} comment=NONE");
            Line($"channel ORA_DISK_1: backup set complete, elapsed time: 00:00:{Math.Min(59, (int)(grp.Sum(f => f.Bytes) >> 26) + 3):D2}");
            var bp = new BackupPiece
            {
                Key = Cat.NextKey++, Job = job, Kind = "DATAFILE", Level = level, Time = now, Scn = scn, LogSeq = cur.Sequence, Tag = tag, Handle = handle,
                Compressed = compressed, FileNos = grp.Select(f => f.FileNo).ToList(), Consistent = !open,
                Bytes = grp.Sum(f => f.Bytes) / (compressed ? 5 : 1) * 6 / 10
            };
            foreach (var f in grp) bp.Data[(f.ConId, f.Tablespace)] = SnapshotTables(f.ConId, f.Tablespace, scn);
            Cat.Backups.Add(bp);
            _srv.Emit("RMAN", "SERVER", $"RMAN: {(con?.Name ?? "CDB$ROOT")} のデータファイル {string.Join(",", bp.FileNos)} をバックアップ・ピース {handle} に取得(SCN {scn}){(open ? "。OPEN 中なので不整合(fuzzy)なコピーで、リストア後に REDO の適用が必要" : "。MOUNT 状態の整合バックアップ")}", _s);
        }
        Line($"Finished backup at {D(now)}");
        if (plusArch)
        {
            _out.Append('\n');
            Line($"Starting backup at {D(now)}");
            _srv.SwitchLogfile(_s);
            Line("current log archived");
            Channel();
            BackupArchivelogs(job, Tag(), onlyNew: true);
            Line($"Finished backup at {D(now)}");
        }
        Autobackup(job, now);
    }

    void Autobackup(int job, DateTime now)
    {
        if (!Cat.ControlfileAutobackup) return;
        var cur = _srv.RedoGroups.First(g => g.Status == "CURRENT");
        _out.Append('\n');
        Line($"Starting Control File and SPFILE Autobackup at {D(now)}");
        var h = $"{DbServer.OraHome}/dbs/c-{_srv.Dbid}-{now:yyyyMMdd}-{Cat.Backups.Count(b => b.Kind == "CONTROLFILE"):x2}";
        Line($"piece handle={h} comment=NONE");
        Line($"Finished Control File and SPFILE Autobackup at {D(now)}");
        Cat.Backups.Add(new BackupPiece { Key = Cat.NextKey++, Job = job, Kind = "CONTROLFILE", Time = now, Scn = _srv.Scn, LogSeq = cur.Sequence, Handle = h, Tag = "TAG" + now.ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture), Bytes = 18_874_368 });
    }

    void BackupArchivelogs(int job, string tag, bool onlyNew = false)
    {
        var logs = _srv.ArchivedLogs.Where(a => !a.Deleted && (!onlyNew || !Cat.Backups.Any(b => b.ArchSeqs.Contains(a.Sequence)))).ToList();
        if (logs.Count == 0) { Line("specification does not match any archived log in the repository"); return; }
        Line("channel ORA_DISK_1: starting archived log backup set");
        Line("channel ORA_DISK_1: specifying archived log(s) in backup set");
        foreach (var a in logs) Line($"input archived log thread=1 sequence={a.Sequence} RECID={a.Recid} STAMP={1210000000 + a.Recid}");
        var handle = PieceName(job);
        Line($"channel ORA_DISK_1: starting piece 1 at {D(_srv.Now())}");
        Line($"channel ORA_DISK_1: finished piece 1 at {D(_srv.Now())}");
        Line($"piece handle={handle} tag={tag} comment=NONE");
        Line("channel ORA_DISK_1: backup set complete, elapsed time: 00:00:01");
        Cat.Backups.Add(new BackupPiece { Key = Cat.NextKey++, Job = job, Kind = "ARCHIVELOG", Time = _srv.Now(), Scn = _srv.Scn, Handle = handle, Tag = tag, ArchSeqs = logs.Select(a => a.Sequence).ToList(), Bytes = logs.Sum(a => a.Blocks * 512) });
    }

    string PieceName(int job)
    {
        var fra = _srv.Param("db_recovery_file_dest");
        var id = _srv.RandomTag().Substring(0, 8);
        return string.IsNullOrEmpty(fra)
            ? $"{DbServer.OraHome}/dbs/{id}_{Cat.NextKey}_1_1"
            : $"{fra}/FREE/backupset/{_srv.Now():yyyy_MM_dd}/o1_mf_nnndf_TAG{_srv.Now():yyyyMMdd}_{id}_.bkp";
    }

    Dictionary<Table, List<Row>> SnapshotTables(int conId, string ts, long scn)
    {
        var map = new Dictionary<Table, List<Row>>();
        var con = _srv.FindContainer(conId);
        if (con == null) return map;
        foreach (var t in con.Users.Values.SelectMany(u => u.Objects.Values.OfType<Table>()).Where(t => t.Tablespace == ts))
        {
            var rows = new List<Row>();
            foreach (var r in t.Rows)
            {
                var vs = r.Versions.Where(v => v.Scn <= scn).Select(v => new RowVersion { Scn = v.Scn, Values = v.Values == null ? null : (object[])v.Values.Clone(), TxnId = v.TxnId }).ToList();
                if (vs.Count == 0) continue;
                var nr = new Row { Id = r.Id, Block = r.Block };
                nr.Versions.AddRange(vs);
                rows.Add(nr);
            }
            map[t] = rows;
        }
        return map;
    }

    // ===================== RESTORE =====================
    void Restore(string u, string original)
    {
        if (u.StartsWith("RESTORE CONTROLFILE") || u.StartsWith("RESTORE SPFILE")) { RestoreControlfile(u, original); return; }
        RequireMounted("restore");
        bool validate = u.Contains("VALIDATE"), preview = u.Contains("PREVIEW");
        var files = TargetFiles(u, "restore");
        var now = _srv.Now();
        Line($"Starting restore at {D(now)}");
        Channel();
        _out.Append('\n');
        foreach (var f in files)
        {
            var bp = Cat.Backups.Where(b => b.Kind == "DATAFILE" && b.Available && b.FileNos.Contains(f.FileNo) && (_untilScn == null || b.Scn <= _untilScn)).OrderByDescending(b => b.Scn).FirstOrDefault();
            if (bp == null)
                throw Err("restore", $"RMAN-06026: some targets not found - aborting restore", $"RMAN-06023: no backup or copy of datafile {f.FileNo} found to restore");
        }
        if (preview || validate)
        {
            foreach (var bp in files.Select(f => Cat.Backups.Where(b => b.Kind == "DATAFILE" && b.FileNos.Contains(f.FileNo)).OrderByDescending(b => b.Scn).First()).Distinct())
                Line(validate ? $"channel ORA_DISK_1: reading from backup piece {bp.Handle}\nchannel ORA_DISK_1: piece handle={bp.Handle} tag={bp.Tag}\nchannel ORA_DISK_1: restored backup piece 1\nchannel ORA_DISK_1: validation complete, elapsed time: 00:00:01"
                                   : $"List of Backup Sets\n===================\nBS Key  Type LV Size       Device Type Elapsed Time Completion Time\n------- ---- -- ---------- ----------- ------------ ---------------\n{bp.Key,-7} Full    {bp.Bytes / 1048576.0,7:0.00}M    DISK        00:00:05     {D(bp.Time)}");
            Line($"Finished restore at {D(now)}");
            return;
        }
        foreach (var grp in files.GroupBy(f => Cat.Backups.Where(b => b.Kind == "DATAFILE" && b.Available && b.FileNos.Contains(f.FileNo) && (_untilScn == null || b.Scn <= _untilScn)).OrderByDescending(b => b.Scn).First()))
        {
            var bp = grp.Key;
            Line("channel ORA_DISK_1: starting datafile backup set restore");
            Line("channel ORA_DISK_1: specifying datafile(s) to restore from backup set");
            foreach (var f in grp) Line($"channel ORA_DISK_1: restoring datafile {f.FileNo:D5} to {f.Name}");
            Line($"channel ORA_DISK_1: reading from backup piece {bp.Handle}");
            // OPEN 中でオンライン(使用中)のファイルには書き戻せない(実機と同じエラー)
            foreach (var f in grp)
            {
                var con = _srv.FindContainer(f.ConId);
                bool inUse = _srv.State == InstanceState.Open && f.Status != "OFFLINE" && (con?.IsOpen ?? false);
                if (inUse)
                    throw Err("restore", $"ORA-19870: error while restoring backup piece {bp.Handle}", $"ORA-19573: cannot obtain exclusive enqueue for datafile {f.FileNo}",
                        "ORA-19890: data file already in use", "ORA-45909: Restore, recover or block media recovery may be in progress.",
                        $"(学習用補足) オープン中でオンラインのデータファイルには書き戻せません。{(f.ConId > 2 ? $"ALTER SESSION SET CONTAINER={con.Name} で切り替えてから " : "")}ALTER DATABASE DATAFILE {f.FileNo} OFFLINE を実行するか、{(f.ConId > 2 ? "PDB をクローズ" : "データベースを MOUNT 状態に")}してからリストアします。");
            }
            Line($"channel ORA_DISK_1: piece handle={bp.Handle} tag={bp.Tag}");
            Line("channel ORA_DISK_1: restored backup piece 1");
            Line("channel ORA_DISK_1: restore complete, elapsed time: 00:00:03");
            foreach (var f in grp)
            {
                var key = (f.ConId, f.Tablespace);
                // 現在(障害直前)のデータを退避し、バックアップ時点のデータに差し替える
                var con = _srv.FindContainer(f.ConId);
                if (con != null && bp.Data.TryGetValue(key, out var snap))
                {
                    if (!Cat.Stash.ContainsKey(key))
                    {
                        var cur = new Dictionary<Table, List<Row>>();
                        foreach (var t in con.Users.Values.SelectMany(x => x.Objects.Values.OfType<Table>()).Where(t => t.Tablespace == f.Tablespace)) cur[t] = t.Rows.ToList();
                        Cat.Stash[key] = cur;
                    }
                    foreach (var (t, rows) in snap)
                    {
                        t.Rows.Clear();
                        t.Rows.AddRange(rows.Select(r => { var nr = new Row { Id = r.Id, Block = r.Block }; nr.Versions.AddRange(r.Versions.Select(v => new RowVersion { Scn = v.Scn, Values = v.Values == null ? null : (object[])v.Values.Clone(), TxnId = v.TxnId })); return nr; }));
                    }
                }
                Cat.RestoredFromSeq[key] = bp.LogSeq;
                f.Exists = true;
                f.NeedsRecovery = true;
                f.CheckpointScn = bp.Scn;
                f.Status = f.Status == "OFFLINE" ? "OFFLINE" : (f.IsSystemFile ? "SYSTEM" : "ONLINE");
            }
            _srv.Emit("RMAN", "SERVER", $"RESTORE: バックアップ・ピース {bp.Handle} からデータファイル {string.Join(",", grp.Select(f => f.FileNo))} を書き戻した(中身はバックアップ時点 SCN {bp.Scn})。この後 RECOVER で REDO を適用して最新状態に戻す", _s);
        }
        Line($"Finished restore at {D(now)}");
    }

    void RestoreControlfile(string u, string original)
    {
        if (_srv.State != InstanceState.NoMount) throw Err("restore", "RMAN-06496: must use the TO clause when the database is mounted or open");
        var now = _srv.Now();
        Line($"Starting restore at {D(now)}");
        Channel();
        _out.Append('\n');
        var m = Regex.Match(original, @"FROM\s+'([^']+)'", RegexOptions.IgnoreCase);
        if (m.Success)
        {
            var src = _srv.ControlFiles.FirstOrDefault(c => c.Name == m.Groups[1].Value);
            if (src == null || !src.Exists) throw Err("restore", $"ORA-19505: failed to identify file \"{m.Groups[1].Value}\"", "ORA-27037: unable to obtain file status");
            Line("channel ORA_DISK_1: copied control file copy");
            foreach (var c in _srv.ControlFiles) { Line($"output file name={c.Name}"); c.Exists = true; }
            _srv.Emit("RMAN", "SERVER", "多重化されたもう一方の制御ファイル(現行)をコピーして復旧。現行の制御ファイルなのでリカバリや RESETLOGS は不要", _s);
            Line($"Finished restore at {D(now)}");
            return;
        }
        var bp = Cat.Backups.Where(b => b.Kind == "CONTROLFILE").OrderByDescending(b => b.Time).FirstOrDefault();
        if (bp == null) throw Err("restore", "RMAN-06172: no AUTOBACKUP found or specified handle is not a valid copy or piece");
        Line("recovery area destination: " + (_srv.Param("db_recovery_file_dest") ?? ""));
        Line($"channel ORA_DISK_1: looking for AUTOBACKUP on day: {now:yyyyMMdd}");
        Line($"channel ORA_DISK_1: AUTOBACKUP found: {bp.Handle}");
        Line($"channel ORA_DISK_1: restoring control file from AUTOBACKUP {bp.Handle}");
        Line("channel ORA_DISK_1: control file restore from AUTOBACKUP complete");
        foreach (var c in _srv.ControlFiles) { Line($"output file name={c.Name}"); c.Exists = true; }
        _srv.NeedsResetlogs = true;
        _srv.Emit("RMAN", "SERVER", "制御ファイルを自動バックアップから復元。バックアップ時点の制御ファイルなので、MOUNT → RECOVER DATABASE → ALTER DATABASE OPEN RESETLOGS が必要", _s);
        Line($"Finished restore at {D(now)}");
    }

    List<Datafile> TargetFiles(string u, string cmd)
    {
        if (Regex.IsMatch(u, @"\bDATABASE\b") && !u.Contains("PLUGGABLE"))
        {
            if (u.Contains("ROOT")) return _srv.Datafiles.Where(d => !d.Temp && d.ConId == 1).ToList();
            return _srv.Datafiles.Where(d => !d.Temp && d.ConId != 2).ToList();
        }
        if (u.Contains("PLUGGABLE DATABASE"))
        {
            var n = Regex.Match(u, @"PLUGGABLE DATABASE ([\w$]+)").Groups[1].Value;
            var con = _srv.FindContainer(n) ?? throw Err(cmd, $"RMAN-06813: could not translate pluggable database {n}");
            return _srv.Datafiles.Where(d => !d.Temp && d.ConId == con.ConId).ToList();
        }
        if (u.Contains("TABLESPACE"))
        {
            var name = Regex.Match(u, @"TABLESPACE ([\w:$]+)").Groups[1].Value;
            var parts = name.Split(':');
            var con = parts.Length == 2 ? _srv.FindContainer(parts[0]) : _srv.Root;
            var files = _srv.Datafiles.Where(d => !d.Temp && d.ConId == con?.ConId && d.Tablespace == parts[^1]).ToList();
            if (files.Count == 0) throw Err(cmd, $"RMAN-06019: could not translate tablespace name \"{name}\"");
            return files;
        }
        if (u.Contains("DATAFILE"))
        {
            var nums = Regex.Matches(u.Substring(u.IndexOf("DATAFILE")), @"\b\d+\b").Select(m => int.Parse(m.Value)).ToList();
            var files = _srv.Datafiles.Where(d => !d.Temp && nums.Contains(d.FileNo)).ToList();
            if (files.Count == 0) throw Err(cmd, $"RMAN-06010: error while looking up datafile: {nums.FirstOrDefault()}");
            return files;
        }
        throw Err(null, "RMAN-00558: error encountered while parsing input commands", "RMAN-01009: syntax error");
    }

    // ===================== RECOVER =====================
    void Recover(string u)
    {
        RequireMounted("recover");
        var now = _srv.Now();
        bool noredo = u.Contains("NOREDO");
        var um = Regex.Match(u, @"UNTIL SCN (\d+)");
        long? until = um.Success ? long.Parse(um.Groups[1].Value) : _untilScn;
        var files = u.Contains("RECOVER DATABASE") || u == "RECOVER" ? _srv.Datafiles.Where(d => !d.Temp && d.ConId != 2).ToList() : TargetFiles(u, "recover");
        var need = files.Where(f => f.NeedsRecovery).ToList();
        Line($"Starting recover at {D(now)}");
        Channel();
        _out.Append('\n');
        foreach (var f in files)
        {
            var con = _srv.FindContainer(f.ConId);
            if (_srv.State == InstanceState.Open && f.Status != "OFFLINE" && (con?.IsOpen ?? false) && f.NeedsRecovery)
                throw Err("recover", $"RMAN-06067: RECOVER DATABASE required with a backup or created control file", $"ORA-01124: cannot recover data file {f.FileNo} - file is in use or recovery", $"ORA-01110: data file {f.FileNo}: '{f.Name}'");
            if (!f.Exists)
                throw Err("recover", $"RMAN-06094: datafile {f.FileNo} must be restored");
        }
        if (need.Count == 0 && !_srv.NeedsResetlogs)
        {
            Line("starting media recovery");
            Line("media recovery complete, elapsed time: 00:00:00");
            _out.Append('\n');
            Line($"Finished recover at {D(now)}");
            return;
        }
        if (noredo)
        {
            foreach (var f in need) { f.NeedsRecovery = false; Cat.Stash.Remove((f.ConId, f.Tablespace)); }
            _srv.NeedsResetlogs = true;
            Line($"Finished recover at {D(now)}");
            _srv.Emit("RMAN", "SERVER", "RECOVER ... NOREDO: REDO を適用せずバックアップ時点の内容で確定。バックアップ以降の変更は失われる(OPEN RESETLOGS が必要)", _s);
            return;
        }
        // 必要な REDO(ログ順序番号)の連続性を確認
        var cur = _srv.RedoGroups.First(g => g.Status == "CURRENT");
        long fromSeq = need.Select(f => Cat.RestoredFromSeq.GetValueOrDefault((f.ConId, f.Tablespace), cur.Sequence)).DefaultIfEmpty(cur.Sequence).Min();
        var online = _srv.RedoGroups.Where(g => g.Status != "UNUSED").Select(g => g.Sequence).ToHashSet();
        var archived = _srv.ArchivedLogs.Where(a => !a.Deleted).Select(a => a.Sequence).ToHashSet();
        var archBackups = Cat.Backups.Where(b => b.Kind == "ARCHIVELOG").SelectMany(b => b.ArchSeqs).ToHashSet();
        Line("starting media recovery");
        for (long seq = fromSeq; seq <= cur.Sequence; seq++)
        {
            if (online.Contains(seq)) continue;
            if (archived.Contains(seq))
            {
                var a = _srv.ArchivedLogs.First(x => x.Sequence == seq && !x.Deleted);
                Line($"archived log for thread 1 with sequence {seq} is already on disk as file {a.Name}");
                continue;
            }
            if (archBackups.Contains(seq))
            {
                Line("channel ORA_DISK_1: starting archived log restore to default destination");
                Line($"channel ORA_DISK_1: restoring archived log\narchived log thread=1 sequence={seq}");
                continue;
            }
            Line("");
            throw Err("recover", $"RMAN-06054: media recovery requesting unknown archived log for thread 1 with sequence {seq} and starting SCN of {_srv.Scn - 5000}",
                _srv.ArchiveLogMode ? "(学習用補足) 必要なアーカイブ・ログが削除されています。バックアップから RESTORE ARCHIVELOG するか、そこまでの不完全リカバリになります。"
                                    : "(学習用補足) NOARCHIVELOG モードのため、上書きされた REDO ログは戻りません。RESTORE DATABASE → RECOVER DATABASE NOREDO → ALTER DATABASE OPEN RESETLOGS でバックアップ時点に戻すしかありません(以降の変更は失われます)。");
        }
        foreach (var f in need)
        {
            var key = (f.ConId, f.Tablespace);
            if (Cat.Stash.TryGetValue(key, out var stash))
            {
                foreach (var (t, rows) in stash) { t.Rows.Clear(); t.Rows.AddRange(rows); }
                Cat.Stash.Remove(key);
            }
            f.NeedsRecovery = false;
            f.CheckpointScn = _srv.Scn;
            Cat.RestoredFromSeq.Remove(key);
        }
        if (until != null)
        {
            int n = _srv.RewindTo(until.Value);
            _srv.NeedsResetlogs = true;
            Line($"media recovery complete, elapsed time: 00:00:01");
            _srv.Emit("RMAN", "SERVER", $"不完全リカバリ: SCN {until} まで REDO を適用して停止({n} 件の以降の変更は適用しない)。OPEN RESETLOGS が必要", _s);
        }
        else
        {
            Line("media recovery complete, elapsed time: 00:00:01");
            _srv.Emit("RMAN", "SERVER", $"RECOVER: アーカイブ/オンライン REDO ログ(順序 {fromSeq}〜{cur.Sequence})を適用し、リストアしたファイルを最新の SCN まで進めた(完全リカバリ)", _s);
        }
        _out.Append('\n');
        Line($"Finished recover at {D(now)}");
    }

    // ===================== LIST / REPORT / SHOW =====================
    void List(string u)
    {
        RequireMounted("list");
        CatalogNote();
        if (u.Contains("ARCHIVELOG"))
        {
            var logs = _srv.ArchivedLogs.Where(a => !a.Deleted).ToList();
            if (logs.Count == 0) { Line("specification does not match any archived log in the repository"); return; }
            Line("List of Archived Log Copies for database with db_unique_name FREE");
            Line("=====================================================================");
            Line("");
            Line("Key     Thrd Seq     S Low Time");
            Line("------- ---- ------- - ---------");
            foreach (var a in logs) { Line($"{a.Recid,-7} {1,-4} {a.Sequence,-7} A {D(a.FirstTime)}"); Line($"        Name: {a.Name}"); Line(""); }
            return;
        }
        var bs = Cat.Backups.Where(b => b.Available).ToList();
        if (bs.Count == 0) { Line("specification does not match any backup in the repository"); return; }
        if (u.Contains("SUMMARY"))
        {
            Line("List of Backups");
            Line("===============");
            Line("Key     TY LV S Device Type Completion Time #Pieces #Copies Compressed Tag");
            Line("------- -- -- - ----------- --------------- ------- ------- ---------- ---");
            foreach (var b in bs)
                Line($"{b.Key,-7} B  {(b.Kind == "ARCHIVELOG" ? "A " : b.Level == null ? "F " : b.Level.ToString().PadRight(2))} A DISK        {D(b.Time),-15} 1       1       {(b.Compressed ? "YES" : "NO"),-10} {b.Tag}");
            return;
        }
        Line("");
        Line("List of Backup Sets");
        Line("===================");
        foreach (var b in bs)
        {
            Line("");
            Line("");
            Line("BS Key  Type LV Size       Device Type Elapsed Time Completion Time");
            Line("------- ---- -- ---------- ----------- ------------ ---------------");
            Line($"{b.Key,-7} {(b.Kind == "ARCHIVELOG" ? "Arch" : b.Level == null ? "Full" : "Incr"),-4} {(b.Level?.ToString() ?? ""),-2} {FormatSize(b.Bytes),10} DISK        00:00:05     {D(b.Time)}");
            Line($"        BP Key: {b.Key}   Status: AVAILABLE  Compressed: {(b.Compressed ? "YES" : "NO")}  Tag: {b.Tag}");
            Line($"        Piece Name: {b.Handle}");
            if (b.Kind == "DATAFILE")
            {
                var con = _srv.FindContainer(_srv.Datafiles.FirstOrDefault(d => d.FileNo == b.FileNos[0])?.ConId ?? 1);
                Line($"  List of Datafiles in backup set {b.Key}");
                if (con != null && !con.IsRoot) Line($"  Container ID: {con.ConId}, PDB Name: {con.Name}");
                Line("  File LV Type Ckp SCN    Ckp Time  Abs Fuz SCN Sparse Name");
                Line("  ---- -- ---- ---------- --------- ----------- ------ ----");
                foreach (var no in b.FileNos)
                {
                    var f = _srv.Datafiles.First(d => d.FileNo == no && !d.Temp);
                    Line($"  {no,-4} {(b.Level?.ToString() ?? ""),-2} {(b.Level == null ? "Full" : "Incr"),-4} {b.Scn,-10} {D(b.Time),-9} {(b.Consistent ? "" : (b.Scn + 3).ToString()),-11} NO     {f.Name}");
                }
            }
            else if (b.Kind == "ARCHIVELOG")
            {
                Line($"\n  List of Archived Logs in backup set {b.Key}");
                Line("  Thrd Seq     Low SCN    Low Time  Next SCN   Next Time");
                Line("  ---- ------- ---------- --------- ---------- ---------");
                foreach (var s in b.ArchSeqs) { var a = _srv.ArchivedLogs.FirstOrDefault(x => x.Sequence == s); Line($"  1    {s,-7} {a?.FirstChange,-10} {D(a?.FirstTime ?? b.Time),-9} {a?.NextChange,-10} {D(a?.CompletionTime ?? b.Time)}"); }
            }
            else
            {
                Line($"  Control File Included: Ckp SCN: {b.Scn}   Ckp time: {D(b.Time)}");
                Line("  SPFILE Included: Modification time: " + D(b.Time));
            }
        }
    }

    static string FormatSize(long b) => b >= 1L << 30 ? $"{b / (double)(1L << 30):0.00}G" : b >= 1L << 20 ? $"{b / (double)(1L << 20):0.00}M" : $"{b / 1024.0:0.00}K";

    void Report(string u)
    {
        RequireMounted("report");
        CatalogNote();
        if (u.Contains("NEED BACKUP"))
        {
            Line("RMAN retention policy will be applied to the command");
            Line($"RMAN retention policy is set to redundancy 1");
            Line("Report of files with less than 1 redundant backups");
            Line("File #bkps Name");
            Line("---- ----- -----------------------------------------------------");
            foreach (var f in _srv.Datafiles.Where(d => !d.Temp && d.ConId != 2))
            {
                int n = Cat.Backups.Count(b => b.Kind == "DATAFILE" && b.FileNos.Contains(f.FileNo));
                if (n < 1) Line($"{f.FileNo,-4} {n,-5} {f.Name}");
            }
            return;
        }
        if (u.Contains("OBSOLETE"))
        {
            Line("RMAN retention policy will be applied to the command");
            Line("RMAN retention policy is set to redundancy 1");
            var obs = ObsoleteBackups();
            if (obs.Count == 0) { Line("no obsolete backups found"); return; }
            Line("Report of obsolete backups and copies");
            Line("Type                 Key    Completion Time    Filename/Handle");
            Line("-------------------- ------ ------------------ --------------------");
            foreach (var b in obs) { Line($"Backup Set           {b.Key,-6} {D(b.Time),-18}"); Line($"  Backup Piece       {b.Key,-6} {D(b.Time),-18} {b.Handle}"); }
            return;
        }
        Line("Report of database schema for database with db_unique_name FREE");
        Line("");
        Line("List of Permanent Datafiles");
        Line("===========================");
        Line("File Size(MB) Tablespace           RB segs Datafile Name");
        Line("---- -------- -------------------- ------- ------------------------");
        foreach (var f in _srv.Datafiles.Where(d => !d.Temp).OrderBy(d => d.FileNo))
        {
            var con = _srv.FindContainer(f.ConId);
            var ts = con == null || con.IsRoot ? f.Tablespace : $"{con.Name}:{f.Tablespace}";
            Line($"{f.FileNo,-4} {(f.Exists ? (f.Bytes >> 20).ToString() : "0"),-8} {ts,-20} {(f.Tablespace is "SYSTEM" or "UNDOTBS1" ? "YES" : "NO"),-7} {f.Name}");
        }
        Line("");
        Line("List of Temporary Files");
        Line("=======================");
        Line("File Size(MB) Tablespace           Maxsize(MB) Tempfile Name");
        Line("---- -------- -------------------- ----------- --------------------");
        foreach (var f in _srv.Datafiles.Where(d => d.Temp).OrderBy(d => d.FileNo))
        {
            var con = _srv.FindContainer(f.ConId);
            var ts = con == null || con.IsRoot ? f.Tablespace : $"{con.Name}:{f.Tablespace}";
            Line($"{f.FileNo,-4} {f.Bytes >> 20,-8} {ts,-20} {32767,-11} {f.Name}");
        }
    }

    /// <summary>冗長性 1 の保存方針で不要になったバックアップ(古いデータファイル・バックアップ、それより前のアーカイブ・ログとそのバックアップ、古い制御ファイル自動バックアップ)。</summary>
    List<BackupPiece> ObsoleteBackups() => ObsoleteItems().Pieces;

    (List<BackupPiece> Pieces, List<ArchivedLog> Logs) ObsoleteItems()
    {
        var obs = new List<BackupPiece>();
        long? oldestKeptScn = null;
        long? oldestKeptSeq = null;
        foreach (var f in _srv.Datafiles.Where(d => !d.Temp))
        {
            var list = Cat.Backups.Where(b => b.Kind == "DATAFILE" && b.Available && b.FileNos.Contains(f.FileNo)).OrderByDescending(b => b.Scn).ToList();
            if (list.Count == 0) { oldestKeptScn = 0; oldestKeptSeq = 0; continue; }
            var keep = list[0];
            if (oldestKeptScn == null || keep.Scn < oldestKeptScn) { oldestKeptScn = keep.Scn; oldestKeptSeq = keep.LogSeq; }
            foreach (var old in list.Skip(1)) if (!obs.Contains(old)) obs.Add(old);
        }
        var logs = new List<ArchivedLog>();
        if (oldestKeptSeq > 0)
        {
            logs = _srv.ArchivedLogs.Where(a => !a.Deleted && a.Sequence < oldestKeptSeq).ToList();
            obs.AddRange(Cat.Backups.Where(b => b.Kind == "ARCHIVELOG" && b.ArchSeqs.All(s => s < oldestKeptSeq) && !obs.Contains(b)));
            var ctl = Cat.Backups.Where(b => b.Kind == "CONTROLFILE").OrderByDescending(b => b.Time).ToList();
            obs.AddRange(ctl.Skip(1).Where(b => !obs.Contains(b)));
        }
        return (obs.OrderBy(b => b.Key).ToList(), logs);
    }

    void ShowAll()
    {
        CatalogNote();
        Line("RMAN configuration parameters for database with db_unique_name FREE are:");
        Line($"CONFIGURE RETENTION POLICY {Cat.RetentionPolicy};{(Cat.RetentionPolicy == "TO REDUNDANCY 1" ? " # default" : "")}");
        Line("CONFIGURE BACKUP OPTIMIZATION OFF; # default");
        Line("CONFIGURE DEFAULT DEVICE TYPE TO DISK; # default");
        Line($"CONFIGURE CONTROLFILE AUTOBACKUP {(Cat.ControlfileAutobackup ? "ON" : "OFF")};{(Cat.ControlfileAutobackup ? " # default" : "")}");
        Line("CONFIGURE CONTROLFILE AUTOBACKUP FORMAT FOR DEVICE TYPE DISK TO '%F'; # default");
        Line($"CONFIGURE DEVICE TYPE DISK PARALLELISM 1 BACKUP TYPE TO {(Cat.Compression ? "COMPRESSED BACKUPSET" : "BACKUPSET")};{(Cat.Compression ? "" : " # default")}");
        Line("CONFIGURE DATAFILE BACKUP COPIES FOR DEVICE TYPE DISK TO 1; # default");
        Line("CONFIGURE ARCHIVELOG BACKUP COPIES FOR DEVICE TYPE DISK TO 1; # default");
        Line("CONFIGURE MAXSETSIZE TO UNLIMITED; # default");
        Line("CONFIGURE ENCRYPTION FOR DATABASE OFF; # default");
        Line("CONFIGURE ENCRYPTION ALGORITHM 'AES256'; # default");
        Line("CONFIGURE COMPRESSION ALGORITHM 'BASIC' AS OF RELEASE 'DEFAULT' OPTIMIZE FOR LOAD TRUE ; # default");
        Line("CONFIGURE RMAN OUTPUT TO KEEP FOR 7 DAYS; # default");
        Line("CONFIGURE ARCHIVELOG DELETION POLICY TO NONE; # default");
        Line($"CONFIGURE SNAPSHOT CONTROLFILE NAME TO '{DbServer.OraHome}/dbs/snapcf_FREE.f'; # default");
    }

    void Configure(string u)
    {
        if (u.Contains("RETENTION POLICY"))
        {
            Cat.RetentionPolicy = u.Contains("CLEAR") ? "TO REDUNDANCY 1" : Regex.Match(u, @"RETENTION POLICY (.+)$").Groups[1].Value.Trim();
            Line("new RMAN configuration parameters:");
            Line($"CONFIGURE RETENTION POLICY {Cat.RetentionPolicy};");
        }
        else if (u.Contains("CONTROLFILE AUTOBACKUP"))
        {
            Cat.ControlfileAutobackup = !u.Contains(" OFF");
            Line("new RMAN configuration parameters:");
            Line($"CONFIGURE CONTROLFILE AUTOBACKUP {(Cat.ControlfileAutobackup ? "ON" : "OFF")};");
        }
        else if (u.Contains("COMPRESSED"))
        {
            Cat.Compression = true;
            Line("new RMAN configuration parameters:");
            Line("CONFIGURE DEVICE TYPE DISK PARALLELISM 1 BACKUP TYPE TO COMPRESSED BACKUPSET;");
        }
        else { Line("new RMAN configuration parameters:"); Line(u + ";"); }
        Line("new RMAN configuration parameters are successfully stored");
    }

    void Delete(string u)
    {
        RequireMounted("delete");
        if (u.Contains("OBSOLETE")) { CatalogNote(); Line("RMAN retention policy will be applied to the command"); Line("RMAN retention policy is set to redundancy 1"); }
        Channel();
        List<BackupPiece> targets;
        if (u.Contains("OBSOLETE"))
        {
            var (pieces, logs) = ObsoleteItems();
            if (pieces.Count == 0 && logs.Count == 0) { Line("no obsolete backups found"); return; }
            Line("Deleting the following obsolete backups and copies:");
            Line("Type                 Key    Completion Time    Filename/Handle");
            Line("-------------------- ------ ------------------ --------------------");
            foreach (var b in pieces) { Line($"Backup Set           {b.Key,-6} {D(b.Time),-18}"); Line($"  Backup Piece       {b.Key,-6} {D(b.Time),-18} {b.Handle}"); }
            foreach (var a in logs) Line($"Archive Log          {a.Recid,-6} {D(a.CompletionTime),-18} {a.Name}");
            foreach (var b in pieces) { Cat.Backups.Remove(b); Line($"deleted backup piece\nbackup piece handle={b.Handle} RECID={b.Key} STAMP={1245202000 + b.Key * 17}"); }
            foreach (var a in logs) { a.Deleted = true; Line($"deleted archived log\narchived log file name={a.Name} RECID={a.Recid} STAMP={1245202000 + a.Recid * 31}"); }
            Line($"Deleted {pieces.Count + logs.Count} objects");
            _srv.Emit("RMAN", "SERVER", $"DELETE OBSOLETE: 保存方針(冗長性 1)で不要になったバックアップ {pieces.Count} 個とアーカイブ・ログ {logs.Count} 個を削除", _s);
            return;
        }
        else if (u.Contains("ARCHIVELOG"))
        {
            var logs = _srv.ArchivedLogs.Where(a => !a.Deleted).ToList();
            if (logs.Count == 0) { Line("specification does not match any archived log in the repository"); return; }
            Line("List of Archived Log Copies for database with db_unique_name FREE");
            Line("=====================================================================");
            foreach (var a in logs) { Line($"{a.Recid,-7} 1    {a.Sequence,-7} A {D(a.FirstTime)}"); Line($"        Name: {a.Name}"); }
            foreach (var a in logs) { a.Deleted = true; Line($"deleted archived log\narchived log file name={a.Name} RECID={a.Recid} STAMP={1210000000 + a.Recid}"); }
            Line($"Deleted {logs.Count} objects");
            _srv.Emit("RMAN", "SERVER", "アーカイブ・ログを削除。バックアップ以降のログを消すと完全リカバリができなくなる点に注意", _s);
            return;
        }
        else targets = Cat.Backups.ToList();
        if (targets.Count == 0) { Line("no obsolete backups found"); return; }
        Line("Deleting the following obsolete backups and copies:");
        foreach (var b in targets) { Cat.Backups.Remove(b); Line($"deleted backup piece\nbackup piece handle={b.Handle} RECID={b.Key} STAMP={1210000000 + b.Key}"); }
        Line($"Deleted {targets.Count} objects");
    }

    void Crosscheck(string u)
    {
        RequireMounted("crosscheck");
        Channel();
        if (u.Contains("ARCHIVELOG"))
        {
            foreach (var a in _srv.ArchivedLogs.Where(a => !a.Deleted)) Line($"validation succeeded for archived log\narchived log file name={a.Name} RECID={a.Recid} STAMP={1210000000 + a.Recid}");
            Line($"Crosschecked {_srv.ArchivedLogs.Count(a => !a.Deleted)} objects");
            return;
        }
        foreach (var b in Cat.Backups) Line($"crosschecked backup piece: found to be 'AVAILABLE'\nbackup piece handle={b.Handle} RECID={b.Key} STAMP={1210000000 + b.Key}");
        Line($"Crosschecked {Cat.Backups.Count} objects");
    }

    void Validate(string u)
    {
        RequireMounted("validate");
        var now = _srv.Now();
        Line($"Starting validate at {D(now)}");
        Channel();
        Line("channel ORA_DISK_1: starting validation of datafile");
        Line("channel ORA_DISK_1: specifying datafile(s) for validation");
        var files = _srv.Datafiles.Where(d => !d.Temp && d.ConId != 2).ToList();
        foreach (var f in files) Line($"input datafile file number={f.FileNo:D5} name={f.Name}");
        Line("channel ORA_DISK_1: validation complete, elapsed time: 00:00:03");
        Line("List of Datafiles");
        Line("=================");
        Line("File Status Marked Corrupt Empty Blocks Blocks Examined High SCN");
        Line("---- ------ -------------- ------------ --------------- ----------");
        foreach (var f in files)
        {
            if (!f.Exists) throw Err("validate", $"ORA-01157: cannot identify/lock data file {f.FileNo} - see DBWR trace file", $"ORA-01110: data file {f.FileNo}: '{f.Name}'");
            Line($"{f.FileNo,-4} OK     0              {f.Bytes / 8192 / 3,-12} {f.Bytes / 8192,-15} {f.CheckpointScn}");
            Line($"  File Name: {f.Name}");
        }
        Line($"Finished validate at {D(now)}");
    }
}
