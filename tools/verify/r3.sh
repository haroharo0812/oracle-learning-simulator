sqlplus -s / as sysdba <<'EOS'
alter session set container=FREEPDB1;
alter database datafile 19 offline;
select file#, online_status, error from v$recover_file;
EOS
echo "=====RMAN"
rman target / <<'EOR'
restore datafile 19;
recover datafile 19;
EOR
echo "=====SQL"
sqlplus -s / as sysdba <<'EOS'
alter session set container=FREEPDB1;
alter database datafile 19 online;
select * from lab.t;
EOS
echo "=====REPORT"
rman target / <<'EOR'
report need backup;
list archivelog all;
list failure;
delete noprompt obsolete;
EOR
