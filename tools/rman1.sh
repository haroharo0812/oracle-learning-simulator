#!/bin/bash
podman exec -i ora26 bash -c 'ls $ORACLE_HOME/bin | grep -i rman; echo ---; cat > /tmp/r1.rman <<EOR
show all;
report schema;
list backup;
EOR
rman target / cmdfile=/tmp/r1.rman'
