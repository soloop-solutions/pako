using System.Globalization;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Pako.Api;
using Pako.Api.Contracts;
using Pako.Api.Services;
using Pako.Api.Services.Fiscal;
using Pako.Domain.Pos;
using Sef.Fiscal.Xk;
using Xunit;

namespace Pako.Tests;

public partial class PosTests
{
    public sealed class SefRemoteRulesTests : IAsyncLifetime
    {
        private readonly PosTests _t = new();

        public Task InitializeAsync() => _t.InitializeAsync();

        public Task DisposeAsync() => _t.DisposeAsync();

        private static PosOrderRequest TillSigned(Co c, Guid sessionId, ECDsa key) =>
            Sale(c, sessionId, 1m, new List<PosPaymentRequest> { new(c.Cash, 236m) }, fiscal: SignedCoupon(key, PosService.CouponIdFor(1, 1, 1), 1m, 236m));

        [Fact]
        public async Task Remote_TillSigned_Refused_NoSefCall_NoRows()
        {
            var (c, _, session) = await _t.RemoteRegisterAsync();
            var fake = new FakeSef();
            using var key = FiscalPki.GenerateKey();

            var result = await PosWith(c, Remote(c, fake), new ThrowingKeys()).SubmitOrder(c.Id, TillSigned(c, session.Id, key));

            Assert.Equal(Text("PosSefTillSignedRefused"), Assert.IsType<BadRequestObjectResult>(result.Result).Value);
            Assert.Empty(fake.Paths);
            await AssertNothingPersisted(c);
            Assert.Empty(await c.Db.StockMoves.AsNoTracking().Where(m => m.SourceType == Pako.Domain.Inventory.StockMoveSource.Pos).ToListAsync());
        }

        [Fact]
        public async Task Remote_TillSigned_MessageInBothLanguages()
        {
            var previous = CultureInfo.CurrentUICulture;
            try
            {
                CultureInfo.CurrentUICulture = new CultureInfo("en");
                Assert.Equal("This till is fiscalized by the fiscal service and cannot sign offline coupons.", Text("PosSefTillSignedRefused"));
                CultureInfo.CurrentUICulture = new CultureInfo("sq");
                Assert.Equal("Kjo arkë fiskalizohet nga shërbimi fiskal dhe nuk mund të nënshkruajë kupona offline.", Text("PosSefTillSignedRefused"));

                var (c, _, session) = await _t.RemoteRegisterAsync();
                using var key = FiscalPki.GenerateKey();
                var result = await PosWith(c, Remote(c, new FakeSef()), new ThrowingKeys()).SubmitOrder(c.Id, TillSigned(c, session.Id, key));
                Assert.Equal("Kjo arkë fiskalizohet nga shërbimi fiskal dhe nuk mund të nënshkruajë kupona offline.",
                    Assert.IsType<BadRequestObjectResult>(result.Result).Value);
            }
            finally
            {
                CultureInfo.CurrentUICulture = previous;
            }
        }

        [Fact]
        public async Task Remote_Online_OrderedAtEqualsCouponIssuedAt()
        {
            var (c, _, session) = await _t.RemoteRegisterAsync();

            var result = await PosWith(c, Remote(c, new FakeSef()), new ThrowingKeys()).SubmitOrder(c.Id, OneLaptop(c, session.Id));

            var sale = (PosOrderResponse)Assert.IsAssignableFrom<ObjectResult>(result.Result).Value!;
            Assert.Equal((SefNow.UtcDateTime, SefNow.UtcDateTime), (sale.OrderedAt, sale.Fiscal!.IssuedAt));
            var stored = await c.Db.PosOrders.AsNoTracking().SingleAsync();
            Assert.Equal(SefNow.UtcDateTime, stored.OrderedAt);
            Assert.NotEqual(TillNow, stored.OrderedAt);
            var move = await c.Db.StockMoves.AsNoTracking().SingleAsync(m => m.SourceId == stored.Id);
            Assert.Equal(DateOnly.FromDateTime(PosService.LocalTime(stored.OrderedAt)), move.Date);
        }

        [Fact]
        public async Task Remote_CreatedOffline_KeepsTillTime_Neni26_5()
        {
            var (c, _, session) = await _t.RemoteRegisterAsync();
            var offline = OneLaptop(c, session.Id) with { OrderedAt = TillNow.AddHours(-3), CreatedOffline = true };

            var result = await PosWith(c, Remote(c, new FakeSef()), new ThrowingKeys()).SubmitOrder(c.Id, offline);

            var sale = (PosOrderResponse)Assert.IsAssignableFrom<ObjectResult>(result.Result).Value!;
            Assert.Equal((TillNow.AddHours(-3), SefNow.UtcDateTime), (sale.OrderedAt, sale.Fiscal!.IssuedAt));
            Assert.Equal(TillNow.AddHours(-3), (await c.Db.PosOrders.AsNoTracking().SingleAsync()).OrderedAt);
        }

        [Fact]
        public async Task InProcess_TillSigned_StillAccepted()
        {
            var c = await _t.SeedAsync();
            var (_, register) = await SetupAsync(c, FiscalMode.Sef);
            var session = await OpenAsync(c, register.Id);
            var (key, certificate) = TillCertificate(811234567);
            using (key)
            {
                var entity = await c.Db.PosRegisters.SingleAsync();
                entity.CertificatePem = certificate;
                entity.SefRegisterId = LinkedSefRegister;
                entity.SefCouponIdFloor = 0;
                await c.Db.SaveChangesAsync();

                var result = await PosWith(c, InProcess(c), new ThrowingKeys()).SubmitOrder(c.Id, TillSigned(c, session.Id, key));

                var sale = (PosOrderResponse)Assert.IsAssignableFrom<ObjectResult>(result.Result).Value!;
                Assert.Equal((AtkStatus.Pending, PosService.CouponIdFor(1, 1, 1)), (sale.Fiscal!.AtkStatus, sale.Fiscal.CouponId));
                Assert.Equal(new DateTime(2026, 10, 31, 10, 0, 0, DateTimeKind.Utc), sale.OrderedAt);
            }
        }

        [Fact]
        public async Task RegisterResponse_SefManagedFlag()
        {
            var (c, register, _) = await _t.RemoteRegisterAsync();

            RegisterResponse Listed(ActionResult<List<RegisterResponse>> r) =>
                Assert.Single((List<RegisterResponse>)Assert.IsType<OkObjectResult>(r.Result).Value!, x => x.Id == register.Id);

            Assert.True(Listed(await PosWith(c, Remote(c, new FakeSef()), new ThrowingKeys()).Registers(c.Id)).SefManaged);
            Assert.False(Listed(await PosWith(c, InProcess(c), new ThrowingKeys()).Registers(c.Id)).SefManaged);

            var entity = await c.Db.PosRegisters.SingleAsync();
            entity.SefRegisterId = null;
            await c.Db.SaveChangesAsync();
            Assert.False(Listed(await PosWith(c, Remote(c, new FakeSef()), new ThrowingKeys()).Registers(c.Id)).SefManaged);
        }
    }
}
