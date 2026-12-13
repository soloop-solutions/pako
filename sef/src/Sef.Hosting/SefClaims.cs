namespace Sef.Hosting;

public static class SefClaims
{
    public const string Tenant = "sef:tenant";
    public const string Register = "sef:register";
    public const string Credential = "sef:credential";
}

public static class SefPolicies
{
    public const string TenantWide = "SefTenantWide";
}
