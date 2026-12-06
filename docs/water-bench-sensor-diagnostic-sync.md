# P6.5 diagnostic cloud sync
For the read-only Wi-Fi gateway, leave `SensorDiagnosticsOnly=false` and configure
`WifiListenAddress`, the two authenticated boards and `BackendStationId`. The
gateway reads pH GPIO1 and TDS GPIO2 millivolts reported by the ESP32-S3
slave. It uses `SlaveHardwareId` as the diagnostic peer. Enable
`EnableSensorDiagnosticSync` and point `EdgeGateway:BackendUrl` at the
station's HTTPS Backend to display fresh readings in the web interface.

For isolated COM commissioning:
Stacked on Kiosk #40; requires BE #161. Explicit WaterBench:EnableSensorDiagnosticSync=true plus SensorDiagnosticsOnly=true, BackendStationId and registered SensorPeerMac, valid HTTPS EdgeGateway and kiosk credential. All supervised control, schedule and batch/media/NH3 sync flags remain false. No redirect, no retry of historical readings, no spool. Only fresh raw observations, age and UTC observation timestamp, one attempt per sequence. Clock synchronization required. BE expires observations after 3 seconds including age. Disconnect does not send a command or fabricate a sample. No production deployment.
