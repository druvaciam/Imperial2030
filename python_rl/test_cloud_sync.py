import json
from pathlib import Path
import tempfile
import unittest

from checkpoint_selection import EvalRecord, checkpoint_paths, evaluation_opponents
from cloud_sync import (
    CloudSyncConfig,
    notify_training_status,
    sync_best_checkpoint,
    sync_latest_checkpoint,
)
from opponent_curriculum import OpponentCurriculum, previous_rl_opponents


class _FakeS3Client:
    def __init__(self, fail_for: set[str] | None = None):
        self.uploads: list[tuple[str, str, str]] = []
        self.fail_for = fail_for or set()

    def upload_file(self, filename: str, bucket: str, key: str) -> None:
        if Path(filename).name in self.fail_for:
            raise RuntimeError("simulated S3 error")
        self.uploads.append((filename, bucket, key))


class _FakeHttpResponse:
    def __init__(self, status: int = 200):
        self.status = status

    def __enter__(self):
        return self

    def __exit__(self, *args):
        return False


class CloudSyncTests(unittest.TestCase):
    def test_sync_best_checkpoint_exports_onnx_uploads_s3_and_posts_webhook(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            paths = checkpoint_paths("RL-8", folder=tmp)
            (root / "RL-8_best.zip").write_bytes(b"zip")
            (root / "RL-8_vec_normalize_best.pkl").write_bytes(b"pkl")
            (root / "RL-8_best_eval.json").write_text("{}", encoding="utf-8")
            (root / "RL-8_eval_game.json").write_text("{}", encoding="utf-8")

            def fake_onnx_runner(cmd, cwd, check):
                self.assertIn("--bot-type", cmd)
                self.assertIn("RL-8", cmd)
                (Path(cwd) / "RL-8.onnx").write_bytes(b"onnx")
                (Path(cwd) / "RL-8.onnx.data").write_bytes(b"weights")

            sent_requests = []

            def fake_opener(req, timeout=10):
                sent_requests.append((req.full_url, dict(req.header_items()), json.loads(req.data.decode("utf-8"))))
                return _FakeHttpResponse(200)

            s3 = _FakeS3Client()
            cfg = CloudSyncConfig(
                s3_bucket="my-rl-bucket",
                s3_prefix="models",
                notify_url="https://example.lambda-url.eu-central-1.on.aws/",
                notify_key="top-secret",
                export_onnx_on_best=True,
                instance_type="c7g.4xlarge",
            )
            result = EvalRecord(
                mean_margin=14.5,
                win_rate=0.45,
                episodes=80,
                timesteps=1_500_000,
                opponents=["RL", "RL-2", "RL-6", "Default"],
            )

            outcome = sync_best_checkpoint(
                cfg,
                "RL-8",
                paths,
                result,
                previous_margin=2.0,
                elapsed_minutes=32.4,
                work_dir=root,
                s3_client=s3,
                onnx_runner=fake_onnx_runner,
                http_opener=fake_opener,
            )

            uploaded_keys = {key for _, _, key in s3.uploads}
            self.assertEqual(
                {
                    "models/RL-8/best/RL-8_best.zip",
                    "models/RL-8/best/RL-8_vec_normalize_best.pkl",
                    "models/RL-8/best/RL-8_best_eval.json",
                    "models/RL-8/best/RL-8_eval_game.json",
                    "models/RL-8/best/RL-8.onnx",
                    "models/RL-8/best/RL-8.onnx.data",
                },
                uploaded_keys,
            )
            self.assertTrue(outcome["notified"])
            self.assertEqual(1, len(sent_requests))
            url, headers, payload = sent_requests[0]
            self.assertEqual("https://example.lambda-url.eu-central-1.on.aws/api/NewBestModel", url)
            self.assertEqual("top-secret", headers["X-functions-key"])
            self.assertEqual("RL-8", payload["BotType"])
            self.assertEqual(14.5, payload["MeanMargin"])
            self.assertEqual(2.0, payload["PreviousMeanMargin"])
            self.assertTrue(payload["OnnxExported"])
            self.assertEqual("s3://my-rl-bucket/models/RL-8/best/", payload["S3Prefix"])

    def test_onnx_or_network_failures_are_non_fatal(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            paths = checkpoint_paths("RL-8", folder=tmp)
            (root / "RL-8_best.zip").write_bytes(b"zip")

            def broken_onnx(*args, **kwargs):
                raise RuntimeError("onnx failed")

            def broken_http(*args, **kwargs):
                raise OSError("network unreachable")

            s3 = _FakeS3Client()
            cfg = CloudSyncConfig(
                s3_bucket="my-rl-bucket",
                notify_url="https://example.invalid",
                notify_key="k",
                export_onnx_on_best=True,
            )
            result = EvalRecord(mean_margin=-10.0, win_rate=0.1, episodes=40, timesteps=100_000, opponents=["Default"])

            outcome = sync_best_checkpoint(
                cfg,
                "RL-8",
                paths,
                result,
                previous_margin=None,
                work_dir=root,
                s3_client=s3,
                onnx_runner=broken_onnx,
                http_opener=broken_http,
            )

            self.assertEqual([], outcome["exported_files"])
            self.assertEqual(["s3://my-rl-bucket/models/RL-8/best/RL-8_best.zip"], outcome["uploaded"])
            self.assertFalse(outcome["notified"])

    def test_sync_latest_and_training_status(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            z = root / "RL-8.zip"
            z.write_bytes(b"latest")
            s3 = _FakeS3Client()
            cfg = CloudSyncConfig(
                s3_bucket="my-rl-bucket",
                notify_url="https://example.invalid",
                notify_key="secret",
                instance_type="c7g.4xlarge",
            )
            uploaded = sync_latest_checkpoint(cfg, "RL-8", [z, root / "missing.pkl"], s3_client=s3)
            self.assertEqual(["s3://my-rl-bucket/models/RL-8/latest/RL-8.zip"], uploaded)

            captured = []
            def fake_opener(req, timeout=10):
                captured.append((req.full_url, json.loads(req.data.decode("utf-8"))))
                return _FakeHttpResponse(200)

            ok = notify_training_status(
                cfg, "RL-8", "Completed", reason="Finished", timesteps=500_000, best_margin=5.0, http_opener=fake_opener
            )
            self.assertTrue(ok)
            self.assertEqual("https://example.invalid/api/TrainingStatus", captured[0][0])
            self.assertEqual("Completed", captured[0][1]["Status"])

    def test_exclude_opponents_omits_specified_bot_from_curriculum_and_evaluation(self):
        self.assertEqual(
            ("RL-2", "RL-3", "RL-4", "RL-5"),
            previous_rl_opponents("RL-8", exclude=("RL-6",)),
        )
        self.assertEqual(
            ("RL-2", "RL-3", "RL-4", "RL-5", "Default"),
            evaluation_opponents("RL-8", exclude=("RL-6",)),
        )
        curriculum = OpponentCurriculum("RL-8", exclude=("RL-6",))
        _, full_pool = curriculum.stage_at(1.0)
        self.assertNotIn("RL-6", full_pool)
        self.assertIn("RL-5", full_pool)

    def test_train_aws_download_uses_recursive_copy_so_equal_sized_onnx_weights_are_not_skipped(self):
        import argparse
        import importlib.util

        repo_root = Path(__file__).resolve().parents[1]
        spec = importlib.util.spec_from_file_location("train_aws", repo_root / "deploy" / "aws-training" / "train_aws.py")
        train_aws = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(train_aws)

        aws_calls = []
        with tempfile.TemporaryDirectory() as tmp:
            py_dir = Path(tmp) / "python_rl"
            srv_dir = Path(tmp) / "Server"
            py_dir.mkdir()
            srv_dir.mkdir()
            (py_dir / "RL-8.onnx").write_bytes(b"new-graph")
            (py_dir / "RL-8.onnx.data").write_bytes(b"new-weights")

            orig_run_aws = train_aws.run_aws
            orig_get_account_id = train_aws.get_account_id
            orig_py_dir = train_aws.PYTHON_RL_DIR
            orig_srv_dir = train_aws.SERVER_DIR
            try:
                train_aws.PYTHON_RL_DIR = py_dir
                train_aws.SERVER_DIR = srv_dir
                train_aws.get_account_id = lambda: "123456789012"
                train_aws.run_aws = lambda args, region=None, check=True: aws_calls.append((list(args), region))
                rc = train_aws.cmd_download(
                    argparse.Namespace(
                        bucket="test-bucket",
                        s3_prefix="models",
                        bot_type="RL-8",
                        region="eu-central-1",
                        to_server=True,
                    )
                )
            finally:
                train_aws.run_aws = orig_run_aws
                train_aws.get_account_id = orig_get_account_id
                train_aws.PYTHON_RL_DIR = orig_py_dir
                train_aws.SERVER_DIR = orig_srv_dir

            self.assertEqual(0, rc)
            self.assertEqual(1, len(aws_calls))
            cmd_args, region = aws_calls[0]
            self.assertEqual("eu-central-1", region)
            self.assertEqual(
                ["s3", "cp", "--recursive", "s3://test-bucket/models/RL-8/best/", str(py_dir)],
                cmd_args,
            )
            self.assertEqual(b"new-graph", (srv_dir / "RL-8.onnx").read_bytes())
            self.assertEqual(b"new-weights", (srv_dir / "RL-8.onnx.data").read_bytes())


if __name__ == "__main__":
    unittest.main()
