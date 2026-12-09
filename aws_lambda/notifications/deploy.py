"""Cross-platform deploy script for the Imperial 2030 Python email Lambda in AWS.

Usage:
  python aws_lambda/notifications/deploy.py
  python aws_lambda/notifications/deploy.py --from-local-settings Imperial2030.Functions/local.settings.json
"""

from __future__ import annotations

import argparse
import io
import json
from pathlib import Path
import secrets
import subprocess
import sys
import time
import zipfile

DEFAULT_REGION = "eu-central-1"
FUNCTION_NAME = "imperial2030-notifications"
ROLE_NAME = "imperial2030-notifications-lambda-role"
RUNTIME = "python3.13"
ARCHITECTURE = "arm64"
MEMORY_MB = 256
TIMEOUT_SECONDS = 30
SMTP_ENV_KEYS = (
    "SMTP_HOST",
    "SMTP_PORT",
    "SMTP_USERNAME",
    "SMTP_PASSWORD",
    "SMTP_FROM",
    "ADMIN_EMAIL",
)

TRUST_POLICY = {
    "Version": "2012-10-17",
    "Statement": [
        {
            "Effect": "Allow",
            "Principal": {"Service": "lambda.amazonaws.com"},
            "Action": "sts:AssumeRole",
        }
    ],
}


def run_aws(args: list[str], *, check: bool = True) -> subprocess.CompletedProcess[str]:
    return subprocess.run(
        ["aws", *args],
        text=True,
        capture_output=True,
        check=check,
    )


def ensure_role() -> str:
    res = run_aws(["iam", "get-role", "--role-name", ROLE_NAME], check=False)
    if res.returncode == 0:
        return json.loads(res.stdout)["Role"]["Arn"]

    created = run_aws(
        [
            "iam",
            "create-role",
            "--role-name",
            ROLE_NAME,
            "--assume-role-policy-document",
            json.dumps(TRUST_POLICY),
        ]
    )
    arn = json.loads(created.stdout)["Role"]["Arn"]
    run_aws(
        [
            "iam",
            "attach-role-policy",
            "--role-name",
            ROLE_NAME,
            "--policy-arn",
            "arn:aws:iam::aws:policy/service-role/AWSLambdaBasicExecutionRole",
        ]
    )
    print(f"Created IAM role: {arn} (waiting 10s for IAM propagation...)")
    time.sleep(10)
    return arn


def build_zip(source_file: Path) -> Path:
    zip_path = source_file.parent / "lambda_package.zip"
    with zipfile.ZipFile(zip_path, "w", compression=zipfile.ZIP_DEFLATED) as zf:
        zf.write(source_file, arcname="lambda_function.py")
    return zip_path


def load_smtp_from_local_settings(settings_path: Path) -> dict[str, str]:
    raw = json.loads(settings_path.read_text(encoding="utf-8"))
    values = raw.get("Values", raw)
    return {k: str(values[k]) for k in SMTP_ENV_KEYS if k in values and values[k]}


def ensure_function_url(region: str) -> str:
    res = run_aws(
        ["lambda", "get-function-url-config", "--region", region, "--function-name", FUNCTION_NAME],
        check=False,
    )
    if res.returncode == 0:
        url = json.loads(res.stdout)["FunctionUrl"]
    else:
        created = run_aws(
            [
                "lambda",
                "create-function-url-config",
                "--region",
                region,
                "--function-name",
                FUNCTION_NAME,
                "--auth-type",
                "NONE",
            ]
        )
        url = json.loads(created.stdout)["FunctionUrl"]

    # Both permissions are required by AWS Lambda Function URLs (InvokeFunctionUrl + InvokeFunction).
    for stmt_id, extra_args in (
        (
            "FunctionURLAllowPublicAccess",
            ["--action", "lambda:InvokeFunctionUrl", "--principal", "*", "--function-url-auth-type", "NONE"],
        ),
        (
            "FunctionURLInvokeAllowPublicAccess",
            ["--action", "lambda:InvokeFunction", "--principal", "*", "--invoked-via-function-url"],
        ),
    ):
        perm = run_aws(
            [
                "lambda",
                "add-permission",
                "--region",
                region,
                "--function-name",
                FUNCTION_NAME,
                "--statement-id",
                stmt_id,
                *extra_args,
            ],
            check=False,
        )
        if perm.returncode != 0 and "ResourceConflictException" not in perm.stderr:
            raise RuntimeError(f"Failed to add permission {stmt_id}: {perm.stderr}")

    return url


def wait_for_update(region: str) -> None:
    run_aws(
        ["lambda", "wait", "function-updated-v2", "--region", region, "--function-name", FUNCTION_NAME]
    )


def main() -> int:
    parser = argparse.ArgumentParser(description="Deploy Imperial 2030 Python email Lambda to AWS.")
    parser.add_argument("--region", default=DEFAULT_REGION)
    parser.add_argument(
        "--from-local-settings",
        type=Path,
        default=None,
        help="Optional path to Imperial2030.Functions/local.settings.json to populate SMTP_* and ADMIN_EMAIL env vars.",
    )
    parser.add_argument(
        "--api-key",
        default=None,
        help="Optional explicit NOTIFICATION_API_KEY (preserves existing key on update, or generates one on create).",
    )
    args = parser.parse_args()

    script_dir = Path(__file__).resolve().parent
    zip_path = build_zip(script_dir / "lambda_function.py")
    try:
        role_arn = ensure_role()
        existing = run_aws(
            ["lambda", "get-function-configuration", "--region", args.region, "--function-name", FUNCTION_NAME],
            check=False,
        )

        env_vars: dict[str, str] = {}
        if existing.returncode == 0:
            env_vars.update(
                (json.loads(existing.stdout).get("Environment") or {}).get("Variables") or {}
            )

        if args.api_key:
            env_vars["NOTIFICATION_API_KEY"] = args.api_key
        elif not env_vars.get("NOTIFICATION_API_KEY"):
            env_vars["NOTIFICATION_API_KEY"] = secrets.token_urlsafe(32)

        if args.from_local_settings:
            env_vars.update(load_smtp_from_local_settings(args.from_local_settings))

        if existing.returncode != 0:
            run_aws(
                [
                    "lambda",
                    "create-function",
                    "--region",
                    args.region,
                    "--function-name",
                    FUNCTION_NAME,
                    "--runtime",
                    RUNTIME,
                    "--architectures",
                    ARCHITECTURE,
                    "--role",
                    role_arn,
                    "--handler",
                    "lambda_function.lambda_handler",
                    "--memory-size",
                    str(MEMORY_MB),
                    "--timeout",
                    str(TIMEOUT_SECONDS),
                    "--zip-file",
                    f"fileb://{zip_path}",
                    "--environment",
                    json.dumps({"Variables": env_vars}),
                ]
            )
            run_aws(
                ["lambda", "wait", "function-active-v2", "--region", args.region, "--function-name", FUNCTION_NAME]
            )
            print(f"Created Lambda function: {FUNCTION_NAME} ({RUNTIME}, {ARCHITECTURE})")
        else:
            run_aws(
                [
                    "lambda",
                    "update-function-code",
                    "--region",
                    args.region,
                    "--function-name",
                    FUNCTION_NAME,
                    "--zip-file",
                    f"fileb://{zip_path}",
                ]
            )
            wait_for_update(args.region)
            run_aws(
                [
                    "lambda",
                    "update-function-configuration",
                    "--region",
                    args.region,
                    "--function-name",
                    FUNCTION_NAME,
                    "--runtime",
                    RUNTIME,
                    "--memory-size",
                    str(MEMORY_MB),
                    "--timeout",
                    str(TIMEOUT_SECONDS),
                    "--environment",
                    json.dumps({"Variables": env_vars}),
                ]
            )
            wait_for_update(args.region)
            print(f"Updated Lambda function: {FUNCTION_NAME}")

        function_url = ensure_function_url(args.region)
        smtp_ready = all(env_vars.get(k) for k in ("SMTP_HOST", "SMTP_USERNAME", "SMTP_PASSWORD"))
        print(f"Function URL: {function_url.rstrip('/')}")
        print(f"SMTP configured: {smtp_ready} (ADMIN_EMAIL set: {bool(env_vars.get('ADMIN_EMAIL'))})")
        return 0
    finally:
        if zip_path.exists():
            zip_path.unlink()


if __name__ == "__main__":
    sys.exit(main())
