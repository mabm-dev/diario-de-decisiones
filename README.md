# Diario de decisiones

Una aplicación portable para Windows (un único `DiarioDeDecisiones.exe` nativo en C# + WPF) y modo servidor opcional (Python + SQLite + Docker) que recupera decisiones técnicas de issues y pull requests de GitHub. Sirve para encontrar qué se acordó, por qué y dónde se discutió.

## Qué permite hacer

1. **Importar desde GitHub o crear manualmente**: importa por URL individual, por repositorio (`owner/repo`, con filtro por estado y etiqueta) o crea decisiones manuales (**+ Nueva ficha**). En los Pull Requests se incluyen comentarios generales, revisiones, comentarios inline del diff (`archivo:línea`) y el evento de fusión; además puedes **Actualizar hilo** en un clic sin duplicar fichas ni perder ediciones.
2. **Asistencia IA flexible**:
   - **Copiar consulta IA + Importar respuesta IA** (al estilo de *Eliminity*): copia el hilo con las instrucciones y el esquema JSON para pegarlo en cualquier sesión de IA que ya tengas abierta, sin API ni GPU; al pegar la respuesta, la app valida los campos y verifica que las citas existan en el hilo.
   - **Proponer con IA directo** (opcional): soporta **Toreto** (con confirmación de turno/carga de GPU) o cualquier proveedor compatible con **OpenAI** (*Structured Outputs*).
3. **Revisar, citar y organizar**: editar citas manualmente con checkboxes por mensaje (resaltando los citados en verde, con autor, evento y fecha), añadir etiquetas (`tags`), gestionar el ciclo de vida (`pendiente`, `confirmada`, `obsoleta`), filtrar por fase, estado y repositorio, y exportar decisiones a **Markdown / ADR** (`docs/decisions/0001-....md`).
4. **Portátil y servidor con sincronización**:
   - Abre y guarda diarios `.json` locales (con lista de **Recientes**), cambia desde **Ajustes…** a **Modo servidor**, o pulsa **Sincronizar** para fusionar bidireccionalmente tu archivo local con el servidor respetando siempre las ediciones más recientes (`updated_at`).

## Criterios de aceptación

- Una propuesta sin acuerdo explícito se muestra como pendiente.
- Si el motivo no consta en la conversación, el campo queda vacío.
- Los enlaces de evidencia apuntan a mensajes importados.
- Repetir la importación actualiza los hilos existentes sin duplicarlos.

## App portátil de Windows (un único `.exe`)

En Windows x64, descarga y abre **`DiarioDeDecisiones.exe`** con doble clic desde las [Releases de GitHub](https://github.com/mabm-dev/diario-de-decisiones/releases). Es autocontenido (incluye .NET, sin Python, sin servidor local y sin DLLs sueltas).

Para compilarlo desde el código fuente (.NET 9 SDK en Windows):

```powershell
dotnet publish src/DiarioDeDecisiones/DiarioDeDecisiones.csproj -c Release -p:PublishProfile=PortableWindowsX64
```

El ejecutable queda en `dist/portable/DiarioDeDecisiones.exe`. Admite argumentos opcionales:

- `DiarioDeDecisiones.exe --url https://tu-servidor` (abre conectado al servidor).
- `DiarioDeDecisiones.exe --file C:\ruta\mi-diario.json` (abre un diario local concreto).

## Modo servidor opcional (Docker o Python)

Si quieres compartir o centralizar el diario en un servidor y conectarte desde el `.exe` del portátil o desde cualquier navegador:

### Con Docker Compose

1. Copia `.env.example` a `.env` y configura `DIARIO_PASSWORD` (recomendado si es accesible en red) junto con `GITHUB_TOKEN` y, opcionalmente, `DIARIO_TORETO_URL`/`DIARIO_TORETO_TOKEN` o `OPENAI_API_KEY`.
2. Levanta el servicio:

```bash
docker compose up -d
```

### Sin Docker (Python 3.10+, sin `pip install`)

```bash
DIARIO_HOST=0.0.0.0 DIARIO_PORT=8000 DIARIO_DB=/var/lib/diario/diario.sqlite3 DIARIO_PASSWORD=tu-clave python app.py
```

Incluye `/health` (sin autenticación) para *healthchecks*, protección CSRF (`Origin` / `Sec-Fetch-Site`), HTTP Basic Auth opcional, `/api/export` y `/api/import-backup`.

### Variables de entorno (modo servidor / `.env`)

| Variable | Obligatoria | Predeterminado | Uso |
| --- | --- | --- | --- |
| `DIARIO_HOST` | No | `127.0.0.1` | Interfaz de escucha (`0.0.0.0` en servidor). |
| `DIARIO_PORT` / `PORT` | No | `8000` | Puerto HTTP. |
| `DIARIO_DB` | No | `./diario.sqlite3` | Ruta al archivo SQLite (crea carpetas padre automáticamente). |
| `DIARIO_ENV_FILE` | No | `./.env` | Ruta alternativa al archivo `.env`. |
| `DIARIO_USER` | No | `admin` | Usuario para HTTP Basic Auth cuando `DIARIO_PASSWORD` está definido. |
| `DIARIO_PASSWORD` | No | — | Si se define, protege la app y la API con HTTP Basic Auth (excepto `/health`). |
| `GITHUB_TOKEN` | No | — | Aumenta el límite de la API de GitHub (de 60 a 5.000 req/h) y permite repos privados. |
| `DIARIO_TORETO_URL` | Solo para Toreto | — | URL base del panel de Toreto (`POST /cerebro/diario/ficha`). |
| `DIARIO_TORETO_TOKEN` | No | — | Token Bearer para autenticar las peticiones a Toreto. |
| `OPENAI_API_KEY` | Solo para OpenAI | — | Habilita el proveedor compatible con OpenAI si Toreto no está configurado. |
| `DIARIO_AI_MODEL` | No | `gpt-4.1-mini` | Modelo compatible con *Structured Outputs* (`json_schema`). |
| `OPENAI_BASE_URL` | No | `https://api.openai.com/v1` | URL base alternativa (Ollama, LM Studio, proxy compatible). |

## Tests y CI

La CI corre automáticamente en el runner propio del CT 102 (`[self-hosted, diario-ci]`) en [ci.yml](.github/workflows/ci.yml). Para ejecutar los tests localmente:

```bash
python -m unittest discover -s tests -v
```

Y para la lógica C# de la app WPF (en Windows con .NET 9 SDK):

```powershell
dotnet run --project tests/DiarioDeDecisiones.Tests
```
