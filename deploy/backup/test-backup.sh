#!/usr/bin/env bash
# CI end-to-end check of the backup image: dump a real database into a local restic repository, then run the
# restore drill against a second, empty Postgres. Usage: test-backup.sh <backup-image>
# Expects a source Postgres on 127.0.0.1:5432 (user slate, password slate-ci, database slate) and a scratch
# Postgres on 127.0.0.1:5433 (user postgres, trust auth).
set -euo pipefail

image="$1"
work="$(mktemp -d)"
trap 'sudo rm -rf "$work"' EXIT
mkdir -p "$work/repo" "$work/data/library/.slate" "$work/data/auth"
echo '{"id":"ci"}' > "$work/data/library/.slate/library.json"
echo '[]' > "$work/data/auth/devices.json"

run() {
  docker run --rm --network host \
    -e RESTIC_REPOSITORY=/repo -e RESTIC_PASSWORD=slate-ci-restic \
    -v "$work/repo:/repo" -v "$work/data:/data" -v "$PWD:/src:ro" "$@"
}
source_db=(-e PGHOST=127.0.0.1 -e PGPORT=5432 -e PGUSER=slate -e PGPASSWORD=slate-ci -e PGDATABASE=slate)
snapshots() { run --entrypoint restic "$image" snapshots --host slate --tag "$1" --json | jq length; }

echo "--- tools"
run --entrypoint sh "$image" -c 'restic version && pg_dump --version && pg_restore --version && jq --version && kubectl version --client'

echo "--- seed the source database with the real schema and one item"
run "${source_db[@]}" --entrypoint psql "$image" -v ON_ERROR_STOP=1 -q \
  -c "create table schema_migrations (version int primary key, name text not null, applied_at timestamptz not null default now())" \
  -f /src/src/Slate.Lib.Api/Database/Migrations/0001_library.sql \
  -c "insert into schema_migrations (version, name) values (1, 'library')" \
  -c "insert into items (id, kind, path, title, body) values (gen_random_uuid(), 'note', 'Inbox/Backup check.md', 'Backup check', 'restored')"

echo "--- back up files and database"
run --entrypoint restic "$image" init
run --entrypoint restic "$image" backup --host slate --tag slate-files --tag run-ci1 /data/library /data/auth
run "${source_db[@]}" -e BACKUP_RUN_TAG=run-ci1 --entrypoint slate-db-backup "$image"
[ "$(snapshots slate-db)" -eq 1 ] || { echo "expected one database snapshot"; exit 1; }

echo "--- a failed dump must not leave a snapshot behind"
if run -e PGHOST=127.0.0.1 -e PGPORT=5432 -e PGUSER=slate -e PGPASSWORD=wrong -e PGDATABASE=slate \
  --entrypoint slate-db-backup "$image"; then
  echo "the database backup succeeded with a wrong password"; exit 1
fi
[ "$(snapshots slate-db)" -eq 1 ] || { echo "a failed dump created a snapshot"; exit 1; }

echo "--- a newer file snapshot without its database half (a half-failed night)"
run --entrypoint restic "$image" backup --host slate --tag slate-files --tag run-ci2 /data/library /data/auth

drill=(-e PGHOST=127.0.0.1 -e PGPORT=5433 -e PGUSER=postgres --entrypoint slate-restore-drill)

echo "--- the restore drill passes, using the newest complete set rather than the newest file snapshot"
run "${drill[@]}" -e DRILL_MIN_ITEMS=1 "$image" | tee "$work/drill.log"
grep -q "Restore drill passed for run-ci1" "$work/drill.log" || { echo "the drill did not use the complete set run-ci1"; exit 1; }

echo "--- the restore drill fails when the restored data falls short"
if run "${drill[@]}" -e DRILL_MIN_ITEMS=2 "$image"; then
  echo "the drill passed although the backup has only one item"; exit 1
fi

echo "Backup image checks passed."
