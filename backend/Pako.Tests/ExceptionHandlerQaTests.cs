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

public class ExceptionHandlerQaTests : QaFixture
{
    [Theory]
    [InlineData(typeof(FieldTooLongException), 400)]
    [InlineData(typeof(DateOutOfRangeException), 400)]
    [InlineData(typeof(InvalidOperationException), 500)]
    public async Task ExceptionHandler_MapsClientErrorsTo4xx_R38(Type type, int expected)
    {
        var handler = new GlobalExceptionHandler(NullLogger<GlobalExceptionHandler>.Instance, new TestEnv(), L);
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        Exception exception = type == typeof(FieldTooLongException) ? new FieldTooLongException("Name", 256)
            : type == typeof(DateOutOfRangeException) ? new DateOutOfRangeException("Date") : new InvalidOperationException("boom");

        await handler.TryHandleAsync(context, exception, CancellationToken.None);

        Assert.Equal(expected, context.Response.StatusCode);
    }

    private static PostgresException Pg(string sqlState) => new("x", "ERROR", "ERROR", sqlState);

    private async Task<(int Status, string? Code)> HandleAsync(Exception exception)
    {
        var handler = new GlobalExceptionHandler(NullLogger<GlobalExceptionHandler>.Instance, new TestEnv(), L);
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        await handler.TryHandleAsync(context, exception, CancellationToken.None);
        context.Response.Body.Position = 0;
        using var doc = await System.Text.Json.JsonDocument.ParseAsync(context.Response.Body);
        var code = doc.RootElement.TryGetProperty("code", out var c) ? c.GetString() : null;
        return (context.Response.StatusCode, code);
    }

    [Fact]
    public async Task ExceptionHandler_UniqueViolation_409WithDuplicateValueCode_R38()
    {
        var (status, code) = await HandleAsync(new DbUpdateException("x", Pg("23505")));
        Assert.Equal(409, status);
        Assert.Equal("DuplicateValue", code);
    }

    [Fact]
    public async Task ExceptionHandler_Concurrency_409WithConcurrencyConflictCode_R38()
    {
        var (status, code) = await HandleAsync(new DbUpdateConcurrencyException("x"));
        Assert.Equal(409, status);
        Assert.Equal("ConcurrencyConflict", code);
    }

    [Fact]
    public async Task ExceptionHandler_DeleteTimeForeignKey_409WithRecordInUseCode_R38()
    {
        var (status, code) = await HandleAsync(new DbUpdateException("x", Pg("23503")));
        Assert.Equal(409, status);
        Assert.Equal("RecordInUse", code);
    }

    [Fact]
    public async Task ExceptionHandler_InsertTimeForeignKey_Is500_R38()
    {
        var s = await SeedAsync();
        var entry = s.Db.Entry(new Partner { Id = Guid.NewGuid(), CompanyId = s.CompanyId, Name = "p" });
        entry.State = EntityState.Added;
        var (status, code) = await HandleAsync(new DbUpdateException("x", Pg("23503"), new[] { entry.GetInfrastructure() }));
        Assert.Equal(500, status);
        Assert.Null(code);
    }

    [Theory]
    [InlineData("23502")]
    [InlineData("23514")]
    public async Task ExceptionHandler_NotNullAndCheckViolations_Are500_R38(string sqlState)
    {
        var (status, _) = await HandleAsync(new DbUpdateException("x", Pg(sqlState)));
        Assert.Equal(500, status);
    }

    [Theory]
    [InlineData("22001")]
    [InlineData("22003")]
    [InlineData("22007")]
    [InlineData("22008")]
    public async Task ExceptionHandler_OverflowAndTooLong_Are400_R38(string sqlState)
    {
        var (status, _) = await HandleAsync(new DbUpdateException("x", Pg(sqlState)));
        Assert.Equal(400, status);
    }


    private sealed class TestEnv : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Production";
        public string ApplicationName { get; set; } = "Test";
        public string ContentRootPath { get; set; } = "";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }
}
