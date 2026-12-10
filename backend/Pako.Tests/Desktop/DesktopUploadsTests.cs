using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Pako.Api.Contracts;
using Pako.Api.Controllers;
using Pako.Api.Desktop;
using Pako.Api.Services;
using Pako.Infrastructure;
using Pako.Api;

namespace Pako.Tests.Desktop;

public sealed class DesktopUploadsTests : IAsyncLifetime
{
    private const string Secret = "s3cret";
    private const string Email = "owner@x.test";
    private const string Password = "Passw0rd!123";
    private static readonly byte[] Png = TestImages.Png;

    private PakoDbContext _db = null!;
    private string _dataDir = null!;
    private WebApplicationFactory<Program> _desktop = null!;
    private WebApplicationFactory<Program> _hosted = null!;

    public async Task InitializeAsync()
    {
        _db = await PostgresTestDatabase.CreateAsync();
        _dataDir = Path.Combine(Path.GetTempPath(), "pako-data Ëndrra " + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dataDir);
        _desktop = Build(enabled: true);
        _hosted = Build(enabled: false);
    }

    public async Task DisposeAsync()
    {
        _desktop.Dispose();
        _hosted.Dispose();
        await PostgresTestDatabase.ReturnAsync(_db);
        try { Directory.Delete(_dataDir, true); } catch (IOException) { }
    }

    private WebApplicationFactory<Program> Build(bool enabled) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Production");
            b.UseSetting("PAKO_FISCAL_KEY", Convert.ToBase64String(new byte[32]));
            b.UseSetting("ATK_APPLICATION_ID", "1");
            b.UseSetting("ATK_BASE_URL", "https://fiskalizimi.atk-ks.org");
            b.UseSetting("ConnectionStrings:Default", _db.Database.GetConnectionString()!);
            b.UseSetting("Jwt:Key", new string('k', 48));
            b.UseSetting("Desktop:Enabled", enabled ? "true" : "false");
            b.UseSetting("Desktop:LaunchSecret", Secret);
            b.UseSetting("Desktop:DataDirectory", _dataDir);
        });

    private static HttpClient Client(WebApplicationFactory<Program> f, bool withCookie = true)
    {
        var c = f.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        if (withCookie) c.DefaultRequestHeaders.Add("Cookie", $"{LaunchSecretMiddleware.CookieName}={Secret}");
        return c;
    }

    private async Task<(HttpClient Client, Guid CompanyId)> SignedInWithCompany()
    {
        var client = Client(_desktop);
        (await client.PostAsJsonAsync("/api/desktop/setup", new DesktopSetupRequest(Email, Password, "Owner"))).EnsureSuccessStatusCode();
        var login = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest(Email, Password));
        login.EnsureSuccessStatusCode();
        var auth = (await login.Content.ReadFromJsonAsync<AuthResponse>())!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.Token);
        var created = await client.PostAsJsonAsync("/api/companies", new CreateCompanyRequest("Acme"));
        created.EnsureSuccessStatusCode();
        var company = (await created.Content.ReadFromJsonAsync<CompanyResponse>())!;
        return (client, company.Id);
    }

    private static Task<HttpResponseMessage> UploadLogo(HttpClient client, Guid companyId, string fileName, string contentType = "image/png", byte[]? bytes = null)
    {
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes ?? Png);
        file.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        content.Add(file, "file", fileName);
        return client.PostAsync($"/api/companies/{companyId}/logo", content);
    }

    [Fact]
    public async Task Desktop_LogoUpload_WritesUnderDataDirectory_AndIsServed()
    {
        var (client, companyId) = await SignedInWithCompany();

        var response = await UploadLogo(client, companyId, "brand.png");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var company = (await response.Content.ReadFromJsonAsync<CompanyResponse>())!;
        Assert.Equal($"/uploads/companies/{companyId}/logo.png", company.LogoUrl);
        var onDisk = Path.Combine(_dataDir, "uploads", "companies", companyId.ToString(), "logo.png");
        Assert.Equal(Png, await File.ReadAllBytesAsync(onDisk));

        var served = await client.GetAsync(company.LogoUrl);
        Assert.Equal(HttpStatusCode.OK, served.StatusCode);
        Assert.Equal("image/png", served.Content.Headers.ContentType?.MediaType);
        Assert.Equal(Png, await served.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Desktop_Uploads_Return403_WithoutLaunchCookie()
    {
        var dir = Path.Combine(_dataDir, "uploads", "companies", "x");
        Directory.CreateDirectory(dir);
        await File.WriteAllBytesAsync(Path.Combine(dir, "logo.png"), Png);

        var withoutCookie = await Client(_desktop, withCookie: false).GetAsync("/uploads/companies/x/logo.png");
        var withCookie = await Client(_desktop).GetAsync("/uploads/companies/x/logo.png");

        Assert.Equal(HttpStatusCode.Forbidden, withoutCookie.StatusCode);
        Assert.Equal(HttpStatusCode.OK, withCookie.StatusCode);
    }

    [Theory]
    [InlineData("x.html")]
    [InlineData("x.js")]
    [InlineData("x.svg")]
    [InlineData("logo.png:evil")]
    [InlineData("a.png\\..\\..\\..\\evil")]
    [InlineData("a.p/../../g")]
    [InlineData("logo.png ")]
    public async Task Desktop_Upload_StoresContentTypeExtension_NeverTheClientName(string fileName)
    {
        var (client, companyId) = await SignedInWithCompany();

        var response = await UploadLogo(client, companyId, fileName);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var company = (await response.Content.ReadFromJsonAsync<CompanyResponse>())!;
        Assert.Equal($"/uploads/companies/{companyId}/logo.png", company.LogoUrl);
        var companyDir = Path.Combine(_dataDir, "uploads", "companies", companyId.ToString());
        Assert.Equal(new[] { "logo.png" }, Directory.GetFileSystemEntries(companyDir).Select(Path.GetFileName).ToArray());
        Assert.Equal(new[] { "uploads" }, Directory.GetFileSystemEntries(_dataDir).Select(Path.GetFileName).ToArray());
        var served = await client.GetAsync(company.LogoUrl);
        Assert.Equal(HttpStatusCode.OK, served.StatusCode);
        Assert.Equal("image/png", served.Content.Headers.ContentType?.MediaType);
        Assert.Equal(Png, await served.Content.ReadAsByteArrayAsync());
    }

    [Theory]
    [InlineData("image/jpeg", "logo.jpg")]
    [InlineData("image/webp", "logo.webp")]
    [InlineData("image/svg+xml", "logo.svg")]
    public async Task Desktop_Upload_MapsEachAllowedContentType(string contentType, string stored)
    {
        var (client, companyId) = await SignedInWithCompany();

        var response = await UploadLogo(client, companyId, "x.html", contentType, TestImages.ValidFor(contentType));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var companyDir = Path.Combine(_dataDir, "uploads", "companies", companyId.ToString());
        Assert.Equal(new[] { stored }, Directory.GetFileSystemEntries(companyDir).Select(Path.GetFileName).ToArray());
    }

    [Theory]
    [InlineData("text/html")]
    [InlineData("application/javascript")]
    [InlineData("IMAGE/PNG")]
    public async Task Desktop_Upload_DisallowedContentType_IsRejected_NothingWritten(string contentType)
    {
        var (client, companyId) = await SignedInWithCompany();

        var response = await UploadLogo(client, companyId, "x.html", contentType);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var companyDir = Path.Combine(_dataDir, "uploads", "companies", companyId.ToString());
        Assert.True(!Directory.Exists(companyDir) || Directory.GetFileSystemEntries(companyDir).Length == 0);
    }

    [Fact]
    public async Task Desktop_ServedUpload_HasNosniffAndSandboxCsp()
    {
        var (client, companyId) = await SignedInWithCompany();
        var company = (await (await UploadLogo(client, companyId, "brand.png")).Content.ReadFromJsonAsync<CompanyResponse>())!;

        var served = await client.GetAsync(company.LogoUrl);

        Assert.Equal(HttpStatusCode.OK, served.StatusCode);
        Assert.Equal("image/png", served.Content.Headers.ContentType?.MediaType);
        Assert.Equal("nosniff", Assert.Single(served.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("sandbox", Assert.Single(served.Headers.GetValues("Content-Security-Policy")));
    }

    [Fact]
    public async Task Desktop_SpaAssets_DoNotGetTheUploadSandbox()
    {
        var webRoot = Path.Combine(_dataDir, "webroot");
        Directory.CreateDirectory(Path.Combine(webRoot, "assets"));
        await File.WriteAllTextAsync(Path.Combine(webRoot, "index.html"), "<html>pako-spa</html>");
        await File.WriteAllTextAsync(Path.Combine(webRoot, "assets", "app.js"), "console.log('pako-js');");
        using var withSpa = _desktop.WithWebHostBuilder(b => b.UseWebRoot(webRoot));
        var client = Client(withSpa, withCookie: false);

        var index = await client.GetAsync("/index.html");
        var script = await client.GetAsync("/assets/app.js");

        Assert.Equal(HttpStatusCode.OK, index.StatusCode);
        Assert.Contains("pako-spa", await index.Content.ReadAsStringAsync());
        Assert.False(index.Headers.Contains("Content-Security-Policy"));
        Assert.Equal(HttpStatusCode.OK, script.StatusCode);
        Assert.Equal("console.log('pako-js');", await script.Content.ReadAsStringAsync());
        Assert.False(script.Headers.Contains("Content-Security-Policy"));
    }

    [Theory]
    [InlineData("image/png", "x.html", "logo.png")]
    [InlineData("image/jpeg", "photo.jpeg", "logo.jpg")]
    public async Task Hosted_Upload_StoresContentTypeExtension(string contentType, string fileName, string stored)
    {
        var root = Path.Combine(_dataDir, "hosted-root");
        var companyId = await HostedCompany();
        var controller = HostedController(root);

        var result = await controller.UploadLogo(companyId, FormFile(fileName, contentType, TestImages.ValidFor(contentType)));

        var company = Assert.IsType<CompanyResponse>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal($"/uploads/companies/{companyId}/{stored}", company.LogoUrl);
        Assert.Equal(new[] { stored }, Directory.GetFileSystemEntries(Path.Combine(root, "companies", companyId.ToString())).Select(Path.GetFileName).ToArray());
    }

    [Fact]
    public async Task Hosted_Upload_DisallowedContentType_IsRejected_NothingWritten()
    {
        var root = Path.Combine(_dataDir, "hosted-root");
        var companyId = await HostedCompany();

        var result = await HostedController(root).UploadLogo(companyId, FormFile("x.html", "text/html"));

        Assert.IsType<BadRequestObjectResult>(result.Result);
        Assert.False(Directory.Exists(Path.Combine(root, "companies", companyId.ToString())));
    }

    private async Task<Guid> HostedCompany()
    {
        var controller = HostedController(Path.Combine(_dataDir, "hosted-root"));
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()) }, "TestAuth"))
            }
        };
        var created = await controller.Create(new CreateCompanyRequest("Hosted Co"));
        return ((CompanyResponse)Assert.IsAssignableFrom<ObjectResult>(created.Result).Value!).Id;
    }

    private CompaniesController HostedController(string root) =>
        new(_db, new NullStringLocalizer<ErrorMessages>(), new UploadStorage(root));

    private static FormFile FormFile(string fileName, string contentType, byte[]? bytes = null)
    {
        var data = bytes ?? Png;
        return new(new MemoryStream(data), 0, data.Length, "file", fileName) { Headers = new HeaderDictionary(), ContentType = contentType };
    }

    [Fact]
    public async Task Hosted_DoesNotServeFromDataDirectory()
    {
        var dir = Path.Combine(_dataDir, "uploads", "companies", "x");
        Directory.CreateDirectory(dir);
        await File.WriteAllBytesAsync(Path.Combine(dir, "logo.png"), Png);

        var response = await Client(_hosted, withCookie: false).GetAsync("/uploads/companies/x/logo.png");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public void UploadStorage_Hosted_KeepsWwwrootUploads()
    {
        var hosted = UploadStorage.From(new DesktopOptions { Enabled = false, DataDirectory = _dataDir });
        var desktopWithoutDir = UploadStorage.From(new DesktopOptions { Enabled = true });

        Assert.Equal(Path.Combine("wwwroot", "uploads"), hosted.Root);
        Assert.Equal(Path.Combine("wwwroot", "uploads"), desktopWithoutDir.Root);
    }

    [Fact]
    public void UploadStorage_Desktop_UsesDataDirectoryUploads()
    {
        var storage = UploadStorage.From(new DesktopOptions { Enabled = true, DataDirectory = _dataDir });

        Assert.Equal(Path.Combine(Path.GetFullPath(_dataDir), "uploads"), storage.Root);
    }

    [Theory]
    [InlineData("png-with-html")]
    [InlineData("png-truncated")]
    [InlineData("png-garbage")]
    [InlineData("jpeg-truncated")]
    [InlineData("webp-truncated")]
    [InlineData("png-labelled-jpeg")]
    [InlineData("jpeg-labelled-png")]
    [InlineData("svg-labelled-png")]
    [InlineData("svg-script")]
    [InlineData("svg-onload")]
    [InlineData("svg-doctype-entity")]
    [InlineData("svg-foreign-object")]
    [InlineData("svg-javascript-href")]
    [InlineData("svg-not-svg-root")]
    [InlineData("svg-not-xml")]
    [InlineData("svg-html-labelled-svg")]
    public async Task Desktop_Upload_RejectsBytesThatAreNotASafeImage(string name)
    {
        var (contentType, bytes) = TestImages.Bad(name);
        var (client, companyId) = await SignedInWithCompany();

        var reference = await UploadLogo(client, companyId, "x", "text/html");

        var response = await UploadLogo(client, companyId, "logo", contentType, bytes);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(await reference.Content.ReadAsStringAsync(), await response.Content.ReadAsStringAsync());
        var companyDir = Path.Combine(_dataDir, "uploads", "companies", companyId.ToString());
        Assert.True(!Directory.Exists(companyDir) || Directory.GetFileSystemEntries(companyDir).Length == 0);
    }

    [Theory]
    [InlineData("png-with-html")]
    [InlineData("png-truncated")]
    [InlineData("png-garbage")]
    [InlineData("png-labelled-jpeg")]
    [InlineData("svg-script")]
    [InlineData("svg-onload")]
    [InlineData("svg-doctype-entity")]
    [InlineData("svg-foreign-object")]
    [InlineData("svg-javascript-href")]
    public async Task Hosted_Upload_RejectsBytesThatAreNotASafeImage(string name)
    {
        var (contentType, bytes) = TestImages.Bad(name);
        var root = Path.Combine(_dataDir, "hosted-root");
        var companyId = await HostedCompany();

        var reference = await HostedController(root).UploadLogo(companyId, FormFile("x", "text/html"));

        var result = await HostedController(root).UploadLogo(companyId, FormFile("logo", contentType, bytes));

        var bad = Assert.IsType<BadRequestObjectResult>(result.Result);
        Assert.Equal(Assert.IsType<BadRequestObjectResult>(reference.Result).Value, bad.Value);
        Assert.False(Directory.Exists(Path.Combine(root, "companies", companyId.ToString())));
    }

    [Theory]
    [InlineData("image/png", "logo.png")]
    [InlineData("image/jpeg", "logo.jpg")]
    [InlineData("image/webp", "logo.webp")]
    [InlineData("image/svg+xml", "logo.svg")]
    public async Task Hosted_Upload_AcceptsEachValidImage(string contentType, string stored)
    {
        var root = Path.Combine(_dataDir, "hosted-root");
        var companyId = await HostedCompany();

        var result = await HostedController(root).UploadLogo(companyId, FormFile("x", contentType, TestImages.ValidFor(contentType)));

        Assert.IsType<OkObjectResult>(result.Result);
        var onDisk = Path.Combine(root, "companies", companyId.ToString(), stored);
        Assert.Equal(TestImages.ValidFor(contentType), await File.ReadAllBytesAsync(onDisk));
    }

    private async Task<string> HostedWebRoot()
    {
        var webRoot = Path.Combine(_dataDir, "hosted-webroot");
        Directory.CreateDirectory(Path.Combine(webRoot, "uploads", "companies", "x"));
        Directory.CreateDirectory(Path.Combine(webRoot, "assets"));
        await File.WriteAllBytesAsync(Path.Combine(webRoot, "uploads", "companies", "x", "logo.png"), Png);
        await File.WriteAllTextAsync(Path.Combine(webRoot, "uploads", "companies", "x", "logo.svg"), TestImages.CleanSvg);
        await File.WriteAllTextAsync(Path.Combine(webRoot, "assets", "app.js"), "console.log('hosted-js');");
        return webRoot;
    }

    [Theory]
    [InlineData("/uploads/companies/x/logo.png", "image/png")]
    [InlineData("/uploads/companies/x/logo.svg", "image/svg+xml")]
    public async Task Hosted_ServedUpload_HasNosniffAndSandboxCsp_AndIsStillServed(string path, string mediaType)
    {
        using var hosted = _hosted.WithWebHostBuilder(b => b.UseWebRoot(HostedWebRoot().GetAwaiter().GetResult()));
        var client = Client(hosted, withCookie: false);

        var served = await client.GetAsync(path);

        Assert.Equal(HttpStatusCode.OK, served.StatusCode);
        Assert.Equal(mediaType, served.Content.Headers.ContentType?.MediaType);
        Assert.Equal("nosniff", Assert.Single(served.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("sandbox", Assert.Single(served.Headers.GetValues("Content-Security-Policy")));
        if (mediaType == "image/png") Assert.Equal(Png, await served.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Hosted_OtherStaticAssets_DoNotGetTheUploadSandbox()
    {
        using var hosted = _hosted.WithWebHostBuilder(b => b.UseWebRoot(HostedWebRoot().GetAwaiter().GetResult()));
        var client = Client(hosted, withCookie: false);

        var script = await client.GetAsync("/assets/app.js");

        Assert.Equal(HttpStatusCode.OK, script.StatusCode);
        Assert.Equal("console.log('hosted-js');", await script.Content.ReadAsStringAsync());
        Assert.False(script.Headers.Contains("Content-Security-Policy"));
        Assert.False(script.Headers.Contains("X-Content-Type-Options"));
    }
}
