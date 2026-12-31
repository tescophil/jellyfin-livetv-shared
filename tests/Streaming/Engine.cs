using System;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.LiveTv.Shared.Tests.Streaming;

/// <summary>Sets up the engine for the tests, with a made-up service and without a Jellyfin server.</summary>
internal static class Engine
{
    public const string Name = "TestTV";
    public const string UserAgent = "TestAgent/1.0";

    public static StreamSource Source { get; } = new()
    {
        Name = Name,
        UserAgent = () => UserAgent,
        CaptureFolder = "test-capture",
        Sanitize = m => m,
        PrepareRequest = r => r.Headers.TryAddWithoutValidation("X-Extra", "yes")
    };

    public static HlsFeeder Feeder(HttpClient http, string label) => new(http, Source, NullLogger.Instance, label);

    public static KeepAliveOutput KeepAlive(Stream output, string label, TimeSpan idle) =>
        new(output, Source, NullLogger.Instance, label, CancellationToken.None, idle);

    public static Runner Remuxer(string ffmpeg, IHttpClientFactory web) => new(new StreamRemuxer(
        Fake<IMediaEncoder>(m => m.Name == "get_EncoderPath" ? ffmpeg : null),
        web,
        Fake<IApplicationPaths>(_ => null),
        Fake<IConfigurationManager>(m => m.Name == "GetConfiguration" ? new EncodingOptions() : null),
        Source,
        NullLogger<StreamRemuxer>.Instance));

    public static Task<(bool Ok, string? Error)> CheckAsync(FakeWeb web, string url, bool finishedFails, bool decode, StringBuilder? trace, Jellyfin.Plugin.Shared.Subtitles.SubtitleScan? subtitles = null) =>
        new HealthChecker(web, Fake<IMediaEncoder>(m => m.Name == "get_EncoderPath" ? FfmpegFactAttribute.Path : null), Source, NullLogger<HealthChecker>.Instance)
            .CheckAsync(url, finishedFails, decode, CancellationToken.None, trace, subtitles);

    internal static T Fake<T>(Func<MethodInfo, object?> answer)
        where T : class
    {
        var proxy = DispatchProxy.Create<T, Proxy>();
        ((Proxy)(object)proxy).Answer = answer;
        return proxy;
    }

    public sealed record Runner(StreamRemuxer Remuxer)
    {
        public Task Run(Func<bool, CancellationToken, Task<string>> getUrl, Stream output, byte[]? logo, ChannelOpening? opening, CancellationToken ct) =>
            Remuxer.CopyToAsync(getUrl, output, "Test", ct, opening: opening, logo: () => logo);

        public Task Run(Func<bool, CancellationToken, Task<string>> getUrl, Stream output, CancellationToken ct) =>
            Remuxer.CopyToAsync(getUrl, output, "Test", ct);

        public Task Run(Func<bool, CancellationToken, Task<string>> getUrl, Stream output, ChannelOpening opening, CancellationToken ct) =>
            Remuxer.CopyToAsync(getUrl, output, "Test", ct, opening: opening);
    }

    public class Proxy : DispatchProxy
    {
        public Func<MethodInfo, object?> Answer { get; set; } = _ => null;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Answer(targetMethod!);
    }
}
