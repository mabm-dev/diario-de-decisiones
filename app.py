import argparse
import base64
import hmac
import json
import os
import sqlite3
import threading
from contextlib import closing
from pathlib import Path
from socketserver import ThreadingMixIn
from wsgiref.simple_server import WSGIServer, make_server

from integrations import IntegrationError, ai_provider_mode, import_thread, propose_card


ROOT = Path(__file__).resolve().parent
DEMO = ROOT / "demo" / "conversaciones.json"
DATABASE = Path(os.environ.get("DIARIO_DB", str(ROOT / "diario.sqlite3")))

_SCHEMA_LOCK = threading.Lock()
_INITIALIZED_DBS = set()


class ThreadingWSGIServer(ThreadingMixIn, WSGIServer):
    daemon_threads = True


def load_dotenv(path=None):
    env_path = Path(path or os.environ.get("DIARIO_ENV_FILE") or (ROOT / ".env"))
    if not env_path.is_file():
        return
    for raw_line in env_path.read_text(encoding="utf-8").splitlines():
        line = raw_line.strip()
        if not line or line.startswith("#") or "=" not in line:
            continue
        key, value = line.split("=", 1)
        key = key.strip()
        value = value.strip()
        if len(value) >= 2 and value[0] == value[-1] and value[0] in {"'", '"'}:
            value = value[1:-1]
        if key:
            os.environ.setdefault(key, value)


def init_db(db_path=None):
    target = Path(db_path or DATABASE).resolve()
    with _SCHEMA_LOCK:
        target.parent.mkdir(parents=True, exist_ok=True)
        with closing(sqlite3.connect(target)) as database, database:
            database.execute("PRAGMA foreign_keys = ON")
            database.execute("PRAGMA busy_timeout = 5000")
            database.execute("""
                CREATE TABLE IF NOT EXISTS cards (
                    id INTEGER PRIMARY KEY,
                    title TEXT NOT NULL,
                    reason TEXT NOT NULL DEFAULT '',
                    status TEXT NOT NULL CHECK(status IN ('confirmada', 'pendiente')),
                    published INTEGER NOT NULL DEFAULT 0,
                    source_snapshot TEXT
                )
            """)
            columns = {row[1] for row in database.execute("PRAGMA table_info(cards)")}
            if "source_snapshot" not in columns:
                database.execute("ALTER TABLE cards ADD COLUMN source_snapshot TEXT")
            database.execute("""
                CREATE TABLE IF NOT EXISTS github_sources (
                    card_id INTEGER PRIMARY KEY REFERENCES cards(id) ON DELETE CASCADE,
                    identity TEXT NOT NULL UNIQUE,
                    conversation TEXT NOT NULL,
                    evidence TEXT NOT NULL DEFAULT '[]'
                )
            """)
        _INITIALIZED_DBS.add(target)


def connect():
    target = Path(DATABASE).resolve()
    if target not in _INITIALIZED_DBS or not target.exists():
        init_db(target)
    database = sqlite3.connect(target)
    database.row_factory = sqlite3.Row
    database.execute("PRAGMA foreign_keys = ON")
    database.execute("PRAGMA busy_timeout = 5000")
    return database


def read_json(environ):
    content_type = environ.get("CONTENT_TYPE", "").split(";", 1)[0].strip().lower()
    if content_type != "application/json":
        raise ValueError("Se esperaba una solicitud JSON.")
    size = int(environ.get("CONTENT_LENGTH") or "0")
    if not 0 < size <= 32768:
        raise ValueError("El tamaño de la solicitud no es válido.")
    data = json.loads(environ["wsgi.input"].read(size))
    if not isinstance(data, dict):
        raise ValueError("Se esperaba un objeto JSON.")
    return data


def _load_demo_conversations():
    return {
        thread["numero"]: thread
        for thread in json.loads(DEMO.read_text(encoding="utf-8"))
    }


def _valid_card_id(card_id):
    return type(card_id) is int and 0 < card_id < 2**63


def _is_authorized(environ):
    password = os.environ.get("DIARIO_PASSWORD", "")
    if not password:
        return True
    expected_user = os.environ.get("DIARIO_USER", "admin")
    header = environ.get("HTTP_AUTHORIZATION", "")
    scheme, _, encoded = header.partition(" ")
    if scheme.lower() != "basic" or not encoded:
        return False
    try:
        decoded = base64.b64decode(encoded.strip(), validate=True).decode("utf-8")
    except (ValueError, UnicodeDecodeError):
        return False
    user, sep, provided_password = decoded.partition(":")
    if not sep:
        return False
    return hmac.compare_digest(user, expected_user) and hmac.compare_digest(provided_password, password)


def _fetch_cards(database):
    conversations = None
    rows = database.execute(
        "SELECT cards.*, conversation, evidence FROM cards "
        "LEFT JOIN github_sources ON card_id = id ORDER BY id"
    )
    cards = []
    for row in rows:
        card = dict(row)
        conversation = card.pop("conversation")
        source_snapshot = card.pop("source_snapshot")
        if conversation:
            card["source"] = json.loads(conversation)
        elif source_snapshot:
            card["source"] = json.loads(source_snapshot)
        else:
            if conversations is None:
                conversations = _load_demo_conversations()
            card["source"] = conversations.get(card["id"]) or {
                "tipo": "demo",
                "numero": card["id"],
                "mensajes": [],
            }
        message_urls = {item["url"] for item in card["source"]["mensajes"]} if conversation else set()
        card["evidence"] = [url for url in json.loads(card["evidence"] or "[]") if url in message_urls]
        cards.append(card)
    return cards


def application(environ, start_response):
    path = environ["PATH_INFO"]
    method = environ["REQUEST_METHOD"]

    def reply(data, status="200 OK", extra_headers=None):
        headers = [("Content-Type", "application/json; charset=utf-8")]
        if extra_headers:
            headers.extend(extra_headers)
        start_response(status, headers)
        return [json.dumps(data, ensure_ascii=False).encode("utf-8")]

    if method == "GET" and path == "/health":
        return reply({"status": "ok"})

    if not _is_authorized(environ):
        return reply(
            {"error": "Autenticación requerida."},
            "401 Unauthorized",
            [("WWW-Authenticate", 'Basic realm="Diario de decisiones"')],
        )

    if method == "GET" and path in {"/", "/app.js"}:
        filename = "index.html" if path == "/" else "app.js"
        content_type = "text/html" if path == "/" else "text/javascript"
        start_response("200 OK", [("Content-Type", content_type + "; charset=utf-8")])
        return [(ROOT / filename).read_bytes()]

    if method == "GET" and path == "/api/config":
        mode = ai_provider_mode()
        return reply({"ai_provider": mode, "confirm_model_load": mode == "toreto"})

    if method == "GET" and path == "/api/export":
        with closing(connect()) as database:
            cards = _fetch_cards(database)
        return reply(
            {"cards": cards},
            extra_headers=[("Content-Disposition", 'attachment; filename="diario-decisiones.json"')],
        )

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
                        demo_items = _load_demo_conversations()
                        demo_max = max(demo_items, default=0)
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
            if ai_provider_mode() == "toreto" and data.get("allow_model_load") is not True:
                return reply(
                    {"error": "Confirma que la torre está libre y autorizas cargar el modelo."},
                    "400 Bad Request",
                )
            if not _valid_card_id(card_id):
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

    with closing(connect()) as database, database:
        if method == "GET":
            return reply(_fetch_cards(database))

        if method == "POST":
            conversations = _load_demo_conversations()
            database.executemany(
                "INSERT INTO cards (id, title, status, source_snapshot) VALUES (?, ?, ?, ?) "
                "ON CONFLICT(id) DO UPDATE SET source_snapshot = COALESCE(cards.source_snapshot, excluded.source_snapshot)",
                [
                    (
                        item["numero"],
                        item["titulo"],
                        item["estado_esperado"],
                        json.dumps(item, ensure_ascii=False),
                    )
                    for item in conversations.values()
                ],
            )
            return reply({"loaded": len(conversations)})

        if method == "PUT":
            try:
                data = read_json(environ)
                card_id, title, reason, status, published = (
                    data[key] for key in ("id", "title", "reason", "status", "published")
                )
                if (
                    not _valid_card_id(card_id) or not isinstance(title, str)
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

        if method == "DELETE":
            try:
                data = read_json(environ)
                card_id = data.get("id")
                if not _valid_card_id(card_id):
                    raise ValueError
            except ValueError:
                return reply({"error": "El identificador de ficha no es válido."}, "400 Bad Request")
            database.execute("DELETE FROM github_sources WHERE card_id = ?", (card_id,))
            result = database.execute("DELETE FROM cards WHERE id = ?", (card_id,))
            if not result.rowcount:
                return reply({"error": "Ficha desconocida."}, "404 Not Found")
            return reply({"deleted": True})

    return reply({"error": "Método desconocido."}, "405 Method Not Allowed")


def main(argv=None):
    global DATABASE
    load_dotenv()
    default_host = os.environ.get("DIARIO_HOST", "127.0.0.1")
    default_port = int(os.environ.get("DIARIO_PORT") or os.environ.get("PORT") or "8000")
    default_db = os.environ.get("DIARIO_DB", str(ROOT / "diario.sqlite3"))

    parser = argparse.ArgumentParser(description="Diario de decisiones")
    parser.add_argument("--host", default=default_host, help="Dirección de escucha (ej. 127.0.0.1 o 0.0.0.0)")
    parser.add_argument("--port", type=int, default=default_port, help="Puerto HTTP")
    parser.add_argument("--db", default=default_db, help="Ruta al archivo SQLite")
    args = parser.parse_args(argv)

    DATABASE = Path(args.db)
    init_db(DATABASE)
    with make_server(args.host, args.port, application, server_class=ThreadingWSGIServer) as server:
        display_host = "127.0.0.1" if args.host == "0.0.0.0" else args.host
        print(
            f"Diario de decisiones en http://{display_host}:{server.server_port} "
            f"(escuchando en {args.host}, BD: {DATABASE.resolve()})",
            flush=True,
        )
        server.serve_forever()


if __name__ == "__main__":
    main()
