#!/bin/bash
# job.sh NAME SECONDS_BETWEEN_RUNS COMMAND...  runs a scheduled task and records the result for the monitoring page.
set -uo pipefail
name=$1 every=$2; shift 2
DIR=/opt/ace/data/metrics; OUT=$DIR/job_$name.prom; start=$(date +%s)
"$@"; code=$?; end=$(date +%s)
ok=$(sed -n 's/^rn_job_last_success_timestamp_seconds{[^}]*} //p' "$OUT" 2>/dev/null); [ $code = 0 ] && ok=$end
TMP=$(mktemp "$DIR/.job.XXXXXX")
cat > "$TMP" <<M
rn_job_last_run_timestamp_seconds{task="$name"} $end
rn_job_last_success_timestamp_seconds{task="$name"} ${ok:-0}
rn_job_last_exit_code{task="$name"} $code
rn_job_last_duration_seconds{task="$name"} $((end - start))
rn_job_expected_interval_seconds{task="$name"} $every
M
chmod 644 "$TMP"; mv "$TMP" "$OUT"; exit $code
