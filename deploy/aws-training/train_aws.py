"""Cross-platform AWS EC2 RL training launcher for Imperial 2030.

Provisions a private versioned S3 bucket + least-privilege IAM instance profile, packages a
linux-arm64 self-contained Server + python_rl bundle, launches a Graviton Spot/On-Demand EC2
trainer that auto-terminates when finished, and downloads best checkpoints + ONNX exports.

Usage:
  python deploy/aws-training/train_aws.py setup
  python deploy/aws-training/train_aws.py launch --bot-type RL-8
  python deploy/aws-training/train_aws.py status --bot-type RL-8
  python deploy/aws-training/train_aws.py download --bot-type RL-8 --to-server
  python deploy/aws-training/train_aws.py stop
"""

from __future__ import annotations

import argparse
from datetime import datetime, timezone
import json
from pathlib import Path
import shlex
import shutil
import subprocess
import sys
import tarfile
import tempfile
import time

DEFAULT_REGION = "eu-central-1"
DEFAULT_INSTANCE_TYPE = "m7i-flex.large"
DEFAULT_AMI_ARM64 = "ami-0dccbb0cffb0012ff"  # Ubuntu 24.04 LTS ARM64 (eu-central-1)
DEFAULT_AMI_AMD64 = "ami-097e7218dec2c9c44"  # Ubuntu 24.04 LTS AMD64 (eu-central-1)
DEFAULT_SG_ID = "sg-0ad181cd44325969c"
DEFAULT_KEY_NAME = "imperial2030-aws"
DEFAULT_S3_PREFIX = "models"
DEFAULT_VOLUME_GB = 20
DEFAULT_N_ENVS = 2
DEFAULT_TOTAL_TIMESTEPS = 20_000_000
DEFAULT_MAX_HOURS = 72
DEFAULT_EVAL_EVERY = 100_000
DEFAULT_EVAL_EPISODES = 40

ROLE_NAME = "imperial2030-rl-trainer-role"
INSTANCE_PROFILE_NAME = "imperial2030-rl-trainer-profile"
POLICY_NAME = "imperial2030-rl-trainer-s3-policy"
LAMBDA_FUNCTION_NAME = "imperial2030-notifications"
TRAINER_TAG_KEY = "Role"
TRAINER_TAG_VALUE = "imperial2030-rl-trainer"

REPO_ROOT = Path(__file__).resolve().parents[2]
SERVER_CSPROJ = REPO_ROOT / "Server" / "Imperial2030.Server.csproj"
SERVER_DIR = REPO_ROOT / "Server"
PYTHON_RL_DIR = REPO_ROOT / "python_rl"
BOOTSTRAP_PATH = Path(__file__).resolve().parent / "bootstrap.sh"

EC2_TRUST_POLICY = {
    "Version": "2012-10-17",
    "Statement": [
        {
            "Effect": "Allow",
            "Principal": {"Service": "ec2.amazonaws.com"},
            "Action": "sts:AssumeRole",
        }
    ],
}


def run_aws(args: list[str], *, region: str | None = None, check: bool = True) -> subprocess.CompletedProcess[str]:
    cmd = ["aws"]
    if region:
        cmd.extend(["--region", region])
    cmd.extend(args)
    res = subprocess.run(cmd, text=True, capture_output=True, check=False)
    if check and res.returncode != 0:
        err = (res.stderr or res.stdout or "").strip()
        summary = " ".join(args[:3])
        raise RuntimeError(f"aws {summary} failed (exit {res.returncode}): {err}")
    return res


def get_account_id() -> str:
    res = run_aws(["sts", "get-caller-identity", "--output", "json"])
    return json.loads(res.stdout)["Account"]


def default_bucket_name(account_id: str) -> str:
    return f"imperial2030-rl-training-{account_id}"


def ensure_bucket(bucket: str, region: str) -> None:
    head = run_aws(["s3api", "head-bucket", "--bucket", bucket], region=region, check=False)
    if head.returncode != 0:
        create_args = ["s3api", "create-bucket", "--bucket", bucket]
        if region != "us-east-1":
            create_args.extend(["--create-bucket-configuration", f"LocationConstraint={region}"])
        run_aws(create_args, region=region)
        print(f"Created S3 bucket: s3://{bucket}")
    else:
        print(f"S3 bucket already exists: s3://{bucket}")

    run_aws(
        [
            "s3api",
            "put-public-access-block",
            "--bucket",
            bucket,
            "--public-access-block-configuration",
            "BlockPublicAcls=true,IgnorePublicAcls=true,BlockPublicPolicy=true,RestrictPublicBuckets=true",
        ],
        region=region,
    )
    run_aws(
        [
            "s3api",
            "put-bucket-encryption",
            "--bucket",
            bucket,
            "--server-side-encryption-configuration",
            json.dumps(
                {
                    "Rules": [
                        {
                            "ApplyServerSideEncryptionByDefault": {"SSEAlgorithm": "AES256"},
                            "BucketKeyEnabled": True,
                        }
                    ]
                }
            ),
        ],
        region=region,
    )
    run_aws(
        [
            "s3api",
            "put-bucket-versioning",
            "--bucket",
            bucket,
            "--versioning-configuration",
            "Status=Enabled",
        ],
        region=region,
    )


def ensure_instance_profile(bucket: str) -> str:
    created_new = False
    role_check = run_aws(["iam", "get-role", "--role-name", ROLE_NAME], check=False)
    if role_check.returncode != 0:
        run_aws(
            [
                "iam",
                "create-role",
                "--role-name",
                ROLE_NAME,
                "--assume-role-policy-document",
                json.dumps(EC2_TRUST_POLICY),
            ]
        )
        print(f"Created IAM role: {ROLE_NAME}")
        created_new = True
    else:
        print(f"IAM role already exists: {ROLE_NAME}")

    policy_doc = {
        "Version": "2012-10-17",
        "Statement": [
            {
                "Effect": "Allow",
                "Action": ["s3:ListBucket"],
                "Resource": [f"arn:aws:s3:::{bucket}"],
            },
            {
                "Effect": "Allow",
                "Action": ["s3:GetObject", "s3:PutObject"],
                "Resource": [f"arn:aws:s3:::{bucket}/*"],
            },
        ],
    }
    run_aws(
        [
            "iam",
            "put-role-policy",
            "--role-name",
            ROLE_NAME,
            "--policy-name",
            POLICY_NAME,
            "--policy-document",
            json.dumps(policy_doc),
        ]
    )

    prof_check = run_aws(
        ["iam", "get-instance-profile", "--instance-profile-name", INSTANCE_PROFILE_NAME],
        check=False,
    )
    if prof_check.returncode != 0:
        run_aws(["iam", "create-instance-profile", "--instance-profile-name", INSTANCE_PROFILE_NAME])
        run_aws(
            [
                "iam",
                "add-role-to-instance-profile",
                "--instance-profile-name",
                INSTANCE_PROFILE_NAME,
                "--role-name",
                ROLE_NAME,
            ]
        )
        print(f"Created IAM instance profile: {INSTANCE_PROFILE_NAME}")
        created_new = True
    else:
        roles = json.loads(prof_check.stdout)["InstanceProfile"].get("Roles", [])
        if not any(r["RoleName"] == ROLE_NAME for r in roles):
            run_aws(
                [
                    "iam",
                    "add-role-to-instance-profile",
                    "--instance-profile-name",
                    INSTANCE_PROFILE_NAME,
                    "--role-name",
                    ROLE_NAME,
                ]
            )
            created_new = True
        print(f"IAM instance profile ready: {INSTANCE_PROFILE_NAME}")

    if created_new:
        print("Waiting 10s for IAM instance profile propagation...")
        time.sleep(10)

    return INSTANCE_PROFILE_NAME


def fetch_lambda_notification_config(region: str) -> tuple[str, str]:
    url_res = run_aws(
        ["lambda", "get-function-url-config", "--function-name", LAMBDA_FUNCTION_NAME, "--output", "json"],
        region=region,
        check=False,
    )
    cfg_res = run_aws(
        ["lambda", "get-function-configuration", "--function-name", LAMBDA_FUNCTION_NAME, "--output", "json"],
        region=region,
        check=False,
    )
    if url_res.returncode != 0 or cfg_res.returncode != 0:
        return "", ""
    url = json.loads(url_res.stdout).get("FunctionUrl", "").rstrip("/")
    env_vars = (json.loads(cfg_res.stdout).get("Environment") or {}).get("Variables") or {}
    key = env_vars.get("NOTIFICATION_API_KEY", "")
    return url, key


def warn_missing_predecessor_onnx(bot_type: str, exclude_csv: str) -> None:
    sys.path.insert(0, str(PYTHON_RL_DIR))
    from opponent_curriculum import previous_rl_opponents

    excluded = tuple(x.strip() for x in exclude_csv.split(",") if x.strip())
    needed = previous_rl_opponents(bot_type, exclude=excluded)
    missing: list[str] = []
    for bot in needed:
        if not (SERVER_DIR / f"{bot}.onnx").is_file():
            missing.append(bot)
    if missing:
        print(
            f"WARNING: Predecessor ONNX model(s) missing from Server/: {', '.join(missing)}. "
            f"Pass --exclude-opponents {','.join(missing)} or export them first."
        )


def detect_instance_arch(instance_type: str, region: str) -> str:
    """Query EC2 for the instance type's primary CPU architecture ('arm64' or 'x86_64')."""
    res = run_aws(
        [
            "ec2",
            "describe-instance-types",
            "--instance-types",
            instance_type,
            "--query",
            "InstanceTypes[0].ProcessorInfo.SupportedArchitectures[0]",
            "--output",
            "text",
        ],
        region=region,
    )
    arch = res.stdout.strip()
    if arch not in ("arm64", "x86_64"):
        raise RuntimeError(f"Unsupported architecture {arch!r} for instance type {instance_type}")
    return arch


def build_and_upload_bundle(bucket: str, region: str, cpu_arch: str) -> str:
    rid = "linux-arm64" if cpu_arch == "arm64" else "linux-x64"
    bundle_key = f"bundles/latest-{rid}.tar.gz"
    with tempfile.TemporaryDirectory(prefix="imperial-rl-bundle-") as tmp:
        tmp_path = Path(tmp)
        pub_dir = tmp_path / "server"
        tar_path = tmp_path / "training-bundle.tar.gz"

        print(f"Publishing Server self-contained for {rid}...")
        subprocess.run(
            [
                "dotnet",
                "publish",
                str(SERVER_CSPROJ),
                "-c",
                "Release",
                "-r",
                rid,
                "--self-contained",
                "-o",
                str(pub_dir),
            ],
            check=True,
        )

        print("Packaging server + python_rl scripts into tarball...")
        with tarfile.open(tar_path, "w:gz") as tf:
            tf.add(pub_dir, arcname="server")
            for py_file in sorted(PYTHON_RL_DIR.glob("*.py")):
                if py_file.name.startswith("test_"):
                    continue
                tf.add(py_file, arcname=f"python_rl/{py_file.name}")

        size_mb = tar_path.stat().st_size / (1024 * 1024)
        print(f"Uploading bundle ({size_mb:.1f} MiB) to s3://{bucket}/{bundle_key}...")
        run_aws(["s3", "cp", str(tar_path), f"s3://{bucket}/{bundle_key}"], region=region)
    return bundle_key


def seed_local_checkpoint_to_s3(bucket: str, prefix: str, bot_type: str, region: str) -> None:
    latest_files = [
        PYTHON_RL_DIR / f"{bot_type}.zip",
        PYTHON_RL_DIR / f"{bot_type}_vec_normalize.pkl",
        PYTHON_RL_DIR / f"{bot_type}_schedule_state.json",
        PYTHON_RL_DIR / f"{bot_type}_best_eval.json",
    ]
    best_files = [
        PYTHON_RL_DIR / f"{bot_type}_best.zip",
        PYTHON_RL_DIR / f"{bot_type}_vec_normalize_best.pkl",
        PYTHON_RL_DIR / f"{bot_type}_best_eval.json",
        PYTHON_RL_DIR / f"{bot_type}_eval_game.json",
    ]
    for sub, files in (("latest", latest_files), ("best", best_files)):
        for f in files:
            if f.is_file():
                dest = f"s3://{bucket}/{prefix.strip('/')}/{bot_type}/{sub}/{f.name}"
                print(f"Seeding {f.name} -> {dest}")
                run_aws(["s3", "cp", str(f), dest], region=region)


def render_user_data(env_vars: dict[str, str]) -> str:
    bootstrap_body = BOOTSTRAP_PATH.read_text(encoding="utf-8").replace("\r\n", "\n")
    lines = ["#!/usr/bin/env bash"]
    for key, value in env_vars.items():
        lines.append(f"export {key}={shlex.quote(value)}")
    lines.append("")
    # Strip leading shebang from bootstrap.sh before embedding
    body_lines = bootstrap_body.splitlines()
    if body_lines and body_lines[0].startswith("#!"):
        body_lines = body_lines[1:]
    lines.extend(body_lines)
    return "\n".join(lines) + "\n"


def cmd_setup(args: argparse.Namespace) -> int:
    account_id = get_account_id()
    bucket = args.bucket or default_bucket_name(account_id)
    ensure_bucket(bucket, args.region)
    profile = ensure_instance_profile(bucket)
    print("\nSetup complete:")
    print(f"  S3 Bucket:        s3://{bucket}")
    print(f"  Instance Profile: {profile}")
    print(f"  Region:           {args.region}")
    return 0


def cmd_launch(args: argparse.Namespace) -> int:
    account_id = get_account_id()
    bucket = args.bucket or default_bucket_name(account_id)
    ensure_bucket(bucket, args.region)
    profile = ensure_instance_profile(bucket)

    warn_missing_predecessor_onnx(args.bot_type, args.exclude_opponents)

    cpu_arch = detect_instance_arch(args.instance_type, args.region)
    rid = "linux-arm64" if cpu_arch == "arm64" else "linux-x64"
    ami_id = args.ami or (DEFAULT_AMI_ARM64 if cpu_arch == "arm64" else DEFAULT_AMI_AMD64)
    print(f"Target instance {args.instance_type}: arch={cpu_arch}, RID={rid}, AMI={ami_id}")

    if args.skip_bundle_build:
        bundle_key = f"bundles/latest-{rid}.tar.gz"
        print(f"Skipping bundle build; reusing s3://{bucket}/{bundle_key}")
    else:
        bundle_key = build_and_upload_bundle(bucket, args.region, cpu_arch)

    if args.seed_from_local:
        seed_local_checkpoint_to_s3(bucket, args.s3_prefix, args.bot_type, args.region)

    notify_url, notify_key = ("", "")
    if not args.no_notify:
        notify_url, notify_key = fetch_lambda_notification_config(args.region)
        if notify_url and notify_key:
            print(f"Notifications enabled via Lambda: {notify_url}")
        else:
            print("WARNING: Could not read Lambda Function URL / API key; email alerts disabled.")

    run_id = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ")
    mode_label = "spot" if args.spot else "on-demand"
    user_data_script = render_user_data(
        {
            "S3_BUCKET": bucket,
            "S3_PREFIX": args.s3_prefix,
            "BUNDLE_KEY": bundle_key,
            "BOT_TYPE": args.bot_type,
            "ARCH": args.arch,
            "N_ENVS": str(args.n_envs),
            "TOTAL_TIMESTEPS": str(args.total_timesteps),
            "EVAL_EVERY": str(args.eval_every),
            "EVAL_EPISODES": str(args.eval_episodes),
            "MAX_HOURS": str(args.max_hours),
            "EXCLUDE_OPPONENTS": args.exclude_opponents,
            "EXTRA_TRAIN_ARGS": args.extra_train_args,
            "IMPERIAL_NOTIFY_URL": notify_url,
            "IMPERIAL_NOTIFY_KEY": notify_key,
            "IMPERIAL_INSTANCE_TYPE": f"{args.instance_type} ({mode_label})",
            "RUN_ID": run_id,
        }
    )

    tag_spec = json.dumps(
        [
            {
                "ResourceType": "instance",
                "Tags": [
                    {"Key": "Name", "Value": f"imperial2030-train-{args.bot_type}"},
                    {"Key": TRAINER_TAG_KEY, "Value": TRAINER_TAG_VALUE},
                    {"Key": "BotType", "Value": args.bot_type},
                    {"Key": "RunId", "Value": run_id},
                ],
            }
        ]
    )
    block_devices = json.dumps(
        [
            {
                "DeviceName": "/dev/sda1",
                "Ebs": {
                    "VolumeSize": args.volume_gb,
                    "VolumeType": "gp3",
                    "Encrypted": True,
                    "DeleteOnTermination": True,
                },
            }
        ]
    )

    with tempfile.TemporaryDirectory(prefix="imperial-rl-userdata-") as ud_tmp:
        ud_file = Path(ud_tmp) / "userdata.sh"
        ud_file.write_bytes(user_data_script.encode("utf-8"))

        ec2_args = [
            "ec2",
            "run-instances",
            "--image-id",
            ami_id,
            "--instance-type",
            args.instance_type,
            "--key-name",
            args.key_name,
            "--security-group-ids",
            args.security_group,
            "--iam-instance-profile",
            f"Name={profile}",
            "--metadata-options",
            "HttpTokens=required,HttpEndpoint=enabled",
            "--block-device-mappings",
            block_devices,
            "--tag-specifications",
            tag_spec,
            "--user-data",
            f"file://{ud_file}",
            "--output",
            "json",
        ]
        if args.spot:
            # One-time Spot instances automatically terminate on OS shutdown; EC2 rejects
            # --instance-initiated-shutdown-behavior when combined with MarketType=spot.
            ec2_args.extend(
                [
                    "--instance-market-options",
                    json.dumps(
                        {
                            "MarketType": "spot",
                            "SpotOptions": {
                                "SpotInstanceType": "one-time",
                                "InstanceInterruptionBehavior": "terminate",
                            },
                        }
                    ),
                ]
            )
        else:
            ec2_args.extend(["--instance-initiated-shutdown-behavior", "terminate"])

        print(f"Launching {args.instance_type} ({mode_label}) for {args.bot_type} ({args.arch}, n_envs={args.n_envs}, max={args.max_hours}h)...")
        res = run_aws(ec2_args, region=args.region)
    inst = json.loads(res.stdout)["Instances"][0]
    inst_id = inst["InstanceId"]
    print(f"Launched instance: {inst_id} — waiting for running state and public IP...")

    run_aws(["ec2", "wait", "instance-running", "--instance-ids", inst_id], region=args.region)
    desc = run_aws(
        [
            "ec2",
            "describe-instances",
            "--instance-ids",
            inst_id,
            "--query",
            "Reservations[0].Instances[0].{Ip:PublicIpAddress,Az:Placement.AvailabilityZone}",
            "--output",
            "json",
        ],
        region=args.region,
    )
    info = json.loads(desc.stdout)
    ip = info.get("Ip", "<no-ip>")
    az = info.get("Az", "")

    print("\nTraining EC2 is running:")
    print(f"  Instance ID:   {inst_id} ({args.instance_type}, {mode_label}, {az})")
    print(f"  Public IP:     {ip}")
    print(f"  Bot / Arch:    {args.bot_type} / {args.arch} (n_envs={args.n_envs}, steps={args.total_timesteps:,})")
    print(f"  Auto-stop cap: {args.max_hours}h (terminates automatically on finish/cap/Spot interrupt)")
    print(f"  S3 Artifacts:  s3://{bucket}/{args.s3_prefix.strip('/')}/{args.bot_type}/")
    print("\nUseful commands:")
    print(f"  Bootstrap log: ssh -i ~/.ssh/{args.key_name}.pem ubuntu@{ip} 'tail -f /var/log/imperial-training.log'")
    print(f"  Train log:     ssh -i ~/.ssh/{args.key_name}.pem ubuntu@{ip} 'tail -f /opt/imperial2030-train/train.log'")
    print(f"  Status:        python deploy/aws-training/train_aws.py status --bot-type {args.bot_type}")
    print(f"  Download best: python deploy/aws-training/train_aws.py download --bot-type {args.bot_type} --to-server")
    print(f"  Stop early:    python deploy/aws-training/train_aws.py stop")
    return 0


def cmd_status(args: argparse.Namespace) -> int:
    account_id = get_account_id()
    bucket = args.bucket or default_bucket_name(account_id)
    res = run_aws(
        [
            "ec2",
            "describe-instances",
            "--filters",
            f"Name=tag:{TRAINER_TAG_KEY},Values={TRAINER_TAG_VALUE}",
            "Name=instance-state-name,Values=pending,running,stopping",
            "--query",
            "Reservations[].Instances[].{Id:InstanceId,Type:InstanceType,Lifecycle:InstanceLifecycle,State:State.Name,Ip:PublicIpAddress,LaunchTime:LaunchTime,Name:Tags[?Key=='Name']|[0].Value}",
            "--output",
            "json",
        ],
        region=args.region,
    )
    instances = json.loads(res.stdout)
    if not instances:
        print("No active RL trainer EC2 instances.")
    else:
        for inst in instances:
            print(
                f"  {inst['Id']}  {inst.get('Name')}  {inst['Type']} ({inst.get('Lifecycle') or 'on-demand'})  "
                f"{inst['State']}  IP={inst.get('Ip')}  started={inst.get('LaunchTime')}"
            )

    if args.bot_type:
        key = f"{args.s3_prefix.strip('/')}/{args.bot_type}/best/{args.bot_type}_best_eval.json"
        eval_res = run_aws(["s3", "cp", f"s3://{bucket}/{key}", "-"], region=args.region, check=False)
        if eval_res.returncode == 0:
            print(f"\nLatest S3 best_eval ({args.bot_type}):")
            print(eval_res.stdout.strip())
        else:
            print(f"\nNo S3 best_eval found yet at s3://{bucket}/{key}")
    return 0


def cmd_download(args: argparse.Namespace) -> int:
    account_id = get_account_id()
    bucket = args.bucket or default_bucket_name(account_id)
    src = f"s3://{bucket}/{args.s3_prefix.strip('/')}/{args.bot_type}/best/"
    print(f"Downloading {src} -> {PYTHON_RL_DIR}")
    # Use `s3 cp --recursive` instead of `s3 sync`: for S3 -> local downloads, `s3 sync` skips
    # files whose byte size is unchanged unless `--exact-timestamps` is passed, which silently
    # leaves stale `.onnx` / `.onnx.data` / `_vec_normalize_best.pkl` weights on disk because
    # checkpoints of the same architecture have identical byte lengths.
    run_aws(["s3", "cp", "--recursive", src, str(PYTHON_RL_DIR)], region=args.region)

    if args.to_server:
        for fname in (f"{args.bot_type}.onnx", f"{args.bot_type}.onnx.data"):
            src_file = PYTHON_RL_DIR / fname
            if src_file.is_file():
                dst_file = SERVER_DIR / fname
                shutil.copy2(src_file, dst_file)
                print(f"Copied {src_file.name} -> {dst_file}")
    return 0


def cmd_stop(args: argparse.Namespace) -> int:
    res = run_aws(
        [
            "ec2",
            "describe-instances",
            "--filters",
            f"Name=tag:{TRAINER_TAG_KEY},Values={TRAINER_TAG_VALUE}",
            "Name=instance-state-name,Values=pending,running",
            "--query",
            "Reservations[].Instances[].InstanceId",
            "--output",
            "json",
        ],
        region=args.region,
    )
    ids = json.loads(res.stdout)
    if not ids:
        print("No active RL trainer EC2 instances to terminate.")
        return 0
    print(f"Terminating trainer instance(s): {', '.join(ids)}")
    run_aws(["ec2", "terminate-instances", "--instance-ids", *ids], region=args.region)
    return 0


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="AWS EC2 RL Training Launcher for Imperial 2030")
    parser.add_argument("--region", default=DEFAULT_REGION, help=f"AWS region (default {DEFAULT_REGION}).")
    parser.add_argument("--bucket", default=None, help="S3 bucket name (default imperial2030-rl-training-<account-id>).")
    parser.add_argument("--s3-prefix", default=DEFAULT_S3_PREFIX, help=f"S3 key prefix (default {DEFAULT_S3_PREFIX}).")

    sub = parser.add_subparsers(dest="command", required=True)

    sub.add_parser("setup", help="Create private versioned S3 bucket and EC2 IAM instance profile.")

    p_launch = sub.add_parser("launch", help="Publish bundle and launch EC2 RL trainer.")
    p_launch.add_argument("--bot-type", required=True, help="Bot name to train (e.g. RL-8).")
    p_launch.add_argument("--arch", choices=("mlp", "resmlp", "gnn", "gnn_attn", "gnn_attn_v2"), default="mlp", help="Policy architecture (default mlp).")
    p_launch.add_argument("--instance-type", default=DEFAULT_INSTANCE_TYPE, help=f"EC2 instance type (default {DEFAULT_INSTANCE_TYPE}).")
    mode = p_launch.add_mutually_exclusive_group()
    mode.add_argument("--spot", dest="spot", action="store_true", default=True, help="Use EC2 Spot (default).")
    mode.add_argument("--on-demand", dest="spot", action="store_false", help="Use On-Demand EC2 instead of Spot.")
    p_launch.add_argument("--n-envs", type=int, default=DEFAULT_N_ENVS, help=f"Parallel training envs (default {DEFAULT_N_ENVS}).")
    p_launch.add_argument("--total-timesteps", type=int, default=DEFAULT_TOTAL_TIMESTEPS, help=f"Timesteps to train (default {DEFAULT_TOTAL_TIMESTEPS:,}).")
    p_launch.add_argument("--max-hours", type=int, default=DEFAULT_MAX_HOURS, help=f"Auto-shutdown cap in hours (default {DEFAULT_MAX_HOURS}).")
    p_launch.add_argument("--eval-every", type=int, default=DEFAULT_EVAL_EVERY, help=f"Eval interval in steps (default {DEFAULT_EVAL_EVERY:,}).")
    p_launch.add_argument("--eval-episodes", type=int, default=DEFAULT_EVAL_EPISODES, help=f"Eval games per run (default {DEFAULT_EVAL_EPISODES}).")
    p_launch.add_argument("--exclude-opponents", default="", help="Comma-separated earlier RL bots to exclude (e.g. RL-6).")
    p_launch.add_argument("--extra-train-args", default="", help="Extra CLI args forwarded to train.py.")
    p_launch.add_argument("--seed-from-local", action="store_true", help="Upload local python_rl/<bot>* checkpoint to S3 before launch.")
    p_launch.add_argument("--skip-bundle-build", action="store_true", help="Reuse existing s3://<bucket>/bundles/latest.tar.gz.")
    p_launch.add_argument("--no-notify", action="store_true", help="Disable Lambda email notifications.")
    p_launch.add_argument("--ami", default=None, help="Ubuntu 24.04 AMI ID (auto-selected for arm64 vs x86_64 if omitted).")
    p_launch.add_argument("--security-group", default=DEFAULT_SG_ID, help=f"EC2 Security Group ID (default {DEFAULT_SG_ID}).")
    p_launch.add_argument("--key-name", default=DEFAULT_KEY_NAME, help=f"EC2 SSH key pair name (default {DEFAULT_KEY_NAME}).")
    p_launch.add_argument("--volume-gb", type=int, default=DEFAULT_VOLUME_GB, help=f"Root gp3 volume GiB (default {DEFAULT_VOLUME_GB}).")

    p_status = sub.add_parser("status", help="Show active trainer EC2 instances and S3 best_eval.")
    p_status.add_argument("--bot-type", default=None, help="Optional bot name to fetch best_eval.json from S3.")

    p_dl = sub.add_parser("download", help="Download best checkpoint & ONNX artifacts from S3.")
    p_dl.add_argument("--bot-type", required=True, help="Bot name to download (e.g. RL-8).")
    p_dl.add_argument("--to-server", action="store_true", help="Also copy exported .onnx/.onnx.data into Server/.")

    sub.add_parser("stop", help="Terminate any running RL trainer EC2 instances.")
    return parser


def main() -> int:
    parser = build_parser()
    args = parser.parse_args()
    handlers = {
        "setup": cmd_setup,
        "launch": cmd_launch,
        "status": cmd_status,
        "download": cmd_download,
        "stop": cmd_stop,
    }
    return handlers[args.command](args)


if __name__ == "__main__":
    raise SystemExit(main())
