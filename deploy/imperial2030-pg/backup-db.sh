#!/bin/sh
# Daily compressed PostgreSQL backup from Docker Compose to private S3.
# Retains the latest 3 local dumps on the EC2 disk; S3 lifecycle expires daily/* after 30 days.
set -eu

APP_DIR="${APP_DIR:-/home/ubuntu/imperial2030-pg}"
BACKUP_DIR="${APP_DIR}/backups"
BACKUP_BUCKET="${BACKUP_BUCKET:-imperial2030-db-backups-267950237925-eu-central-1}"
AWS_REGION="${AWS_REGION:-eu-central-1}"
KEEP_LOCAL="${KEEP_LOCAL:-3}"

mkdir -p "${BACKUP_DIR}"
TS="$(date -u +%Y%m%d_%H%M%S)"
FILENAME="imperial2030_${TS}.dump"
TMP_FILE="${BACKUP_DIR}/.${FILENAME}.tmp"
FINAL_FILE="${BACKUP_DIR}/${FILENAME}"

cleanup() {
    rm -f "${TMP_FILE}"
}
trap cleanup EXIT

cd "${APP_DIR}"
docker compose exec -T postgres pg_dump -U imperial -d imperial2030 -Fc -Z 9 > "${TMP_FILE}"

if [ ! -s "${TMP_FILE}" ]; then
    echo "$(date -u +%FT%TZ) ERROR: pg_dump produced empty file" >&2
    exit 1
fi

mv "${TMP_FILE}" "${FINAL_FILE}"
chown ubuntu:ubuntu "${FINAL_FILE}" 2>/dev/null || true

aws s3 cp "${FINAL_FILE}" "s3://${BACKUP_BUCKET}/daily/${FILENAME}" --region "${AWS_REGION}" --only-show-errors

# Keep only the newest KEEP_LOCAL dumps on EC2 disk.
ls -1t "${BACKUP_DIR}"/imperial2030_*.dump 2>/dev/null | tail -n "+$((KEEP_LOCAL + 1))" | xargs -r rm -f

SIZE="$(du -h "${FINAL_FILE}" | cut -f1)"
echo "$(date -u +%FT%TZ) OK: uploaded s3://${BACKUP_BUCKET}/daily/${FILENAME} (${SIZE})"
