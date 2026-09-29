sqlplus -s / as sysdba <<'EOS'
alter system set vector_memory_size = 256M scope=spfile;
shutdown immediate
startup
show parameter vector_memory
select pool, alloc_bytes, used_bytes, populate_status, con_id from v$vector_memory_pool;
alter session set container=FREEPDB1;
create table vdocs (id number, emb vector(3, float32));
insert into vdocs values (1, '[1,0,0]');
commit;
create vector index vdocs_hnsw on vdocs(emb) organization inmemory neighbor graph distance cosine with target accuracy 95;
set lines 150
explain plan for select id from vdocs order by vector_distance(emb, to_vector('[1,0,0]'), cosine) fetch approx first 1 rows only;
select * from table(dbms_xplan.display);
drop table vdocs purge;
EOS
