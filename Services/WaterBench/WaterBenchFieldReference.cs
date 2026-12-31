using System.Text.Json;

namespace CrabSenseKiosk.Services.WaterBench;

internal sealed record FieldComparison
{
    public required WaterBenchFieldReference reference { get; init; }
    public required string source { get; init; }
    public double temperatureOffsetC { get; init; }
    public double? temperatureC { get; init; }
    public required string temperatureStatus { get; init; }
    public double? ph { get; init; }
    public required string phStatus { get; init; }
    public double phPerMv { get; init; }
    public double? phDeltaMv { get; init; }
    public double? tdsPpm { get; init; }
    public required string tdsStatus { get; init; }
    public double? tdsDeltaMv { get; init; }
}

// A paired handheld observation, local to a specific Slave. Never a control or evidence input.
internal sealed record WaterBenchFieldReference
{
    // DFRobot_PH V2.0 defaults at pH 7 and 4. One field point adjusts the intercept only.
    private const double PhPerMv = (7.0 - 4.0) / (1500.0 - 2032.44);
    public required string SlaveHardwareId { get; init; }
    public required DateTimeOffset ObservedAt { get; init; }
    public required int SampleCount { get; init; }
    public required int AssumedReferenceOhms { get; init; }
    public required double Pt100MeanC { get; init; }
    public required double TemperatureC { get; init; }
    public required string PhModel { get; init; }
    public required double PhMeanMv { get; init; }
    public required double Ph { get; init; }
    public required string TdsModel { get; init; }
    public required double TdsMeanMv { get; init; }
    public required double TdsPpm { get; init; }
    public double? TdsModuleVoltsPerPinVolt { get; init; }

    private double OffsetC => Math.Round(TemperatureC - Pt100MeanC, 2);

    internal static WaterBenchFieldReference? Load(string root, string slave)
    {
        if (!WireProtocol.HardwareId(slave)) return null;
        var file = Path.Combine(root, "calibration", slave + ".json");
        try
        {
            if (!File.Exists(file) || new FileInfo(file).Length > 8192) return null;
            var point = JsonSerializer.Deserialize<WaterBenchFieldReference>(File.ReadAllText(file),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            return point is { ObservedAt: var at, SampleCount: > 0, AssumedReferenceOhms: 430 or 4300,
                Pt100MeanC: >= -10 and <= 60, TemperatureC: >= -10 and <= 60, Ph: >= 0 and <= 14,
                PhModel: "Gravity-pH-V2.0", TdsModel: "Gravity-TDS-V1.0",
                PhMeanMv: > 0 and < 3000, TdsMeanMv: > 0 and < 3000, TdsPpm: >= 0 and <= 1000 }
                && at != default && point.SlaveHardwareId == slave ? point : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // An unreadable field reference must not prevent raw sensor monitoring.
            return null;
        }
    }

    // SEN0244: compute a field factor only with a known ADC gain. Do not force an
    // out-of-range signal to match the handheld meter. See DFRobot GravityTDS.cpp.
    private (double? Ppm, string Status) Tds(int? pinMv, double? temperatureC)
    {
        if (pinMv is null) return (null, "no_sample");
        if (TdsModuleVoltsPerPinVolt is not > 0)
            return (null, TdsMeanMv >= 2300 || pinMv >= 2300 ? "check_input_voltage" : "adc_scale_required");
        var scale = TdsModuleVoltsPerPinVolt.Value / 1000;
        double referenceV = TdsMeanMv * scale, liveV = pinMv.Value * scale;
        if (referenceV is <= 0 or >= 2.3 || liveV is <= 0 or >= 2.3) return (null, "check_input_voltage");
        if (temperatureC is not (>= 0 and <= 50) || TemperatureC is < 0 or > 50)
            return (null, "valid_temperature_required");
        static double UnscaledPpm(double v, double c) =>
            0.5 * v * (133.42 * v * v - 255.86 * v + 857.39) / (1 + 0.02 * (c - 25));
        double factor = TdsPpm / UnscaledPpm(referenceV, TemperatureC);
        if (factor is not (> 0.25 and < 4)) return (null, "invalid_factor");
        var ppm = factor * UnscaledPpm(liveV, temperatureC.Value);
        return ppm is >= 0 and <= 1000 ? (Math.Round(ppm, 1), "single_point_unverified") : (null, "out_of_range");
    }

    internal FieldComparison Compare(Pt100Diagnostic pt100, int? phMv, int? tdsMv)
    {
        var estimate = AssumedReferenceOhms == 430 ? pt100.At430Ohm : pt100.At4300Ohm;
        var adjusted = estimate?.EstimatedC is double c ? Math.Round(c + OffsetC, 2) : (double?)null;
        var ph = phMv > 0 ? Ph + (phMv.Value - PhMeanMv) * PhPerMv : (double?)null;
        var tds = Tds(tdsMv, adjusted);
        return new FieldComparison
        {
            reference = this,
            source = "slave_pt100",
            temperatureOffsetC = OffsetC,
            temperatureC = adjusted is >= -10 and <= 60 ? adjusted : null,
            temperatureStatus = adjusted is >= -10 and <= 60 ? "single_point_unverified" :
                estimate?.EstimatedC is null ? "no_valid_temperature" : "out_of_range",
            ph = ph is >= 0 and <= 14 ? Math.Round(ph.Value, 2) : (double?)null,
            phStatus = ph is >= 0 and <= 14 ? "single_point_nominal_slope" : phMv is null ? "no_sample" : "out_of_range",
            phPerMv = PhPerMv,
            phDeltaMv = phMv.HasValue ? Math.Round(phMv.Value - PhMeanMv, 2) : (double?)null,
            tdsPpm = tds.Ppm,
            tdsStatus = tds.Status,
            tdsDeltaMv = tdsMv.HasValue ? Math.Round(tdsMv.Value - TdsMeanMv, 2) : (double?)null
        };
    }
}
