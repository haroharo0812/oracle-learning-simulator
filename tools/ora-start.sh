#!/bin/bash
# 検証用: WSL(Oracle Linux 9)の podman で Oracle AI Database 26ai Free を起動する
if ! podman container exists ora26; then
  podman run -d --name ora26 -p 1521:1521 -e ORACLE_PASSWORD=OraLab2026 \
    -e APP_USER=hr -e APP_USER_PASSWORD=hr docker.io/gvenzl/oracle-free:23.26.3-slim-faststart
else
  podman start ora26
fi
for i in $(seq 1 100); do podman logs ora26 2>&1 | grep -q 'DATABASE IS READY' && break; sleep 3; done
podman logs ora26 2>&1 | tail -3
