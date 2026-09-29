using OracleSim.Engine;

namespace OracleSim.Tests;

/// <summary>
/// 実機(Oracle AI Database 26ai Free 23.26.3 / SQL*Plus 23.26.3)で採取した出力と、シミュレーターの出力を突き合わせる。
/// 期待値は tools/ の検証 SQL を実機で流した結果(タブは空白に展開済み)。
/// </summary>
public class RealOutputTests
{
    static string Norm(string s) => string.Join("\n", s.Replace("\r", "").Split('\n').Select(l => l.TrimEnd()));

    [Fact]
    public void 文字列リテラルの見出しは列幅で切り詰められる()
    {
        var sim = new Sim(pdb: false);
        Assert.Equal("\n'HELL\n-----\nHello\n\n", Norm(sim.Run("select 'Hello' from dual;")));
    }

    [Fact]
    public void 数値はNUMWIDTH10で整形され収まらなければ指数表記()
    {
        var sim = new Sim(pdb: false);
        var expected = "\n       1/2        0.5      -0.25 12345678901\n---------- ---------- ---------- -----------\n        .5         .5       -.25  1.2346E+10\n\n";
        Assert.Equal(expected, Norm(sim.Run("select 1/2, 0.5, -0.25, 12345678901 from dual;")));
    }

    [Fact]
    public void 存在しない表のエラー表示()
    {
        var sim = new Sim(pdb: false);
        var expected = "select * from nosuch\n              *\nERROR at line 1:\nORA-00942: table or view \"SYS\".\"NOSUCH\" does not exist\nHelp: https://docs.oracle.com/error-help/db/ora-00942/\n\n\n";
        Assert.Equal(expected, Norm(sim.Run("select * from nosuch;")));
    }

    [Fact]
    public void SHOW_PDBSとSHOW_CON_NAME()
    {
        var sim = new Sim(pdb: false);
        Assert.Equal("\nCON_NAME\n------------------------------\nCDB$ROOT\n", Norm(sim.Run("show con_name")));
        var expected = "\n    CON_ID CON_NAME                       OPEN MODE  RESTRICTED\n---------- ------------------------------ ---------- ----------\n         2 PDB$SEED                       READ ONLY  NO\n         3 FREEPDB1                       READ WRITE NO\n";
        Assert.Equal(expected, Norm(sim.Run("show pdbs")));
    }

    [Fact]
    public void PAGESIZE14では11行ごとに見出しが再表示される()
    {
        var sim = new Sim(pdb: false);
        sim.Run("set pagesize 14");
        var o = Norm(sim.Run("select empno, ename from (select level empno, 'N'||level ename from dual connect by level <= 14);"));
        var head = "     EMPNO ENAME\n---------- -----------------------------------------\n";
        var expected = "\n" + head + string.Concat(Enumerable.Range(1, 11).Select(i => $"{i,10} N{i}\n")) + "\n" + head +
                       string.Concat(Enumerable.Range(12, 3).Select(i => $"{i,10} N{i}\n")) + "\n14 rows selected.\n\n";
        Assert.Equal(expected, o);
    }

    [Fact]
    public void DESCRIBEの書式()
    {
        var sim = new Sim();
        sim.Ok("create table t1 (id number primary key, name varchar2(10) not null, sal number(8,2), hired date default sysdate, active boolean, st varchar2(1));");
        var expected =
            " Name                                      Null?    Type\n" +
            " ----------------------------------------- -------- ----------------------------\n" +
            " ID                                        NOT NULL NUMBER\n" +
            " NAME                                      NOT NULL VARCHAR2(10)\n" +
            " SAL                                                NUMBER(8,2)\n" +
            " HIRED                                              DATE\n" +
            " ACTIVE                                             BOOLEAN\n" +
            " ST                                                 VARCHAR2(1)\n";
        Assert.Equal(expected, Norm(sim.Run("desc t1")));
    }

    [Fact]
    public void 制約違反のエラーと23aiの詳細メッセージ()
    {
        var sim = new Sim();
        sim.Ok("create table t1 (id number primary key, name varchar2(10) not null, sal number(8,2), hired date default sysdate, active boolean, st varchar2(1));");
        Assert.Equal("\n1 row created.\n\n", Norm(sim.Run("insert into t1 values (1,'ALICE',1000.5,date '2024-04-01',true,'A');")));
        var o = Norm(sim.Run("insert into t1 values (1,'BOB',10,sysdate,false,'B');"));
        Assert.Matches(@"^insert into t1 values \(1,'BOB',10,sysdate,false,'B'\)\n\*\nERROR at line 1:\nORA-00001: unique constraint \(SYS\.SYS_C\d+\) violated on table SYS\.T1 columns\n\(ID\)\nORA-03301: \(ORA-00001 details\) row with column values \(ID:1\) already exists\nHelp: https://docs.oracle.com/error-help/db/ora-00001/\n\n\n$", o);
        Assert.Contains("ORA-01400: cannot insert NULL into (\"SYS\".\"T1\".\"NAME\")", sim.Run("insert into t1 (id) values (2);"));
        Assert.Contains("ORA-12899: value too large for column \"SYS\".\"T1\".\"NAME\" (actual: 12, maximum:\n10)", sim.Run("insert into t1 values (3,'ABCDEFGHIJKL',1,sysdate,null,'C');"));
        Assert.Contains("ORA-01722: unable to convert string value containing 'a' to a number:", sim.Run("insert into t1 values ('abc','X',1,sysdate,null,'C');"));
    }

    [Fact]
    public void 複数行INSERTと結果の表示()
    {
        var sim = new Sim();
        sim.Ok("create table t1 (id number primary key, name varchar2(10) not null, sal number(8,2), hired date default sysdate, active boolean, st varchar2(1));");
        sim.Ok("insert into t1 values (1,'ALICE',1000.5,date '2024-04-01',true,'A');");
        Assert.Equal("\n2 rows created.\n\n", Norm(sim.Run("insert into t1 values (5,'CAROL',2000,date '2023-01-15',false,'B'),(6,'DAVE',300,date '2022-12-31',true,'A');")));
        var expected =
            "\n        ID NAME              SAL HIRED              ACTIVE      S\n" +
            "---------- ---------- ---------- ------------------ ----------- -\n" +
            "         1 ALICE          1000.5 01-APR-24          TRUE        A\n" +
            "         5 CAROL            2000 15-JAN-23          FALSE       B\n" +
            "         6 DAVE              300 31-DEC-22          TRUE        A\n\n";
        Assert.Equal(expected, Norm(sim.Run("select * from t1;")));
    }

    [Fact]
    public void 集計のエラー()
    {
        var sim = new Sim();
        sim.Ok("create table t1 (id number, name varchar2(10), st varchar2(1));");
        Assert.Equal("select nosuchcol from t1\n       *\nERROR at line 1:\nORA-00904: \"NOSUCHCOL\": invalid identifier\nHelp: https://docs.oracle.com/error-help/db/ora-00904/\n\n\n", Norm(sim.Run("select nosuchcol from t1;")));
        Assert.Equal("select st, count(*) from t1\n       *\nERROR at line 1:\nORA-00937: not a single-group group function\nHelp: https://docs.oracle.com/error-help/db/ora-00937/\n\n\n", Norm(sim.Run("select st, count(*) from t1;")));
        Assert.Equal("select name, count(*) from t1 group by st\n       *\nERROR at line 1:\nORA-00979: \"NAME\": must appear in the GROUP BY clause or be used in an\naggregate function\nHelp: https://docs.oracle.com/error-help/db/ora-00979/\n\n\n", Norm(sim.Run("select name, count(*) from t1 group by st;")));
    }

    [Fact]
    public void FROMなしSELECTとゼロ除算()
    {
        var sim = new Sim();
        Assert.Equal("\n       1+1\n----------\n         2\n\n", Norm(sim.Run("select 1 + 1;")));
        Assert.Equal("select 10/0 from dual\n         *\nERROR at line 1:\nORA-01476: divisor is equal to zero\nHelp: https://docs.oracle.com/error-help/db/ora-01476/\n\n\n", Norm(sim.Run("select 10/0 from dual;")));
    }

    [Fact]
    public void 順序とCURRVALのエラー()
    {
        var sim = new Sim();
        Assert.Equal("\nSequence created.\n\n", Norm(sim.Run("create sequence s1;")));
        Assert.Contains("ORA-08002: Sequence S1.CURRVAL is not yet defined in this session.", sim.Run("select s1.currval from dual;"));
        Assert.Equal("\n   NEXTVAL\n----------\n         1\n\n", Norm(sim.Run("select s1.nextval from dual;")));
    }

    [Fact]
    public void ベクトルの表示と次元数エラー()
    {
        var sim = new Sim();
        var v = Norm(sim.Run("select to_vector('[1,2,3]') v from dual;"));
        Assert.Equal("\nV\n" + new string('-', 80) + "\n[1.0E+000,2.0E+000,3.0E+000]\n\n", v);
        sim.Ok("create table vt (id number, v vector(3, float32));");
        Assert.Contains(" V                                                  VECTOR(3, FLOAT32, DENSE)", sim.Run("desc vt"));
        Assert.Contains("ORA-51803: Vector dimension count must match the dimension count specified in\nthe column definition (expected 3 dimensions, specified 2 dimensions).", sim.Run("insert into vt values (1, '[1,2]');"));
        sim.Ok("insert into vt values (1, '[1,2,3]');");
        var d = Norm(sim.Run("select id, v, vector_distance(v, to_vector('[1,2,4]'), cosine) d from vt;"));
        Assert.Contains(" 8.54E-003", d);
    }

    [Fact]
    public void 起動と停止のメッセージ()
    {
        var sim = new Sim(pdb: false);
        Assert.Equal("Database closed.\nDatabase dismounted.\nORACLE instance shut down.\n", Norm(sim.Run("shutdown immediate")));
        Assert.Contains("ORA-01034: The Oracle instance is not available for use. Start the instance.\nProcess ID: 0\nSession ID: 0 Serial number: 0", sim.Run("select status from v$instance;"));
        var st = Norm(sim.Run("startup nomount"));
        Assert.Equal("ORACLE instance started.\n\nTotal System Global Area 1603398928 bytes\nFixed Size                  5033232 bytes\nVariable Size             436207616 bytes\nDatabase Buffers         1157627904 bytes\nRedo Buffers                4530176 bytes\n", st);
        Assert.Contains("STARTED", sim.Run("select status from v$instance;"));
        Assert.Contains("ORA-01507: database not mounted", sim.Run("select name from v$database;"));
        Assert.Contains("ORA-01219: Database or pluggable database not open. Queries allowed on fixed\ntables or views only.", sim.Run("select count(*) from dba_users;"));
        Assert.Equal("\nDatabase altered.\n\n", Norm(sim.Run("alter database mount;")));
        Assert.Contains("MOUNTED", sim.Run("select status from v$instance;"));
        sim.Ok("alter database archivelog;");
        sim.Ok("alter database open;");
        Assert.Contains("ORA-01081: cannot start already-running ORACLE - shut it down first", sim.Run("startup"));
        Assert.Equal("ORACLE instance shut down.\n", Norm(sim.Run("shutdown abort")));
        Assert.Equal("ORACLE instance started.\n\nTotal System Global Area 1603398928 bytes\nFixed Size                  5033232 bytes\nVariable Size             436207616 bytes\nDatabase Buffers         1157627904 bytes\nRedo Buffers                4530176 bytes\nDatabase mounted.\nDatabase opened.\n", Norm(sim.Run("startup")));
    }

    [Fact]
    public void ユーザーと権限のメッセージ()
    {
        var sim = new Sim();
        Assert.Equal("\nUser created.\n\n", Norm(sim.Run("create user u1 identified by u1pw;")));
        Assert.Contains("ORA-01920: user name 'U1' conflicts with another user or role name", sim.Run("create user u1 identified by x;"));
        Assert.Equal("\nUser created.\n\n", Norm(sim.Run("create user if not exists u1 identified by x;")));
        var b = new SqlPlusSession(sim.Server, "B");
        Assert.Equal("ERROR:\nORA-01045: Login denied. User U1 does not have CREATE SESSION privilege.\nHelp: https://docs.oracle.com/error-help/db/ora-01045/\n\n\n", Norm(b.Submit("conn u1/u1pw@localhost/FREEPDB1")));
        Assert.Contains("ORA-01017: invalid credential or not authorized; logon denied", b.Submit("conn u1/wrong@localhost/FREEPDB1"));
        sim.Ok("grant create session to u1;");
        sim.Ok("grant db_developer_role to u1;");
        Assert.Equal("Connected.\n", b.Submit("conn u1/u1pw@localhost/FREEPDB1"));
        Assert.Equal("USER is \"U1\"\n", b.Submit("show user"));
        b.Submit("create table t (id number);");
        Assert.Contains("ORA-01950: The user U1 has insufficient quota on tablespace USERS.", b.Submit("insert into t values (1);"));
        sim.Ok("alter user u1 quota 10m on users;");
        Assert.Contains("1 row created.", b.Submit("insert into t values (1);"));
        b.Submit("commit;");
        b.Submit("disconnect");
        Assert.Contains("ORA-01922: CASCADE must be specified to drop 'U1'", sim.Run("drop user u1;"));
        Assert.Equal("\nUser dropped.\n\n", Norm(sim.Run("drop user u1 cascade;")));
        Assert.Contains("ORA-01918: user 'NOSUCH' does not exist", sim.Run("drop user nosuch;"));
        Assert.Contains("ORA-65094: invalid local user or role name", sim.Run("create user c##x identified by x;"));
    }

    [Fact]
    public void DDLのメッセージ()
    {
        var sim = new Sim();
        sim.Ok("create table p (id number primary key, name varchar2(5));");
        Assert.Contains("ORA-00957: duplicate column name", sim.Run("create table c (id number, pid number references p, id number);"));
        sim.Ok("create table c (id number, pid number constraint fk_c_p references p, qty number constraint ck_qty check (qty > 0));");
        Assert.Contains("ORA-02267: column type incompatible with referenced column type", sim.Run("create table c2 (id number references p(name));"));
        Assert.Contains("ORA-02291: integrity constraint (SYS.FK_C_P) violated - parent key not found", sim.Run("insert into c (id,pid,qty) values (1, 99, 1);"));
        sim.Ok("insert into p values (1,'A');");
        Assert.Contains("ORA-02290: check constraint (SYS.CK_QTY) violated", sim.Run("insert into c values (1, 1, 0);"));
        sim.Ok("insert into c values (1, 1, 5);");
        sim.Ok("commit;");
        Assert.Contains("ORA-02292: integrity constraint (SYS.FK_C_P) violated - child record found", sim.Run("delete from p;"));
        Assert.Contains("ORA-02449: unique/primary keys in table referenced by foreign keys", sim.Run("drop table p;"));
        Assert.Contains("ORA-01430: column being added already exists in table", sim.Run("alter table c add (qty number);"));
        Assert.Equal("\nTable truncated.\n\n", Norm(sim.Run("truncate table c;")));
        Assert.Equal("\nSavepoint created.\n\n", Norm(sim.Run("savepoint a;")));
        Assert.Equal("\nRollback complete.\n\n", Norm(sim.Run("rollback to a;")));
        Assert.Contains("ORA-01086: savepoint 'NOSUCH' never established in this session or is invalid", sim.Run("rollback to nosuch;"));
        Assert.Equal("\nTable renamed.\n\n", Norm(sim.Run("rename c to c3;")));
        Assert.Equal("\nComment created.\n\n", Norm(sim.Run("comment on table c3 is 'x';")));
        Assert.Equal("\nIndex created.\n\n", Norm(sim.Run("create index ix1 on c3(qty);")));
        Assert.Equal("\nView created.\n\n", Norm(sim.Run("create view v1 as select * from c3;")));
        Assert.Equal("\nView dropped.\n\n", Norm(sim.Run("drop view v1;")));
        Assert.Equal("\nno rows selected\n\n", Norm(sim.Run("select * from c3 where rownum < 1;")));
        Assert.Equal("\nDomain created.\n\n", Norm(sim.Run("create domain dm as number check (value > 0);")));
    }

    [Fact]
    public void 列が行幅を超えると折り返しレコード区切りの空行が入る()
    {
        var sim = new Sim();
        sim.Ok("create table emp (empno number(4) primary key, ename varchar2(10), job varchar2(9), mgr number(4), hiredate date, sal number(7,2), comm number(7,2), deptno number(2));");
        sim.Ok("insert into emp values (7369,'SMITH','CLERK',7902,date '1980-12-17',800,null,20);");
        sim.Ok("insert into emp values (7499,'ALLEN','SALESMAN',7698,date '1981-02-20',1600,300,30);");
        var expected =
            "\n     EMPNO ENAME      JOB              MGR HIREDATE                  SAL\n" +
            "---------- ---------- --------- ---------- ------------------ ----------\n" +
            "      COMM     DEPTNO\n" +
            "---------- ----------\n" +
            "      7369 SMITH      CLERK           7902 17-DEC-80                 800\n" +
            "                   20\n" +
            "\n" +
            "      7499 ALLEN      SALESMAN        7698 20-FEB-81                1600\n" +
            "       300         30\n" +
            "\n\n";
        Assert.Equal(expected, Norm(sim.Run("select * from emp;")));
    }

    [Fact]
    public void PLSQLの出力とコンパイルエラーとSHOW_ERRORS()
    {
        var sim = new Sim();
        sim.Run("set serveroutput on");
        Assert.Equal("i=1\ni=2\ni=3\n\nPL/SQL procedure successfully completed.\n\n",
            Norm(sim.Run("begin\n  for i in 1..3 loop\n    dbms_output.put_line('i=' || i);\n  end loop;\nend;\n/")));
        Assert.Equal("\nWarning: Procedure created with compilation errors.\n\n", Norm(sim.Run("create or replace procedure p2 is\nbegin\n  nosuch;\nend;\n/")));
        Assert.Equal("Errors for PROCEDURE P2:\n\nLINE/COL ERROR\n-------- -----------------------------------------------------------------\n3/3      PL/SQL: Statement ignored\n3/3      PLS-00201: identifier 'NOSUCH' must be declared\n",
            Norm(sim.Run("show errors")));
        var ex = sim.Run("exec p2");
        Assert.Contains("PLS-00905: object SYS.P2 is invalid", ex);
    }

    [Fact]
    public void 数値の丸めと連結の見出し()
    {
        var sim = new Sim();
        Assert.Equal("\n       1/3 2/3*1000000 123456.789 0.000012345\n---------- ----------- ---------- -----------\n.333333333  666666.667 123456.789  .000012345\n\n",
            Norm(sim.Run("select 1/3, 2/3*1000000, 123456.789, 0.000012345 from dual;")));
        var o = Norm(sim.Run("select sal*12 annual, sal/7 frac, -sal/7 negfrac from scott.emp where empno = 7369;"));
        Assert.Contains("      9600 114.285714 -114.28571", o);
        var c = Norm(sim.Run("select ename || ' works as ' || job from scott.emp where empno = 7369;"));
        Assert.Equal("\nENAME||'WORKSAS'||JOB\n-----------------------------\nSMITH works as CLERK\n\n", c);
    }

    [Fact]
    public void ドメイン列のDESCとドメイン制約違反ORA11534()
    {
        var sim = new Sim();
        sim.Ok("create user app2 identified by App#2026 quota 100m on users;");
        sim.Ok("grant db_developer_role to app2;");
        var a = sim.NewSession("X", "conn app2/App#2026@localhost/freepdb1");
        sim.Ok("create domain email_d as varchar2(100) constraint email_chk check (regexp_like(value, '^[^@]+@[^@]+$')) annotations (description 'mail');", a);
        sim.Ok("create table members (id number primary key, mail domain email_d annotations (pii 'yes'));", a);
        Assert.Equal(
            " Name                                      Null?    Type\n" +
            " ----------------------------------------- -------- ----------------------------\n" +
            " ID                                        NOT NULL NUMBER\n" +
            " MAIL                                               VARCHAR2(100) APP2.EMAIL_D\n", Norm(a.Submit("desc members")));
        var o = Norm(a.Submit("insert into members values (2, 'invalid');"));
        Assert.Matches(@"ORA-11534: check constraint \(APP2\.SYS_C\d+\) involving column MAIL due to\ndomain constraint APP2\.EMAIL_CHK of domain APP2\.EMAIL_D violated\nHelp: https://docs\.oracle\.com/error-help/db/ora-11534/", o);
        var ann = sim.Rows("select object_name, column_name, annotation_name, annotation_value from user_annotations_usage order by 1, 3;", a);
        Assert.Contains(ann, r => (string)r[0] == "MEMBERS" && (string)r[1] == "MAIL" && (string)r[2] == "PII" && (string)r[3] == "yes");
        Assert.Contains(ann, r => (string)r[0] == "MEMBERS" && (string)r[1] == "MAIL" && (string)r[2] == "DESCRIPTION" && (string)r[3] == "mail");
    }

    [Fact]
    public void ベクトルメモリ未設定のHNSW索引とOPEN中の拡張はエラー()
    {
        var sim = new Sim();
        sim.Ok("create table vdocs (id number, emb vector(3, float32));");
        var o = Norm(sim.Run("create vector index docs_hnsw on vdocs(emb) organization inmemory neighbor graph distance cosine with target accuracy 95;"));
        Assert.StartsWith("create vector index docs_hnsw on vdocs(emb) organization inmemory neighbor graph distance cosine with target accuracy 95\n                                 *\nERROR at line 1:\nORA-51962: The vector memory area is out of space for the current container.", o);
        Assert.Contains("\nIndex created.\n", sim.Run("create vector index docs_ivf on vdocs(emb) organization neighbor partitions distance cosine;"));
        Assert.Contains("ORA-02097: parameter cannot be modified because specified value is invalid\nORA-51955: The Oracle Database Vector Memory size cannot be increased more than\n0 MB for PDB ID 3.", sim.Run("alter system set vector_memory_size = 128M;"));
        sim.Ok("alter session set container = cdb$root;");
        Assert.Contains("ORA-51950: The Oracle Database Vector Memory size cannot be increased.", sim.Run("alter system set vector_memory_size = 256M scope=both;"));
    }

    [Fact]
    public void デュアリティビューの文書は_idの直後に_metadata()
    {
        var sim = new Sim();
        sim.Ok("alter session set current_schema = scott;");
        sim.Ok("create json relational duality view dept_dv as select json {'_id' : d.deptno, 'name' : d.dname, 'emps' : [select json {'empno' : e.empno, 'ename' : e.ename} from emp e with insert update delete where e.deptno = d.deptno]} from dept d with insert update delete;");
        var doc = ((OraJson)sim.Scalar("select data from dept_dv where json_value(data, '$._id') = 10;")).Text;
        Assert.StartsWith("{\"_id\":10,\"_metadata\":{\"etag\":\"", doc);
        Assert.DoesNotContain("_metadata", doc.Substring(doc.IndexOf("\"emps\"", StringComparison.Ordinal)));
    }

    [Fact]
    public void 式の見出し()
    {
        var sim = new Sim();
        var o = Norm(sim.Run("select 'a b', 'Hello' x, 1 + 1, length('abc'), upper('ab'), to_char(sysdate,'YYYY-MM-DD'), to_char(123), 0.1+0.2 from dual;"));
        var lines = o.Split('\n');
        Assert.Equal("'AB X            1+1 LENGTH('ABC') UP TO_CHAR(SY TO_    0.1+0.2", lines[1]);
        Assert.Equal("--- ----- ---------- ------------- -- ---------- --- ----------", lines[2]);
        Assert.StartsWith("a b Hello          2             3 AB 20", lines[3]);
        Assert.EndsWith(" 123         .3", lines[3]);
    }
}
