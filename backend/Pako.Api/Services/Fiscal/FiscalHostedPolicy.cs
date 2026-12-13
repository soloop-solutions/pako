using Pako.Api.Services.Sef;

namespace Pako.Api.Services.Fiscal;

public sealed class FiscalHostedPolicy
{
    public const string ConfigKey = "Fiscal:HostedSigning";

    public bool SigningDisabled { get; init; }

    public static bool HostedSigning(IConfiguration config) => config.GetValue(ConfigKey, false);

    public static bool StrictRequired(IConfiguration config, bool production, bool desktop) =>
        production && !desktop && HostedSigning(config);

    public static FiscalHostedPolicy From(IConfiguration config, bool production, bool desktop, SefModeOptions sefMode) =>
        new() { SigningDisabled = production && !desktop && !HostedSigning(config) && !sefMode.SignsInSef };
}
