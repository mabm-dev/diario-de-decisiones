# Diario de decisiones

Una aplicación portable que recupera decisiones técnicas de issues y pull requests de GitHub. Sirve para encontrar qué se acordó, por qué y dónde se discutió, tanto en local desde un portátil como desplegada en un servidor.

## Primera versión

1. Importar issues, pull requests y comentarios de un repositorio de GitHub.
2. Pedir al modelo que proponga fichas con la decisión, su motivo, el estado y enlaces a los mensajes que la respaldan.
3. Revisar, editar (incluidas las citas de evidencia), descartar o publicar las fichas.
4. Buscar y filtrar entre las fichas publicadas, abrir las fuentes desde los resultados y exportar el diario en JSON.

## Criterios de aceptación

- Una propuesta sin acuerdo explícito se muestra como pendiente.
- Si el motivo no consta en la conversación, el campo queda vacío.
- Los enlaces de evidencia apuntan a mensajes importados.
- Repetir la importación actualiza los hilos existentes sin duplicarlos.

## Tecnologías

Aplicación autocontenida sin dependencias externas: **Python 3.10+** (servidor WSGI multihilo con la librería estándar), **SQLite** (un único archivo `.sqlite3` portable), **HTML/JS vanilla** en el cliente y lanzador de escritorio opcional en **C# / WebView2** ([desktop/](desktop/)). Se conecta a la API REST de GitHub y soporta tanto **Toreto** (turno de GPU con `llama-swap`) como cualquier proveedor compatible con **OpenAI Chat Completions**.

## Caso para la demo

El archivo [conversaciones.json](demo/conversaciones.json) contiene tres conversaciones ficticias y el estado esperado de cada una. El caso pendiente también comprueba si la aplicación distingue entre una propuesta y una decisión confirmada.

## Uso portable (portátil o servidor)

### 1. En el portátil (Windows, macOS o Linux)

Requiere Python 3.10 o posterior (sin `pip install`):

```bash
python app.py
```

Abre [http://127.0.0.1:8000](http://127.0.0.1:8000). Si quieres guardar tu configuración sin exportar variables cada vez, copia `.env.example` a `.env` y rellena los campos que necesites. También puedes pasar argumentos directos:

```bash
python app.py --host 127.0.0.1 --port 8080 --db ./mi-diario.sqlite3
```

### 2. En un servidor (Docker Compose)

1. Copia `.env.example` a `.env` y configura `DIARIO_PASSWORD` (recomendado si es accesible en red) junto con `DIARIO_TORETO_URL`/`DIARIO_TORETO_TOKEN` o `OPENAI_API_KEY`, y opcionalmente `GITHUB_TOKEN`.
2. Levanta el servicio:

```bash
docker compose up -d
```

Los datos se guardan en `./data/diario.sqlite3`. Como es un único archivo SQLite, puedes moverlo directamente entre tu portátil y el servidor o descargar copias desde el botón **Exportar JSON** (`/api/export`).

### 3. En un servidor (sin Docker)

```bash
DIARIO_HOST=0.0.0.0 DIARIO_PORT=8000 DIARIO_DB=/var/lib/diario/diario.sqlite3 DIARIO_PASSWORD=tu-clave python app.py
```

Incluye el endpoint `/health` (sin autenticación) para *healthchecks* de Docker o proxies inversos (Caddy, Nginx, Traefik).

### 4. Aplicación de escritorio portable para Windows

El código de la ventana WebView2 está en [desktop/](desktop/) y las [Releases de GitHub](https://github.com/mabm-dev/diario-de-decisiones/releases) publican automáticamente el paquete `diario-de-decisiones-windows-x64-portable.zip` (con `Diario de decisiones.exe`, las DLL de WebView2, los archivos de la app y **Python 3.12 embebido**, sin instalar nada). Funciona en dos modos:

- **Modo local portable**: descomprime el ZIP y abre `Diario de decisiones.exe`. Detecta automáticamente `app.py`, el Python embebido (`python\python.exe`) o el del sistema, y lee `.env` (manteniendo compatibilidad con el token DPAPI previo si existe).
- **Modo cliente hacia el servidor**: ejecuta `Diario de decisiones.exe --url https://tu-servidor` o define `DIARIO_SERVER_URL` en el `.env` junto al ejecutable.

Para compilar localmente una carpeta portable:

```powershell
desktop/compilar.ps1 -WebView2SdkPath "<ruta-sdk-webview2>" -BundleApp
```

## Probar con conversaciones reales

Pega la URL de un issue o PR de GitHub y pulsa **Importar de GitHub**. Se crea un borrador con el hilo y sus enlaces. En un PR se incluyen los comentarios de conversación, las revisiones relevantes (con texto o cambio de estado) y el evento de fusión cuando exista. Quedan fuera los comentarios sobre líneas del diff. Si vuelves a importar el mismo enlace, se actualiza la conversación y se conserva la ficha.

Desde cada borrador importado puedes marcar o desmarcar qué mensajes del hilo se citan como evidencia, o pulsar **Proponer ficha con IA** para rellenar una propuesta inicial y revisarla antes de guardar o publicar.

### Proveedores de IA soportados

- **Toreto (gestor de GPU)**: configura `DIARIO_TORETO_URL` y `DIARIO_TORETO_TOKEN`. Usa `POST /cerebro/diario/ficha`, solicita confirmación antes de cargar el modelo en GPU y respeta el bloqueo `409` si la torre está ocupada.
- **OpenAI o servidor compatible**: si `DIARIO_TORETO_URL` está vacío y configuras `OPENAI_API_KEY`, llama a `OPENAI_BASE_URL` (por defecto OpenAI) con *Structured Outputs* (`json_schema`) y el modelo indicado en `DIARIO_AI_MODEL`.

### Variables de entorno

| Variable | Obligatoria | Predeterminado | Uso |
| --- | --- | --- | --- |
| `DIARIO_HOST` | No | `127.0.0.1` | Interfaz de escucha (`0.0.0.0` en servidor). |
| `DIARIO_PORT` / `PORT` | No | `8000` | Puerto HTTP. |
| `DIARIO_DB` | No | `./diario.sqlite3` | Ruta al archivo SQLite (crea carpetas padre automáticamente). |
| `DIARIO_ENV_FILE` | No | `./.env` | Ruta alternativa al archivo `.env`. |
| `DIARIO_SERVER_URL` | No | — | Solo app de escritorio: URL remota del servidor del diario. |
| `DIARIO_USER` | No | `admin` | Usuario para HTTP Basic Auth cuando `DIARIO_PASSWORD` está definido. |
| `DIARIO_PASSWORD` | No | — | Si se define, protege la app y la API con HTTP Basic Auth (excepto `/health`). |
| `GITHUB_TOKEN` | No | — | Aumenta el límite de la API de GitHub (de 60 a 5.000 req/h) y permite repos privados. |
| `DIARIO_TORETO_URL` | Solo para Toreto | — | URL base del panel de Toreto (`POST /cerebro/diario/ficha`). |
| `DIARIO_TORETO_TOKEN` | No | — | Token Bearer para autenticar las peticiones a Toreto. |
| `OPENAI_API_KEY` | Solo para OpenAI | — | Habilita el proveedor compatible con OpenAI si Toreto no está configurado. |
| `DIARIO_AI_MODEL` | No | `gpt-4.1-mini` | Modelo compatible con *Structured Outputs* (`json_schema`). |
| `OPENAI_BASE_URL` | No | `https://api.openai.com/v1` | URL base alternativa (Ollama, LM Studio, proxy compatible). |

Dos casos para la prueba manual:

- [Issue abierto sobre deshabilitar pull requests](https://github.com/cli/cli/issues/15093). Comprueba si la discusión contiene un acuerdo antes de aceptar el estado propuesto.
- [PR fusionado que incorpora una evaluación de informes de errores](https://github.com/cli/cli/pull/15149). Comprueba que la ficha identifica el cambio adoptado y que sus enlaces respaldan lo que afirma.

## Tests

Ejecuta la suite de pruebas (sin dependencias externas):

```bash
python -m unittest discover -s tests -v
```
