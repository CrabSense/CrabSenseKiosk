using System.Collections.Concurrent;

namespace CrabSenseKiosk.Services;

public interface IControllerRegistry
{
    void Set(string deviceCode, string edgeState);
    void RecordRegistration(string deviceCode, string edgeState);
    ControllerRegistration? GetRegistration(string deviceCode);
    bool IsAccepted(string deviceCode);
    bool MarkIgnored(string deviceCode);
    bool IsBlocked(string deviceCode);
    void RecordRailRegistration(string boardCode, string mac, string deviceCode, string edgeState, DateTimeOffset requestedAt);
    void RejectRailRegistration(string boardCode, string mac, DateTimeOffset requestedAt);
    string? AcceptedRailCode(string boardCode, string mac);
    bool IsAcceptedSnapshot(string deviceCode, string mac);
    bool IsAcceptedRailSnapshot(string deviceCode, string mac);
}

public sealed record ControllerRegistration(string EdgeState, DateTimeOffset ReportedAt)
{
    public bool RailProfileMapping => true;
}

public sealed class ControllerRegistry : IControllerRegistry
{
    private sealed record RailRegistration(string BoardCode, string? DeviceCode, DateTimeOffset RequestedAt);
    private readonly object _railLock = new();
    private readonly Dictionary<string, RailRegistration> _railsByMac = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string Mac, DateTimeOffset RequestedAt)> _railOwners = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ControllerRegistration> _states = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _ignored = new(StringComparer.OrdinalIgnoreCase);

    public void Set(string deviceCode, string edgeState) =>
        Store(deviceCode, new ControllerRegistration(edgeState, DateTimeOffset.MinValue));

    public void RecordRegistration(string deviceCode, string edgeState) =>
        Store(deviceCode, new ControllerRegistration(edgeState, DateTimeOffset.UtcNow));

    public static bool IsRailBoardCode(string code) =>
        code.Length == 12 && code.StartsWith("RailCam-", StringComparison.OrdinalIgnoreCase) && code[8..].All(Uri.IsHexDigit);

    private static string MacKey(string mac) => mac.Trim().Replace(":", "").Replace("-", "");

    public void RecordRailRegistration(string boardCode, string mac, string deviceCode, string edgeState, DateTimeOffset requestedAt)
    {
        var key = MacKey(mac);
        lock (_railLock)
        {
            if (_railsByMac.TryGetValue(key, out var current) && current.RequestedAt > requestedAt)
                return;
            if (_railOwners.TryGetValue(deviceCode, out var owner) && owner.RequestedAt > requestedAt)
                return;
            if (current?.DeviceCode is { } previous && !previous.Equals(deviceCode, StringComparison.OrdinalIgnoreCase))
                RevokeRailOwner(key, previous);
            _railsByMac[key] = new RailRegistration(boardCode, deviceCode, requestedAt);
            _railOwners[deviceCode] = (key, requestedAt);
            RecordRegistration(deviceCode, edgeState);
        }
    }

    public void RejectRailRegistration(string boardCode, string mac, DateTimeOffset requestedAt)
    {
        var key = MacKey(mac);
        lock (_railLock)
        {
            if (_railsByMac.TryGetValue(key, out var current) && current.RequestedAt > requestedAt)
                return;
            if (current?.DeviceCode is { } previous)
                RevokeRailOwner(key, previous);
            _railsByMac[key] = new RailRegistration(boardCode, null, requestedAt);
        }
    }

    private void RevokeRailOwner(string key, string deviceCode)
    {
        if (_railOwners.TryGetValue(deviceCode, out var owner) && owner.Mac.Equals(key, StringComparison.OrdinalIgnoreCase))
            Set(deviceCode, "Revoked");
    }

    public string? AcceptedRailCode(string boardCode, string mac)
    {
        var key = MacKey(mac);
        lock (_railLock)
        {
            return _railsByMac.TryGetValue(key, out var registered) &&
                registered.BoardCode.Equals(boardCode, StringComparison.OrdinalIgnoreCase) &&
                registered.DeviceCode is { } code && IsAcceptedSnapshot(code, mac) ? code : null;
        }
    }

    public bool IsAcceptedSnapshot(string deviceCode, string mac)
    {
        lock (_railLock)
        {
            return (!_railOwners.TryGetValue(deviceCode, out var owner) || owner.Mac.Equals(MacKey(mac), StringComparison.OrdinalIgnoreCase))
                && IsAccepted(deviceCode);
        }
    }

    public bool IsAcceptedRailSnapshot(string deviceCode, string mac)
    {
        lock (_railLock)
        {
            return (IsRailBoardCode(deviceCode) || _railOwners.ContainsKey(deviceCode))
                && IsAcceptedSnapshot(deviceCode, mac);
        }
    }

    private void Store(string deviceCode, ControllerRegistration state)
    {
        if (string.IsNullOrWhiteSpace(deviceCode))
            return;
        _states[deviceCode.Trim()] = state;
        _ignored.TryRemove(deviceCode.Trim(), out _);
    }

    public bool IsAccepted(string deviceCode) =>
        _states.TryGetValue(deviceCode, out var state)
        && state.EdgeState is "Approved" or "Online";

    public ControllerRegistration? GetRegistration(string deviceCode) =>
        _states.TryGetValue(deviceCode, out var registration) && registration.ReportedAt != DateTimeOffset.MinValue
            ? registration : null;

    public bool MarkIgnored(string deviceCode) =>
        !string.IsNullOrWhiteSpace(deviceCode) && _ignored.TryAdd(deviceCode.Trim(), 0);

    public bool IsBlocked(string deviceCode) =>
        _states.TryGetValue(deviceCode, out var state)
        && state.EdgeState is "Rejected" or "Revoked";
}
