using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace OracleSim.Engine;

/// <summary>SQL*Plus を模したセッション。入力テキストを SQL*Plus と同じ規則でコマンドに分けて実行し、画面出力を返す。</summary>
public sealed class SqlPlusSession
{
    public DbServer Server { get; }
    public Session Session { get; }
    public SqlPlusSettings Settings { get; } = new();
    public ResultSet LastResult { get; private set; }
    public string LastSqlText { get; private set; }
    public StatementResult LastStatementResult { get; private set; }
    public OracleException LastError { get; private set; }
    public string Buffer { get; private set; } = "";
    /// <summary>実行した文の履歴(採点・ヒント用)。</summary>
    public List<(string Sql, bool Ok, OracleException Error, StatementResult Result)> History { get; } = new();

    bool _lostConnection; // ORA-03113 の後は ORA-03114
    (string Kind, string Owner, string Name) _lastPlsql; // SHOW ERRORS の対象

    /// <summary>ロック待ちで止まっている残りのコマンド。</summary>
    readonly Queue<string> _pending = new();
    public bool IsWaiting => Session.Wait != null;
    public event Action<string> AsyncOutput;

    public SqlPlusSession(DbServer server, string label = null)
    {
        Server = server;
        Session = server.NewSession(label);
        server.SessionResumed += OnResumed;
    }

    public string Prompt => Settings.SqlPrompt;

    void OnResumed(Session s, string output)
    {
        if (s != Session) return;
        var sb = new StringBuilder(output);
        while (_pending.Count > 0 && Session.Wait == null)
            sb.Append(ExecuteCommand(_pending.Dequeue()));
        AsyncOutput?.Invoke(sb.ToString());
    }

    // ===================== 入力の分割 =====================
    static readonly string[] PlusCommands =
    {
        "SET", "SHOW", "SHO", "DESC", "DESCRIBE", "CONN", "CONNECT", "DISC", "DISCONNECT", "STARTUP", "SHUTDOWN", "EXIT", "QUIT", "PROMPT", "PRO",
        "COL", "COLUMN", "CLEAR", "CL", "VAR", "VARIABLE", "PRINT", "EXEC", "EXECUTE", "ARCHIVE", "HOST", "SPOOL", "DEFINE", "DEF", "UNDEFINE",
        "BREAK", "COMPUTE", "TTITLE", "BTITLE", "HELP", "L", "LIST", "R", "RUN", "REM", "REMARK", "RECOVER", "PASSWORD", "PAU", "PAUSE", "WHENEVER",
        "TIMING", "STORE", "SAVE", "GET", "EDIT", "ED", "INPUT", "APPEND", "CHANGE", "DEL", "ATTRIBUTE", "ACCEPT", "HISTORY"
    };

    /// <summary>入力を SQL*Plus のコマンド単位に分割する。</summary>
    public static List<string> SplitCommands(string input)
    {
        var result = new List<string>();
        var lines = input.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var buf = new StringBuilder();
        bool inPlsql = false;
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var trimmed = line.Trim();
            if (buf.Length == 0)
            {
                if (trimmed.Length == 0) continue;
                if (trimmed.StartsWith("--") || trimmed.StartsWith("REM ", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("REM", StringComparison.OrdinalIgnoreCase)) continue;
                if (trimmed == "/") { result.Add("/"); continue; }
                if (trimmed.StartsWith("@") || trimmed.StartsWith("!")) { result.Add(trimmed); continue; }
                var first = FirstWord(trimmed);
                if (IsPlusCommand(first, trimmed))
                {
                    // 行末の "-" は継続
                    var cmd = trimmed;
                    while (cmd.EndsWith(" -") && i + 1 < lines.Length) cmd = cmd.Substring(0, cmd.Length - 1) + lines[++i].Trim();
                    result.Add(cmd);
                    continue;
                }
                inPlsql = IsPlsqlStart(trimmed);
            }
            if (buf.Length > 0 && trimmed == "/")
            {
                result.Add(buf.ToString().TrimEnd());
                buf.Clear();
                inPlsql = false;
                continue;
            }
            if (!inPlsql && buf.Length > 0 && trimmed.Length == 0)
            {
                // 空行で SQL バッファが確定(実行はされない)
                result.Add("\u0001" + buf.ToString().TrimEnd());
                buf.Clear();
                continue;
            }
            buf.Append(line).Append('\n');
            if (!inPlsql && EndsWithSemicolon(buf.ToString()))
            {
                result.Add(buf.ToString().TrimEnd());
                buf.Clear();
            }
        }
        if (buf.Length > 0)
        {
            var rest = buf.ToString().TrimEnd();
            // 入力の終わりで ; も / もない文はそのまま実行する(学習用の便宜)
            result.Add(inPlsql ? rest : rest);
        }
        return result;
    }

    static string FirstWord(string s)
    {
        var m = Regex.Match(s, @"^[A-Za-z_$#]+");
        return m.Success ? m.Value.ToUpperInvariant() : "";
    }

    static bool IsPlusCommand(string first, string line)
    {
        if (first == "SET")
        {
            // SET TRANSACTION は SQL
            return !Regex.IsMatch(line, @"^\s*SET\s+(TRANSACTION|ROLE|CONSTRAINTS?)\b", RegexOptions.IgnoreCase);
        }
        if (first == "ARCHIVE") return Regex.IsMatch(line, @"^\s*ARCHIVE\s+LOG\s+LIST", RegexOptions.IgnoreCase);
        if (first is "L" or "R") return line.Trim().Length == 1;
        if (first == "DEL") return true;
        return PlusCommands.Contains(first);
    }

    static bool IsPlsqlStart(string t)
    {
        var u = Regex.Replace(t.ToUpperInvariant(), @"\s+", " ");
        if (u.StartsWith("DECLARE") || u.StartsWith("BEGIN") || u.StartsWith("<<")) return true;
        return Regex.IsMatch(u, @"^CREATE (OR REPLACE )?(EDITIONABLE |NONEDITIONABLE )?(PROCEDURE|FUNCTION|TRIGGER|PACKAGE|TYPE BODY|TYPE)\b");
    }

    static bool EndsWithSemicolon(string s)
    {
        // 文字列・コメントを除いて最後の非空白文字が ; か
        bool inStr = false;
        char last = '\0';
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (!inStr && c == '-' && i + 1 < s.Length && s[i + 1] == '-') { while (i < s.Length && s[i] != '\n') i++; continue; }
            if (!inStr && c == '/' && i + 1 < s.Length && s[i + 1] == '*') { int e = s.IndexOf("*/", i + 2, StringComparison.Ordinal); i = e < 0 ? s.Length : e + 1; continue; }
            if (c == '\'') inStr = !inStr;
            if (!char.IsWhiteSpace(c)) last = inStr ? '\'' : c;
        }
        return !inStr && last == ';';
    }

    // ===================== 実行 =====================
    /// <summary>入力(複数行・複数文可)を実行して画面出力を返す。</summary>
    public string Submit(string input)
    {
        var sb = new StringBuilder();
        foreach (var cmd in SplitCommands(input))
        {
            if (Session.Wait != null) { _pending.Enqueue(cmd); continue; }
            sb.Append(ExecuteCommand(cmd));
        }
        return sb.ToString();
    }

    /// <summary>1 コマンドを実行。</summary>
    public string ExecuteCommand(string cmd)
    {
        if (cmd.Length > 0 && cmd[0] == '\u0001') { Buffer = cmd.Substring(1); return ""; }
        var t = cmd.Trim();
        if (t == "/") return Buffer.Length == 0 ? "SP2-0103: Nothing in SQL buffer to run.\n" : RunSql(Buffer, true);
        if (t.StartsWith("@")) return $"SP2-0310: unable to open file \"{t.Substring(1)}\"\n";
        if (t.StartsWith("!")) return "SP2-0734: unknown command beginning \"" + Abbrev(t) + "\" - rest of line ignored.\nHelp: https://docs.oracle.com/error-help/db/sp2-0734/\n";
        var first = FirstWord(t);
        if (IsPlusCommand(first, t)) return RunPlusCommand(first, t);
        return RunSql(t, false);
    }

    static string Abbrev(string t) => t.Length > 10 ? t.Substring(0, 10) + "..." : t;

    string NotConnected() => "SP2-0640: Not connected\n";

    string RunSql(string text, bool fromBuffer)
    {
        var sql = text.Trim();
        bool plsql = IsPlsqlStart(sql);
        if (!plsql && sql.EndsWith(";")) sql = sql.Substring(0, sql.Length - 1).TrimEnd();
        if (plsql && sql.EndsWith("/")) sql = sql.Substring(0, sql.Length - 1).TrimEnd();
        Buffer = sql;
        LastSqlText = sql;
        if (Session.Killed != null) { _lostConnection = true; return KilledMessage(); }
        if (_lostConnection) return "ERROR:\nORA-03114: not connected to ORACLE\nHelp: https://docs.oracle.com/error-help/db/ora-03114/\n\n\n";
        if (!Session.Connected) return NotConnected();
        var sw = Stopwatch.StartNew();
        var statsBefore = new Dictionary<string, long>(Session.Stats);
        var sb = new StringBuilder();
        Statement st = null;
        try
        {
            st = Parser.ParseOne(sql);
            if (Server.State == InstanceState.Shutdown && Session.IsSysdba && st is not AlterSystemStmt)
            {
                // アイドル・インスタンスに接続中
                var e = Ora.NotAvailable();
                e.Details.Add("Process ID: 0");
                e.Details.Add("Session ID: 0 Serial number: 0");
                throw e;
            }
            var ex = new Executor(Session);
            Session.DbmsOutput.Clear();
            var r = ex.Execute(st);
            LastStatementResult = r;
            if (st is CreatePlsqlStmt cps) _lastPlsql = (cps.ObjectType, cps.Schema ?? Session.CurrentSchema, cps.Name);
            LastError = null;
            History.Add((sql, true, null, r));
            if (r.Rows != null)
            {
                LastResult = r.Rows;
                if (Settings.Autotrace != "TRACEONLY") sb.Append(SqlPlusFormatter.FormatQuery(r.Rows, Settings, Session));
                else sb.Append($"\n{r.Rows.Count} row{(r.Rows.Count == 1 ? "" : "s")} selected.\n\n");
            }
            else if (r.RowCount >= 0)
            {
                sb.Append('\n').Append(r.Feedback).Append('\n');
                if (Settings.AutoCommit && st is InsertStmt or UpdateStmt or DeleteStmt or MergeStmt)
                {
                    Server.Commit(Session);
                    sb.Append("Commit complete.\n");
                }
                sb.Append('\n');
            }
            else
            {
                if (r.Message == "PL/SQL procedure successfully completed." && Settings.ServerOutput && Session.DbmsOutput.Length > 0)
                    sb.Append(Session.DbmsOutput.ToString());
                sb.Append('\n').Append(r.Message).Append("\n\n");
                if (r.Message.StartsWith("Warning")) { }
            }
            if (Settings.Autotrace != "OFF" && st is QueryStmt or InsertStmt or UpdateStmt or DeleteStmt)
                sb.Append(AutotraceReport(ex, st, statsBefore, r));
        }
        catch (LockWaitException lw)
        {
            // ロック待ち: 保持者が確定したら再実行する
            var captured = sql;
            Server.RegisterWait(Session, lw.Holder, () => RunSql(captured, false), lw.WaitEvent);
            History.Add((sql, false, null, null));
            return "";
        }
        catch (ShutdownWaitException sw2)
        {
            return $"(学習用メッセージ) {sw2.Message}\n実際の SQL*Plus はここで応答が返らなくなります。他のセッションを切断するか、SHUTDOWN IMMEDIATE を使ってください。\n";
        }
        catch (OracleException e)
        {
            LastError = e;
            History.Add((sql, false, e, null));
            // PL/SQL の構文エラー: 実機はオブジェクトを INVALID として作成し、警告だけを表示する
            var cm = Regex.Match(sql, @"^\s*create\s+(or\s+replace\s+)?(editionable\s+|noneditionable\s+)?(procedure|function|trigger)\s+(?:""?(\w+)""?\.)?""?(\w+)", RegexOptions.IgnoreCase);
            if (st == null && cm.Success && Session.Container.IsOpen)
            {
                var kind = cm.Groups[3].Value.ToUpperInvariant();
                int srcPos = cm.Groups[3].Index;
                var src = sql.Substring(srcPos);
                int rel = Math.Max(0, (e.Position < 0 ? sql.Length : e.Position) - srcPos);
                int line = 1, col = 1;
                for (int i = 0; i < rel && i < src.Length; i++) { if (src[i] == '\n') { line++; col = 1; } else col++; }
                var owner = cm.Groups[4].Success ? cm.Groups[4].Value.ToUpperInvariant() : Session.CurrentSchema;
                var name = cm.Groups[5].Value.ToUpperInvariant();
                var u = Session.Container.FindUser(owner);
                if (u != null && (!u.Objects.TryGetValue(name, out var exist) || exist is PlsqlUnit))
                {
                    var msg = e.Prefix == "PLS" ? $"PLS-{e.Code:D5}: {e.OraMessage}" : $"PLS-00103: Encountered the symbol \"{(e.Position >= 0 && e.Position < sql.Length ? sql.Substring(e.Position).Split(' ', '\n')[0] : "end-of-file")}\"";
                    u.Objects[name] = new PlsqlUnit { Owner = owner, Name = name, Kind = kind, ObjectId = Session.Container.NextObjectId++, Created = Server.Now(), LastDdl = Server.Now(), Source = src, Status = "INVALID", Errors = { (line, col, msg) } };
                    _lastPlsql = (kind, owner, name);
                    var label = kind switch { "FUNCTION" => "Function", "TRIGGER" => "Trigger", _ => "Procedure" };
                    return $"\nWarning: {label} created with compilation errors.\n\n";
                }
            }
            bool withLine = true;
            if (e.Code == 1034 || e.Position < 0 && st != null && (st is AlterSystemStmt || st is AlterDatabaseStmt) && false) withLine = true;
            if (e.Position < 0 && st != null) e.Position = DefaultErrorPosition(st, e);
            if (e.Position < 0) e.Position = 0;
            sb.Append(SqlPlusFormatter.FormatError(e, sql, withLine, Settings.LineSize));
            if (e.Code == 1403 && plsql) { }
        }
        if (Settings.Timing) sb.Append($"Elapsed: {TimeSpan.FromMilliseconds(Math.Max(1, sw.ElapsedMilliseconds)):hh\\:mm\\:ss\\.ff}\n");
        return sb.ToString();
    }

    string KilledMessage()
    {
        var k = Session.Killed;
        Session.Killed = null;
        if (k == "ORA-00028")
            return "ERROR:\nORA-00028: your session has been killed\nHelp: https://docs.oracle.com/error-help/db/ora-00028/\n\n\n";
        return $"ERROR:\nORA-03113: end-of-file on communication channel\nProcess ID: {5000 + Session.Sid}\nSession ID: {Session.Sid} Serial number: {Session.Serial}\nHelp: https://docs.oracle.com/error-help/db/ora-03113/\n\n\n";
    }

    int DefaultErrorPosition(Statement st, OracleException e)
    {
        // ベクトル索引の領域不足は ON の後ろの表名の位置(実機)
        if (e.Code == 51962)
        {
            var on = Regex.Match(st.Sql ?? "", @"\son\s+(\S)", RegexOptions.IgnoreCase);
            if (on.Success) return on.Groups[1].Index;
        }
        // DDL の名前関連エラーはオブジェクト名の位置
        if (e.Code is 955 or 942 or 1920 or 1918 or 1921 or 1430 or 2449 or 4043 or 1543 or 959 or 65096 or 65094 or 1408 or 1452)
        {
            var m = Regex.Match(st.Sql ?? "", @"^\s*(create|drop|alter|truncate)\s+(or\s+replace\s+)?(global\s+temporary\s+)?(unique\s+|bitmap\s+|vector\s+)?(table|view|user|role|sequence|index|tablespace|domain)\s+(if\s+(not\s+)?exists\s+)?", RegexOptions.IgnoreCase);
            if (m.Success) return m.Length;
        }
        return 0;
    }

    string AutotraceReport(Executor ex, Statement st, Dictionary<string, long> before, StatementResult r)
    {
        var sb = new StringBuilder();
        if (Settings.AutotraceExplain)
        {
            sb.Append("\nExecution Plan\n----------------------------------------------------------\n");
            sb.Append(Planner.Format(Planner.Build(ex, st, new ExecContext(Session)))).Append("\n\n");
        }
        if (Settings.AutotraceStatistics)
        {
            long D(string n) => Session.Stats.GetValueOrDefault(n) - before.GetValueOrDefault(n);
            sb.Append("\nStatistics\n----------------------------------------------------------\n");
            void L(long v, string n) => sb.Append($"{v,11}  {n}\n");
            L(0, "recursive calls");
            L(D("db block gets"), "db block gets");
            L(D("consistent gets") + D("db block gets") / 2, "consistent gets");
            L(D("physical reads"), "physical reads");
            L(D("redo size"), "redo size");
            int rows = r.Rows?.Rows.Count ?? Math.Max(0, r.RowCount);
            L(200 + rows * 40, "bytes sent via SQL*Net to client");
            L(52 + (LastSqlText?.Length ?? 0), "bytes received via SQL*Net from client");
            L(2, "SQL*Net roundtrips to/from client");
            L(r.Rows != null && (st as QueryStmt)?.Query.OrderBy.Count > 0 ? 1 : 0, "sorts (memory)");
            L(0, "sorts (disk)");
            L(rows, "rows processed");
            sb.Append('\n');
        }
        return sb.ToString();
    }

    // ===================== SQL*Plus コマンド =====================
    /// <summary>実行した SQL*Plus コマンド(SHOW / CONNECT など)の履歴。</summary>
    public List<(string Command, string Output)> PlusHistory { get; } = new();

    string RunPlusCommand(string first, string line)
    {
        var output = RunPlusCommandCore(first, line);
        PlusHistory.Add((line, output));
        return output;
    }

    string RunPlusCommandCore(string first, string line)
    {
        var args = line.Substring(Math.Min(line.Length, Regex.Match(line, @"^\S+").Length)).Trim();
        switch (first)
        {
            case "CONN": case "CONNECT": return Connect(args);
            case "DISC": case "DISCONNECT":
                if (!Session.Connected) return "";
                Server.Disconnect(Session);
                return $"Disconnected from {DbServer.Banner}\nVersion {DbServer.Version}\n";
            case "EXIT": case "QUIT":
                if (Session.Connected) { Server.Disconnect(Session); return $"Disconnected from {DbServer.Banner}\nVersion {DbServer.Version}\n"; }
                return "";
            case "STARTUP": return Startup(args);
            case "SHUTDOWN": return Shutdown(args);
            case "SHOW": case "SHO": return Show(args);
            case "DESC": case "DESCRIBE": return Describe(args);
            case "SET": return SetCommand(args);
            case "PROMPT": case "PRO": return args + "\n";
            case "COL": case "COLUMN": return ColumnCommand(args);
            case "CLEAR": case "CL":
                if (args.StartsWith("COL", StringComparison.OrdinalIgnoreCase)) { Settings.Columns.Clear(); return "columns cleared\n"; }
                if (args.StartsWith("SCR", StringComparison.OrdinalIgnoreCase)) return "\u000C";
                if (args.StartsWith("BUF", StringComparison.OrdinalIgnoreCase)) { Buffer = ""; return "buffer cleared\n"; }
                return "";
            case "VAR": case "VARIABLE": return Variable(args);
            case "PRINT": return Print(args);
            case "EXEC": case "EXECUTE":
            {
                var body = args.TrimEnd(';');
                return RunSql($"BEGIN {body}; END;", false);
            }
            case "ARCHIVE": return ArchiveLogList();
            case "L": case "LIST":
                if (Buffer.Length == 0) return "SP2-0223: No lines in SQL buffer.\n";
                return string.Join("\n", Buffer.Split('\n').Select((l, i) => $"{i + 1,3}{(i == Buffer.Split('\n').Length - 1 ? "*" : " ")} {l}")) + "\n";
            case "R": case "RUN":
                if (Buffer.Length == 0) return "SP2-0103: Nothing in SQL buffer to run.\n";
                return string.Join("\n", Buffer.Split('\n').Select((l, i) => $"{i + 1,3}  {l}")) + "\n" + RunSql(Buffer, true);
            case "REM": case "REMARK": return "";
            case "HOST": case "SPOOL": case "STORE": case "SAVE": case "GET": case "EDIT": case "ED":
                return $"(学習シミュレーターでは {first} コマンドは使えません)\n";
            case "DEFINE": case "DEF": case "UNDEFINE": case "BREAK": case "COMPUTE": case "TTITLE": case "BTITLE": case "WHENEVER": case "ACCEPT": case "PAUSE": case "PAU":
                return "";
            case "PASSWORD": return "(学習シミュレーターでは ALTER USER ユーザー名 IDENTIFIED BY パスワード を使ってください)\n";
            case "HELP":
                return "学習シミュレーターの SQL*Plus で使える主なコマンド:\n  CONNECT / DISCONNECT / STARTUP / SHUTDOWN / SHOW / DESC / SET / COLUMN / VARIABLE / PRINT / EXEC / ARCHIVE LOG LIST / L / R / /\n";
            case "RECOVER":
            {
                if (!Session.IsSysdba) return "ORA-01031: insufficient privileges\n";
                var rman = new RmanSession(Server, Session);
                return rman.Execute("RECOVER " + args.TrimEnd(';')).Replace("\n\n", "\n") + "Media recovery complete.\n";
            }
            case "HISTORY": return string.Join("\n", History.Select((h, i) => $"  {i + 1}  {h.Sql.Split('\n')[0]}")) + "\n";
            case "TIMING": return "";
            default:
                return $"SP2-0734: unknown command beginning \"{Abbrev(line)}\" - rest of line ignored.\nHelp: https://docs.oracle.com/error-help/db/sp2-0734/\n";
        }
    }

    string Connect(string args)
    {
        var a = args.Trim().TrimEnd(';');
        bool sysdba = Regex.IsMatch(a, @"\s+as\s+sysdba\s*$", RegexOptions.IgnoreCase);
        a = Regex.Replace(a, @"\s+as\s+sys(dba|oper|backup|dg|km)\s*$", "", RegexOptions.IgnoreCase).Trim();
        string user = null, pw = null, svc = null;
        if (a.Length == 0 || a == "/") { user = "/"; }
        else
        {
            var at = a.IndexOf('@');
            var cred = at >= 0 ? a.Substring(0, at) : a;
            if (at >= 0) svc = a.Substring(at + 1);
            var sl = cred.IndexOf('/');
            user = sl >= 0 ? cred.Substring(0, sl) : cred;
            pw = sl >= 0 ? cred.Substring(sl + 1) : null;
            if (user == "") user = "/";
            if (pw == null && user != "/") return "SP2-0306: Invalid option.\n(学習シミュレーターでは CONNECT ユーザー名/パスワード@サービス の形で入力してください)\n";
        }
        if (svc != null)
        {
            svc = svc.Trim().TrimStart('/');
            var m = Regex.Match(svc, @"^[^/:]+(:\d+)?/(.+)$");
            if (m.Success) svc = m.Groups[2].Value;
        }
        bool wasConnected = Session.Connected;
        if (Session.Connected) Server.Disconnect(Session);
        Session.Killed = null;
        _lostConnection = false;
        try
        {
            if (user == "/" && !sysdba) throw Ora.InvalidLogon();
            Server.Connect(Session, user == "/" ? null : user, pw, sysdba, svc);
            if (Server.State == InstanceState.Shutdown) return "Connected to an idle instance.\n";
            return "Connected.\n";
        }
        catch (OracleException e)
        {
            var s = new StringBuilder("ERROR:\n");
            if (e.Code == 1034)
            {
                e.Details.Add("ORA-27101: shared memory realm does not exist");
                e.Details.Add("Linux-x86_64 Error: 2: No such file or directory");
                e.Details.Add("Additional information: 4376");
                e.Details.Add("Additional information: -1880318719");
                e.Details.Add("Process ID: 0");
                e.Details.Add("Session ID: 0 Serial number: 0");
            }
            foreach (var l in e.Format().Split('\n')) s.Append(SqlPlusFormatter.Wrap(l, Settings.LineSize)).Append('\n');
            s.Append("\n\n");
            if (wasConnected) s.Append("Warning: You are no longer connected to ORACLE.\n");
            return s.ToString();
        }
    }

    string Startup(string args)
    {
        if (!Session.Connected) return NotConnected();
        if (!Session.IsSysdba) return "ORA-01031: insufficient privileges\n";
        var a = args.ToUpperInvariant();
        if (!Session.Container.IsRoot)
        {
            try { Server.OpenPdb(Session.Container, a.Contains("READ ONLY"), Session); return "Pluggable Database opened.\n"; }
            catch (OracleException e) { return SqlPlusFormatter.FormatError(e, null, false, Settings.LineSize); }
        }
        string mode = a.Contains("NOMOUNT") ? "NOMOUNT" : a.Contains("MOUNT") ? "MOUNT" : "OPEN";
        try
        {
            var o = Server.Startup(mode, a.Contains("FORCE"), a.Contains("RESTRICT"), false, Session);
            return o + "\n";
        }
        catch (OracleException e)
        {
            return e.Format().Split('\n')[0] + "\n";
        }
    }

    string Shutdown(string args)
    {
        if (!Session.Connected) return NotConnected();
        if (!Session.IsSysdba) return "ORA-01031: insufficient privileges\n";
        var a = args.Trim().ToUpperInvariant();
        string mode = a.StartsWith("ABORT") ? "ABORT" : a.StartsWith("IMMEDIATE") ? "IMMEDIATE" : a.StartsWith("TRANSACTIONAL") ? "TRANSACTIONAL" : "NORMAL";
        if (!Session.Container.IsRoot)
        {
            try { Server.ClosePdb(Session.Container, mode != "NORMAL", Session); return "Pluggable Database closed.\n"; }
            catch (OracleException e) { return SqlPlusFormatter.FormatError(e, null, false, Settings.LineSize); }
        }
        try { return Server.Shutdown(mode, Session) + "\n"; }
        catch (ShutdownWaitException e)
        {
            return $"(学習用メッセージ) {e.Message}\n実機ではここで応答が返らず待ち続けます(アラートログに \"SHUTDOWN: waiting for logins to complete.\" と出る)。\n他のセッションを DISCONNECT するか、SHUTDOWN IMMEDIATE を使ってください。\n";
        }
        catch (OracleException e)
        {
            var sb = new StringBuilder();
            foreach (var l in e.Format().Split('\n')) sb.Append(l).Append('\n');
            return sb.ToString();
        }
    }

    string ArchiveLogList()
    {
        if (!Session.Connected) return NotConnected();
        if (!Session.IsSysdba) return "ORA-01031: insufficient privileges\n";
        if (Server.State is InstanceState.Shutdown) return "ORA-01034: The Oracle instance is not available for use. Start the instance.\n";
        if (Server.State == InstanceState.NoMount) return "ORA-01507: database not mounted\n";
        var cur = Server.RedoGroups.First(g => g.Status == "CURRENT");
        var oldest = Server.RedoGroups.Where(g => g.Status != "UNUSED").Min(g => g.Sequence);
        var sb = new StringBuilder();
        sb.Append($"{"Database log mode",-30} {(Server.ArchiveLogMode ? "Archive Mode" : "No Archive Mode")}\n");
        sb.Append($"{"Automatic archival",-30} {(Server.ArchiveLogMode ? "Enabled" : "Disabled")}\n");
        sb.Append($"{"Archive destination",-30} {(string.IsNullOrEmpty(Server.Param("db_recovery_file_dest")) ? Server.ArchiveDest() : "USE_DB_RECOVERY_FILE_DEST")}\n");
        sb.Append($"{"Oldest online log sequence",-30} {oldest}\n");
        if (Server.ArchiveLogMode) sb.Append($"{"Next log sequence to archive",-30} {cur.Sequence}\n");
        sb.Append($"{"Current log sequence",-30} {cur.Sequence}\n");
        return sb.ToString();
    }

    // ---------- SHOW ----------
    string Show(string args)
    {
        var a = args.Trim().TrimEnd(';');
        var up = a.ToUpperInvariant();
        var word = FirstWord(up);
        switch (word)
        {
            case "USER": return Session.Connected ? $"USER is \"{Session.UserName}\"\n" : "USER is \"\"\n";
            case "CON_NAME":
                if (!Session.Connected) return NotConnected();
                return $"\nCON_NAME\n------------------------------\n{Session.ConName}\n";
            case "CON_ID":
                if (!Session.Connected) return NotConnected();
                return $"\nCON_ID\n------------------------------\n{Session.ConId}\n";
            case "PDBS":
            {
                if (!Session.Connected) return NotConnected();
                if (Server.State == InstanceState.Shutdown) return "ORA-01034: The Oracle instance is not available for use. Start the instance.\n";
                if (Server.State == InstanceState.NoMount) return "ORA-01507: database not mounted\n";
                var sb = new StringBuilder("\n    CON_ID CON_NAME                       OPEN MODE  RESTRICTED\n---------- ------------------------------ ---------- ----------\n");
                var list = Session.Container.IsRoot ? Server.Containers.Where(c => !c.IsRoot) : Server.Containers.Where(c => c == Session.Container);
                foreach (var c in list)
                    sb.Append($"{c.ConId,10} {c.Name,-30} {c.OpenMode,-10} {(c.IsOpen ? (c.Restricted ? "YES" : "NO") : "")}".TrimEnd()).Append('\n');
                return sb.ToString();
            }
            case "PARAMETER": case "PARAMETERS": case "PARAM":
            {
                if (!Session.Connected) return NotConnected();
                if (!Session.IsSysdba && !Server.HasSysPriv(Session.Container, Session.UserName, "SELECT ANY DICTIONARY") && !Server.HasRole(Session.Container, Session.UserName, "SELECT_CATALOG_ROLE"))
                    return "ORA-00942: table or view \"SYS\".\"V$PARAMETER\" does not exist\nHelp: https://docs.oracle.com/error-help/db/ora-00942/\n";
                var pat = a.Substring(word.Length).Trim().ToLowerInvariant();
                var ps = Server.Parameters.Values.Where(p => pat.Length == 0 || p.Name.Contains(pat)).OrderBy(p => p.Name).ToList();
                if (ps.Count == 0) return "";
                var sb = new StringBuilder("\nNAME                                 TYPE        VALUE\n------------------------------------ ----------- ------------------------------\n");
                foreach (var p in ps)
                {
                    var v = DictionaryViews.ShowParameterValue(p) ?? "";
                    var chunks = new List<string>();
                    while (v.Length > 30) { chunks.Add(v.Substring(0, 30)); v = v.Substring(30); }
                    chunks.Add(v);
                    sb.Append($"{p.Name,-36} {p.Type,-11} {chunks[0]}".TrimEnd()).Append('\n');
                    foreach (var c in chunks.Skip(1)) sb.Append(new string(' ', 49)).Append(c).Append('\n');
                }
                return sb.ToString();
            }
            case "SPPARAMETER": case "SPPARAMETERS":
            {
                var pat = a.Substring(word.Length).Trim().ToLowerInvariant();
                var sb = new StringBuilder("\nSID      NAME                          TYPE        VALUE\n-------- ----------------------------- ----------- ----------------------------\n");
                foreach (var p in Server.Parameters.Values.Where(p => pat.Length == 0 || p.Name.Contains(pat)).OrderBy(p => p.Name))
                    sb.Append($"{"*",-8} {p.Name,-29} {p.Type,-11} {(p.SpfileValue != p.DefaultValue ? p.SpfileValue : "")}".TrimEnd()).Append('\n');
                return sb.ToString();
            }
            case "SGA":
                if (!Session.IsSysdba) return "ORA-01031: insufficient privileges\n";
                if (Server.State == InstanceState.Shutdown) return "ORA-01034: The Oracle instance is not available for use. Start the instance.\n";
                return Server.SgaSummary() + "\n";
            case "ERRORS": case "ERR":
            {
                // SHOW ERRORS [PROCEDURE name]: 直前に作った PL/SQL(または指定)のコンパイル・エラー
                var rest = a.Substring(word.Length).Trim().ToUpperInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var target = rest.Length >= 2 ? (rest[0], Session.CurrentSchema, rest[1]) : _lastPlsql;
                if (target.Item3 == null) return "No errors.\n";
                var unit = Session.Container.FindUser(target.Item2)?.Objects.GetValueOrDefault(target.Item3) as PlsqlUnit;
                if (unit == null || unit.Errors.Count == 0) return "No errors.\n";
                var sb = new StringBuilder($"Errors for {unit.Kind} {unit.Name}:\n\nLINE/COL ERROR\n-------- -----------------------------------------------------------------\n");
                foreach (var (line, col, text) in unit.Errors) sb.Append($"{$"{line}/{col}",-8} {text}\n");
                return sb.ToString();
            }
            case "LINESIZE": case "LINES": return $"linesize {Settings.LineSize}\n";
            case "PAGESIZE": case "PAGES": return $"pagesize {Settings.PageSize}\n";
            case "AUTOCOMMIT": case "AUTO": return Settings.AutoCommit ? "autocommit IMMEDIATE\n" : "autocommit OFF\n";
            case "FEEDBACK": return Settings.Feedback > 0 ? $"FEEDBACK ON for {Settings.Feedback} or more rows SQL_ID OFF\n" : "feedback OFF\n";
            case "SERVEROUTPUT": return Settings.ServerOutput ? "serveroutput ON SIZE UNLIMITED FORMAT WORD_WRAPPED\n" : "serveroutput OFF\n";
            case "RELEASE": return "release 2326030000\n";
            case "AUTOTRACE": return Settings.Autotrace == "OFF" ? "autotrace OFF\n" : $"autotrace {Settings.Autotrace} {(Settings.AutotraceExplain ? "EXPLAIN " : "")}{(Settings.AutotraceStatistics ? "STATISTICS" : "")}\n";
            case "TIMING": return Settings.Timing ? "timing ON\n" : "timing OFF\n";
            case "ALL":
                return $"autocommit {(Settings.AutoCommit ? "IMMEDIATE" : "OFF")}\nfeedback ON for {Settings.Feedback} or more rows\nheading {(Settings.Heading ? "ON" : "OFF")}\nlinesize {Settings.LineSize}\npagesize {Settings.PageSize}\nserveroutput {(Settings.ServerOutput ? "ON" : "OFF")}\ntiming {(Settings.Timing ? "ON" : "OFF")}\nUSER is \"{Session.UserName}\"\n";
            default:
                return $"SP2-0158: unknown SHOW option \"{a}\"\n";
        }
    }

    // ---------- DESCRIBE ----------
    string Describe(string args)
    {
        if (!Session.Connected) return NotConnected();
        var name = args.Trim().TrimEnd(';');
        string schema = null, obj = name.ToUpperInvariant();
        if (name.StartsWith("\"")) obj = name.Trim('"');
        var dot = obj.IndexOf('.');
        if (dot > 0) { schema = obj.Substring(0, dot); obj = obj.Substring(dot + 1); }
        try
        {
            var ex = new Executor(Session);
            var ctx = new ExecContext(Session);
            var o = ex.ResolveObject(schema, obj, ctx, out var dict);
            if (dict != null)
                return SqlPlusFormatter.FormatDescribe(dict.Names.Select((n, i) => (n, false, dict.Types[i].Display())));
            switch (o)
            {
                case Table t:
                    if (!Server.HasObjectPriv(Session.Container, Session.UserName, t, "SELECT")) break;
                    return SqlPlusFormatter.FormatDescribe(t.VisibleColumns.Select(c => (c.Name, !c.Nullable, c.Type.Display() + (c.Domain != null ? $" {c.DomainOwner}.{c.Domain}" : ""))));
                case View v:
                {
                    var rs = v.IsDuality ? new ResultSet { Names = { "DATA" }, Types = { DataType.Json } } : ex.RunQuery(v.Query, null);
                    var names = v.ColumnNames ?? rs.Names;
                    return SqlPlusFormatter.FormatDescribe(names.Select((n, i) => (n, false, rs.Types[i].Kind == TypeKind.Unknown ? "VARCHAR2(1)" : rs.Types[i].Display())));
                }
                case PlsqlUnit p when p.Kind is "PROCEDURE" or "FUNCTION":
                {
                    var sb = new StringBuilder();
                    sb.Append(p.Kind == "FUNCTION" ? $"FUNCTION {p.Name} RETURNS {p.Def.ReturnType?.BaseName()}\n" : $"PROCEDURE {p.Name}\n");
                    sb.Append(" Argument Name                  Type                    In/Out Default?\n ------------------------------ ----------------------- ------ --------\n");
                    foreach (var a in p.Def.Params) sb.Append($" {a.Name,-30} {a.Type.BaseName(),-23} {a.Mode,-6} {(a.Default != null ? "DEFAULT" : "")}".TrimEnd()).Append('\n');
                    return sb.ToString();
                }
                case Sequence:
                    return "SP2-0381: DESCRIBE sequence is not available\n";
            }
            return $"ERROR:\nORA-04043: Object {name} does not exist.\nHelp: https://docs.oracle.com/error-help/db/ora-04043/\n\n\n";
        }
        catch (OracleException e)
        {
            return "ERROR:\n" + e.Format() + "\n\n\n";
        }
    }

    // ---------- SET ----------
    string SetCommand(string args)
    {
        var parts = Regex.Split(args.Trim().TrimEnd(';'), @"\s+");
        int i = 0;
        var sb = new StringBuilder();
        while (i < parts.Length)
        {
            var opt = parts[i++].ToUpperInvariant();
            string val = i < parts.Length ? parts[i] : "";
            string V() { i++; return val; }
            bool OnOff() { var v = V().ToUpperInvariant(); return v is "ON" or "YES" or "TRUE" or "IMMEDIATE"; }
            switch (opt)
            {
                case "LINESIZE": case "LINES": case "LIN": Settings.LineSize = Math.Clamp(int.Parse(V()), 1, 32767); break;
                case "PAGESIZE": case "PAGES": case "PAGES IZE": Settings.PageSize = Math.Clamp(int.Parse(V()), 0, 50000); break;
                case "FEEDBACK": case "FEED":
                {
                    var v = V().ToUpperInvariant();
                    Settings.Feedback = v == "ON" ? 1 : v == "OFF" ? 0 : int.Parse(v);
                    break;
                }
                case "HEADING": case "HEA": Settings.Heading = OnOff(); break;
                case "TIMING": case "TIMI": Settings.Timing = OnOff(); break;
                case "SERVEROUTPUT": case "SERVEROUT":
                    Settings.ServerOutput = OnOff();
                    Session.DbmsOutputEnabled = Settings.ServerOutput;
                    while (i < parts.Length && parts[i].ToUpperInvariant() is "SIZE" or "UNLIMITED" or "FORMAT" or "WRAPPED" or "WORD_WRAPPED" or "TRUNCATED" || i < parts.Length && int.TryParse(parts[i], out _)) i++;
                    break;
                case "AUTOCOMMIT": case "AUTO": Settings.AutoCommit = OnOff(); break;
                case "ECHO": Settings.Echo = OnOff(); break;
                case "NULL": Settings.NullText = V().Trim('\'', '"'); break;
                case "COLSEP": Settings.ColSep = V().Trim('\'', '"'); break;
                case "NUMWIDTH": Settings.NumWidth = int.Parse(V()); break;
                case "LONG": Settings.Long = int.Parse(V()); break;
                case "SQLPROMPT": Settings.SqlPrompt = V().Trim('\'', '"'); break;
                case "AUTOTRACE": case "AUTOT":
                {
                    var v = V().ToUpperInvariant();
                    if (v is "OFF") Settings.Autotrace = "OFF";
                    else
                    {
                        Settings.Autotrace = v is "TRACEONLY" or "TRACE" or "TRACEO" ? "TRACEONLY" : "ON";
                        Settings.AutotraceExplain = Settings.AutotraceStatistics = true;
                        if (i < parts.Length)
                        {
                            var w = parts[i].ToUpperInvariant();
                            if (w.StartsWith("EXP")) { Settings.AutotraceStatistics = false; i++; }
                            else if (w.StartsWith("STAT")) { Settings.AutotraceExplain = false; i++; }
                        }
                    }
                    break;
                }
                case "TRIMOUT": case "TRIMSPOOL": case "TAB": case "VERIFY": case "VER": case "DEFINE": case "WRAP": case "TERMOUT": case "TERM":
                case "SQLBLANKLINES": case "UNDERLINE": case "RECSEP": case "NEWPAGE": case "ARRAYSIZE": case "TRIMS": case "MARKUP": case "SCAN":
                    V(); break;
                case "TRANSACTION": case "ROLE": return RunSql("SET " + args, false);
                default:
                    sb.Append($"SP2-0735: unknown SET option beginning \"{opt}...\"\n");
                    return sb.ToString();
            }
        }
        return sb.ToString();
    }

    string ColumnCommand(string args)
    {
        var m = Regex.Match(args.Trim(), @"^(\S+)\s*(.*)$");
        if (!m.Success) return string.Join("", Settings.Columns.Select(kv => $"COLUMN   {kv.Key} ON\nFORMAT   {kv.Value.Format}\n"));
        var name = m.Groups[1].Value.ToUpperInvariant().Trim('"');
        var rest = m.Groups[2].Value;
        if (!Settings.Columns.TryGetValue(name, out var cf)) Settings.Columns[name] = cf = new ColumnFormat();
        var fm = Regex.Match(rest, @"\bFOR(?:MAT)?\s+(\S+)", RegexOptions.IgnoreCase);
        if (fm.Success) cf.Format = fm.Groups[1].Value.Trim('\'', '"');
        var hm = Regex.Match(rest, @"\bHEA(?:DING)?\s+(?:'([^']*)'|""([^""]*)""|(\S+))", RegexOptions.IgnoreCase);
        if (hm.Success) cf.Heading = hm.Groups[1].Success ? hm.Groups[1].Value : hm.Groups[2].Success ? hm.Groups[2].Value : hm.Groups[3].Value;
        if (Regex.IsMatch(rest, @"\bCLE(AR)?\b", RegexOptions.IgnoreCase)) Settings.Columns.Remove(name);
        return "";
    }

    string Variable(string args)
    {
        var m = Regex.Match(args.Trim(), @"^(\w+)\s+(.+)$");
        if (!m.Success)
        {
            var sb = new StringBuilder();
            foreach (var (k, t) in Session.BindTypes) sb.Append($"\nvariable   {k}\ndatatype   {t.Display()}\n");
            return sb.ToString();
        }
        var name = m.Groups[1].Value.ToUpperInvariant();
        var typeText = m.Groups[2].Value.Trim();
        var init = Regex.Match(typeText, @"^(.*?)\s*=\s*(.+)$");
        object initVal = null;
        if (init.Success) { typeText = init.Groups[1].Value; initVal = init.Groups[2].Value.Trim('\''); }
        try
        {
            var p = new Parser(typeText);
            var dt = p.ParseDataType();
            Session.BindTypes[name] = dt;
            Session.BindVars[name] = initVal == null ? null : Val.Coerce(initVal, dt, Session, "", "", "");
            return "";
        }
        catch (OracleException) { return "Usage: VAR[IABLE] [ <variable> [ NUMBER | CHAR | CHAR (n [CHAR|BYTE]) |\n                    VARCHAR2 (n [CHAR|BYTE]) | NCHAR | NCHAR (n) |\n                    NVARCHAR2 (n) | CLOB | NCLOB | BLOB | BFILE |\n                    REFCURSOR | BINARY_FLOAT | BINARY_DOUBLE | BOOLEAN ] ]\n"; }
    }

    string Print(string args)
    {
        var names = Regex.Split(args.Trim(), @"\s+").Where(x => x.Length > 0).Select(x => x.TrimStart(':').ToUpperInvariant()).ToList();
        if (names.Count == 0) names = Session.BindTypes.Keys.ToList();
        var sb = new StringBuilder();
        foreach (var n in names)
        {
            if (!Session.BindTypes.TryGetValue(n, out var t)) { sb.Append($"SP2-0552: Bind variable \"{n}\" not declared.\n"); continue; }
            var rs = new ResultSet { Names = { n }, Types = { t } };
            rs.Rows.Add(new[] { Session.BindVars.GetValueOrDefault(n) });
            var saveFb = Settings.Feedback;
            Settings.Feedback = 0;
            sb.Append(SqlPlusFormatter.FormatQuery(rs, Settings, Session));
            Settings.Feedback = saveFb;
        }
        return sb.ToString();
    }

    public void Close()
    {
        Server.SessionResumed -= OnResumed;
        if (Session.Connected) Server.Disconnect(Session);
    }
}
