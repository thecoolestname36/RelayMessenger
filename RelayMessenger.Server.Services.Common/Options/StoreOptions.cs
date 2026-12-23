using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace RelayMessenger.Server.Services.Common.Options;

/// <summary>
/// The <c>Store</c> configuration section: the optional store process (docs/store-plan.md) that keeps in memory what must
/// outlive a restart of this host: all stored history. This host keeps none itself, so there is no history without a store.
/// </summary>
public sealed class StoreOptions
{
    public const string Section = "Store";

    /// <summary>Its address on the LAN, e.g. <c>http://192.168.1.13:5200</c>. Empty: there is no store.</summary>
    public string Url { get; set; } = "";

    /// <summary>The shared secret (the same <c>Store:Key</c> as in the store's settings). Empty when the store asks for none.</summary>
    public string Key { get; set; } = "";
}

public static class StoreOptionsExtensions
{
    /// <summary>Binds and validates <see cref="StoreOptions"/>; each module that uses the store calls it.</summary>
    public static IServiceCollection AddStoreOptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<StoreOptions>().Bind(configuration.GetSection(StoreOptions.Section)).ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<StoreOptions>, StoreOptionsValidator>());
        return services;
    }
}

/// <summary>Start-up validation of the <c>Store</c> section.</summary>
internal sealed class StoreOptionsValidator : IValidateOptions<StoreOptions>
{
    public ValidateOptionsResult Validate(string? name, StoreOptions options)
    {
        var errors = new List<string>();
        if (options.Url.Length > 0 && !(Uri.TryCreate(options.Url, UriKind.Absolute, out var url) && (url.Scheme is "http" or "https") && url.PathAndQuery == "/"))
            errors.Add("Store:Url must be http(s)://host:port, or empty for no store.");
        if (options.Key.Any(c => c is <= ' ' or > '~')) errors.Add("Store:Key must be printable ASCII without spaces.");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
