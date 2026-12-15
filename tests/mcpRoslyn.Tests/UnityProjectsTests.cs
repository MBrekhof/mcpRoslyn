using FluentAssertions;
using mcpRoslyn.Options;
using mcpRoslyn.Workspace;
using NUnit.Framework;

namespace mcpRoslyn.Tests;

/// <summary>Which projects of a Unity solution hold own code; nothing is loaded, only paths and project files are read.</summary>
[TestFixture]
public class UnityProjectsTests
{
    private string _root = null!;
    private string _elsewhere = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), $"mcpRoslyn-unity-{Guid.NewGuid():N}");
        _elsewhere = Path.Combine(Path.GetTempPath(), $"mcpRoslyn-unity-other-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_elsewhere);
    }

    [TearDown]
    public void TearDown()
    {
        foreach (var dir in new[] { _root, _elsewhere })
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
    }

    private void WriteUnityMarkers()
    {
        Directory.CreateDirectory(Path.Combine(_root, "ProjectSettings"));
        File.WriteAllText(Path.Combine(_root, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion: 6000.6.8f1\n");
        Directory.CreateDirectory(Path.Combine(_root, "Assets"));
        Directory.CreateDirectory(Path.Combine(_root, "Packages"));
        Directory.CreateDirectory(Path.Combine(_root, "Library", "PackageCache"));
    }

    /// <summary>Writes a project in the root, the way Unity does, with one <c>Compile</c> item per source.</summary>
    private string WriteProject(string name, params string[] sources)
    {
        var path = Path.Combine(_root, name + ".csproj");
        File.WriteAllText(path,
            "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup>" +
            string.Concat(sources.Select(s => $"<Compile Include=\"{s}\" />")) +
            "</ItemGroup></Project>");
        return path;
    }

    private string WriteSlnx(params string[] projectNames)
    {
        var path = Path.Combine(_root, "Game.slnx");
        File.WriteAllText(path,
            "<Solution>" + string.Concat(projectNames.Select(n => $"<Project Path=\"{n}.csproj\" />")) + "</Solution>");
        return path;
    }

    private static McpRoslynOptions Skip(string[]? includes = null, string[]? excludes = null) => new()
    {
        SolutionPath = null,
        UnityPackages = UnityPackages.Skip,
        UnityIncludes = includes ?? [],
        UnityExcludes = excludes ?? [],
    };

    private static string[] Names(IReadOnlyList<string>? projects)
        => projects!.Select(Path.GetFileNameWithoutExtension).Order().ToArray()!;

    /// <summary>The fixture most tests start from: own code, a cached package, embedded and local packages.</summary>
    private string WriteMixedProject()
    {
        WriteUnityMarkers();
        WriteProject("Game", @"Assets\Game\A.cs");
        WriteProject("Cached", @"Library\PackageCache\x@1\X.cs");
        WriteProject("unity-websocket-sharp", @"Library\PackageCache\ws@1\Ws.cs");
        WriteProject("Embedded", @"Packages\c\C.cs");
        WriteProject("Local", Path.Combine(_elsewhere, "L.cs"));
        WriteProject("Mixed", @"Assets\M.cs", @"Library\PackageCache\y@1\Y.cs");
        return WriteSlnx("Game", "Cached", "unity-websocket-sharp", "Embedded", "Local", "Mixed");
    }

    // ---- Which solutions are affected ----

    [Test]
    public void Select_returns_null_outside_a_Unity_project()
    {
        var solution = WriteSlnx();
        UnityProjects.Select(solution, Skip(), out _).Should().BeNull("there are no Unity markers");

        Directory.CreateDirectory(Path.Combine(_root, "Assets"));
        UnityProjects.Select(solution, Skip(), out _).Should().BeNull("Assets alone is not a Unity project");

        Directory.Delete(Path.Combine(_root, "Assets"));
        Directory.CreateDirectory(Path.Combine(_root, "ProjectSettings"));
        File.WriteAllText(Path.Combine(_root, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion: 6000.6.8f1\n");
        UnityProjects.Select(solution, Skip(), out _).Should().BeNull("ProjectVersion.txt alone is not a Unity project");
    }

    [Test]
    public void Select_returns_null_with_Load()
    {
        var solution = WriteMixedProject();

        UnityProjects.Select(solution, new McpRoslynOptions { SolutionPath = null }, out _).Should().BeNull();
        UnityProjects.Select(solution, new McpRoslynOptions
        {
            SolutionPath = null,
            UnityIncludes = ["Packages/**"],
            UnityExcludes = ["Assets/**"],
        }, out _).Should().BeNull("the globs apply only with Skip");
    }

    // ---- Own code ----

    [Test]
    public void Only_projects_with_a_source_under_Assets_are_kept_by_default()
    {
        var solution = WriteMixedProject();

        var selected = UnityProjects.Select(solution, Skip(), out var declared);

        declared.Should().Be(6);
        Names(selected).Should().Equal("Game", "Mixed");
    }

    [Test]
    public void An_include_keeps_an_embedded_or_local_package()
    {
        var solution = WriteMixedProject();

        Names(UnityProjects.Select(solution, Skip(includes: ["Packages/c/**"]), out _))
            .Should().Equal("Embedded", "Game", "Mixed");
        Names(UnityProjects.Select(solution, Skip(includes: [_elsewhere.Replace('\\', '/') + "/**"]), out _))
            .Should().Equal("Game", "Local", "Mixed");
        Names(UnityProjects.Select(solution, Skip(includes: [Path.Combine(_root, "Packages", "c").Replace('\\', '/') + "/**"]), out _))
            .Should().Equal("Embedded", "Game", "Mixed");
    }

    [Test]
    public void An_include_never_brings_in_the_package_cache()
    {
        var solution = WriteMixedProject();

        Names(UnityProjects.Select(solution, Skip(includes: [_root.Replace('\\', '/') + "/**"]), out _))
            .Should().Equal("Embedded", "Game", "Mixed");
        // A relative glob only reaches below the Unity project root, so the local package outside it stays out.
        Names(UnityProjects.Select(solution, Skip(includes: ["Library/**", "**/*.cs"]), out _))
            .Should().Equal("Embedded", "Game", "Mixed");
    }

    [Test]
    public void An_exclude_wins_over_an_include_and_over_Assets()
    {
        WriteUnityMarkers();
        WriteProject("ThirdParty", @"Assets\ThirdParty\T.cs");
        WriteProject("AlsoIncluded", @"Packages\c\C.cs");
        WriteProject("Game", @"Assets\ThirdParty\U.cs", @"Assets\Game\G.cs");
        var solution = WriteSlnx("ThirdParty", "AlsoIncluded", "Game");

        Names(UnityProjects.Select(solution,
                Skip(includes: ["Packages/c/**", "Assets/ThirdParty/**"], excludes: ["Assets/ThirdParty/**", "Packages/c/**"]), out _))
            .Should().Equal("Game");
    }

    [Test]
    public void A_project_with_no_source_is_skipped()
    {
        WriteUnityMarkers();
        WriteProject("Empty");
        WriteProject("Game", @"Assets\G.cs");
        var solution = WriteSlnx("Empty", "Game");

        Names(UnityProjects.Select(solution, Skip(), out _)).Should().Equal("Game");
    }

    [Test]
    public void An_old_style_project_with_the_MSBuild_namespace_is_read()
    {
        WriteUnityMarkers();
        File.WriteAllText(Path.Combine(_root, "Game.csproj"),
            "<Project ToolsVersion=\"4.0\" xmlns=\"http://schemas.microsoft.com/developer/msbuild/2003\"><ItemGroup>" +
            "<Compile Include=\"Assets\\G.cs\" /></ItemGroup></Project>");
        var solution = WriteSlnx("Game");

        Names(UnityProjects.Select(solution, Skip(), out _)).Should().Equal("Game");
    }

    [Test]
    public void A_project_that_cannot_be_read_is_loaded_so_MSBuild_reports_it()
    {
        WriteUnityMarkers();
        File.WriteAllText(Path.Combine(_root, "Broken.csproj"), "<Project><not closed");
        var solution = WriteSlnx("Broken");

        Names(UnityProjects.Select(solution, Skip(), out _)).Should().Equal("Broken");
    }

    [Test]
    public void Only_projects_the_solution_declares_are_considered()
    {
        WriteUnityMarkers();
        WriteProject("Game", @"Assets\G.cs");
        WriteProject("Leftover", @"Assets\L.cs");
        Directory.CreateDirectory(Path.Combine(_root, ".claude", "worktrees", "x"));
        File.WriteAllText(Path.Combine(_root, ".claude", "worktrees", "x", "Copy.csproj"),
            "<Project><ItemGroup><Compile Include=\"..\\..\\..\\Assets\\G.cs\" /></ItemGroup></Project>");
        var solution = WriteSlnx("Game");

        var selected = UnityProjects.Select(solution, Skip(), out var declared);

        declared.Should().Be(1);
        Names(selected).Should().Equal("Game");
    }

    [Test]
    public void Reads_both_sln_and_slnx()
    {
        WriteMixedProject();
        var sln = Path.Combine(_root, "Game.sln");
        File.WriteAllText(sln,
            "Microsoft Visual Studio Solution File, Format Version 12.00\n" +
            string.Concat(new[] { "Game", "Cached", "Embedded" }.Select((name, i) =>
                $"Project(\"{{9A19103F-16F7-4668-BE54-9A1E7A4F7556}}\") = \"{name}\", \"{name}.csproj\", \"{{{i + 1}2222222-2222-2222-2222-222222222222}}\"\nEndProject\n")));

        var selected = UnityProjects.Select(sln, Skip(), out var declared);

        declared.Should().Be(3);
        Names(selected).Should().Equal("Game");
    }

    [Test]
    public void A_source_with_non_ASCII_characters_is_matched_by_its_path()
    {
        WriteUnityMarkers();
        WriteProject("Spiel", @"Assets\Datei 'ü'.cs");
        var solution = WriteSlnx("Spiel");

        Names(UnityProjects.Select(solution, Skip(excludes: ["Assets/Datei 'ü'.cs"]), out _)).Should().BeEmpty();
        Names(UnityProjects.Select(solution, Skip(), out _)).Should().Equal("Spiel");
    }
}
