# Conectar Bluecoins con Google Drive

Qué hace falta para que el Worker lea la copia que Bluecoins guarda en Google Drive. La parte 1 se hace una vez por instalación; la parte 2, cada persona que quiera usarlo. Por qué se hace así: [ADR-025](../adr/ADR-025-sincronizar-bluecoins.md#conexión-con-google-drive).

## 1. Cuenta de servicio (quien administra)

Una cuenta de servicio es un «robot» con su propio correo. Solo ve las carpetas que alguien comparte con él.

1. En [Google Cloud Console](https://console.cloud.google.com/), crea un proyecto, por ejemplo `finanzashub`.
2. **APIs y servicios → Biblioteca**: busca **Google Drive API** y pulsa **Habilitar**.
3. **IAM y administración → Cuentas de servicio → Crear**. Ponle un nombre y termina **sin darle ningún rol**.
4. Abre la cuenta → **Claves → Agregar clave → Crear clave nueva → JSON**. Se descarga un archivo: es un secreto. Guárdalo fuera del repositorio y no lo pegues en chats ni correos.
5. Conviértelo en una sola línea:

   ```bash
   base64 -w0 clave.json          # Linux o Git Bash
   ```

   ```powershell
   [Convert]::ToBase64String([IO.File]::ReadAllBytes("C:\ruta\clave.json"))
   ```

6. En el servidor, añade esa línea a **los dos** ficheros del entorno, `finanzas-hub-api.env` y `finanzas-hub-worker.env`, y redespliega los dos:

   ```
   Bluecoins__GoogleServiceAccount=<la línea>
   ```

La API la usa para comprobar la carpeta y mostrar la vista previa; el Worker, para sincronizar. Sin la clave, la sección no aparece en la web y nadie llama a Google. Con una clave ilegible, Production no arranca.

### En local

El nombre cambia: en `user-secrets` se escribe con **dos puntos**, no con `__`, que solo vale en variables de entorno y ficheros `.env`. La API y el Worker comparten los secretos, así que basta una vez, desde `finanzas-hub-api`:

```powershell
dotnet user-secrets set "Bluecoins:GoogleServiceAccount" "<la línea>" --project src/PersonalFinance.Api
```

Después hacen falta tres terminales abiertas a la vez. Tras cambiar un secreto hay que reiniciar las dos primeras:

```powershell
dotnet run --project src/PersonalFinance.Api      # desde finanzas-hub-api
dotnet run --project src/PersonalFinance.Worker   # desde finanzas-hub-api
npm start                                         # desde finanzas-hub-web
```

No hace falta pantalla de consentimiento, ID de cliente OAuth ni verificación de Google.

## 2. Conectar la carpeta (cada persona)

En la web, **Integraciones → Sincronizar Bluecoins**:

1. En Google Drive, comparte la carpeta de Bluecoins con el correo que muestra la pantalla, como **Lector**. Sirve la carpeta que contiene `QuickSync` o la propia `QuickSync`.
2. Pega el enlace de la carpeta.
3. Crea dentro una carpeta vacía con el código que se muestra. Demuestra que la carpeta es tuya; después puedes borrarla.
4. Pulsa **Ver qué traería**, elige a qué corresponde cada cuenta y categoría, guarda y confirma.

Hasta confirmar no entra nada. Una tarjeta de crédito se crea antes en **Cuentas**, porque pide su línea y sus fechas.

**Cambiar de cuenta de Google:** comparte la carpeta desde la cuenta nueva y usa **Cambiar de carpeta o cuenta de Google**. Lo sincronizado y las equivalencias se quedan.

**Enviar también a Bluecoins (opcional):**

1. En Google Drive, cambia el permiso de ese correo de Lector a **Editor**.
2. En la web, enciende **Enviar también a Bluecoins**.

Solo va lo que registres desde ese momento. La app lo descarga en su siguiente sincronización y puede pedir que la reinicies. Antes de cada envío se guarda la copia que había; las tres últimas se pueden descargar.

**Dejar de usarlo:** apaga el interruptor. Para retirar también el permiso, quita el correo de la carpeta en Drive.

## Si algo falla

| Qué se ve | Causa habitual |
|---|---|
| No aparece la sección | La API no tiene la clave, o no se reinició. En local, suele ser el nombre escrito con `__` en lugar de `:`. También pasa con una web o una API anteriores a esta versión |
| Error 502 en todo, también en `/hubs/realtime` | La API está parada: la web no tiene a quién llamar |
| «No podemos abrir la carpeta» | No está compartida con ese correo, o el enlace es de otra |
| «Google Drive no respondió», siempre | La Google Drive API no está habilitada en el proyecto, o la clave se eliminó. El log dice el código de respuesta |
| «Sincronizando» no termina | El Worker está parado o no tiene la clave |
| «La carpeta está compartida solo para leer» | El correo sigue como Lector en Drive |
| Algo enviado no aparece en el celular | La app aún no sincronizó, o su copia era más reciente: se envía otra vez en la revisión siguiente |
| «No se pudo leer la copia» | Bluecoins cambió su formato: hay que revisarlo antes de aceptarlo |

**Rotar la clave:** crea otra en la misma cuenta de servicio, cambia los dos `.env`, redespliega y elimina la anterior. El correo no cambia, así que nadie tiene que volver a compartir.
