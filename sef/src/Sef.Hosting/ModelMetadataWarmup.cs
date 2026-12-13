using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.ModelBinding.Validation;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Sef.Hosting;

internal sealed class ModelMetadataWarmup : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        Warm(app.ApplicationServices);
        next(app);
    };

    private static void Warm(IServiceProvider services)
    {
        var provider = services.GetRequiredService<IModelMetadataProvider>();
        var validator = services.GetRequiredService<IObjectModelValidator>();
        var roots = services.GetRequiredService<IActionDescriptorCollectionProvider>().ActionDescriptors.Items
            .SelectMany(a => a.Parameters)
            .Select(p => p.ParameterType);
        var seen = new HashSet<Type>();
        var pending = new Stack<Type>(roots);
        while (pending.Count > 0)
        {
            var type = pending.Pop();
            if (!seen.Add(type)) continue;
            var metadata = provider.GetMetadataForType(type);
            if (metadata.ElementMetadata is { } element) pending.Push(element.ModelType);
            if (!metadata.IsComplexType || metadata.IsCollectionType) continue;
            foreach (var property in metadata.Properties) pending.Push(property.ModelType);
            if (metadata.BoundConstructor is null || type.IsAbstract) continue;
            var context = new ActionContext(new DefaultHttpContext { RequestServices = services }, new RouteData(), new ActionDescriptor());
            validator.Validate(context, null, string.Empty, RuntimeHelpers.GetUninitializedObject(type));
        }
    }
}
