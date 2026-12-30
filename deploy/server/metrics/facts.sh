#!/bin/bash
# Every minute: which services run, what each uses, and network traffic, as files node-exporter reads.
set -euo pipefail
export LC_ALL=C
DIR=/opt/ace/data/metrics; OUT=$DIR/facts.prom; TMP=$(mktemp "$DIR/.facts.XXXXXX"); trap 'rm -f "$TMP"' EXIT
cd /opt/ace
running=$(docker compose ps --services --status running)
{
  for s in $(docker compose config --services); do
    grep -qx "$s" <<<"$running" && v=1 || v=0
    echo "rn_service_active{name=\"$s\"} $v"
  done
  docker stats --no-stream --format '{{.Name}} {{.CPUPerc}} {{.MemUsage}}' | awk '
    function bytes(x,  n){ n=x+0; if (x ~ /GiB/) return n*1073741824; if (x ~ /MiB/) return n*1048576; if (x ~ /KiB/) return n*1024; return n }
    $1 ~ /^ace-/ { n=$1; sub(/^ace-/,"",n); sub(/-[0-9]+$/,"",n); c=$2; sub(/%/,"",c)
      printf "rn_container_cpu_percent{name=\"%s\"} %s\nrn_container_memory_bytes{name=\"%s\"} %.0f\n", n, c, n, bytes($3) }' | sort
  # node-exporter runs in its own network, so it cannot see the real network card itself.
  awk '$1=="eth0:" {printf "node_network_receive_bytes_total{device=\"eth0\"} %s\nnode_network_transmit_bytes_total{device=\"eth0\"} %s\n",$2,$10}' /proc/net/dev
  echo "rn_facts_updated_seconds $(date +%s)"
} > "$TMP"
chmod 644 "$TMP"; mv "$TMP" "$OUT"
