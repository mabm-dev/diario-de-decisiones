FROM python:3.12-slim

ENV PYTHONDONTWRITEBYTECODE=1 \
    PYTHONUNBUFFERED=1 \
    DIARIO_HOST=0.0.0.0 \
    DIARIO_PORT=8000 \
    DIARIO_DB=/data/diario.sqlite3

WORKDIR /app

COPY app.py integrations.py index.html app.js ./
COPY demo ./demo

RUN useradd --create-home --uid 10001 appuser \
    && mkdir -p /data \
    && chown -R appuser:appuser /app /data

USER appuser

VOLUME ["/data"]
EXPOSE 8000

HEALTHCHECK --interval=30s --timeout=5s --start-period=5s --retries=3 \
  CMD python -c "import os, urllib.request; urllib.request.urlopen(f'http://127.0.0.1:{os.environ.get(\"DIARIO_PORT\", \"8000\")}/health', timeout=3)" || exit 1

CMD ["python", "app.py"]
