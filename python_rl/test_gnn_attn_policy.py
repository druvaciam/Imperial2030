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

from gnn_attn_policy import (
    DEFAULT_ATTN_HEADS,
    GnnAttnMaskablePolicy,
    GnnAttnTower,
    GnnAttnV2MaskablePolicy,
    GnnAttnV2Tower,
    MultiHeadCrossAttentionBlock,
)
from gnn_policy import (
    DEFAULT_GLOBAL_DIM,
    DEFAULT_GNN_LAYERS,
    DEFAULT_NATION_DIM,
    DEFAULT_NODE_DIM,
    GnnActionNet,
)
from imperial_env import DEFAULT_ACTION_SIZE, DEFAULT_STATE_SIZE
from map_graph import (
    BOND_ACTION_END,
    BOND_ACTION_START,
    CURRENT_TURN_NATION_END,
    CURRENT_TURN_NATION_START,
    GLOBAL_EARLY_START,
    MANEUVER_MOVE_END,
    MANEUVER_MOVE_START,
    MAP_SEA_START,
    NATION_BLOCK_SIZE,
    NATIONS,
    NATIONS_END,
    NUM_NATIONS,
    TERRITORY_TO_INDEX,
    build_typed_adjacencies,
)
from train import (
    GNN_ATTN_FINAL_LEARNING_RATE,
    GNN_ATTN_INITIAL_LEARNING_RATE,
    GNN_ATTN_TARGET_KL,
    GNN_ATTN_V2_FINAL_LEARNING_RATE,
    GNN_ATTN_V2_INITIAL_LEARNING_RATE,
    GNN_ATTN_V2_TARGET_KL,
    GNN_FINAL_LEARNING_RATE,
    GNN_INITIAL_LEARNING_RATE,
    MLP_INITIAL_LEARNING_RATE,
    TARGET_KL,
    learning_rate_bounds_for_arch,
    target_kl_for_arch,
)
from training_schedules import read_checkpoint_schedule_metadata


class _NoServerEnv(gym.Env):
    """Minimal Gymnasium env matching ImperialEnv spaces without a live C# server."""

    observation_space = spaces.Box(low=-np.inf, high=np.inf, shape=(DEFAULT_STATE_SIZE,), dtype=np.float32)
    action_space = spaces.Discrete(DEFAULT_ACTION_SIZE)

    def reset(self, seed=None, options=None):
        return np.zeros(DEFAULT_STATE_SIZE, dtype=np.float32), {}

    def step(self, action):
        return np.zeros(DEFAULT_STATE_SIZE, dtype=np.float32), 0.0, True, False, {}

    def action_masks(self):
        return np.ones(DEFAULT_ACTION_SIZE, dtype=bool)


class GnnAttnPolicyTests(unittest.TestCase):
    def _policy(
        self,
        node_dim: int = 32,
        nation_dim: int = 32,
        global_dim: int = 64,
        gnn_layers: int = 2,
        attn_heads: int = DEFAULT_ATTN_HEADS,
    ):
        return GnnAttnMaskablePolicy(
            _NoServerEnv.observation_space,
            _NoServerEnv.action_space,
            lambda _: GNN_ATTN_INITIAL_LEARNING_RATE,
            node_dim=node_dim,
            nation_dim=nation_dim,
            global_dim=global_dim,
            gnn_layers=gnn_layers,
            attn_heads=attn_heads,
        )

    def test_current_turn_nation_slice_matches_rl_state_encoder(self):
        # RLStateEncoder.cs writes game.CurrentTurnNation one-hot immediately after the 6 nation blocks.
        self.assertEqual(NATIONS_END, CURRENT_TURN_NATION_START)
        self.assertEqual(GLOBAL_EARLY_START, CURRENT_TURN_NATION_START)
        self.assertEqual(534, CURRENT_TURN_NATION_START)
        self.assertEqual(540, CURRENT_TURN_NATION_END)
        self.assertEqual(NUM_NATIONS, CURRENT_TURN_NATION_END - CURRENT_TURN_NATION_START)

    def test_validation_guards(self):
        with self.assertRaises(ValueError):
            MultiHeadCrossAttentionBlock(q_dim=30, kv_dim=32, num_heads=4)
        with self.assertRaises(ValueError):
            GnnAttnTower(DEFAULT_STATE_SIZE, gnn_layers=0)

    def test_forward_shapes_single_layer_edge_case_and_default_parameter_budget(self):
        # Verify default production configuration shapes and parameter count.
        policy = self._policy(
            node_dim=DEFAULT_NODE_DIM,
            nation_dim=DEFAULT_NATION_DIM,
            global_dim=DEFAULT_GLOBAL_DIM,
            gnn_layers=DEFAULT_GNN_LAYERS,
            attn_heads=DEFAULT_ATTN_HEADS,
        )
        actor_params = sum(p.numel() for p in policy.mlp_extractor.policy_net.parameters()) + sum(
            p.numel() for p in policy.action_net.parameters()
        )
        total_params = sum(p.numel() for p in policy.parameters())
        # GnnTower + GnnActionNet (~871K) + 4 attn blocks (4 * 66,688) + expanded summary_proj (+196,608).
        self.assertEqual(1_334_837, actor_params)
        self.assertLess(total_params, 3_000_000)
        self.assertGreater(total_params, 2_000_000)

        obs = torch.randn((3, DEFAULT_STATE_SIZE))
        features = policy.extract_features(obs)
        logits = policy.action_net(policy.mlp_extractor.forward_actor(features))
        values = policy.value_net(policy.mlp_extractor.forward_critic(features))
        self.assertEqual((3, DEFAULT_ACTION_SIZE), tuple(logits.shape))
        self.assertEqual((3, 1), tuple(values.shape))
        self.assertTrue(torch.isfinite(logits).all())
        self.assertTrue(torch.isfinite(values).all())

        # Edge case: gnn_layers=1 (layers[1:] is empty).
        single_layer_policy = self._policy(gnn_layers=1)
        s_feat = single_layer_policy.extract_features(obs)
        s_logits = single_layer_policy.action_net(single_layer_policy.mlp_extractor.forward_actor(s_feat))
        s_values = single_layer_policy.value_net(single_layer_policy.mlp_extractor.forward_critic(s_feat))
        self.assertEqual((3, DEFAULT_ACTION_SIZE), tuple(s_logits.shape))
        self.assertEqual((3, 1), tuple(s_values.shape))
        self.assertTrue(torch.isfinite(s_logits).all())
        self.assertTrue(torch.isfinite(s_values).all())

    def test_actor_and_critic_towers_share_no_weights(self):
        extractor = self._policy().mlp_extractor
        actor = {id(p) for p in extractor.policy_net.parameters()}
        critic = {id(p) for p in extractor.value_net.parameters()}
        self.assertFalse(actor & critic)

    def test_optimizer_tracks_all_params_and_gradients_flow_into_every_attention_block(self):
        policy = self._policy(gnn_layers=3)
        self.assertIsInstance(policy.action_net, GnnActionNet)

        opt_param_ids = {id(p) for group in policy.optimizer.param_groups for p in group["params"]}
        for name, param in policy.named_parameters():
            self.assertIn(id(param), opt_param_ids, msg=f"Parameter {name} missing from policy.optimizer")

        obs = torch.randn((4, DEFAULT_STATE_SIZE))
        features = policy.extract_features(obs)
        latent_pi, latent_vf = policy.mlp_extractor(features)
        logits = policy.action_net(latent_pi)
        values = policy.value_net(latent_vf)
        loss = logits.pow(2).mean() + values.pow(2).mean()
        policy.optimizer.zero_grad()
        loss.backward()

        actor_tower = policy.mlp_extractor.policy_net
        for block_name in ("terr_to_nat_mid", "nat_to_terr", "nat_self_attn", "terr_to_nat_post"):
            block = getattr(actor_tower, block_name)
            for proj_name in ("q_proj", "k_proj", "v_proj", "out_proj"):
                grad = getattr(block, proj_name).weight.grad
                self.assertIsNotNone(grad, msg=f"No gradient on {block_name}.{proj_name}.weight")
                self.assertGreater(float(grad.abs().sum()), 0.0, msg=f"Zero gradient on {block_name}.{proj_name}")
            self.assertIsNotNone(block.gate.grad)
            self.assertGreater(float(block.gate.grad.abs().sum()), 0.0, msg=f"Zero gradient on {block_name}.gate")

        for i, layer in enumerate(actor_tower.layers):
            self.assertGreater(float(layer.gate.grad.abs().sum()), 0.0, msg=f"Zero gradient on layers[{i}].gate")

        self.assertGreater(float(actor_tower.nat_gate.grad.abs().sum()), 0.0)
        self.assertGreater(float(actor_tower.summary_proj[0].weight.grad.abs().sum()), 0.0)

        for name, module in (
            ("select_out", policy.action_net.select_out),
            ("move_out", policy.action_net.move_out),
            ("bond_out", policy.action_net.bond_out),
            ("global_out", policy.action_net.global_out),
            ("value_net", policy.value_net),
        ):
            self.assertIsNotNone(module.weight.grad, msg=f"No gradient on {name}.weight")
            self.assertGreater(float(module.weight.grad.abs().sum()), 0.0, msg=f"Zero gradient on {name}.weight")

    def test_causal_sensitivity_cross_nation_and_territory_attention(self):
        torch.manual_seed(7)
        policy = self._policy(gnn_layers=3)
        policy.eval()

        base_obs = torch.randn((1, DEFAULT_STATE_SIZE))
        with torch.no_grad():
            base_logits = policy.action_net(
                policy.mlp_extractor.forward_actor(policy.extract_features(base_obs))
            )

            # 1. Perturb Brazil's nation block (index 3, first 20 nation stats like Power/Treasury/Rondel).
            # Must directly influence territory Move logits (via terr_to_nat_mid & terr_to_nat_post)
            # AND another nation's (Russia, bond actions 9..17) Buy Bond logits (via nat_self_attn).
            obs_brazil = base_obs.clone()
            brazil_start = NATIONS.index("Brazil") * NATION_BLOCK_SIZE
            obs_brazil[0, brazil_start : brazil_start + 10] += 5.0
            brazil_logits = policy.action_net(
                policy.mlp_extractor.forward_actor(policy.extract_features(obs_brazil))
            )
            move_diff = (brazil_logits[0, MANEUVER_MOVE_START:MANEUVER_MOVE_END] - base_logits[0, MANEUVER_MOVE_START:MANEUVER_MOVE_END]).abs().max()
            russia_bond_diff = (brazil_logits[0, BOND_ACTION_START : BOND_ACTION_START + 9] - base_logits[0, BOND_ACTION_START : BOND_ACTION_START + 9]).abs().max()
            self.assertGreater(float(move_diff), 1e-4, msg="Perturbing Brazil did not affect Move logits")
            self.assertGreater(float(russia_bond_diff), 1e-4, msg="Perturbing Brazil did not affect Russia Buy Bond logits")

            # 2. Perturb a sea zone's unit features (non-home territory): must reach nation Buy Bond logits via nat_to_terr.
            obs_sea = base_obs.clone()
            obs_sea[0, MAP_SEA_START : MAP_SEA_START + 24] += 5.0
            sea_logits = policy.action_net(
                policy.mlp_extractor.forward_actor(policy.extract_features(obs_sea))
            )
            bond_diff = (sea_logits[0, BOND_ACTION_START:BOND_ACTION_END] - base_logits[0, BOND_ACTION_START:BOND_ACTION_END]).abs().max()
            self.assertGreater(float(bond_diff), 1e-4, msg="Perturbing sea territory did not affect Buy Bond logits")

            # 3. Perturb current_turn_nation one-hot: must affect global action logits via acting_n in summary_proj.
            obs_turn = base_obs.clone()
            obs_turn[0, CURRENT_TURN_NATION_START:CURRENT_TURN_NATION_END] = torch.tensor([0.0, 0.0, 1.0, 0.0, 0.0, 0.0])
            base_turn = base_obs.clone()
            base_turn[0, CURRENT_TURN_NATION_START:CURRENT_TURN_NATION_END] = torch.tensor([1.0, 0.0, 0.0, 0.0, 0.0, 0.0])
            logits_turn_a = policy.action_net(policy.mlp_extractor.forward_actor(policy.extract_features(base_turn)))
            logits_turn_b = policy.action_net(policy.mlp_extractor.forward_actor(policy.extract_features(obs_turn)))
            global_diff = (logits_turn_b[0, :9] - logits_turn_a[0, :9]).abs().max()
            self.assertGreater(float(global_diff), 1e-4, msg="Perturbing current_turn_nation did not affect global logits")

    def test_saved_gnn_attn_checkpoint_loads_on_cpu_and_reports_arch_and_lr_bounds(self):
        with tempfile.TemporaryDirectory() as folder:
            path = os.path.join(folder, "gnn_attn_model")
            model = MaskablePPO(
                GnnAttnMaskablePolicy,
                _NoServerEnv(),
                policy_kwargs=dict(node_dim=32, nation_dim=32, global_dim=64, gnn_layers=2, attn_heads=4),
                n_steps=8,
                batch_size=8,
            )
            model.save(path)

            meta = read_checkpoint_schedule_metadata(path + ".zip")
            self.assertEqual("gnn_attn", meta.arch)
            self.assertEqual(
                (GNN_ATTN_INITIAL_LEARNING_RATE, GNN_ATTN_FINAL_LEARNING_RATE),
                learning_rate_bounds_for_arch("gnn_attn"),
            )
            self.assertLessEqual(GNN_ATTN_INITIAL_LEARNING_RATE, MLP_INITIAL_LEARNING_RATE)
            self.assertLess(GNN_ATTN_FINAL_LEARNING_RATE, GNN_ATTN_INITIAL_LEARNING_RATE)
            self.assertEqual(GNN_ATTN_TARGET_KL, target_kl_for_arch("gnn_attn"))
            self.assertGreater(GNN_ATTN_TARGET_KL, TARGET_KL)
            self.assertEqual(TARGET_KL, target_kl_for_arch("gnn"))
            self.assertEqual(TARGET_KL, target_kl_for_arch("mlp"))

            loaded = MaskablePPO.load(path, device="cpu")

        self.assertIsInstance(loaded.policy, GnnAttnMaskablePolicy)
        self.assertEqual(32, loaded.policy.node_dim)
        self.assertEqual(32, loaded.policy.nation_dim)
        self.assertEqual(64, loaded.policy.global_dim)
        self.assertEqual(2, loaded.policy.gnn_layers)
        self.assertEqual(4, loaded.policy.attn_heads)

        rng_obs = torch.randn((2, DEFAULT_STATE_SIZE))
        model.policy.eval()
        loaded.policy.eval()
        with torch.no_grad():
            before = model.policy.action_net(
                model.policy.mlp_extractor.forward_actor(model.policy.extract_features(rng_obs.to(model.device)))
            ).cpu()
            after = loaded.policy.action_net(
                loaded.policy.mlp_extractor.forward_actor(loaded.policy.extract_features(rng_obs.to(loaded.device)))
            ).cpu()
        self.assertTrue(torch.allclose(before, after, atol=1e-5))

    def test_loading_checkpoint_with_stale_adjacency_refreshes_map_buffers(self):
        london_idx = TERRITORY_TO_INDEX["London"]
        paris_idx = TERRITORY_TO_INDEX["Paris"]
        with tempfile.TemporaryDirectory() as folder:
            path = os.path.join(folder, "stale_gnn_attn")
            model = MaskablePPO(
                GnnAttnMaskablePolicy,
                _NoServerEnv(),
                policy_kwargs=dict(node_dim=32, nation_dim=32, global_dim=64, gnn_layers=2, attn_heads=4),
                n_steps=8,
                batch_size=8,
            )
            for tower in (model.policy.mlp_extractor.policy_net, model.policy.mlp_extractor.value_net):
                tower.a_land[london_idx, paris_idx] = 0.0
                tower.a_land[paris_idx, london_idx] = 0.0
            model.save(path)

            loaded = MaskablePPO.load(path, device="cpu")

        expected_land, expected_sea, expected_coast, expected_rail = build_typed_adjacencies()
        for tower in (loaded.policy.mlp_extractor.policy_net, loaded.policy.mlp_extractor.value_net):
            self.assertGreater(float(tower.a_land[london_idx, paris_idx]), 0.0)
            self.assertGreater(float(tower.a_land[paris_idx, london_idx]), 0.0)
            self.assertTrue(torch.allclose(tower.a_land.cpu(), torch.from_numpy(expected_land)))
            self.assertTrue(torch.allclose(tower.a_sea.cpu(), torch.from_numpy(expected_sea)))
            self.assertTrue(torch.allclose(tower.a_coast.cpu(), torch.from_numpy(expected_coast)))
            self.assertTrue(torch.allclose(tower.a_rail.cpu(), torch.from_numpy(expected_rail)))

    def test_export_onnx_exports_valid_opset18_graph_for_gnn_attn(self):
        script = os.path.join(os.path.dirname(os.path.abspath(__file__)), "export_onnx.py")
        with tempfile.TemporaryDirectory() as folder:
            bot_type = "RL-test-gnn-attn"
            model = MaskablePPO(
                GnnAttnMaskablePolicy,
                _NoServerEnv(),
                policy_kwargs=dict(node_dim=32, nation_dim=32, global_dim=64, gnn_layers=2, attn_heads=4),
                n_steps=8,
                batch_size=8,
            )
            model.save(os.path.join(folder, f"{bot_type}_best"))

            proc = subprocess.run(
                [sys.executable, script, "--bot-type", bot_type],
                cwd=folder,
                capture_output=True,
                text=True,
            )
            self.assertEqual(0, proc.returncode, msg=f"GNN+Attn ONNX export failed:\n{proc.stdout}\n{proc.stderr}")
            self.assertNotIn("Failed to convert the model", proc.stderr + proc.stdout)

            onnx_path = os.path.join(folder, f"{bot_type}.onnx")
            self.assertTrue(os.path.isfile(onnx_path))
            exported = onnx.load(onnx_path)
            onnx.checker.check_model(exported)

            opsets = {imp.domain: imp.version for imp in exported.opset_import}
            self.assertGreaterEqual(opsets.get("", 0), 17)

            in_dims = exported.graph.input[0].type.tensor_type.shape.dim
            out_dims = exported.graph.output[0].type.tensor_type.shape.dim
            self.assertTrue(bool(in_dims[0].dim_param), msg="Input batch dim should remain dynamic")
            self.assertTrue(bool(out_dims[0].dim_param), msg="Output batch dim should remain dynamic")
            self.assertEqual(DEFAULT_STATE_SIZE, in_dims[1].dim_value)
            self.assertEqual(DEFAULT_ACTION_SIZE, out_dims[1].dim_value)

            # Optional numerical parity check if onnxruntime is installed in this Python environment.
            try:
                import onnxruntime as ort
            except ImportError:
                ort = None
            if ort is not None:
                sess = ort.InferenceSession(onnx_path, providers=["CPUExecutionProvider"])
                model.policy.eval()
                for batch_size in (1, 3):
                    sample = torch.randn((batch_size, DEFAULT_STATE_SIZE), dtype=torch.float32)
                    with torch.no_grad():
                        pt_out = model.policy.action_net(
                            model.policy.mlp_extractor.forward_actor(
                                model.policy.extract_features(sample.to(model.device))
                            )
                        ).cpu().numpy()
                    ort_out = sess.run(None, {"input": sample.numpy()})[0]
                    self.assertTrue(
                        np.allclose(pt_out, ort_out, atol=1e-4),
                        msg=f"ONNX Runtime parity failed for batch_size={batch_size}",
                    )


class GnnAttnV2PolicyTests(unittest.TestCase):
    def test_v2_forward_shapes_bounds_and_parameter_budget(self):
        actor = GnnAttnV2Tower(DEFAULT_STATE_SIZE, pack_all=True)
        critic = GnnAttnV2Tower(DEFAULT_STATE_SIZE, pack_all=False)
        obs = torch.randn((4, DEFAULT_STATE_SIZE), dtype=torch.float32) * 2.0

        latent_pi = actor(obs)
        latent_vf = critic(obs)
        self.assertEqual((4, 62 * DEFAULT_NODE_DIM + 6 * DEFAULT_NATION_DIM + DEFAULT_GLOBAL_DIM), tuple(latent_pi.shape))
        self.assertEqual((4, DEFAULT_GLOBAL_DIM), tuple(latent_vf.shape))
        self.assertTrue(torch.isfinite(latent_pi).all())
        self.assertTrue(torch.isfinite(latent_vf).all())

        # Bounded summary_proj (LayerNorm -> Linear -> LayerNorm -> SiLU) keeps summary activations tight.
        summary = latent_pi[:, -DEFAULT_GLOBAL_DIM:]
        self.assertLess(float(summary.abs().max()), 10.0)

        # Removing fixed-slot n_flat reduces actor weights below RL-10's 1.33M while keeping full attention.
        actor_params = sum(p.numel() for p in actor.parameters())
        self.assertGreater(actor_params, 900_000)
        self.assertLess(actor_params, 1_300_000)

    def test_v2_gradients_flow_through_all_attention_blocks_and_output_norms(self):
        env = _NoServerEnv()
        model = MaskablePPO(
            GnnAttnV2MaskablePolicy,
            env,
            n_steps=16,
            batch_size=8,
            device="cpu",
            policy_kwargs=dict(
                node_dim=DEFAULT_NODE_DIM,
                nation_dim=DEFAULT_NATION_DIM,
                global_dim=DEFAULT_GLOBAL_DIM,
                gnn_layers=DEFAULT_GNN_LAYERS,
                attn_heads=DEFAULT_ATTN_HEADS,
            ),
        )
        obs = torch.randn((8, DEFAULT_STATE_SIZE), dtype=torch.float32)
        masks = np.ones((8, DEFAULT_ACTION_SIZE), dtype=bool)
        actions = torch.zeros((8,), dtype=torch.long)

        values, log_prob, entropy = model.policy.evaluate_actions(obs, actions, action_masks=masks)
        loss = -log_prob.mean() + 0.5 * values.pow(2).mean() - 0.01 * entropy.mean()
        model.policy.optimizer.zero_grad()
        loss.backward()

        for tower_name, tower in (("policy_net", model.policy.mlp_extractor.policy_net), ("value_net", model.policy.mlp_extractor.value_net)):
            for blk_name in ("terr_to_nat_mid", "nat_to_terr", "nat_self_attn", "terr_to_nat_post"):
                blk = getattr(tower, blk_name)
                self.assertIsNotNone(blk.out_norm, f"{tower_name}.{blk_name} must have out_norm")
                self.assertIsNotNone(blk.out_norm.weight.grad, f"missing grad on {tower_name}.{blk_name}.out_norm")
                self.assertGreater(float(blk.gate.grad.abs().sum()), 0.0)

    def test_v2_checkpoint_metadata_schedule_and_onnx_export(self):
        self.assertEqual(
            (3e-5, 1e-5),
            learning_rate_bounds_for_arch("gnn_attn_v2"),
        )
        self.assertEqual(
            (GNN_ATTN_V2_INITIAL_LEARNING_RATE, GNN_ATTN_V2_FINAL_LEARNING_RATE),
            learning_rate_bounds_for_arch("gnn_attn_v2"),
        )
        self.assertEqual(GNN_ATTN_V2_TARGET_KL, target_kl_for_arch("gnn_attn_v2"))
        self.assertEqual(0.03, target_kl_for_arch("gnn_attn_v2"))
        # Legacy RL-10 gnn_attn schedule stays unchanged.
        self.assertEqual(
            (GNN_ATTN_INITIAL_LEARNING_RATE, GNN_ATTN_FINAL_LEARNING_RATE),
            learning_rate_bounds_for_arch("gnn_attn"),
        )
        self.assertEqual(GNN_ATTN_TARGET_KL, target_kl_for_arch("gnn_attn"))

        env = _NoServerEnv()
        model = MaskablePPO(
            GnnAttnV2MaskablePolicy,
            env,
            n_steps=16,
            batch_size=8,
            device="cpu",
            policy_kwargs=dict(
                node_dim=DEFAULT_NODE_DIM,
                nation_dim=DEFAULT_NATION_DIM,
                global_dim=DEFAULT_GLOBAL_DIM,
                gnn_layers=DEFAULT_GNN_LAYERS,
                attn_heads=DEFAULT_ATTN_HEADS,
            ),
        )
        with tempfile.TemporaryDirectory() as tmp:
            ckpt = os.path.join(tmp, "RL-11_best.zip")
            model.save(ckpt)

            meta = read_checkpoint_schedule_metadata(ckpt)
            self.assertEqual("gnn_attn_v2", meta.arch)

            reloaded = MaskablePPO.load(ckpt, env=env, device="cpu")
            self.assertIsInstance(reloaded.policy, GnnAttnV2MaskablePolicy)

            script = os.path.join(os.path.dirname(os.path.abspath(__file__)), "export_onnx.py")
            proc = subprocess.run(
                [sys.executable, script, "--bot-type", "RL-11"],
                cwd=tmp,
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertEqual(0, proc.returncode, msg=f"export_onnx failed:\n{proc.stdout}\n{proc.stderr}")

            onnx_path = os.path.join(tmp, "RL-11.onnx")
            loaded_onnx = onnx.load(onnx_path)
            onnx.checker.check_model(loaded_onnx)
            try:
                import onnxruntime as ort
            except ImportError:
                ort = None
            if ort is not None:
                sess = ort.InferenceSession(onnx_path, providers=["CPUExecutionProvider"])
                model.policy.eval()
                for batch_size in (1, 3):
                    sample = torch.randn((batch_size, DEFAULT_STATE_SIZE), dtype=torch.float32)
                    with torch.no_grad():
                        pt_out = model.policy.action_net(
                            model.policy.mlp_extractor.forward_actor(
                                model.policy.extract_features(sample.to(model.device))
                            )
                        ).cpu().numpy()
                    ort_out = sess.run(None, {"input": sample.numpy()})[0]
                    self.assertTrue(
                        np.allclose(pt_out, ort_out, atol=1e-4),
                        msg=f"ONNX Runtime parity failed for gnn_attn_v2 batch_size={batch_size}",
                    )


if __name__ == "__main__":
    unittest.main()
