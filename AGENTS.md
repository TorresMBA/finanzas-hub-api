# AGENTS.md — PersonalHub

Punto de entrada para personas y agentes que cambian este repositorio. La documentación completa está en [docs/README.md](docs/README.md); lee solo lo que la tarea necesite.

## Qué es

Finanzas personales y colaborativas. Backend .NET 10 (monolito modular, PostgreSQL) en `finanzas-hub-api/`, frontend Angular 22 en `finanzas-hub-web/`. Pensado para unos 10 usuarios y una persona que lo mantiene: se prefiere lo simple.

El backend tiene dos entradas, la API (`Controllers/<Módulo>`) y el Worker (`Jobs/<Módulo>`). Las dos llaman a los casos de uso de `Modules.<Módulo>/Application`, que usan `Modules.<Módulo>/Domain`.

## Prioridades

1. Corrección financiera.
2. Privacidad y autorización.
3. Fronteras entre módulos.
4. Integridad y auditoría.
5. Idempotencia.
6. Testabilidad y mantenibilidad.

## Reglas que no se negocian

**Privacidad.** Pertenecer a un workspace no da acceso a lo financiero de otros miembros. Lo privado es de la persona. Un workspace tiene tipo ([ADR-023](docs/adr/ADR-023-tipos-de-espacio.md)):
- En uno de tipo **Personal** (el personal de cada persona, o uno creado para compartir), lo privado es el del workspace personal de quien mira, sea cual sea el que tenga abierto ([ADR-021](docs/adr/ADR-021-finanzas-privadas-de-la-persona.md)).
- Uno de tipo **Negocio** u **Otros** tiene libros propios, que solo usa su dueño, y no admite miembros, metas ni gastos compartidos.

Lo privado lleva `workspace_id` y `owner_user_id` e implementa `IOwned`. El filtro global de EF lo aísla con el libro resuelto, que los módulos piden a `IBook`. Lo colaborativo (metas y gastos compartidos) se autoriza por participación en el recurso. Ningún rol ve datos privados ajenos. Un recurso ajeno responde 404.

**Dinero.** `decimal` siempre, moneda explícita. El saldo se deriva de los asientos; no existe una columna de saldo. Una transferencia no es ingreso ni gasto. Nada financiero se borra: se anula. Solo se elimina lo que nunca se usó, y cada módulo que apunta a algo de otro lo dice por un puerto de uso ([ADR-024](docs/adr/ADR-024-eliminar-lo-que-nunca-se-uso.md)).

**Módulos.**

- Un módulo es un proyecto, `Modules.X`, con carpetas `Domain`, `Application` y `Contracts`. De otro módulo solo se usa su `Contracts`, y solo siguiendo el grafo de [docs/diagrams/modules.md](docs/diagrams/modules.md).
- `Domain` no depende de nada salvo `BuildingBlocks.Domain`. `Application` no depende de `Infrastructure`, de Npgsql ni de ASP.NET.
- Cada entrada va en la carpeta de su módulo y no toca persistencia: los controllers en `PersonalFinance.Api/Controllers/X`, los jobs en `PersonalFinance.Worker/Jobs/X`. Solo llaman a handlers.
- Un solo `AppDbContext`, en `PersonalFinance.Infrastructure`, con un esquema de PostgreSQL por módulo. Un módulo llega a sus tablas por su interfaz `IXDb`. Entre módulos se guarda el id, sin propiedad de navegación.
- `BuildingBlocks` no referencia módulos, y ningún módulo referencia `Infrastructure`.

Los tipos de un módulo son públicos, así que el compilador no impide nada de esto: lo impiden los tests de arquitectura. Si uno falla, se corrige el código, no el test.

**Casos de uso.**

- Un handler por caso de uso (`ICommandHandler` o `IQueryHandler`), que devuelve `Result<T>`. Las reglas de negocio no lanzan excepciones.
- Los handlers no llaman a `SaveChanges`; lo hace el decorador de transacción.
- Un comando con efecto financiero implementa `IIdempotentCommand`.
- Cada acción de negocio relevante se registra con `IAuditLog`.
- Para que otro módulo reaccione: evento de dominio declarado en `Contracts/Events` y un `IDomainEventHandler` en el módulo que reacciona. Se entrega en proceso, dentro de la transacción del comando: si la reacción falla, el comando se revierte.
- Una reacción no llama a nada externo. Para enviar un correo o un WhatsApp escribe en la cola de envíos, que procesa un job.

**No añadir** sin justificarlo en un ADR: MediatR, AutoMapper, repositorios o unidades de trabajo genéricos, Redis, colas externas, Hangfire, Quartz, NgRx. Tampoco lo que se retiró en el [ADR-019](docs/adr/ADR-019-simplificacion-de-la-plataforma.md): outbox, eventos de integración, un `DbContext` por módulo, proyectos `Contracts` separados o Minimal APIs dentro de los módulos.

## Cómo se trabaja

Por porciones verticales, en el orden de [docs/roadmap/implementation-order.md](docs/roadmap/implementation-order.md): dominio y sus tests, handler y su test de integración, configuración EF y migración, controller y contrato OpenAPI, casos de seguridad, pantalla con sus cuatro estados. Cómo se añade un módulo está en [docs/backend/structure.md](docs/backend/structure.md).

Ramas con git flow en los dos repositorios: `main` (producción, un tag por versión), `develop` (integración), y `feature/*`, `release/*` y `hotfix/*` de vida corta, fusionadas con `--no-ff`. El trabajo sale de `develop`, nunca directo a `main` ([docs/getting-started/workflow.md](docs/getting-started/workflow.md#4-git)).

Una feature está terminada cuando cumple [docs/getting-started/definition-of-done.md](docs/getting-started/definition-of-done.md).

Al empezar y al cerrar una fase se actualiza [docs/roadmap/status.md](docs/roadmap/status.md): el estado de cada fase y lo que cada una dejó pendiente.

## Comandos

```powershell
# Backend (desde finanzas-hub-api)
dotnet build PersonalFinance.slnx
dotnet test PersonalFinance.slnx                 # integración: Docker, o PERSONALFINANCE_TEST_POSTGRES
tools/add-migration.ps1 -Name Nombre
tools/update-openapi.ps1                         # tras cambiar la API
node tools/update-db-docs.mjs                    # tras una migración: regenera docs/backend/database.md
dotnet run --project src/PersonalFinance.Api     # http://localhost:5166
dotnet run --project src/PersonalFinance.Worker  # jobs

# Frontend (desde finanzas-hub-web)
npm run build
npm test -- --watch=false
npm run lint
npm run api:generate                             # tras actualizar el contrato
npm run e2e                                      # requiere la API en marcha
```

## Frontend

- Angular sin zonas, componentes standalone, signals. Archivos y clases sin sufijo de rol (`shell.ts`, `class Shell`).
- `core` (singletons sin UI), `shared` (UI reutilizable sin negocio), `layout` (marco), `features/<sección>`. Una feature no importa a otra; ESLint lo comprueba.
- Los tipos de la API se generan; no se escriben a mano.
- Cada vista implementa carga, vacío, error y datos.
- Los colores y medidas salen de los tokens de `src/styles/_tokens.scss`, que son los del mock salvo cuatro del tema claro (`--ac`, `--bl`, `--rd`, `--am`), oscurecidos, y `--rd` del oscuro, aclarado, para llegar a contraste AA. Un color nuevo de texto también cumple 4.5:1.

## Estado

Fases 0 a 13 terminadas: plataforma, cuentas y sesión (Identity), workspaces con miembros, roles e invitaciones, categorías y tags privados por usuario (Categories), cuentas con ingresos y gastos (Ledger I), y transferencias, tarjetas de crédito, patrimonio, tipo de cambio e Inicio (Ledger II y Reporting), presupuestos mensuales por categoría (Budgets), bandeja de avisos con correo y tiempo real (Notifications), movimientos programados con su calendario (Scheduling), metas personales y compartidas (Goals), gastos compartidos entre miembros (SharedExpenses), importación de archivos de banco y de Bluecoins con reglas de clasificación (Integrations), avisos y consultas por WhatsApp con teléfono verificado, reportes por mes, trimestre y año con exportación a Excel y CSV y búsqueda global (Reporting), e inversiones con su valor, depósitos a plazo y patrimonio sin doble conteo (Investments). Sobre eso, la versión 1.0 endureció la aplicación para producción ([CHANGELOG.md](CHANGELOG.md)). Trajo sesiones revocables, registro solo con invitación, WhatsApp tras `WhatsApp:Enabled`, validación de la configuración de Production, CSP, contraste AA y una lista previa a producción ([docs/devops/go-live.md](docs/devops/go-live.md)). La 1.1.0 (29-dic-2026) añadió el saldo del mes explicado y la edición de transferencias, y corrigió lo que encontró una auditoría de seguridad y funcionamiento. La 1.2.0 (30-dic-2026) añadió editar un gasto compartido y «Tu círculo». La 1.3.0 (31-dic-2026) añadió editar un programado, semanas y quincenas, metas y depósitos en el Calendario y el lector de la copia de Bluecoins ([ADR-025](docs/adr/ADR-025-sincronizar-bluecoins.md)). La 1.4.0 (1-ene-2027) añadió sincronizar Bluecoins desde Google Drive. La 1.5.0 (1-ene-2027) añadió enviar a Bluecoins lo que se registra en la web ([ADR-026](docs/adr/ADR-026-escribir-en-bluecoins.md)). La 1.6.0 (1-ene-2027) añadió la plantilla de Excel para importar, que también puede ir a Bluecoins, y deshacer una importación. La 1.6.1 (1-ene-2027) corrigió lo que encontró una auditoría general. Lo siguiente está en [docs/roadmap/plan-webapp.md](docs/roadmap/plan-webapp.md). El tablero está en [docs/roadmap/status.md](docs/roadmap/status.md).

Un cambio que afecta a quien despliega (una clave de configuración nueva, un paso de despliegue) va también en [CHANGELOG.md](CHANGELOG.md) y en [docs/devops/configuration.md](docs/devops/configuration.md).
