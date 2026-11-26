import io
import json
import os
import unittest
from email.message import Message
from unittest.mock import patch
from urllib.error import HTTPError

import integrations


class FakeResponse:
    def __init__(self, payload):
        self._raw = json.dumps(payload).encode("utf-8")

    def read(self):
        return self._raw

    def __enter__(self):
        return self

    def __exit__(self, exc_type, exc, tb):
        return False


class IntegrationsTests(unittest.TestCase):
    def test_import_thread_rejects_invalid_urls(self):
        invalid_urls = [
            None,
            123,
            "http://github.com/org/repo/issues/1",
            "https://example.com/org/repo/issues/1",
            "https://github.com/org/./issues/1",
            "https://github.com/org/../issues/1",
            "https://github.com/org/repo/discussions/1",
            "https://github.com/org/repo/issues/0",
        ]
        for url in invalid_urls:
            with self.subTest(url=url):
                with self.assertRaises(ValueError):
                    integrations.import_thread(url)

    def test_import_thread_pr_filters_reviews_uses_token_and_merged_by(self):
        captured_headers = []
        responses = {
            "https://api.github.com/repos/org/repo/issues/42": {
                "title": "Adoptar UTC",
                "html_url": "https://github.com/org/repo/pull/42",
                "state": "closed",
                "state_reason": None,
                "pull_request": {"url": "https://api.github.com/repos/org/repo/pulls/42"},
                "user": {"login": "author1"},
                "body": "Propuesta inicial",
                "created_at": "2026-01-01T10:00:00Z",
            },
            "https://api.github.com/repos/org/repo/issues/42/comments?per_page=100&page=1": [
                {
                    "user": {"login": "bob"},
                    "body": "Me parece bien.",
                    "html_url": "https://github.com/org/repo/pull/42#issuecomment-1",
                    "created_at": "2026-01-01T11:00:00Z",
                }
            ],
            "https://api.github.com/repos/org/repo/pulls/42/reviews?per_page=100&page=1": [
                {
                    "user": {"login": "pending_user"},
                    "body": "Borrador",
                    "html_url": "https://github.com/org/repo/pull/42#pullrequestreview-1",
                    "state": "PENDING",
                    "submitted_at": "2026-01-01T11:10:00Z",
                },
                {
                    "user": {"login": "diff_commenter"},
                    "body": "   ",
                    "html_url": "https://github.com/org/repo/pull/42#pullrequestreview-2",
                    "state": "COMMENTED",
                    "submitted_at": "2026-01-01T11:20:00Z",
                },
                {
                    "user": {"login": "carol"},
                    "body": "",
                    "html_url": "https://github.com/org/repo/pull/42#pullrequestreview-3",
                    "state": "APPROVED",
                    "submitted_at": "2026-01-01T12:00:00Z",
                },
            ],
            "https://api.github.com/repos/org/repo/pulls/42/comments?per_page=100&page=1": [
                {
                    "user": {"login": "dave"},
                    "body": "Mejor usar timezone.utc aquí.",
                    "html_url": "https://github.com/org/repo/pull/42#discussion_r10",
                    "path": "src/dates.py",
                    "line": 42,
                    "created_at": "2026-01-01T11:30:00Z",
                }
            ],
            "https://api.github.com/repos/org/repo/pulls/42": {
                "merged_at": "2026-01-01T13:00:00Z",
                "merged_by": {"login": "alice"},
            },
        }

        def fake_urlopen(request, timeout=30):
            captured_headers.append(dict(request.header_items()))
            return FakeResponse(responses[request.full_url])

        with patch.dict(os.environ, {"GITHUB_TOKEN": "ghp_secret"}, clear=False):
            with patch.object(integrations, "urlopen", side_effect=fake_urlopen):
                result = integrations.import_thread("https://github.com/org/repo/pull/42")

        self.assertEqual(result["tipo"], "pull_request")
        self.assertEqual(result["state"], "closed")
        self.assertTrue(all(h.get("Authorization") == "Bearer ghp_secret" for h in captured_headers))
        events = [(m["author"], m["event"]) for m in result["mensajes"]]
        self.assertEqual(
            events,
            [
                ("author1", ""),
                ("bob", ""),
                ("dave", "DIFF (src/dates.py:42)"),
                ("carol", "APPROVED"),
                ("alice", "MERGED"),
            ],
        )

    def test_import_thread_rejects_mismatched_kind(self):
        issue_payload = {
            "title": "Es un PR",
            "html_url": "https://github.com/org/repo/pull/7",
            "pull_request": {},
            "user": {"login": "u"},
            "body": "",
            "created_at": "2026-01-01T00:00:00Z",
        }
        with patch.object(integrations, "urlopen", return_value=FakeResponse(issue_payload)):
            with self.assertRaises(ValueError):
                integrations.import_thread("https://github.com/org/repo/issues/7")

    def test_http_errors_give_clear_messages(self):
        headers = Message()
        headers["X-RateLimit-Remaining"] = "0"
        rate_limit_error = HTTPError(
            "https://api.github.com/repos/a/b/issues/1", 403, "Forbidden", headers, io.BytesIO(b"")
        )
        with patch.object(integrations, "urlopen", side_effect=rate_limit_error):
            with self.assertRaises(integrations.IntegrationError) as ctx:
                integrations.request_json("https://api.github.com/repos/a/b/issues/1", "GitHub", {})
        self.assertIn("límite de tasa", str(ctx.exception))

        not_found = HTTPError(
            "https://api.github.com/repos/a/b/issues/1", 404, "Not Found", Message(), io.BytesIO(b"")
        )
        with patch.object(integrations, "urlopen", side_effect=not_found):
            with self.assertRaises(integrations.IntegrationError) as ctx:
                integrations.request_json("https://api.github.com/repos/a/b/issues/1", "GitHub", {})
        self.assertIn("No se encontró", str(ctx.exception))

    def test_propose_card_valid_and_custom_base_url(self):
        source = {
            "title": "Usar UTC",
            "state": "closed",
            "state_reason": "completed",
            "mensajes": [
                {"author": "a", "text": "Propongo UTC", "url": "https://github.com/o/r/pull/1", "event": "", "date": ""},
                {"author": "b", "text": "Aprobado", "url": "https://github.com/o/r/pull/1#c2", "event": "", "date": ""},
            ],
        }
        captured = {}

        def fake_urlopen(request, timeout=30):
            captured["url"] = request.full_url
            captured["body"] = json.loads(request.data.decode("utf-8"))
            captured["timeout"] = timeout
            return FakeResponse({
                "choices": [{
                    "message": {
                        "content": json.dumps({
                            "title": "  Guardar fechas en UTC  ",
                            "reason": "  Evita ambigüedad entre zonas horarias. ",
                            "status": "confirmada",
                            "evidence": [1, 2, 1],
                        })
                    }
                }]
            })

        env = {"DIARIO_TORETO_URL": "", "OPENAI_API_KEY": "sk-test", "OPENAI_BASE_URL": "https://proxy.example/v1/"}
        with patch.dict(os.environ, env, clear=False):
            with patch.object(integrations, "urlopen", side_effect=fake_urlopen):
                title, reason, status, evidence = integrations.propose_card(source)

        self.assertEqual(captured["url"], "https://proxy.example/v1/chat/completions")
        self.assertEqual(captured["body"]["response_format"]["type"], "json_schema")
        self.assertEqual(captured["timeout"], 60)
        self.assertEqual(title, "Guardar fechas en UTC")
        self.assertEqual(reason, "Evita ambigüedad entre zonas horarias.")
        self.assertEqual(status, "confirmada")
        self.assertEqual(evidence, ["https://github.com/o/r/pull/1", "https://github.com/o/r/pull/1#c2"])

    def test_propose_card_toreto_mode(self):
        source = {
            "title": "Usar UTC",
            "mensajes": [
                {"author": "a", "text": "Propongo UTC", "url": "https://github.com/o/r/pull/1", "event": "", "date": ""},
            ],
        }
        fake_toreto_response = {
            "choices": [{
                "message": {
                    "content": json.dumps({
                        "title": "Usar UTC",
                        "reason": "Evita errores de zona",
                        "status": "confirmada",
                        "evidence": [1],
                    })
                }
            }]
        }
        with patch.dict(os.environ, {"DIARIO_TORETO_URL": "https://toreto.local", "OPENAI_API_KEY": ""}, clear=False):
            self.assertEqual(integrations.ai_provider_mode(), "toreto")
            with patch.object(integrations, "request_toreto_card", return_value=fake_toreto_response) as mocked:
                title, reason, status, evidence = integrations.propose_card(source)
        self.assertEqual(mocked.call_count, 1)
        self.assertEqual((title, reason, status, evidence), ("Usar UTC", "Evita errores de zona", "confirmada", ["https://github.com/o/r/pull/1"]))

        with patch.dict(os.environ, {"DIARIO_TORETO_URL": "https://user:pass@toreto.local"}, clear=False):
            with self.assertRaises(integrations.IntegrationError):
                integrations.propose_card(source)

    def test_propose_card_enforces_verification_rules(self):
        source = {
            "title": "Evaluar FTS",
            "mensajes": [
                {"author": "a", "text": "Podríamos activarlo", "url": "https://github.com/o/r/issues/3", "event": "", "date": ""},
            ],
        }

        def run_with_model_output(payload):
            response = FakeResponse({"choices": [{"message": {"content": json.dumps(payload)}}]})
            with patch.dict(os.environ, {"DIARIO_TORETO_URL": "", "OPENAI_API_KEY": "sk-test"}, clear=False):
                with patch.object(integrations, "urlopen", return_value=response):
                    return integrations.propose_card(source)

        # Pendiente sin motivo ni evidencia es válido
        title, reason, status, evidence = run_with_model_output({
            "title": "Evaluar FTS",
            "reason": "",
            "status": "pendiente",
            "evidence": [],
        })
        self.assertEqual((title, reason, status, evidence), ("Evaluar FTS", "", "pendiente", []))

        # Confirmada sin evidencia se rechaza
        with self.assertRaises(integrations.IntegrationError):
            run_with_model_output({
                "title": "Activar FTS",
                "reason": "",
                "status": "confirmada",
                "evidence": [],
            })

        # Motivo sin evidencia se rechaza
        with self.assertRaises(integrations.IntegrationError):
            run_with_model_output({
                "title": "Evaluar FTS",
                "reason": "Mejora relevancia",
                "status": "pendiente",
                "evidence": [],
            })

        # ID fuera de rango se rechaza
        with self.assertRaises(integrations.IntegrationError):
            run_with_model_output({
                "title": "Evaluar FTS",
                "reason": "Mejora relevancia",
                "status": "pendiente",
                "evidence": [99],
            })


if __name__ == "__main__":
    unittest.main()
