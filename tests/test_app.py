import base64
import io
import json
import os
import sqlite3
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

import app


class AppApiTests(unittest.TestCase):
    def setUp(self):
        self.tmpdir = tempfile.TemporaryDirectory()
        self.db_path = Path(self.tmpdir.name) / "test.sqlite3"
        self.orig_db = app.DATABASE
        self.orig_demo = app.DEMO
        app.DATABASE = self.db_path
        app._INITIALIZED_DBS.clear()

    def tearDown(self):
        app.DATABASE = self.orig_db
        app.DEMO = self.orig_demo
        app._INITIALIZED_DBS.clear()
        self.tmpdir.cleanup()

    def request(self, method, path, body=None, content_type="application/json", extra_environ=None):
        raw = b""
        if body is not None:
            raw = json.dumps(body).encode("utf-8")
        environ = {
            "REQUEST_METHOD": method,
            "PATH_INFO": path,
            "CONTENT_TYPE": content_type if body is not None else "",
            "CONTENT_LENGTH": str(len(raw)),
            "wsgi.input": io.BytesIO(raw),
        }
        if extra_environ:
            environ.update(extra_environ)
        captured = {}

        def start_response(status, headers):
            captured["status"] = status
            captured["headers"] = dict(headers)

        chunks = app.application(environ, start_response)
        payload = b"".join(chunks)
        code = int(captured["status"].split(" ", 1)[0])
        if captured["headers"].get("Content-Type", "").startswith("application/json"):
            return code, json.loads(payload.decode("utf-8"))
        return code, payload.decode("utf-8")

    def test_static_routes(self):
        code_html, html = self.request("GET", "/")
        code_js, js = self.request("GET", "/app.js")
        self.assertEqual(code_html, 200)
        self.assertIn("Diario de decisiones", html)
        self.assertEqual(code_js, 200)
        self.assertIn("statusFilter", js)

    def test_demo_load_is_idempotent_and_decoupled_from_json_file(self):
        code, res = self.request("POST", "/api/cards")
        self.assertEqual(code, 200)
        self.assertEqual(res["loaded"], 3)

        # Editar la ficha 1
        code, _ = self.request("PUT", "/api/cards", {
            "id": 1,
            "title": "Fechas en UTC (editado)",
            "reason": "Acuerdo del equipo",
            "status": "confirmada",
            "published": True,
        })
        self.assertEqual(code, 200)

        # Recargar la demo conserva la edición
        code, _ = self.request("POST", "/api/cards")
        self.assertEqual(code, 200)

        # Aunque demo/conversaciones.json cambie después, GET sigue funcionando con el snapshot guardado
        empty_demo = Path(self.tmpdir.name) / "empty.json"
        empty_demo.write_text("[]", encoding="utf-8")
        app.DEMO = empty_demo

        code, cards = self.request("GET", "/api/cards")
        self.assertEqual(code, 200)
        card_one = next(c for c in cards if c["id"] == 1)
        self.assertEqual(card_one["title"], "Fechas en UTC (editado)")
        self.assertEqual(card_one["published"], 1)
        self.assertEqual(card_one["source"]["numero"], 1)

    def test_import_idempotent_and_evidence_validation(self):
        thread_v1 = {
            "tipo": "issue",
            "numero": 10,
            "title": "Elegir base de datos",
            "url": "https://github.com/org/repo/issues/10",
            "state": "open",
            "state_reason": "",
            "mensajes": [
                {
                    "author": "ana",
                    "text": "Propongo SQLite",
                    "url": "https://github.com/org/repo/issues/10",
                    "event": "",
                    "date": "2026-01-01T00:00:00Z",
                }
            ],
        }
        thread_v2 = {
            **thread_v1,
            "mensajes": [
                *thread_v1["mensajes"],
                {
                    "author": "luis",
                    "text": "Confirmado SQLite",
                    "url": "https://github.com/org/repo/issues/10#issuecomment-2",
                    "event": "",
                    "date": "2026-01-02T00:00:00Z",
                },
            ],
        }

        with patch.object(app, "import_thread", return_value=thread_v1):
            code, created = self.request("POST", "/api/import", {"url": thread_v1["url"]})
        self.assertEqual(code, 200)
        card_id = created["id"]

        # Evidencia externa debe rechazarse
        code, _ = self.request("PUT", "/api/cards", {
            "id": card_id,
            "title": "Usar SQLite",
            "reason": "Sin dependencias",
            "status": "confirmada",
            "published": False,
            "evidence": ["https://github.com/org/repo/issues/999"],
        })
        self.assertEqual(code, 400)

        # Evidencia válida con Content-Type mixto en mayúsculas/espacios se acepta
        code, _ = self.request(
            "PUT",
            "/api/cards",
            {
                "id": card_id,
                "title": "Usar SQLite",
                "reason": "Sin dependencias",
                "status": "confirmada",
                "published": False,
                "evidence": [thread_v1["url"], thread_v1["url"]],
            },
            content_type="Application/JSON ; charset=utf-8",
        )
        self.assertEqual(code, 200)

        # Reimportar actualiza conversación sin duplicar ficha ni perder edición
        with patch.object(app, "import_thread", return_value=thread_v2):
            code, updated = self.request("POST", "/api/import", {"url": thread_v1["url"].upper()})
        self.assertEqual(code, 200)
        self.assertEqual(updated["id"], card_id)

        code, cards = self.request("GET", "/api/cards")
        self.assertEqual(len(cards), 1)
        self.assertEqual(cards[0]["title"], "Usar SQLite")
        self.assertEqual(len(cards[0]["source"]["mensajes"]), 2)
        self.assertEqual(cards[0]["evidence"], [thread_v1["url"]])

    def test_large_thread_can_return_to_draft_and_be_deleted(self):
        big_thread = {
            "tipo": "pull_request",
            "numero": 99,
            "title": "Hilo muy largo",
            "url": "https://github.com/org/repo/pull/99",
            "state": "closed",
            "state_reason": "",
            "mensajes": [
                {
                    "author": "dev",
                    "text": "x" * 40000,
                    "url": "https://github.com/org/repo/pull/99",
                    "event": "",
                    "date": "2026-01-01T00:00:00Z",
                }
            ],
        }
        with patch.object(app, "import_thread", return_value=big_thread):
            _, created = self.request("POST", "/api/import", {"url": big_thread["url"]})
        card_id = created["id"]

        # Publicar y devolver a borrador con payload mínimo (sin enviar source)
        code, _ = self.request("PUT", "/api/cards", {
            "id": card_id,
            "title": "Decisión grande",
            "reason": "Motivo",
            "status": "confirmada",
            "published": True,
            "evidence": [big_thread["url"]],
        })
        self.assertEqual(code, 200)

        code, _ = self.request("PUT", "/api/cards", {
            "id": card_id,
            "title": "Decisión grande",
            "reason": "Motivo",
            "status": "confirmada",
            "published": False,
            "evidence": [big_thread["url"]],
        })
        self.assertEqual(code, 200)

        # Eliminar la ficha
        code, res = self.request("DELETE", "/api/cards", {"id": card_id})
        self.assertEqual(code, 200)
        self.assertTrue(res["deleted"])

        code, _ = self.request("DELETE", "/api/cards", {"id": card_id})
        self.assertEqual(code, 404)

    def test_propose_endpoint_only_for_github_drafts(self):
        thread = {
            "tipo": "issue",
            "numero": 5,
            "title": "Tema",
            "url": "https://github.com/org/repo/issues/5",
            "mensajes": [
                {"author": "a", "text": "Hola", "url": "https://github.com/org/repo/issues/5", "event": "", "date": ""}
            ],
        }
        with patch.object(app, "import_thread", return_value=thread):
            _, created = self.request("POST", "/api/import", {"url": thread["url"]})
        card_id = created["id"]

        with patch.dict(os.environ, {"DIARIO_TORETO_URL": "https://toreto.local"}, clear=False):
            code, cfg = self.request("GET", "/api/config")
            self.assertEqual(code, 200)
            self.assertTrue(cfg["confirm_model_load"])
            code, _ = self.request("POST", "/api/propose", {"id": card_id})
            self.assertEqual(code, 400)
            with patch.object(app, "propose_card", return_value=("Título IA", "", "pendiente", [])):
                code, proposal = self.request("POST", "/api/propose", {"id": card_id, "allow_model_load": True})
            self.assertEqual(code, 200)
            self.assertEqual(proposal["title"], "Título IA")

        with patch.dict(os.environ, {"DIARIO_TORETO_URL": "", "OPENAI_API_KEY": "sk-test"}, clear=False):
            code, cfg = self.request("GET", "/api/config")
            self.assertEqual(code, 200)
            self.assertFalse(cfg["confirm_model_load"])
            with patch.object(app, "propose_card", return_value=("Título IA", "", "pendiente", [])):
                code, proposal = self.request("POST", "/api/propose", {"id": card_id})
            self.assertEqual(code, 200)
            self.assertEqual(proposal["title"], "Título IA")

        # Al publicar, /api/propose devuelve 404
        self.request("PUT", "/api/cards", {
            "id": card_id,
            "title": "Título IA",
            "reason": "",
            "status": "pendiente",
            "published": True,
            "evidence": [],
        })
        code, _ = self.request("POST", "/api/propose", {"id": card_id})
        self.assertEqual(code, 404)

    def test_health_export_and_nested_db_directory(self):
        nested_db = Path(self.tmpdir.name) / "nested" / "sub" / "diario.sqlite3"
        app.DATABASE = nested_db
        app._INITIALIZED_DBS.clear()

        code, health = self.request("GET", "/health")
        self.assertEqual(code, 200)
        self.assertEqual(health, {"status": "ok"})

        self.request("POST", "/api/cards")
        self.assertTrue(nested_db.is_file())

        code, exported = self.request("GET", "/api/export")
        self.assertEqual(code, 200)
        self.assertEqual(len(exported["cards"]), 3)

    def test_optional_basic_auth_protects_app_but_not_health(self):
        with patch.dict(os.environ, {"DIARIO_USER": "equipo", "DIARIO_PASSWORD": "secreto"}, clear=False):
            # /health sigue accesible sin credenciales
            code, _ = self.request("GET", "/health")
            self.assertEqual(code, 200)

            # Sin cabecera -> 401
            code, _ = self.request("GET", "/api/cards")
            self.assertEqual(code, 401)

            # Contraseña incorrecta -> 401
            bad_token = base64.b64encode(b"equipo:mal").decode("ascii")
            code, _ = self.request("GET", "/api/cards", extra_environ={"HTTP_AUTHORIZATION": f"Basic {bad_token}"})
            self.assertEqual(code, 401)

            # Credenciales válidas -> 200
            good_token = base64.b64encode(b"equipo:secreto").decode("ascii")
            code, cards = self.request("GET", "/api/cards", extra_environ={"HTTP_AUTHORIZATION": f"Basic {good_token}"})
            self.assertEqual(code, 200)
            self.assertEqual(cards, [])

    def test_load_dotenv_parses_values_without_overriding_existing_env(self):
        env_file = Path(self.tmpdir.name) / ".env"
        env_file.write_text(
            "# Comentario\n"
            "DIARIO_TEST_A=uno\n"
            "DIARIO_TEST_B='con espacios'\n"
            "DIARIO_TEST_EXISTING=del_archivo\n",
            encoding="utf-8",
        )
        with patch.dict(os.environ, {"DIARIO_TEST_EXISTING": "del_entorno"}, clear=False):
            os.environ.pop("DIARIO_TEST_A", None)
            os.environ.pop("DIARIO_TEST_B", None)
            app.load_dotenv(env_file)
            self.assertEqual(os.environ.get("DIARIO_TEST_A"), "uno")
            self.assertEqual(os.environ.get("DIARIO_TEST_B"), "con espacios")
            self.assertEqual(os.environ.get("DIARIO_TEST_EXISTING"), "del_entorno")

    def test_csrf_blocks_cross_site_mutations(self):
        code, _ = self.request(
            "POST",
            "/api/cards",
            extra_environ={"HTTP_ORIGIN": "https://evil.example", "HTTP_HOST": "127.0.0.1:8000"},
        )
        self.assertEqual(code, 403)

        code, _ = self.request(
            "POST",
            "/api/cards",
            extra_environ={"HTTP_SEC_FETCH_SITE": "cross-site"},
        )
        self.assertEqual(code, 403)

        code, _ = self.request(
            "POST",
            "/api/cards",
            extra_environ={
                "HTTP_ORIGIN": "http://127.0.0.1:8000",
                "HTTP_HOST": "127.0.0.1:8000",
                "HTTP_SEC_FETCH_SITE": "same-origin",
            },
        )
        self.assertEqual(code, 200)

    def test_import_backup_and_refresh_thread(self):
        backup = {
            "version": 1,
            "cards": [
                {
                    "title": "Usar WPF single-file",
                    "reason": "Un único .exe portable.",
                    "status": "confirmada",
                    "published": True,
                    "evidence": ["https://github.com/org/repo/pull/5"],
                    "source": {
                        "tipo": "pull_request",
                        "numero": 5,
                        "repo": "org/repo",
                        "title": "WPF portable",
                        "url": "https://github.com/org/repo/pull/5",
                        "mensajes": [
                            {
                                "author": "miguel",
                                "text": "Publicar como single-file",
                                "url": "https://github.com/org/repo/pull/5",
                                "event": "",
                                "date": "2026-11-26T10:00:00Z",
                            }
                        ],
                    },
                }
            ],
        }
        code, res = self.request("POST", "/api/import-backup", backup)
        self.assertEqual(code, 200)
        self.assertEqual(res["imported"], 1)

        code, cards = self.request("GET", "/api/cards")
        self.assertEqual(len(cards), 1)
        card_id = cards[0]["id"]
        self.assertEqual(cards[0]["source"]["repo"], "org/repo")

        updated_thread = {
            **backup["cards"][0]["source"],
            "mensajes": [
                *backup["cards"][0]["source"]["mensajes"],
                {
                    "author": "ana",
                    "text": "Confirmado",
                    "url": "https://github.com/org/repo/pull/5#issuecomment-2",
                    "event": "",
                    "date": "2026-11-26T11:00:00Z",
                },
            ],
        }
        with patch.object(app, "import_thread", return_value=updated_thread):
            code, refreshed = self.request("POST", "/api/refresh", {"id": card_id})
        self.assertEqual(code, 200)
        self.assertTrue(refreshed["refreshed"])

        code, cards = self.request("GET", "/api/cards")
        self.assertEqual(len(cards[0]["source"]["mensajes"]), 2)

    def test_manual_card_tags_obsoleta_and_legacy_db_migration(self):
        # Crear una BD con el esquema antiguo (solo confirmada/pendiente y sin columna tags)
        conn = sqlite3.connect(self.db_path)
        with conn:
            conn.execute("""
                CREATE TABLE cards (
                    id INTEGER PRIMARY KEY,
                    title TEXT NOT NULL,
                    reason TEXT NOT NULL DEFAULT '',
                    status TEXT NOT NULL CHECK(status IN ('confirmada', 'pendiente')),
                    published INTEGER NOT NULL DEFAULT 0
                )
            """)
            conn.execute("""
                CREATE TABLE github_sources (
                    card_id INTEGER PRIMARY KEY REFERENCES cards(id),
                    identity TEXT NOT NULL UNIQUE,
                    conversation TEXT NOT NULL,
                    evidence TEXT NOT NULL DEFAULT '[]'
                )
            """)
            conn.execute("INSERT INTO cards (id, title, status) VALUES (1, 'Antigua', 'confirmada')")
        conn.close()

        # Al llamar a la API se migra automáticamente y acepta 'obsoleta' + 'tags'
        code, _ = self.request("PUT", "/api/cards", {
            "id": 1,
            "title": "Antigua sustituida",
            "reason": "Reemplazada por nuevo diseño",
            "status": "obsoleta",
            "published": True,
            "tags": ["Arquitectura", "#Legacy", "arquitectura"],
        })
        self.assertEqual(code, 200)

        # Crear ficha manual con POST /api/cards/new
        code, created = self.request("POST", "/api/cards/new", {
            "title": "Decisión tomada en reunión",
            "reason": "Acuerdo del equipo",
            "status": "confirmada",
            "tags": ["equipo", "ci"],
            "repo": "mabm-dev/diario",
        })
        self.assertEqual(code, 200)
        new_id = created["id"]

        code, cards = self.request("GET", "/api/cards")
        self.assertEqual(code, 200)
        by_id = {c["id"]: c for c in cards}
        self.assertEqual(by_id[1]["status"], "obsoleta")
        self.assertEqual(by_id[1]["tags"], ["arquitectura", "legacy"])
        self.assertEqual(by_id[new_id]["source"]["tipo"], "manual")
        self.assertEqual(by_id[new_id]["source"]["repo"], "mabm-dev/diario")
        self.assertEqual(by_id[new_id]["tags"], ["equipo", "ci"])

    def test_import_backup_respects_newer_updated_at(self):
        newer = {
            "version": 1,
            "cards": [{
                "title": "Versión más nueva",
                "reason": "Motivo nuevo",
                "status": "confirmada",
                "published": True,
                "tags": ["v2"],
                "updated_at": "2026-11-27T12:00:00Z",
                "evidence": ["https://github.com/org/repo/issues/8"],
                "source": {
                    "tipo": "issue",
                    "numero": 8,
                    "repo": "org/repo",
                    "title": "Tema 8",
                    "url": "https://github.com/org/repo/issues/8",
                    "mensajes": [{"author": "a", "text": "ok", "url": "https://github.com/org/repo/issues/8", "event": "", "date": ""}],
                },
            }],
        }
        older = {
            "version": 1,
            "cards": [{
                **newer["cards"][0],
                "title": "Versión vieja",
                "updated_at": "2026-11-26T12:00:00Z",
            }],
        }
        code, _ = self.request("POST", "/api/import-backup", newer)
        self.assertEqual(code, 200)
        code, _ = self.request("POST", "/api/import-backup", older)
        self.assertEqual(code, 200)

        code, cards = self.request("GET", "/api/cards")
        self.assertEqual(cards[0]["title"], "Versión más nueva")
        self.assertEqual(cards[0]["tags"], ["v2"])

    def test_manual_uid_avoids_sync_collision_and_supports_refs_and_superseded_by(self):
        # Crear ficha manual A en el servidor
        code, c1 = self.request("POST", "/api/cards/new", {
            "title": "Decisión del servidor",
            "repo": "mabm-dev/toreto",
        })
        self.assertEqual(code, 200)
        id1 = c1["id"]

        # Importar copia con otra ficha manual B que tiene el MISMO id/numero pero distinto uid
        backup = {
            "version": 1,
            "cards": [{
                "id": id1,
                "title": "Decisión creada offline en portátil",
                "reason": "Acuerdo local",
                "status": "confirmada",
                "published": True,
                "tags": ["portatil"],
                "updated_at": "2026-11-28T10:00:00Z",
                "evidence": ["https://docs.example.com/adr-1"],
                "source": {
                    "tipo": "manual",
                    "numero": id1,
                    "uid": "11111111-2222-3333-4444-555555555555",
                    "repo": "mabm-dev/eliminity",
                    "title": "Decisión creada offline en portátil",
                    "mensajes": [],
                },
            }],
        }
        code, _ = self.request("POST", "/api/import-backup", backup)
        self.assertEqual(code, 200)

        code, cards = self.request("GET", "/api/cards")
        self.assertEqual(len(cards), 2)
        laptop_card = next(c for c in cards if c["source"].get("uid") == "11111111-2222-3333-4444-555555555555")
        self.assertEqual(laptop_card["evidence"], ["https://docs.example.com/adr-1"])

        # Marcar ficha 1 como obsoleta sustituida por laptop_card, editando repo y referencia manual
        code, _ = self.request("PUT", "/api/cards", {
            "id": id1,
            "title": "Decisión del servidor (antigua)",
            "reason": "Sustituida por acuerdo posterior",
            "status": "obsoleta",
            "published": True,
            "repo": "mabm-dev/diario",
            "superseded_by": laptop_card["id"],
            "evidence": ["https://github.com/mabm-dev/diario-de-decisiones"],
        })
        self.assertEqual(code, 200)

        code, cards = self.request("GET", "/api/cards")
        server_card = next(c for c in cards if c["id"] == id1)
        self.assertEqual(server_card["superseded_by"], laptop_card["id"])
        self.assertEqual(server_card["source"]["repo"], "mabm-dev/diario")
        self.assertEqual(server_card["evidence"], ["https://github.com/mabm-dev/diario-de-decisiones"])

    def test_import_backup_remaps_superseded_by_when_ids_shift(self):
        # El servidor ya ocupa los IDs 4 y 5 con otras fichas manuales
        self.request("POST", "/api/cards/new", {"title": "Servidor A"})
        self.request("POST", "/api/cards/new", {"title": "Servidor B"})

        # El portátil sube sus propias fichas 4 (obsoleta -> 5) y 5 (reemplazo) con UIDs distintos
        backup = {
            "version": 1,
            "cards": [
                {
                    "id": 4,
                    "title": "Portátil vieja",
                    "status": "obsoleta",
                    "published": True,
                    "superseded_by": 5,
                    "updated_at": "2026-11-27T10:00:00Z",
                    "source": {"tipo": "manual", "numero": 4, "uid": "aaaa-1111", "repo": "demo", "mensajes": []},
                },
                {
                    "id": 5,
                    "title": "Portátil nueva",
                    "status": "confirmada",
                    "published": True,
                    "updated_at": "2026-11-27T11:00:00Z",
                    "source": {"tipo": "manual", "numero": 5, "uid": "bbbb-2222", "repo": "demo", "mensajes": []},
                },
            ],
        }
        code, _ = self.request("POST", "/api/import-backup", backup)
        self.assertEqual(code, 200)

        code, cards = self.request("GET", "/api/cards")
        old_laptop = next(c for c in cards if c["source"].get("uid") == "aaaa-1111")
        new_laptop = next(c for c in cards if c["source"].get("uid") == "bbbb-2222")
        self.assertNotEqual(new_laptop["id"], 5)
        self.assertEqual(old_laptop["superseded_by"], new_laptop["id"])


if __name__ == "__main__":
    unittest.main()
