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
        self.assertNotIn("<table", by_recipient["admin@example.com"])

    @patch.object(fn, "send_email", return_value=True)
    def test_game_finished_renders_escaped_standings_summary_table(self, mock_send) -> None:
        payload = {
            "GameName": "Match Table",
            "WinnerName": "Alice",
            "WinnerVP": 124,
            "WinnerEmail": "alice@example.com",
            "TurnsTaken": 79,
            "HostName": "Alice",
            "PlayerCount": 2,
            "PlayerNames": ["Alice", "<Bob>"],
            "Summary": "Ended by Russia reaching 25 Power",
            "Standings": [
                {"Rank": 1, "PlayerName": "Alice", "Cash": 7, "BondValue": 117, "TotalVP": 124},
                {"Rank": 2, "PlayerName": "<Bob>", "Cash": 23, "BondValue": 54, "TotalVP": 77},
            ],
            "PlayerEmails": ["alice@example.com"],
        }
        res = fn.lambda_handler(_make_event("/api/GameFinished", payload), None)

        self.assertEqual(res["statusCode"], 200)
        html_body = mock_send.call_args_list[0].args[2]
        self.assertIn("Final Standings", html_body)
        self.assertIn("<table", html_body)
        self.assertIn("Bond Value", html_body)
        self.assertIn("Total VP", html_body)
        self.assertIn("&#x1F451; #1", html_body)
        self.assertIn("7&nbsp;M", html_body)
        self.assertIn("117&nbsp;VP", html_body)
        self.assertIn("&lt;Bob&gt;", html_body)
        self.assertNotIn("<Bob>", html_body)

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

    @patch.object(fn, "send_email", return_value=True)
    def test_new_best_model_sends_metrics_delta_and_escapes_html(self, mock_send) -> None:
        payload = {
            "BotType": "RL-8",
            "Timesteps": 1_200_000,
            "MeanMargin": 12.5,
            "PreviousMeanMargin": -3.25,
            "WinRate": 0.425,
            "Episodes": 80,
            "Opponents": ["RL-6", "Default"],
            "S3Prefix": "s3://imperial2030-rl-training/models/RL-8/best/",
            "OnnxExported": True,
            "InstanceType": "c7g.4xlarge <spot>",
            "ElapsedMinutes": 47.3,
        }
        res = fn.lambda_handler(_make_event("/api/NewBestModel", payload), None)

        self.assertEqual(res["statusCode"], 200)
        mock_send.assert_called_once()
        to_addr, subject, html_body = mock_send.call_args.args
        self.assertEqual(to_addr, "admin@example.com")
        self.assertIn("RL-8", subject)
        self.assertIn("+12.50", subject)
        self.assertIn("42.5%", subject)
        self.assertIn("1,200,000", subject)
        self.assertIn("delta +15.75", html_body)
        self.assertIn("s3://imperial2030-rl-training/models/RL-8/best/", html_body)
        self.assertIn("c7g.4xlarge &lt;spot&gt;", html_body)
        self.assertIn("Yes", html_body)

    @patch.object(fn, "send_email", return_value=True)
    def test_training_status_sends_escaped_log_tail(self, mock_send) -> None:
        payload = {
            "BotType": "RL-8",
            "Status": "Interrupted",
            "Reason": "Spot 2-minute notice",
            "Timesteps": 5_400_000,
            "BestMeanMargin": 18.25,
            "S3Prefix": "s3://bucket/models/RL-8/",
            "InstanceType": "c7g.4xlarge",
            "ElapsedMinutes": 182.5,
            "LogTail": "line1\n<script>bad</script>",
        }
        res = fn.lambda_handler(_make_event("/api/TrainingStatus", payload), None)

        self.assertEqual(res["statusCode"], 200)
        mock_send.assert_called_once()
        to_addr, subject, html_body = mock_send.call_args.args
        self.assertEqual(to_addr, "admin@example.com")
        self.assertIn("RL-8 training Interrupted", subject)
        self.assertIn("Spot 2-minute notice", html_body)
        self.assertIn("&lt;script&gt;bad&lt;/script&gt;", html_body)
        self.assertNotIn("<script>", html_body)

    @patch.object(fn, "send_email", return_value=True)
    def test_password_reset_sends_escaped_link_and_username(self, mock_send) -> None:
        payload = {
            "ToEmail": "player@example.com",
            "UserName": "<b>Alice</b>",
            "ResetUrl": "https://dgh6mkpmz81a1.cloudfront.net/reset-password?userId=1&token=abc",
        }
        res = fn.lambda_handler(_make_event("/api/PasswordReset", payload), None)

        self.assertEqual(res["statusCode"], 200)
        mock_send.assert_called_once()
        to_addr, subject, html_body = mock_send.call_args.args
        self.assertEqual(to_addr, "player@example.com")
        self.assertIn("Password Reset", subject)
        self.assertIn("&lt;b&gt;Alice&lt;/b&gt;", html_body)
        self.assertNotIn("<b>Alice</b>", html_body)
        self.assertIn("https://dgh6mkpmz81a1.cloudfront.net/reset-password?userId=1&amp;token=abc", html_body)

    @patch.object(fn, "send_email", return_value=True)
    def test_password_reset_rejects_missing_fields_and_non_http_url(self, mock_send) -> None:
        res_missing = fn.lambda_handler(_make_event("/api/PasswordReset", {"ToEmail": "a@b.com"}), None)
        res_js = fn.lambda_handler(
            _make_event("/api/PasswordReset", {"ToEmail": "a@b.com", "ResetUrl": "javascript:alert(1)"}),
            None,
        )
        self.assertEqual(res_missing["statusCode"], 400)
        self.assertEqual(res_js["statusCode"], 400)
        mock_send.assert_not_called()

    @patch.object(fn, "send_email", return_value=False)
    def test_password_reset_returns_502_when_smtp_fails(self, mock_send) -> None:
        payload = {
            "ToEmail": "player@example.com",
            "UserName": "Alice",
            "ResetUrl": "https://example.com/reset-password?userId=1&token=abc",
        }
        res = fn.lambda_handler(_make_event("/api/PasswordReset", payload), None)
        self.assertEqual(res["statusCode"], 502)


if __name__ == "__main__":
    unittest.main()
