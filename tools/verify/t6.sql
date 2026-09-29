set pagesize 500 linesize 200 heading off feedback off
alter session set container=FREEPDB1;
select 'ROLE '||role||': '||listagg(privilege, ', ') within group (order by privilege) from role_sys_privs where role in ('CONNECT','RESOURCE','DB_DEVELOPER_ROLE','PDB_DBA') group by role;
select 'ROLEROLES '||role||': '||listagg(granted_role, ', ') within group (order by granted_role) from role_role_privs where role in ('DB_DEVELOPER_ROLE','PDB_DBA','DBA') group by role;
select 'USERS: '||listagg(username||'/'||account_status||'/'||oracle_maintained||'/'||user_id, ', ') within group (order by user_id) from dba_users;
select 'ROLES: '||listagg(role, ', ') within group (order by role) from dba_roles where oracle_maintained='Y' and rownum<=80;
select 'COUNT '||count(*) from dba_roles;
select 'TS '||tablespace_name||' '||file_id||' '||file_name||' '||bytes from dba_data_files;
select 'TEMP '||file_name||' '||bytes from dba_temp_files;
select 'DBID '||dbid||' '||guid||' '||name from v$pdbs;
alter session set container=CDB$ROOT;
select 'CDBUSERS: '||listagg(username, ', ') within group (order by user_id) from dba_users;
select 'TEMPCDB '||file_name||' '||bytes from dba_temp_files;
exit
