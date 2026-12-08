using Sef.Core.Signing;
using Sef.Core.Store;

namespace Sef.Local;

public sealed class ClockAuditMiddleware(RequestDelegate next, ClockGuard clock, IServiceScopeFactory scopes, ILogger<ClockAuditMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
        }
        finally
        {
            if (clock.HasRefusals) await WriteRefusalsAsync();
        }
    }

    private async Task WriteRefusalsAsync()
    {
        try
        {
            using var scope = scopes.CreateScope();
            await clock.WriteRefusalsAsync(scope.ServiceProvider.GetRequiredService<SefStoreContext>(), CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The clock refusal audit could not be written; it will be retried on the next request.");
        }
    }
}
