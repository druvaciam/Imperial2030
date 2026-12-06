"""One evaluation game per evaluation is saved as {bot}_eval_game.json, importable into the game."""

import json
import os
import tempfile
import unittest
from unittest import mock

from checkpoint_selection import checkpoint_paths, save_game_export
from imperial_env import DEFAULT_ACTION_SIZE, DEFAULT_STATE_SIZE, ImperialEnv


class _FakeServer:
    """Records requests; the game ends on the first step."""

    def __init__(self):
        self.requests = []

    def __call__(self, data):
        self.requests.append(data)
        if data["command"] == "reset":
            return {"sessionId": "s", "state": [0.0] * DEFAULT_STATE_SIZE, "actionMask": [True] * DEFAULT_ACTION_SIZE}
        recorded = self.requests[0].get("recordGame", False)
        response = {"state": [0.0] * DEFAULT_STATE_SIZE, "reward": 1.0, "done": True,
                    "actionMask": [False] * DEFAULT_ACTION_SIZE, "finalMargin": 3.0, "won": True}
        if recorded:
            response["gameExport"] = '{"FormatVersion": 1, "Actions": []}'
        return response


def _env(server):
    with mock.patch.object(ImperialEnv, "_connect_socket"):
        env = ImperialEnv(bot_type="RL-6")
    env._request = server
    return env


class RecordedGameTests(unittest.TestCase):
    def test_a_reset_asked_to_record_gets_the_game_back_on_the_last_step(self):
        server = _FakeServer()
        env = _env(server)
        env.reset(options={"record_game": True})
        _, _, done, _, info = env.step(0)
        self.assertTrue(server.requests[0]["recordGame"])
        self.assertTrue(done)
        self.assertEqual('{"FormatVersion": 1, "Actions": []}', info["game_export"])

    def test_an_ordinary_reset_does_not_ask_for_the_game(self):
        server = _FakeServer()
        env = _env(server)
        env.reset()
        _, _, _, _, info = env.step(0)
        self.assertNotIn("recordGame", server.requests[0])
        self.assertNotIn("game_export", info)


class SavedGameFileTests(unittest.TestCase):
    def test_the_file_is_named_after_the_bot(self):
        self.assertTrue(checkpoint_paths("RL-6").eval_game.endswith("RL-6_eval_game.json"))
        self.assertNotEqual(checkpoint_paths("RL-5").eval_game, checkpoint_paths("RL-6").eval_game)

    def test_each_save_replaces_the_previous_game(self):
        with tempfile.TemporaryDirectory() as folder:
            path = checkpoint_paths("RL-6", folder).eval_game
            save_game_export(path, '{"OriginalGameName": "first"}')
            save_game_export(path, '{"OriginalGameName": "second"}')
            with open(path, encoding="utf-8") as f:
                self.assertEqual("second", json.load(f)["OriginalGameName"])
            self.assertEqual(["RL-6_eval_game.json"], os.listdir(folder))


if __name__ == "__main__":
    unittest.main()
