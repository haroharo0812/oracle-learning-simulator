using OracleSim.Engine;

namespace OracleSim.Tests;

/// <summary>テスト用のヘルパー。SYSDBA 接続済みの SQL*Plus セッションを作る。</summary>
public sealed class Sim
{
    public DbServer Server { get; } = new();
    public SqlPlusSession A { get; }

    public Sim(bool pdb = true)
    {
        A = new SqlPlusSession(Server, "A");
        A.Submit("conn / as sysdba");
        if (pdb) A.Submit("alter session set container=FREEPDB1;");
    }

    public SqlPlusSession NewSession(string label, string connect)
    {
        var s = new SqlPlusSession(Server, label);
        s.Submit(connect);
        return s;
    }

    public string Run(string sql) => A.Submit(sql);

    /// <summary>1 行 1 列の値を返す。</summary>
    public object Scalar(string sql, SqlPlusSession s = null)
    {
        s ??= A;
        var output = s.Submit(sql);
        Assert.True(s.LastError == null, $"SQL エラー: {s.LastError?.Message}\n{output}");
        Assert.NotNull(s.LastResult);
        Assert.True(s.LastResult.Rows.Count > 0, "行がない: " + sql);
        return s.LastResult.Rows[0][0];
    }

    public List<object[]> Rows(string sql, SqlPlusSession s = null)
    {
        s ??= A;
        var output = s.Submit(sql);
        Assert.True(s.LastError == null, $"SQL エラー: {s.LastError?.Message}\n{output}");
        return s.LastResult.Rows;
    }

    public void Ok(string sql, SqlPlusSession s = null)
    {
        s ??= A;
        var output = s.Submit(sql);
        Assert.True(s.LastError == null, $"SQL エラー: {s.LastError?.Message}\n{output}");
    }

    public OracleException Fail(string sql, int code, SqlPlusSession s = null)
    {
        s ??= A;
        var output = s.Submit(sql);
        Assert.True(s.LastError != null, $"エラーにならなかった: {sql}\n{output}");
        Assert.Equal(code, s.LastError.Code);
        return s.LastError;
    }
}
