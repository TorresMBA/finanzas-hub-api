# Manual de pruebas: cambios del 29 al 31 de diciembre de 2026

Guía para probar a mano, en dev, lo que cambió en tres días: las versiones 1.1.0 a 1.3.0. Cada prueba dice qué hacer y qué debe pasar. El detalle técnico está en [CHANGELOG.md](../../CHANGELOG.md).

- **Tiempo:** unos 45 minutos. Si tienes poco, haz las marcadas con ★.
- **Datos:** usa nombres y montos inventados. Lo que se registra no se borra, se anula: no lo pruebes en prod.

## Antes de empezar

1. Comprueba que dev tiene lo último: en **Calendario**, la lista **Se repite** debe ofrecer «Cada quincena» y programar una quincena debe funcionar. Si la opción no está, falta desplegar la web; si está pero falla al guardar, falta la API.
2. Ten dos usuarios, **A** y **B**, para lo compartido. Abre B en una ventana de incógnito.
3. Crea con A dos cuentas en soles: `Prueba 1`, con saldo inicial de 1000, y `Prueba 2`, con 0.

## 1. Movimientos programados (1.3.0)

En **Calendario → Programar movimiento**.

| # | Qué hacer | Qué debe pasar |
|---|---|---|
| 1.1 ★ | Un ingreso `Sueldo prueba` de 1500 en `Prueba 1`, con fecha del 1 del mes que viene. En **Se repite**, «Cada quincena» | Una nota explica que cae el 15 y el último día. En el mes siguiente aparece esos dos días, y en febrero, el 15 y el 28 |
| 1.2 | Un gasto `Mercado prueba` de 50, «Cada semana» | Aparece cada 7 días desde la fecha elegida, también al pasar de mes |
| 1.3 ★ | En **Movimientos programados**, pulsa **Editar** en `Mercado prueba` y cambia el monto a 60 | «Mercado prueba» actualizado. Todas las fechas futuras dicen 60 |
| 1.4 ★ | Programa un gasto de 20 para hoy, «Cada mes», **sin marcar** «Registrarlo solo en su fecha». Regístralo desde el panel del día con **Registrar**. Después edítalo a 25 | El movimiento de hoy sigue en 20; los siguientes dicen 25. El saldo de la cuenta bajó 20 una sola vez |
| 1.5 | Edita uno y pon una **Próxima fecha** de ayer | No deja: «La próxima fecha tiene que ser hoy o después.» |
| 1.6 | Si tienes uno con una fecha vencida sin registrar, intenta mover su fecha | No deja hasta que la registres u omitas |

## 2. Metas y depósitos en el Calendario (1.3.0)

| # | Qué hacer | Qué debe pasar |
|---|---|---|
| 2.1 ★ | En **Metas**, crea una de 500 con fecha objetivo dentro de este mes o el siguiente. Abre **Calendario** en ese mes | Ese día sale la meta como «Fecha objetivo · falta ahorrar», con 500 |
| 2.2 | Aporta 100 a la meta y vuelve al Calendario | Ahora dice 400 |
| 2.3 | En **Inversiones**, crea un depósito a plazo que venza en un mes que puedas ver | Ese día sale «Vence depósito», con lo que valdrá |
| 2.4 | Mira las cifras de arriba del Calendario antes y después de crear la meta | No cambian: son fechas para recordar, no pagos ni ingresos |

## 3. Importar de Bluecoins (1.3.0)

Guarda esto como `ejemplo.csv` (UTF-8). Imita la exportación en español, con datos inventados:

```csv
"Tipo","Fecha","Fijar hora","Nombre","Monto","Moneda","Tipo de cambio","Tipo de categoría","Categoría","Cuenta","Notas","Agrupación","Etiquetas","Estado"
"Balance inicial","2026-12-01 8:00:00","8:00","Prueba Banco","1000.00","PEN","1.0","(Cuenta nueva)","(Cuenta nueva)","Prueba Banco","","","","Ninguno"
"Balance inicial","2026-12-01 8:00:00","8:00","Prueba Efectivo","200.00","PEN","1.0","(Cuenta nueva)","(Cuenta nueva)","Prueba Efectivo","","","","Ninguno"
"Balance inicial","2026-12-01 8:00:00","8:00","Prueba Ahorro","100.00","USD","0.25","(Cuenta nueva)","(Cuenta nueva)","Prueba Ahorro","","","","Ninguno"
"Transferir","2026-12-03 9:00:00","9:00","A una cuenta oculta","-15.00","PEN","1.0","(Transferir)","(Transferir)","Prueba Banco","","","","Ninguno"
"Transferir","2026-12-04 9:00:00","9:00","Retiro","-50.00","PEN","1.0","(Transferir)","(Transferir)","Prueba Banco","","","","Ninguno"
"Transferir","2026-12-04 9:00:00","9:00","Retiro","50.00","PEN","1.0","(Transferir)","(Transferir)","Prueba Efectivo","","","","Ninguno"
"Transferir","2026-12-05 9:00:00","9:00","Cambio","10.00","USD","0.25","(Transferir)","(Transferir)","Prueba Ahorro","","","","Ninguno"
"Transferir","2026-12-05 9:00:00","9:00","Cambio","-40.00","PEN","1.0","(Transferir)","(Transferir)","Prueba Banco","","","","Ninguno"
"Gastos","2026-12-06 9:00:00","9:00","Suscripción","-8.50","USD","0.25","Prueba Ocio","Internet","Prueba Banco","anual","","viaje","Ninguno"
"Ingresos","2026-12-07 9:00:00","9:00","Sueldo de prueba","3500.00","PEN","1.0","Prueba Ingresos","Sueldo","Prueba Banco","","","","Conciliado"
```

| # | Qué hacer | Qué debe pasar |
|---|---|---|
| 3.1 ★ | **Integraciones → Importar un archivo**. Elige `ejemplo.csv`, deja «Ninguna (plantilla o Bluecoins)» y pulsa **Leer archivo** | Lo reconoce como Bluecoins. Pide cuenta para `Prueba Banco`, `Prueba Efectivo` y `Prueba Ahorro` |
| 3.2 ★ | En cada una, elige **Crear** | 7 listos y 1 que no se pudo leer: «Transferencia sin su otra mitad en el archivo.» Es lo correcto: su otra cuenta no está en el archivo |
| 3.3 ★ | Pulsa **Importar 7 movimientos** y abre **Cuentas** | `Prueba Banco` S/ 4376, `Prueba Efectivo` S/ 250 y `Prueba Ahorro` US$ 110 |
| 3.4 | Busca `Suscripción` en Transacciones | Son S/ 34, y la nota dice «USD 8.50. anual» |
| 3.5 | Sube el mismo archivo otra vez | 7 ya registrados: no se duplica nada. Pulsa **Descartar** |

Con tu exportación real, ten en cuenta:

- Si dos cuentas de Bluecoins se llaman igual, renombra una antes de exportar: el CSV no permite distinguirlas.
- Las transferencias con una cuenta oculta, o cuya otra mitad se eliminó, no entran.
- Lo importado no se deshace de una vez: se anula movimiento por movimiento.

### Sincronización automática (1.4.0)

Necesita la cuenta de servicio ya configurada en el servidor ([bluecoins-drive.md](../devops/bluecoins-drive.md)).

| # | Qué hacer | Qué debe pasar |
|---|---|---|
| 3.6 ★ | **Integraciones**: enciende «Sincronizar Bluecoins», comparte la carpeta con el correo que sale y pega su enlace. Pulsa **Ya la creé, comprobar** sin crear la carpeta con el código | Dice que todavía no la ve |
| 3.7 ★ | Crea la carpeta con el código y comprueba otra vez | Se abre la revisión con tus cuentas y categorías |
| 3.8 ★ | Crea antes tus tarjetas en **Cuentas**. Elige cada cuenta, pulsa **Crear las que faltan**, guarda y confirma | Dice «Sincronizando» y termina en uno o dos minutos. Los saldos coinciden con Bluecoins |
| 3.9 ★ | En el celular, registra un gasto y deja que Bluecoins sincronice. Pulsa **Sincronizar ahora** | Aparece una sola vez. Al abrirlo dice que viene de Bluecoins, sin Editar ni Anular |
| 3.10 | En el celular, edita ese gasto y luego elimínalo, sincronizando cada vez | Cambia el mismo movimiento, y después queda anulado |
| 3.11 | Apaga el interruptor y registra otro gasto en el celular | No llega. Lo anterior se queda |
| 3.12 | Con B, pega el enlace de la carpeta de A | No puede pasar de la comprobación: el código de B no está dentro |

### Enviar también a Bluecoins (1.5.0)

La primera vez, con el segundo celular y datos inventados.

| # | Qué hacer | Qué debe pasar |
|---|---|---|
| 3.13 ★ | Con la carpeta compartida como Lector, enciende **Enviar también a Bluecoins** | No se enciende y dice que la cambies a Editor |
| 3.14 ★ | Cámbiala a Editor en Drive y enciéndelo. Registra en la web un gasto con etiqueta, un ingreso y una transferencia. Pulsa **Sincronizar ahora** | En la lista pasan de «Sale con el próximo envío» a «Enviado». Lo anterior a encenderlo no aparece |
| 3.15 ★ | Abre Bluecoins en el celular y deja que sincronice | Aparecen los tres, una vez cada uno, y los saldos cuadran |
| 3.16 ★ | Edita uno en el celular, deja que sincronice y pulsa **Sincronizar ahora** | La web muestra el cambio, sin duplicarlo, y la lista queda vacía |
| 3.17 ★ | Pon el celular sin conexión y registra un gasto en él. Registra otro en la web y envíalo. Vuelve a conectar el celular | No se pierde ninguno. El de la web puede tardar otra revisión en llegar |
| 3.18 | Descarga una de las copias guardadas | Es un `.fydb` |
| 3.19 | Apágalo y registra otro gasto en la web | No llega al celular |

### Plantilla de Excel (sin publicar)

| # | Qué hacer | Qué debe pasar |
|---|---|---|
| 3.20 ★ | **Integraciones → Descargar plantilla**. Ábrela en Excel y, en una fila, elige **Tipo** y luego **Categoría** y **Cuenta** | Salen tus cuentas y categorías. Con «Gasto» solo las de gasto, con «Ingreso» solo las de ingreso |
| 3.21 ★ | Escribe un gasto, un ingreso y una transferencia entre `Prueba 1` y `Prueba 2`. Guarda y súbela, sin elegir cuenta | La reconoce como «Plantilla» con 3 listos. Al importar, los saldos cuadran |
| 3.22 ★ | En el mismo Excel añade una fila y súbelo otra vez | 3 ya registrados y 1 listo |
| 3.23 | Pega en **Cuenta** un nombre que no existe y sube el archivo | Esa fila sale en «No se pudieron leer», con el motivo y su número de fila. Las demás se pueden importar |
| 3.24 | Deja una fila sin categoría | Toma la de tus reglas, o la eliges en la lista de movimientos |
| 3.25 | Archiva una cuenta y descarga la plantilla otra vez | Ya no está en la lista |
| 3.26 ★ | Con «Enviar también a Bluecoins» encendido arriba, sube una plantilla con un gasto en una cuenta que esté en Bluecoins y otro en una que no | Al revisar sale arriba «Enviar esta importación también a Bluecoins», encendida. Dice cuántos aparecerán en tu celular y qué línea no se envía, con el motivo |
| 3.27 ★ | Apaga la opción e importa | No llega nada al celular ni sale en «Ver lo que va a tu celular» |
| 3.28 ★ | Sube otra plantilla, deja la opción encendida e importa. Abre Bluecoins unos minutos después | Aparecen una sola vez y los saldos cuadran |
| 3.29 | Sube un extracto de banco | No ofrece enviarlo |
| 3.30 ★ | Abre en el historial una importación que no se haya enviado a Bluecoins y pulsa «Deshacer importación» | Pregunta antes. Al aceptar, sus movimientos quedan anulados, los saldos vuelven a como estaban y la importación sale «Deshecha» |
| 3.31 | Vuelve a subir el mismo archivo | Entra todo como nuevo, sin duplicados |
| 3.32 ★ | Abre la importación que enviaste a Bluecoins en la 3.28 | No deja deshacerla y dice por qué |

## 4. Gastos compartidos y «Tu círculo» (1.2.0)

| # | Qué hacer | Qué debe pasar |
|---|---|---|
| 4.1 ★ | Con A, en **Gastos compartidos → Tu círculo**, invita el correo de B. Acepta con B desde el enlace | El enlace se muestra una sola vez. B aparece en **Miembros** |
| 4.2 | Abre «Tu círculo» también desde **Metas** y desde **Configuración → Espacio y miembros** | Es el mismo diálogo en los tres sitios |
| 4.3 ★ | Crea un grupo con B y un gasto de 100 pagado por A, a medias, registrado en `Prueba 1`. Ábrelo y pulsa **Editar**: cámbialo a 120 | B debe 60. En `Prueba 1` el gasto dice 120, sin duplicarse. A B le llega un aviso |
| 4.4 ★ | Con B, paga su parte. Mira el gasto otra vez | Ya no se puede editar ni cancelar |
| 4.5 | Con una deuda pendiente entre los dos, intenta que B salga del círculo | No deja: primero hay que saldarla |

## 5. Transacciones y transferencias (1.1.0)

| # | Qué hacer | Qué debe pasar |
|---|---|---|
| 5.1 ★ | Abre **Transacciones** en el mes en que creaste `Prueba 1` | Salen «Saldo al empezar el mes», «Cuentas abiertas este mes» y «Saldo al terminar el mes». Los 1000 iniciales no cuentan como ingreso |
| 5.2 ★ | Transfiere 100 de `Prueba 1` a `Prueba 2`, con comisión de 2. Después edítala a 150 | `Prueba 1` baja 152 en total y `Prueba 2` sube 150 |
| 5.3 | En **Inversiones**, intenta un rescate con fecha anterior al último aporte | No deja |

## 6. Preferencias, móvil y acceso (1.1.0)

| # | Qué hacer | Qué debe pasar |
|---|---|---|
| 6.1 | **Configuración → Preferencias**: cambia el formato de fecha y «La semana empieza el» | Las fechas cambian en toda la web, y el Calendario empieza en ese día |
| 6.2 | Marca «Ocultar los saldos al entrar», sal y vuelve a entrar | Los saldos están ocultos hasta que pulses el ojo |
| 6.3 | Abre la web en el celular | El espacio se cambia desde la barra de arriba; el tema, desde **Más** |
| 6.4 | Intenta entrar con una contraseña errónea y con un correo que no existe | El mensaje es el mismo en los dos casos |

## Al terminar

- Anula los movimientos de prueba, termina los programados y archiva las cuentas.
- Si algo falla, anota **el número de la prueba, qué hiciste, qué viste y la hora**. Con la hora se encuentra en los logs.
- Si todo va bien, aprueba prod en Jenkins: primero la API y después la web.
