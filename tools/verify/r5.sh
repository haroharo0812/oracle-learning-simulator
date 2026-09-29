sqlplus -s / as sysdba <<'EOS'
alter session set container=FREEPDB1;
create table emp (empno number(4) primary key, ename varchar2(10), job varchar2(9), mgr number(4), hiredate date, sal number(7,2), comm number(7,2), deptno number(2));
insert into emp values (7369,'SMITH','CLERK',7902,date '1980-12-17',800,null,20);
insert into emp values (7499,'ALLEN','SALESMAN',7698,date '1981-02-20',1600,300,30);
commit;
select * from emp;
set serveroutput on
begin
  for i in 1..3 loop
    dbms_output.put_line('i=' || i);
  end loop;
end;
/
declare
  v number;
begin
  select sal into v from emp;
end;
/
declare
  v number;
begin
  select sal into v from emp where empno = 1;
exception
  when no_data_found then dbms_output.put_line('not found');
end;
/
create or replace procedure p1(x number) is
begin
  dbms_output.put_line(x);
end;
/
exec p1(5)
create or replace procedure p2 is
begin
  nosuch;
end;
/
show errors
select sal*12 annual, sal/7 frac, -sal/7 negfrac from emp;
select ename || ' works as ' || job from emp;
select count(*) from emp where rownum > 1;
variable n number
exec :n := 42
print n
select to_char(sysdate, 'YYYY-MM-DD HH24:MI:SS') now from dual;
select 1/3, 2/3*1000000, 123456.789, 0.000012345 from dual;
drop table emp purge;
EOS
