alter session set container=FREEPDB1;
create user u1 identified by u1pw;
create user u1 identified by x;
create user if not exists u1 identified by x;
conn u1/u1pw@localhost/FREEPDB1
conn u1/wrong@localhost/FREEPDB1
conn / as sysdba
alter session set container=FREEPDB1;
grant create session to u1;
grant db_developer_role to u1;
grant select any table on schema hr to u1;
alter user u1 account lock;
conn u1/u1pw@localhost/FREEPDB1
conn / as sysdba
alter session set container=FREEPDB1;
alter user u1 account unlock;
conn u1/u1pw@localhost/FREEPDB1
show user
show con_name
create table t (id number);
insert into t values (1);
conn / as sysdba
alter session set container=FREEPDB1;
alter user u1 quota 10m on users;
revoke create session from u1;
drop user u1;
drop user u1 cascade;
drop user nosuch;
create role r1;
grant r1 to nosuch;
create user c##x identified by x;
exit
