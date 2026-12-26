using System.Reflection;
using Jellyfin.Plugin.Shared.Guide;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.LiveTv;
using Xunit;

namespace Jellyfin.LiveTv.Shared.Tests;

public class OwnTunerTests
{
    private const string Pluto = "http://127.0.0.1:8096/PlutoTV/playlist.m3u?key=a";
    private const string Plex = "http://127.0.0.1:8096/PlexTV/playlist.m3u?key=b";

    [Fact]
    public void A_channel_belongs_only_to_the_tuner_it_came_from()
    {
        var config = Settings.With(Pluto, Plex);
        var pluto = OwnTuner.Find(config, "/PlutoTV/playlist.m3u");
        var plex = OwnTuner.Find(config, "/PlexTV/playlist.m3u");
        var onPlex = Id(Plex, "http://127.0.0.1:8096/PlexTV/live/x.ts");

        Assert.True(plex.Has(onPlex));
        Assert.False(pluto.Has(onPlex));
        Assert.True(pluto.Has(Id(Pluto, "http://127.0.0.1:8096/PlutoTV/live/x.ts")));
    }

    [Fact]
    public void Nothing_belongs_to_a_tuner_that_is_not_there()
    {
        var none = OwnTuner.Find(Settings.With(Plex), "/PlutoTV/playlist.m3u");
        Assert.False(none.Exists);
        Assert.False(none.Has(Id(Plex, "x")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("hdhr_101")]
    public void Other_ids_are_not_ours(string? id) =>
        Assert.False(OwnTuner.Find(Settings.With(Pluto), "/PlutoTV/playlist.m3u").Has(id));

    // The MD5 of the UTF-16 text, read as a Guid: how Jellyfin makes these ids.
    private static string Id(string tuner, string stream) => "m3u_" + Md5(tuner) + Md5(stream);

    private static string Md5(string text) =>
        new Guid(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.Unicode.GetBytes(text))).ToString("N");

    public class Settings : DispatchProxy
    {
        private LiveTvOptions _options = new();

        public static IConfigurationManager With(params string[] tuners)
        {
            var config = Create<IConfigurationManager, Settings>();
            ((Settings)(object)config)._options = new LiveTvOptions { TunerHosts = tuners.Select(u => new TunerHostInfo { Url = u, Type = "m3u" }).ToArray() };
            return config;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.Name == "GetConfiguration" ? _options : throw new NotSupportedException(targetMethod?.Name);
    }
}
