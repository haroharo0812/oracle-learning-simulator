using System.Globalization;

namespace OracleSim.Engine;

/// <summary>データ・ディクショナリ・ビューと動的パフォーマンス・ビュー(V$)。問い合わせのたびに内部状態から生成する。</summary>
public static class DictionaryViews
{
    static readonly DataType N = DataType.Number;
    static readonly DataType D = DataType.Date;
    static DataType S(int n) => DataType.Str(n);

    sealed class B
    {
        public readonly ResultSet Rs = new();
        public B(params (string Name, DataType Type)[] cols)
        {
            foreach (var (n, t) in cols) { Rs.Names.Add(n); Rs.Types.Add(t); }
        }
        public void Add(params object[] vals)
        {
            var row = new object[Rs.Names.Count];
            for (int i = 0; i < row.Length && i < vals.Length; i++)
                row[i] = vals[i] switch { int x => (decimal)x, long l => (decimal)l, double d => (decimal)d, "" => null, var o => o };
            Rs.Rows.Add(row);
        }
    }

    static readonly HashSet<string> NomountViews = new() { "V$INSTANCE", "V$PARAMETER", "V$SGA", "V$SGAINFO", "V$BGPROCESS", "V$PROCESS", "V$SESSION", "V$VERSION", "V$SPPARAMETER", "V$SGA_DYNAMIC_COMPONENTS", "V$PGASTAT", "V$NLS_PARAMETERS", "V$DIAG_ALERT_EXT", "V$SYSSTAT", "V$MYSTAT", "V$OPTION" };
    public static bool AvailableInNomount(string name) => NomountViews.Contains(name.StartsWith("GV$") ? name.Substring(1) : name);

    public static readonly string[] AllNames =
    {
        "V$VERSION", "V$INSTANCE", "V$DATABASE", "V$PDBS", "V$CONTAINERS", "V$DATAFILE", "V$TEMPFILE", "V$LOG", "V$LOGFILE", "V$ARCHIVED_LOG",
        "V$CONTROLFILE", "V$PARAMETER", "V$SPPARAMETER", "V$SGA", "V$SGAINFO", "V$SGA_DYNAMIC_COMPONENTS", "V$PGASTAT", "V$BGPROCESS", "V$PROCESS",
        "V$SESSION", "V$MYSTAT", "V$SYSSTAT", "V$STATNAME", "V$LOCK", "V$LOCKED_OBJECT", "V$TRANSACTION", "V$RECOVER_FILE", "V$DATABASE_INCARNATION",
        "V$RESTORE_POINT", "V$NLS_PARAMETERS", "V$DIAG_ALERT_EXT", "V$THREAD", "V$RECOVERY_FILE_DEST", "V$BACKUP_SET", "V$RMAN_BACKUP_JOB_DETAILS",
        "V$SQL", "V$UNDOSTAT", "V$OPTION", "V$VECTOR_MEMORY_POOL", "V$SESSION_WAIT", "V$DIAG_INFO",
        "DBA_USERS", "ALL_USERS", "USER_USERS", "DBA_TABLES", "ALL_TABLES", "USER_TABLES", "DBA_TAB_COLUMNS", "ALL_TAB_COLUMNS", "USER_TAB_COLUMNS",
        "DBA_TAB_COLS", "USER_TAB_COLS", "DBA_CONSTRAINTS", "ALL_CONSTRAINTS", "USER_CONSTRAINTS", "DBA_CONS_COLUMNS", "USER_CONS_COLUMNS", "ALL_CONS_COLUMNS",
        "DBA_INDEXES", "ALL_INDEXES", "USER_INDEXES", "DBA_IND_COLUMNS", "USER_IND_COLUMNS", "DBA_OBJECTS", "ALL_OBJECTS", "USER_OBJECTS",
        "DBA_VIEWS", "ALL_VIEWS", "USER_VIEWS", "DBA_SEQUENCES", "ALL_SEQUENCES", "USER_SEQUENCES", "DBA_TABLESPACES", "USER_TABLESPACES",
        "DBA_DATA_FILES", "DBA_TEMP_FILES", "DBA_TS_QUOTAS", "USER_TS_QUOTAS", "DBA_SYS_PRIVS", "USER_SYS_PRIVS", "DBA_ROLE_PRIVS", "USER_ROLE_PRIVS",
        "DBA_TAB_PRIVS", "USER_TAB_PRIVS", "DBA_ROLES", "ROLE_SYS_PRIVS", "ROLE_ROLE_PRIVS", "DBA_SOURCE", "USER_SOURCE", "ALL_SOURCE",
        "DBA_PROCEDURES", "USER_PROCEDURES", "DBA_TRIGGERS", "USER_TRIGGERS", "USER_ERRORS", "DBA_ERRORS", "DBA_RECYCLEBIN", "USER_RECYCLEBIN", "RECYCLEBIN",
        "DBA_SEGMENTS", "USER_SEGMENTS", "DBA_FREE_SPACE", "DBA_TAB_COMMENTS", "USER_TAB_COMMENTS", "ALL_TAB_COMMENTS", "DBA_COL_COMMENTS", "USER_COL_COMMENTS",
        "DBA_DOMAINS", "USER_DOMAINS", "USER_ANNOTATIONS_USAGE", "DBA_SCHEMA_PRIVS", "USER_SCHEMA_PRIVS", "DBA_JSON_DUALITY_VIEWS", "USER_JSON_DUALITY_VIEWS",
        "DBA_PDBS", "CDB_PDBS", "CDB_USERS", "CDB_TABLES", "CDB_DATA_FILES", "SESSION_PRIVS", "SESSION_ROLES", "DICTIONARY", "DICT", "TAB", "CAT",
        "NLS_SESSION_PARAMETERS", "NLS_DATABASE_PARAMETERS", "DATABASE_PROPERTIES", "PRODUCT_COMPONENT_VERSION", "PLAN_TABLE", "USER_TAB_STATISTICS",
        "DBA_TAB_STATISTICS", "DBA_VECTOR_INDEXES", "USER_MINING_MODELS", "DBA_MINING_MODELS"
    };

    /// <summary>名前に対応するビューの結果を返す(存在しなければ null)。</summary>
    public static ResultSet Get(Executor ex, string name, ExecContext ctx)
    {
        var s = ex.Session;
        var srv = ex.Server;
        var con = s.Container;
        var up = name.StartsWith("GV$") ? name.Substring(1) : name;
        if (!AllNames.Contains(up)) return null;
        bool catalog = s.UserName == "SYS" || srv.HasSysPriv(con, s.UserName, "SELECT ANY DICTIONARY") || srv.HasRole(con, s.UserName, "SELECT_CATALOG_ROLE");
        bool restricted = up.StartsWith("V$") || up.StartsWith("DBA_") || up.StartsWith("CDB_") || up == "DATABASE_PROPERTIES";
        if (restricted && !catalog && up is not ("V$VERSION" or "V$NLS_PARAMETERS" or "V$OPTION" or "V$MYSTAT" or "V$STATNAME"))
            throw Ora.TableNotExist(ctx.CurrentSchema, name);
        if (srv.State == InstanceState.Mount && up == "V$DATABASE") { }
        if (srv.State == InstanceState.NoMount && up is "V$DATABASE" or "V$DATAFILE" or "V$LOG" or "V$LOGFILE" or "V$CONTROLFILE" or "V$PDBS" or "V$CONTAINERS" or "V$ARCHIVED_LOG" or "V$TEMPFILE" or "V$RECOVER_FILE" or "V$DATABASE_INCARNATION" or "V$THREAD")
            throw Ora.NotMounted();
        var user = s.UserName;
        IEnumerable<User> Users(string prefix) => prefix switch
        {
            "USER" => con.Users.Values.Where(u => u.Name == user),
            _ => con.Users.Values
        };
        string pfx = up.StartsWith("USER_") ? "USER" : up.StartsWith("ALL_") ? "ALL" : "DBA";
        bool CanSee(DbObject o) => pfx != "ALL" || o.Owner == user || srv.HasObjectPriv(con, user, o, "SELECT") || srv.HasObjectPriv(con, user, o, "EXECUTE");
        B b;
        switch (up)
        {
            // ---------------- インスタンス / データベース ----------------
            case "V$VERSION":
                b = new B(("BANNER", S(80)), ("BANNER_FULL", S(160)), ("BANNER_LEGACY", S(80)), ("CON_ID", N));
                b.Add(DbServer.Banner, DbServer.Banner + "\nVersion " + DbServer.Version, DbServer.Banner, 0);
                return b.Rs;
            case "PRODUCT_COMPONENT_VERSION":
                b = new B(("PRODUCT", S(80)), ("VERSION", S(80)), ("VERSION_FULL", S(80)), ("STATUS", S(80)));
                b.Add("Oracle AI Database 26ai Free", "23.0.0.0.0", DbServer.Version, "Develop, Learn, and Run for Free");
                return b.Rs;
            case "V$INSTANCE":
                b = new B(("INSTANCE_NUMBER", N), ("INSTANCE_NAME", S(16)), ("HOST_NAME", S(64)), ("VERSION", S(17)), ("VERSION_FULL", S(17)), ("STARTUP_TIME", D),
                    ("STATUS", S(12)), ("ARCHIVER", S(7)), ("LOGINS", S(10)), ("SHUTDOWN_PENDING", S(3)), ("DATABASE_STATUS", S(17)), ("INSTANCE_ROLE", S(18)),
                    ("ACTIVE_STATE", S(9)), ("BLOCKED", S(3)), ("CON_ID", N), ("EDITION", S(7)), ("DATABASE_TYPE", S(15)));
                b.Add(1, "FREE", DbServer.HostName, "23.0.0.0.0", DbServer.Version, srv.StartupTime,
                    srv.State switch { InstanceState.NoMount => "STARTED", InstanceState.Mount => "MOUNTED", _ => "OPEN" },
                    srv.ArchiveLogMode ? "STARTED" : "STOPPED", srv.RestrictedSession ? "RESTRICTED" : "ALLOWED", "NO", "ACTIVE", "PRIMARY_INSTANCE", "NORMAL", "NO", 0, "FREE", "SINGLE");
                return b.Rs;
            case "V$DATABASE":
                b = new B(("DBID", N), ("NAME", S(9)), ("CREATED", D), ("RESETLOGS_CHANGE#", N), ("LOG_MODE", S(12)), ("CHECKPOINT_CHANGE#", N), ("CURRENT_SCN", N),
                    ("OPEN_MODE", S(20)), ("PROTECTION_MODE", S(20)), ("DATABASE_ROLE", S(16)), ("FORCE_LOGGING", S(39)), ("PLATFORM_NAME", S(101)),
                    ("FLASHBACK_ON", S(18)), ("DB_UNIQUE_NAME", S(30)), ("CDB", S(3)), ("CON_ID", N));
                b.Add(srv.Dbid, "FREE", new DateTime(2026, 7, 20, 3, 14, 0), 1, srv.ArchiveLogMode ? "ARCHIVELOG" : "NOARCHIVELOG", srv.CheckpointScn, srv.State == InstanceState.Open ? srv.Scn : 0,
                    srv.State == InstanceState.Open ? (srv.ReadOnlyOpen ? "READ ONLY" : "READ WRITE") : "MOUNTED", "MAXIMUM PERFORMANCE", "PRIMARY",
                    srv.ForceLogging ? "YES" : "NO", "Linux x86 64-bit", srv.FlashbackOn ? "YES" : "NO", "FREE", "YES", 0);
                return b.Rs;
            case "V$THREAD":
            {
                var cur = srv.RedoGroups.First(g => g.Status == "CURRENT");
                b = new B(("THREAD#", N), ("STATUS", S(6)), ("ENABLED", S(8)), ("GROUPS", N), ("INSTANCE", S(80)), ("CURRENT_GROUP#", N), ("SEQUENCE#", N), ("CHECKPOINT_CHANGE#", N));
                b.Add(1, "OPEN", "PUBLIC", srv.RedoGroups.Count, "FREE", cur.Group, cur.Sequence, srv.CheckpointScn);
                return b.Rs;
            }
            case "V$PDBS": case "V$CONTAINERS": case "DBA_PDBS": case "CDB_PDBS":
            {
                var list = con.IsRoot ? srv.Containers.Where(c => up == "V$CONTAINERS" || !c.IsRoot) : srv.Containers.Where(c => c == con);
                if (up is "DBA_PDBS" or "CDB_PDBS")
                {
                    b = new B(("PDB_ID", N), ("PDB_NAME", S(128)), ("DBID", N), ("GUID", S(32)), ("STATUS", S(10)), ("CREATION_TIME", D), ("CON_ID", N));
                    foreach (var c in list.Where(c => !c.IsRoot)) b.Add(c.ConId, c.Name, c.Dbid, c.Guid, c.Unplugged ? "UNPLUGGED" : "NORMAL", c.Created, c.ConId);
                    return b.Rs;
                }
                b = new B(("CON_ID", N), ("DBID", N), ("NAME", S(128)), ("OPEN_MODE", S(10)), ("RESTRICTED", S(3)), ("OPEN_TIME", DataType.TimestampTz), ("TOTAL_SIZE", N), ("GUID", S(32)), ("RECOVERY_STATUS", S(8)));
                foreach (var c in list)
                    b.Add(c.ConId, c.Dbid, c.Name, c.OpenMode, c.IsOpen ? (c.Restricted ? "YES" : "NO") : null, c.IsOpen ? new OraTimestamp(srv.StartupTime ?? srv.Now(), TimeSpan.Zero) : null,
                        srv.Datafiles.Where(d => d.ConId == c.ConId && !d.Temp).Sum(d => d.Bytes), c.Guid, "ENABLED");
                return b.Rs;
            }
            case "V$DATAFILE": case "V$RECOVER_FILE":
            {
                var files = srv.Datafiles.Where(d => !d.Temp && (con.IsRoot || d.ConId == con.ConId)).OrderBy(d => d.FileNo).ToList();
                if (up == "V$RECOVER_FILE")
                {
                    b = new B(("FILE#", N), ("ONLINE", S(7)), ("ONLINE_STATUS", S(7)), ("ERROR", S(18)), ("CHANGE#", N), ("TIME", D), ("CON_ID", N));
                    foreach (var d in files.Where(d => !d.Exists || d.NeedsRecovery))
                        b.Add(d.FileNo, d.Status == "OFFLINE" ? "OFFLINE" : "ONLINE", d.Status == "OFFLINE" ? "OFFLINE" : "ONLINE", d.Exists ? "" : "FILE NOT FOUND", d.CheckpointScn, srv.TimeAtScn(d.CheckpointScn), d.ConId);
                    return b.Rs;
                }
                b = new B(("FILE#", N), ("CREATION_CHANGE#", N), ("TS#", N), ("STATUS", S(7)), ("ENABLED", S(10)), ("CHECKPOINT_CHANGE#", N), ("BYTES", N), ("BLOCKS", N), ("NAME", S(513)), ("CON_ID", N));
                foreach (var d in files)
                    b.Add(d.FileNo, 1000 + d.FileNo * 37, TsNo(d.Tablespace), d.NeedsRecovery ? "RECOVER" : d.Status, "READ WRITE", d.CheckpointScn, d.Bytes, d.Bytes / 8192, d.Name, d.ConId);
                return b.Rs;
            }
            case "V$TEMPFILE":
                b = new B(("FILE#", N), ("STATUS", S(7)), ("BYTES", N), ("NAME", S(513)), ("CON_ID", N));
                foreach (var d in srv.Datafiles.Where(d => d.Temp && (con.IsRoot || d.ConId == con.ConId))) b.Add(d.FileNo, "ONLINE", d.Bytes, d.Name, d.ConId);
                return b.Rs;
            case "V$LOG":
                b = new B(("GROUP#", N), ("THREAD#", N), ("SEQUENCE#", N), ("BYTES", N), ("BLOCKSIZE", N), ("MEMBERS", N), ("ARCHIVED", S(3)), ("STATUS", S(16)), ("FIRST_CHANGE#", N), ("FIRST_TIME", D), ("NEXT_CHANGE#", N), ("CON_ID", N));
                foreach (var g in srv.RedoGroups)
                    b.Add(g.Group, 1, g.Sequence, g.Bytes, 512, 1, g.Archived ? "YES" : "NO", g.Status, g.FirstChange, g.Status == "UNUSED" ? null : g.FirstTime,
                        g.NextChange == long.MaxValue ? 9295429630892703743m : g.NextChange, 0);
                return b.Rs;
            case "V$LOGFILE":
                b = new B(("GROUP#", N), ("STATUS", S(7)), ("TYPE", S(7)), ("MEMBER", S(513)), ("IS_RECOVERY_DEST_FILE", S(3)), ("CON_ID", N));
                foreach (var g in srv.RedoGroups) b.Add(g.Group, null, "ONLINE", g.Member, "NO", 0);
                return b.Rs;
            case "V$ARCHIVED_LOG":
                b = new B(("RECID", N), ("NAME", S(513)), ("THREAD#", N), ("SEQUENCE#", N), ("FIRST_CHANGE#", N), ("FIRST_TIME", D), ("NEXT_CHANGE#", N), ("BLOCKS", N), ("BLOCK_SIZE", N), ("ARCHIVED", S(3)), ("DELETED", S(3)), ("STATUS", S(1)), ("COMPLETION_TIME", D), ("RESETLOGS_ID", N));
                foreach (var a in srv.ArchivedLogs) b.Add(a.Recid, a.Deleted ? null : a.Name, 1, a.Sequence, a.FirstChange, a.FirstTime, a.NextChange, a.Blocks, 512, "YES", a.Deleted ? "YES" : "NO", a.Deleted ? "D" : "A", a.CompletionTime, a.ResetlogsId);
                return b.Rs;
            case "V$CONTROLFILE":
                b = new B(("STATUS", S(7)), ("NAME", S(513)), ("IS_RECOVERY_DEST_FILE", S(3)), ("BLOCK_SIZE", N), ("FILE_SIZE_BLKS", N), ("CON_ID", N));
                foreach (var c in srv.ControlFiles) b.Add(null, c.Name, "NO", 16384, 1150, 0);
                return b.Rs;
            case "V$DATABASE_INCARNATION":
                b = new B(("INCARNATION#", N), ("RESETLOGS_CHANGE#", N), ("RESETLOGS_TIME", D), ("STATUS", S(7)), ("RESETLOGS_ID", N));
                b.Add(1, 1, new DateTime(2026, 7, 20, 3, 14, 0), srv.ResetlogsId == 1208532245 ? "CURRENT" : "PARENT", 1208532245);
                for (long id = 1208532246; id <= srv.ResetlogsId; id++) b.Add((int)(id - 1208532244), srv.Scn - 1000, srv.Now(), id == srv.ResetlogsId ? "CURRENT" : "PARENT", id);
                return b.Rs;
            case "V$RESTORE_POINT":
                b = new B(("SCN", N), ("GUARANTEE_FLASHBACK_DATABASE", S(3)), ("TIME", DataType.Timestamp), ("NAME", S(128)));
                foreach (var r in srv.RestorePoints) b.Add(r.Scn, r.Guarantee ? "YES" : "NO", new OraTimestamp(r.Time), r.Name);
                return b.Rs;
            case "V$RECOVERY_FILE_DEST":
                b = new B(("NAME", S(513)), ("SPACE_LIMIT", N), ("SPACE_USED", N), ("SPACE_RECLAIMABLE", N), ("NUMBER_OF_FILES", N));
                if (!string.IsNullOrEmpty(srv.Param("db_recovery_file_dest")))
                    b.Add(srv.Param("db_recovery_file_dest"), srv.ParamBytes("db_recovery_file_dest_size"), srv.Rman.Backups.Sum(x => x.Bytes) + srv.ArchivedLogs.Count(a => !a.Deleted) * 4_000_000L, 0, srv.Rman.Backups.Count + srv.ArchivedLogs.Count(a => !a.Deleted));
                return b.Rs;
            case "V$BACKUP_SET":
                b = new B(("RECID", N), ("SET_STAMP", N), ("BACKUP_TYPE", S(1)), ("INCREMENTAL_LEVEL", N), ("PIECES", N), ("START_TIME", D), ("COMPLETION_TIME", D));
                foreach (var bk in srv.Rman.Backups) b.Add(bk.Key, 1200000000 + bk.Key, bk.Kind == "ARCHIVELOG" ? "L" : "D", bk.Level, 1, bk.Time, bk.Time);
                return b.Rs;
            case "V$RMAN_BACKUP_JOB_DETAILS":
                b = new B(("SESSION_KEY", N), ("INPUT_TYPE", S(13)), ("STATUS", S(23)), ("START_TIME", D), ("END_TIME", D), ("OUTPUT_BYTES", N));
                foreach (var bk in srv.Rman.Backups.GroupBy(x => x.Job)) b.Add(bk.Key, bk.First().Kind == "ARCHIVELOG" ? "ARCHIVELOG" : "DB FULL", "COMPLETED", bk.First().Time, bk.Last().Time, bk.Sum(x => x.Bytes));
                return b.Rs;

            // ---------------- パラメータ・メモリ ----------------
            case "V$PARAMETER": case "V$SPPARAMETER":
            {
                if (up == "V$SPPARAMETER")
                {
                    b = new B(("SID", S(80)), ("NAME", S(80)), ("TYPE", S(11)), ("VALUE", S(255)), ("DISPLAY_VALUE", S(255)), ("ISSPECIFIED", S(6)));
                    foreach (var p in srv.Parameters.Values.OrderBy(p => p.Name))
                        b.Add("*", p.Name, p.Type, p.SpfileValue != p.DefaultValue ? p.SpfileValue : null, p.SpfileValue != p.DefaultValue ? Display(p, p.SpfileValue) : null, p.SpfileValue != p.DefaultValue ? "TRUE" : "FALSE");
                    return b.Rs;
                }
                b = new B(("NUM", N), ("NAME", S(80)), ("TYPE", N), ("VALUE", S(4000)), ("DISPLAY_VALUE", S(4000)), ("DEFAULT_VALUE", S(255)), ("ISDEFAULT", S(9)),
                    ("ISSES_MODIFIABLE", S(5)), ("ISSYS_MODIFIABLE", S(9)), ("ISPDB_MODIFIABLE", S(5)), ("ISMODIFIED", S(10)), ("DESCRIPTION", S(255)), ("CON_ID", N));
                int num = 1;
                foreach (var p in srv.Parameters.Values.OrderBy(p => p.Name))
                    b.Add(num++ * 7, p.Name, p.Type switch { "boolean" => 1, "string" => 2, "integer" => 3, "big integer" => 6, _ => 2 }, p.Value, Display(p, p.Value), p.DefaultValue,
                        p.IsDefault ? "TRUE" : "FALSE", p.SesModifiable ? "TRUE" : "FALSE", p.SysModifiable ? "IMMEDIATE" : "FALSE", p.PdbModifiable ? "TRUE" : "FALSE",
                        p.Value != p.DefaultValue ? "MODIFIED" : "FALSE", p.Description, 0);
                return b.Rs;
            }
            case "V$SGA":
                b = new B(("NAME", S(20)), ("VALUE", N), ("CON_ID", N));
                b.Add("Fixed Size", srv.SgaFixed, 0); b.Add("Variable Size", srv.SgaVariable, 0); b.Add("Database Buffers", srv.SgaBuffers, 0); b.Add("Redo Buffers", srv.SgaRedo, 0);
                return b.Rs;
            case "V$SGAINFO":
                b = new B(("NAME", S(32)), ("BYTES", N), ("RESIZEABLE", S(3)), ("CON_ID", N));
                b.Add("Fixed SGA Size", srv.SgaFixed, "No", 0);
                b.Add("Redo Buffers", srv.SgaRedo, "No", 0);
                b.Add("Buffer Cache Size", 1104L << 20, "Yes", 0);
                b.Add("In-Memory Area Size", 0, "No", 0);
                b.Add("Shared Pool Size", 256L << 20, "Yes", 0);
                b.Add("Large Pool Size", 16L << 20, "Yes", 0);
                b.Add("Java Pool Size", 128L << 20, "Yes", 0);
                b.Add("Streams Pool Size", 0, "Yes", 0);
                b.Add("Shared IO Pool Size", 80L << 20, "Yes", 0);
                b.Add("Vector Memory Area", srv.ParamBytes("vector_memory_size"), "Yes", 0);
                b.Add("Maximum SGA Size", srv.ParamBytes("sga_max_size"), "No", 0);
                b.Add("Free SGA Memory Available", 0, "", 0);
                return b.Rs;
            case "V$SGA_DYNAMIC_COMPONENTS":
                b = new B(("COMPONENT", S(64)), ("CURRENT_SIZE", N), ("MIN_SIZE", N), ("MAX_SIZE", N), ("USER_SPECIFIED_SIZE", N), ("CON_ID", N));
                foreach (var (n, mb) in new[] { ("shared pool", 256), ("large pool", 16), ("java pool", 128), ("streams pool", 0), ("DEFAULT buffer cache", 1104), ("KEEP buffer cache", 0), ("RECYCLE buffer cache", 0), ("Shared IO Pool", 80), ("Data Transfer Cache", 0), ("In-Memory Area", 0) })
                    b.Add(n, (long)mb << 20, (long)mb << 20, (long)mb << 20, 0, 0);
                return b.Rs;
            case "V$PGASTAT":
                b = new B(("NAME", S(64)), ("VALUE", N), ("UNIT", S(12)), ("CON_ID", N));
                b.Add("aggregate PGA target parameter", srv.ParamBytes("pga_aggregate_target"), "bytes", 0);
                b.Add("aggregate PGA auto target", 327155712, "bytes", 0);
                b.Add("total PGA inuse", 148000000 + srv.Sessions.Count * 3_000_000L, "bytes", 0);
                b.Add("total PGA allocated", 212000000 + srv.Sessions.Count * 4_000_000L, "bytes", 0);
                b.Add("maximum PGA allocated", 312000000, "bytes", 0);
                b.Add("cache hit percentage", 100, "percent", 0);
                return b.Rs;
            case "V$VECTOR_MEMORY_POOL":
                b = new B(("POOL", S(26)), ("ALLOC_BYTES", N), ("USED_BYTES", N), ("POPULATE_STATUS", S(26)), ("CON_ID", N));
                if (srv.VectorMemory > 0)
                    foreach (var c in srv.Containers.Where(c => con.IsRoot || c == con))
                    {
                        // 実機(256M): CDB$ROOT は 1MB プール 223MB、PDB は 224MB。64KB プールは各 16MB
                        long used = c.Users.Values.SelectMany(u => u.Indexes.Values).Where(i => i.IndexType == "VECTOR" && i.VectorOrg != "NEIGHBOR PARTITIONS").Count() * 1048576L;
                        b.Add("1MB POOL", srv.VectorMemory - (c.IsRoot ? 34603008 : 33554432), used, "DONE", c.ConId);
                        b.Add("64KB POOL", 16777216, used > 0 ? 65536 : 0, "DONE", c.ConId);
                    }
                return b.Rs;
            case "V$NLS_PARAMETERS": case "NLS_SESSION_PARAMETERS": case "NLS_DATABASE_PARAMETERS":
                b = new B(("PARAMETER", S(128)), ("VALUE", S(64)));
                b.Add("NLS_LANGUAGE", up == "NLS_DATABASE_PARAMETERS" ? "AMERICAN" : s.NlsLanguage);
                b.Add("NLS_TERRITORY", up == "NLS_DATABASE_PARAMETERS" ? "AMERICA" : s.NlsTerritory);
                b.Add("NLS_CURRENCY", "$"); b.Add("NLS_ISO_CURRENCY", "AMERICA"); b.Add("NLS_NUMERIC_CHARACTERS", ".,"); b.Add("NLS_CALENDAR", "GREGORIAN");
                b.Add("NLS_DATE_FORMAT", up == "NLS_DATABASE_PARAMETERS" ? "DD-MON-RR" : s.NlsDateFormat); b.Add("NLS_DATE_LANGUAGE", "AMERICAN");
                if (up != "NLS_SESSION_PARAMETERS") b.Add("NLS_CHARACTERSET", "AL32UTF8");
                b.Add("NLS_SORT", s.NlsSort); b.Add("NLS_TIME_FORMAT", "HH.MI.SSXFF AM"); b.Add("NLS_TIMESTAMP_FORMAT", s.NlsTimestampFormat);
                b.Add("NLS_TIME_TZ_FORMAT", "HH.MI.SSXFF AM TZR"); b.Add("NLS_TIMESTAMP_TZ_FORMAT", s.NlsTimestampTzFormat); b.Add("NLS_DUAL_CURRENCY", "$");
                if (up != "NLS_SESSION_PARAMETERS") b.Add("NLS_NCHAR_CHARACTERSET", "AL16UTF16");
                b.Add("NLS_COMP", "BINARY"); b.Add("NLS_LENGTH_SEMANTICS", "BYTE"); b.Add("NLS_NCHAR_CONV_EXCP", "FALSE");
                if (up == "NLS_DATABASE_PARAMETERS") b.Add("NLS_RDBMS_VERSION", DbServer.Version);
                return b.Rs;
            case "DATABASE_PROPERTIES":
                b = new B(("PROPERTY_NAME", S(128)), ("PROPERTY_VALUE", S(4000)), ("DESCRIPTION", S(4000)));
                b.Add("DEFAULT_PERMANENT_TABLESPACE", con.DefaultTablespace, "Name of default permanent tablespace");
                b.Add("DEFAULT_TEMP_TABLESPACE", "TEMP", "Name of default temporary tablespace");
                b.Add("DBTIMEZONE", "+00:00", "DB time zone");
                b.Add("NLS_CHARACTERSET", "AL32UTF8", "Character set");
                b.Add("GLOBAL_DB_NAME", con.IsRoot ? "FREE" : con.Name, "Global database name");
                b.Add("MAX_STRING_SIZE", srv.Param("max_string_size"), "MAX_STRING_SIZE parameter used for dictionary metadata");
                return b.Rs;
            case "V$OPTION":
                b = new B(("PARAMETER", S(64)), ("VALUE", S(64)), ("CON_ID", N));
                foreach (var (p, v) in new[] { ("Partitioning", "TRUE"), ("Real Application Clusters", "FALSE"), ("Advanced Compression", "TRUE"), ("In-Memory Column Store", "TRUE"), ("Oracle Database Vault", "FALSE"), ("Unified Auditing", "TRUE"), ("Active Data Guard", "FALSE"), ("SQL Firewall", "TRUE"), ("AI Vector Search", "TRUE") })
                    b.Add(p, v, 0);
                return b.Rs;

            // ---------------- プロセス・セッション・ロック ----------------
            case "V$BGPROCESS":
                b = new B(("PADDR", S(16)), ("PSERIAL#", N), ("NAME", S(5)), ("DESCRIPTION", S(64)), ("ERROR", N), ("CON_ID", N));
                if (srv.State != InstanceState.Shutdown)
                {
                    int i = 0;
                    foreach (var (n, d) in DbServer.CoreBackgroundProcesses) b.Add($"000000007A3{i++:X5}", 1, n, d, 0, 0);
                    if (srv.ArchiveLogMode) b.Add("000000007A3FFF01", 1, "ARC0", "Archival Process 0", 0, 0);
                    if (srv.FlashbackOn) b.Add("000000007A3FFF02", 1, "RVWR", "Recovery Writer", 0, 0);
                }
                return b.Rs;
            case "V$PROCESS":
                b = new B(("PID", N), ("SPID", S(24)), ("PNAME", S(5)), ("PROGRAM", S(84)), ("BACKGROUND", S(1)), ("PGA_USED_MEM", N), ("PGA_ALLOC_MEM", N), ("CON_ID", N));
                {
                    int pid = 2;
                    foreach (var (n, _) in DbServer.CoreBackgroundProcesses) b.Add(pid, (3900 + pid * 7).ToString(), n, $"oracle@{DbServer.HostName} ({n})", "1", 1200000 + pid * 1000, 2000000 + pid * 1000, 0);
                    foreach (var ss in srv.Sessions) b.Add(pid++ + 40, (5000 + ss.Sid).ToString(), null, $"oracle@{DbServer.HostName}", null, 2500000, 4000000, ss.ConId);
                }
                return b.Rs;
            case "V$SESSION": case "V$SESSION_WAIT":
            {
                b = new B(("SID", N), ("SERIAL#", N), ("USERNAME", S(128)), ("STATUS", S(8)), ("SCHEMANAME", S(128)), ("OSUSER", S(128)), ("MACHINE", S(64)),
                    ("PROGRAM", S(84)), ("TYPE", S(10)), ("SQL_ID", S(13)), ("LOGON_TIME", D), ("EVENT", S(64)), ("WAIT_CLASS", S(64)), ("STATE", S(19)),
                    ("SECONDS_IN_WAIT", N), ("BLOCKING_SESSION_STATUS", S(11)), ("BLOCKING_SESSION", N), ("ROW_WAIT_OBJ#", N), ("TADDR", S(16)), ("CON_ID", N), ("CLIENT_INFO", S(64)));
                foreach (var ss in srv.Sessions.Where(x => con.IsRoot || x.Container == con))
                {
                    var w = ss.Wait;
                    b.Add(ss.Sid, ss.Serial, ss.UserName, w != null ? "ACTIVE" : (ss == s ? "ACTIVE" : "INACTIVE"), ss.CurrentSchema, "oracle", ss.Machine, ss.Program, "USER",
                        ss == s ? "4ztz048yfq32s" : null, ss.LogonTime,
                        w != null ? w.Event : "SQL*Net message from client", w != null ? (w.Event.StartsWith("enq") ? "Application" : "Other") : "Idle", "WAITING",
                        w != null ? (int)(srv.Now() - w.Since).TotalSeconds : 3, w?.Holder?.Session != null ? "VALID" : "NO HOLDER", w?.Holder?.Session?.Sid,
                        w?.Table?.ObjectId ?? -1, ss.Txn != null ? $"00000000{ss.Txn.XidHex.Substring(0, 8)}" : null, ss.ConId, ss.Label != null ? "セッション" + ss.Label : null);
                }
                // バックグラウンド・プロセスのセッション
                if (up == "V$SESSION" && con.IsRoot && srv.State != InstanceState.Shutdown)
                {
                    int sid = 1;
                    foreach (var (n, _) in DbServer.CoreBackgroundProcesses.Take(12))
                        b.Add(sid++, 1, null, "ACTIVE", "SYS", "oracle", DbServer.HostName, $"oracle@{DbServer.HostName} ({n})", "BACKGROUND", null, srv.StartupTime,
                            n switch { "PMON" => "pmon timer", "SMON" => "smon timer", "LGWR" => "rdbms ipc message", "DBW0" => "rdbms ipc message", "CKPT" => "rdbms ipc message", _ => "rdbms ipc message" },
                            "Idle", "WAITING", 1, "NO HOLDER", null, -1, null, 0, null);
                }
                return b.Rs;
            }
            case "V$TRANSACTION":
                b = new B(("ADDR", S(16)), ("XIDUSN", N), ("XIDSLOT", N), ("XIDSQN", N), ("STATUS", S(16)), ("START_TIME", S(20)), ("START_SCN", N), ("USED_UBLK", N), ("USED_UREC", N), ("SES_ADDR", S(16)), ("CON_ID", N));
                foreach (var ss in srv.Sessions.Where(x => x.Txn != null && (con.IsRoot || x.Container == con)))
                {
                    var t = ss.Txn;
                    b.Add($"00000000{t.XidHex.Substring(0, 8)}", t.Usn, t.Slot, t.Sqn, "ACTIVE", t.StartTime.ToString("MM/dd/yy HH:mm:ss", CultureInfo.InvariantCulture), t.StartScn, t.UsedUblk, t.UsedUrec, $"000000007B{ss.Sid:X6}", ss.ConId);
                }
                return b.Rs;
            case "V$LOCK":
            {
                b = new B(("ADDR", S(16)), ("SID", N), ("TYPE", S(2)), ("ID1", N), ("ID2", N), ("LMODE", N), ("REQUEST", N), ("CTIME", N), ("BLOCK", N), ("CON_ID", N));
                foreach (var ss in srv.Sessions.Where(x => con.IsRoot || x.Container == con))
                {
                    var t = ss.Txn;
                    if (t != null)
                    {
                        bool blocking = srv.Sessions.Any(o => o.Wait?.Holder == t);
                        foreach (var (tbl, mode) in t.TableLocks)
                            b.Add($"00007F2A{tbl.ObjectId:X8}", ss.Sid, "TM", tbl.ObjectId, 0, mode, 0, (int)(srv.Now() - t.StartTime).TotalSeconds, blocking && mode == 6 ? 1 : 0, ss.ConId);
                        if (t.Undo.Count > 0)
                            b.Add($"00007F2B{t.Usn:X8}", ss.Sid, "TX", t.Usn * 65536 + t.Slot, t.Sqn, 6, 0, (int)(srv.Now() - t.StartTime).TotalSeconds, blocking ? 1 : 0, ss.ConId);
                    }
                    if (ss.Wait?.Holder != null)
                    {
                        var h = ss.Wait.Holder;
                        if (ss.Wait.Event.Contains("TM") && ss.Wait.Table != null)
                            b.Add($"00007F2C{ss.Sid:X8}", ss.Sid, "TM", ss.Wait.Table.ObjectId, 0, 0, 3, (int)(srv.Now() - ss.Wait.Since).TotalSeconds, 0, ss.ConId);
                        else
                            b.Add($"00007F2C{ss.Sid:X8}", ss.Sid, "TX", h.Usn * 65536 + h.Slot, h.Sqn, 0, 6, (int)(srv.Now() - ss.Wait.Since).TotalSeconds, 0, ss.ConId);
                    }
                }
                return b.Rs;
            }
            case "V$LOCKED_OBJECT":
                b = new B(("XIDUSN", N), ("XIDSLOT", N), ("XIDSQN", N), ("OBJECT_ID", N), ("SESSION_ID", N), ("ORACLE_USERNAME", S(128)), ("OS_USER_NAME", S(128)), ("PROCESS", S(24)), ("LOCKED_MODE", N), ("CON_ID", N));
                foreach (var ss in srv.Sessions.Where(x => x.Txn != null))
                    foreach (var (tbl, mode) in ss.Txn.TableLocks)
                        b.Add(ss.Txn.Usn, ss.Txn.Slot, ss.Txn.Sqn, tbl.ObjectId, ss.Sid, ss.UserName, "oracle", (5000 + ss.Sid).ToString(), mode, ss.ConId);
                return b.Rs;
            case "V$MYSTAT": case "V$SYSSTAT": case "V$STATNAME":
            {
                var names = StatNames;
                if (up == "V$STATNAME")
                {
                    b = new B(("STATISTIC#", N), ("NAME", S(64)), ("CLASS", N), ("CON_ID", N));
                    for (int i = 0; i < names.Length; i++) b.Add(i, names[i], 1, 0);
                    return b.Rs;
                }
                if (up == "V$MYSTAT")
                {
                    b = new B(("SID", N), ("STATISTIC#", N), ("VALUE", N), ("CON_ID", N));
                    for (int i = 0; i < names.Length; i++) b.Add(s.Sid, i, s.Stats.GetValueOrDefault(names[i]), s.ConId);
                    return b.Rs;
                }
                b = new B(("STATISTIC#", N), ("NAME", S(64)), ("CLASS", N), ("VALUE", N), ("CON_ID", N));
                for (int i = 0; i < names.Length; i++) b.Add(i, names[i], 1, srv.SysStats.GetValueOrDefault(names[i]), 0);
                return b.Rs;
            }
            case "V$SQL":
                b = new B(("SQL_ID", S(13)), ("SQL_TEXT", S(1000)), ("EXECUTIONS", N), ("PARSING_SCHEMA_NAME", S(128)), ("CON_ID", N));
                foreach (var ss in srv.Sessions.Where(x => x.LastSql != null)) b.Add("4ztz048yfq32s", ss.LastSql.Length > 1000 ? ss.LastSql.Substring(0, 1000) : ss.LastSql, 1, ss.CurrentSchema, ss.ConId);
                return b.Rs;
            case "V$UNDOSTAT":
                b = new B(("BEGIN_TIME", D), ("END_TIME", D), ("UNDOBLKS", N), ("TXNCOUNT", N), ("MAXQUERYLEN", N), ("TUNED_UNDORETENTION", N), ("CON_ID", N));
                b.Add(srv.Now().AddMinutes(-10), srv.Now(), srv.Sessions.Where(x => x.Txn != null).Sum(x => x.Txn.UsedUblk), srv.SysStats.GetValueOrDefault("user commits"), 3, Math.Max(900, int.Parse(srv.Param("undo_retention"))), 0);
                return b.Rs;
            case "V$DIAG_ALERT_EXT":
                b = new B(("ORIGINATING_TIMESTAMP", DataType.TimestampTz), ("MESSAGE_TEXT", S(2048)), ("CON_ID", N));
                foreach (var a in srv.AlertLog) b.Add(new OraTimestamp(a.Time, TimeSpan.Zero), a.Text, 0);
                return b.Rs;
            case "V$DIAG_INFO":
                b = new B(("NAME", S(64)), ("VALUE", S(512)));
                b.Add("Diag Enabled", "TRUE"); b.Add("ADR Base", "/opt/oracle"); b.Add("ADR Home", "/opt/oracle/diag/rdbms/free/FREE");
                b.Add("Diag Trace", "/opt/oracle/diag/rdbms/free/FREE/trace"); b.Add("Diag Alert", "/opt/oracle/diag/rdbms/free/FREE/alert");
                b.Add("Default Trace File", $"/opt/oracle/diag/rdbms/free/FREE/trace/FREE_ora_{5000 + s.Sid}.trc");
                return b.Rs;

            // ---------------- ユーザー・権限 ----------------
            case "DBA_USERS": case "ALL_USERS": case "USER_USERS": case "CDB_USERS":
            {
                var cons = up == "CDB_USERS" && con.IsRoot ? srv.Containers.Where(c => c.IsOpen) : new[] { con };
                if (up == "ALL_USERS")
                {
                    b = new B(("USERNAME", S(128)), ("USER_ID", N), ("CREATED", D), ("COMMON", S(3)), ("ORACLE_MAINTAINED", S(1)));
                    foreach (var u in con.Users.Values.OrderBy(u => u.UserId)) b.Add(u.Name, u.UserId, u.Created, u.Common ? "YES" : "NO", u.OracleMaintained ? "Y" : "N");
                    return b.Rs;
                }
                b = new B(("USERNAME", S(128)), ("USER_ID", N), ("ACCOUNT_STATUS", S(32)), ("LOCK_DATE", D), ("EXPIRY_DATE", D), ("DEFAULT_TABLESPACE", S(30)),
                    ("TEMPORARY_TABLESPACE", S(30)), ("CREATED", D), ("PROFILE", S(128)), ("AUTHENTICATION_TYPE", S(8)), ("COMMON", S(3)), ("ORACLE_MAINTAINED", S(1)), ("LAST_LOGIN", DataType.TimestampTz), ("CON_ID", N));
                foreach (var c in cons)
                    foreach (var u in c.Users.Values.Where(u => up != "USER_USERS" || u.Name == user).OrderBy(u => u.UserId))
                        b.Add(u.Name, u.UserId, u.AccountStatus, u.AccountStatus.Contains("LOCKED") ? u.Created : null, null, u.DefaultTablespace, u.TempTablespace, u.Created, u.Profile,
                            u.NoAuthentication ? "NONE" : "PASSWORD", u.Common ? "YES" : "NO", u.OracleMaintained ? "Y" : "N", u.LastLogin != null ? new OraTimestamp(u.LastLogin.Value, TimeSpan.Zero) : null, c.ConId);
                return b.Rs;
            }
            case "DBA_ROLES":
                b = new B(("ROLE", S(128)), ("ROLE_ID", N), ("PASSWORD_REQUIRED", S(8)), ("AUTHENTICATION_TYPE", S(11)), ("COMMON", S(3)), ("ORACLE_MAINTAINED", S(1)));
                foreach (var r in con.Roles.Values.OrderBy(r => r.Name)) b.Add(r.Name, 1000 + Math.Abs(r.Name.GetHashCode() % 1000), "NO", "NONE", r.Common ? "YES" : "NO", r.OracleMaintained ? "Y" : "N");
                return b.Rs;
            case "DBA_SYS_PRIVS": case "USER_SYS_PRIVS": case "ROLE_SYS_PRIVS":
            {
                var cols = up == "ROLE_SYS_PRIVS" ? new[] { ("ROLE", S(128)), ("PRIVILEGE", S(40)), ("ADMIN_OPTION", S(3)), ("COMMON", S(3)) }
                                                  : new[] { (up == "DBA_SYS_PRIVS" ? "GRANTEE" : "USERNAME", S(128)), ("PRIVILEGE", S(40)), ("ADMIN_OPTION", S(3)), ("COMMON", S(3)) };
                b = new B(cols);
                var principals = up == "ROLE_SYS_PRIVS" ? srv.PrincipalsOf(con, user) : null;
                foreach (var g in con.Grants.Where(g => !g.IsRole && g.ObjectName == null && g.Schema == null))
                {
                    if (up == "USER_SYS_PRIVS" && g.Grantee != user && g.Grantee != "PUBLIC") continue;
                    if (up == "ROLE_SYS_PRIVS" && (!con.Roles.ContainsKey(g.Grantee) || !principals.Contains(g.Grantee))) continue;
                    b.Add(g.Grantee, g.Privilege, g.AdminOption ? "YES" : "NO", g.Common ? "YES" : "NO");
                }
                return b.Rs;
            }
            case "DBA_ROLE_PRIVS": case "USER_ROLE_PRIVS": case "ROLE_ROLE_PRIVS":
            {
                b = up == "ROLE_ROLE_PRIVS" ? new B(("ROLE", S(128)), ("GRANTED_ROLE", S(128)), ("ADMIN_OPTION", S(3)), ("COMMON", S(3)))
                    : new B((up == "DBA_ROLE_PRIVS" ? "GRANTEE" : "USERNAME", S(128)), ("GRANTED_ROLE", S(128)), ("ADMIN_OPTION", S(3)), ("DEFAULT_ROLE", S(3)), ("COMMON", S(3)));
                foreach (var g in con.Grants.Where(g => g.IsRole))
                {
                    if (up == "USER_ROLE_PRIVS" && g.Grantee != user) continue;
                    if (up == "ROLE_ROLE_PRIVS") { if (con.Roles.ContainsKey(g.Grantee)) b.Add(g.Grantee, g.Privilege, g.AdminOption ? "YES" : "NO", g.Common ? "YES" : "NO"); continue; }
                    b.Add(g.Grantee, g.Privilege, g.AdminOption ? "YES" : "NO", "YES", g.Common ? "YES" : "NO");
                }
                return b.Rs;
            }
            case "DBA_TAB_PRIVS": case "USER_TAB_PRIVS":
                b = new B(("GRANTEE", S(128)), ("OWNER", S(128)), ("TABLE_NAME", S(128)), ("GRANTOR", S(128)), ("PRIVILEGE", S(40)), ("GRANTABLE", S(3)), ("TYPE", S(24)));
                foreach (var g in con.Grants.Where(g => g.ObjectName != null && (up == "DBA_TAB_PRIVS" || g.Grantee == user || g.Owner == user || g.Grantor == user)))
                    b.Add(g.Grantee, g.Owner, g.ObjectName, g.Grantor, g.Privilege, g.GrantOption ? "YES" : "NO", con.FindUser(g.Owner)?.Objects.GetValueOrDefault(g.ObjectName)?.ObjectType ?? "TABLE");
                return b.Rs;
            case "DBA_SCHEMA_PRIVS": case "USER_SCHEMA_PRIVS":
                b = new B(("GRANTEE", S(128)), ("PRIVILEGE", S(40)), ("SCHEMA", S(128)), ("ADMIN_OPTION", S(3)), ("COMMON", S(3)));
                foreach (var g in con.Grants.Where(g => g.Schema != null && (up == "DBA_SCHEMA_PRIVS" || g.Grantee == user)))
                    b.Add(g.Grantee, g.Privilege, g.Schema, g.AdminOption ? "YES" : "NO", "NO");
                return b.Rs;
            case "SESSION_PRIVS":
            {
                b = new B(("PRIVILEGE", S(40)));
                if (s.UserName == "SYS" || srv.HasRole(con, user, "DBA")) { foreach (var p in SysPrivileges.All.OrderBy(x => x)) b.Add(p); return b.Rs; }
                var principals = srv.PrincipalsOf(con, user);
                foreach (var p in con.Grants.Where(g => !g.IsRole && g.ObjectName == null && g.Schema == null && principals.Contains(g.Grantee)).Select(g => g.Privilege).Distinct().OrderBy(x => x)) b.Add(p);
                return b.Rs;
            }
            case "SESSION_ROLES":
                b = new B(("ROLE", S(128)));
                foreach (var r in srv.PrincipalsOf(con, user).Where(r => con.Roles.ContainsKey(r)).OrderBy(x => x)) b.Add(r);
                return b.Rs;

            // ---------------- オブジェクト ----------------
            case "DBA_TABLES": case "ALL_TABLES": case "USER_TABLES": case "CDB_TABLES":
            {
                var cols = new List<(string, DataType)> { ("TABLE_NAME", S(128)), ("TABLESPACE_NAME", S(30)), ("STATUS", S(8)), ("NUM_ROWS", N), ("BLOCKS", N), ("AVG_ROW_LEN", N),
                    ("LAST_ANALYZED", D), ("TEMPORARY", S(1)), ("ROW_MOVEMENT", S(8)), ("SEGMENT_CREATED", S(3)), ("READ_ONLY", S(3)), ("DROPPED", S(3)) };
                if (pfx != "USER") cols.Insert(0, ("OWNER", S(128)));
                b = new B(cols.ToArray());
                foreach (var u in Users(pfx))
                    foreach (var t in u.Objects.Values.OfType<Table>().Where(CanSee).OrderBy(t => t.Name))
                    {
                        var vals = new List<object> { t.Name, t.Temporary ? null : t.Tablespace, "VALID", t.NumRowsStat < 0 ? null : (object)t.NumRowsStat,
                            t.LastAnalyzed != null ? Math.Max(1, t.Rows.Count / t.RowsPerBlock + 1) : null, t.LastAnalyzed != null ? 38 : null, t.LastAnalyzed,
                            t.Temporary ? "Y" : "N", t.RowMovement ? "ENABLED" : "DISABLED", t.SegmentCreated ? "YES" : "NO", t.ReadOnly ? "YES" : "NO", "NO" };
                        if (pfx != "USER") vals.Insert(0, t.Owner);
                        b.Add(vals.ToArray());
                    }
                return b.Rs;
            }
            case "DBA_TAB_COLUMNS": case "ALL_TAB_COLUMNS": case "USER_TAB_COLUMNS": case "DBA_TAB_COLS": case "USER_TAB_COLS":
            {
                var cols = new List<(string, DataType)> { ("TABLE_NAME", S(128)), ("COLUMN_NAME", S(128)), ("DATA_TYPE", S(128)), ("DATA_LENGTH", N), ("DATA_PRECISION", N),
                    ("DATA_SCALE", N), ("NULLABLE", S(1)), ("COLUMN_ID", N), ("DATA_DEFAULT", DataType.Str(200)), ("HIDDEN_COLUMN", S(3)), ("VIRTUAL_COLUMN", S(3)), ("IDENTITY_COLUMN", S(3)), ("DOMAIN_NAME", S(128)) };
                if (pfx != "USER") cols.Insert(0, ("OWNER", S(128)));
                b = new B(cols.ToArray());
                foreach (var u in Users(pfx))
                    foreach (var o in u.Objects.Values.Where(o => o is Table or View).Where(CanSee).OrderBy(o => o.Name))
                    {
                        IEnumerable<(string Name, DataType T, bool Null, int Id, string Def, bool Inv, bool Virt, bool Ident, string Dom)> cs;
                        if (o is Table t) cs = t.Columns.Select(c => (c.Name, c.Type, c.Nullable, c.ColumnId, c.DefaultText ?? c.VirtualText, c.Invisible, c.Virtual != null, c.Identity, c.Domain));
                        else
                        {
                            ResultSet vr;
                            try { vr = ex.RunQuery(((View)o).Query ?? new SelectQuery(), null); } catch { continue; }
                            var names = ((View)o).ColumnNames ?? vr.Names;
                            cs = names.Select((n, i) => (n, vr.Types[i], true, i + 1, (string)null, false, false, false, (string)null));
                        }
                        foreach (var c in cs)
                        {
                            var vals = new List<object> { o.Name, c.Name, c.T.BaseName(), c.T.DataLength(), c.T.Kind == TypeKind.Number ? c.T.Precision : null,
                                c.T.Kind == TypeKind.Number ? c.T.Scale : null, c.Null ? "Y" : "N", c.Id, c.Def, c.Inv ? "YES" : "NO", c.Virt ? "YES" : "NO", c.Ident ? "YES" : "NO", c.Dom };
                            if (pfx != "USER") vals.Insert(0, o.Owner);
                            b.Add(vals.ToArray());
                        }
                    }
                return b.Rs;
            }
            case "DBA_CONSTRAINTS": case "ALL_CONSTRAINTS": case "USER_CONSTRAINTS":
                b = new B(("OWNER", S(128)), ("CONSTRAINT_NAME", S(128)), ("CONSTRAINT_TYPE", S(1)), ("TABLE_NAME", S(128)), ("SEARCH_CONDITION", S(4000)),
                    ("R_OWNER", S(128)), ("R_CONSTRAINT_NAME", S(128)), ("DELETE_RULE", S(9)), ("STATUS", S(8)), ("VALIDATED", S(13)), ("GENERATED", S(14)), ("INDEX_NAME", S(128)), ("LAST_CHANGE", D));
                foreach (var u in Users(pfx))
                    foreach (var c in u.Constraints.Values.OrderBy(c => c.TableName).ThenBy(c => c.Name))
                        b.Add(c.Owner, c.Name, c.Type, c.TableName, c.CheckText, c.RefOwner, c.RefConstraint, c.Type == "R" ? c.DeleteRule : null,
                            c.Enabled ? "ENABLED" : "DISABLED", c.Enabled ? "VALIDATED" : "NOT VALIDATED", c.Generated ? "GENERATED NAME" : "USER NAME", c.IndexName, c.LastChange);
                return b.Rs;
            case "DBA_CONS_COLUMNS": case "USER_CONS_COLUMNS": case "ALL_CONS_COLUMNS":
                b = new B(("OWNER", S(128)), ("CONSTRAINT_NAME", S(128)), ("TABLE_NAME", S(128)), ("COLUMN_NAME", S(4000)), ("POSITION", N));
                foreach (var u in Users(pfx))
                    foreach (var c in u.Constraints.Values.OrderBy(c => c.Name))
                        for (int i = 0; i < c.Columns.Count; i++) b.Add(c.Owner, c.Name, c.TableName, c.Columns[i], c.Type is "P" or "U" or "R" ? i + 1 : null);
                return b.Rs;
            case "DBA_INDEXES": case "ALL_INDEXES": case "USER_INDEXES":
            {
                var cols = new List<(string, DataType)> { ("INDEX_NAME", S(128)), ("INDEX_TYPE", S(27)), ("TABLE_OWNER", S(128)), ("TABLE_NAME", S(128)), ("UNIQUENESS", S(9)), ("TABLESPACE_NAME", S(30)), ("STATUS", S(8)), ("VISIBILITY", S(9)) };
                if (pfx != "USER") cols.Insert(0, ("OWNER", S(128)));
                b = new B(cols.ToArray());
                foreach (var u in Users(pfx))
                    foreach (var i in u.Indexes.Values.OrderBy(i => i.Name))
                    {
                        var vals = new List<object> { i.Name, i.IndexType, i.TableOwner, i.TableName, i.Unique ? "UNIQUE" : "NONUNIQUE", i.Tablespace, "VALID", "VISIBLE" };
                        if (pfx != "USER") vals.Insert(0, i.Owner);
                        b.Add(vals.ToArray());
                    }
                return b.Rs;
            }
            case "DBA_VECTOR_INDEXES":
                b = new B(("OWNER", S(128)), ("INDEX_NAME", S(128)), ("TABLE_NAME", S(128)), ("INDEX_ORGANIZATION", S(30)), ("DISTANCE", S(20)), ("ACCURACY", N));
                foreach (var u in con.Users.Values) foreach (var i in u.Indexes.Values.Where(i => i.IndexType == "VECTOR")) b.Add(i.Owner, i.Name, i.TableName, i.VectorOrg ?? "INMEMORY NEIGHBOR GRAPH", i.Distance, i.TargetAccuracy ?? 90);
                return b.Rs;
            case "DBA_IND_COLUMNS": case "USER_IND_COLUMNS":
                b = new B(("INDEX_NAME", S(128)), ("TABLE_NAME", S(128)), ("COLUMN_NAME", S(4000)), ("COLUMN_POSITION", N), ("DESCEND", S(4)));
                foreach (var u in Users(pfx))
                    foreach (var i in u.Indexes.Values.OrderBy(i => i.Name))
                        for (int k = 0; k < i.Columns.Count; k++) b.Add(i.Name, i.TableName, i.Columns[k], k + 1, "ASC");
                return b.Rs;
            case "DBA_OBJECTS": case "ALL_OBJECTS": case "USER_OBJECTS":
            {
                var cols = new List<(string, DataType)> { ("OBJECT_NAME", S(128)), ("OBJECT_ID", N), ("DATA_OBJECT_ID", N), ("OBJECT_TYPE", S(23)), ("CREATED", D), ("LAST_DDL_TIME", D), ("STATUS", S(7)), ("TEMPORARY", S(1)), ("GENERATED", S(1)), ("ORACLE_MAINTAINED", S(1)) };
                if (pfx != "USER") cols.Insert(0, ("OWNER", S(128)));
                b = new B(cols.ToArray());
                foreach (var u in Users(pfx))
                {
                    foreach (var o in u.Objects.Values.Where(CanSee).OrderBy(o => o.Name))
                    {
                        var vals = new List<object> { o.Name, o.ObjectId, o is Table t ? t.DataObjectId : null, o.ObjectType, o.Created, o.LastDdl, o.Status, "N", o.Name.StartsWith("ISEQ$$") ? "Y" : "N", u.OracleMaintained ? "Y" : "N" };
                        if (pfx != "USER") vals.Insert(0, o.Owner);
                        b.Add(vals.ToArray());
                    }
                    foreach (var i in u.Indexes.Values.OrderBy(i => i.Name))
                    {
                        var vals = new List<object> { i.Name, i.ObjectId, i.ObjectId, "INDEX", i.Created, i.LastDdl, "VALID", "N", i.ConstraintName != null && i.ConstraintName.StartsWith("SYS_C") ? "Y" : "N", "N" };
                        if (pfx != "USER") vals.Insert(0, i.Owner);
                        b.Add(vals.ToArray());
                    }
                }
                return b.Rs;
            }
            case "TAB": case "CAT":
                b = up == "TAB" ? new B(("TNAME", S(128)), ("TABTYPE", S(13)), ("CLUSTERID", N)) : new B(("TABLE_NAME", S(128)), ("TABLE_TYPE", S(11)));
                foreach (var o in con.FindUser(user)?.Objects.Values.Where(o => o is Table or View || (up == "CAT" && o is Sequence)).OrderBy(o => o.Name) ?? Enumerable.Empty<DbObject>())
                    if (up == "TAB") b.Add(o.Name, o is View ? "VIEW" : "TABLE", null); else b.Add(o.Name, o.ObjectType);
                foreach (var r in con.RecycleBin.Where(r => r.Owner == user && r.Type == "TABLE" && up == "TAB")) b.Add(r.ObjectName, "TABLE", null);
                return b.Rs;
            case "DBA_VIEWS": case "ALL_VIEWS": case "USER_VIEWS":
            {
                var cols = new List<(string, DataType)> { ("VIEW_NAME", S(128)), ("TEXT_LENGTH", N), ("TEXT", DataType.Clob), ("READ_ONLY", S(1)), ("DUALITY_VIEW", S(1)) };
                if (pfx != "USER") cols.Insert(0, ("OWNER", S(128)));
                b = new B(cols.ToArray());
                foreach (var u in Users(pfx))
                    foreach (var v in u.Objects.Values.OfType<View>().Where(CanSee).OrderBy(v => v.Name))
                    {
                        var vals = new List<object> { v.Name, v.QueryText?.Length ?? 0, v.QueryText, v.ReadOnly ? "Y" : "N", v.IsDuality ? "Y" : "N" };
                        if (pfx != "USER") vals.Insert(0, v.Owner);
                        b.Add(vals.ToArray());
                    }
                return b.Rs;
            }
            case "DBA_JSON_DUALITY_VIEWS": case "USER_JSON_DUALITY_VIEWS":
                b = new B(("OWNER", S(128)), ("VIEW_NAME", S(128)), ("ROOT_TABLE_OWNER", S(128)), ("ROOT_TABLE_NAME", S(128)), ("ALLOW_INSERT", S(3)), ("ALLOW_UPDATE", S(3)), ("ALLOW_DELETE", S(3)), ("STATUS", S(7)));
                foreach (var u in Users(pfx))
                    foreach (var v in u.Objects.Values.OfType<View>().Where(v => v.IsDuality))
                        b.Add(v.Owner, v.Name, v.Duality.Schema ?? v.Owner, v.Duality.Table, v.Duality.Tags.Contains("INSERT") ? "YES" : "NO", v.Duality.Tags.Contains("UPDATE") ? "YES" : "NO", v.Duality.Tags.Contains("DELETE") ? "YES" : "NO", "VALID");
                return b.Rs;
            case "DBA_SEQUENCES": case "ALL_SEQUENCES": case "USER_SEQUENCES":
                b = new B(("SEQUENCE_OWNER", S(128)), ("SEQUENCE_NAME", S(128)), ("MIN_VALUE", N), ("MAX_VALUE", N), ("INCREMENT_BY", N), ("CYCLE_FLAG", S(1)), ("ORDER_FLAG", S(1)), ("CACHE_SIZE", N), ("LAST_NUMBER", N));
                foreach (var u in Users(pfx))
                    foreach (var q in u.Objects.Values.OfType<Sequence>().Where(CanSee).OrderBy(q => q.Name))
                        b.Add(q.Owner, q.Name, q.MinValue, q.MaxValue == long.MaxValue ? 9999999999999999999999999999m : q.MaxValue, q.Increment, q.Cycle ? "Y" : "N", q.Order ? "Y" : "N", q.Cache,
                            q.Cache > 0 ? q.NextValue + q.Cache * q.Increment - (q.NextValue - q.Start) % Math.Max(1, q.Cache * Math.Abs(q.Increment)) : q.NextValue);
                return b.Rs;
            case "DBA_SOURCE": case "USER_SOURCE": case "ALL_SOURCE":
                b = new B(("OWNER", S(128)), ("NAME", S(128)), ("TYPE", S(12)), ("LINE", N), ("TEXT", S(4000)));
                foreach (var u in Users(pfx))
                    foreach (var p in u.Objects.Values.OfType<PlsqlUnit>().OrderBy(p => p.Name))
                    {
                        var lines = (p.Source ?? "").Replace("\r", "").Split('\n');
                        for (int i = 0; i < lines.Length; i++) b.Add(p.Owner, p.Name, p.Kind, i + 1, lines[i] + "\n");
                    }
                return b.Rs;
            case "DBA_PROCEDURES": case "USER_PROCEDURES":
                b = new B(("OWNER", S(128)), ("OBJECT_NAME", S(128)), ("OBJECT_TYPE", S(13)), ("AGGREGATE", S(3)), ("DETERMINISTIC", S(3)));
                foreach (var u in Users(pfx)) foreach (var p in u.Objects.Values.OfType<PlsqlUnit>().Where(p => p.Kind != "TRIGGER")) b.Add(p.Owner, p.Name, p.Kind, "NO", "NO");
                return b.Rs;
            case "DBA_TRIGGERS": case "USER_TRIGGERS":
                b = new B(("OWNER", S(128)), ("TRIGGER_NAME", S(128)), ("TRIGGER_TYPE", S(16)), ("TRIGGERING_EVENT", S(246)), ("TABLE_OWNER", S(128)), ("TABLE_NAME", S(128)), ("STATUS", S(8)));
                foreach (var u in Users(pfx))
                    foreach (var p in u.Objects.Values.OfType<PlsqlUnit>().Where(p => p.Kind == "TRIGGER"))
                        b.Add(p.Owner, p.Name, $"{p.Def.TriggerTiming} {(p.Def.ForEachRow ? "EACH ROW" : "STATEMENT")}", string.Join(" OR ", p.Def.TriggerEvents), p.Def.TriggerSchema ?? p.Owner, p.Def.TriggerTable, "ENABLED");
                return b.Rs;
            case "USER_ERRORS": case "DBA_ERRORS":
                b = new B(("NAME", S(128)), ("TYPE", S(12)), ("SEQUENCE", N), ("LINE", N), ("POSITION", N), ("TEXT", S(4000)));
                foreach (var u in Users(pfx))
                    foreach (var p in u.Objects.Values.OfType<PlsqlUnit>().Where(p => p.Errors.Count > 0))
                    {
                        int seq = 1;
                        foreach (var (line, col, text) in p.Errors) b.Add(p.Name, p.Kind, seq++, line, col, text);
                    }
                return b.Rs;
            case "DBA_RECYCLEBIN": case "USER_RECYCLEBIN": case "RECYCLEBIN":
            {
                var cols = new List<(string, DataType)> { ("OBJECT_NAME", S(128)), ("ORIGINAL_NAME", S(128)), ("OPERATION", S(9)), ("TYPE", S(25)), ("TS_NAME", S(30)), ("CREATETIME", S(19)), ("DROPTIME", S(19)), ("DROPSCN", N), ("CAN_UNDROP", S(3)), ("CAN_PURGE", S(3)) };
                if (up == "DBA_RECYCLEBIN") cols.Insert(0, ("OWNER", S(128)));
                b = new B(cols.ToArray());
                foreach (var r in con.RecycleBin.Where(r => up == "DBA_RECYCLEBIN" || r.Owner == user))
                {
                    var vals = new List<object> { r.ObjectName, r.OriginalName, r.Operation, r.Type == "TABLE" ? "TABLE" : "INDEX", r.Tablespace,
                        (r.Object?.Created ?? r.DropTime).ToString("yyyy-MM-dd:HH:mm:ss", CultureInfo.InvariantCulture), r.DropTime.ToString("yyyy-MM-dd:HH:mm:ss", CultureInfo.InvariantCulture), r.DropScn, r.CanUndrop ? "YES" : "NO", "YES" };
                    if (up == "DBA_RECYCLEBIN") vals.Insert(0, r.Owner);
                    b.Add(vals.ToArray());
                }
                return b.Rs;
            }
            case "DBA_SEGMENTS": case "USER_SEGMENTS":
            {
                var cols = new List<(string, DataType)> { ("SEGMENT_NAME", S(128)), ("SEGMENT_TYPE", S(18)), ("TABLESPACE_NAME", S(30)), ("BYTES", N), ("BLOCKS", N), ("EXTENTS", N) };
                if (pfx != "USER") cols.Insert(0, ("OWNER", S(128)));
                b = new B(cols.ToArray());
                foreach (var u in Users(pfx))
                {
                    foreach (var t in u.Objects.Values.OfType<Table>().Where(t => t.SegmentCreated))
                    {
                        long blocks = Math.Max(8, (t.Rows.Count / t.RowsPerBlock + 1 + 7) / 8 * 8);
                        var vals = new List<object> { t.Name, "TABLE", t.Tablespace, blocks * 8192, blocks, Math.Max(1, blocks / 8) };
                        if (pfx != "USER") vals.Insert(0, t.Owner);
                        b.Add(vals.ToArray());
                    }
                    foreach (var i in u.Indexes.Values.Where(i => (u.Objects.GetValueOrDefault(i.TableName) as Table)?.SegmentCreated == true))
                    {
                        var vals = new List<object> { i.Name, "INDEX", i.Tablespace, 65536, 8, 1 };
                        if (pfx != "USER") vals.Insert(0, i.Owner);
                        b.Add(vals.ToArray());
                    }
                }
                foreach (var r in con.RecycleBin.Where(r => r.Type == "TABLE" && (pfx != "USER" || r.Owner == user)))
                {
                    var vals = new List<object> { r.ObjectName, "TABLE", r.Tablespace, 65536, 8, 1 };
                    if (pfx != "USER") vals.Insert(0, r.Owner);
                    b.Add(vals.ToArray());
                }
                return b.Rs;
            }
            case "DBA_TAB_COMMENTS": case "USER_TAB_COMMENTS": case "ALL_TAB_COMMENTS":
                b = new B(("OWNER", S(128)), ("TABLE_NAME", S(128)), ("TABLE_TYPE", S(11)), ("COMMENTS", S(4000)));
                foreach (var u in Users(pfx)) foreach (var t in u.Objects.Values.OfType<Table>().Where(CanSee)) b.Add(t.Owner, t.Name, "TABLE", t.Comment);
                return b.Rs;
            case "DBA_COL_COMMENTS": case "USER_COL_COMMENTS":
                b = new B(("OWNER", S(128)), ("TABLE_NAME", S(128)), ("COLUMN_NAME", S(128)), ("COMMENTS", S(4000)));
                foreach (var u in Users(pfx)) foreach (var t in u.Objects.Values.OfType<Table>()) foreach (var c in t.Columns) b.Add(t.Owner, t.Name, c.Name, c.Comment);
                return b.Rs;
            case "DBA_DOMAINS": case "USER_DOMAINS":
                b = new B(("OWNER", S(128)), ("NAME", S(128)), ("DATA_TYPE", S(128)), ("DATA_LENGTH", N), ("DATA_DEFAULT", S(200)), ("DISPLAY", S(4000)));
                foreach (var u in Users(pfx)) foreach (var d in u.Objects.Values.OfType<Domain>()) b.Add(d.Owner, d.Name, d.Type.BaseName(), d.Type.DataLength(), d.Def.Default?.Text, d.Def.DisplayText);
                return b.Rs;
            case "USER_ANNOTATIONS_USAGE":
                b = new B(("OBJECT_NAME", S(128)), ("OBJECT_TYPE", S(23)), ("COLUMN_NAME", S(128)), ("ANNOTATION_NAME", S(1024)), ("ANNOTATION_VALUE", S(4000)));
                foreach (var o in con.FindUser(user)?.Objects.Values ?? Enumerable.Empty<DbObject>())
                {
                    foreach (var (n, v) in o.Annotations) b.Add(o.Name, o.ObjectType, null, n, v);
                    if (o is Table t)
                        foreach (var c in t.Columns)
                        {
                            foreach (var (n, v) in c.Annotations) b.Add(t.Name, "TABLE", c.Name, n, v);
                            // ドメインのアノテーションは列に引き継がれる
                            if (c.Domain != null && con.FindUser(c.DomainOwner ?? user)?.Objects.GetValueOrDefault(c.Domain) is Domain dm && dm.Def.Annotations != null)
                                foreach (var (n, v) in dm.Def.Annotations) b.Add(t.Name, "TABLE", c.Name, n, v);
                        }
                    if (o is Domain d && d.Def.Annotations != null) foreach (var (n, v) in d.Def.Annotations) b.Add(d.Name, "DOMAIN", null, n, v);
                }
                return b.Rs;
            case "USER_TAB_STATISTICS": case "DBA_TAB_STATISTICS":
                b = new B(("OWNER", S(128)), ("TABLE_NAME", S(128)), ("NUM_ROWS", N), ("BLOCKS", N), ("LAST_ANALYZED", D), ("STALE_STATS", S(3)));
                foreach (var u in Users(pfx)) foreach (var t in u.Objects.Values.OfType<Table>())
                    b.Add(t.Owner, t.Name, t.NumRowsStat < 0 ? null : (object)t.NumRowsStat, t.LastAnalyzed != null ? t.Rows.Count / t.RowsPerBlock + 1 : null, t.LastAnalyzed, t.LastAnalyzed == null ? null : (t.Rows.Count(r => r.Latest?.Values != null) != t.NumRowsStat ? "YES" : "NO"));
                return b.Rs;
            case "USER_MINING_MODELS": case "DBA_MINING_MODELS":
                b = new B(("MODEL_NAME", S(128)), ("MINING_FUNCTION", S(30)), ("ALGORITHM", S(30)), ("CREATION_DATE", D));
                b.Add(ToyEmbedding.ModelName, "EMBEDDING", "ONNX", new DateTime(2026, 7, 20));
                return b.Rs;

            // ---------------- 表領域・ファイル ----------------
            case "DBA_TABLESPACES": case "USER_TABLESPACES":
                b = new B(("TABLESPACE_NAME", S(30)), ("BLOCK_SIZE", N), ("STATUS", S(9)), ("CONTENTS", S(21)), ("LOGGING", S(9)), ("EXTENT_MANAGEMENT", S(10)), ("SEGMENT_SPACE_MANAGEMENT", S(6)), ("BIGFILE", S(3)));
                foreach (var t in con.Tablespaces.Values) b.Add(t.Name, t.BlockSize, t.Status, t.Contents, t.Contents == "TEMPORARY" ? "NOLOGGING" : "LOGGING", "LOCAL", t.Contents == "PERMANENT" ? "AUTO" : "MANUAL", t.Bigfile ? "YES" : "NO");
                return b.Rs;
            case "DBA_DATA_FILES": case "CDB_DATA_FILES":
                b = new B(("FILE_NAME", S(513)), ("FILE_ID", N), ("TABLESPACE_NAME", S(30)), ("BYTES", N), ("BLOCKS", N), ("STATUS", S(9)), ("AUTOEXTENSIBLE", S(3)), ("ONLINE_STATUS", S(7)), ("CON_ID", N));
                foreach (var d in srv.Datafiles.Where(d => !d.Temp && (d.ConId == con.ConId || (up == "CDB_DATA_FILES" && con.IsRoot))))
                    b.Add(d.Name, d.FileNo, d.Tablespace, d.Exists ? d.Bytes : null, d.Exists ? d.Bytes / 8192 : null, "AVAILABLE", d.Autoextend ? "YES" : "NO", d.Status == "OFFLINE" ? "OFFLINE" : d.IsSystemFile ? "SYSTEM" : "ONLINE", d.ConId);
                return b.Rs;
            case "DBA_TEMP_FILES":
                b = new B(("FILE_NAME", S(513)), ("FILE_ID", N), ("TABLESPACE_NAME", S(30)), ("BYTES", N), ("STATUS", S(9)));
                foreach (var d in srv.Datafiles.Where(d => d.Temp && d.ConId == con.ConId)) b.Add(d.Name, d.FileNo, d.Tablespace, d.Bytes, "ONLINE");
                return b.Rs;
            case "DBA_TS_QUOTAS": case "USER_TS_QUOTAS":
                b = new B(("TABLESPACE_NAME", S(30)), ("USERNAME", S(128)), ("BYTES", N), ("MAX_BYTES", N), ("BLOCKS", N), ("MAX_BLOCKS", N));
                foreach (var u in Users(pfx)) foreach (var (ts, q) in u.Quotas)
                {
                    long used = u.Objects.Values.OfType<Table>().Where(t => t.Tablespace == ts && t.SegmentCreated).Sum(t => 65536L);
                    b.Add(ts, u.Name, used, q, used / 8192, q < 0 ? -1 : q / 8192);
                }
                return b.Rs;
            case "DBA_FREE_SPACE":
                b = new B(("TABLESPACE_NAME", S(30)), ("FILE_ID", N), ("BLOCK_ID", N), ("BYTES", N), ("BLOCKS", N));
                foreach (var t in con.Tablespaces.Values.Where(t => t.Contents != "TEMPORARY"))
                    foreach (var f in t.Files) b.Add(t.Name, f.FileNo, 128, Math.Max(0, f.Bytes - 65536L * 4), Math.Max(0, (f.Bytes - 65536L * 4) / 8192));
                return b.Rs;

            // ---------------- その他 ----------------
            case "DICTIONARY": case "DICT":
                b = new B(("TABLE_NAME", S(128)), ("COMMENTS", S(4000)));
                foreach (var n in AllNames.OrderBy(x => x)) b.Add(n, DictComment(n));
                return b.Rs;
            case "PLAN_TABLE":
                return Planner.PlanTable(s);
        }
        return null;
    }

    static int TsNo(string ts) => ts switch { "SYSTEM" => 0, "SYSAUX" => 1, "UNDOTBS1" => 2, "TEMP" => 3, "USERS" => 4, _ => 5 };

    static string Display(Parameter p, string v)
    {
        if (v == null) return null;
        if (!p.IsBytes) return v;
        long b = long.Parse(v, CultureInfo.InvariantCulture);
        if (b == 0) return "0";
        if (b % (1L << 30) == 0) return (b >> 30) + "G";
        if (b % (1L << 20) == 0) return (b >> 20) + "M";
        if (b % (1L << 10) == 0) return (b >> 10) + "K";
        return v;
    }

    public static string ShowParameterValue(Parameter p) => Display(p, p.Value);

    static string DictComment(string n) => n switch
    {
        "V$INSTANCE" => "インスタンスの状態(STARTED/MOUNTED/OPEN)",
        "V$DATABASE" => "データベースの情報(ログ・モード、オープン・モードなど)",
        "V$SESSION" => "セッションの一覧と待機イベント",
        "V$LOCK" => "保持・要求中のロック(TX 行ロック、TM 表ロック)",
        "V$TRANSACTION" => "アクティブなトランザクションと UNDO 使用量",
        "V$LOG" => "オンライン REDO ロググループ",
        "V$DATAFILE" => "データファイル",
        "V$PARAMETER" => "初期化パラメータ(インスタンスで有効な値)",
        "DBA_USERS" => "全ユーザー",
        "USER_TABLES" => "自分の表",
        "RECYCLEBIN" => "自分のごみ箱(DROP した表)",
        _ => null
    };

    public static readonly string[] StatNames =
    {
        "logons cumulative", "user commits", "user rollbacks", "execute count", "parse count (total)", "session logical reads", "db block gets",
        "consistent gets", "physical reads", "db block changes", "redo entries", "redo size", "redo writes", "undo change vector size",
        "consistent gets - examination", "data blocks consistent reads - undo records applied", "table scans (short tables)", "rows processed",
        "sorts (memory)", "DDL statements", "DBWR checkpoints", "redo log switches"
    };
}
