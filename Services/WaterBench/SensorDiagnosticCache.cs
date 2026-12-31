using System.Text.Json;

namespace CrabSenseKiosk.Services.WaterBench;

// Raw diagnostic data. It stays separate from calibrated water quality and NH3 evidence.
internal sealed class SensorDiagnosticCache(WaterBenchFieldReference? reference = null)
{
    private const int MaxAge=3000;
    private readonly HashSet<uint> _retired=new();
    private uint _boot,_seq;
    private long _received;
    private int _age;
    private int? _phMv,_tdsMv,_rtd,_fault;
    private Pt100Diagnostic? _pt100;
    private bool _valid;
    private long _uploadedAt;
    internal void Reset(){_retired.Clear();_boot=_seq=0;_valid=false;_uploadedAt=0;_pt100=null;}
    private static int? Read(JsonElement e,string key,int max)
    {
        var v=e.GetProperty(key);
        if(v.ValueKind==JsonValueKind.Null)return null;
        int n=v.GetInt32();if(n<0||n>max)throw new FormatException(key);return n;
    }
    internal bool Feed(string line,string expectedPeer,long now)
    {
        try
        {
            if(line.Length>1024||!line.StartsWith("SENSOR DIAG ",StringComparison.Ordinal))throw new FormatException();
            var e=WireProtocol.Json(line[12..]);
            var names=e.EnumerateObject().Select(p=>p.Name).ToArray();
            var schema=e.GetProperty("schema").GetInt32();
            if(names.Distinct(StringComparer.Ordinal).Count()!=names.Length||schema is not (1 or 2)||
               e.GetProperty("source").GetString()!="slave_adc1"||e.GetProperty("calibrated").GetBoolean())throw new FormatException();
            if(e.TryGetProperty("link",out var link))
            {
                if(schema!=1||link.ValueKind!=JsonValueKind.False||names.Length!=4)throw new FormatException();
                _valid=false;return false;
            }
            if(names.Length!=(schema==2?16:14)||!string.Equals(e.GetProperty("peer").GetString(),expectedPeer,StringComparison.OrdinalIgnoreCase)||
               e.GetProperty("ph").ValueKind!=JsonValueKind.Null||e.GetProperty("tds_ppm").ValueKind!=JsonValueKind.Null||
               e.GetProperty("temperature_c").ValueKind!=JsonValueKind.Null)throw new FormatException();
            uint boot=e.GetProperty("boot").GetUInt32(),seq=e.GetProperty("sequence").GetUInt32();
            var age=Read(e,"age_ms",MaxAge-1);var ph=Read(e,"ph_pin_mv",2999);var tds=Read(e,"tds_pin_mv",2999);
            var rtd=Read(e,"rtd_raw",32767);var fault=Read(e,"rtd_fault",255);
            if(boot==0||(rtd.HasValue!=fault.HasValue)||(!age.HasValue&&(ph.HasValue||tds.HasValue||rtd.HasValue||fault.HasValue)))throw new FormatException();
            if(schema==2 && (e.GetProperty("rtd_wires").GetInt32()!=3 ||
                e.GetProperty("rtd_spi_ok").GetBoolean()!=rtd.HasValue))throw new FormatException();
            if(_retired.Contains(boot))throw new FormatException();
            if(_boot!=boot)
            {
                if(_boot!=0){if(_retired.Count>=64)throw new FormatException();_retired.Add(_boot);}
                _boot=boot;_seq=0;_valid=false;
            }
            if(seq<_seq)throw new FormatException();
            if(!age.HasValue||seq==0){_valid=false;_seq=Math.Max(_seq,seq);return false;}
            if(seq==_seq)return false; // duplicates never renew freshness
            _pt100=schema==2 ? Pt100Diagnostic.FromSample(rtd,fault) : null;
            _seq=seq;_age=age.Value;_received=now;_phMv=ph;_tdsMv=tds;_rtd=rtd;_fault=fault;_valid=true;
            return true;
        }
        catch(Exception ex) when(ex is JsonException or FormatException or InvalidOperationException or KeyNotFoundException or OverflowException or ArgumentException)
        {_valid=false;return false;}
    }
    internal SensorDiagnosticUpload? Upload(long now,DateTimeOffset utc,Guid station,string peer,bool requireStation=true)
    {
        long age=now-_received+_age;
        return _valid&&age>=0&&age<MaxAge&&(!requireStation||station!=Guid.Empty)
            ?new(1,station,peer.ToLowerInvariant(),_boot,_seq,(int)age,utc,_phMv,_tdsMv,_rtd,_fault,false):null;
    }
    internal SensorDiagnosticUpload? UploadDue(long now,DateTimeOffset utc,Guid station,string peer,string master)
    {
        if(!_valid||(_uploadedAt!=0&&now-_uploadedAt<MaxAge/2))return null;
        var sample=Upload(now,utc,station,peer);
        if (sample is null) return null;
        _uploadedAt=now;
        // Do not publish a hardware reference, secrets or the full local comparison.
        if (_pt100 is null || reference is null || reference.SlaveHardwareId != peer ||
            !WireProtocol.HardwareId(master) || master == peer) return sample;
        var value = reference.Compare(_pt100, _phMv, _tdsMv);
        return sample with
        {
            Schema = 2, MasterHardwareId = master,
            FieldComparison = new FieldDisplay(reference.ObservedAt, value.temperatureC, value.temperatureStatus,
                value.ph, value.phStatus, value.tdsPpm, value.tdsStatus)
        };
    }
    internal object Snapshot(long now)
    {
        long age=now-_received+_age;
        bool fresh=_valid&&age>=0&&age<MaxAge;
        return new{schema=_pt100 is null?1:2,source="slave_adc1",quality="uncalibrated_diagnostic",fresh,
            boot=_boot,sequence=_seq,ageMs=fresh?(long?)age:null,
            phPinMv=fresh?_phMv:null,tdsPinMv=fresh?_tdsMv:null,rtdRaw=fresh?_rtd:null,rtdFault=fresh?_fault:null,
            pt100=fresh?_pt100:null,
            fieldComparison=fresh && _pt100 is not null ? reference?.Compare(_pt100,_phMv,_tdsMv) : null,
            ph=(double?)null,tdsPpm=(double?)null,temperatureC=(double?)null,calibrated=false};
    }
}
