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

## Tecnologías propuestas

Laravel, Blade y MySQL para la aplicación. API de GitHub para importar conversaciones y un proveedor de IA configurable para extraer las fichas.

## Caso para la demo

El archivo [conversaciones.json](demo/conversaciones.json) contiene tres conversaciones ficticias y el estado esperado de cada una. El caso pendiente también comprueba si la aplicación distingue entre una propuesta y una decisión confirmada.

## Ejecutar el prototipo

Requiere Python 3.10 o posterior. Desde la carpeta del proyecto, ejecuta `python app.py` y abre [el diario local](http://127.0.0.1:8000).

Carga las conversaciones de demo. Puedes consultar sus mensajes, editar y publicar fichas, y buscar las publicadas por título, motivo o estado. SQLite guarda los cambios entre ejecuciones. Cargar otra vez la demo conserva las fichas editadas.

El prototipo usa las etiquetas del JSON para preparar las fichas de demo. La importación desde GitHub y la extracción con IA quedan pendientes. Laravel y MySQL siguen como tecnologías propuestas para el MVP completo.
