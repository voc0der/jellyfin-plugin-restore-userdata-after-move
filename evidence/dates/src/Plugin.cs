using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.DateProbe;

public class ProbeConfig : BasePluginConfiguration
{
}

public class ProbePlugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
    : BasePlugin<ProbeConfig>(applicationPaths, xmlSerializer)
{
    public override string Name => "Date Probe";

    public override Guid Id => new("5d1c0c5e-0f0e-4a53-9d3e-6a1c7b1f2d44");
}

public class ProbeRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
        => serviceCollection.AddSingleton<Recorder>();
}
