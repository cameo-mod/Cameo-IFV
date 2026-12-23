using System.Diagnostics;
using System.Text.Json;
using CameoIFV.Core.Model;
using CameoIFV.Core.Storage;

namespace CameoIFV.Core.Install;

public sealed record InstalledInstance(string ModId, string Tag, string Dir, string? ExecutablePath, InstallMetadata? Metadata = null)
{
    public bool IsRunnable => ExecutablePath is not null && File.Exists(ExecutablePath);

    public ReleaseChannel Channel => InstallRecord.ChannelOf(Dir, Metadata);

    /// <summary>No readable record: it is shown, and started or replaced only when the player says so.</summary>
    public bool IsUnverified => Metadata is null;

    public bool IsBeta => Channel == ReleaseChannel.Beta;

    /// <summary>
    /// The label to show the user. <see cref="Tag"/> is the on-disk folder name; in "update in place"
    /// mode that's the fixed "main", so show <c>Main (real-version)</c> — surfacing both the mode and
    /// the actual installed version. A normal per-version install just shows its version.
    /// </summary>
    public string DisplayVersion
    {
        get
        {
            var version = Metadata?.Tag;
            if (string.Equals(Tag, InstallOrchestrator.SingleInstanceFolder, StringComparison.OrdinalIgnoreCase))
                return string.IsNullOrWhiteSpace(version) ? "Main" : $"Main ({version})";

            if (string.Equals(Tag, InstallOrchestrator.BetaInstanceFolder, StringComparison.OrdinalIgnoreCase))
                return string.IsNullOrWhiteSpace(version) ? "Beta" : $"Beta ({version})";

            return version ?? Tag;
        }
    }
}

/// <summary>
/// Enumerates and launches installed instances on disk. Independent of the GitHub/update layer so
/// the launcher can show what's installed even fully offline.
/// </summary>
public sealed class InstanceManager
{
    private readonly LauncherPaths _paths;

    public InstanceManager(LauncherPaths paths) => _paths = paths;

    public IReadOnlyList<InstalledInstance> ListInstalled(ModDefinition mod)
    {
        var modRoot = Path.Combine(_paths.Root, "instances", mod.Id);
        if (!Directory.Exists(modRoot))
            return Array.Empty<InstalledInstance>();

        var result = new List<InstalledInstance>();
        foreach (var dir in Directory.EnumerateDirectories(modRoot))
        {
            // Half-finished installs carry these suffixes until they are swapped into place.
            var name = Path.GetFileName(dir);
            if (name.Contains(".staging-") || name.Contains(".backup-") || name.Contains(".old-"))
                continue;

            var exe = ExecutableLocator.Locate(dir, mod.LaunchExecutable);
            result.Add(new InstalledInstance(mod.Id, Path.GetFileName(dir), dir, exe, ReadMetadata(dir)));
        }

        // Newest install first (folder write time is a good proxy for install order).
        return result
            .OrderByDescending(i => Directory.GetLastWriteTimeUtc(i.Dir))
            .ToList();
    }

    /// <summary>
    /// The installs a channel's tab offers: beta builds on Beta, everything else on the others.
    /// </summary>
    public IReadOnlyList<InstalledInstance> ListInstalled(ModDefinition mod, ReleaseChannel channel)
        => ListInstalled(mod).Where(i => i.IsBeta == (channel == ReleaseChannel.Beta)).ToList();

    public void Delete(InstalledInstance instance)
    {
        if (Directory.Exists(instance.Dir))
            Directory.Delete(instance.Dir, recursive: true);
    }

    /// <summary>
    /// Adopts this mod's latest installed instance as the fixed "main" folder when the user turns on
    /// "update in place", so the switch takes effect on the existing install immediately rather than
    /// only on the next update — letting a desktop shortcut point at the stable path right away. The
    /// rename is reversible (see <see cref="DemoteFromSingleInstance"/>): the real version stays in the
    /// instance metadata, surfaced via <see cref="InstalledInstance.DisplayVersion"/>. Best-effort — a
    /// running/locked instance just stays under its current name.
    /// </summary>
    public void PromoteToSingleInstance(ModDefinition mod)
    {
        var installed = ListInstalled(mod);
        Promote(mod, installed.FirstOrDefault(i => !i.IsBeta), InstallOrchestrator.SingleInstanceFolder);
        Promote(mod, installed.FirstOrDefault(i => i.IsBeta), InstallOrchestrator.BetaInstanceFolder);
    }

    private void Promote(ModDefinition mod, InstalledInstance? latest, string slot)
    {
        try
        {
            if (latest is null || latest.IsUnverified)
                return;

            var slotDir = _paths.InstanceDir(mod.Id, slot);
            if (PathsEqual(latest.Dir, slotDir))
                return; // the latest install already has the fixed name

            if (InstallOrchestrator.BelongsToAnotherChannel(slotDir, latest.Channel)
                || (Directory.Exists(slotDir) && InstallRecord.Read(slotDir) is null))
                return;

            if (Directory.Exists(slotDir))
            {
                // An older one is superseded by the newer latest; swap it out with a rollback.
                var backup = slotDir + ".old-" + Guid.NewGuid().ToString("N");
                Directory.Move(slotDir, backup);
                try { Directory.Move(latest.Dir, slotDir); }
                catch { Directory.Move(backup, slotDir); throw; }
                TryDeleteDir(backup);
            }
            else
            {
                Directory.Move(latest.Dir, slotDir);
            }
        }
        catch { /* best effort: leave the instance under its current name on any failure */ }
    }

    /// <summary>
    /// Reverses <see cref="PromoteToSingleInstance"/> when "update in place" is turned back off:
    /// renames the "main" and "beta" folders back to their real versions (from the metadata) so the list
    /// shows the version again and no stale fixed folder lingers. Skipped when the version is unknown or
    /// a folder for that version already exists.
    /// </summary>
    public void DemoteFromSingleInstance(ModDefinition mod)
    {
        Demote(mod, InstallOrchestrator.SingleInstanceFolder);
        Demote(mod, InstallOrchestrator.BetaInstanceFolder);
    }

    private void Demote(ModDefinition mod, string slot)
    {
        try
        {
            var slotDir = _paths.InstanceDir(mod.Id, slot);
            if (!Directory.Exists(slotDir))
                return;

            var metadata = ReadMetadata(slotDir);
            var version = metadata?.Tag;
            if (string.IsNullOrWhiteSpace(version))
                return;

            var versionDir = _paths.InstanceDir(mod.Id, InstallOrchestrator.VersionFolder(version, metadata!.Channel));
            if (PathsEqual(versionDir, slotDir) || Directory.Exists(versionDir))
                return;

            Directory.Move(slotDir, versionDir);
        }
        catch { /* best effort: leave it under the fixed name on any failure */ }
    }

    private static bool PathsEqual(string a, string b)
        => string.Equals(
            Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);

    private static void TryDeleteDir(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch { /* best effort */ }
    }

    public Process Launch(InstalledInstance instance, ModDefinition mod)
    {
        if (!instance.IsRunnable)
            throw new InvalidOperationException($"Instance {instance.Tag} has no runnable executable.");

        // Isolate this project's user data in its own support dir (shared across the project's
        // versions), seeding it from the shared %AppData%\OpenRA on first launch.
        var engineModId = mod.EngineModId ?? mod.Id;
        var supportDir = PrepareSupportDir(_paths, mod.Id, engineModId, instance.Channel);

        // Carry the player's custom maps forward from the version they last played: OpenRA reads maps
        // from a per-version folder, so without this an update hides them until moved by hand.
        if (ModManifestReader.TryGetUserMapFolder(instance.Dir, engineModId, out var userMapFolder))
            MapMigrator.CarryForward(supportDir, userMapFolder);

        // UseShellExecute must be false so ArgumentList drives deterministic command-line quoting.
        var startInfo = new ProcessStartInfo
        {
            FileName = instance.ExecutablePath!,
            WorkingDirectory = Path.GetDirectoryName(instance.ExecutablePath!),
            UseShellExecute = false,
        };

        // Point the engine at the per-project support dir. The value is wrapped in literal quotes so
        // it survives the branded launcher's naive argument re-join (string.Join(" ")) and any spaces
        // in the path (e.g. a Windows username with a space). The trailing separator is stripped so a
        // path-ending backslash can't escape the closing quote.
        var supportArg = supportDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        startInfo.ArgumentList.Add($"Engine.SupportDir=\"{supportArg}\"");

        return Process.Start(startInfo)
               ?? throw new InvalidOperationException($"Failed to start {instance.ExecutablePath}.");
    }

    /// <summary>
    /// Prepares the support dir a channel runs with. A beta copy is seeded from the stable one, when
    /// the player has one, so their settings and maps come along.
    /// </summary>
    public static string PrepareSupportDir(LauncherPaths paths, string modId, string engineModId,
        ReleaseChannel channel, string? sharedSupportDir = null)
    {
        var target = paths.SupportDir(modId, channel);
        var stable = paths.SupportDir(modId);
        var source = channel == ReleaseChannel.Beta && Directory.Exists(stable) ? stable : sharedSupportDir;
        return SupportDirManager.Prepare(target, engineModId, source);
    }

    internal static InstallMetadata? ReadMetadata(string instanceDir) => InstallRecord.Read(instanceDir);
}
