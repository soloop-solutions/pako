using System.Security.Cryptography.X509Certificates;
using Pako.Fiscal.Xk;

namespace Pako.Api.Services.Fiscal;

public sealed class AtkOptions
{
    public const string TestHost = "fiskalizimi-test.atk-ks.org";
    public const string DefaultTestUrl = "https://" + TestHost + "/";

    public ulong ApplicationId { get; init; } = 1UL;
    public Uri BaseUrl { get; init; } = new(DefaultTestUrl);
    public SignatureEncoding SignatureEncoding { get; init; } = SignatureEncoding.Der;
    public bool Strict { get; init; }
    public IReadOnlyList<X509Certificate2> CaRoots { get; init; } = Array.Empty<X509Certificate2>();

    public bool ChainsToCaRoot(X509Certificate2 certificate)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        foreach (var ca in CaRoots)
        {
            if (ca.SubjectName.RawData.AsSpan().SequenceEqual(ca.IssuerName.RawData)) chain.ChainPolicy.CustomTrustStore.Add(ca);
            else chain.ChainPolicy.ExtraStore.Add(ca);
        }
        return chain.Build(certificate);
    }

    private static IReadOnlyList<X509Certificate2> LoadRoots(string? value, List<string> problems)
    {
        if (string.IsNullOrWhiteSpace(value)) return Array.Empty<X509Certificate2>();
        try
        {
            var pem = value.Contains("BEGIN CERTIFICATE", StringComparison.Ordinal) ? value : File.ReadAllText(value.Trim());
            var collection = new X509Certificate2Collection();
            collection.ImportFromPem(pem);
            if (collection.Count == 0) problems.Add("ATK_CA_ROOT_PEM holds no certificate.");
            if (!collection.Cast<X509Certificate2>().Any(c => c.SubjectName.RawData.AsSpan().SequenceEqual(c.IssuerName.RawData)))
            {
                problems.Add("ATK_CA_ROOT_PEM must include the self-signed root certificate.");
            }
            return collection.Cast<X509Certificate2>().ToList();
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or IOException or ArgumentException or UnauthorizedAccessException)
        {
            problems.Add("ATK_CA_ROOT_PEM is not a readable PEM certificate or file.");
            return Array.Empty<X509Certificate2>();
        }
    }

    public static AtkOptions From(IConfiguration config, bool strict)
    {
        var problems = new List<string>();
        var rawId = config["ATK_APPLICATION_ID"];
        ulong applicationId = 1UL;
        if (!string.IsNullOrWhiteSpace(rawId))
        {
            if (!ulong.TryParse(rawId, out applicationId) || applicationId == 0) problems.Add("ATK_APPLICATION_ID must be a positive number.");
        }
        else if (strict)
        {
            problems.Add("ATK_APPLICATION_ID is required.");
        }

        var rawUrl = config["ATK_BASE_URL"];
        var baseUrl = new Uri(DefaultTestUrl);
        if (!string.IsNullOrWhiteSpace(rawUrl))
        {
            var url = rawUrl.Trim();
            if (!url.EndsWith('/')) url += "/";
            if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed)) problems.Add("ATK_BASE_URL is not a valid URL.");
            else
            {
                baseUrl = parsed;
                if (strict && parsed.Scheme != Uri.UriSchemeHttps) problems.Add("ATK_BASE_URL must use https.");
                if (strict && parsed.Host.Equals(TestHost, StringComparison.OrdinalIgnoreCase)) problems.Add("ATK_BASE_URL points at ATK's test environment.");
            }
        }
        else if (strict)
        {
            problems.Add("ATK_BASE_URL is required.");
        }

        var roots = LoadRoots(config["ATK_CA_ROOT_PEM"], problems);

        if (problems.Count > 0) throw new InvalidOperationException("ATK fiscalization is misconfigured: " + string.Join(" ", problems));

        return new AtkOptions
        {
            ApplicationId = applicationId,
            BaseUrl = baseUrl,
            Strict = strict,
            CaRoots = roots,
            SignatureEncoding = string.Equals(config["ATK_SIGNATURE_ENCODING"], "P1363", StringComparison.OrdinalIgnoreCase)
                ? SignatureEncoding.IeeeP1363 : SignatureEncoding.Der,
        };
    }
}
