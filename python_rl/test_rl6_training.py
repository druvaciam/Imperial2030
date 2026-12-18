import os
import subprocess
import sys
import tempfile
import unittest

import gymnasium as gym
import numpy as np
import onnx
import torch
from gymnasium import spaces
from sb3_contrib import MaskablePPO

from imperial_env import (
    DEFAULT_ACTION_SIZE,
    DEFAULT_PLAYER_COUNT_WEIGHTS,
    DEFAULT_STATE_SIZE,
    SIX_PLAYERS,
    sample_player_count,
)
from opponent_curriculum import DEFAULT_HEURISTIC_TABLE_PROBABILITY, OpponentCurriculum
from residual_policy import ResidualMaskablePolicy
from train import (
    MLP_FINAL_LEARNING_RATE,
    MLP_INITIAL_LEARNING_RATE,
    RESMLP_FINAL_LEARNING_RATE,
    RESMLP_INITIAL_LEARNING_RATE,
    SHAPING_SCALE_FINAL,
    TARGET_KL,
    CurriculumCallback,
    learning_rate_bounds_for_arch,
    resolve_torch_device,
)
from training_schedules import read_checkpoint_schedule_metadata


class _NoServerEnv(gym.Env):
    """The training spaces and nothing else, enough to build a model without the C# server."""

    observation_space = spaces.Box(low=-np.inf, high=np.inf, shape=(DEFAULT_STATE_SIZE,), dtype=np.float32)
    action_space = spaces.Discrete(DEFAULT_ACTION_SIZE)

    def reset(self, seed=None, options=None):
        return np.zeros(DEFAULT_STATE_SIZE, dtype=np.float32), {}

    def step(self, action):
        return np.zeros(DEFAULT_STATE_SIZE, dtype=np.float32), 0.0, True, False, {}

    def action_masks(self):
        return np.ones(DEFAULT_ACTION_SIZE, dtype=bool)


class ResidualPolicyTests(unittest.TestCase):
    def _policy(self):
        return ResidualMaskablePolicy(
            _NoServerEnv.observation_space, _NoServerEnv.action_space, lambda _: 1e-4, width=64, blocks=2)

    def test_it_produces_one_logit_per_action_and_one_value(self):
        policy = self._policy()
        obs = torch.zeros((3, DEFAULT_STATE_SIZE))
        features = policy.extract_features(obs)
        logits = policy.action_net(policy.mlp_extractor.forward_actor(features))
        values = policy.value_net(policy.mlp_extractor.forward_critic(features))
        self.assertEqual((3, DEFAULT_ACTION_SIZE), tuple(logits.shape))
        self.assertEqual((3, 1), tuple(values.shape))

    def test_the_actor_and_the_critic_share_no_weights(self):
        extractor = self._policy().mlp_extractor
        actor = {id(p) for p in extractor.policy_net.parameters()}
        critic = {id(p) for p in extractor.value_net.parameters()}
        self.assertFalse(actor & critic)

    def test_a_saved_model_loads_back_with_its_network(self):
        """train.py resumes and export_onnx.py exports by MaskablePPO.load."""
        with tempfile.TemporaryDirectory() as folder:
            path = os.path.join(folder, "model")
            model = MaskablePPO(ResidualMaskablePolicy, _NoServerEnv(), policy_kwargs=dict(width=64, blocks=1), n_steps=8, batch_size=8)
            model.save(path)
            loaded = MaskablePPO.load(path, device="cpu")
        self.assertIsInstance(loaded.policy, ResidualMaskablePolicy)
        self.assertEqual(1, loaded.policy.blocks)
        obs_before = torch.ones((1, DEFAULT_STATE_SIZE), device=model.device)
        obs_after = torch.ones((1, DEFAULT_STATE_SIZE), device=loaded.device)
        with torch.no_grad():
            before = model.policy.action_net(model.policy.mlp_extractor.forward_actor(model.policy.extract_features(obs_before))).cpu()
            after = loaded.policy.action_net(loaded.policy.mlp_extractor.forward_actor(loaded.policy.extract_features(obs_after))).cpu()
        self.assertTrue(torch.allclose(before, after, atol=1e-5))

    def test_saved_checkpoints_report_matching_arch_and_lr_bounds(self):
        with tempfile.TemporaryDirectory() as folder:
            res_path = os.path.join(folder, "res")
            mlp_path = os.path.join(folder, "mlp")
            MaskablePPO(ResidualMaskablePolicy, _NoServerEnv(), policy_kwargs=dict(width=64, blocks=1), n_steps=8, batch_size=8).save(res_path)
            MaskablePPO("MlpPolicy", _NoServerEnv(), policy_kwargs=dict(net_arch=dict(pi=[64], vf=[64])), n_steps=8, batch_size=8).save(mlp_path)

            self.assertEqual("resmlp", read_checkpoint_schedule_metadata(res_path + ".zip").arch)
            self.assertEqual("mlp", read_checkpoint_schedule_metadata(mlp_path + ".zip").arch)

        self.assertEqual((MLP_INITIAL_LEARNING_RATE, MLP_FINAL_LEARNING_RATE), learning_rate_bounds_for_arch("mlp"))
        self.assertEqual((RESMLP_INITIAL_LEARNING_RATE, RESMLP_FINAL_LEARNING_RATE), learning_rate_bounds_for_arch("resmlp"))
        self.assertLess(RESMLP_INITIAL_LEARNING_RATE, MLP_INITIAL_LEARNING_RATE)
        self.assertGreater(TARGET_KL, 0.0)
        self.assertLessEqual(TARGET_KL, 0.02)

    def test_export_onnx_handles_both_mlp_and_resmlp_with_layernorm(self):
        script = os.path.join(os.path.dirname(os.path.abspath(__file__)), "export_onnx.py")
        with tempfile.TemporaryDirectory() as folder:
            for bot_type, policy_cls, kwargs in (
                ("RL-test-mlp", "MlpPolicy", dict(net_arch=dict(pi=[64], vf=[64]))),
                ("RL-test-resmlp", ResidualMaskablePolicy, dict(width=64, blocks=1)),
            ):
                model = MaskablePPO(policy_cls, _NoServerEnv(), policy_kwargs=kwargs, n_steps=8, batch_size=8)
                model.save(os.path.join(folder, f"{bot_type}_best"))

                proc = subprocess.run(
                    [sys.executable, script, "--bot-type", bot_type],
                    cwd=folder,
                    capture_output=True,
                    text=True,
                )
                self.assertEqual(0, proc.returncode, msg=f"{bot_type} export failed:\n{proc.stdout}\n{proc.stderr}")
                self.assertNotIn("Failed to convert the model", proc.stderr + proc.stdout)

                onnx_path = os.path.join(folder, f"{bot_type}.onnx")
                self.assertTrue(os.path.isfile(onnx_path))
                exported = onnx.load(onnx_path)
                onnx.checker.check_model(exported)
                opsets = {imp.domain: imp.version for imp in exported.opset_import}
                self.assertGreaterEqual(opsets.get("", 0), 17)


class DeviceResolutionTests(unittest.TestCase):
    def test_auto_falls_back_to_cpu_when_cuda_available_but_device_count_is_zero(self):
        # Windows PyTorch with CUDA_VISIBLE_DEVICES="" reports is_available()=True and device_count()=0.
        self.assertEqual("cpu", resolve_torch_device("auto", is_available=lambda: True, device_count=lambda: 0))

    def test_auto_selects_cuda_only_when_device_count_is_positive(self):
        self.assertEqual("cuda", resolve_torch_device("auto", is_available=lambda: True, device_count=lambda: 1))
        self.assertEqual("cpu", resolve_torch_device("auto", is_available=lambda: False, device_count=lambda: 0))

    def test_explicit_cpu_and_cuda_behavior(self):
        self.assertEqual("cpu", resolve_torch_device("cpu", is_available=lambda: True, device_count=lambda: 1))
        self.assertEqual("cuda", resolve_torch_device("cuda", is_available=lambda: True, device_count=lambda: 1))
        with self.assertRaises(ValueError):
            resolve_torch_device("cuda", is_available=lambda: True, device_count=lambda: 0)


class PlayerCountTests(unittest.TestCase):
    def test_every_configured_count_is_sampled_and_six_is_the_most_common(self):
        rng = np.random.default_rng(1)
        samples = [sample_player_count(rng, DEFAULT_PLAYER_COUNT_WEIGHTS) for _ in range(4000)]
        self.assertEqual(set(DEFAULT_PLAYER_COUNT_WEIGHTS), set(samples))
        counts = {c: samples.count(c) for c in DEFAULT_PLAYER_COUNT_WEIGHTS}
        self.assertEqual(6, max(counts, key=counts.get))

    def test_evaluation_is_always_six_players(self):
        rng = np.random.default_rng(2)
        self.assertEqual({6}, {sample_player_count(rng, SIX_PLAYERS) for _ in range(50)})

    def test_counts_the_server_does_not_accept_are_refused(self):
        rng = np.random.default_rng(3)
        for bad in ({7: 1}, {1: 1}, {}, {6: 0}):
            with self.assertRaises(ValueError):
                sample_player_count(rng, bad)


class ShapingCurriculumTests(unittest.TestCase):
    def test_hand_written_shaping_settles_at_30_percent_after_the_curriculum(self):
        callback = CurriculumCallback(total_timesteps=100)
        shaping, factory = callback._scales(1.0)
        self.assertAlmostEqual(0.30, SHAPING_SCALE_FINAL)
        self.assertAlmostEqual(0.30, shaping)
        self.assertEqual(1.0, callback._scales(0.0)[0])

    def test_curriculum_push_enables_heuristic_tables_only_without_fixed_opponents(self):
        class _FakeEnv:
            def __init__(self):
                self.calls = []
            def env_method(self, name, *args):
                self.calls.append((name, args))

        class _FakeLogger:
            def __init__(self):
                self.records = {}
            def record(self, key, value):
                self.records[key] = value

        class _FakeModel:
            def __init__(self, env, logger):
                self._env = env
                self.logger = logger
            def get_env(self):
                return self._env

        curriculum = OpponentCurriculum("RL-6")
        fake_env = _FakeEnv()
        fake_logger = _FakeLogger()
        cb = CurriculumCallback(total_timesteps=100, opponent_curriculum=curriculum, verbose=0)
        cb.num_timesteps = 100
        cb.model = _FakeModel(fake_env, fake_logger)
        cb._push()

        name, args = fake_env.calls[-1]
        self.assertEqual("set_curriculum", name)
        self.assertEqual(list(curriculum.seats_at(1.0)), args[2])
        self.assertEqual(list(curriculum.heuristic_seats_at(1.0)), args[3])
        self.assertAlmostEqual(DEFAULT_HEURISTIC_TABLE_PROBABILITY, args[4])
        self.assertAlmostEqual(DEFAULT_HEURISTIC_TABLE_PROBABILITY, fake_logger.records["curriculum/heuristic_table_prob"])

        # Fixed --opponents override disables heuristic-table sampling.
        fixed_env = _FakeEnv()
        fixed_logger = _FakeLogger()
        cb_fixed = CurriculumCallback(total_timesteps=100, fixed_opponents=("RL-5", "Default"), verbose=0)
        cb_fixed.num_timesteps = 100
        cb_fixed.model = _FakeModel(fixed_env, fixed_logger)
        cb_fixed._push()
        _, fixed_args = fixed_env.calls[-1]
        self.assertEqual(["RL-5", "Default"], fixed_args[2])
        self.assertEqual([], fixed_args[3])
        self.assertEqual(0.0, fixed_args[4])

    def test_imperial_env_reset_sends_sampled_heuristic_table_opponents(self):
        from imperial_env import ImperialEnv

        env = ImperialEnv.__new__(ImperialEnv)
        env.bot_type = "RL-6"
        env.opponents = ["RL-5", "RL-4"]
        env.heuristic_opponents = ["Default", "Default", "Friendly"]
        env.heuristic_table_prob = 1.0
        env.shaping_scale = 0.3
        env.factory_penalty_scale = 1.0
        env.gamma = 0.995
        env.player_count_weights = SIX_PLAYERS
        env.session_id = None
        env.last_player_count = None
        env.last_opponents = None

        sent = []
        def _fake_send(req):
            sent.append(req)
            return {
                "sessionId": "s1",
                "state": [0.0] * DEFAULT_STATE_SIZE,
                "actionMask": [True] * DEFAULT_ACTION_SIZE,
                "stateSize": DEFAULT_STATE_SIZE,
                "actionSize": DEFAULT_ACTION_SIZE,
            }
        env._send_receive = _fake_send

        env.reset(seed=123)
        self.assertEqual(["Default", "Default", "Friendly"], sent[-1]["opponents"])
        self.assertEqual(["Default", "Default", "Friendly"], env.last_opponents)

        env.set_curriculum(0.3, 1.0, ["RL-5"], ["Default"], 0.0)
        env.reset(seed=123)
        self.assertEqual(["RL-5"], sent[-1]["opponents"])
        self.assertEqual(["RL-5"], env.last_opponents)


if __name__ == "__main__":
    unittest.main()
