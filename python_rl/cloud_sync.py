"""Optional S3 checkpoint sync, ONNX export, and email webhook hooks for cloud RL training.

Designed so local training stays untouched when no cloud flags are configured, and transient
network/S3/webhook failures log warnings rather than crashing a multi-hour training run.
"""

from __future__ import annotations

from dataclasses import dataclass
import json
import os
from pathlib import Path
import subprocess
import sys
import urllib.error
import urllib.request
from typing import Any, Iterable

DEFAULT_S3_PREFIX = "models"
DEFAULT_NOTIFY_TIMEOUT_SECONDS = 10
ROUTE_NEW_BEST_MODEL = "/api/NewBestModel"
ROUTE_TRAINING_STATUS = "/api/TrainingStatus"
API_KEY_HEADER = "x-functions-key"


@dataclass(frozen=True)
class CloudSyncConfig:
    """Configuration for S3 uploads and Lambda email notifications."""

    s3_bucket: str | None = None
    s3_prefix: str = DEFAULT_S3_PREFIX
    notify_url: str | None = None
    notify_key: str | None = None
    export_onnx_on_best: bool = False
    instance_type: str = ""

    @property
    def enabled(self) -> bool:
        return bool(self.s3_bucket or (self.notify_url and self.notify_key) or self.export_onnx_on_best)

    def s3_uri(self, bot_type: str, subdir: str = "") -> str:
        if not self.s3_bucket:
            return ""
        key_prefix = build_s3_key_prefix(self.s3_prefix, bot_type, subdir)
        return f"s3://{self.s3_bucket}/{key_prefix}/"


def build_s3_key_prefix(prefix: str, bot_type: str, subdir: str = "") -> str:
    parts = [p.strip("/") for p in (prefix, bot_type, subdir) if p and p.strip("/")]
    return "/".join(parts)


def upload_files_to_s3(
    bucket: str,
    key_prefix: str,
    local_paths: Iterable[str | Path],
    s3_client: Any = None,
) -> list[str]:
    """Upload existing local files to ``s3://{bucket}/{key_prefix}/{filename}``."""
    existing = [Path(p) for p in local_paths if p and Path(p).is_file()]
    if not existing:
        return []

    if s3_client is None:
        try:
            import boto3  # type: ignore[import-not-found]
        except ImportError:
            print("[cloud_sync] WARNING: boto3 not installed; skipping S3 upload.")
            return []
        s3_client = boto3.client("s3")

    uploaded: list[str] = []
    clean_prefix = key_prefix.strip("/")
    for file_path in existing:
        key = f"{clean_prefix}/{file_path.name}" if clean_prefix else file_path.name
        try:
            s3_client.upload_file(str(file_path), bucket, key)
            uploaded.append(f"s3://{bucket}/{key}")
        except Exception as exc:
            print(f"[cloud_sync] WARNING: failed to upload {file_path} to s3://{bucket}/{key}: {exc}")
    return uploaded


def export_best_onnx(
    bot_type: str,
    *,
    work_dir: str | Path = ".",
    python_executable: str | None = None,
    runner: Any = None,
) -> list[str]:
    """Export ``{bot_type}_best.zip`` to ONNX in a subprocess so training memory stays clean."""
    work_path = Path(work_dir)
    script_path = Path(__file__).resolve().parent / "export_onnx.py"
    cmd = [python_executable or sys.executable, str(script_path), "--bot-type", bot_type]
    run_fn = runner or subprocess.run
    try:
        run_fn(cmd, cwd=str(work_path), check=True)
    except Exception as exc:
        print(f"[cloud_sync] WARNING: ONNX export failed for {bot_type}: {exc}")
        return []

    exported: list[str] = []
    for filename in (f"{bot_type}.onnx", f"{bot_type}.onnx.data"):
        candidate = work_path / filename
        if candidate.is_file():
            exported.append(str(candidate))
    return exported


def post_notification(
    notify_url: str,
    notify_key: str,
    route: str,
    payload: dict[str, Any],
    *,
    timeout: int = DEFAULT_NOTIFY_TIMEOUT_SECONDS,
    opener: Any = None,
) -> bool:
    """POST a JSON notification to the Imperial 2030 Lambda Function URL."""
    url = notify_url.rstrip("/") + route
    body = json.dumps(payload).encode("utf-8")
    req = urllib.request.Request(
        url,
        data=body,
        method="POST",
        headers={
            "Content-Type": "application/json",
            API_KEY_HEADER: notify_key,
        },
    )
    urlopen_fn = opener or urllib.request.urlopen
    try:
        with urlopen_fn(req, timeout=timeout) as resp:
            status = getattr(resp, "status", 200)
            if 200 <= int(status) < 300:
                return True
            print(f"[cloud_sync] WARNING: notification {route} returned HTTP {status}")
            return False
    except (urllib.error.URLError, OSError, ValueError) as exc:
        print(f"[cloud_sync] WARNING: notification {route} failed: {exc}")
        return False


def sync_best_checkpoint(
    config: CloudSyncConfig,
    bot_type: str,
    paths: Any,
    result: Any,
    previous_margin: float | None,
    *,
    elapsed_minutes: float | None = None,
    work_dir: str | Path = ".",
    s3_client: Any = None,
    onnx_runner: Any = None,
    http_opener: Any = None,
) -> dict[str, Any]:
    """Export (optional), upload best artifacts to S3, and send /api/NewBestModel email."""
    exported_files: list[str] = []
    if config.export_onnx_on_best:
        exported_files = export_best_onnx(bot_type, work_dir=work_dir, runner=onnx_runner)

    best_files = [
        f"{paths.best_model}.zip",
        paths.best_vec_normalize,
        paths.best_eval,
        paths.eval_game,
        *exported_files,
    ]

    uploaded: list[str] = []
    s3_best_uri = ""
    if config.s3_bucket:
        key_prefix = build_s3_key_prefix(config.s3_prefix, bot_type, "best")
        uploaded = upload_files_to_s3(config.s3_bucket, key_prefix, best_files, s3_client=s3_client)
        s3_best_uri = config.s3_uri(bot_type, "best")
        if uploaded:
            print(f"[cloud_sync] Uploaded {len(uploaded)} best checkpoint file(s) to {s3_best_uri}")

    notified = False
    if config.notify_url and config.notify_key:
        payload = {
            "BotType": bot_type,
            "Timesteps": int(result.timesteps),
            "MeanMargin": float(result.mean_margin),
            "PreviousMeanMargin": float(previous_margin) if previous_margin is not None else None,
            "WinRate": float(result.win_rate),
            "Episodes": int(result.episodes),
            "Opponents": list(result.opponents),
            "S3Prefix": s3_best_uri,
            "OnnxExported": bool(exported_files),
            "InstanceType": config.instance_type,
            "ElapsedMinutes": round(float(elapsed_minutes), 1) if elapsed_minutes is not None else None,
        }
        notified = post_notification(
            config.notify_url,
            config.notify_key,
            ROUTE_NEW_BEST_MODEL,
            payload,
            opener=http_opener,
        )
        if notified:
            print(f"[cloud_sync] Sent NewBestModel notification for {bot_type}.")

    return {
        "exported_files": exported_files,
        "uploaded": uploaded,
        "notified": notified,
    }


def sync_latest_checkpoint(
    config: CloudSyncConfig,
    bot_type: str,
    local_files: Iterable[str | Path],
    *,
    s3_client: Any = None,
) -> list[str]:
    """Upload the latest resumable checkpoint artifacts to S3."""
    if not config.s3_bucket:
        return []
    key_prefix = build_s3_key_prefix(config.s3_prefix, bot_type, "latest")
    uploaded = upload_files_to_s3(config.s3_bucket, key_prefix, local_files, s3_client=s3_client)
    if uploaded:
        print(f"[cloud_sync] Synced {len(uploaded)} latest checkpoint file(s) to {config.s3_uri(bot_type, 'latest')}")
    return uploaded


def notify_training_status(
    config: CloudSyncConfig,
    bot_type: str,
    status: str,
    *,
    reason: str = "",
    timesteps: int | None = None,
    best_margin: float | None = None,
    elapsed_minutes: float | None = None,
    log_tail: str = "",
    http_opener: Any = None,
) -> bool:
    """Send a /api/TrainingStatus email when training finishes, stops, or fails."""
    if not (config.notify_url and config.notify_key):
        return False
    payload = {
        "BotType": bot_type,
        "Status": status,
        "Reason": reason,
        "Timesteps": int(timesteps) if timesteps is not None else None,
        "BestMeanMargin": float(best_margin) if best_margin is not None else None,
        "S3Prefix": config.s3_uri(bot_type),
        "InstanceType": config.instance_type,
        "ElapsedMinutes": round(float(elapsed_minutes), 1) if elapsed_minutes is not None else None,
        "LogTail": log_tail,
    }
    return post_notification(
        config.notify_url,
        config.notify_key,
        ROUTE_TRAINING_STATUS,
        payload,
        opener=http_opener,
    )
