using Jellyfin.Plugin.UserDataRestore.Core.Dates;
using Jellyfin.Plugin.UserDataRestore.Dates;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.UserDataRestore;

/// <summary>
/// Registers what the metadata providers share. Jellyfin finds the providers and
/// the post-scan task by itself.
/// </summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton(new DateKeeper(
            TimeProvider.System,
            OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase));
        serviceCollection.AddSingleton<DateAddedEvents>();
        serviceCollection.AddHostedService(services => services.GetRequiredService<DateAddedEvents>());
    }
}
