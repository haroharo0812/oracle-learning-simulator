using System.Text;
using System.Text.RegularExpressions;

namespace OracleSim.Engine;

/// <summary>学習用の実行環境(DB サーバー＋SQL*Plus セッション A/B＋RMAN)。画面とテストで共通に使う。</summary>
public sealed class LabContext
{
    public DbServer Server { get; private set; }
    public SqlPlusSession A { get; private set; }
    public SqlPlusSession B { get; private set; }
    public RmanSession Rman { get; private set; }
    public Dictionary<string, string> Vars { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>障害注入などで状態が変わったときの通知(画面の再描画用)。</summary>
    public event Action<string, string> Output; // (対象 A/B/RMAN, 出力)

    public LabContext() { Reset(); }

    /// <summary>まっさらな状態(インスタンス起動済み・SYSDBA で CDB$ROOT に接続)に戻す。</summary>
    public void Reset()
    {
        A?.Close(); B?.Close();
        Server = new DbServer();
        A = new SqlPlusSession(Server, "A");
        B = new SqlPlusSession(Server, "B");
        Rman = new RmanSession(Server);
        A.Submit("conn / as sysdba");
        Vars.Clear();
    }

    /// <summary>1 行のコマンドを対象(A/B/RMAN/!操作)に送る。戻り値は画面に出す出力。</summary>
    public (string Target, string Output) RunLine(string line)
    {
        var (target, cmd) = ParseTarget(line);
        cmd = Substitute(cmd);
        string output;
        switch (target)
        {
            case "B": output = B.Submit(cmd); break;
            case "RMAN": output = Rman.Execute(cmd); break;
            case "!": output = Fault(cmd); break;
            default: output = A.Submit(cmd); break;
        }
        // 直前の問い合わせ結果(1 行目)を {LAST} や {列名} として後の手順で使えるようにする
        var s = target == "B" ? B : A;
        if (target is "A" or "B" && s.LastResult != null && s.LastResult.Rows.Count > 0 && s.LastError == null && Regex.IsMatch(cmd, @"^\s*(select|with)\b", RegexOptions.IgnoreCase))
        {
            Vars["LAST"] = Val.ToStr(s.LastResult.Rows[0][0]) ?? "";
            for (int i = 0; i < s.LastResult.Names.Count; i++) Vars[s.LastResult.Names[i]] = Val.ToStr(s.LastResult.Rows[0][i]) ?? "";
        }
        Output?.Invoke(target, output);
        return (target, output);
    }

    /// <summary>複数行の模範解答を順に実行(SQL は ; や / で区切られた単位でまとめる)。</summary>
    public List<(string Target, string Output)> RunScript(string script)
    {
        var results = new List<(string, string)>();
        foreach (var chunk in SplitScript(script)) results.Add(RunLine(chunk));
        return results;
    }

    /// <summary>
    /// 行頭の「B>」「RMAN>」「!」で送り先を分け、同じ送り先の連続した行を SQL*Plus と同じ規則で
    /// 1 コマンドずつに分割する(複数行の SQL や PL/SQL ブロックも 1 つにまとまる)。
    /// </summary>
    public static List<string> SplitScript(string script)
    {
        var chunks = new List<string>();
        var lines = script.Replace("\r", "").Split('\n');
        string curTarget = null;
        var buf = new StringBuilder();
        void Flush()
        {
            if (curTarget == null || buf.Length == 0) { buf.Clear(); return; }
            var prefix = curTarget == "A" ? "" : curTarget + "> ";
            foreach (var cmd in SqlPlusSession.SplitCommands(buf.ToString()))
            {
                var c = cmd.Length > 0 && cmd[0] == '\u0001' ? cmd.Substring(1) : cmd;
                // PL/SQL ブロックは / を付け直して、単独で送っても実行されるようにする
                if (Regex.IsMatch(c.TrimStart(), @"^(declare|begin|create\s+(or\s+replace\s+)?(procedure|function|trigger))\b", RegexOptions.IgnoreCase)) c += "\n/";
                chunks.Add(prefix + c);
            }
            buf.Clear();
        }
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd();
            if (line.Trim().Length == 0) continue;
            var (t, body) = ParseTarget(line);
            // B> などの記号がない行は、直前の送り先の続き(PL/SQL の本文など)として扱う
            bool explicitTarget = line.StartsWith("B>", StringComparison.Ordinal) || line.StartsWith("A>", StringComparison.Ordinal) || line.StartsWith("RMAN>", StringComparison.Ordinal) || line.StartsWith("!", StringComparison.Ordinal);
            if (!explicitTarget) t = curTarget == "B" && buf.Length > 0 && !EndsComplete(buf.ToString()) ? "B" : "A";
            if (t is "!" or "RMAN")
            {
                Flush();
                curTarget = null;
                chunks.Add((t == "!" ? "!" : "RMAN> ") + body);
                continue;
            }
            if (t != curTarget) { Flush(); curTarget = t; }
            buf.Append(body).Append('\n');
        }
        Flush();
        return chunks;
    }

    static bool EndsComplete(string s)
    {
        var t = s.TrimEnd();
        return t.EndsWith(";") && !Regex.IsMatch(t, @"^\s*(declare|begin|create\s+(or\s+replace\s+)?(procedure|function|trigger))\b", RegexOptions.IgnoreCase) || t.EndsWith("\n/");
    }

    public static (string Target, string Command) ParseTarget(string line)
    {
        if (line.StartsWith("RMAN>", StringComparison.Ordinal)) return ("RMAN", line.Substring(5).Trim());
        if (line.StartsWith("B>", StringComparison.Ordinal)) return ("B", line.Substring(2).TrimStart());
        if (line.StartsWith("A>", StringComparison.Ordinal)) return ("A", line.Substring(2).TrimStart());
        if (line.StartsWith("!", StringComparison.Ordinal)) return ("!", line.Substring(1).Trim());
        return ("A", line);
    }

    string Substitute(string cmd) => Regex.Replace(cmd, @"\{(\w+)\}", m => Vars.TryGetValue(m.Groups[1].Value, out var v) ? v : m.Value);

    // ===================== 障害の注入 =====================
    /// <summary>障害を発生させる。!DATAFILE 19 / !CONTROLFILE 2 / !CRASH / !REDO など。</summary>
    public string Fault(string spec)
    {
        var p = spec.Trim().ToUpperInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        switch (p[0])
        {
            case "DATAFILE":
            {
                int no = p.Length > 1 ? int.Parse(p[1]) : 19;
                var df = Server.Datafiles.First(d => d.FileNo == no && !d.Temp);
                df.Exists = false;
                Server.Alert($"(学習用の障害注入) データファイル {df.FileNo} '{df.Name}' が OS 上から削除された");
                Server.Emit("FAULT", "SERVER", $"障害発生: データファイル {df.FileNo}({df.Name})を消失させた。このファイル上の表を読むと ORA-01116 になる", null);
                Server.NotifyChanged();
                return $"(障害を発生させました) データファイル {df.FileNo}: {df.Name} を削除しました。\n";
            }
            case "CONTROLFILE":
            {
                int no = p.Length > 1 ? int.Parse(p[1]) : 2;
                var cf = Server.ControlFiles[Math.Clamp(no - 1, 0, Server.ControlFiles.Count - 1)];
                cf.Exists = false;
                Server.Alert($"(学習用の障害注入) 制御ファイル '{cf.Name}' が OS 上から削除された");
                Server.Emit("FAULT", "SERVER", $"障害発生: 制御ファイル {cf.Name} を消失させた。次回の MOUNT で ORA-00205 になる", null);
                Server.NotifyChanged();
                return $"(障害を発生させました) 制御ファイル {cf.Name} を削除しました。\n";
            }
            case "CRASH":
            {
                // インスタンス障害(停電・プロセス強制終了)
                Server.Shutdown("ABORT", null, quietOutput: true);
                Server.Emit("FAULT", "PMON", "障害発生: インスタンスが異常終了(停電相当)。ダーティ・バッファと未コミットのトランザクションが残ったまま停止", null);
                return "(障害を発生させました) インスタンスが異常終了しました(SHUTDOWN ABORT と同じ状態)。\n";
            }
            case "RESET":
                Reset();
                return "(環境をリセットしました)\n";
            case "ENSUREOPEN":
                EnsureOpen();
                return "";
            case "ENSUREARCHIVELOG":
                EnsureOpen();
                if (!Server.ArchiveLogMode)
                    Quiet("shutdown immediate", "startup mount", "alter database archivelog;", "alter database open;");
                return "";
            case "ENSUREBACKUP":
                if (!Server.Rman.Backups.Any(b => b.Kind == "DATAFILE" && b.FileNos.Contains(19))) new RmanSession(Server).Execute("backup database plus archivelog;");
                return "";
            case "ENSUREAPP":
                EnsureOpen();
                if (Server.FindContainer("FREEPDB1").FindUser("APP") == null)
                    Quiet("alter session set container = freepdb1;", "create user app identified by App#2026 quota 100m on users;",
                          "grant db_developer_role to app;", "grant select any table on schema scott to app;");
                return "";
            case "ENSUREPRODUCTS":
                Fault("ENSUREAPP");
                if (Server.FindContainer("FREEPDB1").FindUser("APP").Objects.GetValueOrDefault("PRODUCTS") == null)
                    Quiet("alter session set container = freepdb1;",
                          "create table app.products (id number generated always as identity primary key, name varchar2(50) not null, price number(8) check (price >= 0), in_stock boolean default true);",
                          "insert into app.products (name, price) values ('ノート', 200), ('ペン', 120), ('消しゴム', 80);", "commit;");
                return "";
        }
        return $"不明な操作: {spec}\n";
    }

    void EnsureOpen()
    {
        switch (Server.State)
        {
            case InstanceState.Shutdown: Quiet("startup"); break;
            case InstanceState.NoMount: Quiet("alter database mount;", "alter database open;"); break;
            case InstanceState.Mount: Quiet("alter database open;"); break;
        }
        foreach (var d in Server.Datafiles.Where(d => !d.Exists || d.NeedsRecovery)) { d.Exists = true; d.NeedsRecovery = false; if (d.Status == "OFFLINE") d.Status = d.IsSystemFile ? "SYSTEM" : "ONLINE"; }
        foreach (var c in Server.ControlFiles) c.Exists = true;
        var pdb = Server.FindContainer("FREEPDB1");
        if (pdb != null && !pdb.IsOpen && Server.State == InstanceState.Open) Server.OpenPdb(pdb, false, null, quiet: true);
    }

    /// <summary>準備用の裏セッション(SYSDBA)で黙って実行する。</summary>
    void Quiet(params string[] cmds)
    {
        var s = new SqlPlusSession(Server, "準備");
        s.Submit("conn / as sysdba");
        foreach (var c in cmds) s.Submit(c);
        s.Close();
    }

    // ===================== 採点用ヘルパー =====================
    static string NormSql(string s) => Regex.Replace(s ?? "", @"\s+", " ").Trim().ToUpperInvariant();

    SqlPlusSession S(string who) => who == "B" ? B : A;

    /// <summary>セッションで(成功した)SQL が実行されたか。</summary>
    public bool Ran(string who, string pattern) =>
        S(who).History.Any(h => h.Ok && Regex.IsMatch(NormSql(h.Sql), pattern, RegexOptions.IgnoreCase));

    /// <summary>セッションで SQL が実行されエラーになったか。</summary>
    public bool Failed(string who, int code) => S(who).History.Any(h => h.Error?.Code == code);

    /// <summary>SQL*Plus コマンド(SHOW/CONNECT など)が実行されたか。</summary>
    public bool RanPlus(string who, string pattern) =>
        S(who).PlusHistory.Any(h => Regex.IsMatch(NormSql(h.Command), pattern, RegexOptions.IgnoreCase));

    /// <summary>RMAN コマンドが成功したか。</summary>
    public bool RanRman(string pattern) =>
        Rman.History.Any(h => h.Ok && Regex.IsMatch(NormSql(h.Command), pattern, RegexOptions.IgnoreCase));

    /// <summary>SYS 権限で値を 1 つ問い合わせる(採点専用の裏セッション)。</summary>
    public object Probe(string sql, string container = "FREEPDB1")
    {
        var s = Server.NewSession("採点");
        s.UserName = "SYS"; s.CurrentSchema = "SYS"; s.IsSysdba = true; s.Connected = true;
        s.Container = Server.FindContainer(container) ?? Server.Root;
        try
        {
            if (Server.State != InstanceState.Open || !s.Container.IsOpen) return null;
            var r = new Executor(s).Execute(Parser.ParseOne(sql));
            return r.Rows?.Rows.Count > 0 ? r.Rows.Rows[0][0] : null;
        }
        catch (OracleException) { return null; }
        finally { s.Connected = false; Server.Sessions.Remove(s); }
    }

    public object LastValue(string who)
    {
        var s = S(who);
        return s.LastResult?.Rows.Count > 0 ? s.LastResult.Rows[0][0] : null;
    }
}

/// <summary>採点結果。</summary>
public sealed record CheckResult(bool Ok, string Message = null)
{
    public static CheckResult Pass(string m = null) => new(true, m);
    public static CheckResult Fail(string m) => new(false, m);
}

public sealed class LessonStep
{
    public string Instruction;   // やること
    public string Answer;        // 模範解答(A>/B>/RMAN>/! で送り先指定)
    public string Hint;          // ヒント
    public string Explanation;   // 正解後の解説
    public Func<LabContext, CheckResult> Check;
    public string Panel;         // この手順で見てほしい画面(SQL/RMAN/ARCH/SESSIONS/ALERT)
}

public sealed class Lesson
{
    public string Id;
    public string Title;
    public string Intro;          // 概念の説明
    public string SqlServerNote;  // SQL Server 経験者向けの対比
    public string Prepare;        // 単独で始めるときの準備(模範解答と同じ書式)
    public List<LessonStep> Steps = new();
}

public sealed class Course
{
    public string Id;
    public string Title;
    public string Summary;
    public List<Lesson> Lessons = new();
}
