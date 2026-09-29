show parameter common_user_prefix
drop user test1 cascade;
create role myrole;
set pagesize 14
select empno, ename from (select level empno, 'N'||level ename from dual connect by level <= 14);
alter session set container=FREEPDB1;
create table t9 (id number);
lock table t9 in exclusive mode;
exit
