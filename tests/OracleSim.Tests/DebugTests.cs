using OracleSim.Engine;

namespace OracleSim.Tests;

/// <summary>開発時の確認用: 環境変数 ORASIM_DEBUG_SQL のファイルを実行し、出力を一時フォルダに書く。</summary>
public class DebugTests
{
    [Fact]
    public void Dump()
    {
        var file = Environment.GetEnvironmentVariable("ORASIM_DEBUG_SQL");
        if (string.IsNullOrEmpty(file) || !File.Exists(file)) return;
        var srv = new DbServer();
        var a = new SqlPlusSession(srv, "A");
        var sb = new System.Text.StringBuilder();
        foreach (var cmd in SqlPlusSession.SplitCommands(File.ReadAllText(file)))
        {
            sb.Append("SQL> ").Append(cmd).Append('\n');
            try { sb.Append(a.ExecuteCommand(cmd)); }
            catch (Exception e) { sb.Append("EXCEPTION: " + e).Append('\n'); }
        }
        File.WriteAllText(file + ".out", sb.ToString());
    }
}
