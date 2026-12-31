using CrabSenseKiosk.Services.WaterBench;
using Xunit;
namespace CrabSenseKiosk.Tests;
public sealed class SensorDiagnosticUploadTests
{
    [Fact] public void EndpointIsHttpsAndFixed()
    {
        Assert.Null(BackendSensorDiagnosticWorker.Endpoint("http://example.com"));
        Assert.Null(BackendSensorDiagnosticWorker.Endpoint("http://127.0.0.1:5080@example.com"));
        Assert.NotNull(BackendSensorDiagnosticWorker.Endpoint("http://127.0.0.1:5080"));
        Assert.Null(BackendSensorDiagnosticWorker.Endpoint("https://example.com/other"));
        Assert.Equal("https://example.com/api/edge/water-bench/sensor-diagnostics",BackendSensorDiagnosticWorker.Endpoint("https://example.com/api")?.AbsoluteUri);
        Assert.Null(new SensorDiagnosticCache().Upload(1,DateTimeOffset.UtcNow,Guid.NewGuid(),"001122334455"));
    }
}
