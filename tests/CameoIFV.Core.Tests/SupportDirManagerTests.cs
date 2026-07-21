using CameoIFV.Core.Install;
using Xunit;

namespace CameoIFV.Core.Tests;

public class SupportDirManagerTests
{
    [Fact]
    public void Prepare_SeedsSharedRootFilesAndPerModSubtrees_OnFirstRun()
    {
        using var temp = new TempDir();
        var shared = Path.Combine(temp.Path, "AppData", "OpenRA");
        var support = Path.Combine(temp.Path, "support", "combined-arms");

        // Shared root file (mod-agnostic) + a per-mod map under the engine id "ca".
        Directory.CreateDirectory(shared);
        File.WriteAllText(Path.Combine(shared, "settings.yaml"), "Graphics:\n\tMode: Windowed\n");
        Directory.CreateDirectory(Path.Combine(shared, "maps", "ca", "playtest-1"));
        File.WriteAllText(Path.Combine(shared, "maps", "ca", "playtest-1", "a.oramap"), "map");
        // A different mod's data must NOT come across.
        Directory.CreateDirectory(Path.Combine(shared, "maps", "cameo"));
        File.WriteAllText(Path.Combine(shared, "maps", "cameo", "other.oramap"), "other");

        SupportDirManager.Prepare(support, engineModId: "ca", sharedSupportDir: shared);

        Assert.True(File.Exists(Path.Combine(support, "settings.yaml")));
        Assert.True(File.Exists(Path.Combine(support, "maps", "ca", "playtest-1", "a.oramap")));
        Assert.False(Directory.Exists(Path.Combine(support, "maps", "cameo")));
        Assert.True(File.Exists(Path.Combine(support, SupportDirManager.MigrationMarker)));
    }

    [Fact]
    public void Prepare_DoesNotReMigrate_OnceMarkerExists()
    {
        using var temp = new TempDir();
        var shared = Path.Combine(temp.Path, "AppData", "OpenRA");
        var support = Path.Combine(temp.Path, "support", "cameo");

        Directory.CreateDirectory(shared);
        File.WriteAllText(Path.Combine(shared, "settings.yaml"), "first");

        SupportDirManager.Prepare(support, "cameo", shared);
        Assert.True(File.Exists(Path.Combine(support, "settings.yaml")));

        // Simulate the user changing settings inside the isolated dir, then add new shared data.
        File.WriteAllText(Path.Combine(support, "settings.yaml"), "user-edited");
        File.WriteAllText(Path.Combine(shared, "player.oraid"), "id");

        SupportDirManager.Prepare(support, "cameo", shared);

        // The second run is a no-op: the user's edit is preserved and new shared files are not pulled in.
        Assert.Equal("user-edited", File.ReadAllText(Path.Combine(support, "settings.yaml")));
        Assert.False(File.Exists(Path.Combine(support, "player.oraid")));
    }

    [Fact]
    public void Prepare_CreatesDirAndMarker_WhenNoSharedDataExists()
    {
        using var temp = new TempDir();
        var shared = Path.Combine(temp.Path, "does-not-exist");
        var support = Path.Combine(temp.Path, "support", "cameo");

        SupportDirManager.Prepare(support, "cameo", shared);

        Assert.True(Directory.Exists(support));
        Assert.True(File.Exists(Path.Combine(support, SupportDirManager.MigrationMarker)));
    }

    [Fact]
    public void Prepare_MigratesCameoCareer_WhenGeneralMigrationAlreadyRan()
    {
        using var temp = new TempDir();
        var shared = Path.Combine(temp.Path, "AppData", "OpenRA");
        var support = Path.Combine(temp.Path, "support", "cameo");
        Directory.CreateDirectory(shared);
        Directory.CreateDirectory(support);
        File.WriteAllText(Path.Combine(support, SupportDirManager.MigrationMarker), "older migration");
        File.WriteAllText(Path.Combine(shared, "cameo-career.yaml"), "SchemaVersion: 1");
        File.WriteAllText(Path.Combine(shared, "cameo-career.yaml.bak"), "backup");

        SupportDirManager.Prepare(support, "cameo", shared);

        Assert.Equal("SchemaVersion: 1", File.ReadAllText(Path.Combine(support, "cameo-career.yaml")));
        Assert.Equal("backup", File.ReadAllText(Path.Combine(support, "cameo-career.yaml.bak")));
        Assert.True(File.Exists(Path.Combine(support, SupportDirManager.CameoCareerMigrationMarker)));
        Assert.True(File.Exists(Path.Combine(shared, "cameo-career.yaml")));
    }

    [Fact]
    public void Prepare_MigratesLegacyCameoStatistics_WithoutOverwritingIsolatedData()
    {
        using var temp = new TempDir();
        var shared = Path.Combine(temp.Path, "AppData", "OpenRA");
        var support = Path.Combine(temp.Path, "support", "cameo");
        Directory.CreateDirectory(shared);
        File.WriteAllText(Path.Combine(shared, "cameo-statistics.yaml"), "legacy");

        SupportDirManager.Prepare(support, "cameo", shared);
        Assert.Equal("legacy", File.ReadAllText(Path.Combine(support, "cameo-statistics.yaml")));

        File.Delete(Path.Combine(support, SupportDirManager.CameoCareerMigrationMarker));
        File.WriteAllText(Path.Combine(support, "cameo-statistics.yaml"), "isolated");
        File.WriteAllText(Path.Combine(shared, "cameo-statistics.yaml"), "changed shared");
        SupportDirManager.Prepare(support, "cameo", shared);

        Assert.Equal("isolated", File.ReadAllText(Path.Combine(support, "cameo-statistics.yaml")));
        Assert.True(File.Exists(Path.Combine(support, SupportDirManager.CameoCareerMigrationMarker)));
    }

    [Fact]
    public void Prepare_DoesNotMigrateCameoCareer_ForAnotherMod()
    {
        using var temp = new TempDir();
        var shared = Path.Combine(temp.Path, "AppData", "OpenRA");
        var support = Path.Combine(temp.Path, "support", "combined-arms");
        Directory.CreateDirectory(shared);
        File.WriteAllText(Path.Combine(shared, "cameo-career.yaml"), "career");

        SupportDirManager.Prepare(support, "ca", shared);

        Assert.False(File.Exists(Path.Combine(support, "cameo-career.yaml")));
        Assert.False(File.Exists(Path.Combine(support, SupportDirManager.CameoCareerMigrationMarker)));
    }

    [Fact]
    public void Prepare_RetriesAfterInterruptedCareerTemporaryCopy()
    {
        using var temp = new TempDir();
        var shared = Path.Combine(temp.Path, "AppData", "OpenRA");
        var support = Path.Combine(temp.Path, "support", "cameo");
        Directory.CreateDirectory(shared);
        Directory.CreateDirectory(support);
        var sourceCareer = Path.Combine(shared, "cameo-career.yaml");
        var destinationCareer = Path.Combine(support, "cameo-career.yaml");
        File.WriteAllText(sourceCareer, "SchemaVersion: 1\nCareerId: complete\n");

        // Simulate process termination during the previous copy. No final file or marker was published.
        var interruptedTemporary = destinationCareer + ".ifv-copy-interrupted";
        File.WriteAllText(interruptedTemporary, "SchemaVer");

        SupportDirManager.Prepare(support, "cameo", shared);

        Assert.Equal(File.ReadAllText(sourceCareer), File.ReadAllText(destinationCareer));
        Assert.False(File.Exists(interruptedTemporary));
        Assert.True(File.Exists(Path.Combine(support, SupportDirManager.CameoCareerMigrationMarker)));
        Assert.Empty(Directory.GetFiles(support, "cameo-career.yaml.ifv-copy-*"));
    }
}
