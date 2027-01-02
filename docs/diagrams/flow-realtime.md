# Flujo de tiempo real

```mermaid
sequenceDiagram
    autonumber
    actor J as Juan (cliente)
    participant HUB as RealtimeHub
    participant CMD as Comando de Brian (API)
    participant API as API REST

    J->>HUB: Conecta (cookie de sesión)
    HUB->>HUB: Asocia la conexión a la persona de la cookie
    Note over CMD: Brian publica un gasto
    CMD->>CMD: El caso de uso pide la señal para cada participante (IRealtimeNotifier)
    CMD->>CMD: COMMIT
    CMD->>HUB: resource.changed a Juan (Clients.User)
    HUB-->>J: { resource, id, reason }
    J->>API: GET W/shared-groups/{id}
    API-->>J: Datos autorizados
```

El hub no acepta nada del navegador: solo envía. La señal sale después del commit. Lo que crea un job del Worker no pasa por el hub: el cliente lo recoge con el sondeo de respaldo.
