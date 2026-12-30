#!/bin/bash
# Copy of the uploaded files, next to the database backups.
set -euo pipefail; umask 077
B=/var/backups/postgres/uploads.tar.gz; trap 'rm -f "$B.part"' EXIT
tar -C /opt/ace/data -czf "$B.part" uploads; mv "$B.part" "$B"
