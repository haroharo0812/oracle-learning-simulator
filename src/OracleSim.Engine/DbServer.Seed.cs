namespace OracleSim.Engine;

/// <summary>初期状態(Oracle AI Database 26ai Free 23.26.3 の既定構成を実機から採取して再現)。</summary>
public sealed partial class DbServer
{
    static readonly string[] OracleMaintainedUsers =
    {
        "SYS:0", "AUDSYS:8", "SYSTEM:9", "OUTLN:13", "VECSYS:17", "BAASSYS:18", "GSMADMIN_INTERNAL:26", "GSMUSER:27",
        "GGSHAREDCAP:28", "DIP:29", "REMOTE_SCHEDULER_AGENT:45", "DBSFWUSER:46", "SYS$UMF:59", "DGPDB_INT:66", "DBSNMP:79",
        "APPQOSSYS:80", "GSMCATUSER:86", "GGSYS:87", "XDB:104", "ANONYMOUS:105", "LBACSYS:132", "DVF:134", "DVSYS:1279990",
        "SYSBACKUP:2147483617", "SYSDG:2147483618", "SYSKM:2147483619", "SYSRAC:2147483620", "XS$NULL:2147483638"
    };

    static readonly string[] OracleRoles =
    {
        "ACCHK_READ", "ADM_PARALLEL_EXECUTE_TASK", "APPLICATION_TRACE_VIEWER", "AQ_ADMINISTRATOR_ROLE", "AQ_USER_ROLE", "AUDIT_ADMIN",
        "AUDIT_VIEWER", "CAPTURE_ADMIN", "CDB_DBA", "CONNECT", "DATAPUMP_EXP_FULL_DATABASE", "DATAPUMP_IMP_FULL_DATABASE", "DBA",
        "DB_DEVELOPER_ROLE", "EXECUTE_CATALOG_ROLE", "EXP_FULL_DATABASE", "GATHER_SYSTEM_STATISTICS", "GRAPH_ADMINISTRATOR",
        "GRAPH_DEVELOPER", "GRAPH_USER", "IMP_FULL_DATABASE", "PDB_DBA", "RECOVERY_CATALOG_OWNER", "RESOURCE", "SCHEDULER_ADMIN",
        "SELECT_CATALOG_ROLE", "SQL_FIREWALL_ADMIN", "SQL_FIREWALL_VIEWER", "XS_CONNECT"
    };

    static readonly Dictionary<string, string[]> RoleSysPrivs = new()
    {
        ["CONNECT"] = new[] { "CREATE SESSION", "SET CONTAINER" },
        ["RESOURCE"] = new[] { "CREATE ANALYTIC VIEW", "CREATE ATTRIBUTE DIMENSION", "CREATE CLUSTER", "CREATE HIERARCHY", "CREATE INDEXTYPE",
            "CREATE MATERIALIZED VIEW", "CREATE OPERATOR", "CREATE PROCEDURE", "CREATE PROPERTY GRAPH", "CREATE SEQUENCE", "CREATE SYNONYM",
            "CREATE TABLE", "CREATE TRIGGER", "CREATE TYPE", "CREATE VIEW" },
        ["DB_DEVELOPER_ROLE"] = new[] { "CREATE ASSERTION", "CREATE CUBE", "CREATE CUBE BUILD PROCESS", "CREATE CUBE DIMENSION", "CREATE DIMENSION",
            "CREATE DOMAIN", "CREATE JOB", "CREATE MINING MODEL", "CREATE MLE", "CREATE SESSION", "DEBUG CONNECT SESSION", "EXECUTE DYNAMIC MLE",
            "FORCE TRANSACTION", "ON COMMIT REFRESH" },
        ["PDB_DBA"] = new[] { "CREATE PLUGGABLE DATABASE", "CREATE SESSION" },
    };

    void InitParameters()
    {
        void P(string name, string type, string value, bool sysMod = true, bool sesMod = false, string desc = null, bool bytes = false)
        {
            Parameters[name] = new Parameter
            {
                Name = name, Type = type, Value = value, SpfileValue = value, DefaultValue = value, SysModifiable = sysMod,
                SesModifiable = sesMod, Description = desc, IsBytes = bytes, PdbModifiable = sesMod
            };
        }
        P("processes", "integer", "200", false, desc: "user processes");
        P("sessions", "integer", "322", false, desc: "user and system sessions");
        P("cpu_count", "integer", "2", desc: "number of CPUs for this instance");
        P("sga_max_size", "big integer", "1610612736", false, desc: "max total SGA size", bytes: true);
        P("sga_target", "big integer", "1610612736", desc: "Target size of SGA", bytes: true);
        P("sga_min_size", "big integer", "0", desc: "Minimum, guaranteed size of PDB's SGA", bytes: true);
        P("pga_aggregate_target", "big integer", "536870912", desc: "Target size for the aggregate PGA memory consumed by the instance", bytes: true);
        P("pga_aggregate_limit", "big integer", "2147483648", desc: "limit of aggregate PGA memory for the instance or PDB", bytes: true);
        P("memory_target", "big integer", "0", false, desc: "Target size of Oracle SGA and PGA memory", bytes: true);
        P("memory_max_target", "big integer", "0", false, desc: "Max size for Memory Target", bytes: true);
        P("memory_size", "big integer", "0", false, desc: "Total memory size for the instance (SGA+PGA)", bytes: true);
        P("shared_pool_size", "big integer", "0", desc: "size in bytes of shared pool", bytes: true);
        P("db_cache_size", "big integer", "0", desc: "Size of DEFAULT buffer pool for standard block size buffers", bytes: true);
        P("large_pool_size", "big integer", "0", desc: "size in bytes of large pool", bytes: true);
        P("java_pool_size", "big integer", "0", desc: "size in bytes of java pool", bytes: true);
        P("vector_memory_size", "big integer", "0", desc: "Size of Vector Memory Pool (HNSW indexes)", bytes: true);
        P("inmemory_size", "big integer", "0", false, desc: "size in bytes of in-memory area", bytes: true);
        P("log_buffer", "big integer", "4530176", false, desc: "redo circular buffer size", bytes: true);
        P("lock_sga", "boolean", "FALSE", false, desc: "Lock entire SGA in physical memory");
        P("pre_page_sga", "boolean", "TRUE", false, desc: "pre-page sga for process");
        P("allow_group_access_to_sga", "boolean", "FALSE", false, desc: "Allow read access for SGA to users of Oracle owner group");
        P("db_block_size", "integer", "8192", false, desc: "Size of database block in bytes");
        P("db_name", "string", "FREE", false, desc: "database name specified in CREATE DATABASE");
        P("db_unique_name", "string", "FREE", false, desc: "Database Unique Name");
        P("db_domain", "string", "", false, desc: "directory part of global database name stored with CREATE DATABASE");
        P("instance_name", "string", "FREE", false, desc: "instance name supported by the instance");
        P("service_names", "string", "FREE", desc: "service names supported by the instance");
        P("control_files", "string", $"{OraData}/control01.ctl, {OraData}/control02.ctl", false, desc: "control file names list");
        P("compatible", "string", "23.6.0", false, desc: "Database will be completely compatible with this software version");
        P("undo_management", "string", "AUTO", false, desc: "instance runs in SMU mode if TRUE, else in RBU mode");
        P("undo_tablespace", "string", "UNDOTBS1", desc: "use/switch undo tablespace");
        P("undo_retention", "integer", "900", desc: "undo retention in seconds");
        P("open_cursors", "integer", "300", desc: "max # cursors per session");
        P("db_files", "integer", "200", false, desc: "max allowable # db files");
        P("db_recovery_file_dest", "string", "", desc: "default database recovery file location");
        P("db_recovery_file_dest_size", "big integer", "0", desc: "database recovery files size limit", bytes: true);
        P("db_create_file_dest", "string", "", sesMod: true, desc: "default database location");
        P("log_archive_dest_1", "string", "", desc: "archival destination #1 text string");
        P("log_archive_format", "string", "%t_%s_%r.dbf", false, desc: "archival destination format");
        P("log_checkpoint_timeout", "integer", "1800", desc: "Maximum time interval between checkpoints in seconds");
        P("fast_start_mttr_target", "integer", "0", desc: "MTTR target in seconds");
        P("db_flashback_retention_target", "integer", "1440", desc: "Maximum Flashback Database log retention time in minutes.");
        P("nls_language", "string", "AMERICAN", sesMod: true, desc: "NLS language name");
        P("nls_territory", "string", "AMERICA", sesMod: true, desc: "NLS territory name");
        P("nls_date_format", "string", "DD-MON-RR", sesMod: true, desc: "NLS Oracle date format");
        P("recyclebin", "string", "on", sesMod: true, desc: "recyclebin processing");
        P("audit_trail", "string", "NONE", false, desc: "enable system auditing");
        P("diagnostic_dest", "string", "/opt/oracle", desc: "diagnostic base directory");
        P("enable_pluggable_database", "boolean", "TRUE", false, desc: "Enable Pluggable Database");
        P("max_pdbs", "integer", "16", desc: "max number of pdbs allowed in CDB or Application ROOT");
        P("common_user_prefix", "string", "C##", false, desc: "Enforce restriction on a prefix of a Common User/Role/Profile name");
        P("max_string_size", "string", "STANDARD", false, desc: "controls maximum size of VARCHAR2, NVARCHAR2, and RAW types in SQL");
        P("max_columns", "string", "STANDARD", false, desc: "maximum number of columns allowed in table or view");
        P("job_queue_processes", "integer", "1", desc: "maximum number of job queue slave processes");
        P("spfile", "string", $"{OraHome}/dbs/spfileFREE.ora", false, desc: "server parameter file");
        P("optimizer_mode", "string", "ALL_ROWS", sesMod: true, desc: "optimizer mode");
        P("statistics_level", "string", "TYPICAL", sesMod: true, desc: "statistics level");
        P("remote_login_passwordfile", "string", "EXCLUSIVE", false, desc: "password file usage parameter");
        P("local_listener", "string", "", desc: "local listener");
        P("cursor_sharing", "string", "EXACT", sesMod: true, desc: "cursor sharing mode");
        P("global_names", "boolean", "FALSE", sesMod: true, desc: "enforce that database links have same name as remote database");
        P("heat_map", "string", "OFF", sesMod: true, desc: "ILM Heatmap Tracking");
        P("true_cache", "boolean", "FALSE", false, desc: "Enable True Cache");
        P("resource_manager_plan", "string", "", desc: "resource mgr top plan");
        P("sql_trace", "boolean", "FALSE", sesMod: true, desc: "enable SQL trace");
        P("ddl_lock_timeout", "integer", "0", sesMod: true, desc: "timeout to restrict the time that ddls wait for dml lock");
        P("deferred_segment_creation", "boolean", "TRUE", sesMod: true, desc: "defer segment creation to first insert");
        P("db_writer_processes", "integer", "1", false, desc: "number of background database writer processes to start");
        P("result_cache_max_size", "big integer", "8060928", desc: "maximum amount of memory to be used by the cache", bytes: true);
    }

    void InitPhysical()
    {
        ControlFiles.Add(new ControlFile { Name = $"{OraData}/control01.ctl" });
        ControlFiles.Add(new ControlFile { Name = $"{OraData}/control02.ctl" });
        const long MB = 1024 * 1024;
        void F(int no, int con, string path, string ts, double mb, bool temp = false) =>
            Datafiles.Add(new Datafile { FileNo = no, ConId = con, Name = path, Tablespace = ts, Bytes = (long)(mb * MB), Status = ts == "SYSTEM" ? "SYSTEM" : "ONLINE", Temp = temp, CheckpointScn = Scn });
        F(1, 1, $"{OraData}/system01.dbf", "SYSTEM", 1121976320 / 1048576.0);
        F(2, 2, $"{OraData}/pdbseed/system01.dbf", "SYSTEM", 290);
        F(3, 1, $"{OraData}/sysaux01.dbf", "SYSAUX", 610);
        F(4, 2, $"{OraData}/pdbseed/sysaux01.dbf", "SYSAUX", 400);
        F(7, 1, $"{OraData}/users01.dbf", "USERS", 7);
        F(9, 2, $"{OraData}/pdbseed/undotbs01.dbf", "UNDOTBS1", 100);
        F(11, 1, $"{OraData}/undotbs01.dbf", "UNDOTBS1", 35);
        F(16, 3, $"{OraData}/FREEPDB1/system01.dbf", "SYSTEM", 290);
        F(17, 3, $"{OraData}/FREEPDB1/sysaux01.dbf", "SYSAUX", 400);
        F(18, 3, $"{OraData}/FREEPDB1/undotbs01.dbf", "UNDOTBS1", 100);
        F(19, 3, $"{OraData}/FREEPDB1/users01.dbf", "USERS", 1);
        // 一時ファイル
        F(1, 1, $"{OraData}/temp01.dbf", "TEMP", 20, true);
        F(2, 2, $"{OraData}/pdbseed/temp01.dbf", "TEMP", 20, true);
        F(3, 3, $"{OraData}/FREEPDB1/temp01.dbf", "TEMP", 20, true);

        for (int g = 1; g <= 3; g++)
        {
            RedoGroups.Add(new RedoGroup
            {
                Group = g,
                Sequence = 10 + g,
                Member = $"{OraData}/redo0{g}.log",
                Status = g == 3 ? "CURRENT" : "INACTIVE",
                Archived = false,
                FirstChange = Scn - (3 - g) * 50000,
                FirstTime = Now().AddHours(-(3 - g) * 5),
                Used = g == 3 ? 12 * MB : 200 * MB
            });
        }
        CheckpointScn = Scn;
        CheckpointTime = Now();
        ScnTimes.Add((Scn - 100000, Now().AddDays(-2)));
        ScnTimes.Add((Scn, Now()));
    }

    void InitContainers()
    {
        var created = new DateTime(2026, 7, 20, 3, 14, 0);
        var root = new Container { ConId = 1, Name = "CDB$ROOT", Dbid = Dbid, Guid = "5A4CA2C5A9F80CC4E0639A00010A0C4B", Created = created };
        var seed = new Container { ConId = 2, Name = "PDB$SEED", Dbid = 2224641703, Guid = "55E26E818ABB346CE063499B5E643C8D", Created = created };
        var pdb = new Container { ConId = 3, Name = "FREEPDB1", Dbid = 3196615066, Guid = "5A4CCA671C570CC3E0639700010A4A8C", Created = created.AddMinutes(6) };
        Containers.Add(root); Containers.Add(seed); Containers.Add(pdb);
        foreach (var c in Containers) SeedDictionary(c, created);

        // CDB$ROOT 固有の共通ユーザー
        AddUser(root, "GSMROOTUSER", null, 30, created, maintained: true, locked: true);
        AddUser(root, "OPS$ORACLE", null, 136, created, maintained: false, locked: false, noAuth: true);
        // FREEPDB1 の PDB 管理者(作成時の ADMIN USER)
        var pdbadmin = AddUser(pdb, "PDBADMIN", "OraLab2026", 135, created.AddMinutes(6), maintained: false, locked: false);
        pdb.Grants.Add(new Grant { Grantee = "PDBADMIN", Privilege = "PDB_DBA", IsRole = true, AdminOption = true, Grantor = "SYS" });
        pdb.SavedState = true; // FREEPDB1 は起動時に自動で OPEN される(SAVE STATE 済み)
        SeedScott(pdb, created.AddMinutes(10));
    }

    User AddUser(Container c, string name, string password, int id, DateTime created, bool maintained, bool locked, bool noAuth = false)
    {
        var u = new User
        {
            Name = name, Password = password, UserId = id, Created = created, OracleMaintained = maintained,
            AccountStatus = locked ? "LOCKED" : "OPEN", Common = maintained, NoAuthentication = noAuth || (maintained && name != "SYS" && name != "SYSTEM"),
            DefaultTablespace = name is "SYS" or "SYSTEM" or "AUDSYS" or "OUTLN" ? "SYSTEM" : (maintained ? "SYSAUX" : "USERS")
        };
        c.Users[name] = u;
        return u;
    }

    void SeedDictionary(Container c, DateTime created)
    {
        foreach (var spec in OracleMaintainedUsers)
        {
            var parts = spec.Split(':');
            var name = parts[0];
            bool open = name is "SYS" or "SYSTEM" or "SYSRAC";
            var u = AddUser(c, name, name is "SYS" or "SYSTEM" ? "OraLab2026" : null, int.Parse(parts[1]), created, true, !open);
        }
        foreach (var r in OracleRoles) c.Roles[r] = new Role { Name = r, Common = true, OracleMaintained = true };
        foreach (var (role, privs) in RoleSysPrivs)
            foreach (var p in privs) c.Grants.Add(new Grant { Grantee = role, Privilege = p, Grantor = "SYS", Common = true });
        c.Grants.Add(new Grant { Grantee = "DB_DEVELOPER_ROLE", Privilege = "RESOURCE", IsRole = true, Grantor = "SYS", Common = true });
        c.Grants.Add(new Grant { Grantee = "SYSTEM", Privilege = "DBA", IsRole = true, AdminOption = true, Grantor = "SYS", Common = true });
        c.Grants.Add(new Grant { Grantee = "DBA", Privilege = "SELECT_CATALOG_ROLE", IsRole = true, Grantor = "SYS", Common = true });
        c.Grants.Add(new Grant { Grantee = "DBA", Privilege = "EXECUTE_CATALOG_ROLE", IsRole = true, Grantor = "SYS", Common = true });
        c.Grants.Add(new Grant { Grantee = "DBA", Privilege = "SCHEDULER_ADMIN", IsRole = true, Grantor = "SYS", Common = true });
        c.Grants.Add(new Grant { Grantee = "DBA", Privilege = "DATAPUMP_EXP_FULL_DATABASE", IsRole = true, Grantor = "SYS", Common = true });
        c.Grants.Add(new Grant { Grantee = "DBA", Privilege = "DATAPUMP_IMP_FULL_DATABASE", IsRole = true, Grantor = "SYS", Common = true });

        void TS(string name, string contents) =>
            c.Tablespaces[name] = new Tablespace { Name = name, Contents = contents, Files = Datafiles.Where(d => d.ConId == c.ConId && d.Tablespace == name).ToList() };
        TS("SYSTEM", "PERMANENT");
        TS("SYSAUX", "PERMANENT");
        TS("UNDOTBS1", "UNDO");
        TS("TEMP", "TEMPORARY");
        c.Tablespaces["TEMP"].Bigfile = false;
        TS("USERS", "PERMANENT");
        c.OpenMode = c.IsSeed ? "READ ONLY" : "READ WRITE";
    }

    /// <summary>学習用サンプルスキーマ SCOTT(EMP/DEPT/SALGRADE/BONUS)。</summary>
    void SeedScott(Container pdb, DateTime created)
    {
        var u = AddUser(pdb, "SCOTT", "tiger", 137, created, maintained: false, locked: false);
        u.Quotas["USERS"] = -1;
        pdb.Grants.Add(new Grant { Grantee = "SCOTT", Privilege = "DB_DEVELOPER_ROLE", IsRole = true, Grantor = "SYS" });

        var dept = NewTable(pdb, "SCOTT", "DEPT", created,
            ("DEPTNO", new DataType { Kind = TypeKind.Number, Precision = 2, Scale = 0 }, false),
            ("DNAME", DataType.Str(14), true),
            ("LOC", DataType.Str(13), true));
        AddPk(pdb, dept, "PK_DEPT", "DEPTNO");
        var emp = NewTable(pdb, "SCOTT", "EMP", created,
            ("EMPNO", new DataType { Kind = TypeKind.Number, Precision = 4, Scale = 0 }, false),
            ("ENAME", DataType.Str(10), true),
            ("JOB", DataType.Str(9), true),
            ("MGR", new DataType { Kind = TypeKind.Number, Precision = 4, Scale = 0 }, true),
            ("HIREDATE", DataType.Date, true),
            ("SAL", new DataType { Kind = TypeKind.Number, Precision = 7, Scale = 2 }, true),
            ("COMM", new DataType { Kind = TypeKind.Number, Precision = 7, Scale = 2 }, true),
            ("DEPTNO", new DataType { Kind = TypeKind.Number, Precision = 2, Scale = 0 }, true));
        AddPk(pdb, emp, "PK_EMP", "EMPNO");
        var fk = new Constraint { Owner = "SCOTT", Name = "FK_DEPTNO", TableName = "EMP", Type = "R", Columns = { "DEPTNO" }, RefOwner = "SCOTT", RefConstraint = "PK_DEPT", RefTable = "DEPT", LastChange = created };
        pdb.Users["SCOTT"].Constraints[fk.Name] = fk;
        var salgrade = NewTable(pdb, "SCOTT", "SALGRADE", created,
            ("GRADE", DataType.Number, true), ("LOSAL", DataType.Number, true), ("HISAL", DataType.Number, true));
        NewTable(pdb, "SCOTT", "BONUS", created,
            ("ENAME", DataType.Str(10), true), ("JOB", DataType.Str(9), true), ("SAL", DataType.Number, true), ("COMM", DataType.Number, true));

        long scn = Scn - 90000;
        void Ins(Table t, params object[] vals)
        {
            var r = new Row { Id = t.NextRowId++ };
            r.Block = (int)((r.Id - 1) / t.RowsPerBlock);
            r.Versions.Add(new RowVersion { Scn = scn, Values = vals.Select(v => v is int i ? (object)(decimal)i : v is double d ? (object)(decimal)d : v).ToArray() });
            t.Rows.Add(r);
            t.SegmentCreated = true;
        }
        Ins(dept, 10, "ACCOUNTING", "NEW YORK");
        Ins(dept, 20, "RESEARCH", "DALLAS");
        Ins(dept, 30, "SALES", "CHICAGO");
        Ins(dept, 40, "OPERATIONS", "BOSTON");
        DateTime D(int y, int m, int d) => new(y, m, d);
        Ins(emp, 7369, "SMITH", "CLERK", 7902, D(1980, 12, 17), 800, null, 20);
        Ins(emp, 7499, "ALLEN", "SALESMAN", 7698, D(1981, 2, 20), 1600, 300, 30);
        Ins(emp, 7521, "WARD", "SALESMAN", 7698, D(1981, 2, 22), 1250, 500, 30);
        Ins(emp, 7566, "JONES", "MANAGER", 7839, D(1981, 4, 2), 2975, null, 20);
        Ins(emp, 7654, "MARTIN", "SALESMAN", 7698, D(1981, 9, 28), 1250, 1400, 30);
        Ins(emp, 7698, "BLAKE", "MANAGER", 7839, D(1981, 5, 1), 2850, null, 30);
        Ins(emp, 7782, "CLARK", "MANAGER", 7839, D(1981, 6, 9), 2450, null, 10);
        Ins(emp, 7788, "SCOTT", "ANALYST", 7566, D(1987, 4, 19), 3000, null, 20);
        Ins(emp, 7839, "KING", "PRESIDENT", null, D(1981, 11, 17), 5000, null, 10);
        Ins(emp, 7844, "TURNER", "SALESMAN", 7698, D(1981, 9, 8), 1500, 0, 30);
        Ins(emp, 7876, "ADAMS", "CLERK", 7788, D(1987, 5, 23), 1100, null, 20);
        Ins(emp, 7900, "JAMES", "CLERK", 7698, D(1981, 12, 3), 950, null, 30);
        Ins(emp, 7902, "FORD", "ANALYST", 7566, D(1981, 12, 3), 3000, null, 20);
        Ins(emp, 7934, "MILLER", "CLERK", 7782, D(1982, 1, 23), 1300, null, 10);
        Ins(salgrade, 1, 700, 1200);
        Ins(salgrade, 2, 1201, 1400);
        Ins(salgrade, 3, 1401, 2000);
        Ins(salgrade, 4, 2001, 3000);
        Ins(salgrade, 5, 3001, 9999);
    }

    Table NewTable(Container c, string owner, string name, DateTime created, params (string Name, DataType Type, bool Nullable)[] cols)
    {
        var t = new Table { Owner = owner, Name = name, ObjectId = c.NextObjectId++, Created = created, LastDdl = created, Container = c, Tablespace = "USERS" };
        t.DataObjectId = t.ObjectId;
        int i = 1;
        foreach (var (n, ty, nl) in cols) t.Columns.Add(new Column { Name = n, Type = ty, Nullable = nl, ColumnId = i++ });
        c.Users[owner].Objects[name] = t;
        return t;
    }

    void AddPk(Container c, Table t, string name, params string[] cols)
    {
        var con = new Constraint { Owner = t.Owner, Name = name, TableName = t.Name, Type = "P", Columns = cols.ToList(), IndexName = name, LastChange = t.Created };
        c.Users[t.Owner].Constraints[name] = con;
        c.Users[t.Owner].Indexes[name] = new Index
        {
            Owner = t.Owner, Name = name, ObjectId = c.NextObjectId++, TableOwner = t.Owner, TableName = t.Name, Columns = cols.ToList(),
            Unique = true, ConstraintName = name, Created = t.Created, LastDdl = t.Created
        };
        foreach (var col in cols) t.FindColumn(col).Nullable = false;
    }
}
