# Plan de la webapp después de la 1.0

- Estado: **aprobado** (29-dic-2026)
- Alcance: pulir la webapp y añadirle funciones. El bot en Node queda descartado de momento.

Tres versiones pequeñas en lugar de una 1.1 grande: cada una se puede desplegar y probar sola. El avance de cada fase sigue en [status.md](status.md).

Tamaño: **S** toca una capa o una pantalla; **M** es una porción vertical completa; **L** añade modelo, migración y pantallas nuevas.

**Numeración (30-dic-2026).** Los puntos 5 y 7 de la 1.1 salieron en la 1.2.0, así que los movimientos programados pasan a la 1.3 y las tarjetas a la 1.4. La 1.3.0 (31-dic-2026) salió con los puntos 1, 2 y 5; el 3 y el 4 esperan a la sincronización con Bluecoins, que salió en la 1.4.0 (1-ene-2027). La 1.5.0 (1-ene-2027) añadió enviar a Bluecoins lo que se registra en la web, que no estaba en este plan. La 1.6.0 (1-ene-2027) añadió importar con plantilla propia, que tampoco estaba, y las tarjetas pasan a la 1.7.

## Antes de empezar: cerrar la 1.0

Son comprobaciones en Mercury, no código.

| Qué | Hecho cuando |
|---|---|
| Copia de prod y prueba de restauración | **Hecho** (31-dic-2026). La API arranca contra una copia restaurada y la fecha está en [operations.md](../devops/operations.md#copias-de-seguridad) |
| IP real en el límite de `/auth` | **Hecho** (29-dic-2026, en dev). A las 20 peticiones por minuto responde 429; desde otra dirección se sigue pudiendo entrar, y un `X-Forwarded-For` falso no lo evita |
| Correo con dominio propio | La recuperación de contraseña llega a Gmail y a Outlook sin caer en spam |
| Resto de [go-live.md](../devops/go-live.md) | Recorrida. Quitar la fila «Copia previa», que describe la copia retirada en la 1.0.3 |

## 1.1: que lo que ya existe no confunda ni falle

| # | Qué | Por qué | Tamaño |
|---|---|---|---|
| 1 | No poder salir de un espacio, ni ser sacado, con deudas o dinero en una meta (porción D del ADR-023) | **Hecho** (29-dic-2026). Antes alguien podía irse y dejar deudas abiertas | M |
| 2 | Aclarar el saldo inicial en Transacciones | **Hecho** (29-dic-2026). Lo pidieron los clientes: con una cuenta recién abierta, Ingresos sale en 0 y el neto en negativo. Ver decisión 1 | M |
| 3 | Aplicar el formato de fecha y la región elegidos en Preferencias | **Hecho** (29-dic-2026), junto con el día en que empieza la semana en el Calendario. Los nombres de los meses siguen en español. La pantalla los guardaba, pero todo se mostraba en `es-PE`. Un solo lugar para formatear fechas y números, en `shared/ui`. No incluye traducir la aplicación: la opción «English» cambia solo los formatos y su texto debe decirlo | M |
| 4 | Editar una transferencia | **Hecho** (29-dic-2026), dentro de un libro y con su comisión. Entre libros se sigue anulando y registrando de nuevo | M |
| 5 | Editar un gasto compartido mientras nadie lo haya pagado | **Hecho** (30-dic-2026). Antes se cancelaba y se registraba de nuevo. Si quien pagó lo llevó a su cuenta, ese movimiento cambia con él | M |
| 6 | Que el login no distinga una cuenta bloqueada de una que no existe | **Hecho** (29-dic-2026), y tampoco el registro. Antes `auth.locked_out` revelaba que la cuenta existe | S |
| 7 | Invitar desde Metas y Gastos compartidos, y gestionar el círculo (resto de la porción D) | **Hecho** (30-dic-2026). Antes había que ir a Configuración. Un solo diálogo, «Tu círculo», desde las tres pantallas | M |
| 8 | Que el Worker salga `unhealthy` si no llega a su base | **Hecho** (29-dic-2026). El de prod apuntaba a la base de dev y aparecía `healthy`: con WhatsApp apagado, su job terminaba bien sin tocar la base y mantenía el latido | S |

**Aceptación:** quien debe algo no puede salir y se le dice qué falta; una cuenta nueva no hace parecer que se perdió dinero; editar deja el saldo igual que anular y registrar de nuevo.

## 1.3: movimientos programados completos

| # | Qué | Tamaño |
|---|---|---|
| 1 | Editar una regla: cambia las fechas futuras y conserva lo ya registrado. **Hecho** (31-dic-2026) | M |
| 2 | Frecuencias semanal y quincenal. **Hecho** (31-dic-2026) | M |
| 3 | Programar transferencias y pagos de tarjeta | L |
| 4 | Aporte automático a una meta | M, después del 3 |
| 5 | Fecha objetivo de las metas y vencimiento de los depósitos en el Calendario. **Hecho** (31-dic-2026) | S |

**Aceptación:** el sueldo quincenal, el pago de la tarjeta y el ahorro mensual quedan programados sin repetir reglas, y una fecha nunca se registra dos veces.

## 1.6: importar con plantilla propia

**Cerrada** el 1-ene-2027 con la 1.6.0, en prod.

Para cargar muchos movimientos sin ayuda de nadie y, si se quiere, que lleguen al celular. Cada punto se revisa antes de empezar el siguiente.

| # | Qué | Tamaño |
|---|---|---|
| 1 | Plantilla de Excel con las cuentas y categorías propias en listas desplegables. **Hecho** (1-ene-2027) | M |
| 2 | «Enviar también a Bluecoins», solo para la plantilla y encendido por defecto si el envío está activo. Antes de confirmar dice cuántos irán y cuáles no, con su motivo. **Hecho** (1-ene-2027) | M |
| 3 | Deshacer una importación: anula sus movimientos de una vez, mientras no se hayan enviado a Bluecoins. Para todos los formatos. **Hecho** (1-ene-2027) | M |

**Aceptación:** la persona carga un mes en Excel eligiendo de listas, lo ve en sus cuentas y en su celular, y volver a subir el archivo no duplica nada.

## 1.7: tarjetas y tipo de cambio (fase 14)

El dominio y los tests de V1 se portan, adaptados al ledger de esta versión ([v1-review.md](v1-review.md)).

| # | Porción | Tamaño |
|---|---|---|
| 1 | Estado de cuenta por ciclo: saldo, pago del mes y movimientos | M |
| 2 | Compras en cuotas: el gasto se reconoce entero el día de la compra, el disponible baja por el total y cada ciclo exige su cuota; el interés es un gasto del ciclo | L |
| 3 | Conciliación contra el extracto, con ajuste explícito si no cuadra | L |
| 4 | Tipo de cambio automático e historial en pantalla. Si la fuente falla, sigue vigente el último y se puede poner a mano | M |

Antes del código hace falta un ADR de cuotas y conciliación, porque cambia los estados de una operación y añade el pago del mes a la tarjeta. No hay mock de estas pantallas: hay que diseñarlas.

**Aceptación:** una compra en 6 cuotas reduce el disponible por el total y cada estado de cuenta exige solo su cuota.

## Decisiones

| # | Decisión | Resultado | Afecta a |
|---|---|---|---|
| 1 | Cómo mostrar el saldo inicial | Aprobado: no se cuenta como ingreso, porque falsearía los reportes y la tasa de ahorro. Se muestra junto a los totales «Saldo al empezar el mes», «Cuentas abiertas este mes» (una sola cifra, con su detalle por cuenta) y «Saldo actual» | 1.1, punto 2 |
| 2 | ¿El quincenal es cada 14 días o el 15 y fin de mes? | Aprobado: el 15 y fin de mes | 1.3, punto 2 |
| 3 | Fuente del tipo de cambio | Pendiente: comparar fuentes al escribir el ADR | 1.7, porción 4 |

## Queda fuera

- **Bot en Node.** Descartado de momento (29-dic-2026). Siguen vigentes OQ-08 (solo participan miembros) y OQ-23 (WhatsApp solo consulta).
- **Sin versión asignada:** 2FA, cifrar las claves de Data Protection, plantillas de WhatsApp en Meta, PDF, dividendos, presupuesto semanal, dividir un gasto, push y resumen semanal. Se eligen al cerrar la 1.1, según lo que pidan los usuarios.

## Cómo se trabaja cada punto

- Una rama `feature/*` desde `develop` en los dos repositorios, en el orden de [implementation-order.md](implementation-order.md).
- Solo los tests clave: reglas de dinero, privacidad (lo ajeno responde 404) y el criterio de aceptación.
- Pantallas con sus cuatro estados, en móvil y escritorio, y en los dos temas.
