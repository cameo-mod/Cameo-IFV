using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using CameoIFV.Core.Github;
using CameoIFV.Core.Model;
using CameoIFV.Core.Storage;
using CameoIFV.Core.Update;

namespace CameoIFV.Core.Install;

public enum InstallPhase
{
    Downloading,
    Verifying,
    Extracting,
    Finalizing,
    Done,
}

public readonly record struct InstallProgress(InstallPhase Phase, long BytesTransferred, long TotalBytes, UpdateMode UpdateMode, string? Detail = null)
{
    public double Fraction => TotalBytes > 0 ? (double)BytesTransferred / TotalBytes : 0;
}

public sealed record InstallResult(string InstanceDir, string? ExecutablePath);

/// <summary>
/// End-to-end install/update for one release: pick the cheapest updater, assemble the target zip,
/// verify it, extract it into an isolated instance dir, then promote the assembled zip to the seed
/// slot so the next update can diff against it. Each step is its own phase for UI progress.
/// </summary>
public sealed class InstallOrchestrator
{
    public const string MetadataFileName = ".cameo-ifv-install.json";

    /// <summary>Fixed instance folder used in "update in place" mode (see <see cref="LauncherSettings.MultiInstanceModIds"/>).</summary>
    public const string SingleInstanceFolder = "main";

    /// <summary>The fixed folder for a beta build in "update in place" mode, beside <see cref="SingleInstanceFolder"/>.</summary>
    public const string BetaInstanceFolder = "beta";

    /// <summary>The fixed "update in place" folder a channel installs into.</summary>
    public static string SlotFolder(ReleaseChannel? channel)
        => channel == ReleaseChannel.Beta ? BetaInstanceFolder : SingleInstanceFolder;

    /// <summary>
    /// The folder for one version when versions are kept side by side. Beta has its own names, so the
    /// same tag on two channels never shares a folder.
    /// </summary>
    public static string VersionFolder(string tag, ReleaseChannel? channel)
        => channel == ReleaseChannel.Beta ? tag + BetaFolderSuffix : tag;

    public const string BetaFolderSuffix = "+beta";

    /// <summary>Whether a folder has an install that the other side (beta or not) made.</summary>
    public static bool BelongsToAnotherChannel(string instanceDir, ReleaseChannel? channel)
    {
        var beta = channel == ReleaseChannel.Beta;
        if (InstallRecord.IsBetaFolder(instanceDir))
            return !beta;

        return InstallRecord.Read(instanceDir) is { } existing && (existing.Channel == ReleaseChannel.Beta) != beta;
    }

    /// <summary>
    /// Why a release must not be installed over a folder, or null. An install whose information cannot
    /// be read is left alone until the player deletes it.
    /// </summary>
    private static string? WhyNotReplace(string instanceDir, ReleaseChannel channel)
    {
        var name = Path.GetFileName(instanceDir);
        if (BelongsToAnotherChannel(instanceDir, channel))
            return $"the folder \"{name}\" is for the other channel.";

        return Directory.Exists(instanceDir) && InstallRecord.Read(instanceDir) is null
            ? $"the install in \"{name}\" has missing or damaged information. Delete it in the Installed list, then install again."
            : null;
    }

    private readonly LauncherPaths _paths;
    private readonly UpdatePlanner _planner;
    private readonly IUpdaterFactory _updaters;

    public InstallOrchestrator(LauncherPaths paths, UpdatePlanner planner, IUpdaterFactory updaters)
    {
        _paths = paths;
        _planner = planner;
        _updaters = updaters;
    }

    public async Task<InstallResult> InstallAsync(
        ModDefinition mod,
        ResolvedRelease release,
        IProgress<InstallProgress>? progress,
        CancellationToken cancellationToken,
        bool singleInstance = false)
    {
        _paths.EnsureBaseDirs();

        // Refuse before downloading anything, so nothing installed is touched.
        if (!string.IsNullOrEmpty(release.AssetDigest) && Sha256Of(release.AssetDigest) is null)
            throw new InvalidDataException(
                $"{release.TagName} was not installed: the checksum GitHub lists for it is not a SHA-256.");

        if (release.Channel == ReleaseChannel.Beta && Sha256Of(release.AssetDigest) is null)
            throw new InvalidDataException(
                $"{release.TagName} was not installed: GitHub lists no SHA-256 checksum for it, and a beta is only "
                + "installed when its download can be checked. What you have installed was not changed.");

        var folder = singleInstance ? SlotFolder(release.Channel) : VersionFolder(release.TagName, release.Channel);
        if (WhyNotReplace(_paths.InstanceDir(mod.Id, folder), release.Channel) is { } reason)
            throw new InvalidOperationException($"{release.TagName} was not installed: {reason}");

        var plan = _planner.PlanFor(mod.Id, release);
        var updater = _updaters.ForPlan(plan);

        // 1. Assemble the target zip (zsync incremental or full download).
        ReportDetail(progress, InstallPhase.Downloading, updater.Mode, $"""
        Preparing download for {mod.DisplayName} {release.TagName}.
        Mode: {updater.Mode}
        Asset URL: {plan.AssetUrl}
        Zsync URL: {plan.ZsyncUrl?.ToString() ?? "(none)"}
        Seed archive: {plan.SeedZipPath ?? "(none)"}
        Download part / target archive before verification: {plan.OutputZipPath}
        Expected archive size: {FormatBytes(plan.AssetSize)}
        """);
        var dlProgress = progress is null
            ? null
            : new Progress<UpdateProgress>(p => progress.Report(new InstallProgress(InstallPhase.Downloading, p.BytesTransferred, p.TotalBytes, updater.Mode, p.Message)));
        var checksumChecked = false;
        try
        {
            await updater.UpdateAsync(plan, dlProgress, cancellationToken);
            if (updater.Mode == UpdateMode.IncrementalZsync)
            {
                VerifyDigest(plan.OutputZipPath, release.AssetDigest);
                checksumChecked = true;
            }
        }
        catch (Exception e) when (updater.Mode == UpdateMode.IncrementalZsync && !cancellationToken.IsCancellationRequested)
        {
            // Patching is only a shortcut: a stale or unreachable .zsync must not block the install.
            TryDelete(plan.OutputZipPath);
            plan = new UpdatePlan
            {
                AssetUrl = plan.AssetUrl,
                AssetSize = plan.AssetSize,
                OutputZipPath = plan.OutputZipPath,
            };
            updater = _updaters.ForPlan(plan);
            ReportDetail(progress, InstallPhase.Downloading, updater.Mode, $"""
            Updating from the earlier download did not work: {e.Message}
            Downloading the whole file instead (full download).
            """);
            await updater.UpdateAsync(plan, dlProgress, cancellationToken);
        }

        // In "update in place" mode every release lands in one fixed folder, which SwapIntoPlace then
        // overwrites — giving a stable executable path. The real version still lives in the metadata.
        var instanceDir = _paths.InstanceDir(mod.Id, folder);
        var stagingDir = instanceDir + ".staging-" + Guid.NewGuid().ToString("N");

        try
        {
            // 2. Verify the assembled zip is structurally valid before we trust it.
            var archiveSize = File.Exists(plan.OutputZipPath) ? new FileInfo(plan.OutputZipPath).Length : 0;
            ReportDetail(progress, InstallPhase.Verifying, updater.Mode, $"""
            Verifying archive.
            Target archive: {plan.OutputZipPath}
            Archive size on disk: {FormatBytes(archiveSize)}
            """);
            if (!checksumChecked)
                VerifyDigest(plan.OutputZipPath, release.AssetDigest);
            VerifyZip(plan.OutputZipPath);

            // 3. Extract into a staging directory, then swap into place only after extraction succeeds.
            var instanceExists = Directory.Exists(instanceDir);
            ReportDetail(progress, InstallPhase.Extracting, updater.Mode, $"""
            Preparing extraction.
            Source archive: {plan.OutputZipPath}
            Staging directory to create: {stagingDir}
            Final instance directory: {instanceDir}
            Existing final instance: {(instanceExists ? "yes, it will be replaced after staging succeeds" : "no")}
            """);
            TryDeleteDir(stagingDir);
            Directory.CreateDirectory(stagingDir);
            ExtractZipToDirectory(plan.OutputZipPath, stagingDir);

            var stagedExe = ExecutableLocator.Locate(stagingDir, mod.LaunchExecutable);
            var extractedSize = DirectorySize(stagingDir);
            ReportDetail(progress, InstallPhase.Extracting, updater.Mode, $"""
            Extraction completed.
            Staging directory: {stagingDir}
            Extracted size: {FormatBytes(extractedSize)}
            Located executable: {stagedExe ?? "(none)"}
            """);
            // The record of what this is goes in before the swap, so an install is never in place without it.
            var exe = stagedExe is null
                ? null
                : Path.Combine(instanceDir, Path.GetRelativePath(stagingDir, stagedExe));
            WriteMetadata(stagingDir, mod, release, exe, extractedSize);
            SwapIntoPlace(stagingDir, instanceDir);

            // 4. Promote the assembled zip to the seed slot for the next update's diff.
            var seed = _planner.SeedSlotFor(mod.Id, release.Channel);
            var seedExists = File.Exists(seed);
            ReportDetail(progress, InstallPhase.Finalizing, updater.Mode, $"""
            Finalizing install.
            Final instance directory: {instanceDir}
            Seed archive path: {seed}
            Existing seed archive: {(seedExists ? "yes, it will be overwritten" : "no")}
            """);
            Directory.CreateDirectory(Path.GetDirectoryName(seed)!);
            File.Move(plan.OutputZipPath, seed, overwrite: true);

            // Reclaim the old per-version folders, but ONLY once the new instance is proven usable:
            // the swap above succeeded, metadata is written, and the executable is present on disk.
            // If the new install has no runnable exe we keep the old versions as a fallback.
            if (singleInstance && exe is not null && File.Exists(exe))
                PruneOtherInstances(mod.Id, instanceDir, release.Channel);

            ReportDetail(progress, InstallPhase.Done, updater.Mode, $"""
            Install completed.
            Mod: {mod.DisplayName}
            Version: {release.TagName}
            Channel: {release.Channel}
            Installed at: {instanceDir}
            Executable: {exe ?? "(none)"}
            Retained seed archive: {seed}
            Extracted size: {FormatBytes(extractedSize)}
            """);
            return new InstallResult(instanceDir, exe);
        }
        catch
        {
            // Don't leave a half-written temp zip or staging tree behind on failure.
            TryDelete(plan.OutputZipPath);
            TryDeleteDir(stagingDir);
            throw;
        }
    }

    /// <summary>The hex part of a "sha256:&lt;64 hex&gt;" digest, or null when it is missing or malformed.</summary>
    private static string? Sha256Of(string? digest)
    {
        const string prefix = "sha256:";
        if (digest is null || !digest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return null;

        var hex = digest[prefix.Length..];
        return hex.Length == 64 && hex.All(Uri.IsHexDigit) ? hex : null;
    }

    /// <summary>A missing digest is left unchecked here; a beta without one was refused earlier.</summary>
    private static void VerifyDigest(string zipPath, string? digest)
    {
        if (Sha256Of(digest) is not { } expected || !File.Exists(zipPath))
            return;

        using var stream = File.OpenRead(zipPath);
        var actual = Convert.ToHexString(SHA256.HashData(stream));
        if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(
                "Downloaded archive does not match the SHA256 checksum GitHub lists for it. Nothing was changed.");
    }

    private static void VerifyZip(string zipPath)
    {
        if (!File.Exists(zipPath) || new FileInfo(zipPath).Length == 0)
            throw new InvalidDataException("Assembled archive is missing or empty.");

        // Opening the central directory throws on a truncated/corrupt zip.
        using var archive = ZipFile.OpenRead(zipPath);
        if (archive.Entries.Count == 0)
            throw new InvalidDataException("Assembled archive contains no entries.");
    }

    /// <summary>
    /// Extracts an archive while tolerating duplicate entries that resolve to the same filesystem path
    /// only when their contents are identical. Some upstream portable archives contain case-only
    /// duplicates; the framework extractor otherwise fails on the second entry even when it is safe.
    /// </summary>
    private static void ExtractZipToDirectory(string zipPath, string destinationDirectory)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        var destinationRoot = Path.GetFullPath(destinationDirectory);
        var destinationPrefix = destinationRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        var pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var pathComparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var entriesByTarget = new Dictionary<string, (string ArchivePath, bool IsDirectory, long Length)>(pathComparer);

        foreach (var entry in archive.Entries)
        {
            if (OperatingSystem.IsWindows() && ContainsInvalidWindowsEntryPathCharacter(entry.FullName))
                throw new InvalidDataException($"Archive entry '{entry.FullName}' contains a filename character unsupported on Windows.");

            var relativePath = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
            if (OperatingSystem.IsWindows())
                relativePath = relativePath.Replace('\\', Path.DirectorySeparatorChar);

            var targetPath = Path.GetFullPath(Path.Combine(destinationRoot, relativePath));
            if (!targetPath.StartsWith(destinationPrefix, pathComparison))
                throw new InvalidDataException($"Archive entry '{entry.FullName}' is outside the destination directory.");

            var isDirectory = relativePath.EndsWith(Path.DirectorySeparatorChar);
            if (entriesByTarget.TryGetValue(targetPath, out var existing))
            {
                if (existing.IsDirectory != isDirectory ||
                    (isDirectory && entry.Length != 0) ||
                    (!isDirectory && (existing.Length != entry.Length || !EntryMatchesExtractedFile(targetPath, entry))))
                    throw new InvalidDataException(
                        $"Archive entries '{existing.ArchivePath}' and '{entry.FullName}' resolve to the same path but have different contents.");

                continue;
            }

            if (isDirectory)
            {
                if (entry.Length != 0)
                    throw new InvalidDataException($"Archive directory entry '{entry.FullName}' contains data.");

                Directory.CreateDirectory(targetPath);
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                entry.ExtractToFile(targetPath, overwrite: false);
            }

            entriesByTarget.Add(targetPath, (entry.FullName, isDirectory, entry.Length));
        }
    }

    private static bool EntryMatchesExtractedFile(string extractedPath, ZipArchiveEntry entry)
    {
        using var leftStream = File.OpenRead(extractedPath);
        using var rightStream = entry.Open();
        var leftBuffer = new byte[81920];
        var rightBuffer = new byte[leftBuffer.Length];

        while (true)
        {
            var leftRead = ReadBuffer(leftStream, leftBuffer);
            var rightRead = ReadBuffer(rightStream, rightBuffer);
            if (leftRead != rightRead || !leftBuffer.AsSpan(0, leftRead).SequenceEqual(rightBuffer.AsSpan(0, rightRead)))
                return false;

            if (leftRead == 0)
                return true;
        }
    }

    private static bool ContainsInvalidWindowsEntryPathCharacter(string path)
    {
        foreach (var c in path)
        {
            if (c < ' ' || c is '"' or '*' or ':' or '<' or '>' or '?' or '|')
                return true;
        }

        return false;
    }

    private static int ReadBuffer(Stream stream, byte[] buffer)
    {
        var totalRead = 0;
        while (totalRead < buffer.Length)
        {
            var read = stream.Read(buffer, totalRead, buffer.Length - totalRead);
            if (read == 0)
                break;

            totalRead += read;
        }

        return totalRead;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { /* best effort */ }
    }

    private static void TryDeleteDir(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch { /* best effort */ }
    }

    private static void ReportDetail(IProgress<InstallProgress>? progress, InstallPhase phase, UpdateMode mode, string detail)
        => progress?.Report(new InstallProgress(phase, 0, 0, mode, detail.Trim()));

    private static long DirectorySize(string dir)
        => Directory.Exists(dir)
            ? Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Sum(path => new FileInfo(path).Length)
            : 0;

    private static string FormatBytes(long bytes)
    {
        const double kib = 1024;
        const double mib = kib * 1024;
        const double gib = mib * 1024;

        return bytes switch
        {
            >= (long)gib => $"{bytes / gib:F2} GB",
            >= (long)mib => $"{bytes / mib:F1} MB",
            >= (long)kib => $"{bytes / kib:F0} KB",
            _ => $"{bytes} B",
        };
    }

    private static void WriteMetadata(string instanceDir, ModDefinition mod, ResolvedRelease release, string? executablePath, long extractedSize)
    {
        var metadata = new InstallMetadata
        {
            ModId = mod.Id,
            ModDisplayName = mod.DisplayName,
            Tag = release.TagName,
            Channel = release.Channel,
            AssetName = release.AssetName,
            AssetUrl = release.AssetUrl.ToString(),
            InstalledAt = DateTimeOffset.UtcNow,
            ExecutablePath = executablePath,
            ExtractedSize = extractedSize,
        };

        File.WriteAllText(
            Path.Combine(instanceDir, MetadataFileName),
            JsonSerializer.Serialize(metadata, new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>
    /// Removes this mod's other installed instance folders after an in-place update, reclaiming the disk
    /// the old versions held. Deletes only completed instances (those carrying our metadata file) other
    /// than the one just installed, so an in-flight <c>.staging-</c>/<c>.backup-</c> dir is never touched.
    /// Operates purely under <c>instances/{modId}/</c>; user maps/replays/saves live in the separate
    /// support dir and are never affected. Best-effort: a failed delete must not fail a good install.
    /// A beta install only ever replaces other beta installs, and a stable one never touches beta.
    /// </summary>
    private void PruneOtherInstances(string modId, string keepDir, ReleaseChannel channel)
    {
        try
        {
            var modRoot = Path.Combine(_paths.InstancesDir, modId);
            if (!Directory.Exists(modRoot))
                return;

            foreach (var dir in Directory.EnumerateDirectories(modRoot))
            {
                if (PathsEqual(dir, keepDir))
                    continue;

                // Only prune a folder we know is a finished install of ours, and of this channel.
                if (InstallRecord.Read(dir) is null || BelongsToAnotherChannel(dir, channel))
                    continue;

                TryDeleteDir(dir);
            }
        }
        catch { /* best effort: pruning never blocks or fails a completed install */ }
    }

    private static bool PathsEqual(string a, string b)
        => string.Equals(
            Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);

    private static void SwapIntoPlace(string stagingDir, string instanceDir)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(instanceDir)!);

        string? backupDir = null;
        if (Directory.Exists(instanceDir))
        {
            backupDir = instanceDir + ".backup-" + Guid.NewGuid().ToString("N");
            Directory.Move(instanceDir, backupDir);
        }

        try
        {
            Directory.Move(stagingDir, instanceDir);
        }
        catch
        {
            if (backupDir is not null && Directory.Exists(backupDir) && !Directory.Exists(instanceDir))
                Directory.Move(backupDir, instanceDir);

            throw;
        }

        if (backupDir is not null)
            TryDeleteDir(backupDir);
    }
}
