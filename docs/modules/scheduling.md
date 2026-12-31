# Módulo Scheduling

| | |
|---|---|
| Responsabilidad | Reglas recurrentes y pagos programados, ocurrencias, recordatorios y la proyección de calendario |
| Aggregate roots | `RecurringRule`, con sus `Occurrence` (todo en `Domain/RecurringRule.cs`) |
| Enumeraciones | `RuleType`, `RuleFrequency`, `PostingMode`, `RuleStatus`, `OccurrenceStatus` |
| Posee | Esquema `scheduling` |
| Consulta de otros | `Ledger.Contracts` (registrar y leer movimientos, vencimientos de tarjeta), `Notifications.Contracts` (recordatorios y fallos), `Workspaces.Contracts` (los espacios que recorre el ciclo del Worker), `Categories.Contracts` (validar y nombrar la categoría de una regla) |
| Expone | `IScheduleQueries` (próximos pagos, para Reporting e Investments) `IScheduleCycleStep` (un paso que otro módulo añade al ciclo diario) e `ICalendarDates` (las fechas que otro módulo pone en el Calendario) |
| Eventos | Ninguno: el ciclo (`RunScheduleCommand`, desde `RunDueOccurrencesJob`) registra lo que vence y publica los avisos directamente |

Pendiente (fase 7 en [status.md](../roadmap/status.md)), descrito en el diseño original y no construido: `WeekendPolicy`, `RecurrenceCalculator` y `CalendarProjection` como servicios de dominio, `IRecurringRules` e `IScheduledActionHandler`, las reacciones a `MemberRemoved` y `CategoryArchived`, y los eventos `ReminderDue`, `OccurrencePosted` y `OccurrenceFailed`. Las filas de las tablas siguientes que los nombran describen ese diseño.

Qué es propio y qué se proyecta:

| Concepto | Dueño | En el calendario |
|---|---|---|
| Regla recurrente o pago programado | Scheduling | Ocurrencias futuras calculadas, no almacenadas |
| Ocurrencia registrada u omitida | Scheduling | Fila por `(regla, fecha)` |
| Recordatorio | Scheduling define el aviso, Notifications lo entrega | No es un ítem aparte |
| Movimiento ya registrado | Ledger | Leído por contrato |
| Vencimiento de tarjeta y cuota | Ledger | Leído por contrato |
| Fecha objetivo de meta | Goals | Vía `ICalendarDates` |
| Aporte automático a una meta | Goals | No está: necesita `IScheduledActionHandler` |
| Vencimiento de depósito a plazo | Investments | Vía `ICalendarDates` |

| Caso de uso | Autorización | Entrada | Reglas | Efectos y eventos |
|---|---|---|---|---|
| CreateRecurringRule | Dueño | plantilla (transacción o transferencia), frecuencia, intervalo, inicio, fin, modo, recordatorio | Las cuentas y la categoría son propias; un gasto exige categoría | — |
| EditRecurringRule | Dueño | todas las condiciones, salvo si es ingreso o gasto | No toca lo registrado u omitido; mover las fechas, solo desde hoy y sin vencidas por resolver | Auditoría `scheduling.rule.edited` |
| PauseRule, ResumeRule, EndRule | Dueño | id | — | — |
| ConfirmOccurrence | Dueño | regla, fecha, monto real opcional | Única por `(regla, fecha)` | Registra en Ledger en la misma transacción |
| SkipOccurrence | Dueño | regla, fecha | Única por `(regla, fecha)` | — |
| RunDueOccurrences (Sistema) | Actúa como el dueño de la regla | — | Sin relleno retroactivo; si el dueño perdió acceso, pausa la regla y avisa | Registra las de modo automático; emite recordatorios deduplicados |
| GetCalendar, GetUpcoming (queries) | Dueño | rango, filtro | — | Composición de propios y proyectados; saldo proyectado |

## Estado tras la fase 7

Implementado: `CreateRecurringRule` (`POST W/recurring-rules`), pausar, reanudar y terminar (`POST W/recurring-rules/{id}/pause|resume|end`), `ConfirmOccurrence` y `SkipOccurrence` (`POST W/recurring-rules/{id}/occurrences/{fecha}/confirm|skip`), `ListRecurringRules`, `GetCalendar` (`GET W/calendar?from&to`, 92 días como máximo) y `RunSchedule`, el ciclo que el Worker corre cada 15 minutos como cada persona en cada uno de sus workspaces (`RunDueOccurrencesJob`). `IScheduleQueries` da a Reporting los próximos pagos del Inicio.

Una regla es un ingreso o un gasto, una vez, cada semana, cada quincena (el 15 y el último día del mes, no cada 14 días), cada mes o cada año, automática o con confirmación, con recordatorio opcional. Sus ocurrencias son una colección propia con clave `(rule_id, scheduled_on)`: solo existe la fila de lo registrado u omitido. El registro pasa por `ILedgerPosting` con la clave `scheduling:{regla}:{fecha}`.

Diferido: transferencias programadas e `IScheduledActionHandler`. Las diferencias con el diseño están en [phases.md](../roadmap/phases.md).

**Editar (31-dic-2026).** `PATCH W/recurring-rules/{id}` cambia la misma regla, en lugar de terminarla y crear otra como decía el diseño: cada ocurrencia registrada guarda su fecha, su monto y su operación, así que la historia no depende de la regla. Las condiciones nuevas valen para toda fecha sin resolver, también las vencidas: es lo que permite arreglar una regla que se pausó por una cuenta archivada. `startsOn` se manda solo si se mueven las fechas; sin él se conserva el día original (una regla del 31 sigue siendo del 31 aunque su próxima fecha sea el 28). Con fechas vencidas sin resolver, mover las fechas se rechaza (`scheduling.rule.has_overdue`), porque desaparecerían del calendario; un pago único sí se puede aplazar.

**Fechas de otros módulos (31-dic-2026).** `ICalendarDates` es el `ICalendarItemProvider` del diseño: Goals pone la fecha objetivo de las metas abiertas en las que participa la persona, en el espacio donde viven, con lo que falta ahorrar; Investments, el vencimiento de sus depósitos abiertos, con lo que valdrán. No suman a los pagos ni al saldo proyectado: llegar a una meta o recuperar un depósito no es un ingreso ni un gasto.

Desde el ADR-021 las reglas viven en el libro de su dueño (`IBook`) y el ciclo corre una vez por libro: el personal de cada persona y cada Negocio u Otros (ADR-023).

**Eliminar (ADR-024).** `DELETE W/recurring-rules/{id}` borra una regla que nunca registró un movimiento (omitir una fecha no cuenta); si registró alguno, se termina. `RecurringRuleResponse.canDelete` lo dice. Scheduling responde por `IAccountUsage` e `ICategoryUsage`: una cuenta o categoría a la que apunta una regla, terminada o no, no se elimina.
