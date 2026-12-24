using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging.Abstractions;
using Shoko.Abstractions.Config;
using Shoko.Abstractions.Config.Services;
using Shoko.Abstractions.Metadata.Image;
using Shoko.Abstractions.Metadata.Image.Options;
using Shoko.Abstractions.Metadata.Services;
using Shoko.Abstractions.Metadata.Shoko;

namespace Shoko.SeasonPosters.Tests;

public sealed class LogoServiceTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory().FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APassLeavesEveryLogoItSetInTheStateFile(bool stopsHalfway)
    {
        var path = Path.Combine(_directory, "state.json");
        var store = new StateStore(path);
        store.Update(_ => (true, true));
        var before = await File.ReadAllTextAsync(path);
        var set = 0;
        var logos = Enumerable.Range(1, 4).ToDictionary(id => id, id => Fake.Of<IImage>((method, _) => method switch
        {
            "get_ID" => new Guid(id, 0, 0, new byte[8]),
            "get_LanguageCode" => "en",
            "get_IsAvailable" => true,
            _ => null,
        }));
        var series = logos.Select(pair => Fake.Of<IShokoSeries>((method, arguments) => method switch
        {
            "get_LocalID" => pair.Key,
            "GetImages" => ((ImageFilteringOptions)arguments[0]!).IsPreferred == true ? Array.Empty<IImage>() : [pair.Value],
            _ => null,
        })).ToArray();
        var images = Fake.Of<IImageManager>((method, arguments) =>
        {
            if (method == "GetImageByID")
                return logos.Values.Single(logo => logo.ID == (Guid)arguments[0]!);

            // The logos set so far are kept beside the state file, which is not written for each of them.
            Assert.Equal(before, File.ReadAllText(path));
            return ++set == 3 && stopsHalfway ? throw new OperationCanceledException() : null;
        });
        var information = (ConfigurationInfo)RuntimeHelpers.GetUninitializedObject(typeof(ConfigurationInfo));
        var configuration = Fake.Of<IConfigurationService>((method, _) => method switch
        {
            "GetConfigurationInfo" => information,
            "Load" => new SeasonPostersConfiguration { LogoLanguages = "en" },
            _ => null,
        });
        var service = new LogoService(
            Fake.Of<IMetadataService>((_, _) => series),
            images,
            store,
            new ConfigurationProvider<SeasonPostersConfiguration>(configuration),
            NullLogger<LogoService>.Instance);

        var pass = service.ApplyAsync(CancellationToken.None);
        if (stopsHalfway)
            await Assert.ThrowsAsync<OperationCanceledException>(() => pass);
        else
            Assert.Equal(4, (await pass).Changed);

        Assert.Equal([path], Directory.GetFiles(_directory));
        Assert.Equal(stopsHalfway ? [1, 2] : [1, 2, 3, 4], new StateStore(path).Read(state => state.AssignedLogos.Keys.Order().ToArray()));
    }

    /// <summary>Answers an interface's members by name.</summary>
    public class Fake : DispatchProxy
    {
        private Func<string, object?[], object?> _answer = null!;

        internal static T Of<T>(Func<string, object?[], object?> answer)
            where T : class
        {
            var proxy = Create<T, Fake>();
            ((Fake)(object)proxy)._answer = answer;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => _answer(targetMethod!.Name, args ?? []);
    }
}
