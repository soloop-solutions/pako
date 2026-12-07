using System.Text.Json.Nodes;
using Google.Protobuf;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Pako.Api.Contracts;
using Pako.Api.Services;
using Pako.Domain.Pos;
using Pako.Fiscal.Xk.Atk;

namespace Pako.Tests;

public partial class PosTests
{
    [Fact]
    public async Task ServerSignedCoupon_ThroughPosService_MatchesTheGoldenPayload()
    {
        var c = await SeedAsync();
        var (_, register) = await SetupAsync(c, FiscalMode.Sef);
        var session = await OpenAsync(c, register.Id);
        var (key, certificate) = TillCertificate(811234567);
        using (key)
        {
            Assert.IsType<OkObjectResult>(await Upload(c, register.Id, certificate));
            var entity = await c.Db.PosRegisters.SingleAsync();
            entity.EncryptedPrivateKeyPem = Keys.Protect(key.ExportECPrivateKeyPem(), entity.Id);
            await c.Db.SaveChangesAsync();

            var request = Sale(c, session.Id, 1m, new List<PosPaymentRequest> { new(c.Cash, 236m) });
            Assert.IsAssignableFrom<ObjectResult>(await Submit(c, request)!);
        }

        var doc = await c.Db.FiscalDocuments.AsNoTracking().SingleAsync();
        var pos = PosCoupon.Parser.ParseFrom(Convert.FromBase64String(doc.PosCouponDetails));
        Assert.Equal(doc.VerificationNo, pos.VerificationNo);
        Assert.NotEmpty(pos.VerificationNo);
        pos.VerificationNo = string.Empty;
        var citizen = CitizenCoupon.Parser.ParseFrom(Convert.FromBase64String(doc.QrCode.Split('|')[0]));
        Assert.Equal(pos.Total, citizen.Total);
        Assert.Equal(pos.TotalTax, citizen.TotalTax);
        Assert.Equal(pos.TotalNoTax, citizen.TotalNoTax);
        citizen.VerificationNo = string.Empty;

        GoldenFile.Check("pos-service-sale.json", new JsonObject
        {
            ["pos"] = JsonNode.Parse(JsonFormatter.Default.Format(pos)),
            ["citizen"] = JsonNode.Parse(JsonFormatter.Default.Format(citizen)),
        });
    }
}
