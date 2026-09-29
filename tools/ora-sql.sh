#!/bin/bash
# 検証用: SQL ファイルを実機 sqlplus で実行する。 $1=SQLファイル(WSL パス) $2=接続文字列(既定 / as sysdba)
CONN="${2:-/ as sysdba}"
podman exec -i ora26 bash -c "sqlplus -L '$CONN'" < "$1"
