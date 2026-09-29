#!/bin/bash
# 検証用: full 版コンテナでスクリプトを実行する。 $1=bash スクリプト(WSL パス)
podman exec -i ora26f bash < "$1"
