using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using RelayMessenger.Server.Services.Common.Options;

namespace RelayMessenger.Server.Services.Common.Storage;

/// <summary>Where a module's state file is: in <c>Services:StateDirectory</c>, relative to the content root.</summary>
public static class StateFiles
{
    public static string PathOf(IServiceProvider services, string file)
    {
        ArgumentNullException.ThrowIfNull(services);
        return Path.GetFullPath(Path.Combine(services.GetRequiredService<IHostEnvironment>().ContentRootPath,
            services.GetRequiredService<IOptions<ServicesOptions>>().Value.StateDirectory, file));
    }
}
