# WaterBench control from the Web

The Web uses the Backend command queue. Kiosk makes an outgoing HTTPS request to
`POST /api/edge/water-bench/control-sync` using its provisioned `X-Kiosk-Key`.
The browser does not receive that key or call the loopback operator API.

## Enable on an existing station

Use the existing launcher with its usual local settings and add:

```powershell
.\start-waterbench.ps1 -Production -BackendStationId <registered-station-guid> -EnableWebControl -RequireScheduleApproval
```

The existing `SettingsPath`, certificate, Kiosk address and board IDs must already
be supplied or saved by the launcher. `EnableWebControl` requires `Production`
and an explicit registered station ID. Omitting it leaves Web control disabled.
`RequireScheduleApproval` makes each due schedule slot wait for the operator.
Omitting that switch preserves the existing automatic-dispatch production default.
For service deployments, set `WaterBench__EnableBackendControl=true` alongside
the existing `Enabled`, `EnableSupervisedControl`, `UseBackendSchedule`, station,
media/timeline synchronization and provisioned Backend settings.

The Backend and Web must include the matching WaterBench control routes and DB
migration before enabling the worker. Kiosk polls every two seconds. A missing
or old runtime snapshot disables Web actions until communication recovers.

## Operator flow

1. Open the station control panel. Kiosk publishes identity, current firmware
   state, recovery readiness, cleaning status, captures and schedule state.
2. After a process start/reconnect, inspect the station and explicitly confirm
   recovery when `recoveryReadiness=operator_inspection_required`. The existing
   fresh idle checks remain mandatory; recovery sends no physical command.
3. Stage measured assay/cleaning profiles when needed. They are controller RAM
   settings; batch reset clears assay profiles and cleaning reset clears cleaning
   profiles. The Web provides typed numeric fields without invented defaults.
4. Start a manual batch or approve the current schedule slot. Automatic schedule
   dispatch retains its existing configuration; the UI displays that setting.
5. Follow the current `operatorPrompt`: route, sample/mixing confirmation,
   optical positioning, saved-image confirmation, or cleaning route/verification.
   Each prompt has a stage-specific ID, preventing an old click from confirming
   a later step. NO3 powder mixing includes a ten-second `notBefore` time.
6. Reaction countdowns help prepare the camera. Firmware currently permits only
   ten seconds after the reaction deadline to confirm optical positioning. Keep
   the panel visible; no prompt is auto-confirmed by Kiosk or the Web.
7. Follow firmware completion and synchronization, then use the existing
   assessment/review/publication panels.

Firmware can withdraw a route while other samples react if the remaining
preparation window no longer keeps image deadlines apart. Its optional
`BATCH STATUS.route_pending` field (0 none, 1 NO2, 2 NO3, 3 NH3) makes Kiosk
remove that Web prompt. A rejected ACK arriving later cannot restore it.
When the firmware offers a new route window, Kiosk assigns a new prompt ID;
an old queued confirmation does not apply. Older firmware without the field
retains the existing prompt behavior. Sample and reagent timing is unchanged.

## Command outcomes and interrupted work

`awaiting_ack` means a command was recorded and sent. `acknowledged` requires a
matching firmware ACK. `accepted` is local acceptance of operations such as
recovery, a status probe or best-effort STOP. These states do not mean the physical
batch has finished. Batch completion is reported separately in firmware evidence.

The Backend delivers each queue item once. Kiosk saves a receipt before dispatch,
and the existing session writes the command journal before UART transmission.
An interrupted delivery or uncertain ACK is reconciled as `unknown_no_replay`.
Neither component automatically sends that physical command again. Reconnecting
does not release the recovery gate.

After STOP or a terminal firmware fault, an explicitly inspected batch/cleaning
reset may be offered when the gateway boot/sequence is known and fresh telemetry
shows idle, disarmed outputs and healthy storage. The reset uses the ordinary
journal and firmware ACK. Recovery remains locked until fresh idle status and a
separate inspection confirmation. Unknown gateway sequence, active outputs or a
lost connection remain blocked and are reported with a specific readiness reason.
STOP remains best-effort if writing the remote receipt fails; the UI does not
represent it as a physically verified emergency stop.

## API contract

Request: `stationId`, `configurationVersion`, `connectionId`, `bootId`,
`observedAt`, `status`, `schedule`, `outcomes`.
Each outcome is `{requestId,status,message}`.

Response data: `stationId`, `configurationVersion`, `commands` (at most one),
`reconcileRequestIds`, `receivedAt`. Reconciliation IDs only request journal
lookups; they are never dispatch instructions.

Commands bind expected configuration, connection, boot, batch and (when relevant)
prompt ID; have a deadline and operator reason; and contain typed actions only.
The allowlist includes manual/scheduled batch, route/confirm/optical/image,
status/STOP/reset, cleaning, recovery, schedule approval and bounded profiles.
Arbitrary UART strings, pulses and dosing commands are not accepted.

Assay profile values: NO2/NH3 use source ms, sample ms, reagent 1 µL, reagent 2 µL,
drain ms, total drain ms. NO3 adds reagent 3 µL before the two drain fields.
Cleaning profile values: source ms, fill ms, settle ms, drain ms, total ms, cycles.
Existing `BuildCommand` bounds and firmware interlocks apply.

Local remote receipts are in the `web-control` subdirectory of the configured
evidence directory. Command and measurement evidence keep their existing paths.
The worker follows fixed HTTPS paths, bounds responses and does not follow redirects.
