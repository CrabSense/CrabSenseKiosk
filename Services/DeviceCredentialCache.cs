using System.Collections.Concurrent;

namespace CrabSenseKiosk.Services;

/// <summary>Device credentials observed on the private LAN; never persisted with telemetry.</summary>
public sealed class DeviceCredentialCache
{
    private readonly ConcurrentDictionary<string, string> _keys = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _trusted = new(StringComparer.OrdinalIgnoreCase);

    public bool RememberTrusted(string deviceCode, string? key)
    {
        if (string.IsNullOrWhiteSpace(deviceCode) || key is not { Length: 64 } ||
            !key.All(Uri.IsHexDigit)) return false;
        _trusted[deviceCode] = key;
        return true;
    }

    public bool Remember(string deviceCode, string? key)
    {
        if (string.IsNullOrWhiteSpace(deviceCode) || key is not { Length: 64 } ||
            !key.All(Uri.IsHexDigit)) return false;
        _keys[deviceCode] = key;
        return true;
    }

    public string? Get(string deviceCode) =>
        _trusted.TryGetValue(deviceCode, out var trusted) ? trusted :
        _keys.TryGetValue(deviceCode, out var key) ? key : null;
}
