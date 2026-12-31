using System.Globalization;

namespace CrabSenseKiosk.Services.WaterBench;

// Read-only status for a single authenticated Wi-Fi session. No control or assay inputs.
internal sealed record SlaveWifiDiagnostic(byte ResetCode, uint UptimeSeconds, int RssiDbm,
    byte LastDisconnectCode, uint RetryCount, uint LostIpCount, long AtMs)
{
    public static SlaveWifiDiagnostic? Parse(string line, string slaveId, long nowMs)
    {
        if (line.Length > 112 || !WireProtocol.HardwareId(slaveId)) return null;
        var p = line.Split(' ');
        var culture = CultureInfo.InvariantCulture;
        if (p.Length != 10 || p[0] != "WB" || p[1] != "WIFI" || p[2] != "1" || p[3] != slaveId ||
            !byte.TryParse(p[4], NumberStyles.None, culture, out var reset) ||
            !uint.TryParse(p[5], NumberStyles.None, culture, out var uptime) ||
            !int.TryParse(p[6], NumberStyles.AllowLeadingSign, culture, out var rssi) || rssi is < -127 or > 0 ||
            !byte.TryParse(p[7], NumberStyles.None, culture, out var reason) ||
            !uint.TryParse(p[8], NumberStyles.None, culture, out var retries) ||
            !uint.TryParse(p[9], NumberStyles.None, culture, out var lostIp)) return null;
        return new(reset, uptime, rssi, reason, retries, lostIp, nowMs);
    }

    public object Snapshot(long nowMs) => new
    {
        fresh = nowMs - AtMs < 15000, ageMs = nowMs - AtMs,
        resetCode = ResetCode, resetReason = ResetCode switch
        {
            1 => "POWERON", 2 => "EXT", 3 => "SW", 4 => "PANIC", 5 => "INT_WDT",
            6 => "TASK_WDT", 7 => "WDT", 8 => "DEEPSLEEP", 9 => "BROWNOUT",
            10 => "SDIO", _ => "UNKNOWN"
        },
        uptimeSeconds = UptimeSeconds, rssiDbm = RssiDbm,
        lastDisconnectCode = LastDisconnectCode, retryCount = RetryCount, lostIpCount = LostIpCount
    };
}
