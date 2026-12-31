# WaterBench TLS commissioning

Set `WaterBench__Enabled=true`, the two inventory hardware IDs, and
`WaterBench__WifiListenAddress` to the Kiosk LAN address. Configure
`WaterBench__WifiPort` (default 8096), `WaterBench__WifiCertificatePath`
(PKCS#12 with its private key), `WaterBench__WifiCertificatePassword`, and
distinct `WaterBench__WifiMasterKey` / `WaterBench__WifiSlaveKey` values
(32 random bytes encoded as 64 hexadecimal characters). Keep credentials in
local protected configuration. With a Wi-Fi listener configured, the worker
does not open either COM port or fall back to UART.

Leave supervised control disabled for commissioning. Power both logic boards
independently before disconnecting the USB-UART cables and keep actuator power
isolated. Use the existing loopback API key to check
`GET /api/water-bench/status` for both matching manifests, a current telemetry
timestamp, and `gatewayReady=true`. Leave the camera on the slave's USB OTG port.

`POST /api/water-bench/wifi/camera-probe` requests one fresh image from the slave
through the same authenticated TLS session. It requires both boards to declare
their outputs disabled and verifies capture ID, ordered chunks, CRC and JPEG
decode before returning the image. The probe is local diagnostic evidence and
does not create an assay or upload a frame to Backend. Assay capture still uses
the existing WF04 session and evidence validation.

### Monitoring the station USB camera

For the approved `CAM_WATER_BEND` camera, add `-SyncCameraStatus` to an existing
`-SyncSensorDisplay -BackendStationId <station-id>` launch. This option is off
by default and is incompatible with supervised control. Direct launches use
`WaterBench__EnableCameraHealthSync=true` with the same read-only sensor settings.

The Kiosk checks a fresh JPEG after startup and waits one minute between checks.
Busy or disconnected sessions defer the check. The station ID, board IDs, time
and verification outcome go to `/api/edge/water-bench/camera-status`. The image
stays in memory. Inspect `cameraHealth` in the authenticated local status response
to confirm that the backend acknowledged the check. A failed image keeps the
previous successful frame time. Missing reports expire after three minutes by
default, subject to the configured camera timeout.

On an established-session disconnect, Kiosk closes both connections and
records inspection required. Restart the boards and Kiosk only after checking
the equipment. The transport does not replay queued commands after reconnect.
