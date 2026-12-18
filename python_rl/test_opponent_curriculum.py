import random
import unittest

from opponent_curriculum import (
    DEFAULT_HEURISTIC_TABLE_PROBABILITY,
    OpponentCurriculum,
    choose_episode_opponents,
    previous_rl_opponents,
)


class OpponentCurriculumTests(unittest.TestCase):
    def test_rl4_adds_only_earlier_rl_generations(self):
        curriculum = OpponentCurriculum("RL-4")

        self.assertEqual(("RL-2", "RL-3"), previous_rl_opponents("RL-4"))
        self.assertNotIn("RL-4", curriculum.opponents_at(1.0))
        self.assertEqual(
            ("Random", "Default", "Friendly", "Aggressive", "Greedy", "RL-2", "RL-3"),
            curriculum.opponents_at(1.0),
        )

    def test_heuristic_opponents_are_added_from_simple_to_advanced(self):
        curriculum = OpponentCurriculum("RL-4")

        self.assertEqual(("Random", "Default"), curriculum.opponents_at(0.0))
        self.assertEqual(("Random", "Default", "Friendly"), curriculum.opponents_at(0.20))
        self.assertEqual(
            ("Random", "Default", "Friendly", "Aggressive"),
            curriculum.opponents_at(0.40),
        )
        self.assertEqual(
            ("Random", "Default", "Friendly", "Aggressive", "Greedy"),
            curriculum.opponents_at(0.60),
        )

    def test_previous_rl_generations_are_introduced_one_at_a_time(self):
        curriculum = OpponentCurriculum("RL-4")

        self.assertEqual(
            ("Random", "Default", "Friendly", "Aggressive", "Greedy"),
            curriculum.opponents_at(0.74),
        )
        self.assertEqual("RL-2", curriculum.opponents_at(0.75)[-1])
        self.assertEqual("RL-3", curriculum.opponents_at(0.90)[-1])

    def test_each_target_excludes_itself_and_future_generations(self):
        self.assertEqual((), previous_rl_opponents("RL"))
        self.assertEqual((), previous_rl_opponents("RL-2"))
        self.assertEqual(("RL-2",), previous_rl_opponents("rl-3"))
        self.assertEqual((), previous_rl_opponents("CustomBot"))

    def test_retired_generations_are_skipped_by_default_for_later_generations(self):
        self.assertEqual(("RL-2", "RL-3", "RL-4", "RL-5", "RL-6"), previous_rl_opponents("RL-8"))
        self.assertEqual(("RL-2", "RL-3", "RL-4", "RL-5", "RL-6", "RL-8"), previous_rl_opponents("RL-9"))

    def test_progress_is_clamped(self):
        curriculum = OpponentCurriculum("RL-2")

        self.assertEqual(curriculum.opponents_at(0.0), curriculum.opponents_at(-1.0))
        self.assertEqual(curriculum.opponents_at(1.0), curriculum.opponents_at(2.0))



class SeatWeightTests(unittest.TestCase):
    """Late in training the strongest earlier generations take most opponent seats."""

    def test_the_newest_generations_take_most_seats_once_all_have_joined(self):
        seats = OpponentCurriculum("RL-6").seats_at(1.0)
        share = {bot: seats.count(bot) / len(seats) for bot in set(seats)}
        self.assertGreater(share["RL-5"], share["RL-4"])
        self.assertGreater(share["RL-4"], share["RL-3"])
        self.assertGreater(share["RL-3"], share["RL-2"])
        self.assertGreater(share["RL-5"] + share["RL-4"], 0.5)
        self.assertEqual(share["Random"], share["Default"])  # heuristics keep equal seats

    def test_seats_cover_exactly_the_pool_at_every_stage(self):
        curriculum = OpponentCurriculum("RL-6")
        for step in range(0, 101):
            progress = step / 100
            self.assertEqual(set(curriculum.opponents_at(progress)), set(curriculum.seats_at(progress)))

    def test_heuristic_stages_are_unweighted(self):
        curriculum = OpponentCurriculum("RL-6")
        self.assertEqual(curriculum.opponents_at(0.6), curriculum.seats_at(0.6))


class HeuristicTableTests(unittest.TestCase):
    """Once RL bots join, some whole episodes are sampled as all-heuristic tables."""

    def test_empty_before_rl_opponents_join_and_for_original_rl(self):
        rl6 = OpponentCurriculum("RL-6")
        self.assertEqual((), rl6.heuristic_seats_at(0.0))
        self.assertEqual((), rl6.heuristic_seats_at(0.74))
        self.assertEqual((), OpponentCurriculum("RL").heuristic_seats_at(1.0))

    def test_contains_only_heuristics_with_extra_default_weight_after_rl_joins(self):
        rl6 = OpponentCurriculum("RL-6")
        seats = rl6.heuristic_seats_at(1.0)
        self.assertEqual({"Random", "Default", "Friendly", "Aggressive", "Greedy"}, set(seats))
        self.assertGreater(seats.count("Default"), seats.count("Random"))
        for rl_bot in previous_rl_opponents("RL-6"):
            self.assertNotIn(rl_bot, seats)

    def test_choose_episode_opponents_samples_heuristic_tables_at_configured_rate(self):
        rl6 = OpponentCurriculum("RL-6")
        primary = rl6.seats_at(1.0)
        heuristic = rl6.heuristic_seats_at(1.0)
        rng = random.Random(42)
        picks = [
            choose_episode_opponents(rng, primary, heuristic, DEFAULT_HEURISTIC_TABLE_PROBABILITY)
            for _ in range(4000)
        ]
        heuristic_rate = sum(1 for p in picks if p == list(heuristic)) / len(picks)
        self.assertAlmostEqual(DEFAULT_HEURISTIC_TABLE_PROBABILITY, heuristic_rate, delta=0.02)
        self.assertTrue(all(p == list(primary) or p == list(heuristic) for p in picks))

    def test_choose_episode_opponents_respects_disabled_prob_and_validates_bounds(self):
        rng = random.Random(7)
        self.assertEqual(["RL-5"], choose_episode_opponents(rng, ["RL-5"], ["Default"], 0.0))
        self.assertEqual(["RL-5"], choose_episode_opponents(rng, ["RL-5"], (), 0.5))
        for bad in (-0.1, 1.1):
            with self.assertRaises(ValueError):
                choose_episode_opponents(rng, ["RL-5"], ["Default"], bad)


if __name__ == "__main__":
    unittest.main()
