import argparse
import base64
import hmac
import json
import os
import sqlite3
import threading
import uuid
from contextlib import closing
from datetime import datetime, timezone
from pathlib import Path
from socketserver import ThreadingMixIn
from urllib.parse import urlsplit
from wsgiref.simple_server import WSGIServer, make_server

from integrations import IntegrationError, ai_provider_mode, import_thread, propose_card


ROOT = Path(__file__).resolve().parent
DEMO = ROOT / "demo" / "conversaciones.json"
DATABASE = Path(os.environ.get("DIARIO_DB", str(ROOT / "diario.sqlite3")))
VALID_STATUSES = ("confirmada", "pendiente", "obsoleta")

_SCHEMA_LOCK = threading.Lock()
_INITIALIZED_DBS = set()


class ThreadingWSGIServer(ThreadingMixIn, WSGIServer):
    daemon_threads = True


def _utc_now():
    return datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


def normalize_tags(raw):
    if raw is None:
        return []
    if isinstance(raw, str):
        parts = [p for chunk in raw.replace(";", ",").replace("\n", ",").split(",") for p in [chunk]]
    elif isinstance(raw, list):
        if any(not isinstance(item, str) for item in raw):
            raise ValueError("Las etiquetas deben ser cadenas de texto.")
        parts = raw
    else:
        raise ValueError("El formato de las etiquetas no es válido.")
    cleaned = []
    seen = set()
    for part in parts:
        tag = part.strip().lstrip("#").lower()
        if not tag or len(tag) > 40:
            continue
        if tag not in seen:
            seen.add(tag)
            cleaned.append(tag)
            if len(cleaned) >= 10:
                break
    return cleaned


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


def _migrate_cards_table_if_needed(database):
    row = database.execute(
        "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'cards'"
    ).fetchone()
    if not row:
        return
    table_sql = row[0] or ""
    columns = {col[1] for col in database.execute("PRAGMA table_info(cards)")}
    if "'obsoleta'" in table_sql:
        if "source_snapshot" not in columns:
            database.execute("ALTER TABLE cards ADD COLUMN source_snapshot TEXT")
        if "updated_at" not in columns:
            database.execute("ALTER TABLE cards ADD COLUMN updated_at TEXT NOT NULL DEFAULT ''")
        if "tags" not in columns:
            database.execute("ALTER TABLE cards ADD COLUMN tags TEXT NOT NULL DEFAULT '[]'")
        if "superseded_by" not in columns:
            database.execute("ALTER TABLE cards ADD COLUMN superseded_by INTEGER")
        return

    # Rebuild cards table to expand the status CHECK constraint cleanly while preserving foreign keys.
    source_expr = "source_snapshot" if "source_snapshot" in columns else "NULL"
    updated_expr = "updated_at" if "updated_at" in columns else "''"
    tags_expr = "tags" if "tags" in columns else "'[]'"
    superseded_expr = "superseded_by" if "superseded_by" in columns else "NULL"
    database.execute("PRAGMA foreign_keys = OFF")
    database.execute("""
        CREATE TABLE cards_v4 (
            id INTEGER PRIMARY KEY,
            title TEXT NOT NULL,
            reason TEXT NOT NULL DEFAULT '',
            status TEXT NOT NULL CHECK(status IN ('confirmada', 'pendiente', 'obsoleta')),
            published INTEGER NOT NULL DEFAULT 0,
            source_snapshot TEXT,
            updated_at TEXT NOT NULL DEFAULT '',
            tags TEXT NOT NULL DEFAULT '[]',
            superseded_by INTEGER
        )
    """)
    database.execute(
        f"INSERT INTO cards_v4 (id, title, reason, status, published, source_snapshot, updated_at, tags, superseded_by) "
        f"SELECT id, title, reason, status, published, {source_expr}, {updated_expr}, {tags_expr}, {superseded_expr} FROM cards"
    )
    database.execute("DROP TABLE cards")
    database.execute("ALTER TABLE cards_v4 RENAME TO cards")
    database.execute("PRAGMA foreign_keys = ON")


def init_db(db_path=None):
    target = Path(db_path or DATABASE).resolve()
    with _SCHEMA_LOCK:
        target.parent.mkdir(parents=True, exist_ok=True)
        with closing(sqlite3.connect(target)) as database:
            database.execute("PRAGMA busy_timeout = 5000")
            with database:
                database.execute("""
                    CREATE TABLE IF NOT EXISTS cards (
                        id INTEGER PRIMARY KEY,
                        title TEXT NOT NULL,
                        reason TEXT NOT NULL DEFAULT '',
                        status TEXT NOT NULL CHECK(status IN ('confirmada', 'pendiente', 'obsoleta')),
                        published INTEGER NOT NULL DEFAULT 0,
                        source_snapshot TEXT,
                        updated_at TEXT NOT NULL DEFAULT '',
                        tags TEXT NOT NULL DEFAULT '[]',
                        superseded_by INTEGER
                    )
                """)
                _migrate_cards_table_if_needed(database)
                database.execute("PRAGMA foreign_keys = ON")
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


def read_json(environ, max_size=32768):
    content_type = environ.get("CONTENT_TYPE", "").split(";", 1)[0].strip().lower()
    if content_type != "application/json":
        raise ValueError("Se esperaba una solicitud JSON.")
    size = int(environ.get("CONTENT_LENGTH") or "0")
    if not 0 < size <= max_size:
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


def _passes_csrf_check(environ):
    fetch_site = environ.get("HTTP_SEC_FETCH_SITE", "").strip().lower()
    if fetch_site == "cross-site":
        return False
    origin = environ.get("HTTP_ORIGIN", "").strip()
    if not origin:
        return True
    if origin.lower() == "null":
        return False
    host = (environ.get("HTTP_X_FORWARDED_HOST") or environ.get("HTTP_HOST") or "").split(",", 1)[0].strip().lower()
    if not host:
        return True
    try:
        parsed_origin = urlsplit(origin)
    except ValueError:
        return False
    return parsed_origin.netloc.lower() == host


def _extract_repo_from_source(source):
    if not isinstance(source, dict):
        return ""
    if source.get("repo"):
        return str(source["repo"])
    url = source.get("url") or ""
    if url:
        try:
            parts = [p for p in urlsplit(url).path.split("/") if p]
            if len(parts) >= 2:
                return f"{parts[0]}/{parts[1]}"
        except ValueError:
            pass
    return ""


def _valid_http_url(url):
    if not isinstance(url, str):
        return False
    try:
        parsed = urlsplit(url.strip())
    except ValueError:
        return False
    return parsed.scheme in {"http", "https"} and bool(parsed.netloc)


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
        try:
            card["tags"] = normalize_tags(json.loads(card.get("tags") or "[]"))
        except (ValueError, TypeError):
            card["tags"] = []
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
        if "repo" not in card["source"]:
            repo = _extract_repo_from_source(card["source"])
            if repo:
                card["source"]["repo"] = repo
        if conversation:
            message_urls = {
                item["url"] for item in card["source"].get("mensajes", [])
                if isinstance(item, dict) and item.get("url")
            }
            card["evidence"] = [url for url in json.loads(card["evidence"] or "[]") if url in message_urls]
        else:
            manual_refs = card["source"].get("manual_evidence") or []
            card["evidence"] = [url for url in manual_refs if _valid_http_url(url)]
        cards.append(card)
    return cards


def _upsert_github_thread(database, source):
    identity = source["url"].lower()
    existing = database.execute(
        "SELECT card_id FROM github_sources WHERE identity = ?", (identity,)
    ).fetchone()
    serialized = json.dumps(source, ensure_ascii=False)
    now = _utc_now()
    if existing:
        card_id = existing["card_id"]
        database.execute(
            "UPDATE github_sources SET conversation = ? WHERE card_id = ?",
            (serialized, card_id),
        )
        database.execute("UPDATE cards SET updated_at = ? WHERE id = ?", (now, card_id))
        return card_id
    demo_items = _load_demo_conversations()
    demo_max = max(demo_items, default=0)
    cursor = database.execute(
        "INSERT INTO cards(id, title, status, updated_at, tags) "
        "SELECT MAX(?, COALESCE(MAX(id), 0)) + 1, ?, 'pendiente', ?, '[]' FROM cards",
        (demo_max, source["title"][:200], now),
    )
    card_id = cursor.lastrowid
    database.execute(
        "INSERT INTO github_sources(card_id, identity, conversation) VALUES (?, ?, ?)",
        (card_id, identity, serialized),
    )
    return card_id


def _create_manual_card(database, data):
    title = data.get("title")
    reason = data.get("reason", "")
    status = data.get("status", "pendiente")
    published = data.get("published", False)
    repo = data.get("repo", "manual")
    tags = normalize_tags(data.get("tags", []))
    if (
        not isinstance(title, str) or not 0 < len(title.strip()) <= 200
        or not isinstance(reason, str) or len(reason) > 4000
        or status not in VALID_STATUSES
        or type(published) is not bool
        or not isinstance(repo, str) or len(repo.strip()) > 100
    ):
        raise ValueError("Los datos de la nueva ficha no son válidos.")
    repo_label = repo.strip() or "manual"
    demo_max = max(_load_demo_conversations(), default=0)
    now = _utc_now()
    cursor = database.execute(
        "INSERT INTO cards(id, title, reason, status, published, updated_at, tags) "
        "SELECT MAX(?, COALESCE(MAX(id), 0)) + 1, ?, ?, ?, ?, ?, ? FROM cards",
        (demo_max, title.strip(), reason.strip(), status, int(published), now, json.dumps(tags, ensure_ascii=False)),
    )
    card_id = cursor.lastrowid
    snapshot = {
        "tipo": "manual",
        "numero": card_id,
        "uid": str(uuid.uuid4()),
        "repo": repo_label,
        "title": title.strip(),
        "mensajes": [],
        "manual_evidence": [],
    }
    database.execute(
        "UPDATE cards SET source_snapshot = ? WHERE id = ?",
        (json.dumps(snapshot, ensure_ascii=False), card_id),
    )
    return card_id


def _is_newer_timestamp(incoming, existing):
    incoming_s = str(incoming or "")
    existing_s = str(existing or "")
    if not existing_s:
        return True
    if not incoming_s:
        return False
    return incoming_s >= existing_s


def _find_manual_card_by_uid(database, uid):
    if not isinstance(uid, str) or not uid.strip():
        return None
    target_uid = uid.strip().lower()
    rows = database.execute(
        "SELECT id, source_snapshot, updated_at FROM cards "
        "WHERE source_snapshot IS NOT NULL AND id NOT IN (SELECT card_id FROM github_sources)"
    )
    for row in rows:
        try:
            snap = json.loads(row["source_snapshot"])
        except (ValueError, TypeError):
            continue
        if isinstance(snap, dict) and str(snap.get("uid") or "").strip().lower() == target_uid:
            return row
    return None


def _import_backup_cards(database, raw_cards):
    if not isinstance(raw_cards, list) or len(raw_cards) > 2000:
        raise ValueError("El archivo de copia no contiene una lista válida de fichas.")
    imported = 0
    id_map = {}
    pending_superseded = []
    for item in raw_cards:
        if not isinstance(item, dict):
            raise ValueError("Formato de ficha inválido en la copia.")
        incoming_id = item.get("id")
        title = item.get("title")
        reason = item.get("reason", "")
        status = item.get("status")
        published = bool(item.get("published", False))
        source = item.get("source")
        evidence = item.get("evidence", [])
        tags = normalize_tags(item.get("tags", []))
        superseded_by = item.get("superseded_by")
        if superseded_by is not None and not _valid_card_id(superseded_by):
            superseded_by = None
        updated_at = str(item.get("updated_at") or _utc_now())
        if (
            not isinstance(title, str) or not 0 < len(title.strip()) <= 200
            or not isinstance(reason, str) or len(reason) > 4000
            or status not in VALID_STATUSES
            or not isinstance(source, dict)
            or not isinstance(evidence, list)
            or any(not isinstance(u, str) for u in evidence)
        ):
            raise ValueError("Una de las fichas de la copia no cumple las validaciones.")
        source_url = source.get("url")
        tags_json = json.dumps(tags, ensure_ascii=False)
        resolved_id = None
        should_apply_superseded = False
        if isinstance(source_url, str) and source_url.strip():
            valid_urls = {
                m["url"] for m in source.get("mensajes", [])
                if isinstance(m, dict) and isinstance(m.get("url"), str)
            }
            clean_evidence = list(dict.fromkeys(u for u in evidence if u in valid_urls))
            identity = source_url.strip().lower()
            existing = database.execute(
                "SELECT github_sources.card_id, github_sources.conversation, cards.updated_at "
                "FROM github_sources JOIN cards ON cards.id = github_sources.card_id "
                "WHERE identity = ?",
                (identity,),
            ).fetchone()
            serialized = json.dumps(source, ensure_ascii=False)
            if existing:
                card_id = existing["card_id"]
                resolved_id = card_id
                existing_source = json.loads(existing["conversation"])
                if len(source.get("mensajes", [])) >= len(existing_source.get("mensajes", [])):
                    database.execute(
                        "UPDATE github_sources SET conversation = ? WHERE card_id = ?",
                        (serialized, card_id),
                    )
                if _is_newer_timestamp(updated_at, existing["updated_at"]):
                    database.execute(
                        "UPDATE cards SET title = ?, reason = ?, status = ?, published = ?, updated_at = ?, tags = ?, superseded_by = NULL WHERE id = ?",
                        (title.strip(), reason.strip(), status, int(published), updated_at, tags_json, card_id),
                    )
                    database.execute(
                        "UPDATE github_sources SET evidence = ? WHERE card_id = ?",
                        (json.dumps(clean_evidence), card_id),
                    )
                    should_apply_superseded = status == "obsoleta" and superseded_by is not None
            else:
                demo_max = max(_load_demo_conversations(), default=0)
                cursor = database.execute(
                    "INSERT INTO cards(id, title, reason, status, published, updated_at, tags, superseded_by) "
                    "SELECT MAX(?, COALESCE(MAX(id), 0)) + 1, ?, ?, ?, ?, ?, ?, NULL FROM cards",
                    (demo_max, title.strip(), reason.strip(), status, int(published), updated_at, tags_json),
                )
                card_id = cursor.lastrowid
                resolved_id = card_id
                database.execute(
                    "INSERT INTO github_sources(card_id, identity, conversation, evidence) VALUES (?, ?, ?, ?)",
                    (card_id, identity, serialized, json.dumps(clean_evidence)),
                )
                should_apply_superseded = status == "obsoleta" and superseded_by is not None
        else:
            source_copy = dict(source)
            is_manual = source_copy.get("tipo") == "manual" or bool(source_copy.get("uid"))
            if is_manual:
                if not source_copy.get("uid"):
                    source_copy["uid"] = str(uuid.uuid4())
                source_copy["manual_evidence"] = list(dict.fromkeys(
                    u.strip() for u in evidence if _valid_http_url(u)
                ))
            snapshot = json.dumps(source_copy, ensure_ascii=False)
            existing = None
            if is_manual:
                existing = _find_manual_card_by_uid(database, source_copy["uid"])
            else:
                numero = source_copy.get("numero")
                if _valid_card_id(numero):
                    existing = database.execute(
                        "SELECT id, updated_at FROM cards WHERE id = ? "
                        "AND id NOT IN (SELECT card_id FROM github_sources)",
                        (numero,),
                    ).fetchone()
            if existing:
                resolved_id = existing["id"]
                if _is_newer_timestamp(updated_at, existing["updated_at"]):
                    database.execute(
                        "UPDATE cards SET title = ?, reason = ?, status = ?, published = ?, "
                        "source_snapshot = ?, updated_at = ?, tags = ?, superseded_by = NULL WHERE id = ?",
                        (title.strip(), reason.strip(), status, int(published), snapshot, updated_at, tags_json, existing["id"]),
                    )
                    should_apply_superseded = status == "obsoleta" and superseded_by is not None
            elif (
                not is_manual
                and _valid_card_id(source_copy.get("numero"))
                and not database.execute("SELECT 1 FROM cards WHERE id = ?", (source_copy["numero"],)).fetchone()
            ):
                resolved_id = source_copy["numero"]
                database.execute(
                    "INSERT INTO cards(id, title, reason, status, published, source_snapshot, updated_at, tags, superseded_by) "
                    "VALUES (?, ?, ?, ?, ?, ?, ?, ?, NULL)",
                    (resolved_id, title.strip(), reason.strip(), status, int(published), snapshot, updated_at, tags_json),
                )
                should_apply_superseded = status == "obsoleta" and superseded_by is not None
            else:
                demo_max = max(_load_demo_conversations(), default=0)
                cursor = database.execute(
                    "INSERT INTO cards(id, title, reason, status, published, source_snapshot, updated_at, tags, superseded_by) "
                    "SELECT MAX(?, COALESCE(MAX(id), 0)) + 1, ?, ?, ?, ?, ?, ?, ?, NULL FROM cards",
                    (demo_max, title.strip(), reason.strip(), status, int(published), snapshot, updated_at, tags_json),
                )
                resolved_id = cursor.lastrowid
                if is_manual:
                    source_copy["numero"] = resolved_id
                    database.execute(
                        "UPDATE cards SET source_snapshot = ? WHERE id = ?",
                        (json.dumps(source_copy, ensure_ascii=False), resolved_id),
                    )
                should_apply_superseded = status == "obsoleta" and superseded_by is not None
        if _valid_card_id(incoming_id) and resolved_id is not None:
            id_map[incoming_id] = resolved_id
        if should_apply_superseded and resolved_id is not None:
            pending_superseded.append((resolved_id, superseded_by))
        imported += 1

    for target_id, raw_ref in pending_superseded:
        mapped_ref = id_map.get(raw_ref, raw_ref)
        if mapped_ref != target_id and database.execute("SELECT 1 FROM cards WHERE id = ?", (mapped_ref,)).fetchone():
            database.execute("UPDATE cards SET superseded_by = ? WHERE id = ?", (mapped_ref, target_id))
    return imported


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

    if method in {"POST", "PUT", "DELETE"} and not _passes_csrf_check(environ):
        return reply({"error": "Solicitud bloqueada por protección de origen (CSRF)."}, "403 Forbidden")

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
            {"version": 1, "exported_at": _utc_now(), "cards": cards},
            extra_headers=[("Content-Disposition", 'attachment; filename="diario-decisiones.json"')],
        )

    if path == "/api/cards/new" and method == "POST":
        try:
            data = read_json(environ)
            with closing(connect()) as database, database:
                database.execute("BEGIN IMMEDIATE")
                card_id = _create_manual_card(database, data)
            return reply({"id": card_id})
        except ValueError as error:
            return reply({"error": str(error)}, "400 Bad Request")

    if path == "/api/import-backup" and method == "POST":
        try:
            data = read_json(environ, max_size=8_388_608)
            with closing(connect()) as database, database:
                database.execute("BEGIN IMMEDIATE")
                count = _import_backup_cards(database, data.get("cards"))
            return reply({"imported": count})
        except ValueError as error:
            return reply({"error": str(error)}, "400 Bad Request")

    if path in {"/api/import", "/api/refresh", "/api/propose"} and method == "POST":
        try:
            data = read_json(environ)
        except ValueError:
            return reply({"error": "La solicitud no es válida."}, "400 Bad Request")
        try:
            if path == "/api/import":
                source = import_thread(data.get("url"))
                with closing(connect()) as database, database:
                    database.execute("BEGIN IMMEDIATE")
                    card_id = _upsert_github_thread(database, source)
                return reply({"id": card_id})

            card_id = data.get("id")
            if not _valid_card_id(card_id):
                raise ValueError("El identificador de ficha no es válido.")

            if path == "/api/refresh":
                with closing(connect()) as database:
                    row = database.execute(
                        "SELECT conversation FROM github_sources WHERE card_id = ?", (card_id,)
                    ).fetchone()
                if not row:
                    return reply({"error": "No se encontró un hilo de GitHub para esta ficha."}, "404 Not Found")
                current_url = json.loads(row["conversation"]).get("url")
                source = import_thread(current_url)
                with closing(connect()) as database, database:
                    database.execute("BEGIN IMMEDIATE")
                    _upsert_github_thread(database, source)
                return reply({"id": card_id, "refreshed": True})

            if ai_provider_mode() == "toreto" and data.get("allow_model_load") is not True:
                return reply(
                    {"error": "Confirma que la torre está libre y autorizas cargar el modelo."},
                    "400 Bad Request",
                )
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
            now = _utc_now()
            database.executemany(
                "INSERT INTO cards (id, title, status, source_snapshot, updated_at, tags) VALUES (?, ?, ?, ?, ?, '[]') "
                "ON CONFLICT(id) DO UPDATE SET source_snapshot = COALESCE(cards.source_snapshot, excluded.source_snapshot)",
                [
                    (
                        item["numero"],
                        item["titulo"],
                        item["estado_esperado"],
                        json.dumps(item, ensure_ascii=False),
                        now,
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
                tags = normalize_tags(data.get("tags")) if "tags" in data else None
                has_superseded = "superseded_by" in data
                superseded_by = data.get("superseded_by") if has_superseded else None
                if has_superseded and superseded_by is not None:
                    if not _valid_card_id(superseded_by) or superseded_by == card_id:
                        raise ValueError
                repo_update = data.get("repo") if "repo" in data else None
                if repo_update is not None and (not isinstance(repo_update, str) or len(repo_update.strip()) > 100):
                    raise ValueError
                if (
                    not _valid_card_id(card_id) or not isinstance(title, str)
                    or not 0 < len(title.strip()) <= 200 or not isinstance(reason, str)
                    or len(reason) > 4000 or status not in VALID_STATUSES
                    or type(published) is not bool
                ):
                    raise ValueError
            except (TypeError, KeyError, ValueError):
                return reply({"error": "Los datos de la ficha no son válidos."}, "400 Bad Request")

            source = database.execute(
                "SELECT conversation FROM github_sources WHERE card_id = ?", (card_id,)
            ).fetchone()
            snap_row = database.execute(
                "SELECT source_snapshot FROM cards WHERE id = ?", (card_id,)
            ).fetchone()
            if not snap_row:
                return reply({"error": "Ficha desconocida."}, "404 Not Found")

            snapshot_obj = json.loads(snap_row["source_snapshot"]) if snap_row["source_snapshot"] else None
            is_manual_card = source is None and isinstance(snapshot_obj, dict) and snapshot_obj.get("tipo") == "manual"
            snapshot_dirty = False

            if "evidence" in data:
                evidence = data["evidence"]
                if source:
                    valid_urls = {item["url"] for item in json.loads(source["conversation"])["mensajes"]}
                    if not isinstance(evidence, list) or any(
                        not isinstance(url, str) or url not in valid_urls for url in evidence
                    ):
                        return reply({"error": "La evidencia debe pertenecer al hilo importado."}, "400 Bad Request")
                    database.execute(
                        "UPDATE github_sources SET evidence = ? WHERE card_id = ?",
                        (json.dumps(list(dict.fromkeys(evidence))), card_id),
                    )
                elif is_manual_card:
                    if not isinstance(evidence, list) or any(not _valid_http_url(url) for url in evidence):
                        return reply({"error": "Las referencias deben ser enlaces HTTP/HTTPS válidos."}, "400 Bad Request")
                    snapshot_obj["manual_evidence"] = list(dict.fromkeys(u.strip() for u in evidence))
                    snapshot_dirty = True
                else:
                    if not isinstance(evidence, list) or len(evidence) > 0:
                        return reply({"error": "La evidencia debe pertenecer al hilo importado."}, "400 Bad Request")

            if is_manual_card and repo_update is not None:
                snapshot_obj["repo"] = repo_update.strip() or "manual"
                snapshot_obj["title"] = title.strip()
                snapshot_dirty = True

            fields = ["title = ?", "reason = ?", "status = ?", "published = ?", "updated_at = ?"]
            params = [title.strip(), reason.strip(), status, published, _utc_now()]
            if tags is not None:
                fields.append("tags = ?")
                params.append(json.dumps(tags, ensure_ascii=False))
            if has_superseded:
                fields.append("superseded_by = ?")
                params.append(superseded_by if status == "obsoleta" else None)
            elif status != "obsoleta":
                fields.append("superseded_by = NULL")
            if snapshot_dirty:
                fields.append("source_snapshot = ?")
                params.append(json.dumps(snapshot_obj, ensure_ascii=False))
            params.append(card_id)

            database.execute(f"UPDATE cards SET {', '.join(fields)} WHERE id = ?", params)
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
