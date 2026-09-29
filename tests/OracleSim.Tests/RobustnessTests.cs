using OracleSim.Engine;
using Xunit.Abstractions;

namespace OracleSim.Tests;

/// <summary>
/// 学習者が打ちそうな多様な入力(正しいもの・間違ったもの)を流し、シミュレーター内部の例外
/// (Oracle のエラーではないクラッシュ)が起きないことを確かめる。
/// </summary>
public class RobustnessTests
{
    readonly ITestOutputHelper _out;
    public RobustnessTests(ITestOutputHelper o) { _out = o; }

    static readonly string[] Inputs =
    {
        "conn / as sysdba", "show user", "show con_name", "show pdbs", "show sga", "show parameter db_block", "show parameter", "show release", "show all",
        "select * from v$version;", "select * from v$instance;", "select * from v$database;", "select * from v$datafile;", "select * from v$log;",
        "select * from v$logfile;", "select * from v$controlfile;", "select * from v$parameter where name like 'sga%';", "select * from v$sga;",
        "select * from v$sgainfo;", "select * from v$bgprocess;", "select * from v$process;", "select * from v$session;", "select * from v$pdbs;",
        "select * from v$containers;", "select * from v$tempfile;", "select * from v$archived_log;", "select * from v$transaction;", "select * from v$lock;",
        "select * from v$mystat where rownum < 5;", "select * from v$sysstat where rownum < 5;", "select * from v$nls_parameters;", "select * from v$option;",
        "select * from v$diag_alert_ext where rownum <= 3;", "select * from v$spparameter where rownum < 3;", "select * from v$recover_file;",
        "select * from dba_tablespaces;", "select * from dba_data_files;", "select * from dba_users;", "select * from cdb_users where rownum < 4;",
        "select * from dba_roles where rownum < 5;", "select * from dict where rownum < 5;", "select * from database_properties;", "select * from product_component_version;",
        "alter session set container = freepdb1;",
        "select * from scott.emp;", "select * from scott.dept;", "select * from scott.salgrade;", "select * from scott.bonus;",
        "select e.ename, s.grade from scott.emp e join scott.salgrade s on e.sal between s.losal and s.hisal;",
        "select deptno, job, count(*), sum(sal), avg(sal), min(hiredate), max(hiredate) from scott.emp group by deptno, job order by 1, 2;",
        "select ename, case when sal > 3000 then 'HIGH' when sal > 1500 then 'MID' else 'LOW' end lvl from scott.emp;",
        "select ename, hiredate, hiredate + 30, add_months(hiredate, 12), trunc(hiredate, 'MM'), round(hiredate, 'YYYY'), last_day(hiredate) from scott.emp where rownum <= 3;",
        "select ename, (select dname from scott.dept d where d.deptno = e.deptno) dname from scott.emp e;",
        "select * from scott.emp where deptno in (select deptno from scott.dept where loc = 'DALLAS');",
        "select * from scott.emp e where not exists (select 1 from scott.emp m where m.mgr = e.empno);",
        "select ename, sal, dense_rank() over (partition by deptno order by sal desc) dr, row_number() over (order by empno) rn, ntile(4) over (order by sal) nt from scott.emp;",
        "select ename, sal, sum(sal) over (order by empno) running, avg(sal) over (partition by job) javg, first_value(ename) over (partition by deptno order by sal desc) top1 from scott.emp;",
        "select listagg(ename, ',') within group (order by ename) from scott.emp where deptno = 10;",
        "select deptno, listagg(ename, '/') within group (order by sal desc) names from scott.emp group by deptno;",
        "select lpad(' ', 2*(level-1)) || ename tree, level, connect_by_isleaf from scott.emp start with mgr is null connect by prior empno = mgr;",
        "select upper(ename), lower(job), initcap(ename), length(ename), substr(ename, 2, 3), instr(ename, 'A'), replace(ename, 'A', 'a'), rpad(ename, 12, '*'), trim(' x '), ltrim('xxab', 'x') from scott.emp where rownum = 1;",
        "select nvl(comm, 0), nvl2(comm, 'Y', 'N'), coalesce(comm, mgr, 0), nullif(sal, 800), decode(deptno, 10, 'A', 20, 'B', 'C'), greatest(sal, 1000), least(sal, 1000) from scott.emp;",
        "select to_char(sal, '$99,999.00'), to_char(hiredate, 'YYYY/MM/DD DY'), to_char(sysdate, 'Day Month YYYY'), to_number('1,234', '9,999'), to_date('2024-05-01', 'YYYY-MM-DD') from scott.emp where rownum = 1;",
        "select extract(year from hiredate), extract(month from hiredate), months_between(sysdate, hiredate) from scott.emp where rownum < 3;",
        "select mod(10, 3), power(2, 10), sqrt(16), abs(-5), ceil(1.2), floor(1.8), round(1234.567, -2), trunc(1234.567, 1), sign(-3) from dual;",
        "select regexp_substr('abc123def', '[0-9]+'), regexp_replace('a-b-c', '-', '+'), regexp_count('banana', 'a'), regexp_instr('hello', 'l') from dual;",
        "select sysdate, systimestamp, current_date, localtimestamp, user, uid from dual;",
        "select sys_context('USERENV', 'CON_NAME'), sys_context('USERENV', 'SESSION_USER'), sys_context('USERENV', 'DB_NAME') from dual;",
        "select * from scott.emp order by comm nulls first;", "select * from scott.emp order by 2 desc;", "select distinct job from scott.emp;",
        "select count(distinct job) from scott.emp;", "select job from scott.emp union select 'X' from dual order by 1;",
        "select * from (select ename, sal from scott.emp order by sal desc) where rownum <= 3;",
        "select * from scott.emp offset 5 rows fetch next 3 rows only;", "select * from scott.emp fetch first 10 percent rows only;",
        "with t as (select deptno, sum(sal) s from scott.emp group by deptno) select * from t where s > 9000;",
        "select * from scott.emp natural join scott.dept where rownum < 3;",
        "select d.dname, e.ename from scott.dept d full outer join scott.emp e on e.deptno = d.deptno;",
        "select d.dname, e.ename from scott.emp e right join scott.dept d on e.deptno = d.deptno;",
        "select count(*) from scott.emp cross join scott.dept;",
        "create table t_r (id number primary key, name varchar2(20) not null, amt number(10,2) default 0, created date default sysdate, flag boolean);",
        "insert into t_r (id, name) values (1, 'a');", "insert into t_r values (2, 'b', 10.5, sysdate, true);", "insert into t_r select 3, 'c', 1, sysdate, false from dual;",
        "insert into t_r (id, name) values (1, 'dup');", "insert into t_r (id) values (9);", "insert into t_r (id, name, amt) values (10, 'x', 'abc');",
        "update t_r set amt = amt + 1 where id = 1;", "update t_r set name = null where id = 2;", "update t_r set (name, amt) = (select 'z', 99 from dual) where id = 3;",
        "delete from t_r where id = 3;", "merge into t_r t using (select 4 id, 'm' name from dual) s on (t.id = s.id) when not matched then insert (id, name) values (s.id, s.name);",
        "select * from t_r;", "commit;", "rollback;", "savepoint x;", "rollback to x;",
        "alter table t_r add (note varchar2(100));", "alter table t_r modify (note varchar2(200));", "alter table t_r rename column note to memo;",
        "alter table t_r drop column memo;", "alter table t_r add constraint t_r_amt_chk check (amt >= 0);", "alter table t_r disable constraint t_r_amt_chk;",
        "alter table t_r enable constraint t_r_amt_chk;", "comment on table t_r is 'test';", "comment on column t_r.name is '名前';",
        "create index t_r_ix on t_r(name);", "create unique index t_r_uix on t_r(name);", "drop index t_r_ix;",
        "create view v_r as select id, name from t_r;", "select * from v_r;", "insert into v_r values (20, 'via view');", "create or replace view v_r as select id from t_r;",
        "create sequence s_r start with 100 increment by 10;", "select s_r.nextval, s_r.currval from dual;", "alter sequence s_r increment by 5;", "select s_r.nextval from dual;",
        "create table t_r2 as select * from t_r where 1 = 0;", "desc t_r2", "truncate table t_r2;", "rename t_r2 to t_r3;", "drop table t_r3 purge;",
        "create table t_fk (id number, rid number references t_r);", "insert into t_fk values (1, 999);", "drop table t_r;", "drop table t_fk;",
        "select * from user_tables;", "select * from user_tab_columns where table_name = 'T_R';", "select * from user_constraints;", "select * from user_indexes;",
        "select * from user_objects;", "select * from user_views;", "select * from user_sequences;", "select * from user_source;", "select * from session_privs where rownum < 5;",
        "select * from session_roles;", "select * from tab;", "select * from cat;", "select * from recyclebin;", "select * from user_recyclebin;",
        "select * from all_users where rownum < 3;", "select * from all_tables where owner = 'SCOTT';", "select * from user_segments;", "select * from dba_free_space where rownum < 3;",
        "select * from nls_session_parameters;", "select * from user_ts_quotas;", "select * from dba_sys_privs where grantee = 'SCOTT';", "select * from dba_role_privs where grantee = 'SCOTT';",
        "set serveroutput on",
        "declare\n  x number := 0;\nbegin\n  while x < 3 loop\n    x := x + 1;\n  end loop;\n  dbms_output.put_line(x);\nend;\n/",
        "begin\n  raise_application_error(-20001, 'custom error');\nend;\n/",
        "declare\n  e exception;\nbegin\n  raise e;\nexception\n  when e then dbms_output.put_line('caught');\nend;\n/",
        "declare\n  v varchar2(3);\nbegin\n  v := 'too long';\nend;\n/",
        "begin\n  for r in (select ename from scott.emp where rownum <= 2) loop\n    dbms_output.put_line(r.ename);\n  end loop;\nend;\n/",
        "declare\n  v scott.emp%rowtype;\nbegin\n  select * into v from scott.emp where empno = 7839;\n  dbms_output.put_line(v.ename || ' ' || v.sal);\nend;\n/",
        "declare\n  n number;\nbegin\n  n := 1 / 0;\nexception\n  when zero_divide then dbms_output.put_line('div0');\n  when others then dbms_output.put_line(sqlerrm);\nend;\n/",
        "begin\n  execute immediate 'create table t_dyn (x number)';\n  execute immediate 'insert into t_dyn values (1)';\nend;\n/",
        "select * from t_dyn;", "drop table t_dyn;",
        "variable v number", "exec :v := 10", "print v", "select :v * 2 from dual;",
        "select * from table(dbms_xplan.display);", "explain plan for select * from scott.emp e join scott.dept d on e.deptno = d.deptno;",
        "select plan_table_output from table(dbms_xplan.display());",
        "set autotrace on", "select count(*) from scott.emp;", "set autotrace off",
        "set timing on", "select 1 from dual;", "set timing off",
        "column ename format a8", "select ename from scott.emp where rownum < 3;", "clear columns", "set linesize 200 pagesize 50", "set feedback on", "set heading off",
        "select ename from scott.emp where rownum < 3;", "set heading on", "set null (null)", "select comm from scott.emp where rownum < 3;", "set null ''",
        "select json_object('a' value 1, 'b' value 'x') from dual;", "select json_array(1, 2, 'x') from dual;", "select json_serialize('{\"a\":[1,2]}' pretty) from dual;",
        "select to_vector('[1,2,3]'), vector_dimension_count(to_vector('[1,2,3]')), vector_distance(to_vector('[1,0]'), to_vector('[0,1]'), euclidean) from dual;",
        "select * from (values (1, 'a'), (2, 'b')) v(id, name);", "select 1 where true;", "select true, false, not true from dual;",
        "select dump('abc'), dump(sysdate), vsize('abc') from dual;", "select ora_hash('x'), standard_hash('x') from dual;", "select sys_guid() from dual;",
        "select * from scott.emp as of scn 1;", "select timestamp_to_scn(systimestamp) from dual;",
        "select", "selec * from dual;", "select * from;", "select * from dual where;", "insert into;", "update scott.emp set;", "create table (;", "drop;",
        "select 'unterminated from dual;", "select (1 from dual;", "select 1 from dual dual dual;", "select sum(sal) from scott.emp where sum(sal) > 0;",
        "select ename from scott.emp group by deptno;", "select * from scott.emp where rownum > 'a';", "select to_date('2024-13-45', 'YYYY-MM-DD') from dual;",
        "select * from scott.emp e, scott.dept d where e.deptno = d.deptno and ename like 'S%' escape '\\';",
        "alter system set undo_retention = 1800;", "alter system set sga_target = 999G;", "alter system set nosuch = 1;", "alter session set nls_date_format = 'YYYY-MM-DD';",
        "select sysdate from dual;", "alter session set nls_date_format = 'DD-MON-RR';",
        "alter session set container = cdb$root;", "alter system checkpoint;", "alter system switch logfile;", "alter system flush buffer_cache;", "archive log list",
        "create pluggable database p9 admin user a identified by b;", "alter pluggable database p9 open;", "alter pluggable database p9 close immediate;", "drop pluggable database p9 including datafiles;",
        "create user c##gl identified by x container=all;", "grant create session to c##gl container=all;", "drop user c##gl cascade;",
        "create tablespace ts_x datafile '/opt/oracle/oradata/FREE/ts_x01.dbf' size 20m;", "alter tablespace ts_x offline;", "alter tablespace ts_x online;", "drop tablespace ts_x including contents and datafiles;",
        "shutdown transactional", "startup restrict", "alter system disable restricted session;", "startup force", "shutdown abort", "startup nomount", "select * from v$instance;",
        "select * from dba_users;", "alter database mount;", "select * from v$database;", "alter database open read only;", "shutdown immediate", "startup",
        "disconnect", "select * from dual;", "conn scott/tiger", "conn scott/tiger@nosuchpdb", "conn scott/tiger@localhost:1521/freepdb1",
        "select * from v$session;", "show parameter sga", "shutdown", "exit", "select 1 from dual;", "@script.sql", "!ls", "help", "l", "r", "/",
    };

    /// <summary>開発時の目視確認用: ORASIM_DUMP=ファイル名 のとき、全入力と出力を書き出す。</summary>
    [Fact]
    public void 出力の書き出し()
    {
        var path = Environment.GetEnvironmentVariable("ORASIM_DUMP");
        if (string.IsNullOrEmpty(path)) return;
        var srv = new DbServer();
        var s = new SqlPlusSession(srv, "A");
        var sb = new System.Text.StringBuilder();
        foreach (var input in Inputs) sb.Append("SQL> ").Append(input).Append('\n').Append(s.Submit(input));
        File.WriteAllText(path, sb.ToString());
    }

    [Fact]
    public void 多様な入力で内部例外が起きない()
    {
        var srv = new DbServer();
        var s = new SqlPlusSession(srv, "A");
        var rman = new RmanSession(srv);
        var failures = new List<string>();
        foreach (var input in Inputs)
        {
            try
            {
                var o = s.Submit(input);
                if (o.Contains("内部エラー")) failures.Add($"{input} => {o}");
            }
            catch (Exception e) when (e is not Xunit.Sdk.XunitException)
            {
                failures.Add($"{input} => {e.GetType().Name}: {e.Message}\n{e.StackTrace?.Split('\n').FirstOrDefault(l => l.Contains("OracleSim"))}");
            }
        }
        foreach (var f in failures) _out.WriteLine(f);
        Assert.True(failures.Count == 0, $"{failures.Count} 件の内部例外:\n" + string.Join("\n---\n", failures.Take(15)));
    }

    static readonly string[] RmanInputs =
    {
        "show all;", "report schema;", "list backup;", "list backup summary;", "list archivelog all;", "report need backup;", "report obsolete;",
        "backup database;", "backup tablespace users;", "backup datafile 7;", "backup archivelog all;", "configure retention policy to redundancy 2;",
        "configure controlfile autobackup off;", "configure device type disk backup type to compressed backupset;", "crosscheck backup;", "crosscheck archivelog all;",
        "validate database;", "restore database preview;", "restore database validate;", "delete noprompt obsolete;", "list failure;", "advise failure;",
        "run { allocate channel c1 device type disk; backup database; release channel c1; }", "sql 'alter system switch logfile';", "alter system checkpoint;",
        "select name from v$database;", "shutdown immediate;", "startup mount;", "backup database;", "alter database archivelog;", "alter database open;",
        "backup database plus archivelog;", "delete noprompt archivelog all;", "restore datafile 19;", "recover datafile 19;", "restore tablespace freepdb1:users;",
        "restore pluggable database freepdb1;", "recover pluggable database freepdb1;", "restore controlfile from autobackup;", "nosuch command;", "exit;",
    };

    [Fact]
    public void RMANの多様な入力で内部例外が起きない()
    {
        var srv = new DbServer();
        var rman = new RmanSession(srv);
        var failures = new List<string>();
        foreach (var input in RmanInputs)
        {
            try { rman.Execute(input); }
            catch (Exception e) when (e is not Xunit.Sdk.XunitException)
            {
                failures.Add($"{input} => {e.GetType().Name}: {e.Message}\n{e.StackTrace?.Split('\n').FirstOrDefault(l => l.Contains("OracleSim"))}");
            }
        }
        foreach (var f in failures) _out.WriteLine(f);
        Assert.True(failures.Count == 0, $"{failures.Count} 件の内部例外:\n" + string.Join("\n---\n", failures.Take(15)));
    }
}
