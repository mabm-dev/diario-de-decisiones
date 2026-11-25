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

Python y SQLite para el prototipo, la API de GitHub para importar conversaciones y Toreto para coordinar la generación de fichas con llama-swap.

## Caso para la demo

El archivo [conversaciones.json](demo/conversaciones.json) contiene tres conversaciones ficticias y el estado esperado de cada una. El caso pendiente también comprueba si la aplicación distingue entre una propuesta y una decisión confirmada.

## Ejecutar el prototipo

Requiere Python 3.10 o posterior. Desde la carpeta del proyecto, ejecuta `python app.py` y abre [el diario local](http://127.0.0.1:8000).

Carga las conversaciones de demo. Puedes consultar sus mensajes, editar y publicar fichas, y buscar las publicadas por título, motivo o estado. SQLite guarda los cambios entre ejecuciones. Cargar otra vez la demo conserva las fichas editadas.

## Probar con conversaciones reales

Pega la URL de un issue o PR público y pulsa **Importar de GitHub**. Se crea un borrador con el hilo y sus enlaces. En un PR se incluyen los comentarios de conversación, las revisiones y el evento de fusión cuando exista. Quedan fuera los comentarios sobre líneas del diff. Si vuelves a importar el mismo enlace, se actualiza la conversación y se conserva la ficha.

### Usar el gestor de GPU de Toreto

El diario requiere una instancia de Toreto con la ruta autenticada `POST /cerebro/diario/ficha`.
Configura la URL base del panel y su token de API en el entorno del diario.

```powershell
$env:DIARIO_TORETO_URL = '<URL base del panel de Toreto>'
python app.py
```

Proporciona el token mediante `DIARIO_TORETO_TOKEN`. Al pulsar **Proponer ficha con IA**, comprueba en el panel que la torre está libre y confirma que autorizas la carga de Gemma.

Toreto mantiene el turno de GPU durante toda la petición, comprueba que llama-swap no tenga modelos activos y solicita `google/gemma-4-12b-qat`. Si el turno está ocupado, rechaza la ficha. El diario no se conecta directamente a llama-swap. Los trabajos lanzados por fuera de Toreto requieren que compruebes aparte qué está en marcha. La importación desde GitHub requiere Internet.

Dos casos para la prueba manual:

- [Issue abierto sobre deshabilitar pull requests](https://github.com/cli/cli/issues/15093). Comprueba si la discusión contiene un acuerdo antes de aceptar el estado propuesto.
- [PR fusionado que incorpora una evaluación de informes de errores](https://github.com/cli/cli/pull/15149). Comprueba que la ficha identifica el cambio adoptado y que sus enlaces respaldan lo que afirma.
