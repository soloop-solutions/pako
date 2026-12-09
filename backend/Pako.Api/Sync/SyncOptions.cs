using System.Globalization;
using Pako.Api.Desktop;
using Pako.Api.Services.Sync;

namespace Pako.Api.Sync;

public sealed class SyncOptions
{
    private static readonly string[] Keys = ["CloudUrl", "HomeId", "HomeToken", "LocalCompanyId", "CloudCompanyId", "PairedAt"];

    public Uri? CloudUrl { get; private init; }
    public Guid? HomeId { get; private init; }
    public string? HomeToken { get; private init; }
    public Guid? LocalCompanyId { get; private init; }
    public Guid? CloudCompanyId { get; private init; }
    public DateTimeOffset? PairedAt { get; private init; }
    public bool Paired => HomeId is not null;

    public static SyncOptions From(IConfiguration config, DesktopOptions desktop)
    {
        if (Keys.All(k => string.IsNullOrWhiteSpace(config[$"Sync:{k}"]))) return new SyncOptions();
        var problems = new List<string>();
        if (!desktop.Enabled) problems.Add("a paired home needs Desktop:Enabled=true.");

        Uri? cloudUrl = null;
        var rawUrl = config["Sync:CloudUrl"]?.Trim();
        if (string.IsNullOrEmpty(rawUrl)) problems.Add("Sync:CloudUrl is required.");
        else
        {
            if (!rawUrl.EndsWith('/')) rawUrl += "/";
            if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out cloudUrl) || cloudUrl.UserInfo.Length > 0 || cloudUrl.Query.Length > 0 || cloudUrl.Fragment.Length > 0)
            {
                problems.Add("Sync:CloudUrl is not a valid URL.");
                cloudUrl = null;
            }
            else if (cloudUrl.Scheme != Uri.UriSchemeHttps && !(cloudUrl.Scheme == Uri.UriSchemeHttp && cloudUrl.IsLoopback))
            {
                problems.Add("Sync:CloudUrl must use https (plain http only to this PC itself).");
                cloudUrl = null;
            }
        }

        var token = config["Sync:HomeToken"]?.Trim();
        if (!HomeTokens.IsWellFormed(token)) problems.Add("Sync:HomeToken is missing or malformed.");
        var homeId = RequiredGuid(config, "HomeId", problems);
        var localCompanyId = RequiredGuid(config, "LocalCompanyId", problems);
        var cloudCompanyId = RequiredGuid(config, "CloudCompanyId", problems);
        DateTimeOffset? pairedAt = DateTimeOffset.TryParse(config["Sync:PairedAt"], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at)
            ? new DateTimeOffset(at.UtcTicks - at.UtcTicks % 10, TimeSpan.Zero)
            : null;
        if (pairedAt is null) problems.Add("Sync:PairedAt is required.");

        if (problems.Count > 0) throw new InvalidOperationException("The cloud pairing cannot start: " + string.Join(" ", problems));
        return new SyncOptions
        {
            CloudUrl = cloudUrl,
            HomeId = homeId,
            HomeToken = token,
            LocalCompanyId = localCompanyId,
            CloudCompanyId = cloudCompanyId,
            PairedAt = pairedAt,
        };
    }

    public override string ToString() => Paired ? $"SyncOptions {{ HomeId = {HomeId}, CloudUrl = {CloudUrl} }}" : "SyncOptions { Paired = false }";

    private static Guid? RequiredGuid(IConfiguration config, string key, List<string> problems)
    {
        if (Guid.TryParse(config[$"Sync:{key}"], out var id) && id != Guid.Empty) return id;
        problems.Add($"Sync:{key} is required.");
        return null;
    }
}
