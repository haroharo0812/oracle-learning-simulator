#!/bin/bash
# 検証用: RMAN を含む full 版で起動(slim 版は停止)
podman stop ora26 >/dev/null 2>&1
if ! podman container exists ora26f; then
  podman run -d --name ora26f -e ORACLE_PASSWORD=OraLab2026 docker.io/gvenzl/oracle-free:23.26.3-full-faststart
else
  podman start ora26f
fi
for i in $(seq 1 120); do podman logs ora26f 2>&1 | grep -q 'DATABASE IS READY' && break; sleep 3; done
podman logs ora26f 2>&1 | tail -2
podman exec ora26f bash -c 'ls $ORACLE_HOME/bin/rman'
