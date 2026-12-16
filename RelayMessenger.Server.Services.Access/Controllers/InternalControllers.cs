using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;

namespace RelayMessenger.Server.Services.Access.Controllers;

/// <summary>MVC only finds public controllers; this module's are internal (its services are too), so this adds them.</summary>
internal sealed class InternalControllers : IApplicationFeatureProvider<ControllerFeature>
{
    public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
    {
        foreach (var part in parts.OfType<AssemblyPart>().Where(p => p.Assembly == typeof(InternalControllers).Assembly))
            foreach (var type in part.Types.Where(t => t is { IsClass: true, IsAbstract: false, IsPublic: false, IsNested: false, IsGenericType: false }
                         && typeof(ControllerBase).IsAssignableFrom(t) && t.Name.EndsWith("Controller", StringComparison.Ordinal)))
                if (!feature.Controllers.Contains(type)) feature.Controllers.Add(type); // the same assembly may be a part twice (MVC adds referenced ones itself)
    }
}
