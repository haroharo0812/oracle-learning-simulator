sqlplus -s / as sysdba <<'EOS'
set lines 200 pages 100
select group#, sequence#, bytes/1024/1024 mb, status, archived from v$log;
select member from v$logfile;
select file#, con_id, bytes from v$datafile order by 1;
select file#, con_id, bytes from v$tempfile order by 1;
select dbid, name from v$database;
select con_id, dbid, guid from v$pdbs;
show parameter sga_target
show parameter db_recovery
alter session set container=FREEPDB1;
alter system switch logfile;
EOS
