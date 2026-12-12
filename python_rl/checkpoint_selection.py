"""Which checkpoint counts as the best one, and where a bot's training files live.

The best checkpoint used to be whichever had the highest raw training reward. That reward is shaped,
and both the shaping and the opponents change as the curriculum moves on, so a number from the easy
early curriculum is not comparable with one from the hard late one: the first peak could hold the
"best" slot for the rest of the run. Now a checkpoint is judged by playing evaluation games - shaping
off, the same fixed opponents every time, the real final score - and kept only if it plays better.

Every file is also named after the bot. vec_normalize.pkl and friends used to be shared by every
--bot-type, so training one bot overwrote another's.
"""

from __future__ import annotations

import json
import os
from dataclasses import asdict, dataclass

from opponent_curriculum import previous_rl_opponents

# The strongest heuristic. With the earlier RL generations it makes a suite that only gets harder as
# generations are added, and never includes the bot being trained.
_HEURISTIC_ANCHOR = "Default"
_FIRST_GENERATION_SUITE = ("Default", "Aggressive", "Greedy")


@dataclass(frozen=True)
class CheckpointPaths:
    folder: str
    model_basename: str

    @property
    def vec_normalize(self) -> str:
        return os.path.join(self.folder, f"{self.model_basename}_vec_normalize.pkl")

    @property
    def best_vec_normalize(self) -> str:
        return os.path.join(self.folder, f"{self.model_basename}_vec_normalize_best.pkl")

    @property
    def best_eval(self) -> str:
        return os.path.join(self.folder, f"{self.model_basename}_best_eval.json")

    @property
    def eval_game(self) -> str:
        """The last game of the latest evaluation, in the format the game's Import reads."""
        return os.path.join(self.folder, f"{self.model_basename}_eval_game.json")

    @property
    def best_model(self) -> str:
        """Without .zip, as SB3's save/load take it."""
        return os.path.join(self.folder, f"{self.model_basename}_best")

    def vec_normalize_to_load(self) -> str | None:
        """The bot's own statistics, or the shared pre-rename file a run started before the rename left
        behind - resuming that run must not silently start from fresh reward statistics."""
        for candidate in (self.vec_normalize, os.path.join(self.folder, "vec_normalize.pkl")):
            if os.path.exists(candidate):
                return candidate
        return None


def checkpoint_paths(model_basename: str, folder: str = ".") -> CheckpointPaths:
    return CheckpointPaths(folder, model_basename)


@dataclass(frozen=True)
class EvalRecord:
    mean_margin: float      # agent's real final score minus the best other player's, averaged
    win_rate: float         # share of games won under the rulebook's ranking
    episodes: int
    timesteps: int          # training step of the checkpoint that was measured
    opponents: list         # the suite it was measured against


def evaluation_opponents(bot_type: str, exclude: tuple[str, ...] | list[str] = ()) -> tuple[str, ...]:
    """The fixed suite a bot is measured against: every earlier RL generation and the Default bot."""
    earlier = previous_rl_opponents(bot_type, exclude=exclude)
    return earlier + (_HEURISTIC_ANCHOR,) if earlier else _FIRST_GENERATION_SUITE


def summarize(results, timesteps: int, opponents) -> EvalRecord:
    """results: (final margin, won) per finished evaluation game."""
    results = list(results)
    if not results:
        raise ValueError("no finished evaluation games to summarize")
    margins = [float(margin) for margin, _ in results]
    wins = [bool(won) for _, won in results]
    return EvalRecord(
        mean_margin=sum(margins) / len(margins),
        win_rate=sum(wins) / len(wins),
        episodes=len(results),
        timesteps=int(timesteps),
        opponents=list(opponents),
    )


def is_better(candidate: EvalRecord, incumbent: EvalRecord | None) -> bool:
    """A higher mean margin against the same suite. A record against a different suite says nothing
    about this one, so it is replaced rather than compared."""
    if incumbent is None or list(incumbent.opponents) != list(candidate.opponents):
        return True
    return candidate.mean_margin > incumbent.mean_margin


def combine(first: EvalRecord, second: EvalRecord) -> EvalRecord:
    """Two measurements of the same checkpoint as one, weighted by games played. 40 games swing about
    +-8 margin by luck alone; pooling them is how a lucky score stops being the bar for good."""
    if list(first.opponents) != list(second.opponents):
        raise ValueError("measurements against different opponents do not pool")
    episodes = first.episodes + second.episodes
    return EvalRecord(
        mean_margin=(first.mean_margin * first.episodes + second.mean_margin * second.episodes) / episodes,
        win_rate=(first.win_rate * first.episodes + second.win_rate * second.episodes) / episodes,
        episodes=episodes,
        timesteps=first.timesteps,
        opponents=list(first.opponents),
    )


def save_eval_record(path: str, record: EvalRecord) -> None:
    with open(path, "w", encoding="utf-8") as f:
        json.dump(asdict(record), f, indent=2)


def last_evaluation_mark(timesteps: int, eval_every: int) -> int:
    """Where the evaluation interval last ticked, so a restart does not restart the countdown."""
    return timesteps if eval_every <= 0 else (timesteps // eval_every) * eval_every


def save_game_export(path: str, export_json: str) -> None:
    """Replaces the previous game. Written to a temporary file first, so a run stopped mid-write
    leaves the old game, not half of the new one."""
    temporary = path + ".tmp"
    with open(temporary, "w", encoding="utf-8") as f:
        f.write(export_json)
    os.replace(temporary, path)


def load_eval_record(path: str) -> EvalRecord | None:
    if not os.path.exists(path):
        return None
    with open(path, "r", encoding="utf-8") as f:
        return EvalRecord(**json.load(f))
