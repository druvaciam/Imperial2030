import tempfile
import unittest
from pathlib import Path

from checkpoint_selection import (
    EvalRecord,
    checkpoint_paths,
    combine,
    evaluation_opponents,
    is_better,
    last_evaluation_mark,
    load_eval_record,
    save_eval_record,
    summarize,
)


class CheckpointPathTests(unittest.TestCase):
    def test_every_file_is_named_after_the_bot_so_two_bots_never_share_one(self):
        rl5 = checkpoint_paths("RL-5")
        rl6 = checkpoint_paths("RL-6")
        for field in ("vec_normalize", "best_vec_normalize", "best_eval"):
            self.assertNotEqual(getattr(rl5, field), getattr(rl6, field))
            self.assertIn("RL-5", getattr(rl5, field))

    def test_a_run_started_before_the_rename_still_finds_its_statistics(self):
        with tempfile.TemporaryDirectory() as folder:
            legacy = Path(folder, "vec_normalize.pkl")
            legacy.write_text("legacy")
            paths = checkpoint_paths("RL-5", folder)
            self.assertEqual(str(legacy), paths.vec_normalize_to_load())

    def test_the_named_file_wins_once_it_exists(self):
        with tempfile.TemporaryDirectory() as folder:
            Path(folder, "vec_normalize.pkl").write_text("legacy")
            paths = checkpoint_paths("RL-5", folder)
            Path(paths.vec_normalize).write_text("scoped")
            self.assertEqual(paths.vec_normalize, paths.vec_normalize_to_load())

    def test_nothing_to_load_when_neither_exists(self):
        with tempfile.TemporaryDirectory() as folder:
            self.assertIsNone(checkpoint_paths("RL-5", folder).vec_normalize_to_load())


class BestSelectionTests(unittest.TestCase):
    """The best checkpoint is the one that plays best, measured the same way every time - not the one
    whose shaped training reward was highest, which changes meaning as the curriculum moves on."""

    suite = ("RL", "RL-2", "Default")

    def record(self, margin, win_rate=0.5, opponents=None):
        return EvalRecord(mean_margin=margin, win_rate=win_rate, episodes=20, timesteps=1,
                          opponents=list(opponents or self.suite))

    def test_a_higher_mean_margin_on_the_same_suite_is_better(self):
        self.assertTrue(is_better(self.record(5.0), self.record(2.0)))
        self.assertFalse(is_better(self.record(2.0), self.record(5.0)))

    def test_anything_beats_no_record(self):
        self.assertTrue(is_better(self.record(-40.0), None))

    def test_a_record_against_different_opponents_is_not_comparable(self):
        older = self.record(30.0, opponents=("Random",))
        self.assertTrue(is_better(self.record(1.0), older))

    def test_summarize_turns_finished_games_into_one_record(self):
        record = summarize([(10.0, True), (-4.0, False), (6.0, True), (0.0, False)], timesteps=7, opponents=self.suite)
        self.assertAlmostEqual(3.0, record.mean_margin)
        self.assertAlmostEqual(0.5, record.win_rate)
        self.assertEqual(4, record.episodes)

    def test_a_record_survives_a_restart(self):
        with tempfile.TemporaryDirectory() as folder:
            path = str(Path(folder, "RL-5_best_eval.json"))
            save_eval_record(path, self.record(12.5, 0.6))
            self.assertEqual(self.record(12.5, 0.6), load_eval_record(path))
            self.assertIsNone(load_eval_record(str(Path(folder, "missing.json"))))

    def test_two_measurements_of_one_model_pool_into_one_by_games_played(self):
        lucky = EvalRecord(mean_margin=-42.0, win_rate=0.125, episodes=40, timesteps=7, opponents=list(self.suite))
        fresh = EvalRecord(mean_margin=-60.0, win_rate=0.05, episodes=40, timesteps=99, opponents=list(self.suite))
        pooled = combine(lucky, fresh)
        self.assertAlmostEqual(-51.0, pooled.mean_margin)
        self.assertAlmostEqual(0.0875, pooled.win_rate)
        self.assertEqual(80, pooled.episodes)
        self.assertEqual(7, pooled.timesteps)  # still the same checkpoint

        longer = combine(pooled, fresh)  # 80 games weigh twice as much as 40
        self.assertAlmostEqual(-54.0, longer.mean_margin)
        self.assertEqual(120, longer.episodes)

    def test_measurements_against_different_opponents_do_not_pool(self):
        with self.assertRaises(ValueError):
            combine(self.record(1.0), self.record(2.0, opponents=("Random",)))


class EvaluationOpponentTests(unittest.TestCase):
    def test_a_later_generation_is_measured_against_every_earlier_one_and_the_default_bot(self):
        self.assertEqual(("RL-2", "RL-3", "RL-4", "Default"), evaluation_opponents("RL-5"))

    def test_the_earliest_active_generation_is_measured_against_the_heuristics(self):
        suite = evaluation_opponents("RL-2")
        self.assertIn("Default", suite)
        self.assertNotIn("RL-2", suite)



class EvaluationScheduleTests(unittest.TestCase):
    def test_a_restart_keeps_the_evaluation_on_its_interval(self):
        # Restarted at 4,488,192: the next evaluation is at 4.5M, not 1M steps after the restart.
        self.assertEqual(4_400_000, last_evaluation_mark(4_488_192, 100_000))
        self.assertEqual(4_000_000, last_evaluation_mark(4_488_192, 1_000_000))

    def test_disabled_evaluation_has_no_interval(self):
        self.assertEqual(123, last_evaluation_mark(123, 0))



if __name__ == "__main__":
    unittest.main()
