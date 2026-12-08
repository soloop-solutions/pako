namespace Sef.Local.Tests;

public class LocalConformanceTests : SefHostConformance
{
    protected override async Task<ISefHost> StartAsync() => await LocalHost.StartAsync();
}
