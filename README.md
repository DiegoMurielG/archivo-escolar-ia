# Archivo Escolar IA

Aplicación de Windows que organiza documentos escolares por ti. Está pensada para personas mayores: botones grandes, textos claros y siempre con opción de **deshacer**. Todo se procesa en tu computadora; los documentos no se envían a internet.

> Estado: prototipo en pruebas (v0.9).

## Qué hace

- Lee PDF, Word (`.docx`), Excel (`.xlsx` y `.xls`), PowerPoint (`.pptx`), texto (`.txt`, `.csv`, `.md`) e imágenes (`.png`, `.jpg`, `.jpeg`, `.tif`, `.tiff`, `.bmp`). Los PDF escaneados y las imágenes se leen con OCR.
- Propone una carpeta para cada documento según su contenido y su nombre (planeación, gestión administrativa, alumnado, etc.).
- Detecta plantillas vacías y duplicados exactos (los duplicados no se mueven).
- Recuerda lo que ya analizó, así que reorganizar es mucho más rápido.
- Aprende de tus correcciones: si cambias la categoría de un documento, lo aplica a otros muy parecidos.
- Puede organizar solo los documentos nuevos (opcional).
- Todo movimiento se puede deshacer.

## Requisitos

- Windows 10 (1809) o posterior; se recomienda Windows 11.
- Para la IA local y el OCR acelerado se necesita un PC Copilot+ con NPU (Windows AI: modelo de lenguaje Phi Silica y reconocimiento de texto). Sin NPU la app sigue funcionando con las reglas por palabras clave y con el OCR clásico de Windows, que necesita el idioma de OCR en español instalado.
- Para compilar desde el código: .NET 10 SDK y Visual Studio con soporte para aplicaciones WinUI 3.

## Cómo usarla

1. **Elige tu carpeta de trabajo** con «Seleccionar o cambiar carpeta». La app crea dentro `Por organizar`, `Organizados` y `Papelera`.
2. **Copia tus documentos** a `Por organizar`. La pantalla de inicio muestra cuántos hay esperando.
3. Pulsa **«Analizar y revisar»**. Verás los documentos que necesitan atención (marcados con ⚠), puedes cambiar la categoría de cualquiera y buscar por nombre. Activa «Mostrar todos los documentos» para verlos todos.
4. Pulsa **«Guardar organización»**. Los documentos se mueven a `Organizados/<categoría>`.
5. Si algo no te gusta, usa **«Deshacer última organización»**.

Otras opciones de la pantalla de inicio:

- **«Organizar todo automáticamente»**: organiza todo sin revisión previa (pide confirmación y se puede deshacer).
- **«Reorganizar lo ya organizado»**: vuelve a aplicar las reglas actuales a lo que ya está en `Organizados`.

### Dónde queda cada documento

- `Organizados/<categoría>`: documentos cumplimentados.
- `Organizados/<categoría>/Plantillas`: plantillas vacías (se puede desactivar).
- `Organizados/<categoría>/<año>`: si activas separar por año.
- `Papelera/<fecha>`: documentos antiguos enviados a la papelera (se borran definitivamente al pasar los días configurados).
- Si ya existe un archivo con el mismo nombre se agrega `(2)`, `(3)`…; nunca se sobrescribe nada.

## Cómo decide la categoría

1. **Reglas por palabras clave.** Cada categoría tiene palabras o frases con un peso. Se suman los pesos de las coincidencias en el nombre y el contenido. Si ninguna categoría llega al mínimo (`MinScore`), o dos empatan, el documento va a Pendientes.
2. **Lo aprendido de tus correcciones**, si el documento se parece mucho a uno que ya corregiste (misma extensión y nombre y encabezado casi iguales). Tiene prioridad sobre las reglas.
3. **IA local (NPU)**, solo para los documentos que quedaron en Pendientes y tienen texto suficiente. Elige una categoría usando la descripción de cada una.

Cada propuesta lleva una confianza: **Alta**, **Media** o **Baja** (⚠ revisar) y el motivo de la decisión.

## Configuración

### Pantalla de Configuración

| Opción | Qué hace | Por defecto |
|---|---|---|
| Plantillas vacías | Guardarlas en una subcarpeta `Plantillas` o mezclarlas | Subcarpeta |
| Separar por año | Subcarpeta por año de modificación | No |
| Leer texto de imágenes y PDF escaneados (OCR) | Activa el OCR (más lento) | Sí |
| Recordar el análisis | Guarda el análisis de cada documento para reorganizar más rápido | Sí |
| IA local (NPU) | Usa la IA para lo que las reglas no logran clasificar | Sí |
| Aprender de mis correcciones | Reutiliza tus correcciones en documentos parecidos | Sí |
| Organizar automáticamente los documentos nuevos | Ver más abajo | No |
| Copia de seguridad antes de organizar | Copia los documentos antes de moverlos (usa espacio en disco) | No |
| Enviar a la papelera los documentos antiguos | Manda a la papelera los modificados en el año límite o antes | No |
| Año límite / Días en la papelera | Año de corte y días antes del borrado definitivo | 2005 / 30 |
| Exigencia para clasificar | Puntos mínimos (`MinScore`); más alto = más documentos van a Pendientes | 3 |

Botones: editar reglas por categoría (editor visual con palabras, pesos y descripción, y prueba con un documento), editar reglas en el Bloc de notas y recargarlas, importar y exportar la configuración, restaurar las reglas originales, estado de IA y OCR, probar la lectura de un documento escaneado, borrar la memoria de análisis, olvidar lo aprendido, abrir y vaciar la papelera.

### Opciones avanzadas (archivo `configuracion.json`)

| Opción | Qué hace | Por defecto |
|---|---|---|
| `PendingCategory` | Nombre de la categoría de pendientes | `10 Pendientes de revisión` |
| `TemplatesFolderName` | Nombre de la subcarpeta de plantillas | `Plantillas` |
| `LlmMaxDocs` | Máximo de consultas a la IA por análisis | 500 |
| `OcrMaxPages` | Páginas de un PDF escaneado que se leen con OCR | 1 |
| `BackupFolder` | Carpeta de las copias de seguridad (vacío = `ArchivoEscolarIA/Copias` en tu carpeta de usuario) | vacío |
| `AutoOrganizeQuietSeconds` | Segundos sin cambios antes de organizar automáticamente | 30 |
| `DebugDelayMs` | Pausa por documento al mover, solo para probar la recuperación | 0 |
| `Categories` | Categorías con sus palabras clave, pesos y descripción | 9 categorías |

## Organización automática (opcional)

Con la app abierta y la opción activada, cuando los archivos nuevos de `Por organizar` llevan unos segundos sin cambiar, se organizan solos. Solo se mueven los de confianza Alta o Media. Se quedan sin mover los de confianza Baja, los que irían a Pendientes o a la papelera, los duplicados y los archivos que siguen abiertos o copiándose. Solo actúa cuando estás en la pantalla de inicio. Al terminar se muestra cuántos se organizaron y se puede deshacer.

## Deshacer, papelera y copia de seguridad

- Cada organización queda en un registro; «Deshacer última organización» devuelve los documentos a su lugar.
- Si la app se cierra a medias, al abrirla de nuevo detecta lo que ya se movió y pregunta si quieres devolverlo.
- Los documentos antiguos van a `Papelera/<fecha>` y se borran solos pasados los días configurados.
- Con la copia de seguridad activada, un documento cuya copia falle no se mueve.

## Datos y privacidad

Los documentos nunca salen de tu computadora. La configuración, el aprendizaje, la memoria de análisis, los registros de deshacer y los registros de errores se guardan en `%LOCALAPPDATA%\ArchivoEscolarIA` (Windows puede redirigirlo si la app está empaquetada). El archivo `app.log` registra errores, y los documentos que no se pudieron mover quedan listados en `errores_<fecha>.txt`. El botón de exportar crea un CSV con nombres de archivo (no su contenido): revísalo antes de compartirlo.

## Compilar desde el código

1. Instala el .NET 10 SDK y Visual Studio con soporte para WinUI 3.
2. Abre `ArchivoEscolarIA.slnx`.
3. Proyectos: `ArchivoEscolar.Desktop` (interfaz WinUI 3), `src/ArchivoEscolar.Core` (lectura, clasificación y movimiento de documentos) y `src/ArchivoEscolar.Cli` (proyecto de línea de comandos).
4. No subas documentos reales, bases de datos ni certificados `.pfx` al repositorio.
