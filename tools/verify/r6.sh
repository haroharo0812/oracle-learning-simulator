sqlplus -s / as sysdba <<'EOS'
alter session set container=FREEPDB1;
create user app2 identified by App#2026 quota 100m on users;
grant db_developer_role to app2;
conn app2/App#2026@localhost/freepdb1
create domain email_d as varchar2(100) constraint email_chk check (regexp_like(value, '^[^@]+@[^@]+$')) annotations (description 'mail');
create table members (id number primary key, mail domain email_d annotations (pii 'yes'));
desc members
insert into members values (2, 'invalid');
select object_name, column_name, annotation_name, annotation_value from user_annotations_usage;
create table dept (deptno number primary key, dname varchar2(14), loc varchar2(13));
create table emp (empno number primary key, ename varchar2(10), deptno number references dept);
insert into dept values (10, 'ACCOUNTING', 'NY');
insert into emp values (1, 'KING', 10);
commit;
create json relational duality view dept_dv as select json {'_id' : d.deptno, 'name' : d.dname, 'emps' : [select json {'empno' : e.empno, 'ename' : e.ename} from emp e with insert update delete where e.deptno = d.deptno]} from dept d with insert update delete;
select data from dept_dv;
insert into dept_dv values ('{"_id":70,"name":"DV","emps":[{"empno":9100,"ename":"JSONMAN"}]}');
create table docs (id number, emb vector(3, float32));
insert into docs values (1, '[1,0,0]');
create vector index docs_hnsw on docs(emb) organization inmemory neighbor graph distance cosine with target accuracy 95;
create table memo (id number primary key, txt varchar2(50));
drop table memo;
select object_name, original_name, type from recyclebin;
flashback table memo to before drop;
select index_name from user_indexes where table_name = 'MEMO';
select 1 from (values (1, 'Tokyo'), (2, 'Osaka')) t (id, city);
EOS
sqlplus -s / as sysdba <<'EOS'
alter session set container=FREEPDB1;
drop user app2 cascade;
EOS
