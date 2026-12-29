import numpy as np
import torch
from sb3_contrib import MaskablePPO
from stable_baselines3.common.env_checker import check_env
from stable_baselines3.common.monitor import Monitor
from imperial_env import (
    DEFAULT_GAMMA,
    DEFAULT_PLAYER_COUNT_WEIGHTS,
    DEFAULT_TRAINING_PORT,
    SIX_PLAYERS,
    ImperialEnv,
)
from residual_policy import DEFAULT_BLOCKS, DEFAULT_WIDTH, ResidualMaskablePolicy
from gnn_policy import (
    DEFAULT_GLOBAL_DIM,
    DEFAULT_GNN_LAYERS,
    DEFAULT_NATION_DIM,
    DEFAULT_NODE_DIM,
    GnnMaskablePolicy,
)
from gnn_attn_policy import (
    DEFAULT_ATTN_HEADS,
    GnnAttnMaskablePolicy,
    GnnAttnV2MaskablePolicy,
)

from stable_baselines3.common.vec_env import DummyVecEnv, SubprocVecEnv, VecNormalize
from stable_baselines3.common.callbacks import BaseCallback, CallbackList
from opponent_curriculum import DEFAULT_HEURISTIC_TABLE_PROBABILITY, OpponentCurriculum
from checkpoint_selection import (
    checkpoint_paths,
    combine,
    evaluation_opponents,
    is_better,
    last_evaluation_mark,
    load_eval_record,
    save_eval_record,
    save_game_export,
    summarize,
)
from training_schedules import (
    MutableValueSchedule,
    SchedulePhase,
    TrainingScheduleState,
    infer_legacy_phase,
    infer_legacy_learning_rate_phase,
    load_schedule_state,
    read_checkpoint_schedule_metadata,
    save_schedule_state,
)
from cloud_sync import (
    DEFAULT_S3_PREFIX,
    CloudSyncConfig,
    notify_training_status,
    sync_best_checkpoint,
    sync_latest_checkpoint,
)


# One discount for everything that needs it: PPO's returns, VecNormalize's return statistics (it
# defaulted to 0.99 while PPO used 0.995), and the server's potential-based score shaping.
GAMMA = DEFAULT_GAMMA

# Per-architecture PPO learning-rate schedules. The 2-layer [1024, 1024] MLP stays healthy at
# 6e-5 -> 2e-5 (RL-5/RL-6 tb_logs: clip_fraction ~0.07-0.09, approx_kl ~0.008-0.011), and the 3-layer
# GNN stays around kl ~0.004 at 6e-5 -> 2e-5. The hybrid GNN + Cross-Nation Attention (gnn_attn)
# stacks 4 additional pre-norm residual attention blocks (8 residual blocks total) + 1,664-wide
# summary_proj; at 6e-5 -> 2e-5 its KL climbed 0.006 -> 0.022 by 2.1M steps (spiking 0.05 on epoch 2),
# and at 3e-5 -> 1e-5 it learned fast (+65 -> +217) but still crept up to kl ~0.014 with 0.06 spikes on
# epoch 3 as entropy sharpened past -0.60 by 4.4M steps, so gnn_attn uses 2.2e-5 -> 8e-6. The 5-layer
# pre-norm residual tower (resmlp) has ~2.5x the parameters plus LayerNorm before action_net; Adam
# updates accumulate along the residual stream (x + d1 + d2), so resmlp ran at clip ~0.26 / kl ~0.034
# at 6e-5 and still tripped target_kl at epoch 4 (kl ~0.020) at 2.5e-5. 1.5e-5 -> 5e-6 brings resmlp
# to clip ~0.11 / kl ~0.018. TARGET_KL = 0.02 early-stops remaining PPO epochs if a minibatch's
# approx_kl exceeds 1.5 * TARGET_KL (0.030). For gnn_attn, unnormalized attention residuals and the
# 1,664-wide summary_proj produce larger logit magnitudes (up to ~100 vs ~64 for gnn), so 1-2 rare
# samples in a 512-sample minibatch spike exp(log_ratio) to 0.03-0.09 even when clip_fraction is only
# 0.01-0.04; GNN_ATTN_TARGET_KL = 0.08 (1.5x threshold 0.12) prevents those false-alarm epoch 1-3
# aborts while still capping genuine policy divergence.
MLP_INITIAL_LEARNING_RATE = 6e-5
MLP_FINAL_LEARNING_RATE = 2e-5
GNN_INITIAL_LEARNING_RATE = 6e-5
GNN_FINAL_LEARNING_RATE = 2e-5
GNN_ATTN_INITIAL_LEARNING_RATE = 2.2e-5
GNN_ATTN_FINAL_LEARNING_RATE = 8e-6
# Normalized GNN + Attention v2 (RL-11+) bounds attention residual outputs and summary_proj with
# LayerNorm (keeping summary_max ~3.6 and logits_max ~12.2 at 2.34M steps vs RL-10's 64.8 / 183.5),
# but still stacks 8 residual blocks (4 GNN + 4 multi-head attention, 2.29M params) vs RL-9's 4
# blocks (1.62M params). At RL-9's 6e-5 -> 2e-5 LR, Adam step accumulation across the 8 blocks drove
# approx_kl to ~0.018 (~4x RL-9's 0.0046) and tripped target_kl=0.02 early stopping (0.04-0.07) on
# epoch 3-4 by 2.3M steps. Halving LR to 3e-5 -> 1e-5 brings approx_kl back into RL-9's ~0.004-0.007
# band while keeping all 6 PPO epochs running; GNN_ATTN_V2_TARGET_KL = 0.03 (1.5x threshold 0.045)
# avoids aborting on isolated minibatch variance while still capping real policy divergence.
GNN_ATTN_V2_INITIAL_LEARNING_RATE = 3e-5
GNN_ATTN_V2_FINAL_LEARNING_RATE = 1e-5
RESMLP_INITIAL_LEARNING_RATE = 1.5e-5
RESMLP_FINAL_LEARNING_RATE = 5e-6
TARGET_KL = 0.02
GNN_ATTN_V2_TARGET_KL = 0.03
GNN_ATTN_TARGET_KL = 0.08


def learning_rate_bounds_for_arch(arch: str) -> tuple[float, float]:
    """Return (initial_lr, final_lr) tuned for the checkpoint's network architecture."""
    if arch == "resmlp":
        return RESMLP_INITIAL_LEARNING_RATE, RESMLP_FINAL_LEARNING_RATE
    if arch == "gnn_attn_v2":
        return GNN_ATTN_V2_INITIAL_LEARNING_RATE, GNN_ATTN_V2_FINAL_LEARNING_RATE
    if arch == "gnn_attn":
        return GNN_ATTN_INITIAL_LEARNING_RATE, GNN_ATTN_FINAL_LEARNING_RATE
    if arch == "gnn":
        return GNN_INITIAL_LEARNING_RATE, GNN_FINAL_LEARNING_RATE
    if arch == "mlp":
        return MLP_INITIAL_LEARNING_RATE, MLP_FINAL_LEARNING_RATE
    raise ValueError(f"Unsupported architecture: {arch!r}")


def target_kl_for_arch(arch: str) -> float:
    """Return PPO target_kl tuned for the checkpoint's network architecture."""
    if arch == "gnn_attn":
        return GNN_ATTN_TARGET_KL
    if arch == "gnn_attn_v2":
        return GNN_ATTN_V2_TARGET_KL
    if arch in ("mlp", "resmlp", "gnn"):
        return TARGET_KL
    raise ValueError(f"Unsupported architecture: {arch!r}")


def resolve_torch_device(requested: str = "auto", *, is_available=None, device_count=None) -> str:
    """Resolve --device safely across Windows/Linux.

    On Windows PyTorch with CUDA_VISIBLE_DEVICES="", torch.cuda.is_available() can still return True
    while torch.cuda.device_count() == 0, which makes SB3's get_device("auto") select "cuda" and crash
    when deserializing a checkpoint. Checking both avoids that failure.
    """
    check_available = torch.cuda.is_available if is_available is None else is_available
    check_count = torch.cuda.device_count if device_count is None else device_count
    has_cuda = bool(check_available() and check_count() > 0)

    if requested == "auto":
        return "cuda" if has_cuda else "cpu"
    if requested == "cpu":
        return "cpu"
    if requested == "cuda":
        if not has_cuda:
            raise ValueError("Requested --device cuda, but no CUDA devices are visible (check CUDA_VISIBLE_DEVICES and PyTorch CUDA install).")
        return "cuda"
    raise ValueError(f"Unsupported device: {requested!r} (expected 'auto', 'cpu', or 'cuda')")


def make_env(bot_type, opponents_list, port, player_count_weights,
             heuristic_opponents=None, heuristic_table_prob=0.0):
    """Factory for a single (Monitor-wrapped) env instance, for use with Subproc/DummyVecEnv.
    Each instance opens its own TCP connection to the training server, which handles concurrent
    sessions independently, so these can run as genuinely parallel OS processes."""
    def _init():
        return Monitor(ImperialEnv(port=port, bot_type=bot_type, opponents=opponents_list,
                                   gamma=GAMMA, player_count_weights=player_count_weights,
                                   heuristic_opponents=heuristic_opponents,
                                   heuristic_table_prob=heuristic_table_prob))
    return _init

class CumulativeSchedule:
    """Progress across the agent's ENTIRE training history, 0.0 -> 1.0, and never backwards.

    Exploration schedules use an explicitly persisted SchedulePhase, which can be restarted for an
    intentional fine-tune. Reward shaping is instead a property of what the agent has already LEARNED:
    holding the wasted-Factory penalty off early only makes sense once, at the very start of the agent's
    life, so it can discover what a factory pays back before being punished for reaching for one.

    Anchoring the curriculum per-run instead meant every restart switched that penalty off again for
    another 3M steps. RL-4's training was restarted six times, and its tb_logs show the result:

        run 1 (   65k steps)  factory_penalty_scale max 0.000
        run 2 (13.7M steps)                         max 1.000
        run 3 (   24k steps)  --reset               max 0.000
        run 4 (17.0M steps)                         max 1.000
        run 5 ( 7.4M steps)                         max 0.874
        run 6 (  966k steps)                        max 0.000   <- the final million steps

    RL-4_best.zip, the checkpoint RL-4.onnx was exported from, sits at 22.35M cumulative but only 26% of
    the way through run 5 - so it was saved with the wasted-Factory penalty running at 45% strength.
    That is the reward term that is supposed to teach "do not move to Factory with no money or nothing
    left to build", which is exactly the behaviour that came back.

    Clamped at 1.0, so once the curriculum has finished it stays finished no matter how often training
    is resumed.
    """

    def __init__(self, total_timesteps):
        self.total_timesteps = max(1, total_timesteps)

    def progress(self, num_timesteps):
        return min(1.0, max(0.0, num_timesteps / self.total_timesteps))


class HyperparameterScheduleCallback(BaseCallback):
    """Advances learning rate and entropy from a phase tied to cumulative model timesteps."""

    def __init__(
        self,
        schedule_state,
        initial_learning_rate,
        final_learning_rate,
        initial_ent_coef,
        final_ent_coef,
        verbose=1,
    ):
        super().__init__(verbose)
        self.schedule_state = schedule_state
        self.initial_learning_rate = initial_learning_rate
        self.final_learning_rate = final_learning_rate
        self.initial_ent_coef = initial_ent_coef
        self.final_ent_coef = final_ent_coef
        self.learning_rate_schedule = MutableValueSchedule(initial_learning_rate)

    def _values(self):
        learning_rate = self.schedule_state.learning_rate_phase.value(
            self.num_timesteps,
            self.initial_learning_rate,
            self.final_learning_rate,
        )
        ent_coef = self.schedule_state.entropy_phase.value(
            self.num_timesteps,
            self.initial_ent_coef,
            self.final_ent_coef,
        )
        return learning_rate, ent_coef

    def _apply(self, update_optimizer=False):
        learning_rate, ent_coef = self._values()
        self.learning_rate_schedule.value = learning_rate
        self.model.learning_rate = learning_rate
        self.model.ent_coef = ent_coef
        if update_optimizer:
            for parameter_group in self.model.policy.optimizer.param_groups:
                parameter_group["lr"] = learning_rate
        self.logger.record("train/current_learning_rate", learning_rate)
        self.logger.record("train/current_ent_coef", ent_coef)
        return learning_rate, ent_coef

    def _on_training_start(self) -> None:
        # PPO asks lr_schedule for a value immediately before each optimization pass. Keeping this
        # mutable callable on the model avoids relying on SB3's process-relative progress_remaining.
        self.model.lr_schedule = self.learning_rate_schedule
        learning_rate, ent_coef = self._apply(update_optimizer=True)
        if self.verbose > 0:
            lr_progress = self.schedule_state.learning_rate_phase.progress(self.num_timesteps)
            entropy_progress = self.schedule_state.entropy_phase.progress(self.num_timesteps)
            print(f"[schedule] step {self.num_timesteps:,}: lr phase {lr_progress:.1%}, "
                  f"entropy phase {entropy_progress:.1%}, learning_rate={learning_rate:.8f}, "
                  f"ent_coef={ent_coef:.6f}")

    def _on_step(self) -> bool:
        self._apply()
        return True


# --- Reward curriculum -------------------------------------------------------------------------
# Both scales are sent to the C# training server on each episode reset and multiply its shaping terms.

# The wasted-Factory and avoidable-skip penalties are held OFF for this fraction of the run, then ramped
# back to full by FACTORY_PENALTY_FULL_AT. A nation normally gets only two builds per game - four home
# cities holding one factory each (Imperial-2030-Rules.pdf p.7), two already built at setup (p.4) - so
# after the second build the Factory slot is usually dead for the rest of the episode and every further
# landing on it is penalised. (Not always: three armies can destroy a factory (p.11) and the freed city
# can be rebuilt, but that is rare.) An agent that has not yet seen the payoff learns to avoid the slot
# entirely, which is what RL-3 did (0.30 factories built per nation-stint vs 1.54 for the heuristic bots).
# Letting it find the payoff first, then restoring the penalty, teaches "build when you can" instead of
# "never go there".
FACTORY_PENALTY_OFF_UNTIL = 0.15
FACTORY_PENALTY_FULL_AT = 0.40

# Shaping magnitude decays over the back half of the run so the terminal win/loss signal ends up dominant.
# The shaping terms are dense, immediate and large (up to -80) while the terminal bonus is +/-100 arriving
# once per ~61-step episode; an agent optimising the sum learns "never get penalised" ahead of "win".
# Kept at 30% after the curriculum, as RL-5 had it for all its 148M steps. RL-6 first drove it to zero
# (hand-written terms are guesses about good play) and stopped improving once it got there.
SHAPING_DECAY_START = 0.50
SHAPING_SCALE_FINAL = 0.30

# env_method is an IPC round trip per worker under SubprocVecEnv, so pushing every step would cost more
# than the training it is shaping. The schedules move slowly enough that this granularity is invisible.
CURRICULUM_PUSH_EVERY = 10_000

# A cumulative milestone shared by reward and opponent curricula. It is deliberately independent of a
# single model.learn call: ordinary stop/start training must neither restore easy rewards nor easy bots.
# At 10M: Friendly joins at 2M, Aggressive 4M, Greedy 6M, the earlier RL generations from 7.5M to 9M;
# the wasted-Factory penalty ramps in from 1.5M to 4M.
CURRICULUM_TIMESTEPS = 10_000_000


class CurriculumCallback(BaseCallback):
    """Pushes reward and opponent curricula into each environment for its next episode."""

    def __init__(self, total_timesteps, opponent_curriculum=None, fixed_opponents=None,
                 heuristic_table_prob=DEFAULT_HEURISTIC_TABLE_PROBABILITY, verbose=1):
        super().__init__(verbose)
        # Cumulative, NOT run-relative - see CumulativeSchedule for why they differ.
        self.schedule = CumulativeSchedule(total_timesteps)
        self.opponent_curriculum = opponent_curriculum
        self.fixed_opponents = tuple(fixed_opponents) if fixed_opponents is not None else None
        self.heuristic_table_prob = float(heuristic_table_prob)
        self._last_push = None

    def _scales(self, progress):
        if progress <= FACTORY_PENALTY_OFF_UNTIL:
            factory = 0.0
        elif progress >= FACTORY_PENALTY_FULL_AT:
            factory = 1.0
        else:
            span = FACTORY_PENALTY_FULL_AT - FACTORY_PENALTY_OFF_UNTIL
            factory = (progress - FACTORY_PENALTY_OFF_UNTIL) / span

        if progress <= SHAPING_DECAY_START:
            shaping = 1.0
        else:
            span = 1.0 - SHAPING_DECAY_START
            t = (progress - SHAPING_DECAY_START) / span
            shaping = 1.0 - t * (1.0 - SHAPING_SCALE_FINAL)

        return shaping, factory

    def _push(self):
        progress = self.schedule.progress(self.num_timesteps)
        shaping, factory = self._scales(progress)
        if self.fixed_opponents is not None:
            opponent_stage = -1
            opponents = self.fixed_opponents
        else:
            opponent_stage, opponents = self.opponent_curriculum.stage_at(progress)

        # Weighted seats (OpponentCurriculum.seats_at); a fixed --opponents list stays as given.
        seats = opponents if self.fixed_opponents is not None else self.opponent_curriculum.seats_at(progress)
        heuristic_seats = () if self.fixed_opponents is not None else self.opponent_curriculum.heuristic_seats_at(progress)
        heuristic_prob = self.heuristic_table_prob if heuristic_seats else 0.0
        self.training_env.env_method(
            "set_curriculum", shaping, factory, list(seats), list(heuristic_seats), heuristic_prob
        )
        self.logger.record("curriculum/shaping_scale", shaping)
        self.logger.record("curriculum/factory_penalty_scale", factory)
        self.logger.record("curriculum/opponent_stage", opponent_stage)
        self.logger.record("curriculum/opponent_count", len(opponents))
        self.logger.record("curriculum/heuristic_table_prob", heuristic_prob)
        if self.verbose > 0:
            print(f"[curriculum] step {self.num_timesteps:,}: "
                  f"shaping_scale={shaping:.2f} factory_penalty_scale={factory:.2f} "
                  f"heuristic_table_prob={heuristic_prob:.0%} "
                  f"opponents={','.join(opponents)}")

    def _on_training_start(self) -> None:
        progress = self.schedule.progress(self.num_timesteps)
        print(f"[curriculum] resuming at {self.num_timesteps:,} cumulative steps "
              f"({progress:.0%} of the curriculum budget); scales {self._scales(progress)}")
        self._push()
        self._last_push = self.num_timesteps

    def _on_step(self) -> bool:
        if self._last_push is None or self.num_timesteps - self._last_push >= CURRICULUM_PUSH_EVERY:
            self._push()
            self._last_push = self.num_timesteps
        return True


if __name__ == "__main__":
    import os
    import argparse
    import signal
    import time

    parser = argparse.ArgumentParser(description="Train the Imperial 2030 RL Bot.")
    parser.add_argument("--reset", action="store_true", help="Start training from scratch, ignoring any existing saved model.")
    parser.add_argument(
        "--restart-schedules",
        action="store_true",
        help="Start a new learning-rate/entropy phase at the loaded checkpoint (intentional fine-tuning only).",
    )
    parser.add_argument("--bot-type", type=str, default="RL", help="The name of the bot to train (e.g. RL, RL-2).")
    parser.add_argument(
        "--opponents",
        type=str,
        help="Fixed comma-separated opponent pool; overrides the automatic stage-based curriculum.",
    )
    parser.add_argument(
        "--exclude-opponents",
        type=str,
        default="",
        help="Comma-separated earlier RL bot names to omit from curriculum and evaluation (e.g. RL-6).",
    )
    parser.add_argument("--port", type=int, default=DEFAULT_TRAINING_PORT,
                        help=f"Port of the C# training server (default {DEFAULT_TRAINING_PORT}). Match the server's Training__Port when running a second one alongside a real run.")
    # Measured on RL-6: 20 evaluation games cost ~15 s against ~70 min per 1M training steps, so
    # evaluating often is nearly free (40 games every 100k is a few percent of training time).
    parser.add_argument("--eval-every", type=int, default=100_000,
                        help="Training steps between evaluation runs that decide the best checkpoint (0 disables).")
    parser.add_argument("--eval-episodes", type=int, default=40,
                        help="Evaluation games per run: shaping off, fixed opponents, real final score.")
    # mlp by default: the network every generation so far has been trained with. resmlp is untested on
    # this game; try it in a generation where it is the only change, so its effect can be measured.
    parser.add_argument("--arch", choices=("mlp", "resmlp", "gnn", "gnn_attn", "gnn_attn_v2"), default=None,
                        help="Network for a NEW model (default mlp): mlp = the [1024, 1024] MLP RL-2..RL-6/RL-8 use; "
                             "resmlp = Linear + 2 residual blocks (residual_policy.py); "
                             "gnn = relational 62-territory map GNN + nation encoder (gnn_policy.py); "
                             "gnn_attn = legacy RL-10 GNN + attention (gnn_attn_policy.py); "
                             "gnn_attn_v2 = normalized, weight-shared GNN + attention for RL-11+ (gnn_attn_policy.py). "
                             "A resumed model keeps the network it was created with.")
    parser.add_argument("--six-players-only", action="store_true",
                        help="Train on six-player games only (default: 3-6 players, six most often).")
    parser.add_argument(
        "--heuristic-table-prob",
        type=float,
        default=DEFAULT_HEURISTIC_TABLE_PROBABILITY,
        help="Fraction of episodes drawn as an all-heuristic table once RL opponents have joined "
             f"(default {DEFAULT_HEURISTIC_TABLE_PROBABILITY:.2f}; 0 disables; ignored with --opponents).",
    )
    parser.add_argument("--n-envs", type=int, default=4, help="Number of parallel training environments (separate OS processes, each with its own TCP session to the C# server). 1 falls back to a single in-process env.")
    parser.add_argument("--device", choices=("auto", "cpu", "cuda"), default="auto",
                        help="PyTorch device for PPO (default auto: uses cuda when a CUDA device is visible, otherwise cpu).")
    parser.add_argument("--total-timesteps", type=int, default=10_000_000, help="Number of timesteps to train in this run (default 10,000,000).")
    parser.add_argument("--s3-bucket", type=str, default=None, help="Optional S3 bucket for uploading best and periodic latest checkpoints.")
    parser.add_argument("--s3-prefix", type=str, default=DEFAULT_S3_PREFIX, help=f"S3 key prefix under --s3-bucket (default {DEFAULT_S3_PREFIX}).")
    parser.add_argument("--s3-latest-sync-every", type=int, default=100_000, help="Timesteps between syncing latest checkpoint files to S3 (0 disables periodic sync; final sync still runs).")
    parser.add_argument("--export-onnx-on-best", action="store_true", help="Run export_onnx.py whenever a new best checkpoint is crowned and upload .onnx/.onnx.data if --s3-bucket is set.")
    parser.add_argument("--notify-url", type=str, default=os.environ.get("IMPERIAL_NOTIFY_URL", ""), help="Optional notifications Lambda base URL (API key read from IMPERIAL_NOTIFY_KEY env var).")
    parser.add_argument("--instance-type", type=str, default=os.environ.get("IMPERIAL_INSTANCE_TYPE", ""), help="Optional host label included in notification emails (e.g. c7g.4xlarge).")
    args = parser.parse_args()

    if not 0.0 <= args.heuristic_table_prob <= 1.0:
        parser.error("--heuristic-table-prob must be between 0.0 and 1.0")
    if args.total_timesteps <= 0:
        parser.error("--total-timesteps must be positive")
    try:
        resolved_device = resolve_torch_device(args.device)
    except ValueError as exc:
        parser.error(str(exc))

    fixed_opponents = (tuple(opponent.strip() for opponent in args.opponents.split(",") if opponent.strip())
                       if args.opponents else None)
    excluded_opponents = tuple(
        opponent.strip() for opponent in args.exclude_opponents.split(",") if opponent.strip()
    )
    cloud_config = CloudSyncConfig(
        s3_bucket=(args.s3_bucket or "").strip() or None,
        s3_prefix=args.s3_prefix,
        notify_url=(args.notify_url or "").strip() or None,
        notify_key=os.environ.get("IMPERIAL_NOTIFY_KEY", "").strip() or None,
        export_onnx_on_best=args.export_onnx_on_best,
        instance_type=args.instance_type.strip(),
    )
    train_start_monotonic = time.monotonic()

    MODEL_BASENAME = args.bot_type
    MODEL_PATH = f"{MODEL_BASENAME}.zip"
    # Every file named after the bot (checkpoint_selection.py): these used to be shared by every
    # --bot-type, so training one bot overwrote another's statistics and best-reward record.
    PATHS = checkpoint_paths(MODEL_BASENAME)
    VEC_NORM_PATH = PATHS.vec_normalize
    VEC_NORM_TO_LOAD = PATHS.vec_normalize_to_load()
    SCHEDULE_STATE_PATH = f"{MODEL_BASENAME}_schedule_state.json"
    is_resume = not args.reset and os.path.exists(MODEL_PATH) and VEC_NORM_TO_LOAD is not None

    if args.restart_schedules and not is_resume:
        parser.error("--restart-schedules requires an existing model and VecNormalize checkpoint, without --reset")

    # Total experience collected per PPO update, independent of how many parallel envs collect it (SB3's
    # n_steps is PER env, so total buffer = n_steps * n_envs). Dividing by n_envs here keeps the update
    # cadence/batch composition the same as the original single-env tuning — parallelizing only changes how
    # fast that same amount of experience is collected in wall-clock time, not the PPO hyperparameters.
    TOTAL_N_STEPS = 8192
    n_steps_per_env = max(1, TOTAL_N_STEPS // args.n_envs)

    # Optional: TensorBoard logging for watching ep_rew_mean etc. trend over time. Degrades to plain console
    # logging (instead of hard-crashing training) if the `tensorboard` package isn't installed — install it
    # with `pip install tensorboard` (also listed in requirements.txt) to actually get the logs.
    try:
        import tensorboard  # noqa: F401
        TENSORBOARD_LOG_DIR = "./tb_logs"
    except ImportError:
        print("WARNING: 'tensorboard' package not installed — skipping TensorBoard logging (pip install tensorboard to enable). Falling back to console-only logging.")
        TENSORBOARD_LOG_DIR = None

    # Exploration: 0.05 -> 0.015. Bumped up from the original 0.03 -> 0.005 (tuned back when the action space
    # was 64) now that it's 205 and includes several newer decision types (Import placement, Factory
    # build/destroy) that occur far less often per game than Rondel moves, so they need sustained exploration
    # pressure for longer to collect enough samples, rather than collapsing onto the well-understood actions.
    INITIAL_ENT_COEF = 0.05
    FINAL_ENT_COEF = 0.005
    SCHEDULE_PHASE_TIMESTEPS = 10_000_000
    TOTAL_TIMESTEPS = args.total_timesteps

    schedule_state_needs_write = False
    if is_resume:
        try:
            checkpoint_metadata = read_checkpoint_schedule_metadata(MODEL_PATH)
        except (OSError, KeyError, TypeError, ValueError) as error:
            raise RuntimeError(f"Could not read schedule metadata from {MODEL_PATH}: {error}") from error
        saved_model_timesteps = checkpoint_metadata.model_timesteps
        active_arch = checkpoint_metadata.arch
        INITIAL_LEARNING_RATE, FINAL_LEARNING_RATE = learning_rate_bounds_for_arch(active_arch)

        if args.restart_schedules:
            schedule_state = TrainingScheduleState(
                learning_rate_phase=SchedulePhase(saved_model_timesteps, SCHEDULE_PHASE_TIMESTEPS),
                entropy_phase=SchedulePhase(saved_model_timesteps, SCHEDULE_PHASE_TIMESTEPS),
            )
            schedule_state_needs_write = True
            print(f"Restarting learning-rate/entropy schedules at checkpoint step "
                  f"{saved_model_timesteps:,} (--restart-schedules).")
        else:
            schedule_state = load_schedule_state(SCHEDULE_STATE_PATH, saved_model_timesteps)
            if schedule_state is not None:
                lr_progress = schedule_state.learning_rate_phase.progress(saved_model_timesteps)
                entropy_progress = schedule_state.entropy_phase.progress(saved_model_timesteps)
                print(f"Continuing persisted schedules: LR {lr_progress:.1%}, "
                      f"entropy {entropy_progress:.1%} complete.")
            else:
                learning_rate_phase = infer_legacy_learning_rate_phase(
                    checkpoint_metadata,
                    default_duration_timesteps=SCHEDULE_PHASE_TIMESTEPS,
                    initial_value=INITIAL_LEARNING_RATE,
                    final_value=FINAL_LEARNING_RATE,
                )
                saved_ent_coef = checkpoint_metadata.saved_entropy
                if (saved_ent_coef is not None
                        and min(INITIAL_ENT_COEF, FINAL_ENT_COEF) <= saved_ent_coef
                        <= max(INITIAL_ENT_COEF, FINAL_ENT_COEF)):
                    entropy_phase = infer_legacy_phase(
                        model_timesteps=saved_model_timesteps,
                        duration_timesteps=SCHEDULE_PHASE_TIMESTEPS,
                        saved_value=saved_ent_coef,
                        initial_value=INITIAL_ENT_COEF,
                        final_value=FINAL_ENT_COEF,
                    )
                else:
                    entropy_phase = SchedulePhase(saved_model_timesteps, SCHEDULE_PHASE_TIMESTEPS)

                schedule_state = TrainingScheduleState(
                    learning_rate_phase=learning_rate_phase,
                    entropy_phase=entropy_phase,
                )
                schedule_state_needs_write = True
                migrated_learning_rate = learning_rate_phase.value(
                    saved_model_timesteps,
                    INITIAL_LEARNING_RATE,
                    FINAL_LEARNING_RATE,
                )
                migrated_ent_coef = entropy_phase.value(
                    saved_model_timesteps,
                    INITIAL_ENT_COEF,
                    FINAL_ENT_COEF,
                )
                print(f"Migrating independent legacy schedules: learning_rate={migrated_learning_rate:.8f} "
                      f"({learning_rate_phase.progress(saved_model_timesteps):.1%}), "
                      f"ent_coef={migrated_ent_coef:.6f} "
                      f"({entropy_phase.progress(saved_model_timesteps):.1%}).")
    else:
        saved_model_timesteps = 0
        active_arch = args.arch or "mlp"
        INITIAL_LEARNING_RATE, FINAL_LEARNING_RATE = learning_rate_bounds_for_arch(active_arch)
        schedule_state = TrainingScheduleState(
            learning_rate_phase=SchedulePhase(0, SCHEDULE_PHASE_TIMESTEPS),
            entropy_phase=SchedulePhase(0, SCHEDULE_PHASE_TIMESTEPS),
        )

    active_target_kl = target_kl_for_arch(active_arch)
    print(f"Policy arch: {active_arch} (LR {INITIAL_LEARNING_RATE:.1e} -> {FINAL_LEARNING_RATE:.1e}, target_kl={active_target_kl})")

    current_learning_rate = schedule_state.learning_rate_phase.value(
        saved_model_timesteps,
        INITIAL_LEARNING_RATE,
        FINAL_LEARNING_RATE,
    )
    current_ent_coef = schedule_state.entropy_phase.value(
        saved_model_timesteps,
        INITIAL_ENT_COEF,
        FINAL_ENT_COEF,
    )

    opponent_curriculum = (
        None if fixed_opponents is not None
        else OpponentCurriculum(args.bot_type, exclude=excluded_opponents)
    )
    if excluded_opponents:
        print(f"Excluding opponents: {', '.join(excluded_opponents)}")
    curriculum_progress = CumulativeSchedule(CURRICULUM_TIMESTEPS).progress(saved_model_timesteps)
    if fixed_opponents is not None:
        initial_opponents = fixed_opponents
        initial_heuristic_opponents = ()
        initial_heuristic_prob = 0.0
        print(f"Using fixed --opponents override: {','.join(initial_opponents)}")
    else:
        opponent_stage, initial_pool = opponent_curriculum.stage_at(curriculum_progress)
        initial_opponents = opponent_curriculum.seats_at(curriculum_progress)
        initial_heuristic_opponents = opponent_curriculum.heuristic_seats_at(curriculum_progress)
        initial_heuristic_prob = args.heuristic_table_prob if initial_heuristic_opponents else 0.0
        print(f"[curriculum] initial opponent stage {opponent_stage} at {curriculum_progress:.0%}: "
              f"{','.join(initial_pool)} (heuristic table prob {initial_heuristic_prob:.0%})")

    player_count_weights = SIX_PLAYERS if args.six_players_only else DEFAULT_PLAYER_COUNT_WEIGHTS
    print(f"Players per game (weights): {player_count_weights}")
    env_fns = [
        make_env(
            args.bot_type,
            list(initial_opponents),
            args.port,
            player_count_weights,
            heuristic_opponents=list(initial_heuristic_opponents),
            heuristic_table_prob=initial_heuristic_prob,
        )
        for _ in range(args.n_envs)
    ]
    # SubprocVecEnv runs each env in its own OS process for genuine parallelism (Python's GIL means
    # DummyVecEnv would just interleave them on one core). Each worker opens its own socket to the training
    # server, which handles concurrent sessions independently (see the ConcurrentDictionary session store).
    vec_env = SubprocVecEnv(env_fns) if args.n_envs > 1 else DummyVecEnv(env_fns)

    if is_resume:
        print("Found existing model, resuming training...")
        if VEC_NORM_TO_LOAD != VEC_NORM_PATH:
            print(f"Loading VecNormalize statistics from the shared pre-rename file {VEC_NORM_TO_LOAD}; "
                  f"they are saved as {VEC_NORM_PATH} from now on.")
        vec_env = VecNormalize.load(VEC_NORM_TO_LOAD, vec_env)
        # We must disable training mode when not training, but here we ARE training
        vec_env.training = True
        vec_env.gamma = GAMMA  # older statistics were saved with VecNormalize's default 0.99
        if args.arch is not None:
            print("--arch only applies to a new model; resuming with the network the checkpoint has.")
        # A brief experiment at linear_schedule(1.5e-4, 2e-5) (~3.6x this) caused a sustained ep_rew_mean
        # regression starting right at the resume step (tb_logs: -73 plateau -> steady decline to -141 over
        # the next 1.2M steps, with approx_kl/clip_fraction both jumping ~2-3x at the same point) — too large
        # an update for an already-partially-converged policy. Back to the last value that was stable
        # (plateaued, not regressing).
        custom_objects = {
            "learning_rate": current_learning_rate,
            "n_steps": n_steps_per_env,
            "batch_size": 512,
            "clip_range": 0.2,
            "ent_coef": current_ent_coef,
            # MEASURED, do not "fix": episodes are ~61 agent steps (rollout/ep_len_mean over RL-3's
            # 8,646 logged samples: min 44, max 70, mean 58). gamma=0.995 has a 138-step half-life, so the
            # terminal win/loss reward still arrives with 73% of its value intact. The horizon is NOT
            # shorter than the game, and annealing gamma upward (0.999 would take that 73% to 94%) is not
            # the lever - the shaping-vs-terminal imbalance handled by CurriculumCallback is.
            "gamma": GAMMA,
            "n_epochs": 6,
            "max_grad_norm": 0.5,
            "target_kl": active_target_kl,
            "tensorboard_log": TENSORBOARD_LOG_DIR,
        }
        model = MaskablePPO.load(MODEL_PATH, env=vec_env, custom_objects=custom_objects, device=resolved_device, verbose=1)
        if schedule_state_needs_write:
            # Commit an explicit restart or deterministic legacy migration only after the model loads.
            save_schedule_state(SCHEDULE_STATE_PATH, schedule_state, model.num_timesteps)
    else:
        print("No existing model found. Initializing new MaskablePPO Model...")
        # CRITICAL: norm_obs=False because state is now manually normalized in C#
        vec_env = VecNormalize(vec_env, norm_obs=False, norm_reward=True, clip_obs=10.0, gamma=GAMMA)

        arch = args.arch or "mlp"
        if arch == "resmlp":
            policy_class = ResidualMaskablePolicy
            policy_kwargs = dict(width=DEFAULT_WIDTH, blocks=DEFAULT_BLOCKS)
        elif arch == "gnn_attn_v2":
            policy_class = GnnAttnV2MaskablePolicy
            policy_kwargs = dict(
                node_dim=DEFAULT_NODE_DIM,
                nation_dim=DEFAULT_NATION_DIM,
                global_dim=DEFAULT_GLOBAL_DIM,
                gnn_layers=DEFAULT_GNN_LAYERS,
                attn_heads=DEFAULT_ATTN_HEADS,
            )
        elif arch == "gnn_attn":
            policy_class = GnnAttnMaskablePolicy
            policy_kwargs = dict(
                node_dim=DEFAULT_NODE_DIM,
                nation_dim=DEFAULT_NATION_DIM,
                global_dim=DEFAULT_GLOBAL_DIM,
                gnn_layers=DEFAULT_GNN_LAYERS,
                attn_heads=DEFAULT_ATTN_HEADS,
            )
        elif arch == "gnn":
            policy_class = GnnMaskablePolicy
            policy_kwargs = dict(
                node_dim=DEFAULT_NODE_DIM,
                nation_dim=DEFAULT_NATION_DIM,
                global_dim=DEFAULT_GLOBAL_DIM,
                gnn_layers=DEFAULT_GNN_LAYERS,
            )
        else:
            policy_class = "MlpPolicy"
            policy_kwargs = dict(
                net_arch=dict(
                    pi=[1024, 1024],
                    vf=[1024, 1024],
                )
            )
        print(f"Network: {arch} {policy_kwargs}")

        model = MaskablePPO(
            policy_class,
            vec_env,
            policy_kwargs=policy_kwargs,
            learning_rate=current_learning_rate,
            n_steps=n_steps_per_env,
            batch_size=512,
            clip_range=0.2,
            ent_coef=current_ent_coef,  # See comment above: bumped up for the larger, more heterogeneous action space
            # MEASURED, do not "fix": episodes are ~61 agent steps (rollout/ep_len_mean over RL-3's
            # 8,646 logged samples: min 44, max 70, mean 58). gamma=0.995 has a 138-step half-life, so the
            # terminal win/loss reward still arrives with 73% of its value intact. The horizon is NOT
            # shorter than the game, and annealing gamma upward (0.999 would take that 73% to 94%) is not
            # the lever - the shaping-vs-terminal imbalance handled by CurriculumCallback is.
            gamma=GAMMA,
            n_epochs=6,
            max_grad_norm=0.5,
            target_kl=active_target_kl,
            tensorboard_log=TENSORBOARD_LOG_DIR,
            device=resolved_device,
            verbose=1
        )

    stop_reason: list[str] = []

    def _request_graceful_stop(signum, _frame):
        sig_name = signal.Signals(signum).name if hasattr(signal, "Signals") else str(signum)
        if not stop_reason:
            stop_reason.append(f"Signal {sig_name}")
            print(f"[signal] Received {sig_name}; will save latest checkpoint and stop cleanly...")

    signal.signal(signal.SIGTERM, _request_graceful_stop)
    signal.signal(signal.SIGINT, _request_graceful_stop)

    class SaveOnStepCallback(BaseCallback):
        """Saves the latest checkpoint for resuming. Which checkpoint is the best is EvaluationCallback's job."""

        def __init__(self, save_freq, save_path, schedule_state, schedule_state_path, s3_sync_every=0, verbose=1):
            super().__init__(verbose)
            self.save_freq = save_freq
            self.save_path = save_path
            self.schedule_state = schedule_state
            self.schedule_state_path = schedule_state_path
            self.s3_sync_every = max(0, int(s3_sync_every))
            self._last_s3_sync_step = saved_model_timesteps

        def _init_callback(self):
            os.makedirs(self.save_path, exist_ok=True)

        def _on_step(self):
            if stop_reason:
                return False
            if self.n_calls % self.save_freq == 0:
                self.model.save(os.path.join(self.save_path, MODEL_BASENAME))
                self.training_env.save(VEC_NORM_PATH)
                save_schedule_state(
                    os.path.join(self.save_path, self.schedule_state_path),
                    self.schedule_state,
                    self.num_timesteps,
                )
                if self.verbose > 0:
                    mean_reward = (np.mean([ep_info["r"] for ep_info in self.model.ep_info_buffer])
                                   if len(self.model.ep_info_buffer) > 0 else float("nan"))
                    print(f"Saved latest checkpoint at step {self.num_timesteps}, mean training reward {mean_reward:.2f}")
                if (cloud_config.s3_bucket
                        and self.s3_sync_every > 0
                        and self.num_timesteps - self._last_s3_sync_step >= self.s3_sync_every):
                    sync_latest_checkpoint(
                        cloud_config,
                        MODEL_BASENAME,
                        (MODEL_PATH, VEC_NORM_PATH, SCHEDULE_STATE_PATH, PATHS.best_eval),
                    )
                    self._last_s3_sync_step = self.num_timesteps
            return True

    class EvaluationCallback(BaseCallback):
        """Decides the best checkpoint by playing it.

        Every eval_every steps the current policy plays eval_episodes games in its own session - shaping
        off, the same fixed opponents every time (evaluation_opponents), deterministic masked actions -
        and is judged by its real final score against the best other player. It becomes {bot}_best.zip
        only if that beats the recorded best. The raw training reward used to decide this, and it is not
        comparable across curriculum stages: an early easy-curriculum peak could hold the slot for good.
        """

        def __init__(self, eval_every, episodes, port, excluded=(), verbose=1):
            super().__init__(verbose)
            self.eval_every = eval_every
            self.episodes = episodes
            self.port = port
            self.opponents = evaluation_opponents(MODEL_BASENAME, exclude=excluded)
            self.record = load_eval_record(PATHS.best_eval)
            self._env = None
            self._last_eval = None

        def _env_for_evaluation(self):
            if self._env is None:
                # Six players, always: the suite stays comparable from one evaluation to the next.
                self._env = ImperialEnv(port=self.port, bot_type=MODEL_BASENAME, opponents=list(self.opponents),
                                        gamma=GAMMA, player_count_weights=SIX_PLAYERS)
                self._env.set_curriculum(0.0, 0.0, list(self.opponents))
            return self._env

        def _play(self, policy, timesteps, save_game=True):
            env = self._env_for_evaluation()
            results = []
            for episode in range(self.episodes):
                if stop_reason:
                    print(f"[eval] Interrupted by {stop_reason[0]} after {episode}/{self.episodes} games; aborting eval to save and exit.")
                    return None
                # The last game comes back whole and replaces {bot}_eval_game.json: import it in the game
                # (Import) to watch how the model plays.
                last = save_game and episode == self.episodes - 1
                obs, info = env.reset(options={"record_game": last})
                done = False
                while not done:
                    if stop_reason:
                        print(f"[eval] Interrupted by {stop_reason[0]} mid-game ({episode + 1}/{self.episodes}); aborting eval to save and exit.")
                        return None
                    action, _ = policy.predict(obs, action_masks=env.action_masks(), deterministic=True)
                    obs, _, done, _, info = env.step(int(action))
                if "final_margin" in info:
                    results.append((info["final_margin"], info["won"]))
                if last:
                    if "game_export" in info:
                        save_game_export(PATHS.eval_game, info["game_export"])
                        print(f"[eval] saved the last game to {PATHS.eval_game} "
                              f"(margin {info.get('final_margin', float('nan')):+.0f})")
                    else:
                        print("[eval] the training server sent no game to save - restart it to get "
                              f"{PATHS.eval_game}")
            if not results:
                raise RuntimeError("Evaluation games finished without a final result - is the training server "
                                   "older than the finalMargin field in StepResponse?")
            return summarize(results, timesteps, self.opponents)

        def _on_training_start(self) -> None:
            # On the interval, not counted from the restart: restarting used to push the next evaluation
            # a whole interval away.
            self._last_eval = last_evaluation_mark(self.num_timesteps, self.eval_every)
            # The best checkpoint plays a fresh set of games on every start. Never measured (saved under
            # the old raw-reward rule, or against other opponents), that is its record; otherwise it is
            # pooled with the record, so a lucky score is diluted rather than the bar for good.
            if self.eval_every > 0 and os.path.exists(PATHS.best_model + ".zip"):
                print(f"[eval] re-measuring {PATHS.best_model}.zip against {', '.join(self.opponents)}...")
                existing = MaskablePPO.load(PATHS.best_model, device=resolved_device)
                fresh = self._play(existing, existing.num_timesteps, save_game=False)
                if fresh is None:
                    return
                comparable = self.record is not None and list(self.record.opponents) == list(self.opponents)
                if comparable:
                    print(f"[eval] fresh games: mean margin {fresh.mean_margin:+.2f}, won {fresh.win_rate:.0%}")
                self.record = combine(self.record, fresh) if comparable else fresh
                save_eval_record(PATHS.best_eval, self.record)
                print(f"[eval] existing best: mean margin {self.record.mean_margin:+.2f}, "
                      f"won {self.record.win_rate:.0%} of {self.record.episodes}")

        def _on_step(self) -> bool:
            if stop_reason:
                return False
            if self.eval_every <= 0 or self.num_timesteps - self._last_eval < self.eval_every:
                return True
            self._last_eval = self.num_timesteps

            result = self._play(self.model, self.num_timesteps)
            if result is None:
                return False
            self.logger.record("eval/mean_margin", result.mean_margin)
            self.logger.record("eval/win_rate", result.win_rate)
            if is_better(result, self.record) and self.record is not None:
                # Confirm before crowning: a fluke 40 games usually falls back once 40 more are added.
                print(f"[eval] step {self.num_timesteps:,}: mean margin {result.mean_margin:+.2f} beats "
                      f"{self.record.mean_margin:+.2f} - playing {self.episodes} more games to confirm...")
                confirm = self._play(self.model, self.num_timesteps, save_game=False)
                if confirm is None:
                    return False
                result = combine(result, confirm)
                if not is_better(result, self.record):
                    print(f"[eval] did not hold up: mean margin {result.mean_margin:+.2f} over "
                          f"{result.episodes} games (best {self.record.mean_margin:+.2f})")
                    return True
            if is_better(result, self.record):
                previous_margin = self.record.mean_margin if self.record is not None else None
                self.record = result
                self.model.save(PATHS.best_model)
                self.training_env.save(PATHS.best_vec_normalize)
                save_eval_record(PATHS.best_eval, result)
                print(f"*** [eval] new best at step {self.num_timesteps:,}: mean margin {result.mean_margin:+.2f}, "
                      f"won {result.win_rate:.0%} of {result.episodes} against {', '.join(self.opponents)} ***")
                if cloud_config.enabled:
                    sync_best_checkpoint(
                        cloud_config,
                        MODEL_BASENAME,
                        PATHS,
                        result,
                        previous_margin,
                        elapsed_minutes=(time.monotonic() - train_start_monotonic) / 60.0,
                    )
            else:
                print(f"[eval] step {self.num_timesteps:,}: mean margin {result.mean_margin:+.2f} "
                      f"(best {self.record.mean_margin:+.2f}), won {result.win_rate:.0%}")
            return True

        def _on_training_end(self) -> None:
            if self._env is not None:
                self._env.close()

    print("Starting Training...")
    # Train for a larger number of timesteps.
    # It will automatically save every 5,000 steps to the current directory
    # Ordinary process restarts continue the persisted phase. Use --restart-schedules only when a new
    # 20M-step fine-tuning phase (and the corresponding jump back to the initial values) is intentional.
    schedule_callback = HyperparameterScheduleCallback(
        schedule_state=schedule_state,
        initial_learning_rate=INITIAL_LEARNING_RATE,
        final_learning_rate=FINAL_LEARNING_RATE,
        initial_ent_coef=INITIAL_ENT_COEF,
        final_ent_coef=FINAL_ENT_COEF,
    )
    save_callback = SaveOnStepCallback(
        save_freq=5000,
        save_path="./",
        schedule_state=schedule_state,
        schedule_state_path=SCHEDULE_STATE_PATH,
        s3_sync_every=args.s3_latest_sync_every,
    )
    if args.reset and os.path.exists(PATHS.best_eval):
        os.remove(PATHS.best_eval)
        print("Resetting the best-checkpoint record...")
    evaluation_callback = EvaluationCallback(
        eval_every=args.eval_every,
        episodes=args.eval_episodes,
        port=args.port,
        excluded=excluded_opponents,
    )
    curriculum_callback = CurriculumCallback(
        total_timesteps=CURRICULUM_TIMESTEPS,
        opponent_curriculum=opponent_curriculum,
        fixed_opponents=fixed_opponents,
        heuristic_table_prob=args.heuristic_table_prob,
    )

    # Apply the schedule before checkpointing so the model value and sidecar describe the same step.
    callback = CallbackList([schedule_callback, curriculum_callback, save_callback, evaluation_callback])

    try:
        model.learn(total_timesteps=TOTAL_TIMESTEPS, reset_num_timesteps=False, callback=callback, tb_log_name=args.bot_type)
    finally:
        print("Saving Final Model and VecNormalize statistics...")
        model.save(MODEL_BASENAME)
        vec_env.save(VEC_NORM_PATH)
        save_schedule_state(SCHEDULE_STATE_PATH, schedule_state, model.num_timesteps)
        if cloud_config.s3_bucket:
            sync_latest_checkpoint(
                cloud_config,
                MODEL_BASENAME,
                (MODEL_PATH, VEC_NORM_PATH, SCHEDULE_STATE_PATH, PATHS.best_eval),
            )
    print("Training Complete!" if not stop_reason else f"Training stopped cleanly ({stop_reason[0]}).")
