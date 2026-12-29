"""Hybrid Relational Map GNN + Cross-Nation Attention actor-critic for MaskablePPO (--arch gnn_attn).

Extends the RL-9 map GNN (gnn_policy.py) while preserving the exact 3,450 -> 220 observation/action
contract and leaving RL-9 checkpoints (GnnMaskablePolicy) untouched:
  1. Mid-tower Territory -> Nation cross-attention (62 x 6) after GNN layer 1 so nation-level urgency
     (Power, Treasury, Rondel slot, bond competition) propagates along borders in GNN layers 2-3.
  2. Nation -> Territory cross-attention (6 x 62) alongside home-province fusion so each nation sees
     overseas armies, fleets, and threats across the whole board.
  3. Nation <-> Nation self-attention (6 x 6) so all 6 nations compare Power, Treasury, and bond
     competition directly before Buy Bond scoring.
  4. Post-tower Territory -> Nation cross-attention (62 x 6) right before Select / Move scoring.
  5. Lossless per-nation summary (all 6 nations flattened + acting-nation gather) in summary_proj.

Uses only basic PyTorch ops (nn.Linear, matmul, softmax, LayerNorm, SiLU) without nn.MultiheadAttention
or SDPA so dynamic-batch ONNX opset 18 export and Microsoft.ML.OnnxRuntime CPU inference stay clean.

Saved models refer to this module by name, so it must stay importable from python_rl/ for
train.py to resume and export_onnx.py to export them.
"""

from __future__ import annotations

from functools import partial
import math

import torch
from torch import nn
from sb3_contrib.common.maskable.policies import MaskableActorCriticPolicy

from gnn_policy import (
    DEFAULT_GLOBAL_DIM,
    DEFAULT_GNN_LAYERS,
    DEFAULT_NATION_DIM,
    DEFAULT_NODE_DIM,
    DEFAULT_RESIDUAL_GATE_INIT,
    GnnActionNet,
    GnnTower,
)
from map_graph import (
    CURRENT_TURN_NATION_END,
    CURRENT_TURN_NATION_START,
    EXPECTED_ACTION_SIZE,
    HOME_PER_NATION,
    NUM_HOME,
    NUM_NATIONS,
    NUM_TERRITORIES,
)

DEFAULT_ATTN_HEADS = 4


class MultiHeadCrossAttentionBlock(nn.Module):
    """Pre-norm multi-head cross/self-attention with a small learnable residual gate.

    Implemented purely with nn.Linear + matmul + softmax and unflatten/flatten (never reading batch
    size as a Python int) so torch.onnx.export keeps the batch dimension truly dynamic at opset 18.
    """

    def __init__(
        self,
        q_dim: int,
        kv_dim: int,
        num_heads: int = DEFAULT_ATTN_HEADS,
        residual_gate_init: float = DEFAULT_RESIDUAL_GATE_INIT,
        norm_output: bool = False,
    ):
        super().__init__()
        if q_dim % num_heads != 0:
            raise ValueError(f"q_dim ({q_dim}) must be divisible by num_heads ({num_heads})")
        self.q_dim = q_dim
        self.kv_dim = kv_dim
        self.num_heads = num_heads
        self.head_dim = q_dim // num_heads
        self.scale = 1.0 / math.sqrt(self.head_dim)
        self.norm_output = norm_output

        self.norm_q = nn.LayerNorm(q_dim)
        self.norm_kv = nn.LayerNorm(kv_dim)
        self.q_proj = nn.Linear(q_dim, q_dim)
        self.k_proj = nn.Linear(kv_dim, q_dim)
        self.v_proj = nn.Linear(kv_dim, q_dim)
        self.out_proj = nn.Linear(q_dim, q_dim)
        if norm_output:
            # Mirrors RelationalGnnLayer (gnn_policy.py): normalize and activate the projected update
            # before scaling by the residual gate so stacked attention blocks stay bounded for PPO.
            self.out_norm = nn.LayerNorm(q_dim)
            self.act = nn.SiLU()
        else:
            self.out_norm = None
            self.act = None
        self.gate = nn.Parameter(torch.full((q_dim,), residual_gate_init))

    def forward(self, x_q: torch.Tensor, x_kv: torch.Tensor) -> torch.Tensor:
        q_norm = self.norm_q(x_q)
        kv_norm = self.norm_kv(x_kv)

        # [B, L, D] -> [B, H, L, head_dim] without referencing x_q.shape[0] as a Python int.
        q = self.q_proj(q_norm).unflatten(-1, (self.num_heads, self.head_dim)).transpose(1, 2)
        k = self.k_proj(kv_norm).unflatten(-1, (self.num_heads, self.head_dim)).transpose(1, 2)
        v = self.v_proj(kv_norm).unflatten(-1, (self.num_heads, self.head_dim)).transpose(1, 2)

        scores = torch.matmul(q, k.transpose(-2, -1)) * self.scale
        attn = torch.softmax(scores, dim=-1)
        ctx = torch.matmul(attn, v).transpose(1, 2).flatten(-2)
        delta = self.out_proj(ctx)
        if self.out_norm is not None and self.act is not None:
            delta = self.act(self.out_norm(delta))
        return x_q + self.gate * delta


class GnnAttnTower(GnnTower):
    """Relational map GNN tower augmented with Territory <-> Nation and Nation <-> Nation attention."""

    def __init__(
        self,
        features_dim: int,
        node_dim: int = DEFAULT_NODE_DIM,
        nation_dim: int = DEFAULT_NATION_DIM,
        global_dim: int = DEFAULT_GLOBAL_DIM,
        gnn_layers: int = DEFAULT_GNN_LAYERS,
        attn_heads: int = DEFAULT_ATTN_HEADS,
        pack_all: bool = False,
    ):
        if gnn_layers < 1:
            raise ValueError(f"GnnAttnTower requires gnn_layers >= 1, got {gnn_layers}")
        super().__init__(
            features_dim,
            node_dim=node_dim,
            nation_dim=nation_dim,
            global_dim=global_dim,
            gnn_layers=gnn_layers,
            pack_all=pack_all,
        )
        self.attn_heads = attn_heads

        # Cross-attention and nation self-attention blocks (pre-norm + residual gate = 0.1).
        self.terr_to_nat_mid = MultiHeadCrossAttentionBlock(node_dim, nation_dim, num_heads=attn_heads)
        self.nat_to_terr = MultiHeadCrossAttentionBlock(nation_dim, node_dim, num_heads=attn_heads)
        self.nat_self_attn = MultiHeadCrossAttentionBlock(nation_dim, nation_dim, num_heads=attn_heads)
        self.terr_to_nat_post = MultiHeadCrossAttentionBlock(node_dim, nation_dim, num_heads=attn_heads)

        # Replace GnnTower's mean-nation summary with a lossless all-6-nations + acting-nation summary.
        # Input: g (global_dim) + mean_h/max_h/sel_h/focus_h (4 * node_dim)
        #        + all 6 nations flattened (6 * nation_dim) + acting_n (nation_dim).
        summary_in_dim = global_dim + 4 * node_dim + (NUM_NATIONS + 1) * nation_dim
        self.summary_proj = nn.Sequential(
            nn.Linear(summary_in_dim, global_dim),
            nn.SiLU(),
        )

    def forward(self, obs: torch.Tensor) -> torch.Tensor:
        x_terr, x_nat, x_glob, sel_terr, focus_terr = self._unpack_observation(obs)
        current_turn_nation = obs[:, CURRENT_TURN_NATION_START:CURRENT_TURN_NATION_END]  # [B, 6]

        h = self.terr_in(x_terr)    # [B, 62, node_dim]
        n = self.nat_in(x_nat)      # [B, 6, nation_dim]
        g = self.glob_in(x_glob)    # [B, global_dim]

        # 1-hop typed map pass, then inject nation awareness before 2..K-hop propagation along borders.
        h = self.layers[0](h, g, self.a_land, self.a_sea, self.a_coast, self.a_rail)
        h = self.terr_to_nat_mid(h, n)
        for layer in self.layers[1:]:
            h = layer(h, g, self.a_land, self.a_sea, self.a_coast, self.a_rail)

        # Enrich nations from: (1) their 4 home provinces, (2) all 62 territories, (3) all 6 nations.
        home_pool = h[:, :NUM_HOME, :].reshape(-1, NUM_NATIONS, HOME_PER_NATION, self.node_dim).mean(dim=2)
        g_nat = g.unsqueeze(1).expand(-1, NUM_NATIONS, -1)
        n = n + self.nat_gate * self.nat_fuse(torch.cat([n, home_pool, g_nat], dim=-1))
        n = self.nat_to_terr(n, h)
        n = self.nat_self_attn(n, n)

        # Refresh territories with post-self-attention nation states right before Select / Move heads.
        h = self.terr_to_nat_post(h, n)

        # Gather selected/focus territories + acting nation + lossless all-6-nations into summary.
        sel_h = torch.matmul(sel_terr.unsqueeze(1), h).squeeze(1)                   # [B, node_dim]
        focus_h = torch.matmul(focus_terr.unsqueeze(1), h).squeeze(1)               # [B, node_dim]
        acting_n = torch.matmul(current_turn_nation.unsqueeze(1), n).squeeze(1)     # [B, nation_dim]
        mean_h = h.mean(dim=1)                                                      # [B, node_dim]
        max_h = h.amax(dim=1)                                                       # [B, node_dim]
        n_flat = n.reshape(-1, NUM_NATIONS * self.nation_dim)                       # [B, 6 * nation_dim]

        summary = self.summary_proj(
            torch.cat([g, mean_h, max_h, sel_h, focus_h, n_flat, acting_n], dim=-1)
        )  # [B, global_dim]

        if not self.pack_all:
            return summary

        return torch.cat(
            [
                h.reshape(-1, NUM_TERRITORIES * self.node_dim),
                n_flat,
                summary,
            ],
            dim=-1,
        )


class GnnAttnActorCritic(nn.Module):
    """Drop-in for SB3's MlpExtractor: separate actor and critic GnnAttnTower instances."""

    def __init__(
        self,
        features_dim: int,
        node_dim: int = DEFAULT_NODE_DIM,
        nation_dim: int = DEFAULT_NATION_DIM,
        global_dim: int = DEFAULT_GLOBAL_DIM,
        gnn_layers: int = DEFAULT_GNN_LAYERS,
        attn_heads: int = DEFAULT_ATTN_HEADS,
    ):
        super().__init__()
        self.node_dim = node_dim
        self.nation_dim = nation_dim
        self.global_dim = global_dim
        self.gnn_layers = gnn_layers
        self.attn_heads = attn_heads

        self.policy_net = GnnAttnTower(
            features_dim,
            node_dim=node_dim,
            nation_dim=nation_dim,
            global_dim=global_dim,
            gnn_layers=gnn_layers,
            attn_heads=attn_heads,
            pack_all=True,
        )
        self.value_net = GnnAttnTower(
            features_dim,
            node_dim=node_dim,
            nation_dim=nation_dim,
            global_dim=global_dim,
            gnn_layers=gnn_layers,
            attn_heads=attn_heads,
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


class GnnAttnMaskablePolicy(MaskableActorCriticPolicy):
    def __init__(
        self,
        *args,
        node_dim: int = DEFAULT_NODE_DIM,
        nation_dim: int = DEFAULT_NATION_DIM,
        global_dim: int = DEFAULT_GLOBAL_DIM,
        gnn_layers: int = DEFAULT_GNN_LAYERS,
        attn_heads: int = DEFAULT_ATTN_HEADS,
        **kwargs,
    ):
        self.node_dim = node_dim
        self.nation_dim = nation_dim
        self.global_dim = global_dim
        self.gnn_layers = gnn_layers
        self.attn_heads = attn_heads
        super().__init__(*args, **kwargs)

    def _build_mlp_extractor(self) -> None:
        self.mlp_extractor = GnnAttnActorCritic(
            self.features_dim,
            node_dim=self.node_dim,
            nation_dim=self.nation_dim,
            global_dim=self.global_dim,
            gnn_layers=self.gnn_layers,
            attn_heads=self.attn_heads,
        )

    def _build(self, lr_schedule) -> None:
        super()._build(lr_schedule)
        if getattr(self.action_space, "n", None) != EXPECTED_ACTION_SIZE:
            raise ValueError(
                f"GnnAttnMaskablePolicy expects Discrete({EXPECTED_ACTION_SIZE}) action space, got {self.action_space}"
            )
        # Reuse GnnActionNet: exact same packed latent_pi layout [62*node_dim, 6*nation_dim, global_dim].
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
            attn_heads=self.attn_heads,
        )
        return data


class GnnAttnV2Tower(GnnTower):
    """Normalized, weight-shared GNN + Cross-Nation Attention tower (--arch gnn_attn_v2, RL-11+).

    Fixes two activation/generalization issues measured on RL-10 (GnnAttnTower):
    1. Every attention block applies LayerNorm + SiLU to its projected residual update (matching
       RelationalGnnLayer), preventing stacked residual growth across the 4 attention blocks.
    2. summary_proj uses permutation-invariant nation pooling (mean_n + max_n + acting_n = 3*nation_dim)
       with input and output LayerNorm instead of unnormalized fixed-slot n_flat (6*nation_dim),
       keeping cross-nation weight sharing intact and bounding summary/logit scales for PPO.
    """

    def __init__(
        self,
        features_dim: int,
        node_dim: int = DEFAULT_NODE_DIM,
        nation_dim: int = DEFAULT_NATION_DIM,
        global_dim: int = DEFAULT_GLOBAL_DIM,
        gnn_layers: int = DEFAULT_GNN_LAYERS,
        attn_heads: int = DEFAULT_ATTN_HEADS,
        pack_all: bool = False,
    ):
        if gnn_layers < 1:
            raise ValueError(f"GnnAttnV2Tower requires gnn_layers >= 1, got {gnn_layers}")
        super().__init__(
            features_dim,
            node_dim=node_dim,
            nation_dim=nation_dim,
            global_dim=global_dim,
            gnn_layers=gnn_layers,
            pack_all=pack_all,
        )
        self.attn_heads = attn_heads

        # Normalized cross-attention and nation self-attention blocks (pre-norm + post-norm + gate = 0.1).
        self.terr_to_nat_mid = MultiHeadCrossAttentionBlock(node_dim, nation_dim, num_heads=attn_heads, norm_output=True)
        self.nat_to_terr = MultiHeadCrossAttentionBlock(nation_dim, node_dim, num_heads=attn_heads, norm_output=True)
        self.nat_self_attn = MultiHeadCrossAttentionBlock(nation_dim, nation_dim, num_heads=attn_heads, norm_output=True)
        self.terr_to_nat_post = MultiHeadCrossAttentionBlock(node_dim, nation_dim, num_heads=attn_heads, norm_output=True)

        # Weight-shared, LayerNorm-bounded summary:
        # g (global_dim) + mean_h/max_h/sel_h/focus_h (4 * node_dim) + mean_n/max_n/acting_n (3 * nation_dim).
        summary_in_dim = global_dim + 4 * node_dim + 3 * nation_dim
        self.summary_proj = nn.Sequential(
            nn.LayerNorm(summary_in_dim),
            nn.Linear(summary_in_dim, global_dim),
            nn.LayerNorm(global_dim),
            nn.SiLU(),
        )

    def forward(self, obs: torch.Tensor) -> torch.Tensor:
        x_terr, x_nat, x_glob, sel_terr, focus_terr = self._unpack_observation(obs)
        current_turn_nation = obs[:, CURRENT_TURN_NATION_START:CURRENT_TURN_NATION_END]  # [B, 6]

        h = self.terr_in(x_terr)    # [B, 62, node_dim]
        n = self.nat_in(x_nat)      # [B, 6, nation_dim]
        g = self.glob_in(x_glob)    # [B, global_dim]

        h = self.layers[0](h, g, self.a_land, self.a_sea, self.a_coast, self.a_rail)
        h = self.terr_to_nat_mid(h, n)
        for layer in self.layers[1:]:
            h = layer(h, g, self.a_land, self.a_sea, self.a_coast, self.a_rail)

        home_pool = h[:, :NUM_HOME, :].reshape(-1, NUM_NATIONS, HOME_PER_NATION, self.node_dim).mean(dim=2)
        g_nat = g.unsqueeze(1).expand(-1, NUM_NATIONS, -1)
        n = n + self.nat_gate * self.nat_fuse(torch.cat([n, home_pool, g_nat], dim=-1))
        n = self.nat_to_terr(n, h)
        n = self.nat_self_attn(n, n)

        h = self.terr_to_nat_post(h, n)

        sel_h = torch.matmul(sel_terr.unsqueeze(1), h).squeeze(1)                   # [B, node_dim]
        focus_h = torch.matmul(focus_terr.unsqueeze(1), h).squeeze(1)               # [B, node_dim]
        acting_n = torch.matmul(current_turn_nation.unsqueeze(1), n).squeeze(1)     # [B, nation_dim]
        mean_h = h.mean(dim=1)                                                      # [B, node_dim]
        max_h = h.amax(dim=1)                                                       # [B, node_dim]
        mean_n = n.mean(dim=1)                                                      # [B, nation_dim]
        max_n = n.amax(dim=1)                                                       # [B, nation_dim]

        summary = self.summary_proj(
            torch.cat([g, mean_h, max_h, sel_h, focus_h, mean_n, max_n, acting_n], dim=-1)
        )  # [B, global_dim]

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


class GnnAttnV2ActorCritic(nn.Module):
    """Drop-in for SB3's MlpExtractor: separate actor and critic GnnAttnV2Tower instances."""

    def __init__(
        self,
        features_dim: int,
        node_dim: int = DEFAULT_NODE_DIM,
        nation_dim: int = DEFAULT_NATION_DIM,
        global_dim: int = DEFAULT_GLOBAL_DIM,
        gnn_layers: int = DEFAULT_GNN_LAYERS,
        attn_heads: int = DEFAULT_ATTN_HEADS,
    ):
        super().__init__()
        self.node_dim = node_dim
        self.nation_dim = nation_dim
        self.global_dim = global_dim
        self.gnn_layers = gnn_layers
        self.attn_heads = attn_heads

        self.policy_net = GnnAttnV2Tower(
            features_dim,
            node_dim=node_dim,
            nation_dim=nation_dim,
            global_dim=global_dim,
            gnn_layers=gnn_layers,
            attn_heads=attn_heads,
            pack_all=True,
        )
        self.value_net = GnnAttnV2Tower(
            features_dim,
            node_dim=node_dim,
            nation_dim=nation_dim,
            global_dim=global_dim,
            gnn_layers=gnn_layers,
            attn_heads=attn_heads,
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


class GnnAttnV2MaskablePolicy(GnnAttnMaskablePolicy):
    """Normalized GNN + Cross-Nation Attention policy (--arch gnn_attn_v2, RL-11+)."""

    def __init__(
        self,
        *args,
        node_dim: int = DEFAULT_NODE_DIM,
        nation_dim: int = DEFAULT_NATION_DIM,
        global_dim: int = DEFAULT_GLOBAL_DIM,
        gnn_layers: int = DEFAULT_GNN_LAYERS,
        attn_heads: int = DEFAULT_ATTN_HEADS,
        **kwargs,
    ):
        super().__init__(
            *args,
            node_dim=node_dim,
            nation_dim=nation_dim,
            global_dim=global_dim,
            gnn_layers=gnn_layers,
            attn_heads=attn_heads,
            **kwargs,
        )

    def _build_mlp_extractor(self) -> None:
        self.mlp_extractor = GnnAttnV2ActorCritic(
            self.features_dim,
            node_dim=self.node_dim,
            nation_dim=self.nation_dim,
            global_dim=self.global_dim,
            gnn_layers=self.gnn_layers,
            attn_heads=self.attn_heads,
        )
