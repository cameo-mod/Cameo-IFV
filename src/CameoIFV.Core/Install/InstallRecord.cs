using System.Text.Json;
using CameoIFV.Core.Model;

namespace CameoIFV.Core.Install;

/// <summary>What is known about one install folder, from its metadata file and its name.</summary>
public static class InstallRecord
{
    /// <summary>The metadata, or null when the file is missing or cannot be read.</summary>
    public static InstallMetadata? Read(string instanceDir)
    {
        var path = Path.Combine(instanceDir, InstallOrchestrator.MetadataFileName);
        if (!File.Exists(path))
            return null;

        try
        {
            var metadata = JsonSerializer.Deserialize<InstallMetadata>(File.ReadAllText(path));
            // A record from an early version may name no channel; one with no version says nothing.
            return string.IsNullOrWhiteSpace(metadata?.Tag) || (metadata.Channel is { } channel && !Enum.IsDefined(channel))
                ? null
                : metadata;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The fixed beta folder and every "&lt;tag&gt;+beta" folder is beta, whatever its file says.</summary>
    public static bool IsBetaFolder(string instanceDir)
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(instanceDir));
        return name.Equals(InstallOrchestrator.BetaInstanceFolder, StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(InstallOrchestrator.BetaFolderSuffix, StringComparison.OrdinalIgnoreCase);
    }

    public static ReleaseChannel ChannelOf(string instanceDir, InstallMetadata? metadata)
        => IsBetaFolder(instanceDir) ? ReleaseChannel.Beta : metadata?.Channel ?? ReleaseChannel.Stable;
}
