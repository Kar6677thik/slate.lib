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

# The newest complete backup set: a file snapshot and a database snapshot that share a run-<timestamp> tag.
# Prints "<run> <files id> <database id> <time>", or nothing when no complete set exists.
newest_set() {
  restic snapshots --host slate --json | jq -r '
    [ .[] | . as $s | ($s.tags // [])[] | select(startswith("run-")) | {run: ., s: $s} ]
    | group_by(.run)
    | map({ run: .[0].run,
            files: (map(select(.s.tags | index("slate-files"))) | .[0].s),
            db: (map(select(.s.tags | index("slate-db"))) | .[0].s) })
    | map(select(.files != null and .db != null))
    | max_by(.run)
    | if . == null then empty else "\(.run) \(.files.id) \(.db.id) \(.files.time)" end'
}

set_line="$(newest_set)"
[ -n "$set_line" ] || fail "no complete file+database backup set exists."
# shellcheck disable=SC2086 # split the four space-free fields
set -- $set_line
run="$1"; files_id="$2"; database_id="$3"; taken_at="$4"
taken="$(date -u -d "$(printf '%s' "$taken_at" | cut -c1-19 | tr T ' ')" +%s)"
age_hours=$(( ($(date -u +%s) - taken) / 3600 ))
[ "$age_hours" -le "$max_age_hours" ] || fail "the newest complete backup ($run) is $age_hours hours old (limit $max_age_hours)."
echo "Drilling backup set $run: files $files_id, database $database_id ($age_hours hours old)."

echo "Restoring key files from the set's file snapshot."
restic restore "$files_id" --target "$work/files" \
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

echo "Restoring the set's database dump into a scratch database."
createdb slate_drill
restic dump "$database_id" /slate.dump \
  | pg_restore --no-owner --single-transaction --exit-on-error --dbname slate_drill \
  || fail "pg_restore could not restore the dump."

version="$(psql --dbname slate_drill -tAc "select coalesce(max(version), 0) from schema_migrations")"
items="$(psql --dbname slate_drill -tAc "select count(*) from items")"
[ "$version" -ge 1 ] || fail "the restored database has no schema migrations."
[ "$items" -ge "$min_items" ] || fail "the restored database has $items items (expected at least $min_items)."
dropdb slate_drill

echo "Restore drill passed for $run: schema version $version, $items items, key files present."
