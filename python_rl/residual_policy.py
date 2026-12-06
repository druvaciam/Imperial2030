"""A residual MLP actor-critic for MaskablePPO (--arch resmlp; opt-in, the default network is the MLP).

Separate actor and critic towers, as before; each is Linear(obs -> width) + ReLU, then `blocks`
pre-norm residual blocks (LayerNorm, Linear, ReLU, Linear, added back), then LayerNorm + ReLU. The ONNX
export (export_onnx.py) still has one input and one output, so the C# side does not change.

Saved models refer to this module by name, so it must stay importable from python_rl/ for train.py to
resume and export_onnx.py to export them.
"""

from __future__ import annotations

from torch import nn
from sb3_contrib.common.maskable.policies import MaskableActorCriticPolicy

DEFAULT_WIDTH = 1024
DEFAULT_BLOCKS = 2


class ResidualBlock(nn.Module):
    def __init__(self, width: int):
        super().__init__()
        self.norm = nn.LayerNorm(width)
        self.fc1 = nn.Linear(width, width)
        self.act = nn.ReLU()
        self.fc2 = nn.Linear(width, width)

    def forward(self, x):
        return x + self.fc2(self.act(self.fc1(self.norm(x))))


class ResidualTower(nn.Module):
    def __init__(self, in_dim: int, width: int, blocks: int):
        super().__init__()
        self.inp = nn.Sequential(nn.Linear(in_dim, width), nn.ReLU())
        self.blocks = nn.Sequential(*[ResidualBlock(width) for _ in range(blocks)])
        self.out = nn.Sequential(nn.LayerNorm(width), nn.ReLU())

    def forward(self, x):
        return self.out(self.blocks(self.inp(x)))


class ResidualActorCritic(nn.Module):
    """Drop-in for SB3's MlpExtractor: same attributes and forward methods."""

    def __init__(self, features_dim: int, width: int = DEFAULT_WIDTH, blocks: int = DEFAULT_BLOCKS):
        super().__init__()
        self.policy_net = ResidualTower(features_dim, width, blocks)
        self.value_net = ResidualTower(features_dim, width, blocks)
        self.latent_dim_pi = width
        self.latent_dim_vf = width

    def forward(self, features):
        return self.policy_net(features), self.value_net(features)

    def forward_actor(self, features):
        return self.policy_net(features)

    def forward_critic(self, features):
        return self.value_net(features)


class ResidualMaskablePolicy(MaskableActorCriticPolicy):
    def __init__(self, *args, width: int = DEFAULT_WIDTH, blocks: int = DEFAULT_BLOCKS, **kwargs):
        # Set before super().__init__, which builds the networks.
        self.width = width
        self.blocks = blocks
        super().__init__(*args, **kwargs)

    def _build_mlp_extractor(self) -> None:
        self.mlp_extractor = ResidualActorCritic(self.features_dim, self.width, self.blocks)

    def _get_constructor_parameters(self):
        data = super()._get_constructor_parameters()
        data.update(width=self.width, blocks=self.blocks)
        return data
