# Módulo Integrations

| | |
|---|---|
| Responsabilidad | Importación de archivos, reglas de autoclasificación y comandos por chat. Más adelante: conexiones bancarias y tokens de API |
| Aggregate roots | `ImportSession` (con `ImportRecord`), `CategorizationRule` |
| Value objects | `SourceFormat`, `Fingerprint`, `ImportRecordStatus`, `MatchPattern` |
| Servicios | `IImportSourceAdapter` (CSV genérico, XLSX, OFX, Bluecoins), `DuplicateDetector`, `RuleEngine`, `ChatCommandParser` |
| Posee | Esquema `integrations` |
| Consulta de otros | `Ledger.Contracts`, `Categories.Contracts`, `Notifications.Contracts` |
| Eventos | Ninguno propio. Reacciona a `InboundMessageReceived` |

| Caso de uso | Autorización | Entrada | Reglas | Efectos y eventos |
|---|---|---|---|---|
| UploadImport | Dueño | archivo, cuenta destino | Máximo 10 MB. Lee el archivo en la misma petición: normaliza, marca lo inválido con su motivo, detecta duplicados contra el ledger y aplica reglas | Sesión en revisión |
| ReviewRecord | Dueño | categoría, excluir | Solo antes de confirmar | — |
| CommitImport | Dueño | sesión | Idempotente; cada registro se confirma una vez | Operaciones en Ledger con `origin = Import` |
| DiscardImport | Dueño | sesión | — | Borra el staging |
| CreateRule, UpdateRule, ToggleRule, DeleteRule | Dueño | patrón, categoría, tags, prioridad | Categoría propia | — |
| HandleInboundMessage (Sistema, consume `InboundMessageReceived`) | Usuario del teléfono verificado | texto | Solo comandos de lectura en MVP; teléfono no verificado se ignora | Responde por `IDirectMessenger` |

## Lo construido en la fase 10

| | |
|---|---|
| Proyecto | `Modules/Integrations`. Depende de `Ledger.Contracts` (`ILedgerImport`, `ILedgerQueries`) y `Categories.Contracts` (`ICategoryDirectory`, `ICategoryLookup`) |
| Lectura | `ImportFileReader`: la plantilla propia, OFX, Bluecoins (cabecera de exportar o de la plantilla numerada) y tabla de banco. Las líneas ilegibles quedan con su motivo |
| Sesión | `ImportSession` con sus cuentas (`ImportAccount`) y categorías (`ImportCategory`) del archivo; `ImportRecord` es staging en tabla aparte, borrado en cascada al descartar |
| Estado de una línea | Se calcula al leer, no se guarda: inválida, ya registrada, excluida, sin cuenta, otra moneda, sin categoría, lista o importada |
| Duplicados | Contra `ILedgerImport.GetEntryKeysAsync`; se recalculan al cambiar una cuenta y al confirmar |
| Montos y nombres | Un monto de banco con tres decimales no se adivina (puede ser de miles): la línea queda como inválida. Dos cuentas o categorías que solo difieren en una tilde se distinguen por el nombre exacto |
| Límites | 10 MB, 10 000 líneas; el contenido del archivo no se registra en logs ni se guarda, solo su SHA-256 |
| API | `W/imports` (subida con el archivo como cuerpo, detalle paginado, `accounts/{id}`, `categories/{id}`, `records/{id}`, `commit`, descartar) y `W/categorization-rules` |
| Pantalla | `/integrations`: subida, historial, reglas y la revisión |

## Plantilla propia (1-ene-2027)

`GET W/imports/template` devuelve un Excel hecho al momento, con las cuentas y categorías en uso de la persona. Al subirlo sigue el camino de cualquier importación: revisar y confirmar.

| | |
|---|---|
| Columnas | Fecha, Tipo, Nombre, Importe, Categoría, Cuenta, Cuenta destino, Nota y Etiquetas. Están en `ImportTemplate`, que comparten quien la escribe y quien la lee |
| Listas | Tipo, Categoría, Cuenta y Cuenta destino. La de categorías depende del tipo de la fila. Las opciones van en una hoja oculta, `Listas` |
| Cómo se reconoce | Por sus columnas, entre ellas «Cuenta destino», que no tiene ningún otro formato. Se mira antes que Bluecoins |
| Cuentas y categorías | Se buscan por nombre y no se crean: la fila que nombra una que no existe o está archivada queda inválida con su motivo |
| Transferencia | Una sola fila, entre cuentas de la misma moneda |
| Sin categoría | Se usan las reglas; si ninguna coincide, se elige al revisar |
| Subirla otra vez | Lo que ya está en las cuentas queda como ya registrado, igual que en los demás formatos |

### Enviar también a Bluecoins lo que trae la plantilla

Al revisar aparece la opción «Enviar esta importación también a Bluecoins», encendida si algún movimiento puede ir; se puede apagar en cada importación. La API no envía nada si no se le pide. Solo sale con la plantilla y con el envío encendido ([ADR-026](../adr/ADR-026-escribir-en-bluecoins.md)).

- Antes de confirmar dice cuántos irán, cuántos esperan a su fecha y cuáles no van, con el motivo y su línea (`bluecoins` en el detalle de la importación).
- `POST W/imports/{id}/commit?sendToBluecoins=true` lo guarda en `ImportSession.SendsToBluecoins`. Desde ahí siguen las mismas reglas que lo registrado a mano.
- Adelanta la siguiente revisión de la carpeta, sin esperar a que toque. Si una copia sale llena (`Bluecoins:MaxWrites`), el resto sale unos tres minutos después.
- Un extracto de banco, un OFX o una exportación de Bluecoins nunca se envían: el celular puede tener ya esos movimientos.

## Deshacer una importación (1-ene-2027)

`POST W/imports/{id}/undo`, con `Idempotency-Key`, anula los movimientos de una importación confirmada, de cualquier formato. La importación queda como `Undone`, con sus líneas.

- Anula todos los que sigan en pie o ninguno, también los editados después y las comisiones que se añadieron a sus transferencias. Los ya anulados a mano se quedan como están.
- No se puede si alguno está en Bluecoins o tiene ya un ID para salir hacia allí (`imports.undo_in_bluecoins`), ni si se usa en una meta o en un gasto compartido (`ledger.import.in_use`). `undo` en el detalle lo dice antes de intentarlo.
- Las cuentas y categorías que creó la importación se quedan. Sin movimientos en pie, el mismo archivo se puede volver a subir y todo entra como nuevo.
- El ledger lo hace por `ILedgerImport.VoidAsync`, con una línea de auditoría para todos (`ledger.import.voided`) y sin avisos, igual que al importar.

## Bluecoins

**Exportación en CSV.** Se reconoce la cabecera en español (`Nombre`, `Gastos`, `Transferir`, `Balance inicial`), además de las dos en inglés. Las mitades de una transferencia se emparejan por fecha, nombre y monto, no por orden: Bluecoins omite las cuentas ocultas y deja mitades sueltas. Un gasto en dólares desde una cuenta en soles entra en soles, con el tipo de cambio del archivo, y el monto original queda en la nota.

**Copia (`.fydb`).** `IBluecoinsBackups` la lee y devuelve sus cuentas, categorías y movimientos con el ID de Bluecoins. El lector no toca el ledger. El formato y sus reglas están en el [ADR-025](../adr/ADR-025-sincronizar-bluecoins.md).

### Sincronización con el ledger (1-ene-2027)

Deja los libros de la persona como dice la copia, que llega de Google Drive (abajo) o se sube por la API. La copia no se guarda. Por la API admite hasta 8 MB; una real pesa menos de medio.

| Endpoint | Qué hace |
|---|---|
| `POST W/bluecoins/preview` | Qué cambiaría, qué espera y por qué, las cuentas y categorías con su sugerencia por nombre, y los saldos comparados. No escribe nada |
| `PUT W/bluecoins/mappings` | Qué cuenta y qué categoría propias es cada una de Bluecoins. Se elige una vez; las que no se nombran quedan igual. Con `create` abre la cuenta (banco, efectivo o billetera) o crea la categoría |
| `POST W/bluecoins/sync?copiedAt=&matches=&confirmedRemovals=` | Aplica la copia. Exige `Idempotency-Key` |

Las tablas son `bluecoins_syncs` (una por persona y libro, con sus equivalencias) y `bluecoins_links` (qué operación es cada movimiento, con la huella de lo último que se escribió). Los ID son los de Bluecoins, no los nombres. `BluecoinsPlanner` decide y no escribe: la vista previa y la sincronización usan las mismas reglas.

| En la copia | En FinanzasHub |
|---|---|
| Movimiento nuevo | Se registra |
| El mismo, sin cambios | Nada |
| Editado | Cambia la misma operación, con antes y después en la auditoría |
| Eliminado | Se anula con el motivo «Eliminado en Bluecoins» |
| Eliminado y otra vez vigente | Se restaura la misma operación |
| Cambia entre gasto o ingreso y transferencia | Se anula la anterior y se registra otra |
| Ya no aparece | No se anula: queda marcado y se avisa |
| Parecido a uno registrado aquí de otra forma | Espera. `matches=link` los une, `register` lo registra aparte |
| Sin equivalencia, en otra moneda o ilegible | Espera con su motivo y no frena a los demás |

**Protecciones**

- Una copia más antigua que la última se rechaza (`bluecoins.copy_older`), y una con fecha futura también.
- Dos sincronizaciones a la vez se turnan con `IRowLock` sobre la fila de `bluecoins_syncs`.
- Si entre anulados y desaparecidos se pasa de 20 movimientos o del 5 % de los enlazados, no se escribe nada (`bluecoins.too_many_removals`) hasta repetir con `confirmedRemovals` igual a ese número. Los límites se cambian en la [configuración](../devops/configuration.md).
- Un movimiento sincronizado no se edita ni se anula aquí: se corrige en Bluecoins.
- Lo que mueve una meta o una inversión, lo que se pagó con una meta y lo que sostiene un gasto compartido no se une ni se registra dos veces: espera con `usedElsewhere`.
- La auditoría guarda recuentos de cada sincronización, y los logs no llevan el contenido de los movimientos.

**Saldos comparados.** Por cuenta: `Bluecoins − FinanzasHub = por traer − solo aquí`. `unexplained` debe ser siempre cero: si no lo es, un movimiento que consta al día no vale lo mismo en los dos sitios.

**Avisos.** Un movimiento nuevo de los últimos 7 días avisa como cualquiera: presupuesto o movimiento grande. La primera sincronización, lo antiguo, lo editado y lo anulado no avisan.

**Límites de hoy.** Las cuentas de una meta o de una inversión no se pueden elegir. Una cuenta con saldo inicial propio no recibe el de Bluecoins: espera con `openingBalanceExists`.

### Google Drive (1-ene-2027)

Cada persona lo activa en `/integrations`; está apagado por defecto. Cómo se configura y se conecta: [bluecoins-drive.md](../devops/bluecoins-drive.md).

| Endpoint (`W/bluecoins/connection`) | Qué hace |
|---|---|
| `GET` | Estado: carpeta, código, última copia, última sincronización y lo que espera |
| `PUT` | Guarda la carpeta. Una distinta vuelve a empezar: nuevo código y nueva confirmación |
| `POST /verify` | Busca dentro la carpeta con el código |
| `PATCH` | Enciende o apaga |
| `GET /preview` | Descarga la copia, dice qué cambiaría y la olvida |
| `POST /sync` | Deja pedida la sincronización y responde 202; la hace el Worker. La primera vez es también la confirmación para seguir solo |

- **La carpeta es de quien la conecta.** Conocer su enlace no basta: hay que crear dentro una carpeta con un código que solo ve esa persona, y un lector no puede.
- `SyncBluecoinsJob` mira cada 10 segundos a quién le toca: cada 30 minutos, o enseguida si lo pidió. Es una sola consulta para todos (`ListBluecoinsPeople`), que solo saca los ID del espacio y de su dueño. Actúa como cada persona, sin saltarse el filtro de dueño, y el fallo de una no detiene a las demás. Solo llama a Google por quien lo tiene encendido y confirmado.
- Una copia igual a la anterior (mismo `md5Checksum`) no se descarga. Si Google falla, se reintenta a los 5 minutos y lo pedido sigue pedido.
- Avisos con la categoría `Sync`, una vez por copia: pide confirmación, no se puede abrir la carpeta, copia ilegible o 48 horas sin una nueva.
- La tabla es `bluecoins_connections`, una por persona y libro. `GoogleBluecoinsDrive` habla con Google sin su SDK, con permiso de solo lectura salvo para lo siguiente.

### Enviar a Bluecoins

Apagado por defecto. Por qué y cómo se escribe: [ADR-026](../adr/ADR-026-escribir-en-bluecoins.md).

| Endpoint (`W/bluecoins/connection`) | Qué hace |
|---|---|
| `PUT /writing` | Enciende o apaga. Al encender comprueba que la carpeta esté compartida como editor (`bluecoins.folder_read_only`) |
| `GET /outgoing` | Lo registrado aquí que el celular aún no tiene: por salir, enviado, o por qué no puede ir |
| `GET /originals`, `GET /originals/{id}` | Las tres últimas copias de antes de escribir, y su descarga |

- Después de traer, el job hace cuatro pasos, cada uno en su propio ámbito: descargar (`DraftBluecoinsCopy`), preparar y guardar los ID (`PackBluecoinsCopy`), subir (`SendBluecoinsParcel`) y anotar (`RecordBluecoinsWrite`). Ninguna transacción espera a Google. Si un movimiento se edita o se anula mientras se prepara la copia, no se envía: se reintenta a los dos minutos con lo que diga entonces.
- El ledger dice qué se registró con `ILedgerSync.GetOutgoingAsync`. Al prepararlo pasa a ser de Bluecoins, así que deja de editarse aquí. Si se apaga sin haber salido, vuelve a ser de la persona (`Releases`).
- `bluecoins_links.is_awaiting` marca lo que el celular aún no confirmó y `sent_at`, lo que ya está en la nube. Una copia del celular que lo trae lo confirma; una que no lo trae hace que se envíe otra vez, con el mismo ID.
- No se envía lo importado de un archivo, salvo el de la plantilla cuando la persona lo pide, lo de fecha futura ni lo que se parece a un movimiento que espera a la persona.
- Las copias guardadas están en `bluecoins_originals`, privadas de cada persona.

Desde la fase 12 también se sube un **Excel (.xlsx)** de banco (formato `Xlsx`): su primera hoja se lee con `ISpreadsheets` y pasa por el mismo lector que la tabla de un CSV.
