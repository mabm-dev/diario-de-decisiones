import argparse
import json
import sqlite3
from contextlib import closing
from pathlib import Path
from wsgiref.simple_server import make_server

from integrations import IntegrationError, import_thread, propose_card


ROOT = Path(__file__).resolve().parent
DEMO = ROOT / "demo" / "conversaciones.json"
DATABASE = ROOT / "diario.sqlite3"


def connect():
    database = sqlite3.connect(DATABASE)
    database.row_factory = sqlite3.Row
    database.execute("""
        CREATE TABLE IF NOT EXISTS cards (
            id INTEGER PRIMARY KEY,
            title TEXT NOT NULL,
            reason TEXT NOT NULL DEFAULT '',
            status TEXT NOT NULL CHECK(status IN ('confirmada', 'pendiente')),
            published INTEGER NOT NULL DEFAULT 0
        )
    """)
    database.execute("""
        CREATE TABLE IF NOT EXISTS github_sources (
            card_id INTEGER PRIMARY KEY REFERENCES cards(id),
            identity TEXT NOT NULL UNIQUE,
            conversation TEXT NOT NULL,
            evidence TEXT NOT NULL DEFAULT '[]'
        )
    """)
    return database


def read_json(environ):
    if environ.get("CONTENT_TYPE", "").split(";", 1)[0] != "application/json":
        raise ValueError("Se esperaba una solicitud JSON.")
    size = int(environ.get("CONTENT_LENGTH") or "0")
    if not 0 < size <= 32768:
        raise ValueError("El tamaño de la solicitud no es válido.")
    data = json.loads(environ["wsgi.input"].read(size))
    if not isinstance(data, dict):
        raise ValueError("Se esperaba un objeto JSON.")
    return data


def application(environ, start_response):
    path = environ["PATH_INFO"]
    method = environ["REQUEST_METHOD"]
    if method == "GET" and path in {"/", "/app.js"}:
        filename = "index.html" if path == "/" else "app.js"
        content_type = "text/html" if path == "/" else "text/javascript"
        start_response("200 OK", [("Content-Type", content_type + "; charset=utf-8")])
        return [(ROOT / filename).read_bytes()]

    def reply(data, status="200 OK"):
        start_response(status, [("Content-Type", "application/json; charset=utf-8")])
        return [json.dumps(data, ensure_ascii=False).encode("utf-8")]

    if path in {"/api/import", "/api/propose"} and method == "POST":
        try:
            data = read_json(environ)
        except ValueError:
            return reply({"error": "La solicitud no es válida."}, "400 Bad Request")
        try:
            if path == "/api/import":
                source = import_thread(data.get("url"))
                identity = source["url"].lower()
                with closing(connect()) as database, database:
                    database.execute("BEGIN IMMEDIATE")
                    existing = database.execute(
                        "SELECT card_id FROM github_sources WHERE identity = ?", (identity,)
                    ).fetchone()
                    serialized = json.dumps(source, ensure_ascii=False)
                    if existing:
                        card_id = existing["card_id"]
                        database.execute(
                            "UPDATE github_sources SET conversation = ? WHERE card_id = ?",
                            (serialized, card_id),
                        )
                    else:
                        demo_max = max(item["numero"] for item in json.loads(DEMO.read_text(encoding="utf-8")))
                        cursor = database.execute(
                            "INSERT INTO cards(id, title, status) "
                            "SELECT MAX(?, COALESCE(MAX(id), 0)) + 1, ?, 'pendiente' FROM cards",
                            (demo_max, source["title"][:200]),
                        )
                        card_id = cursor.lastrowid
                        database.execute(
                            "INSERT INTO github_sources(card_id, identity, conversation) VALUES (?, ?, ?)",
                            (card_id, identity, serialized),
                        )
                return reply({"id": card_id})

            card_id = data.get("id")
            if data.get("allow_model_load") is not True:
                return reply({"error": "Confirma que la torre está libre y autorizas cargar el modelo."},
                             "400 Bad Request")
            if type(card_id) is not int or not 0 < card_id < 2**63:
                raise ValueError("El identificador de ficha no es válido.")
            with closing(connect()) as database:
                row = database.execute(
                    "SELECT conversation FROM github_sources JOIN cards ON cards.id = card_id "
                    "WHERE card_id = ? AND published = 0", (card_id,)
                ).fetchone()
            if not row:
                return reply({"error": "No se encontró un borrador de GitHub."}, "404 Not Found")
            title, reason, status, evidence = propose_card(json.loads(row["conversation"]))
            return reply({"title": title, "reason": reason, "status": status, "evidence": evidence})
        except ValueError as error:
            return reply({"error": str(error)}, "400 Bad Request")
        except IntegrationError as error:
            return reply({"error": str(error)}, "502 Bad Gateway")

    if path != "/api/cards":
        return reply({"error": "Ruta desconocida."}, "404 Not Found")

    conversations = {
        thread["numero"]: thread
        for thread in json.loads(DEMO.read_text(encoding="utf-8"))
    }
    with closing(connect()) as database, database:
        if method == "GET":
            rows = database.execute(
                "SELECT cards.*, conversation, evidence FROM cards "
                "LEFT JOIN github_sources ON card_id = id ORDER BY id"
            )
            cards = []
            for row in rows:
                card = dict(row)
                conversation = card.pop("conversation")
                card["source"] = json.loads(conversation) if conversation else conversations[card["id"]]
                message_urls = {item["url"] for item in card["source"]["mensajes"]} if conversation else set()
                card["evidence"] = [url for url in json.loads(card["evidence"] or "[]") if url in message_urls]
                cards.append(card)
            return reply(cards)

        if method == "POST":
            database.executemany(
                "INSERT INTO cards (id, title, status) VALUES (?, ?, ?) "
                "ON CONFLICT(id) DO NOTHING",
                [(item["numero"], item["titulo"], item["estado_esperado"])
                 for item in conversations.values()],
            )
            return reply({"loaded": len(conversations)})

        if method == "PUT":
            try:
                data = read_json(environ)
                card_id, title, reason, status, published = (
                    data[key] for key in ("id", "title", "reason", "status", "published")
                )
                if (
                    type(card_id) is not int or not 0 < card_id < 2**63 or not isinstance(title, str)
                    or not 0 < len(title.strip()) <= 200 or not isinstance(reason, str)
                    or len(reason) > 4000 or status not in ("confirmada", "pendiente")
                    or type(published) is not bool
                ):
                    raise ValueError
            except (TypeError, KeyError, ValueError):
                return reply({"error": "Los datos de la ficha no son válidos."}, "400 Bad Request")
            if "evidence" in data:
                evidence = data["evidence"]
                source = database.execute(
                    "SELECT conversation FROM github_sources WHERE card_id = ?", (card_id,)
                ).fetchone()
                valid_urls = {item["url"] for item in json.loads(source["conversation"])["mensajes"]} if source else set()
                if not isinstance(evidence, list) or any(
                    not isinstance(url, str) or url not in valid_urls for url in evidence
                ):
                    return reply({"error": "La evidencia debe pertenecer al hilo importado."}, "400 Bad Request")
                database.execute(
                    "UPDATE github_sources SET evidence = ? WHERE card_id = ?",
                    (json.dumps(list(dict.fromkeys(evidence))), card_id),
                )
            result = database.execute(
                "UPDATE cards SET title = ?, reason = ?, status = ?, published = ? WHERE id = ?",
                (title.strip(), reason.strip(), status, published, card_id),
            )
            if not result.rowcount:
                return reply({"error": "Ficha desconocida."}, "404 Not Found")
            return reply({"saved": True})

    return reply({"error": "Método desconocido."}, "405 Method Not Allowed")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--port", type=int, default=8000)
    args = parser.parse_args()
    with make_server("127.0.0.1", args.port, application) as server:
        print(f"Diario de decisiones en http://127.0.0.1:{server.server_port}", flush=True)
        server.serve_forever()
