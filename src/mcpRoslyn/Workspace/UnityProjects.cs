using System.Xml.Linq;
using Microsoft.Extensions.FileSystemGlobbing;
using mcpRoslyn.Options;

namespace mcpRoslyn.Workspace;

/// <summary>
/// Which projects of a Unity solution hold own code (#6). Unity writes one .csproj per assembly into the solution it
/// generates, packages included; with <see cref="UnityPackages.Skip"/> only the projects with a source of one's own
/// load, and Roslyn adds what they reference. Judged on paths and project structure only, never on message text.
/// </summary>
internal static class UnityProjects
{
    /// <summary>
    /// The projects of a Unity solution to load (#6), or null when every project loads: --unity-packages is Load,
    /// or the solution's directory is not a Unity project. <paramref name="declared"/> is how many .csproj projects the
    /// solution declares.
    /// </summary>
    internal static IReadOnlyList<string>? Select(string solutionPath, McpRoslynOptions options, out int declared)
    {
        declared = 0;
        if (options.UnityPackages != UnityPackages.Skip) return null;

        var solution = new FileInfo(solutionPath);
        var root = solution.DirectoryName;
        if (root is null || !IsUnityProject(root)) return null;
        // A solution filter or anything else Roslyn reads by its own rules is not what Unity writes.
        if (!solution.Extension.Equals(".sln", StringComparison.OrdinalIgnoreCase)
            && !solution.Extension.Equals(".slnx", StringComparison.OrdinalIgnoreCase)) return null;

        IReadOnlyList<string> candidates;
        try
        {
            candidates = SolutionDiscovery.ProjectPaths(solution)
                .Where(path => Path.GetExtension(path).Equals(".csproj", StringComparison.OrdinalIgnoreCase))
                .Select(path => Path.GetFullPath(Path.Combine(root, path)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            return null; // unreadable: MSBuild reports it the way it does without the flag
        }
        declared = candidates.Count;

        var classifier = new SourceClassifier(root, options.UnityIncludes, options.UnityExcludes);
        return candidates.Where(project => HasOwnCode(project, classifier)).ToList();
    }

    private static bool IsUnityProject(string directory)
        => File.Exists(Path.Combine(directory, "ProjectSettings", "ProjectVersion.txt"))
           && Directory.Exists(Path.Combine(directory, "Assets"));

    /// <summary>
    /// A project loads when at least one of its sources is own code; a glob can't split a project. One with no
    /// source has nothing to navigate. One that can't be read loads, so MSBuild reports it as it does today.
    /// </summary>
    private static bool HasOwnCode(string projectPath, SourceClassifier classifier)
    {
        IEnumerable<string> sources;
        try
        {
            var projectDirectory = Path.GetDirectoryName(projectPath)!;
            // On local name, so an old-style project with the MSBuild namespace reads too.
            sources = XDocument.Load(projectPath).Descendants()
                .Where(e => e.Name.LocalName == "Compile")
                .Select(e => (string?)e.Attribute("Include"))
                .OfType<string>()
                .Select(include => Path.GetFullPath(Path.Combine(projectDirectory, include.Trim())))
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException
                                       or ArgumentException or NotSupportedException)
        {
            return true;
        }
        return sources.Any(classifier.IsOwnCode);
    }

    /// <summary>Decides per source file whether it is own code.</summary>
    private sealed class SourceClassifier
    {
        private readonly string _assets;
        private readonly string _packageCache;
        private readonly List<GlobMatcher> _includes;
        private readonly List<GlobMatcher> _excludes;

        public SourceClassifier(string root, IReadOnlyList<string> includes, IReadOnlyList<string> excludes)
        {
            _assets = Path.Combine(root, "Assets") + Path.DirectorySeparatorChar;
            _packageCache = Path.Combine(root, "Library", "PackageCache") + Path.DirectorySeparatorChar;
            _includes = includes.Select(glob => new GlobMatcher(glob, root)).ToList();
            _excludes = excludes.Select(glob => new GlobMatcher(glob, root)).ToList();
        }

        /// <summary>
        /// Under Assets\ or matching an include, and not under Library\PackageCache\ — Unity overwrites that
        /// folder, so an include can't bring it in — and not matching an exclude, which wins over both.
        /// </summary>
        public bool IsOwnCode(string source)
        {
            if (source.StartsWith(_packageCache, StringComparison.OrdinalIgnoreCase)) return false;
            var candidate = source.StartsWith(_assets, StringComparison.OrdinalIgnoreCase)
                            || _includes.Any(glob => glob.Matches(source));
            return candidate && !_excludes.Any(glob => glob.Matches(source));
        }
    }

    /// <summary>
    /// One glob. A fully qualified one is matched against the source's full path, with the path root as the
    /// matcher's root and the rest as the pattern; any other is relative to the Unity project root.
    /// </summary>
    private sealed class GlobMatcher
    {
        private readonly string _root;
        private readonly Matcher _matcher = new(StringComparison.OrdinalIgnoreCase);

        public GlobMatcher(string glob, string unityRoot)
        {
            var pattern = glob.Trim();
            if (Path.IsPathFullyQualified(pattern))
            {
                _root = Path.GetPathRoot(pattern)!;
                pattern = pattern[_root.Length..];
            }
            else
                _root = unityRoot;
            _matcher.AddInclude(pattern.Replace('\\', '/'));
        }

        public bool Matches(string source)
        {
            var relative = Path.GetRelativePath(_root, source);
            // On another drive GetRelativePath hands back the full path; above the root it starts with "..".
            if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar)) return false;
            return _matcher.Match(_root, relative).HasMatches;
        }
    }
}
