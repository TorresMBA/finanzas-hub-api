# ADR-025: Sincronizar Bluecoins leyendo su copia

- Estado: aceptado
- Fecha: 2026-12-31

## Contexto

Los movimientos se registran en el celular con Bluecoins y se analizan en FinanzasHub. Hoy se pasan a mano, exportando un CSV. Se quiere que lleguen solos, sin duplicarse y sin poner en riesgo los datos del celular.

Bluecoins no tiene API. Guarda una copia de su base en Google Drive (`.fydb`), que es SQLite sin cifrar. Su formato no está documentado: lo que sigue se dedujo estudiando copias reales, con `user_version = 47`.

## Decisión

**Flujo:** Bluecoins → copia en Google Drive → Worker → FinanzasHub. Se construyó por fases: el lector, la sincronización con el ledger, Drive y la pantalla.

**Un solo sentido.** Cada movimiento nace en Bluecoins. FinanzasHub nunca escribe, reemplaza ni borra un `.fydb`, porque restaurar una copia reemplaza los datos del celular. Un movimiento sincronizado se corrige en Bluecoins.

**Dependencia nueva: `Microsoft.Data.Sqlite`**, solo en `Infrastructure`. El módulo la usa por `IBluecoinsBackups`, igual que `ISpreadsheets` con ClosedXML. No es otra base de datos de la aplicación: solo abre un archivo ajeno.

**La copia no es de fiar.** Se exige la cabecera de SQLite, 50 MB y 200 000 filas como máximo, integridad, la versión 47 y las tablas y columnas que se leen. Se abre en solo lectura, desde una carpeta temporal que siempre se borra. Si algo no cuadra no se lee nada. Una versión nueva de Bluecoins se rechaza hasta revisarla, porque las mismas columnas podrían significar otra cosa.

**Qué significa cada dato** (`BluecoinsBackup`):

| Dato | Regla |
|---|---|
| `amount` | Millonésimas de la moneda **base**, también si se pagó en otra. Se redondea al céntimo al final |
| `conversionRateNew` | Unidades de la moneda del movimiento por una de la base. Se usa solo si la cuenta está en esa moneda; una cuenta en soles recibe soles |
| Moneda base | La de las cuentas con `accountConversionRateNew = 1`. Si no hay una sola, la copia no se lee |
| `transactionTypeID` | 2 saldo inicial, 3 gasto, 4 ingreso, 5 transferencia |
| `deletedTransaction` | 6 vigente, 5 eliminado |
| `reminderTransaction` | 9 es la fecha futura de un recordatorio y se ignora |
| `uidPairID` | La otra mitad de una transferencia: las dos filas son un movimiento |
| `newSplitTransactionID` | Las partes de una compra dividida; cada una es un movimiento |
| `date` | Hora del celular. No se convierte a UTC |

**No se adivina.** Un tipo, estado o moneda desconocidos, o una transferencia cuya otra mitad se eliminó, se marcan (`BluecoinsIssue`) y esperan a la persona.

## Conexión con Google Drive

Decidido el 1-ene-2027.

**Cuenta de servicio, no OAuth.** La persona comparte una sola carpeta, como lector, con el correo de la instalación. Con OAuth habría que pedir `drive.readonly`, que da acceso a todo su Drive, exige verificar la aplicación ante Google y, en modo de prueba, caduca cada 7 días. `drive.file` no sirve: es por archivo, y Bluecoins crea el suyo de nuevo en cada sincronización.

**Cada persona elige su carpeta en la web, con prueba de que es suya.** Como la cuenta de servicio ve las carpetas de todos, aceptar cualquier enlace dejaría leer las finanzas de otro. Por eso hay que crear dentro una carpeta con un código que solo ve quien la conecta. Quien puede escribir en la carpeta ya puede leerla.

**Apagado por defecto y con confirmación.** El Worker no llama a Google por quien no lo encendió. La primera vez se revisa la vista previa antes de traer nada.

**Sin el SDK de Google.** Son tres peticiones HTTP y una firma RS256, que .NET ya trae.

## Alternativas consideradas


- **Seguir con el CSV.** Se mantiene para importar a mano. No trae los ID, así que no permite reconocer una edición o un borrado, y omite las cuentas ocultas.
- **Escribir en Bluecoins.** Obligaría a restaurar una copia en el celular, con riesgo de perder lo registrado entre medias.
- **Leer los correos del banco.** No cubren todos los pagos. Más adelante servirán para verificar, no para crear movimientos.

## Consecuencias

- Una actualización de Bluecoins puede detener la sincronización hasta revisar el formato. Es preferible a registrar montos equivocados.
- La imagen de despliegue lleva la biblioteca nativa de SQLite, que instala el paquete.
- Las copias, los CSV y los datos reales nunca van al repositorio, que es público. Los tests crean su base con datos inventados.
- **Comprobado (31-dic-2026)** con dos copias del mismo celular: al editar el monto de un movimiento se conserva su `transactionsTableID`, y uno nuevo no altera los demás.
- **Comprobado (1-ene-2027)** con una tercera copia: un movimiento eliminado conserva su fila y su ID, y pasa a estado 5.
- **Sin comprobar todavía:** que los ID se conserven al restaurar una copia en el celular. Si no fuera así, los movimientos aparecerían como desaparecidos y nuevos a la vez, y el freno de la sincronización la detendría antes de escribir.
- **Qué archivo se lee:** `QuickSync/bluecoins.fydb`, el único que cambió entre las dos copias; el que lleva la fecha en el nombre es una copia fija. Bluecoins parece borrarlo y crearlo de nuevo en cada sincronización, así que se busca por carpeta y nombre, no por su ID de Drive. Que cambió se sabe por su contenido: `tracker_file` tenía el mismo contador en las dos.
