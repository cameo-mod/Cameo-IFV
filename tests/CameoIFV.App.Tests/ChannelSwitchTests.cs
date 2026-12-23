using System.Text.Json;
using CameoIFV.App.Services;
using CameoIFV.App.ViewModels;
using CameoIFV.Core.Github;
using CameoIFV.Core.Model;

namespace CameoIFV.App.Tests;

/// <summary>The window's own logic: what Play and the folder buttons reach on each channel.</summary>
public class ChannelSwitchTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"ifv-window-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed class NoReleases : IReleaseProvider
    {
        public Task<IReadOnlyList<ResolvedRelease>> ListAsync(ReleaseSource source, string platform, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<ResolvedRelease>>(Array.Empty<ResolvedRelease>());
    }

    private void Install(string library, string folder, string tag, ReleaseChannel channel)
    {
        var dir = Path.Combine(library, "instances", "cameo", folder);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "CameoMod.exe"), "x");
        File.WriteAllText(Path.Combine(dir, ".cameo-ifv-install.json"), $"{{\"Tag\":\"{tag}\",\"Channel\":{(int)channel}}}");
    }

    [Fact]
    public void BetaStableBeta_PlayAndTheFolderButtons_FollowTheChannel()
    {
        var library = Path.Combine(_root, "library");
        var settings = Path.Combine(_root, "settings");
        Directory.CreateDirectory(settings);
        File.WriteAllText(Path.Combine(settings, "settings.json"),
            JsonSerializer.Serialize(new { LibraryRoot = library, SelectedModId = "cameo" }));
        Install(library, "main", "playtest-1", ReleaseChannel.Stable);
        Install(library, "beta", "beta-20261226", ReleaseChannel.Beta);

        var played = new List<string>();
        var opened = new List<string>();
        var window = new MainWindowViewModel(new LauncherServices(settings, new NoReleases(),
            openFolder: opened.Add, launch: (instance, _) => played.Add(instance.Tag),
            sharedSupportDir: Path.Combine(_root, "none")));

        void UseChannel(ReleaseChannel channel)
        {
            window.SelectedChannel = window.Channels.Single(c => c.Source.Channel == channel);
            window.PlayCommand.Execute(null);
            window.OpenDataFolderCommand.Execute(null);
        }

        UseChannel(ReleaseChannel.Beta);
        UseChannel(ReleaseChannel.Stable);
        UseChannel(ReleaseChannel.Beta);

        Assert.Equal(new[] { "beta", "main", "beta" }, played);
        Assert.Equal(new[] { "cameo-beta", "cameo", "cameo-beta" }, opened.Select(Path.GetFileName));
    }
}
