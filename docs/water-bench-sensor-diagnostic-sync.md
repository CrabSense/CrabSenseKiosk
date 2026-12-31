# Read-only WaterBench sensor display

With loads isolated, use the matching registered Master, Slave and station ID.
The Kiosk reads the Slave's own reference file from the calibration folder under the evidence directory.
For local development with the API listening on 127.0.0.1 port 5080, run the following in PowerShell.

```powershell
.\start-waterbench.ps1 -SyncSensorDisplay -BackendStationId <station-guid> -LocalApi
```

For a provisioned HTTPS backend, omit `-LocalApi`. This mode rejects `-Production` and keeps remote control, schedules, assay and media sync off.
Install the WaterBenchFieldReadings EF migration before starting the new API.
Schema 2 sends the raw channels and a separate one-point estimate. The raw values remain uncalibrated.
A faulty RTD suppresses temperature and temperature-compensated TDS. The display cannot trigger alarms or actuators.
The API retains the last observation per UTC minute for the station and area. Charts show one reference period at a time.
A diagnostic expires at five seconds. Dashboard and Monitoring hide the current estimate after fifteen seconds while keeping chart history.

## Raw diagnostic sync
For the read-only Wi-Fi gateway, leave `SensorDiagnosticsOnly=false` and configure
`WifiListenAddress`, the two authenticated boards and `BackendStationId`. The
gateway reads pH GPIO1 and TDS GPIO2 millivolts reported by the ESP32-S3
slave. It uses `SlaveHardwareId` as the diagnostic peer. Enable
`EnableSensorDiagnosticSync` and point `EdgeGateway:BackendUrl` at the
station's HTTPS Backend to display fresh readings in the web interface.

For isolated COM commissioning:
Stacked on Kiosk #40; requires BE #161. Explicit WaterBench:EnableSensorDiagnosticSync=true plus SensorDiagnosticsOnly=true, BackendStationId and registered SensorPeerMac, valid HTTPS EdgeGateway and kiosk credential. All supervised control, schedule and batch/media/NH3 sync flags remain false. No redirect, no retry of historical readings, no spool. Only fresh raw observations, age and UTC observation timestamp, one attempt per sequence. Clock synchronization required. Kiosk excludes samples aged 3 seconds or more. The API expires raw observations after 5 seconds including transport time. Disconnect does not send a command or fabricate a sample. No production deployment.
