# Cambios

Lo que cambia en cada versión de PersonalHub (API, Worker y web). El formato sigue [Keep a Changelog](https://keepachangelog.com/es-ES/1.1.0/) y las versiones, [SemVer](https://semver.org/lang/es/). Cómo se publica una versión: [docs/devops/go-live.md](docs/devops/go-live.md#versiones).

## [Sin publicar]

## [1.6.1] - 2027-01-01

API, Worker y web. Sale de una auditoría de integridad, seguridad, confiabilidad, escalabilidad y documentación. Trae la migración `IndiceDeSaldosConDuenio`, que rehace un índice de los asientos sin tocar datos. No pide configuración nueva.

### Seguridad

- Un Excel preparado a propósito ya no puede tumbar la API: las fórmulas no se calculan, se lee el valor que dejó Excel, y un archivo con demasiadas celdas se rechaza antes de abrirlo.
- Una copia de Bluecoins preparada a propósito ya no puede ocupar el servidor: cada valor tiene un máximo de 100 KB y leerla, de 20 segundos.

### Corregido

- **Bluecoins.** Editar o anular un movimiento, o deshacer una importación, justo mientras se preparaba el envío dejaba la web y el celular distintos para siempre. Ahora se reintenta a los dos minutos con lo último.
- **Bluecoins.** Después de un envío fallido, «Sincronizar ahora» daba por recibido un envío anterior que el celular aún no tenía. Y los reintentos ya no desplazan las copias originales del celular.
- **Importar.** Dos cuentas o categorías que solo se distinguen por una tilde ya no se confunden. Un monto de banco con tres decimales («1.234») queda como línea inválida en lugar de entrar como 1.23. Un monto o una categoría que no cabe también, en lugar de un error.
- **Presupuestos y Transacciones.** Un reembolso cuenta en el detalle del presupuesto, en su gráfico diario y en el neto del día, igual que ya contaba en lo gastado.
- Una transferencia a la que se le quitó la comisión vuelve a poder enviarse a Bluecoins.
- Un servidor de correo que no responde ya no detiene los demás correos.
- Siete errores que salían con un mensaje genérico ahora dicen qué pasó.

### Cambiado

- Los saldos leen solo los asientos de la persona, no los de todos. El Worker hace una consulta para saber a quién le toca Bluecoins, en lugar de varias por persona.
- Una tarea del Worker que falla espera un minuto antes de repetirse.
- El contenedor del Worker sube su límite de memoria de 256 MB a 456 MB (`APP_MEM_LIMIT=456m` en el pipeline de Mercury).
- La documentación de eventos, tiempo real, importación, despliegue y puesta en marcha describe lo que hay hoy.

## [1.6.0] - 2027-01-01

API, Worker y web. Trae las migraciones `ImportTemplate`, `ImportSendsToBluecoins` e `ImportUndo`, que solo admiten un formato y un estado más y añaden dos columnas en `import_sessions`. La API y el Worker se despliegan antes que la web. No pide configuración nueva.

### Añadido

- **Integraciones → Descargar plantilla.** Un Excel con las cuentas y categorías de la persona en listas desplegables. Se llena una fila por movimiento, también las transferencias, y se sube en la misma pantalla. Cada fila que no se puede usar dice por qué. Los demás formatos de importación no cambian.
- **Enviar también a Bluecoins lo que trae la plantilla.** Si el envío está activo, la opción sale encendida al revisar; se puede apagar en cada importación y antes dice qué irá y qué no. Los extractos de banco y las exportaciones de Bluecoins no se envían.
- **Deshacer importación**, para todos los formatos. Anula de una vez los movimientos de una importación confirmada, también los de antes de esta versión. No se puede si alguno ya está en Bluecoins o se usa en una meta o en un gasto compartido.

### Cambiado

- Si hay más movimientos de los que caben en un envío a Bluecoins (50), el resto sale unos tres minutos después, sin esperar a la siguiente revisión.
- «Sincronizar ahora» empieza en unos 10 segundos; antes podía esperar hasta un minuto.

### Corregido

- La pantalla de Integraciones ya no parpadea mientras sincroniza: las listas se quedan a la vista hasta que llega lo nuevo.

## [1.5.0] - 2027-01-01

API, Worker y web. Trae la migración `AddBluecoinsWriting`, que solo añade columnas y una tabla. La API y el Worker se despliegan antes que la web. No pide configuración nueva.

### Añadido

- **Integraciones → Enviar también a Bluecoins.** Los gastos, ingresos y transferencias registrados en la web llegan a la app del celular. Apagado por defecto; la carpeta tiene que estar compartida como editor ([bluecoins-drive.md](docs/devops/bluecoins-drive.md), [ADR-026](docs/adr/ADR-026-escribir-en-bluecoins.md)).
- Lista de lo que va al celular, con su estado o el motivo de que no pueda ir, y descarga de las tres últimas copias de antes de escribir.
- Claves opcionales `Bluecoins:MaxWrites` (50) y `Bluecoins:QuietSeconds` (120).

## [1.4.1] - 2027-01-01

Solo API y Worker; la web sigue en 1.4.0. No cambia nada para quien la usa. Lleva lo de la 1.4.0, cuya API no llegó a desplegarse, incluidas sus dos migraciones.

### Corregido

- El aviso que frenó el quality gate de la 1.4.0: S1192, un texto repetido en la configuración de las tablas de Bluecoins.

## [1.4.0] - 2027-01-01

API, Worker y web. Trae las migraciones `AddBluecoinsSync` y `AddBluecoinsConnections`, que solo crean tablas. La API se despliega antes que la web.

Para ofrecer la sincronización hay que poner `Bluecoins__GoogleServiceAccount` en el `.env` de la API y del Worker ([docs/devops/bluecoins-drive.md](docs/devops/bluecoins-drive.md)). Sin ella todo lo demás funciona igual.

### Añadido

- Sincronización de una copia de Bluecoins con el ledger, por la API: `POST W/bluecoins/preview`, `PUT W/bluecoins/mappings` y `POST W/bluecoins/sync`. Registra, edita, anula y restaura sin duplicar; lo dudoso espera a la persona ([integrations.md](docs/modules/integrations.md#bluecoins)).
- **Integraciones → Sincronizar Bluecoins.** Cada persona la activa si quiere, conecta su carpeta de Google Drive y elige sus cuentas y categorías. Desde entonces el Worker trae lo nuevo cada 30 minutos, o al pulsar «Sincronizar ahora».
- Categoría de avisos «Sincronización de Bluecoins», por bandeja y correo.
- Un movimiento de Bluecoins dice de dónde viene y por qué no se edita en la web.
- Claves opcionales `Bluecoins:CheckMinutes` (30) y `Bluecoins:StaleHours` (48).
- Claves opcionales `Bluecoins:MaxRemovals` (20) y `Bluecoins:MaxRemovalPercent` (5): cuántos movimientos puede quitar una copia sin confirmarlo.

### Corregido

- Una transferencia con etiqueta en el CSV de Bluecoins hacía rechazar la importación entera. Ahora entra sin la etiqueta.
- Crear lo mismo dos veces en el mismo instante responde 409 en lugar de un error 500.

## [1.3.2] - 2027-01-01

Solo API y Worker; la web sigue en 1.3.0. No cambia nada para quien la usa. Lleva lo de la 1.2.0, la 1.3.0 y la 1.3.1, que no llegaron a desplegarse, incluida la migración `AddWeeklyAndSemiMonthlyRules`.

### Corregido

- El último aviso nuevo que frenaba el quality gate: `CA1861`, del compilador, en un test de los movimientos programados.

## [1.3.1] - 2026-12-31

Solo API y Worker; la web sigue en 1.3.0. No cambia nada para quien la usa. No llegó a desplegarse: el quality gate también la frenó.

### Corregido

- El quality gate de SonarQube frenó el despliegue de la 1.3.0. Se dividen los tres métodos demasiado complejos (S3776) que habían aparecido o empeorado: el lector del CSV de Bluecoins, los avisos al editar un gasto compartido y el detalle de un grupo.

## [1.3.0] - 2026-12-31

API, Worker y web. Trae la migración `AddWeeklyAndSemiMonthlyRules`; sin claves de configuración nuevas. La API se despliega antes que la web. Incluye la 1.2.0, cuya API no llegó a desplegarse.

### Añadido

- El Calendario muestra la fecha objetivo de las metas, con lo que falta ahorrar, y el vencimiento de los depósitos a plazo, con lo que valdrán. Son fechas para tener en cuenta: no suman a los pagos pendientes ni al saldo proyectado.
- Un movimiento programado se puede repetir cada semana o cada quincena: el 15 y el último día de cada mes. Lleva la migración `AddWeeklyAndSemiMonthlyRules`, que solo amplía los valores admitidos. Si ya hay programados semanales o quincenales, no se puede volver a la versión anterior sin terminarlos y borrarlos antes: no los sabe leer.
- Un movimiento programado se puede editar en el Calendario: descripción, monto, cuenta, categoría, fecha, frecuencia, recordatorio y si se registra solo. Lo ya registrado no cambia; lo demás se aplica a lo que aún no se registró. Para mover las fechas no puede quedar ninguna vencida sin registrar u omitir. En la API, `PATCH W/recurring-rules/{id}`.
- Lector de la copia de Bluecoins (`.fydb`), primera parte de la sincronización automática. Todavía no se usa desde ninguna pantalla. Añade la dependencia `Microsoft.Data.Sqlite`.

### Corregido

- El CSV que exporta Bluecoins en español se reconoce como tal. Antes se leía como el extracto de un banco y mezclaba las cuentas.
- Importar de Bluecoins ya no cruza transferencias: si a una le faltaba su otra mitad, todas las siguientes se emparejaban mal.
- Un movimiento en otra moneda desde una cuenta en la moneda base se importa con el tipo de cambio del archivo, en lugar de quedar fuera.

## [1.2.0] - 2026-12-30

API, Worker y web. Sin migraciones ni claves de configuración nuevas. La API se despliega antes que la web: «Editar» en un gasto compartido la necesita.

### Añadido

- Un gasto compartido se puede editar mientras nadie haya pagado su parte: descripción, monto, fecha, quién pagó y cómo se divide. Lo hace quien lo registró o quien lo pagó. Si quien pagó lo llevó a una de sus cuentas, ese movimiento cambia con él, o se anula si pagó otra persona, y se avisa a quien le afecta. En la API, `PATCH W/shared-groups/{id}/expenses/{expenseId}` y `canEdit` en cada gasto.
- «Tu círculo»: invitar, ver y gestionar a los miembros del espacio sin salir de Metas ni de Gastos compartidos, también desde el formulario de una meta o un grupo nuevos.

### Cambiado

- Configuración → Espacio abre el mismo «Tu círculo» en lugar de llevar su propia lista de miembros e invitaciones. Quitar a alguien, salir y traspasar la propiedad piden confirmación, y «Hacer propietario» ya no se ofrece en el espacio personal, donde siempre se rechazaba.

## [1.1.2] - 2026-12-30

Solo la web; la API y el Worker siguen en 1.1.0. No cambia nada para quien la usa.

### Corregido

- Problemas de estilo de la 1.1.0 que marcan las reglas de SonarQube, cuyo quality gate paraba el build: el formulario de movimientos se rellena con una función por tipo, y el formato de fecha ya no anida plantillas.

## [1.1.1] - 2026-12-30

Solo la web; la API y el Worker siguen en 1.1.0.

### Corregido

- El build de Jenkins paraba en `npm ci`: a `package-lock.json` le faltaban tres entradas que exige el npm 10 del agente y que el npm 11 local pasa por alto. Tras cambiar dependencias, se comprueba con `npx npm@10 ci --dry-run`.

## [1.1.0] - 2026-12-29

API, Worker y web. Trae una migración.

### Añadido

- Transacciones explica el saldo del mes: «Saldo al empezar el mes», «Cuentas abiertas este mes», con su detalle por cuenta, y «Saldo al terminar el mes». El saldo inicial de una cuenta sigue sin contar como ingreso, pero ya no parece que falte dinero. No se muestran cuando un filtro deja fuera movimientos, salvo el de cuenta y el de moneda. En la API, `GET W/transactions` devuelve `balances`.
- Una transferencia entre dos cuentas de un mismo libro se puede editar: cuentas, montos, fecha, textos y comisión. Antes había que anularla y registrarla de nuevo, y así sigue siendo entre dos libros. En la API, `PATCH W/transfers/{id}`, e `isEditable` ya es verdadero en esas transferencias. Trae la migración `AllowNewTransferFee`, que solo cambia un índice.

### Corregido

- La web aplica el formato de fecha, la región y el día en que empieza la semana elegidos en Preferencias; antes los guardaba y no los usaba. La región cambia la hora («p. m.» o «PM»); los números se escriben igual en las dos. La aplicación sigue en español.
- Nadie sale de un espacio, ni lo sacan, mientras deba o le deban en un gasto compartido o tenga dinero en una meta. Antes la deuda quedaba abierta sin que esa persona pudiera verla ni pagarla. Tampoco se puede cargar un gasto a quien ya salió ni anular un pago suyo.
- El Worker aparece `unhealthy` en Docker cuando no llega a su base o le faltan migraciones. Antes, con WhatsApp apagado, aparecía `healthy` aunque fallaran los demás jobs.
- Un correo mal escrito (`ana..b@…`) ya no detiene el envío de todos los demás. Además, no se puede invitar ni registrar una dirección así.
- Un rescate de una inversión no se puede fechar antes de su último aporte o rescate. Antes podía cerrar la inversión con dinero dentro.
- Un gasto compartido, o su pago, solo entra en una cuenta con la moneda del grupo. Antes 100 dólares podían entrar como 100 soles.
- Dos personas, o dos pestañas, que pagan, retiran o rescatan a la vez ya no cuentan dos veces el mismo dinero.
- Anular un gasto pagado con una meta de la que ya saliste no devuelve el dinero a esa meta: se queda en tu cuenta.
- «Ocultar los saldos» de Preferencias funciona: los oculta cada vez que entras, hasta que pulsas el ojo.
- En el móvil se puede cambiar de espacio desde la barra superior; antes el selector no tenía ancho. El cambio de tema pasa a «Más».
- El aviso de que alguien no puede salir de un espacio se muestra en pantalla; antes quedaba arriba, fuera de la vista.
- Si falla una llamada secundaria, Transacciones, Cuentas, Calendario, Categorías, Integraciones y Notificaciones muestran lo demás, en vez de quedarse cargando.
- Si no se pudo cerrar la sesión, se avisa.
- Los avisos escriben el mes con letras («5 de diciembre de 2026»), que se lee igual con cualquier formato de fecha.
- El rojo del tema oscuro es algo más claro, para llegar a contraste AA sobre sus fondos.
- Un programado terminado antes de empezar ya no aparece como pendiente al llegar su primera fecha.

### Seguridad

- Un Excel manipulado de pocos kilobytes ya no puede agotar la memoria de la API al importarlo. Se rechaza un libro con más de 20 000 filas, 100 columnas o 50 MB descomprimido.
- El login responde lo mismo, y tarda parecido, con un correo desconocido, una contraseña errónea o una cuenta bloqueada. `auth.locked_out` deja de existir.
- El registro comprueba la invitación antes que nada: con una inventada ya no se puede saber qué correos tienen cuenta.
- Al quitar a alguien de un espacio, o al salir, se revocan las invitaciones pendientes que envió.
- Dependencias de la web con avisos altos de `npm audit` (`ws` y `zod`) actualizadas; no llegaban al navegador.
- La conexión en tiempo real (`/hubs`) también comprueba el `Origin`.

### Configuración (para quien despliega)

- La migración `AllowNewTransferFee` es compatible con el código de la 1.0.4: para volver atrás basta con la imagen anterior. No ejecutes su `Down`, que falla si alguna transferencia ya tuvo dos comisiones.

## [1.0.4] - 2026-12-29

API y Worker. La web sigue en 1.0.2. Sin cambios de comportamiento.

### Seguridad

- Paquetes de .NET de la 10.0.13 a la 10.0.16, por dos vulnerabilidades de denegación de servicio de ASP.NET Core: CVE-2026-133289 (alta) y CVE-2026-136581 (moderada).

### Configuración (para quien despliega)

- El arreglo también está en el runtime de la imagen base. Antes de construir, actualízala en el servidor con `docker pull mcr.microsoft.com/dotnet/aspnet:10.0` y comprueba después del despliegue que `docker exec finanzas-hub-api-<env> dotnet --list-runtimes` dice 10.0.16 o posterior.

## [1.0.3] - 2026-11-08

Solo la API (el pipeline). La web sigue en 1.0.2.

### Retirado

- `tools/backup.sh` y la copia de la base antes de migrar prod en Jenkins. Las copias las hace el servidor (en Mercury, `mercury-backup.timer`, a diario): un segundo mecanismo era redundante.

### Configuración (para quien despliega)

- Prod ya no necesita `finanzas-hub-backup.env`; si se creó, se puede borrar.

## [1.0.2] - 2026-11-08

API, Worker y web. Sin cambios de comportamiento: el quality gate de SonarQube no dejaba desplegar (builds #25 de los dos jobs).

### Corregido

- API, 9 problemas nuevos:
  - Ternarios anidados (S3358), pasados a `if` con retorno temprano: `WhatsAppController`, `Goal.CanDelete`, `SharedGroup.CanDelete`, `Account.CanDelete` y `TransactionReader`.
  - Complejidad cognitiva (S3776): `Operation.PostBookTransfer` saca sus comprobaciones a `CheckBookTransfer`, y `DefaultCategoriesSeeder.SeedAsync` sus etiquetas a `SuggestedTags`.
  - Operador `!` sobrante (S8969) en `Session.ValidateAsync`.
  - `RowLock` (S2077) se justifica con `SuppressMessage`: los nombres de esquema, tabla y columna salen del modelo de EF y el id va como parámetro.
- Web, 2 problemas nuevos:
  - `persist()` del formulario de movimientos (S3776) pasa a una función por tipo: movimiento, transferencia y transferencia entre libros.
  - `sectionsFor(items, bool)` (S2301) pasa a `withoutCollaboration(items)`.
- El test de `/health/live` ya no fija la versión.

## [1.0.1] - 2026-11-08

Solo la web (`finanzas-hub-web` 1.0.1). La API y el Worker siguen en 1.0.0.

### Corregido

- Al volver a iniciar sesión tras caducar la sesión (por ejemplo, la primera vez tras desplegar la 1.0, que invalida las cookies anteriores) aparecía «Algo salió mal. Si vuelve a pasar, recarga la página.». Las vistas que leían una petición rechazada con 401 lanzaban el `ResourceValueError` de Angular, que lleva el `ApiError` dentro (`cause`), y el manejador global solo miraba el error de fuera. Ahora recorre la cadena de causas, y el aviso empieza limpio en cada sesión.
- El mismo aviso salía por cosas que no son fallos de la aplicación y que la ventana también reporta: el aviso inofensivo del navegador «ResizeObserver loop completed with undelivered notifications» y los errores de las extensiones. Ahora solo se registran en la consola.

## [1.0.0] - 2026-11-08

Primera versión para producción: las fases 0 a 13 del [plan](docs/roadmap/phases.md), endurecidas.

### Funcionalidad

- Cuentas de usuario con confirmación de correo y recuperación de contraseña; espacios de tipo Personal, Negocio u Otros, con miembros, roles e invitaciones en los Personal.
- Categorías y etiquetas privadas de cada persona.
- Cuentas con ingresos, gastos y transferencias (también entre libros), tarjetas de crédito, patrimonio y tipo de cambio. El saldo se deriva siempre de los movimientos.
- Presupuestos mensuales por categoría, movimientos programados con su calendario, metas personales y compartidas, y gastos compartidos entre miembros.
- Avisos en la bandeja, por correo y en tiempo real; WhatsApp con número verificado (ver *Configuración*).
- Importación de archivos de banco y de Bluecoins con reglas de clasificación.
- Reportes por mes, trimestre y año, exportación a Excel y CSV, y búsqueda global.
- Inversiones con su valor, depósitos a plazo y patrimonio sin doble conteo.

### Seguridad

- Cambiar o restablecer la contraseña cierra las demás sesiones; una sesión sin usar caduca a los 7 días.
- Las cuentas se crean solo por invitación, salvo la primera de la instalación.
- Un correo de recuperación por cuenta cada 2 minutos.
- La web envía CSP, HSTS, `X-Content-Type-Options`, `X-Frame-Options`, `Referrer-Policy` y `Permissions-Policy`, y sirve sus propias fuentes (sin Google Fonts).
- El frontend lleva a iniciar sesión cuando la sesión termina con la página abierta.

### Accesibilidad y usabilidad

- Contraste AA en el tema claro, foco devuelto al cerrar un diálogo y llevado al contenido al cambiar de página, errores de formulario enlazados a su campo, y una auditoría con axe en los E2E.
- Confirmación antes de eliminar una regla, anular un pago o revocar una invitación; página 404; aviso sin conexión y de errores inesperados.

### Operación

- `tools/backup.sh` para las copias (también antes de cada migración en prod; retirado en la 1.0.3) y `tools/db-roles.sql` para que la aplicación use un rol sin permisos sobre el esquema ni sobre la auditoría.
- Los tests de integración corren en el CI.
- El Worker tiene un health check en su imagen; los logs salen en JSON fuera de Development; `/health/live` dice qué versión corre.

### Configuración (para quien despliega)

- Nuevas: `Auth__OpenRegistration` (`false`) y `WhatsApp__Enabled` (`false`). WhatsApp queda apagado hasta que Meta apruebe las plantillas.
- Production ya no arranca sin `Email__SmtpHost` ni `Frontend__BaseUrl`, con `WhatsApp__ShowCodesWithoutAccount=true`, con WhatsApp encendido sin sus cuatro claves, o con un origen CORS que no sea https.
- Prod necesita `/srv/mercury/apps/prod/finanzas-hub-backup.env` (ya no desde la 1.0.3).
- Las cookies de sesión anteriores a esta versión dejan de valer: cada persona vuelve a iniciar sesión una vez.

[Sin publicar]: https://github.com/TorresMBA/finanzas-hub-api/compare/v1.0.4...HEAD
[1.0.4]: https://github.com/TorresMBA/finanzas-hub-api/releases/tag/v1.0.4
[1.0.3]: https://github.com/TorresMBA/finanzas-hub-api/releases/tag/v1.0.3
[1.0.2]: https://github.com/TorresMBA/finanzas-hub-api/releases/tag/v1.0.2
[1.0.1]: https://github.com/TorresMBA/finanzas-hub-web/releases/tag/v1.0.1
[1.0.0]: https://github.com/TorresMBA/finanzas-hub-api/releases/tag/v1.0.0
