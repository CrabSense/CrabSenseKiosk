using System.Text.Json;
using CrabSenseKiosk.Services.WaterBench;
using Xunit;

namespace CrabSenseKiosk.Tests;
public sealed class SensorDiagnosticTests
{
    private const string Peer="001122334455";
    private static string Line(uint boot=1,uint seq=1,string peer=Peer)=>"SENSOR DIAG "+JsonSerializer.Serialize(new{
        schema=1,source="slave_adc1",peer,boot,sequence=seq,age_ms=100,ph_pin_mv=1385,tds_pin_mv=54,
        rtd_raw=27600,rtd_fault=0,ph=(double?)null,tds_ppm=(double?)null,temperature_c=(double?)null,calibrated=false});
    private static JsonElement View(SensorDiagnosticCache c,long now)=>JsonSerializer.SerializeToElement(
        c.Snapshot(now),new JsonSerializerOptions(JsonSerializerDefaults.Web));
    private static string PtLine(int? raw,int? fault,bool spi=true,int wires=3,int tdsMv=54)=>"SENSOR DIAG "+JsonSerializer.Serialize(new{
        schema=2,source="slave_adc1",peer=Peer,boot=1,sequence=1,age_ms=0,ph_pin_mv=1385,tds_pin_mv=tdsMv,
        rtd_raw=raw,rtd_fault=fault,rtd_spi_ok=spi,rtd_wires=wires,ph=(double?)null,tds_ppm=(double?)null,
        temperature_c=(double?)null,calibrated=false});

    private static WaterBenchFieldReference Point() => new()
    {
        SlaveHardwareId=Peer, ObservedAt=DateTimeOffset.UtcNow, SampleCount=10,
        Pt100MeanC=26.47, TemperatureC=25.27, AssumedReferenceOhms=430,
        PhModel="Gravity-pH-V2.0", TdsModel="Gravity-TDS-V1.0",
        PhMeanMv=1380, Ph=7.3, TdsMeanMv=2350, TdsPpm=25
    };

    [Fact] public void SyncIncludesOnlyLiveDisplayFieldsAndKeepsDiagnosticsUncalibrated()
    {
        var cache = new SensorDiagnosticCache(Point() with { TdsModuleVoltsPerPinVolt=1,TdsMeanMv=175,TdsPpm=22.6 });
        Assert.True(cache.Feed(PtLine(8362,0,tdsMv:175),Peer,100));
        var station=Guid.NewGuid();
        var now=DateTimeOffset.UtcNow;
        var upload=cache.UploadDue(101,now,station,Peer,"123456789abc")!;
        Assert.Equal(2,upload.Schema);
        Assert.False(upload.Calibrated);
        Assert.Equal(175,upload.TdsPinMv);
        Assert.NotNull(upload.FieldComparison!.TdsPpm);
        Assert.Equal(7.27,upload.FieldComparison.Ph);
        Assert.DoesNotContain("PhMeanMv",JsonSerializer.Serialize(upload));
        Assert.Null(cache.UploadDue(201,now,station,Peer,"123456789abc"));
        Assert.Null(cache.UploadDue(3100,now,station,Peer,"123456789abc"));
    }

    [Fact] public void ComparisonUsesLiveSampleAndNeverRewritesRawOrUploadedValues()
    {
        var cache=new SensorDiagnosticCache(Point());
        Assert.True(cache.Feed(PtLine(8362,0,tdsMv:2360),Peer,100));
        var view=View(cache,101);
        var comparison=view.GetProperty("fieldComparison");
        var original=view.GetProperty("pt100").GetProperty("at430Ohm").GetProperty("estimatedC").GetDouble();
        Assert.Equal(original-1.2,comparison.GetProperty("temperatureC").GetDouble(),2);
        Assert.Equal("single_point_nominal_slope",comparison.GetProperty("phStatus").GetString());
        Assert.Equal(7.27,comparison.GetProperty("ph").GetDouble());
        Assert.Equal("check_input_voltage",comparison.GetProperty("tdsStatus").GetString());
        Assert.Equal(JsonValueKind.Null,comparison.GetProperty("tdsPpm").ValueKind);
        Assert.Equal(5,comparison.GetProperty("phDeltaMv").GetDouble());
        Assert.Equal(10,comparison.GetProperty("tdsDeltaMv").GetDouble());
        foreach(var key in new[]{"temperatureC","ph","tdsPpm"})
            Assert.Equal(JsonValueKind.Null,view.GetProperty(key).ValueKind);
        var upload=cache.Upload(101,DateTimeOffset.UtcNow,Guid.NewGuid(),Peer)!;
        Assert.Equal(8362,upload.RtdRaw);
        Assert.False(upload.Calibrated);
        Assert.Equal(JsonValueKind.Null,View(cache,3100).GetProperty("fieldComparison").ValueKind);
        cache.Reset();
        Assert.Equal(JsonValueKind.Null,View(cache,102).GetProperty("fieldComparison").ValueKind);
    }

    [Fact] public void ComparisonDoesNotSubstituteAReferenceForMissingOrFaultyMeasurements()
    {
        foreach(var frame in new[]{PtLine(null,null,false),PtLine(8362,32),PtLine(27600,0),PtLine(836,0)})
        {
            var cache=new SensorDiagnosticCache(Point());
            Assert.True(cache.Feed(frame,Peer,0));
            var compare=View(cache,1).GetProperty("fieldComparison");
            Assert.Equal(JsonValueKind.Null,compare.GetProperty("temperatureC").ValueKind);
        }
        var legacy=new SensorDiagnosticCache(Point());
        Assert.True(legacy.Feed(Line(),Peer,1));
        Assert.Equal(JsonValueKind.Null,View(legacy,2).GetProperty("fieldComparison").ValueKind);
    }

    [Fact] public void HandheldPointAdjustsPhAndRejectsUnusableTdsFactors()
    {
        var point=Point() with { TdsModuleVoltsPerPinVolt=1, TdsMeanMv=1000, TdsPpm=366,
            Pt100MeanC=25,TemperatureC=25 };
        var pt=new Pt100Diagnostic("reference_unverified",true,3,"0x00",new(109.73,25),null);
        JsonElement Read(WaterBenchFieldReference p,int? ph,int mv,Pt100Diagnostic rtd) =>
            JsonSerializer.SerializeToElement(p.Compare(rtd,ph,mv));
        var match=Read(point,1380,1000,pt);
        Assert.Equal(7.3,match.GetProperty("ph").GetDouble());
        Assert.Equal(366,match.GetProperty("tdsPpm").GetDouble());
        Assert.Equal("no_sample",Read(point,null,1000,pt).GetProperty("phStatus").GetString());
        Assert.Equal("out_of_range",Read(point,0,1000,pt).GetProperty("phStatus").GetString());
        Assert.Equal("check_input_voltage",Read(point,1380,2300,pt).GetProperty("tdsStatus").GetString());
        Assert.Equal("invalid_factor",Read(point with { TdsPpm=10 },1380,1000,pt).GetProperty("tdsStatus").GetString());
        Assert.Equal("valid_temperature_required",Read(point,1380,1000,Pt100Diagnostic.FromSample(null,null)).GetProperty("tdsStatus").GetString());
    }

    [Fact] public void SavedPointIsBoundToSlaveAndMustPassValidation()
    {
        var folder=Directory.CreateTempSubdirectory();
        try
        {
            var root=folder.FullName;
            var path=Path.Combine(folder.CreateSubdirectory("calibration").FullName,Peer+".json");
            Assert.Null(WaterBenchFieldReference.Load(root,Peer));
            foreach(var bad in new[]{"{","{}",JsonSerializer.Serialize(Point() with {SlaveHardwareId="ffffffffffff"}),
                JsonSerializer.Serialize(Point() with {Ph=15}),JsonSerializer.Serialize(Point() with {AssumedReferenceOhms=100})})
            {
                File.WriteAllText(path,bad);
                Assert.Null(WaterBenchFieldReference.Load(root,Peer));
            }
            var saved=Point();
            File.WriteAllText(path,JsonSerializer.Serialize(saved,new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            Assert.Equal(saved,WaterBenchFieldReference.Load(root,Peer));
        }
        finally { folder.Delete(true); }
    }

    [Theory]
    [InlineData(8362, "at430Ohm", 25)]
    [InlineData(7471, "at430Ohm", -5)]
    [InlineData(836, "at4300Ohm", 25)]
    public void Pt100EstimatesStayLocalAndExpire(int raw,string reference,double expected)
    {
        var cache=new SensorDiagnosticCache();
        Assert.True(cache.Feed(PtLine(raw,0),Peer,10));
        var view=View(cache,10);
        var pt=view.GetProperty("pt100");
        Assert.Equal("reference_unverified",pt.GetProperty("status").GetString());
        Assert.False(pt.GetProperty("referenceVerified").GetBoolean());
        Assert.InRange(pt.GetProperty(reference).GetProperty("estimatedC").GetDouble(),expected-0.18,expected+0.18);
        Assert.Equal(JsonValueKind.Null,pt.GetProperty(reference=="at430Ohm"?"at4300Ohm":"at430Ohm").GetProperty("estimatedC").ValueKind);
        Assert.Equal(JsonValueKind.Null,view.GetProperty("temperatureC").ValueKind);
        Assert.False(view.GetProperty("calibrated").GetBoolean());
        Assert.False(cache.Feed(PtLine(raw,0),Peer,2500));
        Assert.Equal(JsonValueKind.Null,View(cache,3010).GetProperty("pt100").ValueKind);
        cache.Reset();
        Assert.Equal(JsonValueKind.Null,View(cache,10).GetProperty("pt100").ValueKind);
        Assert.True(cache.Feed(Line(),Peer,12));
        Assert.Equal(JsonValueKind.Null,View(cache,12).GetProperty("pt100").ValueKind);
    }

    [Theory]
    [InlineData(null,null,false,"spi_error")]
    [InlineData(8362,32,true,"sensor_fault")]
    [InlineData(27600,0,true,"out_of_range")]
    [InlineData(32767,0,true,"out_of_range")]
    [InlineData(0,0,true,"out_of_range")]
    public void Pt100FaultsNeverBecomeTemperature(int? raw,int? fault,bool spi,string status)
    {
        var cache=new SensorDiagnosticCache();
        Assert.True(cache.Feed(PtLine(raw,fault,spi),Peer,0));
        var view=View(cache,1);
        Assert.Equal(1385,view.GetProperty("phPinMv").GetInt32());
        Assert.Equal(54,view.GetProperty("tdsPinMv").GetInt32());
        var pt=view.GetProperty("pt100");
        Assert.Equal(status,pt.GetProperty("status").GetString());
        Assert.Equal(spi,pt.GetProperty("spiOk").GetBoolean());
        Assert.Equal(fault.HasValue ? $"0x{fault:X2}" : null,pt.GetProperty("faultHex").GetString());
        Assert.Equal(JsonValueKind.Null,view.GetProperty("temperatureC").ValueKind);
        foreach(var key in new[]{"at430Ohm","at4300Ohm"})
            if(pt.GetProperty(key).ValueKind!=JsonValueKind.Null)
                Assert.Equal(JsonValueKind.Null,pt.GetProperty(key).GetProperty("estimatedC").ValueKind);
    }

    [Fact] public void InconsistentPt100FramesAreRejected()
    {
        var c=new SensorDiagnosticCache();
        Assert.False(c.Feed(PtLine(null,null),Peer,1));
        Assert.False(c.Feed(PtLine(8362,0,false),Peer,1));
        Assert.False(c.Feed(PtLine(8362,null),Peer,1));
        Assert.False(c.Feed(PtLine(8362,0,true,2),Peer,1));
        Assert.False(c.Feed(PtLine(8362,0),"ffffffffffff",1));
    }
    [Fact] public void RawOnlyAndDuplicateDoesNotRenew()
    {
        var c=new SensorDiagnosticCache();c.Feed(Line(),Peer,1000);
        var e=View(c,1000);Assert.True(e.GetProperty("fresh").GetBoolean());Assert.Equal(1385,e.GetProperty("phPinMv").GetInt32());
        Assert.Equal(JsonValueKind.Null,e.GetProperty("temperatureC").ValueKind);
        c.Feed(Line(),Peer,3500);Assert.False(View(c,4000).GetProperty("fresh").GetBoolean());
    }
    [Fact] public void RejectsPeerAndRetiredBootAndClearsOnLoss()
    {
        var c=new SensorDiagnosticCache();c.Feed(Line(peer:"ffffffffffff"),Peer,0);Assert.False(View(c,0).GetProperty("fresh").GetBoolean());
        c.Feed(Line(),Peer,1);c.Feed(Line(2),Peer,2);Assert.True(View(c,2).GetProperty("fresh").GetBoolean());
        c.Feed(Line(1,2),Peer,3);Assert.False(View(c,3).GetProperty("fresh").GetBoolean());
        c.Feed(Line(2,2),Peer,4);Assert.True(View(c,4).GetProperty("fresh").GetBoolean());
        c.Feed("SENSOR DIAG {\"schema\":1,\"source\":\"slave_adc1\",\"link\":false,\"calibrated\":false}",Peer,5);
        Assert.False(View(c,5).GetProperty("fresh").GetBoolean());c.Reset();Assert.False(View(c,6).GetProperty("fresh").GetBoolean());
    }
}
