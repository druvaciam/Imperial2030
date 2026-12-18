"""Relational Map GNN actor-critic for MaskablePPO (--arch gnn; opt-in).

Slices the existing 3,450-float RLStateEncoder observation inside forward() into:
  - 62 territory nodes linked by 4 typed normalized adjacencies (land, sea, coast, rail),
  - 6 nation nodes enriched with pooled embeddings of their 4 home provinces,
  - global/decision context injected into every GNN message-passing layer.

The actor head scores territory-indexed actions (62 Maneuver Select, 62 Maneuver Move) via
shared per-territory heads and nation-indexed actions (6x9 BuyBond) via a shared per-nation
head, assembling the exact 220-action logit vector with pure torch.cat (no C# changes needed,
100% ONNX opset 18 compatible, no torch_geometric dependency).

Saved models refer to this module by name, so it must stay importable from python_rl/ for
train.py to resume and export_onnx.py to export them.
"""

from __future__ import annotations

from functools import partial

import torch
from torch import nn
from sb3_contrib.common.maskable.policies import MaskableActorCriticPolicy

from map_graph import (
    BATTLE_HEADER_END,
    BATTLE_HEADER_START,
    BATTLE_TERRITORY_END,
    BATTLE_TERRITORY_START,
    DECISION_KIND_END,
    DECISION_KIND_START,
    EXPECTED_ACTION_SIZE,
    EXPECTED_STATE_SIZE,
    GLOBAL_EARLY_END,
    GLOBAL_EARLY_START,
    HOME_PER_NATION,
    HOSTILITY_TERRITORY_END,
    HOSTILITY_TERRITORY_START,
    INTEREST_OWED_END,
    INTEREST_OWED_START,
    INVESTOR_PREVIEW_END,
    INVESTOR_PREVIEW_START,
    MANEUVER_PHASE_END,
    MANEUVER_PHASE_START,
    MAP_HOME_END,
    MAP_HOME_START,
    MAP_HOME_STRIDE,
    MAP_NEUTRAL_END,
    MAP_NEUTRAL_START,
    MAP_NEUTRAL_STRIDE,
    MAP_SEA_END,
    MAP_SEA_START,
    MAP_SEA_STRIDE,
    NATION_BLOCK_SIZE,
    NATION_HOME_CITY_OFFSET,
    NATIONS_END,
    NATIONS_START,
    NUM_HOME,
    NUM_NATIONS,
    NUM_NEUTRAL,
    NUM_SEA,
    NUM_TERRITORIES,
    SEAT_BLOCK_END,
    SEAT_BLOCK_START,
    SELECTED_TERRITORY_END,
    SELECTED_TERRITORY_START,
    SUBJECT_TAIL_END,
    SUBJECT_TAIL_START,
    UNMOVED_TERRITORY_END,
    UNMOVED_TERRITORY_START,
    build_home_by_id_to_home_province_indices,
    build_home_flag_control_features,
    build_static_territory_features,
    build_typed_adjacencies,
)

DEFAULT_NODE_DIM = 128
DEFAULT_NATION_DIM = 128
DEFAULT_GLOBAL_DIM = 256
DEFAULT_GNN_LAYERS = 3
DEFAULT_RESIDUAL_GATE_INIT = 0.1

TERRITORY_FEATURE_DIM = 24 + 6 + 24 + 7 + 4 + 9 + 4  # 78
NATION_FEATURE_DIM = NATION_BLOCK_SIZE + 1            # 90
GLOBAL_FEATURE_DIM = (
    (GLOBAL_EARLY_END - GLOBAL_EARLY_START)
    + (MANEUVER_PHASE_END - MANEUVER_PHASE_START)
    + (INVESTOR_PREVIEW_END - INVESTOR_PREVIEW_START)
    + (BATTLE_HEADER_END - BATTLE_HEADER_START)
    + (DECISION_KIND_END - DECISION_KIND_START)
    + (SUBJECT_TAIL_END - SUBJECT_TAIL_START)
    + (SEAT_BLOCK_END - SEAT_BLOCK_START)
)  # 188

GLOBAL_ACTION_COUNT = 42  # 9 (0..8) + 1 (63) + 1 (126) + 31 (189..219)
BONDS_PER_NATION = 9


class RelationalGnnLayer(nn.Module):
    """One typed message-passing layer over the 62-territory Imperial 2030 map graph.

    Uses a small learnable residual gate (initialized to 0.1) so multi-layer updates start near
    identity and avoid the KL spikes seen with unscaled residual blocks in on-policy PPO.
    """

    def __init__(self, node_dim: int, global_dim: int):
        super().__init__()
        self.lin_self = nn.Linear(node_dim, node_dim)
        self.lin_land = nn.Linear(node_dim, node_dim, bias=False)
        self.lin_sea = nn.Linear(node_dim, node_dim, bias=False)
        self.lin_coast = nn.Linear(node_dim, node_dim, bias=False)
        self.lin_rail = nn.Linear(node_dim, node_dim, bias=False)
        self.lin_ctx = nn.Linear(global_dim, node_dim, bias=False)
        self.norm = nn.LayerNorm(node_dim)
        self.act = nn.SiLU()
        self.gate = nn.Parameter(torch.full((node_dim,), DEFAULT_RESIDUAL_GATE_INIT))

    def forward(
        self,
        h: torch.Tensor,
        g: torch.Tensor,
        a_land: torch.Tensor,
        a_sea: torch.Tensor,
        a_coast: torch.Tensor,
        a_rail: torch.Tensor,
    ) -> torch.Tensor:
        msg = (
            self.lin_self(h)
            + torch.matmul(a_land, self.lin_land(h))
            + torch.matmul(a_sea, self.lin_sea(h))
            + torch.matmul(a_coast, self.lin_coast(h))
            + torch.matmul(a_rail, self.lin_rail(h))
            + self.lin_ctx(g).unsqueeze(1)
        )
        return h + self.gate * self.act(self.norm(msg))


class GnnTower(nn.Module):
    """Encodes the flat 3,450-float observation into structured territory, nation, and global features."""

    def __init__(
        self,
        features_dim: int,
        node_dim: int = DEFAULT_NODE_DIM,
        nation_dim: int = DEFAULT_NATION_DIM,
        global_dim: int = DEFAULT_GLOBAL_DIM,
        gnn_layers: int = DEFAULT_GNN_LAYERS,
        pack_all: bool = False,
    ):
        super().__init__()
        if features_dim != EXPECTED_STATE_SIZE:
            raise ValueError(
                f"GnnTower expects observation size {EXPECTED_STATE_SIZE}, got {features_dim}"
            )
        self.node_dim = node_dim
        self.nation_dim = nation_dim
        self.global_dim = global_dim
        self.pack_all = pack_all

        a_land, a_sea, a_coast, a_rail = build_typed_adjacencies()
        self.register_buffer("a_land", torch.from_numpy(a_land))
        self.register_buffer("a_sea", torch.from_numpy(a_sea))
        self.register_buffer("a_coast", torch.from_numpy(a_coast))
        self.register_buffer("a_rail", torch.from_numpy(a_rail))
        self.register_buffer("static_terr", torch.from_numpy(build_static_territory_features()))
        self.register_buffer("home_flags", torch.from_numpy(build_home_flag_control_features()))
        self.register_buffer(
            "home_by_id_idx",
            torch.tensor(build_home_by_id_to_home_province_indices(), dtype=torch.long),
        )

        self.terr_in = nn.Sequential(nn.Linear(TERRITORY_FEATURE_DIM, node_dim), nn.SiLU())
        self.nat_in = nn.Sequential(nn.Linear(NATION_FEATURE_DIM, nation_dim), nn.SiLU())
        self.glob_in = nn.Sequential(nn.Linear(GLOBAL_FEATURE_DIM, global_dim), nn.SiLU())

        self.layers = nn.ModuleList([RelationalGnnLayer(node_dim, global_dim) for _ in range(gnn_layers)])

        # Fuse each nation's 4 home-province GNN embeddings back into its nation representation.
        self.nat_fuse = nn.Sequential(
            nn.Linear(nation_dim + node_dim + global_dim, nation_dim),
            nn.LayerNorm(nation_dim),
            nn.SiLU(),
        )
        self.nat_gate = nn.Parameter(torch.full((nation_dim,), DEFAULT_RESIDUAL_GATE_INIT))

        # Global summary combines: global_in + mean/max territory pools + selected/context territory
        # node embeddings + mean nation embedding. No trailing LayerNorm->ReLU so the critic head
        # receives unbounded features.
        summary_in_dim = global_dim + 4 * node_dim + nation_dim
        self.summary_proj = nn.Sequential(
            nn.Linear(summary_in_dim, global_dim),
            nn.SiLU(),
        )

    def refresh_map_buffers(self) -> None:
        """Overwrite static topology buffers with current map_graph definitions, preserving device/dtype."""
        a_land, a_sea, a_coast, a_rail = build_typed_adjacencies()
        self.a_land.copy_(torch.from_numpy(a_land))
        self.a_sea.copy_(torch.from_numpy(a_sea))
        self.a_coast.copy_(torch.from_numpy(a_coast))
        self.a_rail.copy_(torch.from_numpy(a_rail))
        self.static_terr.copy_(torch.from_numpy(build_static_territory_features()))
        self.home_flags.copy_(torch.from_numpy(build_home_flag_control_features()))
        self.home_by_id_idx.copy_(
            torch.tensor(build_home_by_id_to_home_province_indices(), dtype=torch.long)
        )

    def _load_from_state_dict(
        self,
        state_dict,
        prefix,
        local_metadata,
        strict,
        missing_keys,
        unexpected_keys,
        error_msgs,
    ) -> None:
        super()._load_from_state_dict(
            state_dict, prefix, local_metadata, strict, missing_keys, unexpected_keys, error_msgs
        )
        # Keep persistent=True so older checkpoints load cleanly under strict=True, then refresh
        # the static topology buffers from map_graph so resumed runs and ONNX exports inherit map
        # fixes (e.g. Paris <-> London) instead of stale saved matrices.
        self.refresh_map_buffers()

    def _unpack_observation(
        self, obs: torch.Tensor
    ) -> tuple[torch.Tensor, torch.Tensor, torch.Tensor, torch.Tensor, torch.Tensor]:
        # Avoid reading obs.shape[0] as a Python int so torch.onnx.export keeps the batch dim
        # dynamic instead of specializing batch=1 during dynamo tracing.
        zero_b = (obs[:, :1] * 0.0).unsqueeze(-1)  # [B, 1, 1]

        # --- Nations [B, 6, 90] ---
        nations_raw = obs[:, NATIONS_START:NATIONS_END].reshape(-1, NUM_NATIONS, NATION_BLOCK_SIZE)
        interest_owed = obs[:, INTEREST_OWED_START:INTEREST_OWED_END].unsqueeze(-1)
        x_nat = torch.cat([nations_raw, interest_owed], dim=-1)

        # --- Home provinces [B, 24, ...] ---
        home_map = obs[:, MAP_HOME_START:MAP_HOME_END].reshape(-1, NUM_HOME, MAP_HOME_STRIDE)
        home_army_and_hostile = home_map[:, :, :30].reshape(-1, NUM_HOME, NUM_NATIONS, 5)
        home_armies = home_army_and_hostile[:, :, :, :4].reshape(-1, NUM_HOME, 24)
        home_hostile = home_army_and_hostile[:, :, :, 4]  # [B, 24, 6]
        home_fleets = home_map[:, :, 30:54]                # [B, 24, 24]

        # Home city flags from nation blocks (permuted from HomeById order to HomeProvinceIds order).
        home_city_by_id = nations_raw[
            :, :, NATION_HOME_CITY_OFFSET : NATION_HOME_CITY_OFFSET + HOME_PER_NATION * 4
        ].reshape(-1, NUM_HOME, 4)
        home_city_state = home_city_by_id.index_select(1, self.home_by_id_idx)

        # --- Neutral land [B, 27, ...] ---
        neutral_map = obs[:, MAP_NEUTRAL_START:MAP_NEUTRAL_END].reshape(-1, NUM_NEUTRAL, MAP_NEUTRAL_STRIDE)
        neutral_armies = neutral_map[:, :, :24]
        neutral_flags = neutral_map[:, :, 24:31]

        # --- Sea zones [B, 11, ...] ---
        sea_map = obs[:, MAP_SEA_START:MAP_SEA_END].reshape(-1, NUM_SEA, MAP_SEA_STRIDE)
        sea_fleets = sea_map[:, :, :24]
        sea_flags = sea_map[:, :, 24:31]

        zeros_sea_armies = zero_b.expand(-1, NUM_SEA, 24)
        zeros_nonhome_hostile = zero_b.expand(-1, NUM_NEUTRAL + NUM_SEA, 6)
        zeros_neutral_fleets = zero_b.expand(-1, NUM_NEUTRAL, 24)
        zeros_nonhome_city = zero_b.expand(-1, NUM_NEUTRAL + NUM_SEA, 4)

        all_armies = torch.cat([home_armies, neutral_armies, zeros_sea_armies], dim=1)       # [B, 62, 24]
        all_hostile = torch.cat([home_hostile, zeros_nonhome_hostile], dim=1)                 # [B, 62, 6]
        all_fleets = torch.cat([home_fleets, zeros_neutral_fleets, sea_fleets], dim=1)        # [B, 62, 24]
        home_flags_exp = self.home_flags.unsqueeze(0) + zero_b                                # [B, 24, 7]
        all_flags = torch.cat([home_flags_exp, neutral_flags, sea_flags], dim=1)              # [B, 62, 7]
        all_city_state = torch.cat([home_city_state, zeros_nonhome_city], dim=1)              # [B, 62, 4]
        static_exp = self.static_terr.unsqueeze(0) + zero_b                                   # [B, 62, 9]

        sel_terr = obs[:, SELECTED_TERRITORY_START:SELECTED_TERRITORY_END]                    # [B, 62]
        battle_terr = obs[:, BATTLE_TERRITORY_START:BATTLE_TERRITORY_END]                     # [B, 62]
        hostility_terr = obs[:, HOSTILITY_TERRITORY_START:HOSTILITY_TERRITORY_END]            # [B, 62]
        unmoved_terr = obs[:, UNMOVED_TERRITORY_START:UNMOVED_TERRITORY_END]                  # [B, 62]
        decision_terr = torch.stack([sel_terr, battle_terr, hostility_terr, unmoved_terr], dim=-1)  # [B, 62, 4]

        x_terr = torch.cat(
            [all_armies, all_hostile, all_fleets, all_flags, all_city_state, static_exp, decision_terr],
            dim=-1,
        )  # [B, 62, 78]

        # --- Global context [B, 188] ---
        x_glob = torch.cat(
            [
                obs[:, GLOBAL_EARLY_START:GLOBAL_EARLY_END],
                obs[:, MANEUVER_PHASE_START:MANEUVER_PHASE_END],
                obs[:, INVESTOR_PREVIEW_START:INVESTOR_PREVIEW_END],
                obs[:, BATTLE_HEADER_START:BATTLE_HEADER_END],
                obs[:, DECISION_KIND_START:DECISION_KIND_END],
                obs[:, SUBJECT_TAIL_START:SUBJECT_TAIL_END],
                obs[:, SEAT_BLOCK_START:SEAT_BLOCK_END],
            ],
            dim=-1,
        )

        # Target attention mask (battle or hostility focus territory) for summary gather.
        focus_terr = battle_terr + hostility_terr
        return x_terr, x_nat, x_glob, sel_terr, focus_terr

    def forward(self, obs: torch.Tensor) -> torch.Tensor:
        x_terr, x_nat, x_glob, sel_terr, focus_terr = self._unpack_observation(obs)

        h = self.terr_in(x_terr)    # [B, 62, node_dim]
        n = self.nat_in(x_nat)      # [B, 6, nation_dim]
        g = self.glob_in(x_glob)    # [B, global_dim]

        for layer in self.layers:
            h = layer(h, g, self.a_land, self.a_sea, self.a_coast, self.a_rail)

        # Pool each nation's 4 home provinces (indices 0..23 are grouped 4 per nation in Nations order).
        home_pool = h[:, :NUM_HOME, :].reshape(-1, NUM_NATIONS, HOME_PER_NATION, self.node_dim).mean(dim=2)
        g_nat = g.unsqueeze(1).expand(-1, NUM_NATIONS, -1)
        n = n + self.nat_gate * self.nat_fuse(torch.cat([n, home_pool, g_nat], dim=-1))

        # Gather the selected maneuver territory and battle/hostility target territory embeddings.
        sel_h = torch.matmul(sel_terr.unsqueeze(1), h).squeeze(1)       # [B, node_dim]
        focus_h = torch.matmul(focus_terr.unsqueeze(1), h).squeeze(1)   # [B, node_dim]
        mean_h = h.mean(dim=1)
        max_h = h.amax(dim=1)
        mean_n = n.mean(dim=1)

        summary = self.summary_proj(torch.cat([g, mean_h, max_h, sel_h, focus_h, mean_n], dim=-1))  # [B, global_dim]

        if not self.pack_all:
            return summary

        return torch.cat(
            [
                h.reshape(-1, NUM_TERRITORIES * self.node_dim),
                n.reshape(-1, NUM_NATIONS * self.nation_dim),
                summary,
            ],
            dim=-1,
        )


class GnnActorCritic(nn.Module):
    """Drop-in for SB3's MlpExtractor: separate actor and critic GNN towers."""

    def __init__(
        self,
        features_dim: int,
        node_dim: int = DEFAULT_NODE_DIM,
        nation_dim: int = DEFAULT_NATION_DIM,
        global_dim: int = DEFAULT_GLOBAL_DIM,
        gnn_layers: int = DEFAULT_GNN_LAYERS,
    ):
        super().__init__()
        self.node_dim = node_dim
        self.nation_dim = nation_dim
        self.global_dim = global_dim
        self.gnn_layers = gnn_layers

        self.policy_net = GnnTower(
            features_dim,
            node_dim=node_dim,
            nation_dim=nation_dim,
            global_dim=global_dim,
            gnn_layers=gnn_layers,
            pack_all=True,
        )
        self.value_net = GnnTower(
            features_dim,
            node_dim=node_dim,
            nation_dim=nation_dim,
            global_dim=global_dim,
            gnn_layers=gnn_layers,
            pack_all=False,
        )
        self.latent_dim_pi = NUM_TERRITORIES * node_dim + NUM_NATIONS * nation_dim + global_dim
        self.latent_dim_vf = global_dim

    def forward(self, features: torch.Tensor) -> tuple[torch.Tensor, torch.Tensor]:
        return self.policy_net(features), self.value_net(features)

    def forward_actor(self, features: torch.Tensor) -> torch.Tensor:
        return self.policy_net(features)

    def forward_critic(self, features: torch.Tensor) -> torch.Tensor:
        return self.value_net(features)


class GnnActionNet(nn.Module):
    """Structured 220-action head using shared per-territory and per-nation scoring weights."""

    def __init__(
        self,
        node_dim: int = DEFAULT_NODE_DIM,
        nation_dim: int = DEFAULT_NATION_DIM,
        global_dim: int = DEFAULT_GLOBAL_DIM,
    ):
        super().__init__()
        self.node_dim = node_dim
        self.nation_dim = nation_dim
        self.global_dim = global_dim
        self._terr_span = NUM_TERRITORIES * node_dim
        self._nat_span = NUM_NATIONS * nation_dim

        # Shared per-territory scoring heads (62x weight sharing across the map).
        self.select_h = nn.Linear(node_dim, node_dim)
        self.select_g = nn.Linear(global_dim, node_dim, bias=False)
        self.select_out = nn.Linear(node_dim, 1)

        self.move_h = nn.Linear(node_dim, node_dim)
        self.move_g = nn.Linear(global_dim, node_dim, bias=False)
        self.move_out = nn.Linear(node_dim, 1)

        # Shared per-nation scoring head for BuyBond (6x weight sharing across nations).
        self.bond_n = nn.Linear(nation_dim, nation_dim)
        self.bond_g = nn.Linear(global_dim, nation_dim, bias=False)
        self.bond_out = nn.Linear(nation_dim, BONDS_PER_NATION)

        # Global head for Rondel, Battle, Pass, DoNotMove, Factory, Import, Hostility, SwissBank, TradeIn.
        self.global_out = nn.Linear(global_dim, GLOBAL_ACTION_COUNT)
        self.act = nn.SiLU()

    def forward(self, latent_pi: torch.Tensor) -> torch.Tensor:
        h = latent_pi[:, : self._terr_span].reshape(-1, NUM_TERRITORIES, self.node_dim)
        n = latent_pi[:, self._terr_span : self._terr_span + self._nat_span].reshape(
            -1, NUM_NATIONS, self.nation_dim
        )
        summary = latent_pi[:, self._terr_span + self._nat_span :]

        select_logits = self.select_out(
            self.act(self.select_h(h) + self.select_g(summary).unsqueeze(1))
        ).squeeze(-1)  # [B, 62]

        move_logits = self.move_out(
            self.act(self.move_h(h) + self.move_g(summary).unsqueeze(1))
        ).squeeze(-1)  # [B, 62]

        bond_logits = self.bond_out(
            self.act(self.bond_n(n) + self.bond_g(summary).unsqueeze(1))
        ).reshape(-1, NUM_NATIONS * BONDS_PER_NATION)  # [B, 54]

        g_logits = self.global_out(summary)  # [B, 42]

        # Assemble exact 220-action layout via pure concatenation (zero in-place scatter):
        # [0..8] + [9..62] + [63] + [64..125] + [126] + [127..188] + [189..219] = 220.
        return torch.cat(
            [
                g_logits[:, 0:9],
                bond_logits,
                g_logits[:, 9:10],
                select_logits,
                g_logits[:, 10:11],
                move_logits,
                g_logits[:, 11:GLOBAL_ACTION_COUNT],
            ],
            dim=-1,
        )


class GnnMaskablePolicy(MaskableActorCriticPolicy):
    def __init__(
        self,
        *args,
        node_dim: int = DEFAULT_NODE_DIM,
        nation_dim: int = DEFAULT_NATION_DIM,
        global_dim: int = DEFAULT_GLOBAL_DIM,
        gnn_layers: int = DEFAULT_GNN_LAYERS,
        **kwargs,
    ):
        self.node_dim = node_dim
        self.nation_dim = nation_dim
        self.global_dim = global_dim
        self.gnn_layers = gnn_layers
        super().__init__(*args, **kwargs)

    def _build_mlp_extractor(self) -> None:
        self.mlp_extractor = GnnActorCritic(
            self.features_dim,
            node_dim=self.node_dim,
            nation_dim=self.nation_dim,
            global_dim=self.global_dim,
            gnn_layers=self.gnn_layers,
        )

    def _build(self, lr_schedule) -> None:
        super()._build(lr_schedule)
        if getattr(self.action_space, "n", None) != EXPECTED_ACTION_SIZE:
            raise ValueError(
                f"GnnMaskablePolicy expects Discrete({EXPECTED_ACTION_SIZE}) action space, got {self.action_space}"
            )
        # Replace SB3's flat Linear(latent_dim_pi, 220) with the structured GNN action head.
        self.action_net = GnnActionNet(
            node_dim=self.node_dim,
            nation_dim=self.nation_dim,
            global_dim=self.global_dim,
        )
        if self.ortho_init:
            self.action_net.apply(partial(self.init_weights, gain=2**0.5))
            for head in (
                self.action_net.select_out,
                self.action_net.move_out,
                self.action_net.bond_out,
                self.action_net.global_out,
            ):
                head.apply(partial(self.init_weights, gain=0.01))
        # Rebuild optimizer so it tracks the replaced action_net parameters.
        self.optimizer = self.optimizer_class(
            self.parameters(),
            lr=lr_schedule(1),
            **self.optimizer_kwargs,
        )

    def _get_constructor_parameters(self):
        data = super()._get_constructor_parameters()
        data.update(
            node_dim=self.node_dim,
            nation_dim=self.nation_dim,
            global_dim=self.global_dim,
            gnn_layers=self.gnn_layers,
        )
        return data
