#!/usr/bin/env bash
# EC2 cloud-init bootstrap & runner for Imperial 2030 RL training (Ubuntu 24.04 ARM64).
# Expected env vars injected by train_aws.py before sourcing/running this script:
#   S3_BUCKET, S3_PREFIX, BUNDLE_KEY, BOT_TYPE, ARCH, N_ENVS, TOTAL_TIMESTEPS,
#   EVAL_EVERY, EVAL_EPISODES, MAX_HOURS, EXCLUDE_OPPONENTS, EXTRA_TRAIN_ARGS,
#   IMPERIAL_NOTIFY_URL, IMPERIAL_NOTIFY_KEY, IMPERIAL_INSTANCE_TYPE, RUN_ID

set -uo pipefail
exec > >(tee -a /var/log/imperial-training.log) 2>&1

WORK_DIR="/opt/imperial2030-train"
VENV_DIR="/opt/rl-venv"
SERVER_DIR="${WORK_DIR}/server"
PY_DIR="${WORK_DIR}/python_rl"
SERVER_LOG="${WORK_DIR}/server.log"
TRAIN_LOG="${WORK_DIR}/train.log"
SPOT_FLAG="/tmp/spot_interrupted"
START_EPOCH="$(date +%s)"

echo "=== [bootstrap] Starting Imperial 2030 RL trainer (${BOT_TYPE}, arch=${ARCH}, n_envs=${N_ENVS}, max_hours=${MAX_HOURS}) ==="

export DEBIAN_FRONTEND=noninteractive
apt-get update -qq
apt-get install -y -qq python3-venv python3-pip libicu74 curl ca-certificates >/dev/null

mkdir -p "${WORK_DIR}"
if [ ! -d "${VENV_DIR}" ]; then
    python3 -m venv "${VENV_DIR}"
fi
"${VENV_DIR}/bin/pip" install --quiet --upgrade pip
if [ "$(uname -m)" = "x86_64" ]; then
    # Use the CPU-only PyTorch wheel on x86_64 (~200 MB vs ~2.5 GB CUDA wheel)
    "${VENV_DIR}/bin/pip" install --quiet torch --index-url https://download.pytorch.org/whl/cpu
    "${VENV_DIR}/bin/pip" install --quiet \
        gymnasium stable-baselines3 sb3-contrib requests tensorboard boto3 onnx onnxscript
else
    "${VENV_DIR}/bin/pip" install --quiet \
        torch gymnasium stable-baselines3 sb3-contrib requests tensorboard boto3 onnx onnxscript
fi

echo "=== [bootstrap] Downloading bundle s3://${S3_BUCKET}/${BUNDLE_KEY} ==="
"${VENV_DIR}/bin/python" - <<'PY'
import os, boto3
s3 = boto3.client("s3")
s3.download_file(os.environ["S3_BUCKET"], os.environ["BUNDLE_KEY"], "/tmp/training-bundle.tar.gz")
PY
tar -xzf /tmp/training-bundle.tar.gz -C "${WORK_DIR}"
rm -f /tmp/training-bundle.tar.gz
chmod +x "${SERVER_DIR}/Imperial2030.Server"

echo "=== [bootstrap] Checking S3 for existing checkpoints to resume ==="
"${VENV_DIR}/bin/python" - <<'PY'
import os
from pathlib import Path
import boto3

bucket = os.environ["S3_BUCKET"]
prefix = os.environ["S3_PREFIX"].strip("/")
bot = os.environ["BOT_TYPE"]
py_dir = Path("/opt/imperial2030-train/python_rl")
s3 = boto3.client("s3")

for sub in ("best", "latest"):
    key_prefix = f"{prefix}/{bot}/{sub}/"
    resp = s3.list_objects_v2(Bucket=bucket, Prefix=key_prefix)
    for obj in resp.get("Contents", []):
        key = obj["Key"]
        name = Path(key).name
        if not name:
            continue
        dest = py_dir / name
        print(f"[bootstrap] Downloading s3://{bucket}/{key} -> {dest}")
        s3.download_file(bucket, key, str(dest))
PY

TRAINING_PORT=5295
echo "=== [bootstrap] Starting C# training server on port ${TRAINING_PORT} ==="
(
    cd "${SERVER_DIR}"
    JWT_EPHEMERAL="$(head -c 32 /dev/urandom | base64 | tr -d '\n')"
    ASPNETCORE_URLS="http://127.0.0.1:5000" \
    Jwt__Key="${JWT_EPHEMERAL}" \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
        ./Imperial2030.Server --training >"${SERVER_LOG}" 2>&1
) &
SERVER_PID=$!

# Wait for TCP training port
SERVER_READY=0
for _ in $(seq 1 60); do
    if "${VENV_DIR}/bin/python" -c "import socket; s=socket.create_connection(('127.0.0.1', ${TRAINING_PORT}), 1); s.close()" 2>/dev/null; then
        SERVER_READY=1
        break
    fi
    sleep 1
done

if [ "${SERVER_READY}" -ne 1 ]; then
    echo "ERROR: C# training server failed to open port ${TRAINING_PORT}."
    tail -n 50 "${SERVER_LOG}" || true
fi

# Background Spot 2-minute interruption watcher (IMDSv2)
TRAIN_PID_FILE="/tmp/train.pid"
(
    while true; do
        TOKEN=$(curl -sS -m 2 -X PUT "http://169.254.169.254/latest/api/token" \
            -H "X-aws-ec2-metadata-token-ttl-seconds: 60" 2>/dev/null || true)
        if [ -n "${TOKEN}" ]; then
            CODE=$(curl -sS -m 2 -o /dev/null -w "%{http_code}" \
                -H "X-aws-ec2-metadata-token: ${TOKEN}" \
                "http://169.254.169.254/latest/meta-data/spot/instance-action" 2>/dev/null || echo "000")
            if [ "${CODE}" = "200" ]; then
                echo "[spot] 2-minute Spot interruption notice detected! Sending SIGTERM to train.py..."
                touch "${SPOT_FLAG}"
                if [ -f "${TRAIN_PID_FILE}" ]; then
                    kill -TERM "$(cat "${TRAIN_PID_FILE}")" 2>/dev/null || true
                fi
                break
            fi
        fi
        sleep 5
    done
) &
WATCHER_PID=$!

TRAIN_EXIT=1
if [ "${SERVER_READY}" -eq 1 ]; then
    echo "=== [bootstrap] Launching train.py for ${BOT_TYPE} ==="
    cd "${PY_DIR}"
    export OMP_NUM_THREADS=2
    export MKL_NUM_THREADS=2
    export OPENBLAS_NUM_THREADS=2

    TRAIN_ARGS=(
        train.py
        --bot-type "${BOT_TYPE}"
        --arch "${ARCH}"
        --n-envs "${N_ENVS}"
        --total-timesteps "${TOTAL_TIMESTEPS}"
        --eval-every "${EVAL_EVERY}"
        --eval-episodes "${EVAL_EPISODES}"
        --s3-bucket "${S3_BUCKET}"
        --s3-prefix "${S3_PREFIX}"
        --export-onnx-on-best
        --instance-type "${IMPERIAL_INSTANCE_TYPE}"
    )
    if [ -n "${EXCLUDE_OPPONENTS:-}" ]; then
        TRAIN_ARGS+=(--exclude-opponents "${EXCLUDE_OPPONENTS}")
    fi
    if [ -n "${IMPERIAL_NOTIFY_URL:-}" ]; then
        TRAIN_ARGS+=(--notify-url "${IMPERIAL_NOTIFY_URL}")
    fi
    if [ -n "${EXTRA_TRAIN_ARGS:-}" ]; then
        # shellcheck disable=SC2206
        EXTRA_ARR=(${EXTRA_TRAIN_ARGS})
        TRAIN_ARGS+=("${EXTRA_ARR[@]}")
    fi

    timeout --signal=TERM --kill-after=180s "${MAX_HOURS}h" \
        "${VENV_DIR}/bin/python" -u "${TRAIN_ARGS[@]}" > >(tee -a "${TRAIN_LOG}") 2>&1 &
    TRAIN_PID=$!
    echo "${TRAIN_PID}" > "${TRAIN_PID_FILE}"
    wait "${TRAIN_PID}"
    TRAIN_EXIT=$?
fi

kill "${WATCHER_PID}" 2>/dev/null || true
kill "${SERVER_PID}" 2>/dev/null || true

END_EPOCH="$(date +%s)"
ELAPSED_SEC=$((END_EPOCH - START_EPOCH))
ELAPSED_MIN="$(awk -v s="${START_EPOCH}" -v e="${END_EPOCH}" 'BEGIN { printf "%.1f", (e - s) / 60.0 }')"
MAX_CAP_SEC=$((MAX_HOURS * 3600))

STATUS="Completed"
REASON="Finished requested ${TOTAL_TIMESTEPS} timesteps"
if [ "${SERVER_READY}" -ne 1 ]; then
    STATUS="Failed"
    REASON="C# training server failed to start on port ${TRAINING_PORT}"
elif [ -f "${SPOT_FLAG}" ]; then
    STATUS="SpotInterrupted"
    REASON="AWS Spot 2-minute interruption notice; latest checkpoint synced to S3"
elif [ "${TRAIN_EXIT}" -eq 124 ] || { [ "${TRAIN_EXIT}" -eq 137 ] && [ "${ELAPSED_SEC}" -ge "${MAX_CAP_SEC}" ]; }; then
    STATUS="TimeCapReached"
    REASON="Reached --max-hours ${MAX_HOURS}h safety cap; latest checkpoint synced to S3"
elif [ "${TRAIN_EXIT}" -ne 0 ]; then
    STATUS="Failed"
    REASON="train.py exited with code ${TRAIN_EXIT}"
fi

echo "=== [bootstrap] Uploading run logs & sending final status (${STATUS}) ==="
export FINAL_STATUS="${STATUS}"
export FINAL_REASON="${REASON}"
export FINAL_ELAPSED_MIN="${ELAPSED_MIN}"
"${VENV_DIR}/bin/python" - <<'PY'
import json, os, sys
from pathlib import Path
import boto3

sys.path.insert(0, "/opt/imperial2030-train/python_rl")
from cloud_sync import CloudSyncConfig, notify_training_status

bucket = os.environ["S3_BUCKET"]
prefix = os.environ["S3_PREFIX"].strip("/")
bot = os.environ["BOT_TYPE"]
run_id = os.environ["RUN_ID"]
s3 = boto3.client("s3")

for log_path in (Path("/opt/imperial2030-train/train.log"), Path("/opt/imperial2030-train/server.log"), Path("/var/log/imperial-training.log")):
    if log_path.is_file():
        try:
            s3.upload_file(str(log_path), bucket, f"{prefix}/{bot}/runs/{run_id}/{log_path.name}")
        except Exception as exc:
            print(f"[bootstrap] log upload failed for {log_path}: {exc}")

best_margin = None
timesteps = None
eval_path = Path(f"/opt/imperial2030-train/python_rl/{bot}_best_eval.json")
if eval_path.is_file():
    try:
        rec = json.loads(eval_path.read_text(encoding="utf-8"))
        best_margin = rec.get("mean_margin")
    except Exception:
        pass

sched_path = Path(f"/opt/imperial2030-train/python_rl/{bot}_schedule_state.json")
if sched_path.is_file():
    try:
        st = json.loads(sched_path.read_text(encoding="utf-8"))
        timesteps = st.get("checkpoint_timesteps")
    except Exception:
        pass

tail = ""
tlog = Path("/opt/imperial2030-train/train.log")
if tlog.is_file():
    lines = tlog.read_text(encoding="utf-8", errors="replace").splitlines()
    tail = "\n".join(lines[-25:])
elif Path("/opt/imperial2030-train/server.log").is_file():
    lines = Path("/opt/imperial2030-train/server.log").read_text(encoding="utf-8", errors="replace").splitlines()
    tail = "\n".join(lines[-25:])

cfg = CloudSyncConfig(
    s3_bucket=bucket,
    s3_prefix=prefix,
    notify_url=os.environ.get("IMPERIAL_NOTIFY_URL") or None,
    notify_key=os.environ.get("IMPERIAL_NOTIFY_KEY") or None,
    instance_type=os.environ.get("IMPERIAL_INSTANCE_TYPE", ""),
)
notify_training_status(
    cfg,
    bot,
    os.environ["FINAL_STATUS"],
    reason=os.environ["FINAL_REASON"],
    timesteps=timesteps,
    best_margin=best_margin,
    elapsed_minutes=float(os.environ["FINAL_ELAPSED_MIN"]),
    log_tail=tail,
)
PY

echo "=== [bootstrap] Done (${STATUS}). Shutting down to auto-terminate EC2... ==="
sleep 5
shutdown -h now
