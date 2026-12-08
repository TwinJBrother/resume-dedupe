using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.ResumeDedupe;

public sealed class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost host)
    {
        // A single (singleton) instance, marked reusable so MVC caches it per action instead of building the
        // filter pipeline again on every request to every endpoint (AddService<T>() is not reusable).
        services.AddSingleton<ResumeDedupeFilter>();
        services.Configure<MvcOptions>(options =>
            options.Filters.Add(new ServiceFilterAttribute(typeof(ResumeDedupeFilter)) { IsReusable = true }));
    }
}
