using OracleSim.Engine;

namespace OracleSim.Tests;

/// <summary>PL/SQL・フラッシュバック・RMAN・26ai の新機能・マルチテナント。</summary>
public class AdvancedFeatureTests
{
    // ===================== PL/SQL =====================
    [Fact]
    public void 無名ブロックとDBMS_OUTPUT()
    {
        var sim = new Sim();
        sim.Run("set serveroutput on");
        var o = sim.Run("begin\n  for i in 1..3 loop\n    dbms_output.put_line('i=' || i);\n  end loop;\nend;\n/");
        Assert.Equal("i=1\ni=2\ni=3\n\nPL/SQL procedure successfully completed.\n\n", o);
    }

    [Fact]
    public void SELECT_INTOと例外処理()
    {
        var sim = new Sim();
        sim.Run("set serveroutput on");
        var o = sim.Run(@"declare
  v_sal scott.emp.sal%type;
begin
  select sal into v_sal from scott.emp where empno = 9999;
exception
  when no_data_found then
    dbms_output.put_line('not found');
end;
/");
        Assert.Contains("not found", o);
        var err = sim.Run(@"declare
  v number;
begin
  select sal into v from scott.emp;
end;
/");
        Assert.Contains("ORA-01422: exact fetch returned more than the requested number of rows (1)\nHelp: https://docs.oracle.com/error-help/db/ora-01422/", err);
        Assert.StartsWith("declare\n*\nERROR at line 1:", err);
    }

    [Fact]
    public void プロシージャとファンクションとOUT引数()
    {
        var sim = new Sim();
        sim.Ok("alter session set current_schema = scott;");
        Assert.Contains("Procedure created.", sim.Run(@"create or replace procedure raise_sal(p_empno in number, p_pct in number) is
begin
  update emp set sal = sal * (1 + p_pct / 100) where empno = p_empno;
end;
/"));
        Assert.Contains("Function created.", sim.Run(@"create or replace function annual(p_sal number) return number is
begin
  return p_sal * 12;
end;
/"));
        Assert.Contains("PL/SQL procedure successfully completed.", sim.Run("exec raise_sal(7369, 10)"));
        Assert.Equal(880m, sim.Scalar("select sal from emp where empno = 7369;"));
        Assert.Equal(10560m, sim.Scalar("select annual(sal) from emp where empno = 7369;"));
        sim.Run(@"create or replace procedure get_name(p_empno in number, p_name out varchar2) is
begin
  select ename into p_name from emp where empno = p_empno;
end;
/");
        sim.Run("variable n varchar2(20)");
        sim.Run("exec get_name(7839, :n)");
        Assert.Contains("KING", sim.Run("print n"));
    }

    [Fact]
    public void トリガーでNEWを変更できる()
    {
        var sim = new Sim();
        sim.Ok("alter session set current_schema = scott;");
        sim.Ok("create table audit_t (id number, name varchar2(20), created_by varchar2(30));");
        sim.Run(@"create or replace trigger trg_audit before insert on audit_t for each row
begin
  :new.created_by := user;
  :new.name := upper(:new.name);
end;
/");
        sim.Ok("insert into audit_t (id, name) values (1, 'alice');");
        var r = sim.Rows("select name, created_by from audit_t;");
        Assert.Equal("ALICE", r[0][0]);
        Assert.Equal("SYS", r[0][1]);
    }

    [Fact]
    public void カーソルと明示的なOPEN_FETCH_CLOSE()
    {
        var sim = new Sim();
        sim.Run("set serveroutput on");
        var o = sim.Run(@"declare
  cursor c is select ename from scott.emp where deptno = 10 order by ename;
  v varchar2(20);
begin
  open c;
  loop
    fetch c into v;
    exit when c%notfound;
    dbms_output.put_line(v);
  end loop;
  dbms_output.put_line('count=' || c%rowcount);
  close c;
end;
/");
        Assert.Contains("CLARK\nKING\nMILLER\ncount=3", o);
    }

    // ===================== フラッシュバック =====================
    [Fact]
    public void ごみ箱からFLASHBACK_TABLE_TO_BEFORE_DROP()
    {
        var sim = new Sim();
        var s = sim.NewSession("S", "conn scott/tiger@localhost/freepdb1");
        sim.Ok("create table memo (id number primary key, txt varchar2(20));", s);
        sim.Ok("insert into memo values (1, 'keep me');", s);
        sim.Ok("commit;", s);
        sim.Ok("drop table memo;", s);
        var rb = sim.Rows("select original_name, type from recyclebin;", s);
        Assert.Contains(rb, r => (string)r[0] == "MEMO" && (string)r[1] == "TABLE");
        Assert.Equal("\nFlashback complete.\n\n", s.Submit("flashback table memo to before drop;"));
        Assert.Equal("keep me", sim.Scalar("select txt from memo;", s));
        // 索引名は BIN$ のまま戻る
        var idx = sim.Scalar("select index_name from user_indexes where table_name = 'MEMO';", s);
        Assert.StartsWith("BIN$", (string)idx);
    }

    [Fact]
    public void SYSのオブジェクトはごみ箱に入らない()
    {
        var sim = new Sim();
        sim.Ok("create table t1 (id number);");
        sim.Ok("drop table t1;");
        sim.Fail("flashback table t1 to before drop;", 38305);
    }

    [Fact]
    public void フラッシュバック問合せとFLASHBACK_TABLE_TO_SCN()
    {
        var sim = new Sim();
        var s = sim.NewSession("S", "conn scott/tiger@localhost/freepdb1");
        var scn = (decimal)sim.Scalar("select current_scn from v$database;");
        sim.Ok("delete from emp where deptno = 30;", s);
        sim.Ok("commit;", s);
        Assert.Equal(8m, sim.Scalar("select count(*) from emp;", s));
        Assert.Equal(14m, sim.Scalar($"select count(*) from emp as of scn {scn};", s));
        sim.Fail($"flashback table emp to scn {scn};", 8189, s);
        sim.Ok("alter table emp enable row movement;", s);
        Assert.Contains("Flashback complete.", s.Submit($"flashback table emp to scn {scn};"));
        Assert.Equal(14m, sim.Scalar("select count(*) from emp;", s));
    }

    // ===================== RMAN・障害復旧 =====================
    [Fact]
    public void NOARCHIVELOGではオンラインバックアップ不可()
    {
        var sim = new Sim(pdb: false);
        var rman = new RmanSession(sim.Server);
        var o = rman.Execute("backup database;");
        Assert.Contains("RMAN-06149: cannot BACKUP DATABASE in NOARCHIVELOG mode", o);
    }

    [Fact]
    public void データファイル消失からRESTORE_RECOVERで完全復旧()
    {
        var sim = new Sim(pdb: false);
        sim.Run("shutdown immediate");
        sim.Run("startup mount");
        sim.Ok("alter database archivelog;");
        sim.Ok("alter database open;");
        var rman = new RmanSession(sim.Server);
        var b = rman.Execute("backup database plus archivelog;");
        Assert.Contains("Finished backup at", b);
        Assert.Contains("input datafile file number=00019 name=/opt/oracle/oradata/FREE/FREEPDB1/users01.dbf", b);
        // バックアップ後の変更
        var s = sim.NewSession("S", "conn scott/tiger@localhost/freepdb1");
        sim.Ok("insert into dept values (55, 'AFTER BACKUP', 'NAGOYA');", s);
        sim.Ok("commit;", s);
        sim.Run("alter system switch logfile;");
        // 障害: FREEPDB1 の users01.dbf を消失
        sim.Server.Datafiles.First(d => d.FileNo == 19).Exists = false;
        var err = s.Submit("select * from dept;");
        Assert.Contains("ORA-01116: error in opening database file 19\nORA-01110: data file 19: '/opt/oracle/oradata/FREE/FREEPDB1/users01.dbf'\nORA-27041: unable to open file", err);
        // オンラインのままではリストアできない
        var r1 = rman.Execute("restore datafile 19;");
        Assert.Contains("ORA-19573: cannot obtain exclusive enqueue for datafile 19", r1);
        // PDB 内でオフラインにしてからリストア・リカバリ
        Assert.Contains("ORA-65046", rman.Execute("alter pluggable database freepdb1 datafile 19 offline;"));
        sim.Ok("alter session set container=freepdb1;");
        sim.Ok("alter database datafile 19 offline;");
        var r2 = rman.Execute("restore datafile 19;");
        Assert.Contains("channel ORA_DISK_1: restored backup piece 1", r2);
        var r3 = rman.Execute("recover datafile 19;");
        Assert.Contains("media recovery complete", r3);
        sim.Ok("alter database datafile 19 online;");
        var sc = sim.NewSession("S2", "conn scott/tiger@localhost/freepdb1");
        Assert.Equal("AFTER BACKUP", sim.Scalar("select dname from dept where deptno = 55;", sc));
    }

    [Fact]
    public void NOARCHIVELOGでは上書きされたREDOが無く完全リカバリできない()
    {
        var sim = new Sim(pdb: false);
        sim.Run("shutdown immediate");
        sim.Run("startup mount");
        var rman = new RmanSession(sim.Server);
        Assert.Contains("Finished backup", rman.Execute("backup database;"));
        sim.Ok("alter database open;");
        var s = sim.NewSession("S", "conn scott/tiger@localhost/freepdb1");
        sim.Ok("insert into dept values (56, 'LOST', 'X');", s);
        sim.Ok("commit;", s);
        for (int i = 0; i < 4; i++) sim.Run("alter system switch logfile;");
        sim.Run("shutdown abort");
        sim.Server.Datafiles.First(d => d.FileNo == 19).Exists = false;
        sim.Run("startup mount");
        Assert.Contains("Finished restore", rman.Execute("restore database;"));
        var r = rman.Execute("recover database;");
        Assert.Contains("RMAN-06054: media recovery requesting unknown archived log", r);
        Assert.Contains("Finished recover", rman.Execute("recover database noredo;"));
        Assert.Contains("Database altered.", sim.Run("alter database open resetlogs;"));
        var c = sim.NewSession("C", "conn scott/tiger@localhost/freepdb1");
        Assert.Equal(0m, sim.Scalar("select count(*) from dept where deptno = 56;", c));
    }

    [Fact]
    public void LIST_FAILUREは26aiでは構文エラー()
    {
        var sim = new Sim(pdb: false);
        var o = new RmanSession(sim.Server).Execute("list failure;");
        Assert.Contains("RMAN-01009: syntax error: found \"failure\": expecting one of:", o);
    }

    [Fact]
    public void 制御ファイル消失は多重化コピーから復旧()
    {
        var sim = new Sim(pdb: false);
        sim.Server.ControlFiles[1].Exists = false;
        sim.Run("shutdown abort");
        var o = sim.Run("startup");
        Assert.Contains("ORA-00205: error in identifying control file, check alert log for more info", o);
        var rman = new RmanSession(sim.Server);
        Assert.Contains("output file name=/opt/oracle/oradata/FREE/control02.ctl", rman.Execute("restore controlfile from '/opt/oracle/oradata/FREE/control01.ctl';"));
        sim.Ok("alter database mount;");
        sim.Ok("alter database open;");
        Assert.Equal("OPEN", sim.Scalar("select status from v$instance;"));
    }

    // ===================== 26ai の新機能 =====================
    [Fact]
    public void AIベクトル検索_類似度順と近似検索()
    {
        var sim = new Sim();
        sim.Ok("alter session set current_schema = scott;");
        sim.Ok("create table docs (id number, txt varchar2(100), emb vector(8, float32));");
        foreach (var (id, t) in new[] { (1, "かわいい子犬"), (2, "りんごとバナナ"), (3, "電車と自動車"), (4, "猫はペット"), (5, "Oracle データベースの索引") })
            sim.Ok($"insert into docs values ({id}, '{t}', vector_embedding(demo_model using '{t}' as data));");
        var rows = sim.Rows("select id, txt from docs order by vector_distance(emb, vector_embedding(demo_model using '犬と猫' as data), cosine) fetch first 2 rows only;");
        Assert.Equal(new[] { 1m, 4m }.OrderBy(x => x), rows.Select(r => (decimal)r[0]).OrderBy(x => x));
        // Free の既定(VECTOR_MEMORY_SIZE=0)では HNSW 索引を作れない(実機で確認済み)
        sim.Fail("create vector index docs_hnsw on docs(emb) organization inmemory neighbor graph distance cosine with target accuracy 95;", 51962);
        sim.Ok("alter session set container = cdb$root;");
        sim.Fail("alter system set vector_memory_size = 256M scope=both;", 2097);
        sim.Ok("alter system set vector_memory_size = 256M scope=spfile;");
        sim.Run("shutdown immediate");
        Assert.Contains("Vector Memory Area        268435456 bytes", sim.Run("startup"));
        sim.Ok("alter session set container = freepdb1;");
        sim.Ok("alter session set current_schema = scott;");
        sim.Ok("create vector index docs_hnsw on docs(emb) organization inmemory neighbor graph distance cosine with target accuracy 95;");
        sim.Ok("explain plan for select id from docs order by vector_distance(emb, to_vector('[1,0,0,0,0,0,0,0]'), cosine) fetch approx first 3 rows only;");
        var plan = string.Join("\n", sim.Rows("select * from table(dbms_xplan.display);").Select(r => r[0]));
        Assert.Contains("VECTOR INDEX HNSW SCAN", plan);
    }

    [Fact]
    public void JSON型とドット記法とJSON_VALUE()
    {
        var sim = new Sim();
        sim.Ok("create table j (id number, doc json);");
        sim.Ok("insert into j values (1, '{\"name\":\"Taro\",\"tags\":[\"a\",\"b\"],\"age\":30}');");
        Assert.Equal("Taro", sim.Scalar("select j.doc.name from j;"));
        Assert.Equal("30", sim.Scalar("select json_value(doc, '$.age') from j;"));
        Assert.Equal("b", sim.Scalar("select json_value(doc, '$.tags[1]') from j;"));
        Assert.Contains("{\"x\":1}", (sim.Scalar("select json_object('x' value 1) from dual;") as OraJson)?.Text);
    }

    [Fact]
    public void JSONリレーショナル_デュアリティ_ビュー()
    {
        var sim = new Sim();
        sim.Ok("alter session set current_schema = scott;");
        Assert.Contains("View created.", sim.Run(@"create json relational duality view dept_dv as
select json {'_id' : d.deptno, 'name' : d.dname, 'loc' : d.loc,
             'emps' : [select json {'empno' : e.empno, 'ename' : e.ename} from emp e with insert update delete where e.deptno = d.deptno]}
from dept d with insert update delete;"));
        var doc = sim.Scalar("select data from dept_dv where json_value(data, '$._id') = 10;") as OraJson;
        Assert.Contains("\"name\":\"ACCOUNTING\"", doc.Text);
        Assert.Contains("\"ename\":\"KING\"", doc.Text);
        sim.Ok("insert into dept_dv values ('{\"_id\":77,\"name\":\"DV\",\"loc\":\"SENDAI\",\"emps\":[{\"empno\":9001,\"ename\":\"NEWBIE\"}]}');");
        Assert.Equal("SENDAI", sim.Scalar("select loc from dept where deptno = 77;"));
        Assert.Equal(77m, sim.Scalar("select deptno from emp where empno = 9001;"));
    }

    [Fact]
    public void SQLドメインとアノテーション()
    {
        var sim = new Sim();
        sim.Ok("create domain email_d as varchar2(100) constraint email_chk check (regexp_like(value, '^[^@]+@[^@]+$')) annotations (description 'メールアドレス');");
        sim.Ok("create table cust (id number, mail domain email_d annotations (pii 'yes'));");
        sim.Ok("insert into cust values (1, 'a@example.com');");
        sim.Fail("insert into cust values (2, 'not-an-email');", 11534);
        Assert.Contains("VARCHAR2(100)", sim.Run("desc cust"));
    }

    [Fact]
    public void スキーマ権限とDB_DEVELOPER_ROLE()
    {
        var sim = new Sim();
        sim.Ok("create user analyst identified by Pass1234;");
        sim.Ok("grant db_developer_role to analyst;");
        sim.Ok("grant select any table on schema scott to analyst;");
        var a = sim.NewSession("AN", "conn analyst/Pass1234@localhost/freepdb1");
        Assert.Equal(14m, sim.Scalar("select count(*) from scott.emp;", a));
        // 後から作った表にも効く
        sim.Ok("create table scott.newtab (x number);");
        Assert.Equal(0m, sim.Scalar("select count(*) from scott.newtab;", a));
        // HR など他スキーマには効かない
        sim.Fail("select * from system.help;", 942, a);
    }

    // ===================== マルチテナント =====================
    [Fact]
    public void PDBの作成とオープンと接続()
    {
        var sim = new Sim(pdb: false);
        Assert.Contains("Pluggable database created.", sim.Run("create pluggable database salespdb admin user padmin identified by Pw123;"));
        Assert.Contains("MOUNTED", sim.Run("show pdbs"));
        sim.Ok("alter pluggable database salespdb open;");
        var b = new SqlPlusSession(sim.Server, "B");
        Assert.Equal("Connected.\n", b.Submit("conn padmin/Pw123@localhost/salespdb"));
        Assert.Contains("SALESPDB", b.Submit("show con_name"));
        sim.Fail("create user scott2 identified by x;", 65096);
        sim.Ok("create user c##common identified by x;");
    }

    [Fact]
    public void PDB内からのSWITCH_LOGFILEはORA65040()
    {
        var sim = new Sim();
        var e = sim.Fail("alter system switch logfile;", 65040);
        Assert.Equal("Operation is not allowed from within a pluggable database.", e.OraMessage);
    }
}
