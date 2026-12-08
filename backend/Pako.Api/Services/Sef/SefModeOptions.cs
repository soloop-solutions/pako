namespace Pako.Api.Services.Sef;

public enum SefMode
{
    InProcess,
    Shadow,
    Remote,
    Local,
}

public sealed class SefModeOptions
{
    public SefMode Mode { get; init; } = SefMode.InProcess;
    public Uri? BaseUrl { get; init; }
    public string? LocalToken { get; init; }
    public bool SignsInSef => Mode is SefMode.Remote or SefMode.Local;

    public static SefModeOptions From(IConfiguration config, bool development, bool desktop = false)
    {
        if (!string.IsNullOrWhiteSpace(config["Sef:ApiKey"]))
        {
            throw new InvalidOperationException(
                "Sef:ApiKey is retired: each company has its own SEF credential, set by a platform administrator with PUT api/companies/{companyId}/pos/sef-credential. Remove Sef:ApiKey.");
        }
        var rawMode = config["Sef:Mode"];
        var mode = SefMode.InProcess;
        if (!string.IsNullOrWhiteSpace(rawMode)
            && (!Enum.GetNames<SefMode>().Contains(rawMode.Trim(), StringComparer.OrdinalIgnoreCase) || !Enum.TryParse(rawMode.Trim(), ignoreCase: true, out mode)))
        {
            throw new InvalidOperationException("Sef:Mode must be InProcess, Shadow, Remote or Local.");
        }
        if (mode == SefMode.InProcess) return new SefModeOptions();
        if (mode == SefMode.Local) return LocalFrom(config, desktop);

        if (mode == SefMode.Remote && !development && !string.Equals(config["Sef:AllowRemote"]?.Trim(), "true", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "Sef:Mode Remote needs Sef:AllowRemote=true outside Development. Do not set it until blockers (iv) and (ix) of docs/SEF_CUTOVER.md section 8 are closed and its section 10 acceptance checklist is complete.");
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
        if (problems.Count > 0)
        {
            throw new InvalidOperationException($"Sef:Mode {mode} cannot start: " + string.Join(" ", problems));
        }
        return new SefModeOptions { Mode = mode, BaseUrl = baseUrl };
    }

    private static SefModeOptions LocalFrom(IConfiguration config, bool desktop)
    {
        if (!desktop)
        {
            throw new InvalidOperationException("Sef:Mode Local is only for the desktop app: it needs Desktop:Enabled=true.");
        }
        var problems = new List<string>();
        Uri? baseUrl = null;
        var rawUrl = config["Sef:BaseUrl"];
        if (string.IsNullOrWhiteSpace(rawUrl)) problems.Add("Sef:BaseUrl is required.");
        else
        {
            var url = rawUrl.Trim();
            if (!url.EndsWith('/')) url += "/";
            if (!Uri.TryCreate(url, UriKind.Absolute, out baseUrl)
                || baseUrl.Scheme != Uri.UriSchemeHttp || baseUrl.Host != "127.0.0.1" || baseUrl.UserInfo.Length > 0)
            {
                problems.Add("Sef:BaseUrl must be http://127.0.0.1:<port>/ in Local mode.");
            }
        }
        var token = config["Sef:LocalToken"]?.Trim();
        if (string.IsNullOrEmpty(token)) problems.Add("Sef:LocalToken is required.");
        else if (!SefCredentialStore.IsWellFormed(token)) problems.Add("Sef:LocalToken is not a well-formed SEF token.");
        if (problems.Count > 0)
        {
            throw new InvalidOperationException("Sef:Mode Local cannot start: " + string.Join(" ", problems));
        }
        return new SefModeOptions { Mode = SefMode.Local, BaseUrl = baseUrl, LocalToken = token };
    }
}
