using SkiaSharp;
using Xunit;
using CrabSenseKiosk.Services.WaterBench;
namespace CrabSenseKiosk.Tests;
public class CameraProbeQualityTests
{
    [Theory]
    [InlineData(0,true)]
    [InlineData(8,true)]
    [InlineData(128,false)]
    [InlineData(255,false)]
    public void RejectsDarkProbe(int level,bool reject)
    {
        using var bitmap=new SKBitmap(160,120);
        bitmap.Erase(new SKColor((byte)level,(byte)level,(byte)level));
        using var data=bitmap.Encode(SKEncodedImageFormat.Jpeg,90);
        var bytes=data.ToArray();
        var frame=new ReceivedFrame(1,1,160,120,0,bytes,DateTimeOffset.UtcNow);
        if(reject)Assert.Throws<InvalidOperationException>(()=>CameraProbeQuality.Validate(frame));
        else CameraProbeQuality.Validate(frame);
    }
}
