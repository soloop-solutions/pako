namespace Pako.Api.Services.Sef;

public enum SefMode
{
    InProcess,
    Shadow,
    Remote,
}

public sealed class SefModeOptions
{
    public SefMode Mode { get; init; } = SefMode.InProcess;
    public Uri? BaseUrl { get; init; }
    public string? ApiKey { get; init; }

    public override string ToString() => $"SefModeOptions {{ Mode = {Mode}, BaseUrl = {BaseUrl}, ApiKey = {(ApiKey is null ? "(none)" : "(redacted)")} }}";

    public static SefModeOptions From(IConfiguration config, bool development, bool testing = false)
    {
        var rawMode = config["Sef:Mode"];
        var mode = SefMode.InProcess;
        if (!string.IsNullOrWhiteSpace(rawMode)
            && (!Enum.GetNames<SefMode>().Contains(rawMode.Trim(), StringComparer.OrdinalIgnoreCase) || !Enum.TryParse(rawMode.Trim(), ignoreCase: true, out mode)))
        {
            throw new InvalidOperationException("Sef:Mode must be InProcess, Shadow or Remote.");
        }
        if (mode == SefMode.InProcess) return new SefModeOptions();

        if (mode == SefMode.Remote && !development && !testing && !string.Equals(config["Sef:AllowRemote"]?.Trim(), "true", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "Sef:Mode Remote needs Sef:AllowRemote=true outside Development: PAKO still sends coupons to ATK itself, so the SEF and PAKO would both send them.");
        }
        var problems = new List<string>();
        Uri? baseUrl = null;
        var rawUrl = config["Sef:BaseUrl"];
        if (string.IsNullOrWhiteSpace(rawUrl)) problems.Add("Sef:BaseUrl is required.");
        else
        {
            var url = rawUrl.Trim();
            if (!url.EndsWith('/')) url += "/";
            if (!Uri.TryCreate(url, UriKind.Absolute, out baseUrl)) problems.Add("Sef:BaseUrl is not a valid URL.");
            else if (baseUrl.Scheme != Uri.UriSchemeHttps && !(development && baseUrl.Scheme == Uri.UriSchemeHttp && baseUrl.IsLoopback))
            {
                problems.Add("Sef:BaseUrl must use https (plain http only to localhost in Development).");
            }
        }
        var apiKey = config["Sef:ApiKey"];
        if (string.IsNullOrWhiteSpace(apiKey)) problems.Add("Sef:ApiKey is required.");
        if (problems.Count > 0)
        {
            throw new InvalidOperationException($"Sef:Mode {mode} cannot start: " + string.Join(" ", problems));
        }
        return new SefModeOptions { Mode = mode, BaseUrl = baseUrl, ApiKey = apiKey!.Trim() };
    }
}
