using Microsoft.AspNetCore.Mvc;
using Sef.Contracts;

namespace Sef.Cloud.Controllers;

[ApiController]
[Route("v1")]
public class V1StubController : ControllerBase
{
    private static ContentResult Fixture(string name, int status = 200)
    {
        var assembly = typeof(V1StubController).Assembly;
        using var stream = assembly.GetManifestResourceStream("Fixtures." + name)
            ?? throw new InvalidOperationException("Missing fixture " + name);
        using var reader = new StreamReader(stream);
        return new ContentResult { Content = reader.ReadToEnd(), ContentType = "application/json", StatusCode = status };
    }

    [HttpPost("coupons")]
    [ProducesResponseType<CouponResponse>(StatusCodes.Status201Created)]
    public IActionResult Issue([FromBody] IssueCouponRequest request) => Fixture("coupon-sale-response.json", 201);

    [HttpGet("coupons/{id:guid}")]
    [ProducesResponseType<CouponResponse>(StatusCodes.Status200OK)]
    public IActionResult GetCoupon(Guid id) => Fixture("coupon-sale-response.json");

    [HttpPost("coupons/{id:guid}/retry")]
    [ProducesResponseType<CouponResponse>(StatusCodes.Status200OK)]
    public IActionResult Retry(Guid id) => Fixture("coupon-sale-response.json");

    [HttpGet("registers")]
    [ProducesResponseType<RegisterResponse[]>(StatusCodes.Status200OK)]
    public IActionResult ListRegisters()
    {
        var one = Fixture("register-response.json").Content;
        return new ContentResult { Content = "[" + one + "]", ContentType = "application/json", StatusCode = 200 };
    }

    [HttpPost("registers")]
    [ProducesResponseType<RegisterResponse>(StatusCodes.Status201Created)]
    public IActionResult CreateRegister([FromBody] CreateRegisterRequest request) => Fixture("register-response.json", 201);

    [HttpPost("registers/{id:guid}/verify")]
    [ProducesResponseType<RegisterResponse>(StatusCodes.Status200OK)]
    public IActionResult Verify(Guid id) => Fixture("register-response.json");

    [HttpPost("registers/{id:guid}/onboard")]
    [ProducesResponseType<RegisterResponse>(StatusCodes.Status200OK)]
    public IActionResult Onboard(Guid id) => Fixture("register-response.json");

    [HttpPut("registers/{id:guid}/certificate")]
    [ProducesResponseType<RegisterResponse>(StatusCodes.Status200OK)]
    public IActionResult UploadCertificate(Guid id, [FromBody] UploadCertificateRequest request) => Fixture("register-response.json");
}
