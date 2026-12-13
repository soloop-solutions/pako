using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Pako.Api;
using Pako.Api.Contracts;
using Pako.Api.Controllers;
using Pako.Domain.Pos;
using Xunit;

namespace Pako.Tests;

public partial class PosTests
{
    public sealed class SefLinkIntegrityTests : IAsyncLifetime
    {
        private readonly PosTests _t = new();

        public Task InitializeAsync() => _t.InitializeAsync();

        public Task DisposeAsync() => _t.DisposeAsync();

        private static string Frozen() => new NullStringLocalizer<ErrorMessages>()["PosSefRegisterFieldsFrozen"].Value;

        private async Task<(Co C, StoreResponse Store, RegisterResponse Register)> LinkedAsync(bool link = true)
        {
            var c = await _t.SeedAsync();
            var (store, register) = await SetupAsync(c, FiscalMode.Sef);
            if (link)
            {
                var entity = await c.Db.PosRegisters.SingleAsync(r => r.Id == register.Id);
                entity.SefRegisterId = Guid.NewGuid();
                await c.Db.SaveChangesAsync();
            }
            return (c, store, register);
        }

        private static SaveRegisterRequest RegisterRequest(Co c, StoreResponse store, int pos = 1, string? fiscalization = null) =>
            new(store.Id, "K1", "Arka 1", RegisterProfile.Retail, FiscalMode.Sef, pos, c.Account("100100"), fiscalization);

        private static SaveStoreRequest StoreRequest(Co c, int branch = 1) =>
            new("PR1", "Prishtina 1", "Rr. Agim Ramadani", branch, "Prishtinë", c.Warehouse);

        private static CompaniesController Companies(Co c) => As(new CompaniesController(c.Db, new NullStringLocalizer<ErrorMessages>()), c.UserId);

        private static void AssertFrozen(IActionResult? result) =>
            Assert.Equal(Frozen(), Assert.IsType<ConflictObjectResult>(result).Value);

        [Fact]
        public async Task SefRegisterId_Duplicate_Refused_ByIndex()
        {
            var (c, store, register) = await LinkedAsync();
            var second = (RegisterResponse)Assert.IsAssignableFrom<ObjectResult>((await Pos(c).CreateRegister(c.Id,
                new SaveRegisterRequest(store.Id, "K2", "Arka 2", RegisterProfile.Retail, FiscalMode.Sef, 2, c.Account("100100")))).Result).Value!;
            var linkedTo = (await c.Db.PosRegisters.AsNoTracking().SingleAsync(r => r.Id == register.Id)).SefRegisterId;
            var entity = await c.Db.PosRegisters.SingleAsync(r => r.Id == second.Id);
            entity.SefRegisterId = linkedTo;

            var error = await Assert.ThrowsAsync<DbUpdateException>(() => c.Db.SaveChangesAsync());

            var pg = Assert.IsType<PostgresException>(error.InnerException);
            Assert.Equal((PostgresErrorCodes.UniqueViolation, "IX_pos_registers_SefRegisterId"), (pg.SqlState, pg.ConstraintName));
        }

        [Fact]
        public async Task LinkedRegister_PosNumberChange_409()
        {
            var (c, store, register) = await LinkedAsync();

            AssertFrozen((await Pos(c).UpdateRegister(c.Id, register.Id, RegisterRequest(c, store, pos: 2))).Result);

            Assert.Equal(1, (await c.Db.PosRegisters.AsNoTracking().SingleAsync(r => r.Id == register.Id)).FiscalPosNumber);
        }

        [Fact]
        public async Task LinkedRegister_FiscalizationNumberChange_409()
        {
            var (c, store, register) = await LinkedAsync();

            AssertFrozen((await Pos(c).UpdateRegister(c.Id, register.Id, RegisterRequest(c, store, fiscalization: "FN-2"))).Result);

            Assert.Null((await c.Db.PosRegisters.AsNoTracking().SingleAsync(r => r.Id == register.Id)).FiscalizationNumber);
        }

        [Fact]
        public async Task LinkedStore_BranchChange_409()
        {
            var (c, store, _) = await LinkedAsync();

            AssertFrozen((await Pos(c).UpdateStore(c.Id, store.Id, StoreRequest(c, branch: 2))).Result);

            Assert.Equal(1, (await c.Db.PosStores.AsNoTracking().SingleAsync(s => s.Id == store.Id)).FiscalBranchNumber);
        }

        [Fact]
        public async Task LinkedCompany_NuiChange_409()
        {
            var (c, _, _) = await LinkedAsync();

            AssertFrozen((await Companies(c).UpdateProfile(c.Id, new UpdateCompanyProfileRequest(FiscalNumber: "811234568"))).Result);
            AssertFrozen((await Companies(c).UpdateProfile(c.Id, new UpdateCompanyProfileRequest(FiscalNumber: ""))).Result);
            AssertFrozen((await Companies(c).UpdateProfile(c.Id, new UpdateCompanyProfileRequest(BusinessNumber: "811234569"))).Result);

            var company = await c.Db.Companies.AsNoTracking().SingleAsync(x => x.Id == c.Id);
            Assert.Equal(("811234567", (string?)null), (company.FiscalNumber, company.BusinessNumber));
        }

        [Fact]
        public async Task UnlinkedRegister_EditsAllowed()
        {
            var (c, store, register) = await LinkedAsync(link: false);

            Assert.IsType<OkObjectResult>((await Pos(c).UpdateRegister(c.Id, register.Id, RegisterRequest(c, store, pos: 2, fiscalization: "FN-2"))).Result);
            Assert.IsType<OkObjectResult>((await Pos(c).UpdateStore(c.Id, store.Id, StoreRequest(c, branch: 2))).Result);
            Assert.IsType<OkObjectResult>((await Companies(c).UpdateProfile(c.Id, new UpdateCompanyProfileRequest(BusinessNumber: "811234569", FiscalNumber: "811234568"))).Result);

            var saved = await c.Db.PosRegisters.AsNoTracking().SingleAsync(r => r.Id == register.Id);
            Assert.Equal((2, "FN-2"), (saved.FiscalPosNumber, saved.FiscalizationNumber));
        }

        [Fact]
        public async Task SameValues_Allowed()
        {
            var (c, store, register) = await LinkedAsync();

            var renamed = RegisterRequest(c, store) with { Name = "Arka kryesore" };
            Assert.IsType<OkObjectResult>((await Pos(c).UpdateRegister(c.Id, register.Id, renamed)).Result);
            Assert.IsType<OkObjectResult>((await Pos(c).UpdateStore(c.Id, store.Id, StoreRequest(c) with { Name = "Prishtina qendër" })).Result);
            Assert.IsType<OkObjectResult>((await Companies(c).UpdateProfile(c.Id, new UpdateCompanyProfileRequest(Name: "Market Co 2", FiscalNumber: "811234567"))).Result);
            Assert.IsType<OkObjectResult>((await Companies(c).UpdateProfile(c.Id, new UpdateCompanyProfileRequest(Name: "Market Co 3"))).Result);

            Assert.Equal("Arka kryesore", (await c.Db.PosRegisters.AsNoTracking().SingleAsync(r => r.Id == register.Id)).Name);
        }

        [Fact]
        public async Task PosSefRegisterFieldsFrozen_MessageInBothLanguages()
        {
            var previous = CultureInfo.CurrentUICulture;
            try
            {
                CultureInfo.CurrentUICulture = new CultureInfo("en");
                Assert.Equal("This value is fixed while a till is linked to the fiscal service.", Frozen());
                CultureInfo.CurrentUICulture = new CultureInfo("sq");
                Assert.Equal("Kjo vlerë është e fiksuar përderisa një arkë është e lidhur me shërbimin fiskal.", Frozen());
            }
            finally
            {
                CultureInfo.CurrentUICulture = previous;
            }
        }
    }
}
