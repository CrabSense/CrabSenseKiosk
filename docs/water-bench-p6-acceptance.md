# P6.7 acceptance gates (candidate, not a release)

Dependencies: hardware #23/#25, Kiosk #40/#41, BE #161, App #124, FE #75. Safety baseline hardware #24 already merged. Keep production flags disabled.

## Software integration
Use existing isolated WaterBench.CrossIntegration PostgreSQL service (127.0.0.1:55439, database/user water_bench_ci). Check out BE candidate 4edf84db66165b089bfee0b09ba8967b2341f0f4 into tests/_backend. Run:
dotnet test tests/WaterBench.CrossIntegration/WaterBench.CrossIntegration.csproj -p:EnableSensorDiagnosticIntegration=true
The opt-in test uses real API controllers, actual PostgreSQL migration, actual Kiosk parser/upload DTO, duplicate/conflict/peer/role/expiry checks, platform metadata-only and no assay evidence. Existing three-analyte synthetic test still runs. Do not run against production DB. Record test output, migration and exact SHAs. No claim of physical verification.

## Hardware acceptance
1. Disconnect actuator load power; verify GPIO1/2 divider and ADC max, MAX31865 wiring/reference, PT100 against reference thermometer, USB OTG VBUS.
2. Provision secure peers locally; flash diagnostic targets only. Check fresh raw sample on Master COM6, Slave COM10, boot and sequence, link-loss and stale expiry; camera JPEG CRC and lighting. Record evidence.
3. Enable isolated Kiosk diagnostic mode and explicit diagnostic sync with test station credentials. Verify local GET, backend receipt, PostgreSQL and area-scoped UI. Check denied outsider, no raw platform values, no old data after 3s.
4. Calibrate pH/TDS and temperature against standards. Raw diagnostic mode cannot run assays. Production integration still needs shared safe flow protocol with telemetry, calibrated sensor source and camera evidence, no legacy RS485 readiness assumption.
5. Only after supervised review and physical checks: test stop/watchdog, dose volume, valve routing, NO2/NO3/NH3 manual and scheduled cycles, image evidence, AI and publication. Never mark production accepted from synthetic data or CI alone.
