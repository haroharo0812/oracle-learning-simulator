alter session set container=FREEPDB1;
show con_name
show user
create table t1 (id number primary key, name varchar2(10) not null, sal number(8,2), hired date default sysdate, active boolean, st varchar2(1));
create table t1 (id number);
create table if not exists t1 (id number);
desc t1
insert into t1 values (1,'ALICE',1000.5,date '2024-04-01',true,'A');
insert into t1 values (1,'BOB',10,sysdate,false,'B');
insert into t1 (id) values (2);
insert into t1 values (3,'ABCDEFGHIJKL',1,sysdate,null,'C');
insert into t1 values (4,'X',123456789,sysdate,null,'C');
insert into t1 values ('abc','X',1,sysdate,null,'C');
insert into t1 values (5,'CAROL',2000,date '2023-01-15',false,'B'),(6,'DAVE',300,date '2022-12-31',true,'A');
select * from t1;
select nosuchcol from t1;
select st, count(*) from t1;
select name, count(*) from t1 group by st;
select st, count(*) cnt from t1 group by st order by st;
select 10/0 from dual;
select 1 + 1;
select * from t1 where id = 99;
commit;
select id, name from t1 fetch first 2 rows only;
create sequence s1;
select s1.currval from dual;
select s1.nextval from dual;
drop table t1;
select object_name, original_name, type from recyclebin;
flashback table t1 to before drop;
select count(*) from t1;
select to_vector('[1,2,3]') v from dual;
create table vt (id number, v vector(3, float32));
desc vt
insert into vt values (1, '[1,2]');
insert into vt values (1, '[1,2,3]');
select id, v, vector_distance(v, to_vector('[1,2,4]'), cosine) d from vt;
drop table vt purge;
select * from t1 a, t1 b where id = 1;
exit
