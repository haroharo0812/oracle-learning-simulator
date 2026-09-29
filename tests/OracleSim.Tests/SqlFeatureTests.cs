using OracleSim.Engine;

namespace OracleSim.Tests;

/// <summary>SQL の機能(結合・集計・分析関数・階層問合せ・23ai の新構文)。</summary>
public class SqlFeatureTests
{
    static Sim Scott()
    {
        var sim = new Sim();
        sim.Ok("alter session set current_schema = scott;");
        return sim;
    }

    [Fact]
    public void 内部結合と外部結合()
    {
        var sim = Scott();
        Assert.Equal(14m, sim.Scalar("select count(*) from emp e join dept d on e.deptno = d.deptno;"));
        var rows = sim.Rows("select d.dname, count(e.empno) cnt from dept d left join emp e on e.deptno = d.deptno group by d.dname order by d.dname;");
        Assert.Equal(new object[] { "OPERATIONS", 0m }, rows.First(r => (string)r[0] == "OPERATIONS"));
        Assert.Equal(14m, sim.Scalar("select count(*) from emp natural join dept;"));
        Assert.Equal(14m, sim.Scalar("select count(*) from emp join dept using (deptno);"));
    }

    [Fact]
    public void GROUP_BYとHAVINGと23aiの別名()
    {
        var sim = Scott();
        var rows = sim.Rows("select deptno as d, sum(sal) total from emp group by d having sum(sal) > 9000 order by d;");
        Assert.Equal(2, rows.Count);
        Assert.Equal(10875m, rows[0][1]);
        Assert.Equal(9400m, rows[1][1]);
    }

    [Fact]
    public void 分析関数()
    {
        var sim = Scott();
        var rows = sim.Rows("select ename, sal, rank() over (order by sal desc) rk, sum(sal) over (partition by deptno) dept_total from emp order by sal desc, ename fetch first 3 rows only;");
        Assert.Equal("KING", rows[0][0]);
        Assert.Equal(1m, rows[0][2]);
        Assert.Equal(2m, rows[1][2]);
        Assert.Equal(2m, rows[2][2]);
        Assert.Equal(8750m, rows[0][3]);
        var lag = sim.Rows("select empno, lag(sal) over (order by empno) prev from emp order by empno fetch first 2 rows only;");
        Assert.Null(lag[0][1]);
        Assert.Equal(800m, lag[1][1]);
    }

    [Fact]
    public void 階層問合せ()
    {
        var sim = Scott();
        var rows = sim.Rows("select level, ename, sys_connect_by_path(ename, '/') path from emp start with mgr is null connect by prior empno = mgr order siblings by ename;");
        Assert.Equal(14, rows.Count);
        Assert.Equal("/KING", rows[0][2]);
        Assert.Equal(1m, rows[0][0]);
        Assert.Contains(rows, r => (string)r[2] == "/KING/JONES/SCOTT/ADAMS" && (decimal)r[0] == 4m);
    }

    [Fact]
    public void 再帰WITHとCTE()
    {
        var sim = Scott();
        var n = sim.Scalar("with r (n) as (select 1 from dual union all select n + 1 from r where n < 10) select sum(n) from r;");
        Assert.Equal(55m, n);
        Assert.Equal(3m, sim.Scalar("with d as (select deptno from emp group by deptno) select count(*) from d;"));
    }

    [Fact]
    public void 副問合せ_相関_EXISTS_IN_ANY()
    {
        var sim = Scott();
        Assert.Equal(6m, sim.Scalar("select count(*) from emp e where sal > (select avg(sal) from emp x where x.deptno = e.deptno);"));
        Assert.Equal(3m, sim.Scalar("select count(*) from dept d where exists (select 1 from emp e where e.deptno = d.deptno);"));
        Assert.Equal(1m, sim.Scalar("select count(*) from dept where deptno not in (select deptno from emp);"));
        Assert.Equal(1m, sim.Scalar("select count(*) from emp where sal > all (select sal from emp where deptno = 20);"));
    }

    [Fact]
    public void 集合演算()
    {
        var sim = Scott();
        Assert.Equal(6m, sim.Scalar("select count(*) from (select job from emp union select 'X' from dual);"));
        Assert.Equal(1m, sim.Scalar("select count(*) from (select deptno from dept minus select deptno from emp);"));
        Assert.Equal(3m, sim.Scalar("select count(*) from (select deptno from dept intersect select deptno from emp);"));
    }

    [Fact]
    public void 関数_文字列_数値_日付_NULL()
    {
        var sim = Scott();
        Assert.Equal("Hello World", sim.Scalar("select initcap('hello world') from dual;"));
        Assert.Equal("00042", sim.Scalar("select lpad(42, 5, '0') from dual;"));
        Assert.Equal(3.14m, sim.Scalar("select round(3.14159, 2) from dual;"));
        Assert.Equal(" 1,234.50", sim.Scalar("select to_char(1234.5, '9,999.99') from dual;"));
        Assert.Equal("2024-03-31", sim.Scalar("select to_char(add_months(date '2024-01-31', 2), 'YYYY-MM-DD') from dual;"));
        Assert.Equal("NULL", sim.Scalar("select nvl(null, 'NULL') from dual;"));
        Assert.Null(sim.Scalar("select '' from dual;"));
        Assert.Equal("B", sim.Scalar("select decode(2, 1, 'A', 2, 'B', 'C') from dual;"));
        Assert.Equal("ab", sim.Scalar("select 'a' || null || 'b' from dual;"));
        Assert.Equal(2m, sim.Scalar("select months_between(date '2024-03-15', date '2024-01-15') from dual;"));
        Assert.Equal("Typ=2 Len=2: 193,2", sim.Scalar("select dump(1) from dual;"));
    }

    [Fact]
    public void ROWNUMは条件を満たした行に順に付く()
    {
        var sim = Scott();
        Assert.Equal(3m, sim.Scalar("select count(*) from emp where rownum <= 3;"));
        Assert.Equal(0m, sim.Scalar("select count(*) from emp where rownum > 1;"));
    }

    [Fact]
    public void FETCH_FIRST_WITH_TIESとOFFSET()
    {
        var sim = Scott();
        Assert.Equal(3, sim.Rows("select ename from emp order by sal desc fetch first 2 rows with ties;").Count);
        Assert.Equal(2, sim.Rows("select ename from emp order by empno offset 12 rows;").Count);
    }

    [Fact]
    public void BOOLEAN型とIF_NOT_EXISTSと23aiのUPDATE_FROM()
    {
        var sim = Scott();
        sim.Ok("create table if not exists flags (id number, ok boolean);");
        sim.Ok("create table if not exists flags (id number, ok boolean);");
        sim.Ok("insert into flags values (1, true), (2, false), (3, null);");
        Assert.Equal(1m, sim.Scalar("select count(*) from flags where ok;"));
        Assert.Equal(1m, sim.Scalar("select count(*) from flags where ok is false;"));
        sim.Ok("create table bonus2 as select empno, 0 amt from emp;");
        sim.Ok("update bonus2 b set amt = e.sal * 0.1 from emp e where e.empno = b.empno;");
        Assert.Equal(80m, sim.Scalar("select amt from bonus2 where empno = 7369;"));
    }

    [Fact]
    public void IDENTITY列とDEFAULT_ON_NULLと順序()
    {
        var sim = Scott();
        sim.Ok("create table orders (id number generated always as identity, item varchar2(20), qty number default on null 1);");
        sim.Ok("insert into orders (item, qty) values ('pen', null);");
        sim.Ok("insert into orders (item) values ('book');");
        var rows = sim.Rows("select id, item, qty from orders order by id;");
        Assert.Equal(1m, rows[0][0]);
        Assert.Equal(2m, rows[1][0]);
        Assert.Equal(1m, rows[0][2]);
        sim.Fail("insert into orders (id, item) values (99, 'x');", 32795);
    }

    [Fact]
    public void MERGE文()
    {
        var sim = Scott();
        sim.Ok("create table dept2 as select * from dept where deptno <= 20;");
        sim.Ok("merge into dept2 t using dept s on (t.deptno = s.deptno) when matched then update set t.loc = lower(s.loc) when not matched then insert values (s.deptno, s.dname, s.loc);");
        Assert.Equal(4m, sim.Scalar("select count(*) from dept2;"));
        Assert.Equal("new york", sim.Scalar("select loc from dept2 where deptno = 10;"));
    }

    [Fact]
    public void ビューとWITH_READ_ONLY()
    {
        var sim = Scott();
        sim.Ok("create view v_emp10 as select empno, ename, sal from emp where deptno = 10;");
        Assert.Equal(3m, sim.Scalar("select count(*) from v_emp10;"));
        sim.Ok("update v_emp10 set sal = sal + 1 where empno = 7934;");
        Assert.Equal(1301m, sim.Scalar("select sal from emp where empno = 7934;"));
        sim.Ok("create or replace view v_ro as select * from dept with read only;");
        sim.Fail("delete from v_ro;", 42399);
    }

    [Fact]
    public void 実行計画と索引()
    {
        var sim = Scott();
        sim.Ok("explain plan for select * from emp where empno = 7839;");
        var plan = string.Join("\n", sim.Rows("select * from table(dbms_xplan.display);").Select(r => r[0]));
        Assert.Contains("INDEX UNIQUE SCAN", plan);
        Assert.Contains("PK_EMP", plan);
        sim.Ok("explain plan for select * from emp where ename = 'KING';");
        plan = string.Join("\n", sim.Rows("select * from table(dbms_xplan.display);").Select(r => r[0]));
        Assert.Contains("TABLE ACCESS FULL", plan);
        sim.Ok("create index emp_ename_ix on emp(ename);");
        sim.Ok("explain plan for select * from emp where ename = 'KING';");
        plan = string.Join("\n", sim.Rows("select * from table(dbms_xplan.display);").Select(r => r[0]));
        Assert.Contains("INDEX RANGE SCAN", plan);
    }

    [Fact]
    public void AUTOTRACEと統計()
    {
        var sim = Scott();
        sim.Run("set autotrace traceonly");
        var o = sim.Run("select * from emp;");
        Assert.Contains("14 rows selected.", o);
        Assert.Contains("Execution Plan", o);
        Assert.Contains("consistent gets", o);
    }

    [Fact]
    public void DESCとSHOW_PARAMETERとVIEW列()
    {
        var sim = new Sim();
        Assert.Contains("sga_target                           big integer 1536M", sim.Run("show parameter sga_target"));
        var o = sim.Run("desc scott.emp");
        Assert.Contains(" EMPNO                                     NOT NULL NUMBER(4)", o);
        Assert.Contains(" SAL                                                NUMBER(7,2)", o);
    }
}
