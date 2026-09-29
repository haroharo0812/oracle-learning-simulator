conn / as sysdba
alter session set container=FREEPDB1;
create table vt (id number, v vector(3, float32));
insert into vt values (1, '[1,2]');
create table t1 (id number, name varchar2(10), st varchar2(1));
select nosuchcol from t1;
select empno, ename from (select level empno, 'N'||level ename from dual connect by level <= 3);
select 'a b', 'Hello' x, 1 + 1, length('abc'), upper('ab'), to_char(sysdate,'YYYY-MM-DD'), to_char(123), 0.1+0.2 from dual;
insert into t1 values ('abc','X','C');
create user u1 identified by u1pw;
conn u1/u1pw@localhost/FREEPDB1
