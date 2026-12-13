using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;
using Pako.Api.Contracts;
using Pako.Infrastructure;

namespace Pako.Api.Auth;

[AttributeUsage(AttributeTargets.Class)]
public sealed class HomeScopeAttribute : ActionFilterAttribute
{
    public override async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var claim = context.HttpContext.User.FindFirst(HomeTokenAuthenticationHandler.HomeIdClaim)?.Value;
        if (claim is null || !Guid.TryParse(claim, out var homeId))
        {
            await next();
            return;
        }

        var homes = new List<Guid>();
        var epochs = new List<Guid>();
        foreach (var argument in context.ActionArguments.Values)
        {
            switch (argument)
            {
                case SyncEventsRequest events:
                    homes.Add(events.HomeId);
                    epochs.Add(events.EpochId);
                    break;
                case OpenEpochRequest open:
                    epochs.Add(open.EpochId);
                    if (open.PreviousEpochId is { } previous) epochs.Add(previous);
                    break;
            }
        }

        var foreign = homes.Any(h => h != homeId);
        if (!foreign && epochs.Count > 0)
        {
            var db = context.HttpContext.RequestServices.GetRequiredService<PakoDbContext>();
            foreign = await db.SyncHomeEpochs.AnyAsync(e => epochs.Contains(e.EpochId) && e.HomeId != homeId);
        }

        if (foreign)
        {
            context.Result = new ForbidResult(HomeTokenAuthenticationHandler.SchemeName);
            return;
        }

        await next();
    }
}
