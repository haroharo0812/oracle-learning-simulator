set pagesize 200 linesize 200
select instance_name, host_name, version, version_full, status, database_status, instance_role, edition from v$instance;
select name, db_unique_name, log_mode, open_mode, cdb, con_id, platform_name, flashback_on, dbid from v$database;
select file#, con_id, name, bytes/1024/1024 mb, status from v$datafile order by file#;
select group#, thread#, sequence#, bytes/1024/1024 mb, members, archived, status from v$log;
select member from v$logfile;
select name from v$controlfile;
select con_id, name, open_mode, total_size/1024/1024 mb from v$pdbs;
select tablespace_name, block_size, status, contents, bigfile from dba_tablespaces;
archive log list
show sga
select name, value from v$parameter where name in ('sga_target','pga_aggregate_target','db_block_size','processes','sessions','undo_retention','undo_tablespace','compatible','db_name','control_files','memory_target','db_recovery_file_dest','db_recovery_file_dest_size','log_archive_dest_1','spfile','nls_date_format','nls_language','open_cursors','vector_memory_size','sga_max_size','shared_pool_size','db_cache_size','diagnostic_dest','audit_trail','enable_pluggable_database','max_string_size','cpu_count','job_queue_processes','db_files','db_create_file_dest','local_listener','service_names','instance_name','memory_size');
select name, description from v$bgprocess where paddr <> '00' order by name;
select current_scn from v$database;
select component, current_size/1024/1024 mb from v$sga_dynamic_components where current_size>0;
show parameter sga
exit
