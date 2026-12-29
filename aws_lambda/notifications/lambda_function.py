"""AWS Lambda email notification handler for Imperial 2030.

Drop-in replacement for Imperial2030.Functions (Azure Functions), plus RL training alerts:
  - POST /api/GameStarted
  - POST /api/GameFinished
  - POST /api/NewBestModel
  - POST /api/TrainingStatus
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
ROUTE_NEW_BEST_MODEL = "/api/newbestmodel"
ROUTE_TRAINING_STATUS = "/api/trainingstatus"
ROUTE_PASSWORD_RESET = "/api/passwordreset"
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


def _render_standings_table(standings: Any) -> str:
    """Render an email-safe leaderboard table matching the Game Over results pop-up."""
    if not isinstance(standings, list) or not standings:
        return ""

    rows_html: list[str] = []
    for idx, entry in enumerate(standings, start=1):
        if not isinstance(entry, dict):
            continue
        rank = _get_field(entry, "Rank", idx)
        player_name = _get_field(entry, "PlayerName", "")
        cash = _get_field(entry, "Cash", 0)
        bond_value = _get_field(entry, "BondValue", 0)
        total_vp = _get_field(entry, "TotalVP", 0)

        is_winner = rank == 1
        row_bg = "#fef3c7" if is_winner else ("#ffffff" if idx % 2 == 1 else "#f8fafc")
        rank_label = f"&#x1F451; #{_esc(rank)}" if is_winner else f"#{_esc(rank)}"
        name_weight = "font-weight:bold;" if is_winner else "font-weight:600;"
        vp_color = "#b45309" if is_winner else "#0f172a"

        rows_html.append(
            f'<tr style="background-color:{row_bg};border-bottom:1px solid #e2e8f0;">'
            f'<td style="padding:8px 10px;text-align:left;white-space:nowrap;{name_weight}">{rank_label}</td>'
            f'<td style="padding:8px 10px;text-align:left;{name_weight}color:#0f172a;">{_esc(player_name)}</td>'
            f'<td style="padding:8px 10px;text-align:right;white-space:nowrap;color:#15803d;">{_esc(cash)}&nbsp;M</td>'
            f'<td style="padding:8px 10px;text-align:right;white-space:nowrap;color:#0369a1;">{_esc(bond_value)}&nbsp;VP</td>'
            f'<td style="padding:8px 10px;text-align:right;white-space:nowrap;font-weight:bold;color:{vp_color};">{_esc(total_vp)}</td>'
            f"</tr>"
        )

    if not rows_html:
        return ""

    return (
        '<h3 style="margin:16px 0 8px 0;">Final Standings</h3>'
        '<table style="border-collapse:collapse;width:100%;max-width:560px;'
        'font-family:Arial,Helvetica,sans-serif;font-size:14px;border:1px solid #cbd5e1;">'
        "<thead>"
        '<tr style="background-color:#1e293b;color:#ffffff;">'
        '<th style="padding:8px 10px;text-align:left;">Rank</th>'
        '<th style="padding:8px 10px;text-align:left;">Player</th>'
        '<th style="padding:8px 10px;text-align:right;">Cash</th>'
        '<th style="padding:8px 10px;text-align:right;">Bond Value</th>'
        '<th style="padding:8px 10px;text-align:right;">Total VP</th>'
        "</tr>"
        "</thead>"
        f'<tbody>{"".join(rows_html)}</tbody>'
        "</table>"
    )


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
    standings = _get_field(data, "Standings", [])
    variant = bool(_get_field(data, "VariantBonusOnlyForTaxIncreases", False))
    summary = _get_field(data, "Summary", "")
    player_emails = _get_field(data, "PlayerEmails", []) or []

    standings_html = _render_standings_table(standings)

    subject = f"Imperial 2030: Game '{game_name}' has finished!"
    shared_html = (
        f"<p><strong>Winner:</strong> {_esc(winner_name)} ({_esc(winner_vp)} VP)</p>"
        f"<p><strong>Summary:</strong> {_esc(summary)}</p>"
        f"{standings_html}"
        f"<p><strong>Turns Taken:</strong> {_esc(turns_taken)}</p>"
        f"<p><strong>Started:</strong> {_esc(started_date)}</p>"
        f"<p><strong>Finished:</strong> {_esc(finished_date)}</p>"
        f"<p><strong>Host:</strong> {_esc(host_name)}</p>"
        f"<p><strong>Players:</strong> {_esc(player_count)} ({_esc_join(player_names)})</p>"
        f"<p><strong>Special Rules:</strong></p>"
        f"<ul>"
        f"<li>Variant Bonus Only For Tax Increases: {'Checked' if variant else 'Not Checked'}</li>"
        f"</ul>"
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


def _format_float(value: Any, fmt: str = "+.2f") -> str:
    if value is None:
        return "n/a"
    try:
        return format(float(value), fmt)
    except (TypeError, ValueError):
        return str(value)


def _format_int(value: Any) -> str:
    if value is None:
        return "0"
    try:
        return f"{int(value):,}"
    except (TypeError, ValueError):
        return str(value)


def _handle_new_best_model(data: dict[str, Any]) -> dict[str, Any]:
    bot_type = str(_get_field(data, "BotType", "RL") or "RL")
    timesteps = _get_field(data, "Timesteps", 0)
    mean_margin = _get_field(data, "MeanMargin")
    previous_margin = _get_field(data, "PreviousMeanMargin")
    win_rate = _get_field(data, "WinRate")
    episodes = _get_field(data, "Episodes", 0)
    opponents = _get_field(data, "Opponents", [])
    s3_prefix = str(_get_field(data, "S3Prefix", "") or "")
    onnx_exported = bool(_get_field(data, "OnnxExported", False))
    instance_type = str(_get_field(data, "InstanceType", "") or "")
    elapsed_minutes = _get_field(data, "ElapsedMinutes")

    margin_str = _format_float(mean_margin, "+.2f")
    win_pct = (
        f"{float(win_rate) * 100:.1f}%"
        if win_rate is not None
        else "n/a"
    )
    delta_str = ""
    if mean_margin is not None and previous_margin is not None:
        try:
            delta = float(mean_margin) - float(previous_margin)
            delta_str = f" (prev {_format_float(previous_margin, '+.2f')}, delta {delta:+.2f})"
        except (TypeError, ValueError):
            delta_str = ""

    subject = (
        f"Imperial 2030 RL: New best {bot_type} "
        f"(margin {margin_str}, win {win_pct} @ {_format_int(timesteps)} steps)"
    )
    rows = [
        f"<h1>New Best Model: {_esc(bot_type)}</h1>",
        f"<p><strong>Timesteps:</strong> {_esc(_format_int(timesteps))}</p>",
        f"<p><strong>Mean Margin:</strong> {_esc(margin_str)}{_esc(delta_str)}</p>",
        f"<p><strong>Win Rate:</strong> {_esc(win_pct)} ({_esc(episodes)} eval games)</p>",
        f"<p><strong>Opponents:</strong> {_esc_join(opponents)}</p>",
        f"<p><strong>ONNX Exported:</strong> {'Yes' if onnx_exported else 'No'}</p>",
    ]
    if s3_prefix:
        rows.append(f"<p><strong>S3 Location:</strong> <code>{_esc(s3_prefix)}</code></p>")
    if instance_type:
        rows.append(f"<p><strong>Host:</strong> {_esc(instance_type)}</p>")
    if elapsed_minutes is not None:
        rows.append(f"<p><strong>Elapsed:</strong> {_esc(_format_float(elapsed_minutes, '.1f'))} min</p>")

    html_content = "".join(rows)
    admin_email = os.environ.get("ADMIN_EMAIL", "").strip()
    if admin_email:
        send_email(admin_email, subject, html_content)
    else:
        logger.warning("ADMIN_EMAIL is not configured; skipping NewBestModel notification.")

    return _json_response(200, "NewBestModel processed.")


def _handle_training_status(data: dict[str, Any]) -> dict[str, Any]:
    bot_type = str(_get_field(data, "BotType", "RL") or "RL")
    status = str(_get_field(data, "Status", "Finished") or "Finished")
    reason = str(_get_field(data, "Reason", "") or "")
    timesteps = _get_field(data, "Timesteps")
    best_margin = _get_field(data, "BestMeanMargin")
    s3_prefix = str(_get_field(data, "S3Prefix", "") or "")
    instance_type = str(_get_field(data, "InstanceType", "") or "")
    elapsed_minutes = _get_field(data, "ElapsedMinutes")
    log_tail = str(_get_field(data, "LogTail", "") or "")

    subject = f"Imperial 2030 RL: {bot_type} training {status}"
    rows = [
        f"<h1>Training {_esc(status)}: {_esc(bot_type)}</h1>",
    ]
    if reason:
        rows.append(f"<p><strong>Reason:</strong> {_esc(reason)}</p>")
    if timesteps is not None:
        rows.append(f"<p><strong>Timesteps:</strong> {_esc(_format_int(timesteps))}</p>")
    if best_margin is not None:
        rows.append(f"<p><strong>Best Mean Margin:</strong> {_esc(_format_float(best_margin, '+.2f'))}</p>")
    if instance_type:
        rows.append(f"<p><strong>Host:</strong> {_esc(instance_type)}</p>")
    if elapsed_minutes is not None:
        rows.append(f"<p><strong>Elapsed:</strong> {_esc(_format_float(elapsed_minutes, '.1f'))} min</p>")
    if s3_prefix:
        rows.append(f"<p><strong>S3 Location:</strong> <code>{_esc(s3_prefix)}</code></p>")
    if log_tail:
        rows.append(f"<p><strong>Log Tail:</strong></p><pre>{_esc(log_tail)}</pre>")

    html_content = "".join(rows)
    admin_email = os.environ.get("ADMIN_EMAIL", "").strip()
    if admin_email:
        send_email(admin_email, subject, html_content)
    else:
        logger.warning("ADMIN_EMAIL is not configured; skipping TrainingStatus notification.")

    return _json_response(200, "TrainingStatus processed.")


def _handle_password_reset(data: dict[str, Any]) -> dict[str, Any]:
    to_email = str(_get_field(data, "ToEmail", "") or "").strip()
    user_name = str(_get_field(data, "UserName", "") or "").strip()
    reset_url = str(_get_field(data, "ResetUrl", "") or "").strip()

    if not to_email or not reset_url:
        return _json_response(400, "ToEmail and ResetUrl are required.")

    lower_url = reset_url.lower()
    if not (lower_url.startswith("https://") or lower_url.startswith("http://")):
        return _json_response(400, "ResetUrl must use http or https.")

    subject = "Imperial 2030: Password Reset Request"
    greeting = f"Hello {_esc(user_name)}," if user_name else "Hello,"
    escaped_url = _esc(reset_url)
    html_content = (
        f"<h1>Imperial 2030 Password Reset</h1>"
        f"<p>{greeting}</p>"
        f"<p>We received a request to reset the password for your Imperial 2030 account"
        + (f" (<strong>{_esc(user_name)}</strong>)" if user_name else "")
        + ".</p>"
        f'<p><a href="{escaped_url}" style="display:inline-block;padding:10px 18px;'
        f'background:#0d6efd;color:#ffffff;text-decoration:none;border-radius:6px;font-weight:bold;">'
        f"Reset Password</a></p>"
        f"<p>Or copy and paste this link into your browser:</p>"
        f"<p><code>{escaped_url}</code></p>"
        f"<p style=\"color:#666;font-size:12px;\">If you did not request a password reset, you can safely ignore this email.</p>"
    )

    if not send_email(to_email, subject, html_content):
        return _json_response(502, "Failed to send password reset email.")

    return _json_response(200, "PasswordReset processed.")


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
    if raw_path not in (
        ROUTE_GAME_STARTED,
        ROUTE_GAME_FINISHED,
        ROUTE_NEW_BEST_MODEL,
        ROUTE_TRAINING_STATUS,
        ROUTE_PASSWORD_RESET,
    ):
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
        if raw_path == ROUTE_GAME_FINISHED:
            logger.info("GameFinished Lambda handler processing request.")
            return _handle_game_finished(data)
        if raw_path == ROUTE_NEW_BEST_MODEL:
            logger.info("NewBestModel Lambda handler processing request.")
            return _handle_new_best_model(data)
        if raw_path == ROUTE_PASSWORD_RESET:
            logger.info("PasswordReset Lambda handler processing request.")
            return _handle_password_reset(data)
        logger.info("TrainingStatus Lambda handler processing request.")
        return _handle_training_status(data)
    except Exception:
        logger.exception("Unhandled error in notifications Lambda.")
        return _json_response(500, "Internal Server Error.")
