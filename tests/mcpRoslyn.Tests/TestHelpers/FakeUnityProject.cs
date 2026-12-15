namespace mcpRoslyn.Tests.TestHelpers;

/// <summary>
/// A Unity project laid out the way Unity writes one, with projects that load without Unity or a restore: SDK-style
/// <c>net10.0</c> with <c>EnableDefaultItems=false</c> and explicit <c>Compile</c> items, and no package references.
/// <c>Assets\Game.csproj</c> references the cached package <c>a@1</c>; <c>b@1</c> is referenced by nothing and
/// <c>Packages\c</c> is an embedded package.
/// </summary>
internal static class FakeUnityProject
{
    public static string Slnx(string root) => Path.Combine(root, "Game.slnx");

    /// <summary>Writes the Unity markers, the projects Game, A, B and C, and a .slnx declaring all four.</summary>
    public static void Write(string root)
    {
        Directory.CreateDirectory(Path.Combine(root, "ProjectSettings"));
        File.WriteAllText(Path.Combine(root, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion: 6000.6.8f1\n");
        WriteProject(root, @"Assets\Game.csproj", ["Game.cs"], references: [@"..\Library\PackageCache\a@1\A.csproj"]);
        WriteSource(root, @"Assets\Game.cs", "public class Game { public int Answer() => new A().Value; }");
        WriteProject(root, @"Library\PackageCache\a@1\A.csproj", ["A.cs"]);
        WriteSource(root, @"Library\PackageCache\a@1\A.cs", "public class A { public int Value => 1; }");
        WriteProject(root, @"Library\PackageCache\b@1\B.csproj", ["B.cs"]);
        WriteSource(root, @"Library\PackageCache\b@1\B.cs", "public class B { }");
        WriteProject(root, @"Packages\c\C.csproj", ["C.cs"]);
        WriteSource(root, @"Packages\c\C.cs", "public class C { }");
        WriteSlnx(root, @"Assets\Game.csproj", @"Library\PackageCache\a@1\A.csproj", @"Library\PackageCache\b@1\B.csproj", @"Packages\c\C.csproj");
    }

    /// <summary>Like <see cref="Write"/>, but the solution declares only package projects that nothing of one's own references.</summary>
    public static void WriteOnlyPackages(string root)
    {
        Write(root);
        File.Delete(Path.Combine(root, "Assets", "Game.csproj"));
        WriteSlnx(root, @"Library\PackageCache\b@1\B.csproj", @"Packages\c\C.csproj");
    }

    public static void WriteSlnx(string root, params string[] projects)
        => File.WriteAllText(Slnx(root),
            "<Solution>" + string.Concat(projects.Select(p => $"<Project Path=\"{p}\" />")) + "</Solution>");

    public static void WriteProject(string root, string relativePath, string[] sources, string[]? references = null)
    {
        var path = Path.Combine(root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path,
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework>" +
            "<EnableDefaultItems>false</EnableDefaultItems></PropertyGroup><ItemGroup>" +
            string.Concat(sources.Select(s => $"<Compile Include=\"{s}\" />")) +
            string.Concat((references ?? []).Select(r => $"<ProjectReference Include=\"{r}\" />")) +
            "</ItemGroup></Project>");
    }

    public static void WriteSource(string root, string relativePath, string code)
    {
        var path = Path.Combine(root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, code);
    }
}
