#!/bin/sh
# Nightly backup: Slate's files and its Postgres database, into Slate's restic repository.
# Every snapshot is written with --host slate, so retention and "latest" only ever see this job's snapshots.
# Both snapshots of one night share a run-<timestamp> tag. If either half fails, the half that succeeded is
# forgotten again, so only complete file+database pairs remain for the restore drill and manual restores.
set -eu

BACKUP_RUN_TAG="run-$(date -u +%Y%m%dT%H%M%SZ)"
export BACKUP_RUN_TAG

namespace="${SLATE_NAMESPACE:-slate}"
deployment="${SLATE_DEPLOYMENT:-slate}"
status_file="/data/state/backup-status.json"
temporary_status="${status_file}.tmp"
replicas="$(kubectl -n "$namespace" get deployment "$deployment" -o jsonpath='{.spec.replicas}')"

finish() {
  result=$?
  # Bring the API back first: nothing below may keep Slate down.
  kubectl -n "$namespace" scale deployment "$deployment" --replicas="${replicas:-1}" >/dev/null || true
  if [ "$result" -eq 0 ]; then
    state="Succeeded"; detail="Encrypted backup of files${database_snapshot:+ and database} ($BACKUP_RUN_TAG) and integrity check completed."
  else
    state="Failed"; detail="Backup command failed with exit code $result."
    if [ -z "${set_complete:-}" ] && { [ -n "${snapshot:-}" ] || [ -n "${database_snapshot:-}" ]; }; then
      # shellcheck disable=SC2086 # intentionally split: one or two snapshot ids
      if restic forget ${snapshot:-} ${database_snapshot:-} >/dev/null 2>&1; then
        snapshot=""
        detail="$detail The incomplete $BACKUP_RUN_TAG snapshots were forgotten."
      else
        detail="$detail Forgetting the incomplete $BACKUP_RUN_TAG snapshots also failed; remove ${snapshot:-} ${database_snapshot:-} by hand."
      fi
    fi
  fi
  mkdir -p /data/state
  printf '{"state":"%s","completedAt":"%s","snapshot":"%s","detail":"%s"}\n' "$state" "$(date -u +%Y-%m-%dT%H:%M:%SZ)" "${snapshot:-unknown}" "$detail" > "$temporary_status"
  mv "$temporary_status" "$status_file"
  # The job runs as root; hand the file to the API's user (1654), as the host-level backup did.
  chown 1654:1654 "$status_file" 2>/dev/null || true
  exit "$result"
}

# A Job created by hand from this CronJob isn't serialized with the scheduled one. Refuse to run alongside
# another backup pod, so one job can't bring the API back in the middle of the other's quiet window.
others="$(kubectl -n "$namespace" get pods -l app.kubernetes.io/name=slate,app.kubernetes.io/component=backup \
  --field-selector=status.phase=Running -o name | grep -v "^pod/$(hostname)\$" || true)"
if [ -n "$others" ]; then
  echo "Another backup is running ($others); not starting a second one." >&2
  exit 75
fi
trap finish EXIT INT TERM

# Files and database are captured in the same quiet window, so a restore brings back a matching pair.
kubectl -n "$namespace" scale deployment "$deployment" --replicas=0 >/dev/null
kubectl -n "$namespace" wait --for=delete pod -l app.kubernetes.io/name=slate,app.kubernetes.io/component=api --timeout=180s >/dev/null

output="$(restic backup --host slate --tag slate-files --tag "$BACKUP_RUN_TAG" /data/library /data/assets /data/auth /data/state --exclude /data/state/backup-status.json --json)"
snapshot="$(printf '%s\n' "$output" | sed -n 's/.*"snapshot_id":"\([^"]*\)".*/\1/p' | tail -1)"

if [ -n "${PGHOST:-}" ]; then
  database_snapshot="$(slate-db-backup)"
else
  echo "PGHOST is not set; skipping the database dump."
fi
set_complete=1

# Restore the API before the slow repository maintenance.
kubectl -n "$namespace" scale deployment "$deployment" --replicas="${replicas:-1}" >/dev/null

restic forget --host slate --tag slate-files --keep-daily 7 --keep-weekly 4 --keep-monthly 6
restic forget --host slate --tag slate-db --keep-daily 7 --keep-weekly 4 --keep-monthly 6
restic prune
restic check
