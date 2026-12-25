"""Cumulative opponent progression for Imperial 2030 RL training.

The pool grows monotonically: easy heuristic bots stay present while stronger heuristics and older
RL generations are introduced. The model currently being trained and all future generations are
excluded by construction.
"""

from __future__ import annotations

import re


_HEURISTIC_STAGES = (
    (0.00, ("Random", "Default")),
    (0.20, ("Random", "Default", "Friendly")),
    (0.40, ("Random", "Default", "Friendly", "Aggressive")),
    (0.60, ("Random", "Default", "Friendly", "Aggressive", "Greedy")),
)
_RL_START_PROGRESS = 0.75
_RL_FULL_PROGRESS = 0.90

# Seats per opponent: the server picks each seat uniformly from the list it is sent, so a bot listed
# twice sits twice as often. The newest earlier generations - the strongest sparring partners - get
# most seats; heuristics and the oldest generations stay for variety. With the full RL-6 pool: RL-5
# 32%, RL-4 21%, RL-3 11%, RL and RL-2 5% each, each heuristic 5%.
_NEWEST_RL_SEATS = (6, 4, 2)

# Whole-table heuristic episodes once RL opponents have joined. When seats are sampled independently
# from the RL-heavy pool above (26% heuristics per seat), a 6-player game gets an all-heuristic table
# only (5/19)^5 = 0.13% of the time. Because RL-4/RL-5 hit Investor ~25% of turns while Default hits
# it ~2% of turns, an agent that only sees RL-heavy tables learns to rely on opponents for interest
# cash and starves at low-Investor heuristic/Default tables. Sampling an all-heuristic table for this
# fraction of episodes forces the policy to self-fund Tax/Investor when opponents don't.
DEFAULT_HEURISTIC_TABLE_PROBABILITY = 0.20
_HEURISTIC_TABLE_SEAT_WEIGHTS = {"Default": 2}
# Retired generation numbers with no shipped ONNX model in Server/ (gen 1 = legacy plain "RL", gens 2, 3, 4, 7).
_RETIRED_GENERATIONS = frozenset({1, 2, 3, 4, 7})


def choose_episode_opponents(
    rng,
    primary_seats: tuple[str, ...] | list[str],
    heuristic_seats: tuple[str, ...] | list[str] | None = None,
    heuristic_table_prob: float = 0.0,
) -> list[str]:
    """Choose the opponent seat pool for one episode.

    With probability ``heuristic_table_prob`` (when ``heuristic_seats`` is non-empty), the entire
    table is drawn from ``heuristic_seats`` instead of ``primary_seats``.
    """
    prob = float(heuristic_table_prob)
    if prob < 0.0 or prob > 1.0:
        raise ValueError(f"heuristic_table_prob must be in [0.0, 1.0], got {heuristic_table_prob}")
    if heuristic_seats and prob > 0.0 and rng.random() < prob:
        return list(heuristic_seats)
    return list(primary_seats)


def previous_rl_opponents(bot_type: str, exclude: tuple[str, ...] | list[str] = ()) -> tuple[str, ...]:
    """Return canonical earlier RL generations, never the target or a future model.

    ``RL`` is the original generation. Consequently RL-4 may train against RL, RL-2 and RL-3,
    while the original RL model has no earlier learned opponent. Any names in ``exclude``
    (case-insensitive) are omitted so a generation can skip an unexported predecessor.
    """

    normalized = bot_type.strip().upper()
    if normalized == "RL":
        return ()

    match = re.fullmatch(r"RL-(\d+)", normalized)
    if match is None:
        return ()

    target_generation = int(match.group(1))
    if target_generation < 2:
        return ()

    excluded = {name.strip().upper() for name in exclude if name and name.strip()}
    candidates = tuple(
        ("RL" if generation == 1 else f"RL-{generation}")
        for generation in range(1, target_generation)
        if generation not in _RETIRED_GENERATIONS
    )
    return tuple(bot for bot in candidates if bot.upper() not in excluded)


class OpponentCurriculum:
    """Selects an opponent pool from normalized cumulative training progress."""

    def __init__(self, bot_type: str, exclude: tuple[str, ...] | list[str] = ()):
        stages = list(_HEURISTIC_STAGES)
        pool = list(stages[-1][1])
        earlier_rl = previous_rl_opponents(bot_type, exclude=exclude)

        if len(earlier_rl) == 1:
            rl_thresholds = (_RL_START_PROGRESS,)
        elif len(earlier_rl) > 1:
            step = (_RL_FULL_PROGRESS - _RL_START_PROGRESS) / (len(earlier_rl) - 1)
            rl_thresholds = tuple(
                _RL_START_PROGRESS + index * step for index in range(len(earlier_rl))
            )
        else:
            rl_thresholds = ()

        for threshold, opponent in zip(rl_thresholds, earlier_rl):
            pool.append(opponent)
            stages.append((threshold, tuple(pool)))

        self._stages = tuple(stages)
        newest_first = tuple(reversed(earlier_rl))
        self._seats = {bot: _NEWEST_RL_SEATS[i] if i < len(_NEWEST_RL_SEATS) else 1
                       for i, bot in enumerate(newest_first)}

    def stage_at(self, progress: float) -> tuple[int, tuple[str, ...]]:
        progress = min(1.0, max(0.0, float(progress)))
        selected_index = 0
        selected_pool = self._stages[0][1]

        for index, (threshold, pool) in enumerate(self._stages):
            if progress < threshold:
                break
            selected_index = index
            selected_pool = pool

        return selected_index, selected_pool

    def opponents_at(self, progress: float) -> tuple[str, ...]:
        return self.stage_at(progress)[1]

    def seats_at(self, progress: float) -> tuple[str, ...]:
        """The pool with each bot repeated by its seat weight - what the training server samples from."""
        return tuple(bot for bot in self.opponents_at(progress) for _ in range(self._seats.get(bot, 1)))

    def heuristic_seats_at(self, progress: float) -> tuple[str, ...]:
        """All-heuristic seat pool for occasional low-Investor tables once RL opponents have joined.

        Returns an empty tuple before any RL opponent is in the active pool (so early heuristic-only
        curriculum stages stay unweighted and unchanged). Once RL opponents join, Default gets extra
        weight because it is the primary non-RL benchmark and hits Investor only ~2% of turns.
        """
        active = self.opponents_at(progress)
        all_heuristics = set(_HEURISTIC_STAGES[-1][1])
        if all(bot in all_heuristics for bot in active):
            return ()
        heuristics = tuple(bot for bot in active if bot in all_heuristics)
        return tuple(
            bot for bot in heuristics for _ in range(_HEURISTIC_TABLE_SEAT_WEIGHTS.get(bot, 1))
        )
