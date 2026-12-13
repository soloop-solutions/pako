using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Npgsql;
using Pako.Infrastructure;

namespace Pako.Api.Middleware;

public class GlobalExceptionHandler : IExceptionHandler
{
    private readonly ILogger<GlobalExceptionHandler> _logger;
    private readonly IHostEnvironment _environment;
    private readonly IStringLocalizer<ErrorMessages> _localizer;

    public GlobalExceptionHandler(ILogger<GlobalExceptionHandler> logger, IHostEnvironment environment, IStringLocalizer<ErrorMessages> localizer)
    {
        _logger = logger;
        _environment = environment;
        _localizer = localizer;
    }

    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        // CFA-002: optimistic concurrency conflict — another user modified this record.
        if (exception is DbUpdateConcurrencyException)
        {
            _logger.LogWarning(exception, "Concurrency conflict on {Method} {Path}",
                httpContext.Request.Method, httpContext.Request.Path);

            var conflict = new ProblemDetails
            {
                Status = StatusCodes.Status409Conflict,
                Title = _localizer["ConcurrencyConflict"].Value,
                Instance = httpContext.Request.Path
            };
            conflict.Extensions["code"] = "ConcurrencyConflict";

            httpContext.Response.StatusCode = StatusCodes.Status409Conflict;
            httpContext.Response.ContentType = "application/problem+json";
            await httpContext.Response.WriteAsJsonAsync(conflict, cancellationToken);

            return true;
        }

        if (ClientError(exception) is { } client)
        {
            _logger.LogError(exception, "Rejected {Method} {Path}", httpContext.Request.Method, httpContext.Request.Path);
            var rejected = new ProblemDetails
            {
                Status = client.Status,
                Title = client.Message,
                Instance = httpContext.Request.Path
            };
            if (client.Code is not null)
            {
                rejected.Extensions["code"] = client.Code;
            }
            httpContext.Response.StatusCode = client.Status;
            httpContext.Response.ContentType = "application/problem+json";
            await httpContext.Response.WriteAsJsonAsync(rejected, cancellationToken);
            return true;
        }

        _logger.LogError(exception, "Unhandled exception handling {Method} {Path}",
            httpContext.Request.Method, httpContext.Request.Path);

        var problem = new ProblemDetails
        {
            Status = StatusCodes.Status500InternalServerError,
            Title = _localizer["UnexpectedError"].Value,
            Detail = _environment.IsDevelopment()
                ? exception.Message
                : _localizer["TryAgainOrContactSupport"].Value,
            Instance = httpContext.Request.Path
        };

        httpContext.Response.StatusCode = StatusCodes.Status500InternalServerError;
        httpContext.Response.ContentType = "application/problem+json";
        await httpContext.Response.WriteAsJsonAsync(problem, cancellationToken);

        return true;
    }

    private (int Status, string Message, string? Code)? ClientError(Exception exception)
    {
        if (exception is FieldTooLongException tooLong)
        {
            return (StatusCodes.Status400BadRequest, string.Format(_localizer["FieldTooLong"].Value, tooLong.Field, tooLong.MaxLength), null);
        }

        if (exception is DateOutOfRangeException)
        {
            return (StatusCodes.Status400BadRequest, _localizer["DateNotValid"].Value, null);
        }

        if (exception is Pako.Infrastructure.Sync.HomeGuardException)
        {
            return (StatusCodes.Status409Conflict, _localizer["WarehouseHomedElsewhere"].Value, "WarehouseHomedElsewhere");
        }

        for (var inner = exception; inner is not null; inner = inner.InnerException)
        {
            if (inner is not PostgresException pg) continue;
            return pg.SqlState switch
            {
                PostgresErrorCodes.StringDataRightTruncation => (StatusCodes.Status400BadRequest, _localizer["ValueTooLong"].Value, null),
                PostgresErrorCodes.NumericValueOutOfRange or PostgresErrorCodes.DatetimeFieldOverflow
                    or PostgresErrorCodes.InvalidDatetimeFormat => (StatusCodes.Status400BadRequest, _localizer["ValueOutOfRange"].Value, null),
                PostgresErrorCodes.UniqueViolation => (StatusCodes.Status409Conflict, _localizer["DuplicateValue"].Value, "DuplicateValue"),
                PostgresErrorCodes.ForeignKeyViolation when IsDeleteTime(exception) => (StatusCodes.Status409Conflict, _localizer["RecordInUse"].Value, "RecordInUse"),
                _ => null
            };
        }

        return null;
    }

    private static bool IsDeleteTime(Exception exception)
    {
        if (exception is not DbUpdateException update) return true;
        return update.Entries.Count == 0 || update.Entries.Any(e => e.State == EntityState.Deleted);
    }
}
