using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Shoko.Abstractions.Plugin;
using Shoko.Abstractions.Plugin.Models;
using Shoko.SeasonPosters.Background;
using Shoko.SeasonPosters.Imaging;
using Shoko.SeasonPosters.Jellyfin;
using Shoko.SeasonPosters.Library;

namespace Shoko.SeasonPosters;

/// <summary>The build generates the rest of this class (ID, name and description) from the project file.</summary>
public partial class Plugin : IPlugin<SeasonPostersConfiguration>, IPluginServiceRegistration
{
    public const string Namespace = "season-posters";

    public IReadOnlyList<PluginPage> GetPages()
        => [new PluginPage { Name = "Poster review", Url = $"/plugin/{Namespace}/" }];

    public static void RegisterServices(IServiceCollection serviceCollection, IApplicationPaths applicationPaths)
    {
        serviceCollection.AddHttpClient<JellyfinClient>();
        serviceCollection.AddHttpClient(FingerprintService.HttpClientName, client =>
            {
                client.Timeout = TimeSpan.FromSeconds(30);

                // HTTP/2 carries many downloads on one connection. A server or proxy without it gets HTTP/1.1.
                client.DefaultRequestVersion = HttpVersion.Version20;
                client.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { MaxConnectionsPerServer = FingerprintService.Parallelism });
        serviceCollection.AddSingleton<StateStore>();
        serviceCollection.AddSingleton<FingerprintService>();
        serviceCollection.AddSingleton<ShokoLibrary>();
        serviceCollection.AddSingleton<JellyfinShowPosters>();
        serviceCollection.AddSingleton<PosterService>();
        serviceCollection.AddSingleton<LogoService>();
        serviceCollection.AddSingleton<ChangeWatcher>();
        serviceCollection.AddHostedService(provider => provider.GetRequiredService<ChangeWatcher>());
    }
}
