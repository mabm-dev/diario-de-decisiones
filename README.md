# Diario de decisiones

Una aplicación que recupera decisiones técnicas de issues y pull requests de GitHub. Sirve para encontrar qué se acordó, por qué y dónde se discutió.

## Primera versión

1. Importar issues, pull requests y comentarios de un repositorio público.
2. Pedir al modelo que proponga fichas con la decisión, su motivo, el estado y enlaces a los mensajes que la respaldan.
3. Revisar y editar las fichas antes de publicarlas.
4. Buscar entre las fichas publicadas y abrir las fuentes desde los resultados.

## Criterios de aceptación

- Una propuesta sin acuerdo explícito se muestra como pendiente.
- Si el motivo no consta en la conversación, el campo queda vacío.
- Los enlaces de evidencia apuntan a mensajes importados.
- Repetir la importación actualiza los hilos existentes sin duplicarlos.

## Tecnologías

Python y SQLite para el prototipo, la API de GitHub para importar conversaciones y Ollama para generar fichas en el equipo.

## Caso para la demo

El archivo [conversaciones.json](demo/conversaciones.json) contiene tres conversaciones ficticias y el estado esperado de cada una. El caso pendiente también comprueba si la aplicación distingue entre una propuesta y una decisión confirmada.

## Ejecutar el prototipo

Requiere Python 3.10 o posterior. Desde la carpeta del proyecto, ejecuta `python app.py` y abre [el diario local](http://127.0.0.1:8000).

Carga las conversaciones de demo. Puedes consultar sus mensajes, editar y publicar fichas, y buscar las publicadas por título, motivo o estado. SQLite guarda los cambios entre ejecuciones. Cargar otra vez la demo conserva las fichas editadas.

## Probar con conversaciones reales

Pega la URL de un issue o PR público y pulsa **Importar de GitHub**. Se crea un borrador con el hilo y sus enlaces. En un PR se incluyen los comentarios de conversación, las revisiones y el evento de fusión cuando exista. Quedan fuera los comentarios sobre líneas del diff. Si vuelves a importar el mismo enlace, se actualiza la conversación y se conserva la ficha.

### Activar la IA local en Windows

1. Instala [Ollama para Windows](https://ollama.com/download/windows).
2. Si Ollama se abrió en la bandeja del sistema, ciérralo. En PowerShell, arranca el servidor con las funciones de nube desactivadas:

   ```powershell
   $env:OLLAMA_NO_CLOUD = '1'
   ollama serve
   ```

3. En otra ventana de PowerShell, desde la carpeta del proyecto:

   ```powershell
   ollama pull qwen2.5:3b
   python app.py
   ```

4. Abre el diario, importa un hilo y pulsa **Proponer ficha con IA**. Revisa las citas y corrige la propuesta antes de guardarla o publicarla.

La descarga inicial del modelo y la importación desde GitHub requieren conexión a Internet. La generación de fichas se ejecuta en el equipo mediante Ollama en `127.0.0.1:11434` y no requiere clave API. Para usar otro modelo local con salida JSON, descárgalo y configura `DIARIO_AI_MODEL` antes de arrancar la aplicación.

Dos casos para la prueba manual:

- [Issue abierto sobre deshabilitar pull requests](https://github.com/cli/cli/issues/15093). Comprueba si la discusión contiene un acuerdo antes de aceptar el estado propuesto.
- [PR fusionado que incorpora una evaluación de informes de errores](https://github.com/cli/cli/pull/15149). Comprueba que la ficha identifica el cambio adoptado y que sus enlaces respaldan lo que afirma.
