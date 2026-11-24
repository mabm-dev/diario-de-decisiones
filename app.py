import argparse
import json
import sqlite3
from contextlib import closing
from pathlib import Path
from wsgiref.simple_server import make_server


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
    return database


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

    if path != "/api/cards":
        return reply({"error": "Ruta desconocida."}, "404 Not Found")

    conversations = {
        thread["numero"]: thread
        for thread in json.loads(DEMO.read_text(encoding="utf-8"))
    }
    with closing(connect()) as database, database:
        if method == "GET":
            rows = database.execute("SELECT * FROM cards ORDER BY id")
            return reply([dict(row, source=conversations[row["id"]]) for row in rows])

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
                size = int(environ.get("CONTENT_LENGTH") or "0")
                if not 0 < size <= 32768:
                    raise ValueError
                data = json.loads(environ["wsgi.input"].read(size))
                card_id, title, reason, status, published = (
                    data[key] for key in ("id", "title", "reason", "status", "published")
                )
                if (
                    type(card_id) is not int or not isinstance(title, str)
                    or not 0 < len(title.strip()) <= 200 or not isinstance(reason, str)
                    or len(reason) > 4000 or status not in ("confirmada", "pendiente")
                    or type(published) is not bool
                ):
                    raise ValueError
            except (TypeError, KeyError, ValueError):
                return reply({"error": "Los datos de la ficha no son válidos."}, "400 Bad Request")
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
