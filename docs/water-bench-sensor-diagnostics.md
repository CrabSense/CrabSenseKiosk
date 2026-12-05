# P6.5 candidate: local raw sensor diagnostics

Requires firmware PR #25 (secure raw sensor radio). Configure WaterBench Enabled=true, SensorDiagnosticsOnly=true, MasterPort=COM6, SensorPeerMac=actual provisioned slave MAC (12 hex), LocalOperatorKey >=32 chars. All control, schedule and sync flags must remain false. No slave serial connection, no commands, no inventory/handshake, no DB or backend upload. This is a separate isolated commissioning mode, not a production gateway.

GET /api/water-bench/sensor-diagnostics uses the existing loopback/operator-key gate and no-store. It returns raw mV and RTD ADC counts only, with source, boot, sequence, age, fresh and uncalibrated_diagnostic. Values null on stale, link loss, disconnect, malformed data, peer mismatch or retired boot. Duplicate samples do not renew freshness. pH/TDS ppm/temperature always null. Local serial port and peer configuration are trusted commissioning boundaries, not remote station authentication.

Remaining: physical acceptance and calibration, authenticated station-scoped BE contract and separate diagnostic persistence, UI role checks, full cross-repo CI. Do not publish raw values as water quality or NH3 evidence.
