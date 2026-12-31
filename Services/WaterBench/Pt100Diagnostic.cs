namespace CrabSenseKiosk.Services.WaterBench;

// Local diagnostics only. A plausible resistance does not verify the installed reference resistor.
internal sealed record Pt100Diagnostic(string Status, bool SpiOk, int Wires, string? FaultHex,
    Pt100Estimate? At430Ohm, Pt100Estimate? At4300Ohm)
{
    public bool ReferenceVerified => false;

    internal static Pt100Diagnostic FromSample(int? raw, int? fault)
    {
        if (raw is null || fault is null) return new("spi_error", false, 3, null, null, null);
        var hex = $"0x{fault.Value:X2}";
        if (fault != 0) return new("sensor_fault", true, 3, hex, null, null);
        var low = Evaluate(raw.Value, 430);
        var high = Evaluate(raw.Value, 4300);
        var status = low.EstimatedC is null && high.EstimatedC is null ? "out_of_range" : "reference_unverified";
        return new(status, true, 3, hex, low, high);
    }

    private static Pt100Estimate Evaluate(int raw, int referenceOhms)
    {
        double ohms = raw * referenceOhms / 32768.0;
        double min = -10, max = 60; // Same operating window as the Slave.
        if (ohms < Resistance(min) || ohms > Resistance(max))
            return new(Math.Round(ohms, 3), null);
        // Invert the monotonic IEC 60751 PT100 curve within this window.
        for (int i = 0; i < 20; i++)
        {
            var mid = (min + max) / 2;
            if (Resistance(mid) < ohms) min = mid;
            else max = mid;
        }
        return new(Math.Round(ohms, 3), Math.Round((min + max) / 2, 2));
    }

    private static double Resistance(double t) => 100 * (1 + 3.9083e-3 * t - 5.775e-7 * t * t
        - (t < 0 ? 4.183e-12 * (t - 100) * t * t * t : 0));
}

internal sealed record Pt100Estimate(double ResistanceOhms, double? EstimatedC);
