using System.Reflection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.DependencyInjection;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Common.Controllers;

/// <summary>
/// How a module's controllers are found. They are internal: MVC adds every assembly the host refers to and would serve the
/// public controllers in it, also those of a module that is switched off and registered none of the services they need.
/// </summary>
public static class ModuleControllers
{
    /// <summary>Serves the internal controllers of <paramref name="module"/>, with the <c>ServicesJson</c> shapes (nulls left out).</summary>
    public static IServiceCollection AddModuleControllers(this IServiceCollection services, Assembly module)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(module);
        services.AddControllers()
            .AddJsonOptions(o =>
            {
                var chain = o.JsonSerializerOptions.TypeInfoResolverChain;
                if (!chain.Contains(ServicesJsonContext.Default)) chain.Insert(0, ServicesJsonContext.Default);
                o.JsonSerializerOptions.DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull;
            })
            .ConfigureApplicationPartManager(manager =>
            {
                if (!manager.ApplicationParts.OfType<AssemblyPart>().Any(p => p.Assembly == module)) manager.ApplicationParts.Add(new AssemblyPart(module));
                manager.FeatureProviders.Add(new InternalControllers(module));
            });
        return services;
    }

    private sealed class InternalControllers(Assembly module) : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            foreach (var type in parts.OfType<AssemblyPart>().Where(p => p.Assembly == module).SelectMany(p => p.Types))
                if (type is { IsClass: true, IsAbstract: false, IsPublic: false, IsNested: false, IsGenericType: false }
                    && typeof(ControllerBase).IsAssignableFrom(type) && type.Name.EndsWith("Controller", StringComparison.Ordinal)
                    && !feature.Controllers.Contains(type)) // the same assembly may be a part twice (MVC adds referenced ones itself)
                    feature.Controllers.Add(type);
        }
    }
}
