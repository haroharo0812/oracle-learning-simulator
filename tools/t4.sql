shutdown immediate
select status from v$instance;
startup nomount
select status from v$instance;
select name from v$database;
select count(*) from dba_users;
alter database mount;
select status from v$instance;
select name, open_mode from v$database;
select count(*) from dba_users;
alter database archivelog;
alter database open;
select status from v$instance;
show pdbs
archive log list
alter system switch logfile;
select sequence#, name from v$archived_log;
alter system checkpoint;
startup
shutdown abort
startup
alter pluggable database freepdb1 close immediate;
show pdbs
alter pluggable database freepdb1 open;
alter pluggable database freepdb1 save state;
exit
