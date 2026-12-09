"""AWS Lambda email notification handler for Imperial 2030.

Drop-in replacement for Imperial2030.Functions (Azure Functions):
  - POST /api/GameStarted
  - POST /api/GameFinished
Authenticated via the `x-functions-key` header (constant-time compare against
`NOTIFICATION_API_KEY` environment variable).
"""

from __future__ import annotations

import base64
from datetime import datetime
from email.mime.multipart import MIMEMultipart
from email.mime.text import MIMEText
import hmac
import html
import json
import logging
import os
import smtplib
import ssl
from typing import Any

logger = logging.getLogger()
logger.setLevel(logging.INFO)

DEFAULT_SMTP_PORT = 587
IMPLICIT_SSL_SMTP_PORT = 465
SMTP_TIMEOUT_SECONDS = 15

ROUTE_GAME_STARTED = "/api/gamestarted"
ROUTE_GAME_FINISHED = "/api/gamefinished"
API_KEY_HEADER = "x-functions-key"


def _esc(value: Any) -> str:
    """HTML-escape untrusted values before interpolating into HTML email bodies."""
    return html.escape("" if value is None else str(value), quote=True)


def _esc_join(values: list[Any] | None) -> str:
    return ", ".join(_esc(v) for v in (values or []))


def _format_date(raw: Any) -> str:
    if not raw:
        return ""
    text = str(raw).strip()
    try:
        iso = text[:-1] + "+00:00" if text.endswith("Z") else text
        dt = datetime.fromisoformat(iso)
        return dt.strftime("%Y-%m-%d %H:%M:%S")
    except ValueError:
        return text


def _get_field(payload: dict[str, Any], pascal_name: str, default: Any = None) -> Any:
    """Read either PascalCase (Server/NotificationService.cs) or camelCase JSON keys."""
    if pascal_name in payload:
        return payload[pascal_name]
    camel_name = pascal_name[0].lower() + pascal_name[1:]
    if camel_name in payload:
        return payload[camel_name]
    return default


def _json_response(status_code: int, message: str) -> dict[str, Any]:
    return {
        "statusCode": status_code,
        "headers": {"Content-Type": "application/json"},
        "body": json.dumps({"message": message}),
    }


def _extract_header(headers: dict[str, str] | None, target_name: str) -> str:
    if not headers:
        return ""
    lower_target = target_name.lower()
    for key, value in headers.items():
        if key.lower() == lower_target:
            return value or ""
    return ""


def _parse_json_body(event: dict[str, Any]) -> dict[str, Any] | None:
    raw_body = event.get("body")
    if not raw_body:
        return None
    if event.get("isBase64Encoded"):
        raw_body = base64.b64decode(raw_body).decode("utf-8")
    parsed = json.loads(raw_body)
    return parsed if isinstance(parsed, dict) else None


def send_email(to_address: str, subject: str, html_content: str) -> bool:
    """Send an HTML email over SMTP using environment variables matching Imperial2030.Functions."""
    host = os.environ.get("SMTP_HOST", "").strip()
    port_str = os.environ.get("SMTP_PORT", str(DEFAULT_SMTP_PORT)).strip()
    username = os.environ.get("SMTP_USERNAME", "").strip()
    password = os.environ.get("SMTP_PASSWORD", "")
    from_address = os.environ.get("SMTP_FROM", "").strip() or username

    if not host or not username or not password:
        logger.error("SMTP configuration is missing. Set SMTP_HOST, SMTP_USERNAME, and SMTP_PASSWORD.")
        return False

    try:
        port = int(port_str)
    except ValueError:
        port = DEFAULT_SMTP_PORT

    msg = MIMEMultipart("alternative")
    msg["Subject"] = subject
    msg["From"] = from_address
    msg["To"] = to_address
    msg.attach(MIMEText(html_content, "html", "utf-8"))

    context = ssl.create_default_context()
    try:
        if port == IMPLICIT_SSL_SMTP_PORT:
            with smtplib.SMTP_SSL(host, port, timeout=SMTP_TIMEOUT_SECONDS, context=context) as client:
                client.login(username, password)
                client.sendmail(from_address, [to_address], msg.as_string())
        else:
            with smtplib.SMTP(host, port, timeout=SMTP_TIMEOUT_SECONDS) as client:
                client.ehlo()
                client.starttls(context=context)
                client.ehlo()
                client.login(username, password)
                client.sendmail(from_address, [to_address], msg.as_string())
        return True
    except Exception:
        logger.exception("Failed to send email to %s", to_address)
        return False


def _handle_game_started(data: dict[str, Any]) -> dict[str, Any]:
    game_name = str(_get_field(data, "GameName", "") or "")
    host_name = _get_field(data, "HostName", "")
    player_count = _get_field(data, "PlayerCount", 0)
    player_names = _get_field(data, "PlayerNames", [])
    variant = bool(_get_field(data, "VariantBonusOnlyForTaxIncreases", False))
    started_date = _format_date(_get_field(data, "StartedDate", ""))

    # Plain-text subject (no HTML encoding, matching GameNotifications.cs)
    subject = f"Imperial 2030: Game '{game_name}' has started!"
    html_content = (
        f"<h1>Game Started: {_esc(game_name)}</h1>"
        f"<p><strong>Started:</strong> {_esc(started_date)}</p>"
        f"<p><strong>Host:</strong> {_esc(host_name)}</p>"
        f"<p><strong>Players:</strong> {_esc(player_count)}</p>"
        f"<p><strong>Names:</strong> {_esc_join(player_names)}</p>"
        f"<p><strong>Special Rules:</strong></p>"
        f"<ul>"
        f"<li>Variant Bonus Only For Tax Increases: {'Checked' if variant else 'Not Checked'}</li>"
        f"</ul>"
    )

    admin_email = os.environ.get("ADMIN_EMAIL", "").strip()
    if admin_email:
        send_email(admin_email, subject, html_content)
    else:
        logger.warning("ADMIN_EMAIL is not configured; skipping the admin notification.")

    return _json_response(200, "GameStarted processed.")


def _handle_game_finished(data: dict[str, Any]) -> dict[str, Any]:
    game_name = str(_get_field(data, "GameName", "") or "")
    winner_name = _get_field(data, "WinnerName", "")
    winner_vp = _get_field(data, "WinnerVP", 0)
    winner_email = (_get_field(data, "WinnerEmail", "") or "").strip()
    turns_taken = _get_field(data, "TurnsTaken", 0)
    started_date = _format_date(_get_field(data, "StartedDate", ""))
    finished_date = _format_date(_get_field(data, "FinishedDate", ""))
    host_name = _get_field(data, "HostName", "")
    player_count = _get_field(data, "PlayerCount", 0)
    player_names = _get_field(data, "PlayerNames", [])
    variant = bool(_get_field(data, "VariantBonusOnlyForTaxIncreases", False))
    summary = _get_field(data, "Summary", "")
    player_emails = _get_field(data, "PlayerEmails", []) or []

    subject = f"Imperial 2030: Game '{game_name}' has finished!"
    shared_html = (
        f"<p><strong>Winner:</strong> {_esc(winner_name)} ({_esc(winner_vp)} VP)</p>"
        f"<p><strong>Started:</strong> {_esc(started_date)}</p>"
        f"<p><strong>Host:</strong> {_esc(host_name)}</p>"
        f"<p><strong>Players:</strong> {_esc(player_count)}</p>"
        f"<p><strong>Names:</strong> {_esc_join(player_names)}</p>"
        f"<p><strong>Special Rules:</strong></p>"
        f"<ul>"
        f"<li>Variant Bonus Only For Tax Increases: {'Checked' if variant else 'Not Checked'}</li>"
        f"</ul>"
        f"<p><strong>Turns Taken:</strong> {_esc(turns_taken)}</p>"
        f"<p><strong>Finished:</strong> {_esc(finished_date)}</p>"
        f"<p><strong>Summary:</strong> {_esc(summary)}</p>"
    )

    base_html = f"<h1>Game Finished: {_esc(game_name)}</h1>{shared_html}"
    winner_html = (
        f"<h1>Game Finished: {_esc(game_name)}</h1>"
        f"<h2>Congratulations to the Winner: {_esc(winner_name)}!</h2>"
        f"{shared_html}"
    )

    sent_lower: set[str] = set()
    for raw_email in player_emails:
        email = (raw_email or "").strip()
        if not email:
            continue
        email_key = email.lower()
        if email_key in sent_lower:
            continue
        body = winner_html if (winner_email and email_key == winner_email.lower()) else base_html
        send_email(email, subject, body)
        sent_lower.add(email_key)

    admin_email = os.environ.get("ADMIN_EMAIL", "").strip()
    if admin_email and admin_email.lower() not in sent_lower:
        send_email(admin_email, subject, base_html)
        sent_lower.add(admin_email.lower())

    return _json_response(200, "GameFinished processed.")


def lambda_handler(event: dict[str, Any], _context: Any) -> dict[str, Any]:
    """AWS Lambda Function URL (payload v2.0) entrypoint."""
    expected_key = os.environ.get("NOTIFICATION_API_KEY", "")
    provided_key = _extract_header(event.get("headers"), API_KEY_HEADER)
    if not expected_key or not provided_key or not hmac.compare_digest(provided_key, expected_key):
        return _json_response(401, "Unauthorized.")

    http_info = (event.get("requestContext") or {}).get("http") or {}
    method = (http_info.get("method") or "POST").upper()
    if method != "POST":
        return _json_response(405, "Method Not Allowed.")

    raw_path = (event.get("rawPath") or http_info.get("path") or "").rstrip("/").lower()
    if raw_path not in (ROUTE_GAME_STARTED, ROUTE_GAME_FINISHED):
        return _json_response(404, "Not Found.")

    try:
        data = _parse_json_body(event)
    except (ValueError, json.JSONDecodeError):
        return _json_response(400, "Invalid JSON payload.")

    if data is None:
        return _json_response(400, "Empty or invalid payload.")

    try:
        if raw_path == ROUTE_GAME_STARTED:
            logger.info("GameStarted Lambda handler processing request.")
            return _handle_game_started(data)
        logger.info("GameFinished Lambda handler processing request.")
        return _handle_game_finished(data)
    except Exception:
        logger.exception("Unhandled error in notifications Lambda.")
        return _json_response(500, "Internal Server Error.")
