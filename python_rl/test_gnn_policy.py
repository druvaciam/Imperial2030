import os
import re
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

from gnn_policy import (
    DEFAULT_GLOBAL_DIM,
    DEFAULT_GNN_LAYERS,
    DEFAULT_NATION_DIM,
    DEFAULT_NODE_DIM,
    GnnActionNet,
    GnnMaskablePolicy,
)
from imperial_env import DEFAULT_ACTION_SIZE, DEFAULT_STATE_SIZE
from map_graph import (
    ADJACENCY,
    ALL_TERRITORIES,
    BATTLE_HEADER_END,
    BATTLE_HEADER_START,
    BATTLE_TERRITORY_END,
    BATTLE_TERRITORY_START,
    BOND_ACTION_END,
    BOND_ACTION_START,
    DECISION_KIND_END,
    DECISION_KIND_START,
    EXPECTED_ACTION_SIZE,
    EXPECTED_STATE_SIZE,
    GLOBAL_ACTION_INDICES,
    GLOBAL_EARLY_END,
    GLOBAL_EARLY_START,
    HOME_PER_NATION,
    HOME_PROVINCE_IDS,
    HOSTILITY_TERRITORY_END,
    HOSTILITY_TERRITORY_START,
    INTEREST_OWED_END,
    INTEREST_OWED_START,
    INVESTOR_PREVIEW_END,
    INVESTOR_PREVIEW_START,
    MANEUVER_MOVE_END,
    MANEUVER_MOVE_START,
    MANEUVER_PHASE_END,
    MANEUVER_PHASE_START,
    MANEUVER_SELECT_END,
    MANEUVER_SELECT_START,
    MAP_HOME_END,
    MAP_HOME_START,
    MAP_NEUTRAL_END,
    MAP_NEUTRAL_START,
    MAP_SEA_END,
    MAP_SEA_START,
    NATION_BLOCK_SIZE,
    NATION_HOME_CITY_OFFSET,
    NATIONS,
    NATIONS_END,
    NATIONS_START,
    NEUTRAL_LAND_IDS,
    NUM_HOME,
    NUM_LAND,
    NUM_NATIONS,
    NUM_SEA,
    NUM_TERRITORIES,
    SEA_ZONE_IDS,
    SEAT_BLOCK_END,
    SEAT_BLOCK_START,
    SELECTED_TERRITORY_END,
    SELECTED_TERRITORY_START,
    SUBJECT_TAIL_END,
    SUBJECT_TAIL_START,
    TERRITORY_TO_INDEX,
    UNMOVED_TERRITORY_END,
    UNMOVED_TERRITORY_START,
    build_home_by_id_to_home_province_indices,
    build_typed_adjacencies,
)
from train import (
    GNN_FINAL_LEARNING_RATE,
    GNN_INITIAL_LEARNING_RATE,
    MLP_INITIAL_LEARNING_RATE,
    learning_rate_bounds_for_arch,
)
from training_schedules import read_checkpoint_schedule_metadata


REPO_ROOT = os.path.abspath(os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))


def _read_repo_file(*parts: str) -> str:
    path = os.path.join(REPO_ROOT, *parts)
    with open(path, "r", encoding="utf-8") as handle:
        return handle.read()


def _parse_csharp_string_array(source: str, field_name: str) -> tuple[str, ...]:
    pattern = rf"public\s+static\s+readonly\s+string\[\]\s+{re.escape(field_name)}\s*=\s*new\[\]\s*\{{(.*?)\}};"
    match = re.search(pattern, source, flags=re.DOTALL)
    if not match:
        raise AssertionError(f"Could not find C# string[] field {field_name}")
    return tuple(re.findall(r'"([^"]+)"', match.group(1)))


def _parse_csharp_adjacency(source: str) -> dict[str, tuple[str, ...]]:
    start = source.index("Adjacency = new()")
    end = source.index("};", start)
    block = source[start:end]
    result: dict[str, tuple[str, ...]] = {}
    entry_re = re.compile(r'\{\s*"([^"]+)"\s*,\s*new\s+List<string>\s*\{(.*?)\}\s*\}', flags=re.DOTALL)
    for key, body in entry_re.findall(block):
        result[key] = tuple(re.findall(r'"([^"]+)"', body))
    return result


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


class MapGraphParityTests(unittest.TestCase):
    def test_territory_lists_match_rl_bot_strategy_exactly(self):
        cs_source = _read_repo_file("Server", "Services", "Bots", "Strategies", "RLBotStrategy.cs")
        self.assertEqual(_parse_csharp_string_array(cs_source, "HomeProvinceIds"), HOME_PROVINCE_IDS)
        self.assertEqual(_parse_csharp_string_array(cs_source, "NeutralLandIds"), NEUTRAL_LAND_IDS)
        self.assertEqual(_parse_csharp_string_array(cs_source, "SeaZoneIds"), SEA_ZONE_IDS)
        self.assertEqual(62, NUM_TERRITORIES)
        self.assertEqual(len(ALL_TERRITORIES), len(set(ALL_TERRITORIES)))

    def test_adjacency_matches_map_connectivity_cs_exactly(self):
        cs_source = _read_repo_file("Shared", "Constants", "MapConnectivity.cs")
        cs_adj = _parse_csharp_adjacency(cs_source)
        self.assertEqual(set(cs_adj.keys()), set(ADJACENCY.keys()))
        self.assertEqual(set(ALL_TERRITORIES), set(ADJACENCY.keys()))
        for tid, cs_neighbors in cs_adj.items():
            self.assertEqual(set(cs_neighbors), set(ADJACENCY[tid]), msg=f"Neighbor mismatch for {tid}")

    def test_home_provinces_match_territory_data_nations_and_home_by_id_mapping(self):
        cs_source = _read_repo_file("Shared", "Constants", "TerritoryData.cs")
        home_re = re.compile(r'Id\s*=\s*"([^"]+)".*?Nation\s*=\s*Nation\.(\w+)')
        cs_by_nation: dict[str, list[str]] = {n: [] for n in NATIONS}
        for tid, nation in home_re.findall(cs_source):
            cs_by_nation[nation].append(tid)

        for n_idx, nation in enumerate(NATIONS):
            expected = tuple(cs_by_nation[nation])
            actual = HOME_PROVINCE_IDS[n_idx * HOME_PER_NATION : (n_idx + 1) * HOME_PER_NATION]
            self.assertEqual(expected, actual, msg=f"Home province list drift for {nation}")

        # Verify HomeById -> HomeProvinceIds permutation round-trips every home city ID.
        flat_home_by_id: list[str] = []
        for nation in NATIONS:
            flat_home_by_id.extend(sorted(cs_by_nation[nation]))
        mapping = build_home_by_id_to_home_province_indices()
        self.assertEqual(NUM_HOME, len(mapping))
        reordered = tuple(flat_home_by_id[idx] for idx in mapping)
        self.assertEqual(HOME_PROVINCE_IDS, reordered)

    def test_typed_adjacencies_are_clean_disjoint_and_row_normalized(self):
        a_land, a_sea, a_coast, a_rail = build_typed_adjacencies()
        for name, mat in (("land", a_land), ("sea", a_sea), ("coast", a_coast), ("rail", a_rail)):
            self.assertEqual((NUM_TERRITORIES, NUM_TERRITORIES), mat.shape)
            self.assertEqual(np.float32, mat.dtype)
            self.assertTrue(np.allclose(np.diag(mat), 0.0), msg=f"Self-loop found in {name}")
            row_sums = mat.sum(axis=1)
            for idx, rsum in enumerate(row_sums):
                self.assertTrue(
                    np.isclose(rsum, 0.0, atol=1e-6) or np.isclose(rsum, 1.0, atol=1e-6),
                    msg=f"{name} row {idx} ({ALL_TERRITORIES[idx]}) sum={rsum}",
                )

        # Land edges only connect land (<51) to land (<51); sea edges only sea (>=51) to sea (>=51);
        # coast edges only land <-> sea.
        self.assertEqual(0, int(np.count_nonzero(a_land[NUM_LAND:, :])))
        self.assertEqual(0, int(np.count_nonzero(a_land[:, NUM_LAND:])))
        self.assertEqual(0, int(np.count_nonzero(a_sea[:NUM_LAND, :])))
        self.assertEqual(0, int(np.count_nonzero(a_sea[:, :NUM_LAND])))
        self.assertEqual(0, int(np.count_nonzero(a_coast[:NUM_LAND, :NUM_LAND])))
        self.assertEqual(0, int(np.count_nonzero(a_coast[NUM_LAND:, NUM_LAND:])))

        # Rail connects only each nation's 4 home provinces (24 nodes x 3 neighbors = 72 directed edges).
        self.assertEqual(NUM_HOME * (HOME_PER_NATION - 1), int(np.count_nonzero(a_rail)))
        self.assertEqual(0, int(np.count_nonzero(a_rail[NUM_HOME:, :])))
        self.assertEqual(0, int(np.count_nonzero(a_rail[:, NUM_HOME:])))
        # Spot-check Moscow (0) -> Vladivostok (1), Murmansk (2), Novosibirsk (3) each weight 1/3.
        for dst in (1, 2, 3):
            self.assertAlmostEqual(1.0 / 3.0, float(a_rail[0, dst]), places=6)

        # Spot-check known map edges: London -> NorthAtlantic (coast), London <-> Paris (land),
        # Paris -> Berlin (land), MediterraneanSea -> IndianOcean (sea).
        self.assertGreater(float(a_coast[TERRITORY_TO_INDEX["London"], TERRITORY_TO_INDEX["NorthAtlantic"]]), 0.0)
        self.assertGreater(float(a_land[TERRITORY_TO_INDEX["London"], TERRITORY_TO_INDEX["Paris"]]), 0.0)
        self.assertGreater(float(a_land[TERRITORY_TO_INDEX["Paris"], TERRITORY_TO_INDEX["London"]]), 0.0)
        self.assertGreater(float(a_land[TERRITORY_TO_INDEX["Paris"], TERRITORY_TO_INDEX["Berlin"]]), 0.0)
        self.assertGreater(float(a_sea[TERRITORY_TO_INDEX["MediterraneanSea"], TERRITORY_TO_INDEX["IndianOcean"]]), 0.0)

    def test_observation_and_action_partitions_cover_all_indices_exactly_once(self):
        obs_spans = [
            (NATIONS_START, NATIONS_END),
            (GLOBAL_EARLY_START, GLOBAL_EARLY_END),
            (MAP_HOME_START, MAP_HOME_END),
            (MAP_NEUTRAL_START, MAP_NEUTRAL_END),
            (MAP_SEA_START, MAP_SEA_END),
            (SELECTED_TERRITORY_START, SELECTED_TERRITORY_END),
            (MANEUVER_PHASE_START, MANEUVER_PHASE_END),
            (INTEREST_OWED_START, INTEREST_OWED_END),
            (INVESTOR_PREVIEW_START, INVESTOR_PREVIEW_END),
            (BATTLE_HEADER_START, BATTLE_HEADER_END),
            (BATTLE_TERRITORY_START, BATTLE_TERRITORY_END),
            (DECISION_KIND_START, DECISION_KIND_END),
            (HOSTILITY_TERRITORY_START, HOSTILITY_TERRITORY_END),
            (SUBJECT_TAIL_START, SUBJECT_TAIL_END),
            (UNMOVED_TERRITORY_START, UNMOVED_TERRITORY_END),
            (SEAT_BLOCK_START, SEAT_BLOCK_END),
        ]
        cursor = 0
        for start, end in obs_spans:
            self.assertEqual(cursor, start)
            self.assertGreater(end, start)
            cursor = end
        self.assertEqual(EXPECTED_STATE_SIZE, cursor)
        self.assertEqual(DEFAULT_STATE_SIZE, EXPECTED_STATE_SIZE)

        action_indices = (
            list(GLOBAL_ACTION_INDICES)
            + list(range(BOND_ACTION_START, BOND_ACTION_END))
            + list(range(MANEUVER_SELECT_START, MANEUVER_SELECT_END))
            + list(range(MANEUVER_MOVE_START, MANEUVER_MOVE_END))
        )
        self.assertEqual(EXPECTED_ACTION_SIZE, len(action_indices))
        self.assertEqual(list(range(DEFAULT_ACTION_SIZE)), sorted(action_indices))


class GnnPolicyTests(unittest.TestCase):
    def _policy(self, node_dim: int = 32, nation_dim: int = 32, global_dim: int = 64, gnn_layers: int = 2):
        return GnnMaskablePolicy(
            _NoServerEnv.observation_space,
            _NoServerEnv.action_space,
            lambda _: 6e-5,
            node_dim=node_dim,
            nation_dim=nation_dim,
            global_dim=global_dim,
            gnn_layers=gnn_layers,
        )

    def test_forward_shapes_and_default_parameter_budget(self):
        policy = self._policy(
            node_dim=DEFAULT_NODE_DIM,
            nation_dim=DEFAULT_NATION_DIM,
            global_dim=DEFAULT_GLOBAL_DIM,
            gnn_layers=DEFAULT_GNN_LAYERS,
        )
        total_params = sum(p.numel() for p in policy.parameters())
        self.assertLess(total_params, 2_500_000, msg=f"Unexpectedly large GNN parameter count: {total_params}")
        self.assertGreater(total_params, 500_000)

        obs = torch.randn((3, DEFAULT_STATE_SIZE))
        features = policy.extract_features(obs)
        logits = policy.action_net(policy.mlp_extractor.forward_actor(features))
        values = policy.value_net(policy.mlp_extractor.forward_critic(features))
        self.assertEqual((3, DEFAULT_ACTION_SIZE), tuple(logits.shape))
        self.assertEqual((3, 1), tuple(values.shape))
        self.assertTrue(torch.isfinite(logits).all())
        self.assertTrue(torch.isfinite(values).all())

    def test_actor_and_critic_towers_share_no_weights(self):
        extractor = self._policy().mlp_extractor
        actor = {id(p) for p in extractor.policy_net.parameters()}
        critic = {id(p) for p in extractor.value_net.parameters()}
        self.assertFalse(actor & critic)

    def test_optimizer_tracks_replaced_action_net_and_gradients_flow_everywhere(self):
        policy = self._policy()
        self.assertIsInstance(policy.action_net, GnnActionNet)

        opt_param_ids = {
            id(p)
            for group in policy.optimizer.param_groups
            for p in group["params"]
        }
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

        for name, module in (
            ("select_out", policy.action_net.select_out),
            ("move_out", policy.action_net.move_out),
            ("bond_out", policy.action_net.bond_out),
            ("global_out", policy.action_net.global_out),
            ("value_net", policy.value_net),
        ):
            self.assertIsNotNone(module.weight.grad, msg=f"No gradient on {name}.weight")
            self.assertGreater(float(module.weight.grad.abs().sum()), 0.0, msg=f"Zero gradient on {name}.weight")
        self.assertGreater(float(policy.mlp_extractor.policy_net.layers[0].gate.grad.abs().sum()), 0.0)

    def test_home_by_id_city_state_lands_on_matching_home_province_node(self):
        # Russia's HomeProvinceIds order: 0=Moscow, 1=Vladivostok, 2=Murmansk, 3=Novosibirsk.
        # Russia's HomeById alphabetical order: 0=Moscow, 1=Murmansk, 2=Novosibirsk, 3=Vladivostok.
        # Writing a marker into HomeById slot 1 (Murmansk) must appear on node index 2 (Murmansk).
        policy = self._policy()
        obs = torch.zeros((1, DEFAULT_STATE_SIZE))
        murmansk_by_id_start = 0 * NATION_BLOCK_SIZE + NATION_HOME_CITY_OFFSET + 1 * 4
        obs[0, murmansk_by_id_start : murmansk_by_id_start + 4] = torch.tensor([1.0, 2.0, 3.0, 4.0])

        x_terr, _, _, _, _ = policy.mlp_extractor.policy_net._unpack_observation(obs)
        # City state is at channels [61:65] inside the 78-channel territory tensor (24+6+24+7 = 61).
        murmansk_idx = TERRITORY_TO_INDEX["Murmansk"]
        vladivostok_idx = TERRITORY_TO_INDEX["Vladivostok"]
        self.assertTrue(torch.allclose(x_terr[0, murmansk_idx, 61:65], torch.tensor([1.0, 2.0, 3.0, 4.0])))
        self.assertTrue(torch.allclose(x_terr[0, vladivostok_idx, 61:65], torch.zeros(4)))

    def test_saved_gnn_checkpoint_loads_on_cpu_and_reports_arch_and_lr_bounds(self):
        with tempfile.TemporaryDirectory() as folder:
            path = os.path.join(folder, "gnn_model")
            model = MaskablePPO(
                GnnMaskablePolicy,
                _NoServerEnv(),
                policy_kwargs=dict(node_dim=32, nation_dim=32, global_dim=64, gnn_layers=2),
                n_steps=8,
                batch_size=8,
            )
            model.save(path)

            meta = read_checkpoint_schedule_metadata(path + ".zip")
            self.assertEqual("gnn", meta.arch)
            self.assertEqual((GNN_INITIAL_LEARNING_RATE, GNN_FINAL_LEARNING_RATE), learning_rate_bounds_for_arch("gnn"))
            self.assertLessEqual(GNN_INITIAL_LEARNING_RATE, MLP_INITIAL_LEARNING_RATE)
            self.assertLess(GNN_FINAL_LEARNING_RATE, GNN_INITIAL_LEARNING_RATE)

            loaded = MaskablePPO.load(path, device="cpu")

        self.assertIsInstance(loaded.policy, GnnMaskablePolicy)
        self.assertEqual(32, loaded.policy.node_dim)
        self.assertEqual(32, loaded.policy.nation_dim)
        self.assertEqual(64, loaded.policy.global_dim)
        self.assertEqual(2, loaded.policy.gnn_layers)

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

    def test_export_onnx_exports_valid_opset18_graph_for_gnn(self):
        script = os.path.join(os.path.dirname(os.path.abspath(__file__)), "export_onnx.py")
        with tempfile.TemporaryDirectory() as folder:
            bot_type = "RL-test-gnn"
            model = MaskablePPO(
                GnnMaskablePolicy,
                _NoServerEnv(),
                policy_kwargs=dict(node_dim=32, nation_dim=32, global_dim=64, gnn_layers=2),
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
            self.assertEqual(0, proc.returncode, msg=f"GNN ONNX export failed:\n{proc.stdout}\n{proc.stderr}")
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

    def test_loading_checkpoint_with_stale_adjacency_refreshes_map_buffers(self):
        london_idx = TERRITORY_TO_INDEX["London"]
        paris_idx = TERRITORY_TO_INDEX["Paris"]
        with tempfile.TemporaryDirectory() as folder:
            path = os.path.join(folder, "stale_gnn")
            model = MaskablePPO(
                GnnMaskablePolicy,
                _NoServerEnv(),
                policy_kwargs=dict(node_dim=32, nation_dim=32, global_dim=64, gnn_layers=2),
                n_steps=8,
                batch_size=8,
            )
            # Simulate an older RL-9 checkpoint saved before Paris <-> London was added to a_land.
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


if __name__ == "__main__":
    unittest.main()
