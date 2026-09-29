sqlplus -s / as sysdba <<'EOS'
show parameter vector_memory
alter system set vector_memory_size = 256M scope=both;
show parameter vector_memory
alter session set container=FREEPDB1;
alter system set vector_memory_size = 128M;
create user app3 identified by App#2026 quota 100m on users;
grant db_developer_role to app3;
conn app3/App#2026@localhost/freepdb1
create table docs (id number, emb vector(3, float32));
insert into docs values (1, '[1,0,0]');
insert into docs values (2, '[0,1,0]');
commit;
create vector index docs_hnsw on docs(emb) organization inmemory neighbor graph distance cosine with target accuracy 95;
set lines 150
explain plan for select id from docs order by vector_distance(emb, to_vector('[1,0,0]'), cosine) fetch approx first 1 rows only;
select * from table(dbms_xplan.display);
create vector index docs_ivf on docs(emb) organization neighbor partitions distance cosine;
EOS
sqlplus -s / as sysdba <<'EOS'
alter session set container=FREEPDB1;
drop user app3 cascade;
EOS
