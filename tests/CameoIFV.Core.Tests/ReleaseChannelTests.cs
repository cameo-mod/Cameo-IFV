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

    private sealed class Canned(string listing) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(listing) });
    }

    private static ModDefinition ShippedCameo()
    {
        var dir = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(dir, "config", "catalog.default.json")))
            dir = Path.GetDirectoryName(dir)!;
        return CatalogLoader.Load(Path.Combine(dir, "config", "catalog.default.json")).Mods.Single(m => m.Id == "cameo");
    }

    private async Task<IReadOnlyList<ResolvedRelease>> List(ReleaseChannel channel, string listing = Listing)
    {
        var provider = new GitHubReleaseProvider(new HttpClient(new Canned(listing)),
            new ETagStore(Path.Combine(_root, Guid.NewGuid().ToString("N") + ".json")));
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

    private static string Entry(string tag, string day, bool prerelease, string zipSuffix) => $$"""
        {"tag_name":"{{tag}}","published_at":"{{day}}T00:00:00Z","prerelease":{{(prerelease ? "true" : "false")}},"draft":false,"assets":[
          {"id":1,"name":"CameoMod-{{tag}}{{zipSuffix}}","size":10,"digest":"sha256:ab","browser_download_url":"https://example/{{tag}}.zip"},
          {"id":2,"name":"CameoMod-{{tag}}{{zipSuffix}}.zsync","size":10,"browser_download_url":"https://example/{{tag}}.zsync"}]}
        """;

    private const string Full = "-x64-winportable.zip";
    private const string Test = "-x64-winportable-beta.zip";

    /// <summary>A full release published after the beta, one before it, and a beta tag wrongly published as full.</summary>
    private static readonly string AfterTheBeta = "[" + string.Join(",",
        Entry("beta-20261227", "2026-12-27", prerelease: false, Full),
        Entry("playtest-20261226", "2026-12-26", prerelease: false, Full),
        Entry("beta-20261224", "2026-12-24", prerelease: true, Test),
        Entry("playtest-20260709", "2026-07-09", prerelease: false, Full)) + "]";

    [Fact]
    public async Task AFullReleaseAfterTheBeta_IsOfferedOnStable()
        => Assert.Equal(new[] { "playtest-20261226", "playtest-20260709" },
            (await List(ReleaseChannel.Stable, AfterTheBeta)).Select(r => r.TagName));

    [Fact]
    public async Task AFullReleaseAfterTheBeta_ReachesBetaPlayersToo_AsABetaInstall()
    {
        var releases = await List(ReleaseChannel.Beta, AfterTheBeta);

        Assert.Equal(new[] { "playtest-20261226", "beta-20261224" }, releases.Select(r => r.TagName));
        var full = releases[0];
        Assert.Equal(ReleaseChannel.Beta, full.Channel);
        Assert.Equal("CameoMod-playtest-20261226-x64-winportable.zip", full.AssetName);
        Assert.Equal("https://example/playtest-20261226.zsync", full.ZsyncUrl!.ToString());
        Assert.Equal("sha256:ab", full.AssetDigest);
    }

    [Fact]
    public async Task ASecondBetaOfTheDay_IsListed_AndComesFirst()
    {
        var listing = "[" + string.Join(",",
            Entry("beta-20261224-2", "2026-12-25", prerelease: true, Test),
            Entry("beta-20261224", "2026-12-24", prerelease: true, Test),
            Entry("beta-20261224-rc", "2026-12-23", prerelease: true, Test)) + "]";

        Assert.Equal(new[] { "beta-20261224-2", "beta-20261224" },
            (await List(ReleaseChannel.Beta, listing)).Select(r => r.TagName));
        Assert.Empty(await List(ReleaseChannel.Stable, listing));
    }

    [Fact]
    public async Task WithNoBetaAtAll_TheBetaTabStaysEmpty()
        => Assert.Empty(await List(ReleaseChannel.Beta, "[" + Entry("playtest-20261226", "2026-12-26", prerelease: false, Full) + "]"));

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
            var entry = archive.CreateEntry("CameoMod.exe");
            entry.LastWriteTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            using var w = new StreamWriter(entry.Open());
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
        // A beta installs only with a matching checksum; "none" leaves it out.
        AssetDigest = digest == "none" ? null
            : digest ?? (channel == ReleaseChannel.Beta ? GoodDigest : null),
        AssetId = 1,
        AssetUpdatedAt = DateTimeOffset.UtcNow,
    };

    private static readonly string GoodDigest = "sha256:" + Convert.ToHexString(SHA256.HashData(Zip())).ToLowerInvariant();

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
        Assert.Equal(new[] { "beta-1+beta", "playtest-1" }, manager.ListInstalled(Mod).Select(i => i.Tag).Order());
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

    [Theory]
    [InlineData("none")]
    [InlineData("sha256:")]
    [InlineData("sha256:0000000000000000000000000000000000000000000000000000000000000000")]
    public async Task ABetaWithAMissingOrWrongChecksum_IsRefused_AndTheOldInstallStays(string digest)
    {
        var (orchestrator, manager, _) = Services();
        await orchestrator.InstallAsync(Mod, Release("beta-20261201", ReleaseChannel.Beta), null, default, singleInstance: true);

        await Assert.ThrowsAsync<InvalidDataException>(() => orchestrator.InstallAsync(
            Mod, Release("beta-20261226", ReleaseChannel.Beta, digest), null, default, singleInstance: true));

        Assert.Equal("Beta (beta-20261201)", Assert.Single(manager.ListInstalled(Mod)).DisplayVersion);
    }

    [Fact]
    public async Task BetaStableBeta_SideBySide_EachTabSeesOnlyItsOwn()
    {
        var (orchestrator, manager, _) = Services();

        // "Update in place" off, and the same tag on both channels: the folders must still differ.
        await orchestrator.InstallAsync(Mod, Release("beta-20261226", ReleaseChannel.Beta), null, default);
        await orchestrator.InstallAsync(Mod, Release("beta-20261226", ReleaseChannel.Stable), null, default);
        await orchestrator.InstallAsync(Mod, Release("playtest-20261220", ReleaseChannel.Stable), null, default);
        await orchestrator.InstallAsync(Mod, Release("beta-20261228", ReleaseChannel.Beta), null, default);

        Assert.Equal(new[] { "beta-20261226+beta", "beta-20261228+beta" },
            manager.ListInstalled(Mod, ReleaseChannel.Beta).Select(i => i.Tag).Order());
        Assert.Equal(new[] { "beta-20261226", "playtest-20261220" },
            manager.ListInstalled(Mod, ReleaseChannel.Stable).Select(i => i.Tag).Order());
    }

    [Fact]
    public async Task AnInstall_NeverGoesIntoTheOtherChannelsFolder()
    {
        var (orchestrator, manager, _) = Services();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => orchestrator.InstallAsync(Mod, Release("x+beta", ReleaseChannel.Stable), null, default));

        Assert.Empty(manager.ListInstalled(Mod));
    }

    [Theory]
    [InlineData(null)]                 // the file is missing
    [InlineData("{ half a fi")]        // cut off
    [InlineData("{}")]                 // says nothing
    public async Task AnInstallWithNoReadableRecord_IsNeverStable_Replaced_OrDeleted(string? content)
    {
        var (orchestrator, manager, paths) = Services();
        await orchestrator.InstallAsync(Mod, Release("beta-1", ReleaseChannel.Beta), null, default, singleInstance: true);
        await orchestrator.InstallAsync(Mod, Release("playtest-1", ReleaseChannel.Stable), null, default);
        foreach (var folder in new[] { "beta", "playtest-1" })
        {
            var record = Path.Combine(paths.InstanceDir("cameo", folder), InstallOrchestrator.MetadataFileName);
            if (content is null) File.Delete(record);
            else File.WriteAllText(record, content);
        }

        // The beta folder stays beta by its name, so Stable neither shows nor overwrites it.
        Assert.DoesNotContain(manager.ListInstalled(Mod, ReleaseChannel.Stable), i => i.Tag == "beta");
        Assert.True(Assert.Single(manager.ListInstalled(Mod, ReleaseChannel.Beta)).IsUnverified);

        // A new stable install "in place" must not prune the unreadable one.
        await orchestrator.InstallAsync(Mod, Release("playtest-2", ReleaseChannel.Stable), null, default, singleInstance: true);
        Assert.True(Directory.Exists(paths.InstanceDir("cameo", "playtest-1")));

        // And nothing is installed over one.
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => orchestrator.InstallAsync(Mod, Release("beta-2", ReleaseChannel.Beta), null, default, singleInstance: true));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => orchestrator.InstallAsync(Mod, Release("playtest-1", ReleaseChannel.Stable), null, default));
    }

    [Fact]
    public async Task TheRecord_IsInPlaceWithTheFolder()
    {
        var (orchestrator, _, paths) = Services();

        var result = await orchestrator.InstallAsync(Mod, Release("beta-1", ReleaseChannel.Beta), null, default);

        var record = InstallRecord.Read(result.InstanceDir);
        Assert.Equal(("beta-1", ReleaseChannel.Beta), (record!.Tag, record.Channel));
        Assert.StartsWith(result.InstanceDir, record.ExecutablePath);
        Assert.Empty(Directory.GetDirectories(Path.Combine(paths.InstancesDir, "cameo"), "*.staging-*"));
    }

    [Theory]
    [InlineData("sha256:")]
    [InlineData("sha256:nothex")]
    [InlineData("md5:abc")]
    public async Task AStableReleaseWithABrokenChecksum_IsRefused(string digest)
    {
        var (orchestrator, manager, _) = Services();

        await Assert.ThrowsAsync<InvalidDataException>(
            () => orchestrator.InstallAsync(Mod, Release("playtest-1", ReleaseChannel.Stable, digest), null, default));

        Assert.Empty(manager.ListInstalled(Mod));
    }

    private sealed class Pages(params string[] pages) : HttpMessageHandler
    {
        public List<string> Asked { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            Asked.Add(url);
            var at = url.Contains("&page=") ? int.Parse(url[(url.IndexOf("&page=") + 6)..]) : 1;
            var body = at <= pages.Length ? pages[at - 1] : "[]";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    private static string Releases(params (string Tag, bool Prerelease)[] releases)
        => "[" + string.Join(",", releases.Select(r =>
        {
            var suffix = r.Tag.StartsWith("beta") ? "-beta" : "";
            var flag = r.Prerelease ? "true" : "false";
            return $$"""
                {"tag_name":"{{r.Tag}}","published_at":"2026-12-26T00:00:00Z","prerelease":{{flag}},"draft":false,"assets":[
                {"id":1,"name":"CameoMod-{{r.Tag}}-x64-winportable{{suffix}}.zip","size":1,"browser_download_url":"https://example/a.zip"},
                {"id":2,"name":"CameoMod-{{r.Tag}}-x64-winportable.zip","size":1,"browser_download_url":"https://example/b.zip"}]}
                """;
        })) + "]";

    private async Task<(string[] Tags, int Requests)> ListFrom(ReleaseChannel channel, params string[] pages)
    {
        var handler = new Pages(pages);
        var provider = new GitHubReleaseProvider(new HttpClient(handler), new ETagStore(Path.Combine(_root, "etags.json")), perPage: 3);
        var found = await provider.ListAsync(ShippedCameo().Sources.Single(s => s.Channel == channel), "windows", default);
        return (found.Select(r => r.TagName).ToArray(), handler.Asked.Count);
    }

    [Fact]
    public async Task AFirstPageOfOnlyBetas_StillFindsStable()
    {
        var (tags, requests) = await ListFrom(ReleaseChannel.Stable,
            Releases(("beta-20261228", true), ("beta-20261227", true), ("beta-20261226", true)),
            Releases(("playtest-20261220", false)));

        Assert.Equal(new[] { "playtest-20261220" }, tags);
        Assert.Equal(2, requests);
    }

    [Fact]
    public async Task OnlyDatedBetaTagsAreBeta_AndNoBetaTagIsEverStable()
    {
        var page = Releases(("beta-20261226", true), ("beta-test", true), ("playtest-20261224", true));
        var mistagged = Releases(("beta-20261227", false), ("playtest-20261220", false));

        Assert.Equal(new[] { "beta-20261226" }, (await ListFrom(ReleaseChannel.Beta, page)).Tags);
        Assert.Equal(new[] { "playtest-20261220" }, (await ListFrom(ReleaseChannel.Stable, mistagged)).Tags);
    }

    [Fact]
    public async Task OnlyTheZipsOwnZsyncFile_IsUsed()
    {
        const string listing = """
            [{"tag_name":"playtest-1","published_at":"2026-12-01T00:00:00Z","prerelease":false,"draft":false,"assets":[
              {"id":1,"name":"other-x64-winportable.zip.zsync","size":1,"browser_download_url":"https://example/wrong"},
              {"id":2,"name":"CameoMod-playtest-1-x64-winportable.zip","size":1,"browser_download_url":"https://example/zip"},
              {"id":3,"name":"CameoMod-playtest-1-x64-winportable.zip.zsync","size":1,"browser_download_url":"https://example/right"}]}]
            """;

        var provider = new GitHubReleaseProvider(new HttpClient(new Pages(listing)), new ETagStore(Path.Combine(_root, "etags.json")));
        var found = await provider.ListAsync(ShippedCameo().Sources[0], "windows", default);

        Assert.Equal("https://example/right", Assert.Single(found).ZsyncUrl!.ToString());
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
