using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using CameoIFV.Core.Config;
using CameoIFV.Core.Github;
using CameoIFV.Core.Install;
using CameoIFV.Core.Model;
using CameoIFV.Core.Storage;
using CameoIFV.Core.Update;
using Xunit;

namespace CameoIFV.Core.Tests;

public class ReleaseChannelTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"ifv-channel-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private const string Listing = """
        [
          {"tag_name":"beta-20261226","published_at":"2026-12-26T00:00:00Z","prerelease":true,"draft":false,"assets":[
            {"id":1,"name":"CameoMod-beta-20261226-x64-winportable-beta.zip","size":10,"digest":"sha256:ab","browser_download_url":"https://example/b.zip"}]},
          {"tag_name":"playtest-20261224","published_at":"2026-12-24T00:00:00Z","prerelease":true,"draft":false,"assets":[
            {"id":2,"name":"CameoMod-playtest-20261224-x64-winportable.zip","size":10,"browser_download_url":"https://example/p.zip"}]},
          {"tag_name":"playtest-20260709","published_at":"2026-07-09T00:00:00Z","prerelease":false,"draft":false,"assets":[
            {"id":3,"name":"CameoMod-playtest-20260709-x64-winportable.zip","size":10,"browser_download_url":"https://example/s.zip"}]}
        ]
        """;

    private sealed class Canned : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Listing) });
    }

    private static ModDefinition ShippedCameo()
    {
        var dir = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(dir, "config", "catalog.default.json")))
            dir = Path.GetDirectoryName(dir)!;
        return CatalogLoader.Load(Path.Combine(dir, "config", "catalog.default.json")).Mods.Single(m => m.Id == "cameo");
    }

    private async Task<IReadOnlyList<ResolvedRelease>> List(ReleaseChannel channel)
    {
        var provider = new GitHubReleaseProvider(new HttpClient(new Canned()), new ETagStore(Path.Combine(_root, "etags.json")));
        var source = ShippedCameo().Sources.Single(s => s.Channel == channel);
        return await provider.ListAsync(source, "windows", default);
    }

    [Fact]
    public void Cameo_OffersStableFirst_ThenBeta()
        => Assert.Equal(new[] { ReleaseChannel.Stable, ReleaseChannel.Beta }, ShippedCameo().Sources.Select(s => s.Channel));

    [Fact]
    public async Task Stable_ListsNoPrereleases()
        => Assert.Equal("playtest-20260709", Assert.Single(await List(ReleaseChannel.Stable)).TagName);

    [Fact]
    public async Task Beta_ListsOnlyBetaBuilds_WithTheirChecksum()
    {
        var release = Assert.Single(await List(ReleaseChannel.Beta));
        Assert.Equal("beta-20261226", release.TagName);
        Assert.Equal("sha256:ab", release.AssetDigest);
    }

    private sealed class ZipUpdater(byte[] zip) : IUpdater, IUpdaterFactory
    {
        public UpdateMode Mode => UpdateMode.FullDownload;
        public IUpdater ForPlan(UpdatePlan plan) => this;
        public Task UpdateAsync(UpdatePlan plan, IProgress<UpdateProgress>? progress, CancellationToken cancellationToken)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(plan.OutputZipPath)!);
            return File.WriteAllBytesAsync(plan.OutputZipPath, zip, cancellationToken);
        }
    }

    private static byte[] Zip()
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var w = new StreamWriter(archive.CreateEntry("CameoMod.exe").Open());
            w.Write("MZ");
        }
        return ms.ToArray();
    }

    private static ResolvedRelease Release(string tag, ReleaseChannel channel, string? digest = null) => new()
    {
        Channel = channel,
        TagName = tag,
        DisplayName = tag,
        PublishedAt = DateTimeOffset.UtcNow,
        Prerelease = channel == ReleaseChannel.Beta,
        AssetUrl = new Uri("https://example/zip"),
        AssetName = tag + ".zip",
        AssetSize = 0,
        AssetDigest = digest,
        AssetId = 1,
        AssetUpdatedAt = DateTimeOffset.UtcNow,
    };

    private static readonly ModDefinition Mod = new() { Id = "cameo", DisplayName = "Cameo", LaunchExecutable = "CameoMod.exe" };

    private (InstallOrchestrator, InstanceManager, LauncherPaths) Services()
    {
        var paths = new LauncherPaths(_root);
        return (new InstallOrchestrator(paths, new UpdatePlanner(paths), new ZipUpdater(Zip())), new InstanceManager(paths), paths);
    }

    [Fact]
    public async Task UpdateInPlace_KeepsStableAndBetaApart()
    {
        var (orchestrator, manager, _) = Services();

        await orchestrator.InstallAsync(Mod, Release("playtest-1", ReleaseChannel.Stable), null, default, singleInstance: true);
        await orchestrator.InstallAsync(Mod, Release("beta-1", ReleaseChannel.Beta), null, default, singleInstance: true);
        await orchestrator.InstallAsync(Mod, Release("playtest-2", ReleaseChannel.Stable), null, default, singleInstance: true);
        await orchestrator.InstallAsync(Mod, Release("beta-2", ReleaseChannel.Beta), null, default, singleInstance: true);

        Assert.Equal(
            new[] { "Beta (beta-2)", "Main (playtest-2)" },
            manager.ListInstalled(Mod).Select(i => i.DisplayVersion).Order());
    }

    [Fact]
    public async Task TogglingUpdateInPlace_RenamesEachChannelOnItsOwn()
    {
        var (orchestrator, manager, _) = Services();
        await orchestrator.InstallAsync(Mod, Release("playtest-1", ReleaseChannel.Stable), null, default);
        await orchestrator.InstallAsync(Mod, Release("beta-1", ReleaseChannel.Beta), null, default);

        manager.PromoteToSingleInstance(Mod);
        Assert.Equal(new[] { "beta", "main" }, manager.ListInstalled(Mod).Select(i => i.Tag).Order());

        manager.DemoteFromSingleInstance(Mod);
        Assert.Equal(new[] { "beta-1", "playtest-1" }, manager.ListInstalled(Mod).Select(i => i.Tag).Order());
    }

    [Fact]
    public async Task ChecksumMismatch_InstallsNothing()
    {
        var (orchestrator, manager, _) = Services();

        await Assert.ThrowsAsync<InvalidDataException>(() => orchestrator.InstallAsync(
            Mod, Release("beta-1", ReleaseChannel.Beta, "sha256:" + new string('0', 64)), null, default));

        Assert.Empty(manager.ListInstalled(Mod));
    }

    [Fact]
    public async Task ChecksumMatch_Installs()
    {
        var (orchestrator, manager, _) = Services();
        var digest = "sha256:" + Convert.ToHexString(SHA256.HashData(Zip())).ToLowerInvariant();

        await orchestrator.InstallAsync(Mod, Release("beta-1", ReleaseChannel.Beta, digest), null, default);

        Assert.Single(manager.ListInstalled(Mod));
    }

    [Fact]
    public void FirstBetaDownload_PatchesFromTheStableZip()
    {
        var paths = new LauncherPaths(_root);
        var stable = paths.SeedZip("cameo", ReleaseChannel.Stable);
        Directory.CreateDirectory(Path.GetDirectoryName(stable)!);
        File.WriteAllText(stable, "seed");

        var plan = new UpdatePlanner(paths).PlanFor("cameo", Release("beta-1", ReleaseChannel.Beta));

        Assert.Equal(stable, plan.SeedZipPath);
    }

    [Fact]
    public void BetaData_IsACopyOfStable_AndStaysSeparate()
    {
        var paths = new LauncherPaths(_root);
        var stable = paths.SupportDir("cameo");
        Directory.CreateDirectory(stable);
        File.WriteAllText(Path.Combine(stable, "settings.yaml"), "stable");

        var beta = InstanceManager.PrepareSupportDir(paths, "cameo", "cameo", ReleaseChannel.Beta,
            sharedSupportDir: Path.Combine(_root, "none"));

        Assert.NotEqual(stable, beta);
        Assert.Equal("stable", File.ReadAllText(Path.Combine(beta, "settings.yaml")));

        File.WriteAllText(Path.Combine(beta, "settings.yaml"), "beta");
        Assert.Equal("stable", File.ReadAllText(Path.Combine(stable, "settings.yaml")));
    }
}
