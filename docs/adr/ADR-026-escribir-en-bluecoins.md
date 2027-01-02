# ADR-026: Escribir en Bluecoins lo que se registra en FinanzasHub

- Estado: aceptado
- Fecha: 2027-01-01
- Cambia: el «un solo sentido» del [ADR-025](ADR-025-sincronizar-bluecoins.md)

## Contexto

Quien registra un gasto en la web quiere verlo también en la app. Bluecoins no tiene API. Su sincronización entre dispositivos no mezcla movimientos: cada uno sube su base entera a Google Drive y los demás reemplazan la suya por esa. El ADR-025 prohibía escribir un `.fydb` por ese riesgo.

Antes de decidir se probó con un segundo celular y datos inventados:

| Prueba | Resultado |
|---|---|
| Restaurar una copia con filas añadidas por nosotros | Abre, cuadran los saldos y se pueden editar y eliminar |
| ID después de restaurar y de seguir usando la app | Se conservan, los nuestros y los anteriores |
| Cambiar solo `bluecoins.fydb` en la nube | La app no lo mira |
| Cambiar también `tracker_file` | La app lo descarga |
| Escribir con la hora actual, con un gasto sin conexión en el celular | **Se pierde ese gasto** |
| Escribir con la hora del último cambio del celular más 1 ms | El celular conserva el suyo y sube su base encima. Lo nuestro hay que volver a ponerlo |
| Escribir en Google Drive con la cuenta de servicio como editor | La app lo lee y sigue subiendo |

## Decisión

**Opcional y apagado por defecto**, con un interruptor distinto del de traer. Solo van los gastos, ingresos y transferencias registrados a mano **desde que se enciende**. Una vez enviados, se corrigen en Bluecoins, como el resto.

**Ampliado el 1-ene-2027:** también va lo que llega en la plantilla de Excel propia, si la persona lo pide en esa importación. Lo de otros archivos sigue sin ir, porque el celular puede tenerlo ya.

**El celular siempre gana.** La copia que se deja lleva la hora del último cambio del celular más un milisegundo, nunca la actual. Si el celular tenía algo más nuevo, sube su base encima. La revisión siguiente ve que falta lo enviado y lo añade a esa copia nueva **con los mismos ID**, así que no se duplica.

**Se escribe encima de lo último que se trajo.** El Worker primero trae y después añade, solo si la copia es la misma que acaba de procesar y lleva dos minutos sin cambiar. Comprueba la huella de los dos archivos justo antes de subir y otra vez al terminar. Primero va la copia y luego `tracker_file`.

**Solo se añaden filas.** `SqliteBluecoinsWriter` toca `TRANSACTIONSTABLE`, `ITEMTABLE`, `LABELSTABLE` y el ajuste 7. Antes de dar por buena la copia compara cada tabla con la original, y el lector de siempre la vuelve a leer. Una versión distinta de la 47, un trigger o un `tracker_file` con otra forma: no se escribe.

**El ID se guarda antes de subir.** Así, si algo falla a medias, el movimiento se reconoce al volver. Lo guarda el mismo `bluecoins_links` que enlaza lo que se trae; no hay otra tabla de envíos.

**Dos permisos de Google.** Todo usa `drive.readonly`, salvo dejar la copia, que usa `drive`. La persona tiene que compartir la carpeta como **editor**.

**Se guardan las tres últimas copias** del celular de antes de escribir, privadas y descargables.

## Formato de lo que se añade (`user_version = 47`)

| Dato | Valor |
|---|---|
| ID | Milisegundo en que se registró |
| Gasto o ingreso | Una fila. `uidPairID` es su ID, `accountPairID` su cuenta y `accountReference` 1 |
| Transferencia | Dos filas con ID seguidos. La que sale: negativa, `accountReference` 1. La que entra: 2. Comparten `transferGroupID`, el ID menor |
| `tracker_file` | `tracking_id` (último cambio), `txn` (filas que no son recordatorios) y `timestamp` (subida) |
| Ajuste 7 de `SETTINGSTABLE` | Último cambio, igual que `tracking_id` |

## Consecuencias

- **Queda un riesgo.** Drive no permite «escribir solo si no cambió». Si el celular sube en los mismos segundos, su copia en la nube queda tapada por la nuestra. El celular conserva lo suyo, y nuestra marca es más antigua, así que debería volver a subir. Ese caso exacto no se pudo probar.
- En esta versión solo van cuentas en la moneda principal de Bluecoins. Lo que no puede ir se muestra con su motivo: cuenta o categoría sin equivalencia, otra moneda, o algo que se usa en una meta, una inversión o un gasto compartido.
- No se crean cuentas ni categorías en Bluecoins. Si varias suyas son una misma aquí, se usa la que tiene más movimientos.
- Entre registrar y ver el movimiento en el celular puede pasar media hora, más lo que tarde la app en sincronizar.
- Una actualización de Bluecoins detiene el envío hasta revisar el formato.

## Alternativas consideradas

- **CSV para importar en la app.** Seguro, pero a mano cada vez. Se descartó.
- **Mezclar en la nube como si fuéramos otro dispositivo.** La app no mezcla: gana la base más reciente, entera.
