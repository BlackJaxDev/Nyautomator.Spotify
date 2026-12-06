using System;
using Microsoft.Extensions.DependencyInjection;
using Nyautomator.Module.Abstractions;
using Nyautomator.Runtime.Abstractions;
using Nyautomator.Spotify;
using NyautomatorUI.Server.Automation;

namespace Nyautomator.Modules.Spotify;

public sealed class SpotifyModule : INyautomatorModule
{
    private static readonly object Gate = new();
    private static Services? _services;

    public NyautomatorModuleDescriptor Descriptor { get; } = new(
        Id: SpotifyModuleApiHandler.ModuleIdValue,
        DisplayName: "Spotify",
        Description: "Spotify OAuth, Now Playing state, song request queuing, and playback control automation nodes.",
        Version: "0.1.0");

    public void ConfigureRuntime(NyautomatorModuleRuntimeContext context)
    {
        var services = GetOrCreateServices(context.Services);
        SpotifyAutomationHost.AddToQueue = services.Client.AddToQueueAsync;
        SpotifyAutomationHost.Pause = services.Client.PauseAsync;
        SpotifyAutomationHost.Resume = services.Client.ResumeAsync;
        SpotifyAutomationHost.SkipNext = services.Client.SkipNextAsync;
        SpotifyAutomationHost.GetNowPlaying = services.Client.GetCurrentTrackAsync;
        context.ApiHandlers.Register(new SpotifyModuleApiHandler(services.Credentials, services.Client));
    }

    internal static Services GetOrCreateServices(IServiceProvider provider)
    {
        lock (Gate)
        {
            if (_services is not null)
                return _services;

            var optionsProvider = provider.GetService<IModuleOptionsProvider>();
            var credentials = new SpotifyModuleCredentials(() =>
                optionsProvider?.Get(SpotifyModuleApiHandler.ModuleIdValue, SpotifyModuleOptions.CreateDefault())
                ?? SpotifyModuleOptions.CreateDefault());

            var client = new SpotifyApiClient(
                credentialsProvider: credentials.BuildSnapshot,
                persistToken: credentials.PersistRefreshedToken);

            _services = new Services(credentials, client);
            return _services;
        }
    }

    internal static void ResetForTests()
    {
        lock (Gate)
        {
            _services = null;
        }
        SpotifyAutomationHost.Reset();
    }

    internal sealed record Services(SpotifyModuleCredentials Credentials, SpotifyApiClient Client);
}
