import torch
import onnx
import json
import os
import numpy as np
from sb3_contrib import MaskablePPO
from stable_baselines3.common.vec_env import DummyVecEnv, VecNormalize
from imperial_env import ImperialEnv
import residual_policy  # noqa: F401 - models trained with --arch resmlp refer to its classes by module name
import gnn_policy  # noqa: F401 - models trained with --arch gnn refer to its classes by module name
import gnn_attn_policy  # noqa: F401 - models trained with --arch gnn_attn refer to its classes by module name

import argparse

parser = argparse.ArgumentParser()
parser.add_argument("--bot-type", type=str, default="RL", help="The name of the bot to export (e.g. RL, RL-2).")
args = parser.parse_args()

# The checkpoint that played best in evaluation games (train.py, checkpoint_selection.py). The policy
# reads raw observations (norm_obs=False), so no VecNormalize statistics are needed to export it.
model_path = f"{args.bot_type}_best"

if not os.path.exists(model_path + ".zip"):
    print(f"Error: {model_path}.zip not found.")
    exit(1)

print(f"Loading {model_path}...")
# Always load on CPU so GPU-trained checkpoints export cleanly on both CPU-only and CUDA machines
# (dummy_input is on CPU, and ONNX export traces on CPU).
model = MaskablePPO.load(model_path, device="cpu")

# Wrapper class to just extract logits for the ONNX graph
class OnnxablePolicy(torch.nn.Module):
    def __init__(self, policy):
        super().__init__()
        self.policy = policy

    def forward(self, observation):
        # Pass observation through feature extractor
        features = self.policy.extract_features(observation)
        # The actor tower only: the critic is not needed to choose an action. forward_actor exists on both
        # SB3's MlpExtractor and residual_policy.ResidualActorCritic.
        latent_pi = self.policy.mlp_extractor.forward_actor(features)
        # Pass through the action net to get logits (before distribution/masking)
        logits = self.policy.action_net(latent_pi)
        return logits

onnx_policy = OnnxablePolicy(model.policy)
onnx_policy.eval()

# Trace with batch=2 instead of batch=1 so PyTorch's dynamo ONNX exporter keeps the batch
# dimension truly dynamic instead of 0/1-specializing reshapes/expands to batch=1.
obs_dim = model.observation_space.shape[0]
dummy_input = torch.randn(2, obs_dim)

# Opset 18 matches PyTorch's dynamo ONNX exporter default and supports LayerNormalization
# (introduced in opset 17, required by ResidualMaskablePolicy / --arch resmlp).
# Server uses Microsoft.ML.OnnxRuntime 1.28.0, which natively supports opset 18+.
ONNX_OPSET_VERSION = 18

onnx_path = f"{args.bot_type}.onnx"
print(f"Exporting ONNX model to {onnx_path}...")
torch.onnx.export(
    onnx_policy,
    dummy_input,
    onnx_path,
    opset_version=ONNX_OPSET_VERSION,
    input_names=["input"],
    output_names=["output"],
    dynamic_axes={"input": {0: "batch_size"}, "output": {0: "batch_size"}}
)
print("ONNX export complete.")


