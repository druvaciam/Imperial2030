import json
import os
import unittest
from unittest.mock import patch

import lambda_function as fn


def _make_event(
    path: str,
    body: dict | str | None,
    api_key: str | None = "secret-key",
    method: str = "POST",
) -> dict:
    headers = {}
    if api_key is not None:
        headers["x-functions-key"] = api_key
    return {
        "rawPath": path,
        "headers": headers,
        "requestContext": {"http": {"method": method, "path": path}},
        "body": json.dumps(body) if isinstance(body, dict) else body,
        "isBase64Encoded": False,
    }


class TestNotificationsLambda(unittest.TestCase):
    def setUp(self) -> None:
        self.env_patcher = patch.dict(
            os.environ,
            {
                "NOTIFICATION_API_KEY": "secret-key",
                "ADMIN_EMAIL": "admin@example.com",
                "SMTP_HOST": "smtp.example.com",
                "SMTP_PORT": "587",
                "SMTP_USERNAME": "bot@example.com",
                "SMTP_PASSWORD": "app-password",
                "SMTP_FROM": "notifications@imperial2030.com",
            },
            clear=False,
        )
        self.env_patcher.start()

    def tearDown(self) -> None:
        self.env_patcher.stop()

    def test_rejects_missing_or_wrong_api_key(self) -> None:
        res_missing = fn.lambda_handler(_make_event("/api/GameStarted", {}, api_key=None), None)
        res_wrong = fn.lambda_handler(_make_event("/api/GameStarted", {}, api_key="wrong"), None)
        self.assertEqual(res_missing["statusCode"], 401)
        self.assertEqual(res_wrong["statusCode"], 401)

    def test_fails_closed_when_server_api_key_unset(self) -> None:
        with patch.dict(os.environ, {"NOTIFICATION_API_KEY": ""}):
            res = fn.lambda_handler(_make_event("/api/GameStarted", {}, api_key=""), None)
            self.assertEqual(res["statusCode"], 401)

    def test_returns_404_for_unknown_route(self) -> None:
        res = fn.lambda_handler(_make_event("/api/Unknown", {"GameName": "Test"}), None)
        self.assertEqual(res["statusCode"], 404)

    def test_returns_400_for_invalid_json(self) -> None:
        res = fn.lambda_handler(_make_event("/api/GameStarted", "{not-json"), None)
        self.assertEqual(res["statusCode"], 400)

    @patch.object(fn, "send_email", return_value=True)
    def test_game_started_html_escapes_body_and_keeps_plain_subject(self, mock_send) -> None:
        payload = {
            "GameName": '<a href="https://evil">Click</a>',
            "HostName": "<script>alert(1)</script>",
            "PlayerCount": 2,
            "PlayerNames": ["<b>Alice</b>", "Bot RL-6"],
            "VariantBonusOnlyForTaxIncreases": True,
            "StartedDate": "2026-12-09T00:30:00Z",
        }
        res = fn.lambda_handler(_make_event("/api/GameStarted", payload), None)

        self.assertEqual(res["statusCode"], 200)
        mock_send.assert_called_once()
        to_addr, subject, html_body = mock_send.call_args.args
        self.assertEqual(to_addr, "admin@example.com")
        self.assertIn('<a href="https://evil">Click</a>', subject)
        self.assertNotIn("<script>", html_body)
        self.assertIn("&lt;a href=&quot;https://evil&quot;&gt;Click&lt;/a&gt;", html_body)
        self.assertIn("&lt;b&gt;Alice&lt;/b&gt;, Bot RL-6", html_body)
        self.assertIn("Checked", html_body)

    @patch.object(fn, "send_email", return_value=True)
    def test_game_finished_sends_winner_player_and_deduplicated_admin_emails(self, mock_send) -> None:
        payload = {
            "GameName": "Match 1",
            "WinnerName": "Alice",
            "WinnerVP": 148,
            "WinnerEmail": "alice@example.com",
            "TurnsTaken": 80,
            "StartedDate": "2026-12-08T20:00:00Z",
            "FinishedDate": "2026-12-08T22:00:00Z",
            "HostName": "Alice",
            "PlayerCount": 2,
            "PlayerNames": ["Alice", "Bob"],
            "VariantBonusOnlyForTaxIncreases": False,
            "Summary": "Europe reached 25 power",
            "PlayerEmails": ["alice@example.com", "bob@example.com", "ALICE@example.com"],
        }
        res = fn.lambda_handler(_make_event("/api/GameFinished", payload), None)

        self.assertEqual(res["statusCode"], 200)
        self.assertEqual(mock_send.call_count, 3)

        by_recipient = {call.args[0]: call.args[2] for call in mock_send.call_args_list}
        self.assertIn("Congratulations to the Winner: Alice!", by_recipient["alice@example.com"])
        self.assertNotIn("Congratulations to the Winner", by_recipient["bob@example.com"])
        self.assertNotIn("Congratulations to the Winner", by_recipient["admin@example.com"])

    @patch.object(fn, "send_email", return_value=True)
    def test_game_finished_does_not_double_email_admin_when_admin_played(self, mock_send) -> None:
        payload = {
            "GameName": "Match 2",
            "WinnerName": "Admin",
            "WinnerVP": 120,
            "WinnerEmail": "ADMIN@example.com",
            "PlayerEmails": ["admin@example.com"],
        }
        res = fn.lambda_handler(_make_event("/api/GameFinished", payload), None)

        self.assertEqual(res["statusCode"], 200)
        self.assertEqual(mock_send.call_count, 1)


if __name__ == "__main__":
    unittest.main()
