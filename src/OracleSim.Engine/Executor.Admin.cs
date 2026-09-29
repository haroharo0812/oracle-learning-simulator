using System.Globalization;

namespace OracleSim.Engine;

/// <summary>管理系の文(ユーザー・権限・セッション/システム/データベース・PDB・表領域)。</summary>
public sealed partial class Executor
{
    // ===================== ユーザー・ロール =====================
    string ExecCreateUser(CreateUserStmt st)
    {
        if (st.IsRole)
        {
            RequirePriv("CREATE ROLE");
            if (Con.Roles.ContainsKey(st.Name) || Con.Users.ContainsKey(st.Name))
            {
                if (st.IfNotExists) return "Role created.";
                throw Ora.E(1921, $"role name '{st.Name}' conflicts with another user or role name");
            }
            CheckCommonName(st.Name, true);
            Con.Roles[st.Name] = new Role { Name = st.Name, Common = Con.IsRoot };
            Con.Grants.Add(new Grant { Grantee = Session.UserName, Privilege = st.Name, IsRole = true, AdminOption = true, Grantor = Session.UserName });
            return "Role created.";
        }
        if (st.IsAlter) return AlterUser(st);
        RequirePriv("CREATE USER");
        if (Con.Users.ContainsKey(st.Name) || Con.Roles.ContainsKey(st.Name))
        {
            if (st.IfNotExists) return "User created.";
            throw Ora.E(1920, $"user name '{st.Name}' conflicts with another user or role name");
        }
        CheckCommonName(st.Name, false);
        if (st.Password == null && !st.NoAuthentication) throw Ora.MissingKeyword();
        var dts = st.DefaultTablespace ?? Con.DefaultTablespace;
        if (!Con.Tablespaces.ContainsKey(dts)) throw Ora.E(959, $"tablespace '{dts}' does not exist");
        var u = new User
        {
            Name = st.Name, Password = st.Password, NoAuthentication = st.NoAuthentication, UserId = 140 + Con.Users.Count(x => !x.Value.OracleMaintained) + Con.ConId * 3,
            Created = Server.Now(), DefaultTablespace = dts, TempTablespace = st.TempTablespace ?? "TEMP",
            AccountStatus = st.Lock == true ? "LOCKED" : st.ExpirePassword ? "EXPIRED" : "OPEN", Common = Con.IsRoot, Profile = st.Profile ?? "DEFAULT"
        };
        foreach (var (ts, bytes) in st.Quotas)
        {
            if (!Con.Tablespaces.ContainsKey(ts)) throw Ora.E(959, $"tablespace '{ts}' does not exist");
            u.Quotas[ts] = bytes ?? -1;
        }
        Con.Users[u.Name] = u;
        if (Con.IsRoot)
        {
            // 共通ユーザーはすべての PDB に作られる
            foreach (var pdb in Server.Containers.Where(c => !c.IsRoot))
                if (!pdb.Users.ContainsKey(u.Name))
                    pdb.Users[u.Name] = new User { Name = u.Name, Password = u.Password, UserId = u.UserId, Created = u.Created, Common = true, DefaultTablespace = "USERS" };
        }
        Server.Emit("DDL", "SERVER", $"ユーザー {u.Name} を作成({(Con.IsRoot ? "共通ユーザー: 全コンテナに存在" : "ローカル・ユーザー: PDB " + Con.Name + " だけに存在")})。まだ接続権限(CREATE SESSION)はない", Session);
        return "User created.";
    }

    void CheckCommonName(string name, bool role)
    {
        var prefix = Server.Param("common_user_prefix") ?? "C##";
        if (Con.IsRoot && !Session.Server.RelaxCommonPrefix && prefix.Length > 0 && !name.StartsWith(prefix))
            throw Ora.E(65096, $"common user or role name must start with prefix {prefix}");
        if (!Con.IsRoot && prefix.Length > 0 && name.StartsWith(prefix))
            throw Ora.E(65094, "invalid local user or role name");
    }

    string AlterUser(CreateUserStmt st)
    {
        var u = Con.FindUser(st.Name) ?? throw Ora.UserNotExist(st.Name);
        bool self = u.Name == Session.UserName;
        bool onlyPassword = st.Password != null && st.Lock == null && st.Quotas.Count == 0 && st.DefaultTablespace == null && !st.ExpirePassword;
        if (!(self && onlyPassword)) RequirePriv("ALTER USER");
        if (st.Password != null) { u.Password = st.Password; if (u.AccountStatus.Contains("EXPIRED")) u.AccountStatus = u.AccountStatus.Contains("LOCKED") ? "LOCKED" : "OPEN"; }
        if (st.NoAuthentication) u.NoAuthentication = true;
        if (st.Lock == true) u.AccountStatus = u.AccountStatus.Contains("EXPIRED") ? "EXPIRED & LOCKED" : "LOCKED";
        if (st.Lock == false) u.AccountStatus = u.AccountStatus.Contains("EXPIRED") ? "EXPIRED" : "OPEN";
        if (st.ExpirePassword) u.AccountStatus = u.AccountStatus.Contains("LOCKED") ? "EXPIRED & LOCKED" : "EXPIRED";
        if (st.DefaultTablespace != null)
        {
            if (!Con.Tablespaces.ContainsKey(st.DefaultTablespace)) throw Ora.E(959, $"tablespace '{st.DefaultTablespace}' does not exist");
            u.DefaultTablespace = st.DefaultTablespace;
        }
        foreach (var (ts, bytes) in st.Quotas)
        {
            if (!Con.Tablespaces.ContainsKey(ts)) throw Ora.E(959, $"tablespace '{ts}' does not exist");
            u.Quotas[ts] = bytes ?? -1;
        }
        return "User altered.";
    }

    // ===================== GRANT / REVOKE =====================
    static readonly HashSet<string> ObjectPrivs = new() { "SELECT", "INSERT", "UPDATE", "DELETE", "ALTER", "INDEX", "REFERENCES", "EXECUTE", "READ", "ALL", "DEBUG", "FLASHBACK" };

    string ExecGrant(GrantStmt st)
    {
        foreach (var g in st.Grantees)
            if (g != "PUBLIC" && !Con.Users.ContainsKey(g) && !Con.Roles.ContainsKey(g))
                throw Ora.E(1917, $"user or role '{g}' does not exist");
        if (st.OnObject != null)
        {
            var owner = st.OnSchema ?? Session.CurrentSchema;
            var obj = Con.FindUser(owner)?.Objects.GetValueOrDefault(st.OnObject) ?? throw Ora.TableNotExist(owner, st.OnObject);
            foreach (var p in st.Privileges)
            {
                if (!ObjectPrivs.Contains(p)) throw Ora.E(990, "missing or invalid privilege");
                bool canGrant = obj.Owner == Session.UserName || Session.UserName == "SYS" || Server.HasSysPriv(Con, Session.UserName, "GRANT ANY OBJECT PRIVILEGE")
                                || Con.Grants.Any(x => x.Grantee == Session.UserName && x.ObjectName == obj.Name && x.Owner == obj.Owner && x.Privilege == p && x.GrantOption);
                if (!canGrant) throw Ora.InsufficientPrivileges();
                foreach (var gr in st.Grantees)
                {
                    if (st.Revoke)
                    {
                        int n = Con.Grants.RemoveAll(x => x.Grantee == gr && x.Owner == obj.Owner && x.ObjectName == obj.Name && (x.Privilege == p || p == "ALL"));
                        if (n == 0) throw Ora.E(1927, "cannot REVOKE privileges you did not grant");
                    }
                    else if (!Con.Grants.Any(x => x.Grantee == gr && x.Owner == obj.Owner && x.ObjectName == obj.Name && x.Privilege == p))
                        Con.Grants.Add(new Grant { Grantee = gr, Privilege = p, Owner = obj.Owner, ObjectName = obj.Name, GrantOption = st.WithGrant, Grantor = Session.UserName });
                }
            }
            return st.Revoke ? "Revoke succeeded." : "Grant succeeded.";
        }
        if (st.OnSchemaGrant)
        {
            // 23ai: スキーマ権限 GRANT SELECT ANY TABLE ON SCHEMA hr TO u
            var schema = Con.FindUser(st.OnSchema) ?? throw Ora.UserNotExist(st.OnSchema);
            if (schema.Name != Session.UserName) RequirePriv("GRANT ANY SCHEMA PRIVILEGE");
            foreach (var p in st.Privileges)
                foreach (var gr in st.Grantees)
                {
                    if (st.Revoke) Con.Grants.RemoveAll(x => x.Grantee == gr && x.Schema == schema.Name && x.Privilege == p);
                    else Con.Grants.Add(new Grant { Grantee = gr, Privilege = p, Schema = schema.Name, AdminOption = st.WithAdmin, Grantor = Session.UserName });
                }
            Server.Emit("DDL", "SERVER", $"スキーマ権限(23ai): {string.Join(", ", st.Privileges)} ON SCHEMA {schema.Name} を {string.Join(", ", st.Grantees)} に{(st.Revoke ? "取り消し" : "付与")}。今後 {schema.Name} に作られる表にも自動的に有効", Session);
            return st.Revoke ? "Revoke succeeded." : "Grant succeeded.";
        }
        foreach (var p in st.Privileges)
        {
            bool isRole = Con.Roles.ContainsKey(p);
            if (!isRole && !SysPrivileges.All.Contains(p))
            {
                if (ObjectPrivs.Contains(p)) throw Ora.E(990, "missing or invalid privilege");
                throw Ora.E(1919, $"role '{p}' does not exist");
            }
            if (isRole)
            {
                bool admin = Session.UserName == "SYS" || Server.HasSysPriv(Con, Session.UserName, "GRANT ANY ROLE") || Con.Grants.Any(x => x.Grantee == Session.UserName && x.Privilege == p && x.AdminOption);
                if (!admin) throw Ora.E(1932, $"ADMIN option not granted for role '{p}'");
            }
            else
            {
                bool admin = Session.UserName == "SYS" || Server.HasSysPriv(Con, Session.UserName, "GRANT ANY PRIVILEGE") || Con.Grants.Any(x => x.Grantee == Session.UserName && x.Privilege == p && x.AdminOption);
                if (!admin) throw Ora.InsufficientPrivileges();
            }
            foreach (var gr in st.Grantees)
            {
                if (st.Revoke)
                {
                    int n = Con.Grants.RemoveAll(x => x.Grantee == gr && x.Privilege == p && x.ObjectName == null && x.Schema == null);
                    if (n == 0)
                        throw isRole ? Ora.E(1951, $"ROLE '{p}' not granted to '{gr}'") : Ora.E(1952, $"system privileges not granted to '{gr}'");
                }
                else if (!Con.Grants.Any(x => x.Grantee == gr && x.Privilege == p && x.ObjectName == null && x.Schema == null))
                {
                    if (isRole && p == gr) throw Ora.E(1934, "circular role grant detected");
                    Con.Grants.Add(new Grant { Grantee = gr, Privilege = p, IsRole = isRole, AdminOption = st.WithAdmin, Grantor = Session.UserName, Common = st.Container == "ALL" });
                }
            }
        }
        return st.Revoke ? "Revoke succeeded." : "Grant succeeded.";
    }

    // ===================== ALTER SESSION =====================
    string ExecAlterSession(AlterSessionStmt st)
    {
        switch (st.Param)
        {
            case "NOP": return "Session altered.";
            case "CONTAINER":
            {
                var target = Server.FindContainer(st.Value);
                if (target == null) throw Ora.PdbNotExist(st.Value.ToUpperInvariant());
                if (!Session.IsSysdba && !Server.HasSysPriv(Con, Session.UserName, "SET CONTAINER")) throw Ora.InsufficientPrivileges();
                if (Session.Txn != null) throw Ora.E(65023, "active transaction exists in container " + Session.ConName);
                Session.Container = target;
                if (!Session.IsSysdba && target.FindUser(Session.UserName) == null) throw Ora.E(1031, "insufficient privileges");
                Session.CurrentSchema = Session.UserName;
                Server.Emit("SESSION", "SERVER", $"セッションのコンテナを {target.Name} に切り替え(同じ接続のまま PDB を移動)", Session);
                return "Session altered.";
            }
            case "CURRENT_SCHEMA":
            {
                var u = Con.FindUser(st.Value.ToUpperInvariant()) ?? throw Ora.UserNotExist(st.Value.ToUpperInvariant());
                Session.CurrentSchema = u.Name;
                return "Session altered.";
            }
            case "NLS_DATE_FORMAT": Session.NlsDateFormat = st.Value; return "Session altered.";
            case "NLS_TIMESTAMP_FORMAT": Session.NlsTimestampFormat = st.Value; return "Session altered.";
            case "NLS_TIMESTAMP_TZ_FORMAT": Session.NlsTimestampTzFormat = st.Value; return "Session altered.";
            case "NLS_LANGUAGE": Session.NlsLanguage = st.Value.ToUpperInvariant(); return "Session altered.";
            case "NLS_TERRITORY": Session.NlsTerritory = st.Value.ToUpperInvariant(); return "Session altered.";
            case "NLS_SORT": Session.NlsSort = st.Value.ToUpperInvariant(); return "Session altered.";
            case "ISOLATION_LEVEL":
                Session.IsolationSerializable = st.Value.ToUpperInvariant() == "SERIALIZABLE";
                return "Session altered.";
            default:
            {
                var p = Server.Parameters.GetValueOrDefault(st.Param.ToLowerInvariant());
                if (p == null) throw Ora.E(2248, "invalid option for ALTER SESSION");
                if (!p.SesModifiable) throw Ora.E(2096, "specified initialization parameter is not modifiable with this option");
                return "Session altered.";
            }
        }
    }

    // ===================== ALTER SYSTEM =====================
    string ExecAlterSystem(AlterSystemStmt st)
    {
        if (!Session.IsSysdba) RequirePriv("ALTER SYSTEM");
        switch (st.Action)
        {
            case "SET": case "RESET":
            {
                var p = Server.Parameters.GetValueOrDefault(st.Param);
                if (p == null) throw Ora.E(2065, "illegal option for ALTER SYSTEM");
                var scope = (st.Scope ?? (Server.State == InstanceState.Shutdown ? "SPFILE" : "BOTH")).ToUpperInvariant();
                string value = st.Action == "RESET" ? p.DefaultValue : NormalizeParamValue(p, st.Value);
                if (!Con.IsRoot && !p.PdbModifiable && p.Name is not ("undo_retention" or "open_cursors" or "recyclebin" or "optimizer_mode" or "sga_target" or "pga_aggregate_target" or "vector_memory_size"))
                    throw Ora.E(65040, "Operation is not allowed from within a pluggable database.");
                if (!p.SysModifiable && scope != "SPFILE")
                    throw Ora.E(2095, "specified initialization parameter cannot be modified");
                _pendingScope = scope;
                ValidateParamValue(p, value);
                if (scope is "MEMORY" or "BOTH") { p.Value = value; p.IsDefault = value == p.DefaultValue; ApplyParamSideEffects(p); }
                if (scope is "SPFILE" or "BOTH") p.SpfileValue = value;
                Server.Alert($"ALTER SYSTEM {(st.Action == "RESET" ? "RESET" : "SET")} {p.Name}{(st.Action == "SET" ? "=" + st.Value : "")} SCOPE={scope};");
                Server.Emit("PARAM", "SERVER", scope == "SPFILE"
                    ? $"パラメータ {p.Name} を SPFILE に書き込み(反映は次回起動時)"
                    : $"パラメータ {p.Name} を {value} に変更(SCOPE={scope})", Session);
                return "System altered.";
            }
            case "SWITCH_LOGFILE":
                if (!Con.IsRoot) throw Ora.E(65040, "Operation is not allowed from within a pluggable database.");
                RequireOpenOrMounted(true);
                Server.SwitchLogfile(Session);
                return "System altered.";
            case "ARCHIVE_LOG_CURRENT":
                RequireOpenOrMounted(true);
                if (!Server.ArchiveLogMode) throw Ora.E(258, "manual archiving in NOARCHIVELOG mode must identify log");
                Server.SwitchLogfile(Session);
                return "System altered.";
            case "CHECKPOINT":
                RequireOpenOrMounted(true);
                Server.Checkpoint(Session, "ALTER SYSTEM CHECKPOINT");
                return "System altered.";
            case "FLUSH":
                if (st.Target == "BUFFER_CACHE")
                {
                    Server.Checkpoint(Session, "FLUSH BUFFER_CACHE の前処理");
                    Server.CachedBlocks.Clear();
                    Server.Emit("FLUSH", "SERVER", "バッファキャッシュを空にした。次の問い合わせは物理読込みになる", Session);
                }
                else Server.Emit("FLUSH", "SERVER", "共有プールをフラッシュ(解析済み SQL を破棄)", Session);
                return "System altered.";
            case "KILL_SESSION":
            {
                var parts = st.Target.Split(',');
                int sid = int.Parse(parts[0].Trim());
                var s = Server.Sessions.FirstOrDefault(x => x.Sid == sid) ?? throw Ora.E(30, "User session ID does not exist.");
                if (s == Session) throw Ora.E(27, "cannot kill current session");
                if (s.Txn != null) Server.Rollback(s);
                s.Wait = null;
                s.Connected = false;
                s.Killed = "ORA-00028";
                Server.Sessions.Remove(s);
                Server.Emit("KILL", "PMON", $"セッション {s.Label ?? s.Sid.ToString()} を強制終了。PMON が未コミット分をロールバックしロックを解放", Session);
                return "System altered.";
            }
            case "RESTRICT_ON": Server.RestrictedSession = true; return "System altered.";
            case "RESTRICT_OFF": Server.RestrictedSession = false; return "System altered.";
            default: return "System altered.";
        }
    }

    string _pendingScope;

    static string NormalizeParamValue(Parameter p, string v)
    {
        if (p.IsBytes) return DbServer.ParseBytes(v).ToString(CultureInfo.InvariantCulture);
        if (p.Type == "boolean") return v.ToUpperInvariant();
        return v;
    }

    void ValidateParamValue(Parameter p, string value)
    {
        if (p.Type is "integer" or "big integer" && !long.TryParse(value, out _))
            throw Ora.E(96, $"invalid value {value} for parameter {p.Name}, must be an integer");
        if (p.Type == "boolean" && value is not ("TRUE" or "FALSE"))
            throw Ora.E(96, $"invalid value {value} for parameter {p.Name}, must be from among TRUE, FALSE");
        if (p.Name == "sga_target" && long.Parse(value) > Server.ParamBytes("sga_max_size"))
            throw Ora.E(2097, "parameter cannot be modified because specified value is invalid").WithDetail("ORA-00823: Specified value of sga_target greater than sga_max_size");
        if (p.Name == "vector_memory_size" && long.Parse(value) > Server.VectorMemory && _pendingScope != "SPFILE")
        {
            // ベクトル・メモリは OPEN 中には増やせない(実機: ORA-51950 / PDB では ORA-51955)
            if (Con.IsRoot)
                throw Ora.E(2097, "parameter cannot be modified because specified value is invalid").WithDetail("ORA-51950: The Oracle Database Vector Memory size cannot be increased.");
            throw Ora.E(2097, "parameter cannot be modified because specified value is invalid").WithDetail($"ORA-51955: The Oracle Database Vector Memory size cannot be increased more than {Server.VectorMemory / 1048576} MB for PDB ID {Con.ConId}.");
        }
        if (p.Name == "undo_tablespace" && !Con.Tablespaces.Values.Any(t => t.Name == value && t.Contents == "UNDO"))
            throw Ora.E(2097, "parameter cannot be modified because specified value is invalid").WithDetail($"ORA-30012: undo tablespace '{value}' does not exist or of wrong type");
    }

    void ApplyParamSideEffects(Parameter p)
    {
        if (p.Name == "nls_date_format") Session.NlsDateFormat = p.Value;
    }

    void RequireOpenOrMounted(bool mountedOk)
    {
        if (Server.State == InstanceState.Shutdown) throw Ora.NotAvailable();
        if (Server.State == InstanceState.NoMount) throw Ora.NotMounted();
        if (!mountedOk && Server.State != InstanceState.Open) throw Ora.NotOpen();
    }

    // ===================== ALTER DATABASE =====================
    string ExecAlterDatabase(AlterDatabaseStmt st)
    {
        if (!Session.IsSysdba) RequirePriv("ALTER DATABASE");
        switch (st.Action)
        {
            case "MOUNT":
                Server.MountDatabase(Session);
                return "Database altered.";
            case "OPEN": case "OPEN_READ_ONLY":
                Server.OpenDatabase(Session, false, st.Action == "OPEN_READ_ONLY");
                return "Database altered.";
            case "OPEN_RESETLOGS":
                Server.OpenDatabase(Session, true);
                return "Database altered.";
            case "CLOSE":
                if (Server.State != InstanceState.Open) throw Ora.NotOpen();
                Server.Shutdown("IMMEDIATE", Session);
                Server.Startup("MOUNT", quiet: true, by: Session);
                return "Database altered.";
            case "ARCHIVELOG": case "NOARCHIVELOG":
                if (Server.State != InstanceState.Mount)
                    throw Ora.E(1126, "database must be mounted in this instance and not open in any instance");
                Server.ArchiveLogMode = st.Action == "ARCHIVELOG";
                Server.Alert($"ALTER DATABASE {st.Action}\nCompleted: ALTER DATABASE {st.Action}");
                Server.Emit("PARAM", "ARC0", Server.ArchiveLogMode
                    ? "ARCHIVELOG モードに変更: ログ・スイッチのたびに ARCn がオンライン REDO ログをアーカイブする(オンライン・バックアップと完全リカバリが可能に)"
                    : "NOARCHIVELOG モードに変更: REDO ログは上書きされる(バックアップは停止中のみ・リカバリはバックアップ時点まで)", Session);
                Server.NotifyChanged();
                return "Database altered.";
            case "FLASHBACK_ON": case "FLASHBACK_OFF":
                if (st.Action == "FLASHBACK_ON" && !Server.ArchiveLogMode) throw Ora.E(38706, "Cannot turn on FLASHBACK DATABASE logging.").WithDetail("ORA-38707: Media recovery is not enabled.");
                if (st.Action == "FLASHBACK_ON" && string.IsNullOrEmpty(Server.Param("db_recovery_file_dest")))
                    throw Ora.E(38706, "Cannot turn on FLASHBACK DATABASE logging.").WithDetail("ORA-38709: Recovery Area is not enabled.");
                Server.FlashbackOn = st.Action == "FLASHBACK_ON";
                return "Database altered.";
            case "FORCE_LOGGING": Server.ForceLogging = true; return "Database altered.";
            case "NO_FORCE_LOGGING": Server.ForceLogging = false; return "Database altered.";
            case "DATAFILE_ONLINE": case "DATAFILE_OFFLINE":
            {
                var df = FindDatafile(st.Target);
                if (st.Action == "DATAFILE_OFFLINE")
                {
                    if (!Server.ArchiveLogMode && Server.State == InstanceState.Open)
                        throw Ora.E(1145, "offline immediate disallowed unless media recovery enabled");
                    if (df.IsSystemFile && Server.State == InstanceState.Open) throw Ora.E(1541, "system tablespace cannot be brought offline; shut down if necessary");
                    df.Status = "OFFLINE";
                    Server.Emit("DATAFILE", "SERVER", $"データファイル {df.FileNo} を OFFLINE にした(このファイル上の表にはアクセスできない)", Session);
                }
                else
                {
                    if (!df.Exists) { var e = Ora.E(1157, $"cannot identify/lock data file {df.FileNo} - see DBWR trace file"); e.Details.Add($"ORA-01110: data file {df.FileNo}: '{df.Name}'"); throw e; }
                    if (df.NeedsRecovery) { var e = Ora.E(1113, $"file {df.FileNo} needs media recovery"); e.Details.Add($"ORA-01110: data file {df.FileNo}: '{df.Name}'"); throw e; }
                    df.Status = df.IsSystemFile ? "SYSTEM" : "ONLINE";
                    Server.Emit("DATAFILE", "SERVER", $"データファイル {df.FileNo} を ONLINE にした", Session);
                }
                Server.NotifyChanged();
                return "Database altered.";
            }
            case "DATAFILE_RESIZE":
            {
                var df = FindDatafile(st.Target);
                df.Bytes = st.Size ?? df.Bytes;
                return "Database altered.";
            }
            case "ADD_LOGFILE":
            {
                int g = st.Group ?? Server.RedoGroups.Max(x => x.Group) + 1;
                if (Server.RedoGroups.Any(x => x.Group == g)) throw Ora.E(1184, $"logfile group {g} already exists");
                Server.RedoGroups.Add(new RedoGroup { Group = g, Member = st.Target ?? $"{DbServer.OraData}/redo0{g}.log", Bytes = st.Size ?? 200L * 1024 * 1024, Status = "UNUSED", Sequence = 0 });
                return "Database altered.";
            }
            case "DROP_LOGFILE":
            {
                var grp = Server.RedoGroups.FirstOrDefault(x => x.Group == st.Group) ?? throw Ora.E(1567, $"dropping log {st.Group} would leave less than 2 log files for instance FREE (thread 1)");
                if (grp.Status == "CURRENT") throw Ora.E(1623, $"log {grp.Group} is current log for instance FREE (thread 1) - cannot drop");
                if (grp.Status == "ACTIVE") throw Ora.E(1624, $"log {grp.Group} needed for crash recovery of instance FREE (thread 1)");
                if (Server.RedoGroups.Count <= 2) throw Ora.E(1567, $"dropping log {grp.Group} would leave less than 2 log files for instance FREE (thread 1)");
                Server.RedoGroups.Remove(grp);
                return "Database altered.";
            }
            case "DEFAULT_TABLESPACE":
                if (!Con.Tablespaces.ContainsKey(st.Target)) throw Ora.E(959, $"tablespace '{st.Target}' does not exist");
                Con.DefaultTablespace = st.Target;
                return "Database altered.";
            default:
                return "Database altered.";
        }
    }

    Datafile FindDatafile(string target)
    {
        // 現在のコンテナのファイルだけが対象(実機: "in the current container")
        Datafile df = int.TryParse(target, out var no)
            ? Server.Datafiles.FirstOrDefault(d => d.FileNo == no && !d.Temp && d.ConId == Con.ConId)
            : Server.Datafiles.FirstOrDefault(d => d.Name == target && !d.Temp && d.ConId == Con.ConId);
        if (df == null) throw Ora.E(1516, $"nonexistent log file, data file, or temporary file \"{target}\" in the current container");
        return df;
    }

    // ===================== PDB =====================
    string ExecPdb(PdbStmt st)
    {
        if (!Session.IsSysdba && !Server.HasSysPriv(Con, Session.UserName, "ALTER DATABASE") && st.Action != "CREATE" && st.Action != "CLONE")
            throw Ora.InsufficientPrivileges();
        switch (st.Action)
        {
            case "CREATE": case "CLONE": return CreatePdb(st);
            case "OPEN": case "CLOSE": case "SAVE_STATE": case "DISCARD_STATE":
            {
                if (!Con.IsRoot && st.Names.Count > 0 && st.Names[0] != Con.Name) throw Ora.E(65118, "operation affecting a pluggable database cannot be performed from another pluggable database");
                List<Container> targets;
                if (st.All) targets = Server.Containers.Where(c => !c.IsRoot && !c.IsSeed && !(st.Except && st.Names.Contains(c.Name))).ToList();
                else if (st.Names.Count == 0) targets = new List<Container> { Con };
                else targets = st.Names.Select(n => Server.FindContainer(n) ?? throw Ora.PdbNotExist(n)).ToList();
                foreach (var c in targets)
                {
                    if (st.Action == "OPEN")
                    {
                        if (c.IsOpen && st.All) continue;
                        if (st.Force && c.IsOpen) Server.ClosePdb(c, true, Session);
                        Server.OpenPdb(c, st.ReadOnly, Session);
                    }
                    else if (st.Action == "CLOSE")
                    {
                        if (!c.IsOpen && st.All) continue;
                        Server.ClosePdb(c, st.Immediate, Session);
                    }
                    else if (st.Action == "SAVE_STATE") c.SavedState = c.IsOpen;
                    else c.SavedState = false;
                }
                return "Pluggable database altered.";
            }
            case "UNPLUG":
            {
                var c = Server.FindContainer(st.Names[0]) ?? throw Ora.PdbNotExist(st.Names[0]);
                if (c.IsOpen) throw Ora.E(65025, $"Pluggable database {c.Name} is not closed on all instances.");
                c.OpenMode = "MOUNTED";
                c.Unplugged = true;
                return "Pluggable database altered.";
            }
            case "RENAME": return "Pluggable database altered.";
            case "DATAFILE":
            {
                if (Con.IsRoot) throw Ora.E(65046, "operation not allowed from outside a pluggable database");
                var r = ExecAlterDatabase(new AlterDatabaseStmt { Action = st.Force ? "DATAFILE_ONLINE" : "DATAFILE_OFFLINE", Target = st.From });
                return "Pluggable database altered.";
            }
            default: return "Pluggable database altered.";
        }
    }

    string CreatePdb(PdbStmt st)
    {
        if (!Con.IsRoot) throw Ora.E(65040, "Operation is not allowed from within a pluggable database.");
        if (!Session.IsSysdba) RequirePriv("CREATE PLUGGABLE DATABASE");
        if (Server.FindContainer(st.Name) != null) throw Ora.E(65012, $"Pluggable database {st.Name} already exists.");
        int max = int.Parse(Server.Param("max_pdbs") ?? "16");
        if (Server.Containers.Count(c => !c.IsRoot && !c.IsSeed) >= max) throw Ora.E(65010, "maximum number of pluggable databases created");
        var src = st.From != null ? (Server.FindContainer(st.From) ?? throw Ora.PdbNotExist(st.From)) : Server.FindContainer("PDB$SEED");
        if (st.From != null && src.OpenMode == "READ WRITE" && false) throw Ora.E(65081, "database or pluggable database is not open in read only mode");
        if (st.From == null && st.AdminUser == null) throw Ora.E(65005, "missing or invalid file name pattern for file");
        var id = Server.Containers.Max(c => c.ConId) + 1;
        var pdb = Server.ClonePdb(src, st.Name, id, st.From == null);
        if (st.AdminUser != null)
        {
            pdb.Users[st.AdminUser] = new User { Name = st.AdminUser, Password = st.AdminPassword, UserId = 135, Created = Server.Now(), DefaultTablespace = "SYSTEM" };
            pdb.Grants.Add(new Grant { Grantee = st.AdminUser, Privilege = "PDB_DBA", IsRole = true, AdminOption = true, Grantor = "SYS" });
        }
        Server.Alert($"CREATE PLUGGABLE DATABASE {st.Name} {(st.From != null ? "FROM " + st.From : "ADMIN USER " + st.AdminUser + " IDENTIFIED BY *")}\n{st.Name}({id}):Endian type of dictionary set to little\nCompleted: CREATE PLUGGABLE DATABASE {st.Name}");
        Server.Emit("PDB", "SERVER", st.From != null
            ? $"PDB {st.Name} を {st.From} から複製(クローン)して作成。状態は MOUNTED(OPEN が必要)"
            : $"PDB {st.Name} を PDB$SEED(テンプレート)からコピーして作成。状態は MOUNTED(OPEN が必要)", Session);
        return "Pluggable database created.";
    }

    string DropPdb(DropStmt st)
    {
        if (!Con.IsRoot) throw Ora.E(65040, "Operation is not allowed from within a pluggable database.");
        var c = Server.FindContainer(st.Name) ?? throw Ora.PdbNotExist(st.Name);
        if (c.IsSeed || c.IsRoot) throw Ora.E(65017, "seed pluggable database may not be dropped or altered");
        if (c.IsOpen) throw Ora.E(65025, $"Pluggable database {c.Name} is not closed on all instances.");
        if (!st.IncludingDatafiles && !c.Unplugged) throw Ora.E(65179, "cannot keep datafiles for a pluggable database that is not unplugged");
        Server.Containers.Remove(c);
        Server.Datafiles.RemoveAll(d => d.ConId == c.ConId);
        Server.Emit("PDB", "SERVER", $"PDB {c.Name} を削除(データファイルも削除)", Session);
        return "Pluggable database dropped.";
    }

    // ===================== 表領域 =====================
    string ExecTablespace(TablespaceStmt st)
    {
        if (!Session.IsSysdba) RequirePriv(st.Action == "CREATE" ? "CREATE TABLESPACE" : "ALTER TABLESPACE");
        if (st.Action == "CREATE")
        {
            if (Con.Tablespaces.ContainsKey(st.Name)) { if (st.IfNotExists) return "Tablespace created."; throw Ora.E(1543, $"tablespace '{st.Name}' already exists"); }
            var path = st.Datafile ?? $"{DbServer.OraData}/{(Con.IsRoot ? "" : Con.Name + "/")}{st.Name.ToLowerInvariant()}01.dbf";
            if (st.Datafile == null && string.IsNullOrEmpty(Server.Param("db_create_file_dest")))
                throw Ora.E(2199, "missing DATAFILE/TEMPFILE clause");
            if (Server.Datafiles.Any(d => d.Name == path)) throw Ora.E(1537, $"cannot add file '{path}' - file already part of database");
            var df = new Datafile { FileNo = Server.Datafiles.Where(d => !d.Temp).Max(d => d.FileNo) + 1, ConId = Con.ConId, Name = path, Tablespace = st.Name, Bytes = st.Size, Temp = st.Temporary, CheckpointScn = Server.Scn, Autoextend = st.Autoextend };
            if (st.Temporary) df.FileNo = Server.Datafiles.Where(d => d.Temp).Max(d => d.FileNo) + 1;
            Server.Datafiles.Add(df);
            Con.Tablespaces[st.Name] = new Tablespace { Name = st.Name, Contents = st.Temporary ? "TEMPORARY" : st.Undo ? "UNDO" : "PERMANENT", Bigfile = st.Bigfile, Files = { df } };
            Server.Emit("DDL", "SERVER", $"表領域 {st.Name} を作成(データファイル {path}, {st.Size / 1024 / 1024}MB, {(st.Bigfile ? "BIGFILE: 23ai 以降の既定" : "SMALLFILE")})", Session);
            return "Tablespace created.";
        }
        var ts = Con.Tablespaces.GetValueOrDefault(st.Name) ?? throw Ora.E(959, $"tablespace '{st.Name}' does not exist");
        switch (st.Action)
        {
            case "ADD_DATAFILE":
            {
                if (ts.Bigfile) throw Ora.E(32771, "cannot add file to bigfile tablespace");
                var path = st.Datafile ?? $"{DbServer.OraData}/{ts.Name.ToLowerInvariant()}02.dbf";
                var df = new Datafile { FileNo = Server.Datafiles.Where(d => !d.Temp).Max(d => d.FileNo) + 1, ConId = Con.ConId, Name = path, Tablespace = ts.Name, Bytes = st.Size, CheckpointScn = Server.Scn };
                Server.Datafiles.Add(df);
                ts.Files.Add(df);
                return "Tablespace altered.";
            }
            case "OFFLINE":
                if (ts.Name is "SYSTEM") throw Ora.E(1541, "system tablespace cannot be brought offline; shut down if necessary");
                if (ts.Contents == "UNDO" && Server.Param("undo_tablespace") == ts.Name) throw Ora.E(30042, "Cannot offline the undo tablespace");
                ts.Status = "OFFLINE";
                return "Tablespace altered.";
            case "ONLINE": ts.Status = "ONLINE"; return "Tablespace altered.";
            case "READ_ONLY": ts.Status = "READ ONLY"; return "Tablespace altered.";
            case "READ_WRITE": ts.Status = "ONLINE"; return "Tablespace altered.";
            case "RESIZE": foreach (var f in ts.Files) f.Bytes = st.Size; return "Tablespace altered.";
            default: return "Tablespace altered.";
        }
    }

    string DropTablespace(DropStmt st)
    {
        if (!Session.IsSysdba) RequirePriv("DROP TABLESPACE");
        var ts = Con.Tablespaces.GetValueOrDefault(st.Name);
        if (ts == null) { if (st.IfExists) return "Tablespace dropped."; throw Ora.E(959, $"tablespace '{st.Name}' does not exist"); }
        if (ts.Name is "SYSTEM" or "SYSAUX" or "TEMP" or "UNDOTBS1" || Con.DefaultTablespace == ts.Name)
            throw Ora.E(12919, "Can not drop the default permanent tablespace");
        var objs = Con.Users.Values.SelectMany(u => u.Objects.Values.OfType<Table>()).Where(t => t.Tablespace == ts.Name).ToList();
        if (objs.Count > 0 && !st.IncludingContents) throw Ora.E(1549, "tablespace not empty, use INCLUDING CONTENTS option");
        foreach (var t in objs) Con.FindUser(t.Owner).Objects.Remove(t.Name);
        Con.Tablespaces.Remove(ts.Name);
        foreach (var f in ts.Files) Server.Datafiles.Remove(f);
        return "Tablespace dropped.";
    }

    // ===================== LOCK TABLE / 復元ポイント =====================
    string ExecLockTable(LockTableStmt st, ExecContext ctx)
    {
        var owner = st.Schema ?? Session.CurrentSchema;
        var t = ResolveObject(st.Schema, st.Table, ctx, out _) as Table ?? throw Ora.TableNotExist(owner, st.Table);
        int mode = st.Mode.ToUpperInvariant() switch
        {
            "EXCLUSIVE" => 6, "SHARE" => 4, "ROW EXCLUSIVE" or "ROW SHARE" => 3, "SHARE ROW EXCLUSIVE" => 5, _ => 3
        };
        try { TakeTableLock(t, mode); }
        catch (LockWaitException) when (st.NoWait) { throw Ora.ResourceBusy(); }
        Server.Emit("LOCK", "SERVER", $"LOCK TABLE {t.Name} IN {st.Mode} MODE: 表ロック(TM, モード {mode})を取得。コミット/ロールバックまで保持", Session);
        return "Table(s) Locked.";
    }

    string ExecRestorePoint(CreateRestorePointStmt st)
    {
        if (st.Drop)
        {
            if (Server.RestorePoints.RemoveAll(r => r.Name == st.Name) == 0) throw Ora.E(38780, $"Restore point '{st.Name}' does not exist.");
            return "Restore point dropped.";
        }
        if (Server.RestorePoints.Any(r => r.Name == st.Name)) throw Ora.E(38778, $"Restore point '{st.Name}' already exists.");
        if (st.Guarantee && !Server.ArchiveLogMode) throw Ora.E(38784, "Cannot create restore point '" + st.Name + "'.").WithDetail("ORA-38785: Media recovery must be enabled for guaranteed restore point.");
        Server.RestorePoints.Add((st.Name, Server.NextScn(), Server.Now(), st.Guarantee));
        return "Restore point created.";
    }
}

public static class OracleExceptionExt
{
    public static OracleException WithDetail(this OracleException e, string d) { e.Details.Add(d); return e; }
}

/// <summary>システム権限の一覧(主なもの)。</summary>
public static class SysPrivileges
{
    public static readonly HashSet<string> All = new()
    {
        "CREATE SESSION", "SET CONTAINER", "RESTRICTED SESSION", "ALTER SESSION", "ALTER SYSTEM", "ALTER DATABASE", "SYSDBA", "SYSOPER", "SYSBACKUP",
        "CREATE TABLE", "CREATE ANY TABLE", "ALTER ANY TABLE", "DROP ANY TABLE", "SELECT ANY TABLE", "INSERT ANY TABLE", "UPDATE ANY TABLE", "DELETE ANY TABLE",
        "READ ANY TABLE", "LOCK ANY TABLE", "FLASHBACK ANY TABLE", "COMMENT ANY TABLE", "CREATE VIEW", "CREATE ANY VIEW", "DROP ANY VIEW",
        "CREATE SEQUENCE", "CREATE ANY SEQUENCE", "SELECT ANY SEQUENCE", "DROP ANY SEQUENCE", "CREATE PROCEDURE", "CREATE ANY PROCEDURE", "EXECUTE ANY PROCEDURE", "DROP ANY PROCEDURE",
        "CREATE TRIGGER", "CREATE ANY TRIGGER", "CREATE INDEX", "CREATE ANY INDEX", "DROP ANY INDEX", "CREATE SYNONYM", "CREATE PUBLIC SYNONYM",
        "CREATE USER", "ALTER USER", "DROP USER", "CREATE ROLE", "DROP ANY ROLE", "GRANT ANY ROLE", "GRANT ANY PRIVILEGE", "GRANT ANY OBJECT PRIVILEGE",
        "GRANT ANY SCHEMA PRIVILEGE", "CREATE TABLESPACE", "ALTER TABLESPACE", "DROP TABLESPACE", "UNLIMITED TABLESPACE", "CREATE PLUGGABLE DATABASE",
        "SELECT ANY DICTIONARY", "CREATE DOMAIN", "CREATE ANY DOMAIN", "CREATE JOB", "CREATE MATERIALIZED VIEW", "CREATE TYPE", "CREATE ANY CONTEXT",
        "CREATE MINING MODEL", "CREATE PROPERTY GRAPH", "DEBUG CONNECT SESSION", "EXECUTE DYNAMIC MLE", "CREATE MLE", "FORCE TRANSACTION", "ON COMMIT REFRESH",
        "CREATE ANALYTIC VIEW", "CREATE ATTRIBUTE DIMENSION", "CREATE CLUSTER", "CREATE HIERARCHY", "CREATE INDEXTYPE", "CREATE OPERATOR", "CREATE DIMENSION",
        "CREATE CUBE", "CREATE CUBE DIMENSION", "CREATE CUBE BUILD PROCESS", "CREATE ASSERTION", "PURGE DBA_RECYCLEBIN", "REFERENCES ANY TABLE", "AUDIT SYSTEM",
        "ADMINISTER SQL FIREWALL", "CREATE ANY DIRECTORY", "DB_DEVELOPER_ROLE"
    };
}
