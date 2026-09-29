cat > /tmp/r1.rman <<'EOR'
show all;
report schema;
list backup;
backup database;
EOR
rman target / cmdfile=/tmp/r1.rman
echo "=====SQLPLUS"
sqlplus -s / as sysdba <<'EOS'
select log_mode from v$database;
shutdown immediate
startup mount
EOS
echo "=====RMAN2"
cat > /tmp/r2.rman <<'EOR'
backup database;
alter database open;
list backup summary;
EOR
rman target / cmdfile=/tmp/r2.rman
