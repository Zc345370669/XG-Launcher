// SPDX-License-Identifier: MIT
namespace XG.Core;

public enum ModChannel { Unknown, Release, Beta, Alpha }

public static class ModVersionPolicy
{
    private static readonly IComparer<string> VersionOrder = Comparer<string>.Create((left, right) =>
        ModCompatibility.Compare(Trim(left), Trim(right)) ?? 0);

    public static int? CompareVersions(string installed, string candidate) =>
        ModCompatibility.Compare(Trim(installed), Trim(candidate));

    public static IEnumerable<ProjectVersion> Candidates(IEnumerable<ProjectVersion> source, Instance instance) =>
        source.Where(v => v.Channel == ModChannel.Release && ModInstallPlanner.Compatible(v, instance) &&
             v.File.Name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
        .OrderByDescending(v => ModCompatibility.Compare(Trim(v.Number), "0").HasValue)
        .ThenByDescending(v => v.Number, VersionOrder).ThenByDescending(v => v.Published);

    public static bool IsUpdate(ProjectVersion current, ProjectVersion candidate, Instance instance)
    {
        if (current.Channel == ModChannel.Unknown || current.Id == candidate.Id || candidate.Channel != ModChannel.Release ||
            !ModInstallPlanner.Compatible(current, instance) || !ModInstallPlanner.Compatible(candidate, instance)) return false;
        return CompareVersions(current.Number, candidate.Number) switch
        {
            < 0 => true,
            0 => current.Channel > candidate.Channel,
            _ => false
        };
    }

    private static string Trim(string version) => version.Length > 1 && (version[0] is 'v' or 'V') && char.IsAsciiDigit(version[1])
        ? version[1..] : version;
}
public sealed class ModCandidateRejected(string message) : InvalidOperationException(message);
