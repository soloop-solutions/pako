namespace Sef.Tests;

public class CloudConformanceTests : SefHostConformance
{
    protected override async Task<ISefHost> StartAsync() => await CloudHost.StartAsync();
}
