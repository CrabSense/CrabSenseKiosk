# WF04 recovery commissioning

Use start-waterbench.ps1 with the existing private commissioning JSON and the PFX matching the current LAN IP and firmware CA. The first run saves only non-secret paths, board IDs and IP in an ignored local profile. Subsequent runs need no arguments. It explicitly disables physical control and sync. Reserve the IP in DHCP and renew the CA/leaf before expiration. Do not commit keys, PFX or private JSON.

Independent heartbeat flags are opt-in via WaterBench__EnableIndependentWifiHeartbeat=true only after BE supports them. A single fresh pong is link evidence, not readiness. The paired transport still closes both sockets on loss; automatic commissioning reconnect requires the corresponding firmware PR. A lost session remains inspection-locked; no automatic command replay.

Acceptance: disconnect one board, observe role-specific log, reconnect both without reset, verify inventory retry and independent fresh pongs; verify recoveryRequired stays true and no pump/valve motion or old command replay. Reset only after physical inspection. Repeat for both roles, Wi-Fi outage, NTP delay, Kiosk restart, expired/wrong certificate and partial line timeout. Real hardware acceptance pending.
