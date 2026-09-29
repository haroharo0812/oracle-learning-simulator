using OracleSim.Engine;

namespace OracleSim.Tests;

/// <summary>トランザクション・読み取り一貫性・ロック・デッドロック。</summary>
public class TransactionTests
{
    static (Sim sim, SqlPlusSession a, SqlPlusSession b) TwoSessions()
    {
        var sim = new Sim();
        var a = sim.NewSession("A", "conn scott/tiger@localhost/freepdb1");
        var b = sim.NewSession("B", "conn scott/tiger@localhost/freepdb1");
        return (sim, a, b);
    }

    [Fact]
    public void 未コミットの変更は他のセッションから見えない_読み取り一貫性()
    {
        var (sim, a, b) = TwoSessions();
        sim.Ok("update emp set sal = 9999 where ename = 'SMITH';", a);
        Assert.Equal(9999m, sim.Scalar("select sal from emp where ename = 'SMITH';", a));
        Assert.Equal(800m, sim.Scalar("select sal from emp where ename = 'SMITH';", b));
        sim.Ok("commit;", a);
        Assert.Equal(9999m, sim.Scalar("select sal from emp where ename = 'SMITH';", b));
    }

    [Fact]
    public void ロールバックで元に戻りセーブポイントまで戻せる()
    {
        var sim = new Sim();
        var a = sim.NewSession("A", "conn scott/tiger@localhost/freepdb1");
        sim.Ok("insert into dept values (50, 'TRAINING', 'TOKYO');", a);
        sim.Ok("savepoint s1;", a);
        sim.Ok("insert into dept values (60, 'AI', 'OSAKA');", a);
        Assert.Equal(6m, sim.Scalar("select count(*) from dept;", a));
        sim.Ok("rollback to s1;", a);
        Assert.Equal(5m, sim.Scalar("select count(*) from dept;", a));
        sim.Ok("rollback;", a);
        Assert.Equal(4m, sim.Scalar("select count(*) from dept;", a));
    }

    [Fact]
    public void 同じ行の更新は待機し_相手のコミットで再開する()
    {
        var (sim, a, b) = TwoSessions();
        sim.Ok("update emp set sal = sal + 100 where empno = 7369;", a);
        var outB = b.Submit("update emp set sal = sal + 1 where empno = 7369;");
        Assert.Equal("", outB);
        Assert.True(b.IsWaiting);
        Assert.Equal("enq: TX - row lock contention", b.Session.Wait.Event);
        // V$LOCK / V$SESSION でブロッカーが分かる
        var blocking = sim.Scalar($"select blocking_session from v$session where sid = {b.Session.Sid};");
        Assert.Equal((decimal)a.Session.Sid, blocking);
        string resumed = null;
        b.AsyncOutput += o => resumed = o;
        sim.Ok("commit;", a);
        Assert.False(b.IsWaiting);
        Assert.Contains("1 row updated.", resumed);
        sim.Ok("commit;", b);
        Assert.Equal(901m, sim.Scalar("select sal from emp where empno = 7369;", a));
    }

    [Fact]
    public void 待機中に送った文は再開後に続けて実行される()
    {
        var (sim, a, b) = TwoSessions();
        sim.Ok("delete from emp where empno = 7369;", a);
        var o = b.Submit("update emp set sal = 1 where empno = 7369;\nselect count(*) from emp;");
        Assert.Equal("", o);
        string resumed = null;
        b.AsyncOutput += x => resumed = x;
        sim.Ok("commit;", a);
        Assert.Contains("0 rows updated.", resumed);
        Assert.Contains("13", resumed);
    }

    [Fact]
    public void デッドロックは先に待っていた側がORA00060になる()
    {
        var (sim, a, b) = TwoSessions();
        sim.Ok("update emp set sal = 1 where empno = 7369;", a);
        sim.Ok("update emp set sal = 2 where empno = 7499;", b);
        b.Submit("update emp set sal = 3 where empno = 7369;"); // B は A を待つ
        string bOut = null;
        b.AsyncOutput += x => bOut = x;
        a.Submit("update emp set sal = 4 where empno = 7499;"); // A は B を待つ → デッドロック
        Assert.Contains("ORA-00060: deadlock detected while waiting for resource", bOut);
        Assert.True(a.IsWaiting);
        sim.Ok("rollback;", b);
        Assert.False(a.IsWaiting);
    }

    [Fact]
    public void DDLは暗黙コミットする()
    {
        var sim = new Sim();
        var a = sim.NewSession("A", "conn scott/tiger@localhost/freepdb1");
        sim.Ok("insert into dept values (70, 'X', 'Y');", a);
        sim.Ok("create table t_ddl (id number);", a);
        sim.Ok("rollback;", a);
        Assert.Equal(5m, sim.Scalar("select count(*) from dept;", a));
    }

    [Fact]
    public void 一意キーの競合は相手の確定を待つ()
    {
        var (sim, a, b) = TwoSessions();
        sim.Ok("insert into dept values (80, 'A', 'B');", a);
        Assert.Equal("", b.Submit("insert into dept values (80, 'C', 'D');"));
        string resumed = null;
        b.AsyncOutput += x => resumed = x;
        sim.Ok("commit;", a);
        Assert.Contains("ORA-00001: unique constraint (SCOTT.PK_DEPT) violated", resumed);
    }

    [Fact]
    public void SELECT_FOR_UPDATE_NOWAITはORA00054()
    {
        var (sim, a, b) = TwoSessions();
        sim.Ok("select * from emp where empno = 7369 for update;", a);
        var e = sim.Fail("select * from emp where empno = 7369 for update nowait;", 54, b);
        Assert.Contains("resource busy", e.Message);
    }

    [Fact]
    public void シリアライザブルではトランザクション開始時点のデータが見える()
    {
        var (sim, a, b) = TwoSessions();
        sim.Ok("set transaction isolation level serializable;", b);
        sim.Ok("update dept set loc = 'KYOTO' where deptno = 10;", a);
        sim.Ok("commit;", a);
        Assert.Equal("NEW YORK", sim.Scalar("select loc from dept where deptno = 10;", b));
        sim.Ok("commit;", b);
        Assert.Equal("KYOTO", sim.Scalar("select loc from dept where deptno = 10;", b));
    }

    [Fact]
    public void SHUTDOWN_ABORT後の起動でインスタンスリカバリされ未コミットは消える()
    {
        var sim = new Sim(pdb: false);
        var a = sim.NewSession("A", "conn scott/tiger@localhost/freepdb1");
        sim.Ok("update emp set sal = 0 where empno = 7369;", a);
        sim.Ok("insert into dept values (91, 'COMMITTED', 'X');", sim.NewSession("C", "conn scott/tiger@localhost/freepdb1"));
        sim.Run("shutdown abort");
        sim.Run("startup");
        Assert.Contains(sim.Server.AlertLog, x => x.Text.Contains("Beginning crash recovery"));
        var c = sim.NewSession("D", "conn scott/tiger@localhost/freepdb1");
        Assert.Equal(800m, sim.Scalar("select sal from emp where empno = 7369;", c));
    }

    [Fact]
    public void インスタンス停止中の他セッションはORA03113()
    {
        var sim = new Sim(pdb: false);
        var a = sim.NewSession("A", "conn scott/tiger@localhost/freepdb1");
        sim.Run("shutdown immediate");
        Assert.Contains("ORA-03113: end-of-file on communication channel", a.Submit("select * from dual;"));
    }

    [Fact]
    public void コミットでREDOが書き出されSCNが進む()
    {
        var sim = new Sim();
        long before = sim.Server.Scn;
        var events = new List<ArchEvent>();
        sim.Server.Activity += e => events.Add(e);
        sim.Ok("update scott.emp set sal = sal where empno = 7369;");
        sim.Ok("commit;");
        Assert.True(sim.Server.Scn > before);
        Assert.Contains(events, e => e.Kind == "LGWR");
        Assert.Contains(events, e => e.Kind == "BUFFER_DIRTY");
    }
}
