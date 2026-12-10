FROM registry.k8s.io/kubectl:v1.32.2 AS kubectl
FROM restic/restic:0.19.1
USER root
# pg_dump and pg_restore must be at least as new as the server they talk to (Postgres 17).
RUN apk add --no-cache postgresql17-client jq
COPY --from=kubectl /bin/kubectl /usr/local/bin/kubectl
COPY deploy/backup/backup.sh /usr/local/bin/slate-backup
COPY deploy/backup/db-backup.sh /usr/local/bin/slate-db-backup
COPY deploy/backup/restore-drill.sh /usr/local/bin/slate-restore-drill
RUN chmod 0555 /usr/local/bin/slate-backup /usr/local/bin/slate-db-backup /usr/local/bin/slate-restore-drill
ENTRYPOINT ["/usr/local/bin/slate-backup"]
