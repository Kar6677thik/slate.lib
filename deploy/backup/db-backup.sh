#!/bin/sh
# Dumps the library database into restic as /slate.dump and prints the snapshot id.
# Connection settings come from the standard libpq variables (PGHOST, PGPORT, PGUSER, PGPASSWORD, PGDATABASE).
# --stdin-from-command means restic keeps no snapshot when pg_dump fails, so a broken dump never becomes "latest".
# BACKUP_RUN_TAG, when set, pairs this dump with the same night's file snapshot.
set -eu

output="$(restic backup --host slate --tag slate-db ${BACKUP_RUN_TAG:+--tag "$BACKUP_RUN_TAG"} --json \
  --stdin-from-command --stdin-filename slate.dump -- \
  pg_dump --format=custom --no-password)"
snapshot="$(printf '%s\n' "$output" | sed -n 's/.*"snapshot_id":"\([^"]*\)".*/\1/p' | tail -1)"
if [ -z "$snapshot" ]; then echo "restic reported no database snapshot." >&2; exit 1; fi
echo "Database dump stored as snapshot $snapshot." >&2
printf '%s\n' "$snapshot"
