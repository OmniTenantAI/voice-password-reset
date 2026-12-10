using System.Reflection;

namespace VoiceReset.Api.Ops;

/// <summary>
/// The commit this binary was built from, for comparing a deployment with the pinned source.
/// It is evidence, not proof: it reports what the build was told.
/// </summary>
public static class BuildInfo
{
    public static string Commit { get; } = ResolveCommit();

    private static string ResolveCommit()
    {
        // The container build passes the SHA explicitly; a local build falls back to the
        // "+<sha>" suffix the .NET SDK adds to the informational version inside a git checkout.
        if (Environment.GetEnvironmentVariable("GIT_COMMIT") is { Length: > 0 } fromEnvironment)
        {
            return fromEnvironment;
        }

        var version = typeof(BuildInfo).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var plus = version?.IndexOf('+') ?? -1;
        return plus >= 0 ? version![(plus + 1)..] : "unknown";
    }
}
