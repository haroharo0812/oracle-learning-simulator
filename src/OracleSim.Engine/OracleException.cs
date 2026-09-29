namespace OracleSim.Engine;

/// <summary>Oracle のエラー(ORA-nnnnn)を表す例外。23ai 以降の書式(Help: URL 付き)で表示する。</summary>
public class OracleException : Exception
{
    public int Code { get; }
    public string Prefix { get; }
    public string OraMessage { get; }
    /// <summary>ORA-03301 のような補足行(23ai の詳細メッセージ)。</summary>
    public List<string> Details { get; } = new();
    /// <summary>エラー位置(SQL 文字列内のオフセット)。不明なら -1。</summary>
    public int Position { get; set; } = -1;

    public OracleException(int code, string message, string prefix = "ORA")
        : base($"{prefix}-{code:D5}: {message}")
    {
        Code = code;
        Prefix = prefix;
        OraMessage = message;
    }

    public string HelpUrl => Prefix == "ORA"
        ? $"https://docs.oracle.com/error-help/db/ora-{Code:D5}/"
        : $"https://docs.oracle.com/error-help/db/{Prefix.ToLowerInvariant()}-{Code:D5}/";

    /// <summary>SQL*Plus が表示する形(エラー行＋Help 行)。</summary>
    public string Format()
    {
        var sb = new System.Text.StringBuilder();
        sb.Append($"{Prefix}-{Code:D5}: {OraMessage}");
        foreach (var d in Details) sb.Append('\n').Append(d);
        sb.Append("\nHelp: ").Append(HelpUrl);
        return sb.ToString();
    }
}

/// <summary>別セッションのロック待ちで文が止まったことを表す(エラーではなく待機)。</summary>
public class LockWaitException : Exception
{
    public Transaction Holder { get; }
    public string WaitEvent { get; }
    public LockWaitException(Transaction holder, string waitEvent = "enq: TX - row lock contention")
        : base("lock wait") { Holder = holder; WaitEvent = waitEvent; }
}

/// <summary>よく使う ORA エラーの生成。文言は Oracle AI Database 26ai(23.26)の表記に合わせている。</summary>
public static class Ora
{
    static string Q(string s) => "\"" + s + "\"";

    public static OracleException E(int code, string msg) => new(code, msg);

    public static OracleException TableNotExist(string schema, string name) =>
        schema == null ? new(942, "table or view does not exist")
                       : new(942, $"table or view {Q(schema)}.{Q(name)} does not exist");
    public static OracleException InvalidIdentifier(string name) => new(904, $"{Q(name)}: invalid identifier");
    public static OracleException NameInUse() => new(955, "name is already used by an existing object");
    public static OracleException MissingExpression() => new(936, "missing expression");
    public static OracleException NotProperlyEnded() => new(933, "SQL command not properly ended");
    public static OracleException MissingRightParen() => new(907, "missing right parenthesis");
    public static OracleException MissingLeftParen() => new(906, "missing left parenthesis");
    public static OracleException InvalidSql() => new(900, "invalid SQL statement");
    public static OracleException MissingKeyword() => new(905, "missing keyword");
    public static OracleException FromNotFound() => new(923, "FROM keyword not found where expected");
    public static OracleException InsufficientPrivileges() => new(1031, "insufficient privileges");
    public static OracleException NotAvailable() => new(1034, "The Oracle instance is not available for use. Start the instance.");
    public static OracleException NotOpen() => new(1109, "database not open");
    public static OracleException NotMounted() => new(1507, "database not mounted");
    public static OracleException InvalidNumber(string s)
    {
        // 23ai 以降: 最初の不正な文字を示し、詳細行 ORA-03302 に元の文字列を出す
        var t = s ?? "";
        char bad = t.FirstOrDefault(c => !(char.IsDigit(c) || c is '+' or '-' or '.' or ' ' or 'e' or 'E'));
        var e = new OracleException(1722, $"unable to convert string value containing '{(bad == '\0' ? t : bad.ToString())}' to a number:");
        e.Details.Add($"ORA-03302: (ORA-01722 details) invalid string value: {t}");
        return e;
    }
    public static OracleException DivideByZero() => new(1476, "divisor is equal to zero");
    public static OracleException NoDataFound() => new(1403, "no data found");
    public static OracleException TooManyRows() => new(1422, "exact fetch returned more than the requested number of rows (1)");
    public static OracleException Deadlock() => new(60, "deadlock detected while waiting for resource");
    public static OracleException ResourceBusy() => new(54, "resource busy and acquire with NOWAIT specified or timeout expired");
    public static OracleException CannotInsertNull(string s, string t, string c) =>
        new(1400, $"cannot insert NULL into ({Q(s)}.{Q(t)}.{Q(c)})");
    public static OracleException CannotUpdateToNull(string s, string t, string c) =>
        new(1407, $"cannot update ({Q(s)}.{Q(t)}.{Q(c)}) to NULL");
    public static OracleException ValueTooLarge(string s, string t, string c, int actual, int max) =>
        new(12899, $"value too large for column {Q(s)}.{Q(t)}.{Q(c)} (actual: {actual}, maximum: {max})");
    public static OracleException PrecisionTooLarge() => new(1438, "value larger than specified precision allowed for this column");
    public static OracleException NotSingleGroup() => new(937, "not a single-group group function");
    public static OracleException NotGroupByExpr(string expr) =>
        new(979, $"{Q(expr)}: must appear in the GROUP BY clause or be used in an aggregate function");
    public static OracleException GroupFunctionNotAllowed() => new(934, "group function is not allowed here");
    public static OracleException UserNotExist(string u) => new(1918, $"user '{u}' does not exist");
    public static OracleException InvalidLogon() => new(1017, "invalid credential or not authorized; logon denied");
    public static OracleException InconsistentTypes(string expected, string got) =>
        new(932, $"inconsistent datatypes: expected {expected} got {got}");
    public static OracleException PdbNotExist(string name) => new(65011, $"Pluggable database {name} does not exist.");
    public static OracleException SequenceNotExist(string s, string n) => new(2289, "sequence does not exist");
    public static OracleException CurrvalNotDefined(string s, string n) =>
        new(8002, $"sequence {n}.CURRVAL is not yet defined in this session");
    public static OracleException QuotedStringNotTerminated() => new(1756, "quoted string not properly terminated");
    public static OracleException InvalidCharacter() => new(911, "invalid character");
    public static OracleException LiteralFormat() => new(1861, "literal does not match format string");
    public static OracleException ColumnAmbiguous(string c) => new(918, $"column ambiguously specified - appears in {c}");
}
