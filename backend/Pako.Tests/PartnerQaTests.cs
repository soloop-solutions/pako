using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Pako.Api;
using Pako.Api.Authorization;
using Pako.Api.Contracts;
using Pako.Api.Controllers;
using Pako.Api.Middleware;
using Pako.Api.Services;
using Pako.Domain.Companies;
using Pako.Domain.Invoicing;
using Pako.Domain.Ledger;
using Pako.Domain.Tax;
using Pako.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Hosting;

namespace Pako.Tests;

public class PartnerQaTests : QaFixture
{
    [Fact]
    public async Task Partner_NeitherCustomerNorVendor_Rejected_R37()
    {
        var s = await SeedAsync();
        var result = await Partners(s.Db).Create(s.CompanyId, new CreatePartnerRequest("Nobody", null, false, false));
        Assert.IsType<BadRequestObjectResult>(result.Result);
    }

    [Fact]
    public async Task Partner_NameOf5000Characters_Is400NotException_R38()
    {
        var s = await SeedAsync();
        var result = await Partners(s.Db).Create(s.CompanyId, new CreatePartnerRequest(new string('x', 5000), null, true, false));
        Assert.IsType<BadRequestObjectResult>(result.Result);
    }

    [Fact]
    public async Task SaveChanges_StringLongerThanColumn_RaisesFieldTooLong_R38()
    {
        var s = await SeedAsync();
        s.Db.Partners.Add(new Partner { Id = Guid.NewGuid(), CompanyId = s.CompanyId, Name = new string('x', 300), IsCustomer = true });
        var ex = await Assert.ThrowsAsync<FieldTooLongException>(() => s.Db.SaveChangesAsync());
        Assert.Equal(256, ex.MaxLength);
    }

    [Fact]
    public async Task Partner_StaleRowVersion_RaisesConcurrencyConflict_R36()
    {
        var s = await SeedAsync();
        var partners = Partners(s.Db);
        var created = Assert.IsType<PartnerResponse>(Assert.IsType<ObjectResult>((await partners.Create(s.CompanyId,
            new CreatePartnerRequest("Versioned", null, true, false))).Result).Value);

        await partners.Update(s.CompanyId, created.Id, new UpdatePartnerRequest("Versioned A", null, true, false, RowVersion: created.RowVersion));
        s.Db.ChangeTracker.Clear();

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
            partners.Update(s.CompanyId, created.Id, new UpdatePartnerRequest("Versioned B", null, true, false, RowVersion: created.RowVersion)));
    }

    [Fact]
    public async Task Partner_UpdateWithoutRowVersion_StillSaves_R36()
    {
        var s = await SeedAsync();
        var partners = Partners(s.Db);
        var created = Assert.IsType<PartnerResponse>(Assert.IsType<ObjectResult>((await partners.Create(s.CompanyId,
            new CreatePartnerRequest("Legacy client", null, true, false))).Result).Value);

        var result = await partners.Update(s.CompanyId, created.Id, new UpdatePartnerRequest("Legacy client 2", null, true, false));

        Assert.IsType<OkObjectResult>(result.Result);
    }
}
