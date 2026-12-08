using Microsoft.AspNetCore.Hosting;

namespace Pako.Tests;

internal static class TestHost
{
    public const string AllowDevFiscalKey = "Pako:AllowDevFiscalKey";

    public static IWebHostBuilder UsePakoTesting(this IWebHostBuilder builder) =>
        builder.UseEnvironment("Testing").UseSetting(AllowDevFiscalKey, "true");
}
