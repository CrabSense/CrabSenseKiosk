using SkiaSharp;
namespace CrabSenseKiosk.Services.WaterBench;

// Commissioning gate only; not a calibrated chemical-image quality assessment.
internal static class CameraProbeQuality
{
    internal static void Validate(ReceivedFrame frame)
    {
        if(frame.Width!=160 || frame.Height!=120)
            throw new InvalidOperationException("Camera probe requires 160x120 JPEG.");
        using var bitmap=SKBitmap.Decode(frame.Bytes);
        if(bitmap is null || bitmap.Width!=frame.Width || bitmap.Height!=frame.Height)
            throw new InvalidOperationException("Camera probe JPEG decode failed.");
        long sum=0; int dark=0;
        foreach(var p in bitmap.Pixels)
        {
            int y=(77*p.Red+150*p.Green+29*p.Blue)>>8;
            sum+=y;
            if(y<=16)dark++;
        }
        int count=frame.Width*frame.Height;
        if(sum<12L*count || dark>=0.98*count)
            throw new InvalidOperationException($"Camera probe too dark: mean luma {sum/(double)count:F1}/255; dark pixels {100.0*dark/count:F1}%. Check lighting and exposure.");
    }
}
