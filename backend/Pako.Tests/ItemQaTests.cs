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

public class ItemQaTests : QaFixture
{
    private CreateItemRequest ItemRequest(Seed s, string name = "Widget", decimal? price = 5m, Guid? revenue = null, Guid? expense = null, Guid? inventory = null) =>
        new(name, "pcs", ItemType.Goods, null, revenue ?? s.RevenueId, expense ?? s.ExpenseId, inventory ?? s.AssetId, price);

    [Fact]
    public async Task Item_NegativeDefaultUnitPrice_Rejected_R39()
    {
        var s = await SeedAsync();
        Assert.IsType<BadRequestObjectResult>((await Items(s.Db).Create(s.CompanyId, ItemRequest(s, price: -5m))).Result);
    }

    [Fact]
    public async Task Item_RevenueAccountMustBeIncome_R40()
    {
        var s = await SeedAsync();
        Assert.IsType<BadRequestObjectResult>((await Items(s.Db).Create(s.CompanyId, ItemRequest(s, revenue: s.AssetId))).Result);
    }

    [Fact]
    public async Task Item_ExpenseAccountMustBeExpense_R40()
    {
        var s = await SeedAsync();
        Assert.IsType<BadRequestObjectResult>((await Items(s.Db).Create(s.CompanyId, ItemRequest(s, expense: s.RevenueId))).Result);
    }

    [Fact]
    public async Task Item_InventoryAccountMustBeAsset_R40()
    {
        var s = await SeedAsync();
        Assert.IsType<BadRequestObjectResult>((await Items(s.Db).Create(s.CompanyId, ItemRequest(s, inventory: s.EquityId))).Result);
    }

    [Fact]
    public async Task Item_NameOf5000Characters_Is400_R38()
    {
        var s = await SeedAsync();
        Assert.IsType<BadRequestObjectResult>((await Items(s.Db).Create(s.CompanyId, ItemRequest(s, name: new string('n', 5000)))).Result);
    }

    [Fact]
    public async Task Item_DeleteWithBarcode_Succeeds_R41()
    {
        var s = await SeedAsync();
        var items = Items(s.Db);
        var created = Assert.IsType<ItemResponse>(Assert.IsType<ObjectResult>((await items.Create(s.CompanyId, ItemRequest(s))).Result).Value);
        await items.AddBarcode(s.CompanyId, created.Id, new AddBarcodeRequest("5901234123457"));

        var result = await items.Delete(s.CompanyId, created.Id);

        Assert.IsType<NoContentResult>(result);
        Assert.False(await s.Db.Items.AnyAsync(i => i.Id == created.Id));
        Assert.False(await s.Db.ItemBarcodes.AnyAsync(b => b.ItemId == created.Id));
    }
}
