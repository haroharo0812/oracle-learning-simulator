sqlplus -s / as sysdba <<'EOS'
shutdown immediate
startup mount
alter database archivelog;
alter database open;
archive log list
EOS
echo "=====RMAN-BACKUP"
rman target / <<'EOR'
backup database plus archivelog;
list backup of datafile 19;
EOR
echo "=====SQL-DATA"
sqlplus -s / as sysdba <<'EOS'
alter session set container=FREEPDB1;
create user lab identified by lab quota unlimited on users;
grant db_developer_role to lab;
create table lab.t (id number, v varchar2(20));
insert into lab.t values (1, 'after backup');
commit;
alter system switch logfile;
EOS
rm -f /opt/oracle/oradata/FREE/FREEPDB1/users01.dbf
echo "=====SQL-AFTER-RM"
sqlplus -s / as sysdba <<'EOS'
alter session set container=FREEPDB1;
alter system flush buffer_cache;
select * from lab.t;
select file#, error from v$recover_file;
EOS
echo "=====RMAN-RESTORE-ONLINE"
rman target / <<'EOR'
restore datafile 19;
EOR
echo "=====RMAN-OFFLINE-RESTORE"
rman target / <<'EOR'
alter pluggable database freepdb1 datafile 19 offline;
restore datafile 19;
recover datafile 19;
alter pluggable database freepdb1 datafile 19 online;
EOR
echo "=====SQL-CHECK"
sqlplus -s / as sysdba <<'EOS'
alter session set container=FREEPDB1;
select * from lab.t;
EOS
