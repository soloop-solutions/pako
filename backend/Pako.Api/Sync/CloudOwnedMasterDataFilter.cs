using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Localization;
using Pako.Api.Controllers;

namespace Pako.Api.Sync;

public sealed class CloudOwnedMasterDataFilter(IStringLocalizer<ErrorMessages> localizer, SyncOptions options) : IAsyncResourceFilter
{
    public const string Code = "MasterDataOwnedByCloud";

    private static readonly HashSet<Type> OwnedControllers = [typeof(ItemsController), typeof(ItemVariantsController), typeof(TaxesController)];

    private static readonly HashSet<string> OwnedRoutes = ["CreatePriceList", "UpdatePriceList", "CreateWarehouse", "UpdateWarehouse"];

    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        if (!Owned(context) || !LinkedCompany(context))
        {
            await next();
            return;
        }

        var problem = new ProblemDetails
        {
            Status = StatusCodes.Status409Conflict,
            Title = localizer[Code].Value,
            Instance = context.HttpContext.Request.Path
        };
        problem.Extensions["code"] = Code;
        context.Result = new ObjectResult(problem)
        {
            StatusCode = StatusCodes.Status409Conflict,
            ContentTypes = { "application/problem+json" }
        };
    }

    private static bool Owned(ResourceExecutingContext context)
    {
        var method = context.HttpContext.Request.Method;
        if (HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method)) return false;
        if (context.ActionDescriptor is not ControllerActionDescriptor action) return false;
        return OwnedControllers.Contains(action.ControllerTypeInfo.AsType())
            || (action.AttributeRouteInfo?.Name is { } name && OwnedRoutes.Contains(name) && IsInventoryOrPriceLists(action));
    }

    private bool LinkedCompany(ResourceExecutingContext context) =>
        !Guid.TryParse(context.RouteData.Values["companyId"]?.ToString(), out var companyId) || companyId == options.LocalCompanyId;

    private static bool IsInventoryOrPriceLists(ControllerActionDescriptor action)
    {
        var type = action.ControllerTypeInfo.AsType();
        return type == typeof(InventoryController) || type == typeof(PriceListsController);
    }
}
