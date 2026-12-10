#!/bin/sh
# Monthly restore drill. Proves the latest backups can actually be restored, without touching production:
# the database dump goes into a throwaway Postgres (a sidecar in the drill pod, reached through the libpq
# variables PGHOST, PGPORT and PGUSER), and a few key files are restored into scratch space.
# Any failed check exits non-zero, which fails the Job.
set -eu
set -o pipefail

max_age_hours="${DRILL_MAX_AGE_HOURS:-48}"
min_items="${DRILL_MIN_ITEMS:-0}"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT INT TERM

fail() { echo "DRILL FAILED: $*" >&2; exit 1; }

# Fails unless the newest snapshot with this tag is recent enough.
check_age() {
  tag="$1"
  taken_at="$(restic snapshots --host slate --tag "$tag" --latest 1 --json | jq -r 'max_by(.time) | .time // empty')"
  [ -n "$taken_at" ] || fail "no $tag snapshot exists."
  taken="$(date -u -d "$(printf '%s' "$taken_at" | cut -c1-19 | tr T ' ')" +%s)"
  age_hours=$(( ($(date -u +%s) - taken) / 3600 ))
  [ "$age_hours" -le "$max_age_hours" ] || fail "the newest $tag snapshot is $age_hours hours old (limit $max_age_hours)."
  echo "Newest $tag snapshot: $taken_at ($age_hours hours old)."
}

check_age slate-files
check_age slate-db

echo "Restoring key files from the newest slate-files snapshot."
restic restore latest --host slate --tag slate-files --target "$work/files" \
  --include /data/library/.slate/library.json --include /data/auth/devices.json >/dev/null
test -s "$work/files/data/library/.slate/library.json" || fail "library.json is missing from the file backup."
test -s "$work/files/data/auth/devices.json" || fail "devices.json is missing from the file backup."

echo "Waiting for the scratch database."
tries=0
until pg_isready --quiet; do
  tries=$((tries + 1))
  [ "$tries" -lt 60 ] || fail "the scratch Postgres never became ready."
  sleep 1
done

echo "Restoring the newest database dump into a scratch database."
createdb slate_drill
restic dump --host slate --tag slate-db latest /slate.dump \
  | pg_restore --no-owner --single-transaction --exit-on-error --dbname slate_drill \
  || fail "pg_restore could not restore the dump."

version="$(psql --dbname slate_drill -tAc "select coalesce(max(version), 0) from schema_migrations")"
items="$(psql --dbname slate_drill -tAc "select count(*) from items")"
[ "$version" -ge 1 ] || fail "the restored database has no schema migrations."
[ "$items" -ge "$min_items" ] || fail "the restored database has $items items (expected at least $min_items)."
dropdb slate_drill

echo "Restore drill passed: schema version $version, $items items, key files present."
