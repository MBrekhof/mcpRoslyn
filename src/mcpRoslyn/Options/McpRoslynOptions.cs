using Microsoft.Extensions.Logging;

namespace mcpRoslyn.Options;

public sealed record McpRoslynOptions
{
    /// <summary>Null when none was given and discovery found none; the startup load records that (WS-008).</summary>
    public required string? SolutionPath { get; init; }
    public LogLevel LogLevel { get; init; } = LogLevel.Information;
    public string? LogFile { get; init; }
    /// <summary>Why MSBuild could not be registered at startup (no usable .NET SDK); the startup load reports it (WS-008).</summary>
    public Exception? MSBuildFailure { get; init; }
    /// <summary>Whether a Unity solution loads its package projects, or only own code and what it references (#6).</summary>
    public UnityPackages UnityPackages { get; init; } = UnityPackages.Load;
    /// <summary>Globs naming package sources that are own code too; full paths, or relative to the Unity project root (#6).</summary>
    public IReadOnlyList<string> UnityIncludes { get; init; } = [];
    /// <summary>Globs naming sources that are not own code, even under Assets\ or matching an include (#6).</summary>
    public IReadOnlyList<string> UnityExcludes { get; init; } = [];
}

/// <summary>What a Unity solution does with its package projects (#6).</summary>
public enum UnityPackages
{
    /// <summary>Loads every project in the solution — what happens without the flag.</summary>
    Load,
    /// <summary>Loads only own code — under Assets\ or matching <see cref="McpRoslynOptions.UnityIncludes"/> — and what it references.</summary>
    Skip,
}
