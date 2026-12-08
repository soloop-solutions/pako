using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Configuration;

namespace Sef.Core.Atk;

public sealed class SefAtkOptions
{
    public const string TestHost = "fiskalizimi-test.atk-ks.org";
    public const string DefaultTestUrl = "https://" + TestHost + "/";
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public ulong ApplicationId { get; init; } = 1UL;
    public Uri BaseUrl { get; init; } = new(DefaultTestUrl);
    public bool Strict { get; init; }
    public IReadOnlyList<X509Certificate2> CaRoots { get; init; } = Array.Empty<X509Certificate2>();

    public static SefAtkOptions From(IConfiguration config, bool strict)
    {
        var problems = new List<string>();
        var rawId = config["SEF_ATK_APPLICATION_ID"];
        ulong applicationId = 1UL;
        if (!string.IsNullOrWhiteSpace(rawId))
        {
            if (!ulong.TryParse(rawId, out applicationId) || applicationId == 0) problems.Add("SEF_ATK_APPLICATION_ID must be a positive number.");
        }
        else if (strict)
        {
            problems.Add("SEF_ATK_APPLICATION_ID is required.");
        }

        var rawUrl = config["SEF_ATK_BASE_URL"];
        var baseUrl = new Uri(DefaultTestUrl);
        if (!string.IsNullOrWhiteSpace(rawUrl))
        {
            var url = rawUrl.Trim();
            if (!url.EndsWith('/')) url += "/";
            if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed)) problems.Add("SEF_ATK_BASE_URL is not a valid URL.");
            else
            {
                baseUrl = parsed;
                if (strict && parsed.Scheme != Uri.UriSchemeHttps) problems.Add("SEF_ATK_BASE_URL must use https.");
                if (strict && parsed.Host.Equals(TestHost, StringComparison.OrdinalIgnoreCase)) problems.Add("SEF_ATK_BASE_URL points at ATK's test environment.");
            }
        }
        else if (strict)
        {
            problems.Add("SEF_ATK_BASE_URL is required.");
        }

        var roots = LoadRoots(config["SEF_ATK_CA_ROOT_PEM"], problems);

        if (problems.Count > 0) throw new InvalidOperationException("ATK fiscalization is misconfigured: " + string.Join(" ", problems));

        return new SefAtkOptions { ApplicationId = applicationId, BaseUrl = baseUrl, Strict = strict, CaRoots = roots };
    }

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
            if (collection.Count == 0) problems.Add("SEF_ATK_CA_ROOT_PEM holds no certificate.");
            if (!collection.Cast<X509Certificate2>().Any(c => c.SubjectName.RawData.AsSpan().SequenceEqual(c.IssuerName.RawData)))
            {
                problems.Add("SEF_ATK_CA_ROOT_PEM must include the self-signed root certificate.");
            }
            return collection.Cast<X509Certificate2>().ToList();
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or ArgumentException or UnauthorizedAccessException)
        {
            problems.Add("SEF_ATK_CA_ROOT_PEM is not a readable PEM certificate or file.");
            return Array.Empty<X509Certificate2>();
        }
    }
}
