namespace CrabSenseKiosk.Services.WaterBench;

public sealed class WaterBenchOptions
{
    public const string SectionName = "WaterBench";
    public bool Enabled { get; set; }
    public bool EnableIndependentWifiHeartbeat { get; set; }
    public bool SensorDiagnosticsOnly { get; set; }
    public bool EnableSensorDiagnosticSync { get; set; }
    public bool EnableCameraHealthSync { get; set; }
    public string SensorPeerMac { get; set; } = "";
    internal bool WifiSensorDiagnostics => !SensorDiagnosticsOnly && !string.IsNullOrWhiteSpace(WifiListenAddress);
    internal string DiagnosticPeer => WifiSensorDiagnostics ? SlaveHardwareId : SensorPeerMac;
    internal bool DiagnosticConfigurationValid => (SensorDiagnosticsOnly || WifiSensorDiagnostics) &&
        !EnableSupervisedControl && !EnableBackendControl && !UseBackendSchedule && !EnableBatchSync && !EnableMediaSync &&
        !EnableNh3EvidenceSync && WireProtocol.HardwareId(DiagnosticPeer);
    public bool EnableSupervisedControl { get; set; }
    public bool EnableBackendControl { get; set; }
    public bool EnableLocalTwin { get; set; }
    public bool AutoDispatchSchedule { get; set; }
    public bool UseBackendSchedule { get; set; }
    public bool EnableBatchSync { get; set; }
    public bool EnableMediaSync { get; set; }
    public bool EnableNh3EvidenceSync { get; set; }
    public Guid BackendStationId { get; set; }
    public string MasterPort { get; set; } = "";
    public string SlavePort { get; set; } = "";
    public string MasterHardwareId { get; set; } = "";
    public string SlaveHardwareId { get; set; } = "";
    public string WifiListenAddress { get; set; } = "";
    public int WifiPort { get; set; } = 8096;
    public string WifiCertificatePath { get; set; } = "";
    public string WifiCertificatePassword { get; set; } = "";
    public string WifiMasterKey { get; set; } = "";
    public string WifiSlaveKey { get; set; } = "";
    public string LocalOperatorKey { get; set; } = "";
    public string EvidenceDirectory { get; set; } = "water-bench-spool";
    public long MaxSpoolBytes { get; set; } = 256L * 1024 * 1024;
    public int MaxSpoolFiles { get; set; } = 20000;
}
