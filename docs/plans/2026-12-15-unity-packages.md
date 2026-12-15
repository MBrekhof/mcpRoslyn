# #6: `--unity-packages Skip`, load a Unity project's own code and what it references

Target path in the repo: `docs/plans/2026-12-15-unity-packages.md`.

**Issue:** #6. **Measured (2026-12-15, Roslyn 5.3.0 / `MSBuildWorkspace` outside the server, warm machine, each
run a fresh process):** Unity writes one `.csproj` per assembly, packages included, all into the solution it
generates. `Game.slnx` (Unity 6000.6) declares 120 projects. In 113 of them every `Compile` item is under
`Library\PackageCache\`; the user's own code is 7 projects, all under `Assets\`.

| Load | Projects loaded | `OpenSolutionAsync` | Warm-up (all compilations) | Own project's errors |
|---|---|---|---|---|
| Whole `.slnx` | 120 | 20.2–21.2 s (3 runs) | 11.5 s | 0 |
| Solution filter (`.slnf`) naming the 7 `Assets\` projects | 31 | 7.3–7.7 s (3 runs) | 7.8 s | 0 |
| `OpenProjectAsync` once per own project | 31 | 9.8–10.6 s (2 runs) | — | 0 |

The 31 are exactly the closure of the 7 over `ProjectReference`: `LoadSolutionInfoAsync` loads the projects that
requested projects reference, as source (`preferMetadataForReferencesOfDiscoveredProjects: false`). Nothing the own
code compiles against goes missing. `Game.Runtime` compiles with 0 errors either way (no CS0246 / CS0234 /
CS0012). Classifying the 120 `.csproj` files (XML read) took 141–185 ms.

Agents working in a Unity project navigate their own code, which is what is under `Assets\`. Packages are someone
else's code even when they can be edited. That covers an embedded package under `Packages\` and a local `file:`
package elsewhere on disk: either may be a third-party package taken in to patch. Packages are two thirds of the
load and two thirds of the warm-up, and in this project the load alone is over the client's 30 s connect timeout
(see `2026-12-15-initialize-before-load.md`). Code of one's own that lives in packages comes back in by an explicit pattern.

## Change

1. **Options.** `McpRoslynOptions` gains

   ```csharp
   /// <summary>Whether a Unity solution loads its package projects, or only own code and what it references (#6).</summary>
   public UnityPackages UnityPackages { get; init; } = UnityPackages.Load;
   /// <summary>Globs naming package sources that are own code too; full paths, or relative to the Unity project root (#6).</summary>
   public IReadOnlyList<string> UnityIncludes { get; init; } = [];
   /// <summary>Globs naming sources that are not own code, even under Assets\ or matching an include (#6).</summary>
   public IReadOnlyList<string> UnityExcludes { get; init; } = [];
   ```

   and, in the same file:

   ```csharp
   /// <summary>What a Unity solution does with its package projects (#6).</summary>
   public enum UnityPackages
   {
       /// <summary>Loads every project in the solution — what happens without the flag.</summary>
       Load,
       /// <summary>Loads only own code — under Assets\ or matching <see cref="McpRoslynOptions.UnityIncludes"/> — and what it references.</summary>
       Skip,
   }
   ```

2. **Arguments.** `ParseArgs` gets three cases:

   ```csharp
   case "--unity-packages" when i + 1 < args.Length:
       if (Enum.TryParse<UnityPackages>(args[++i], true, out var packages))
           unityPackages = packages;
       break;
   case "--unity-include" when i + 1 < args.Length:
       unityIncludes.Add(args[++i]);
       break;
   case "--unity-exclude" when i + 1 < args.Length:
       unityExcludes.Add(args[++i]);
       break;
   ```

   `--unity-packages` is read like `--log-level`: the value is case-insensitive, and an unknown value is ignored,
   so the default `Load` stays. `--unity-include` and `--unity-exclude` can be repeated, and they apply only with
   `--unity-packages Skip`. Otherwise they are ignored, and every project loads as before.

3. **Which projects.** A new `Workspace/UnityProjects.cs`, a static class like `SolutionDiscovery`:

   ```csharp
   /// <summary>
   /// The projects of a Unity solution to load (#6), or null when every project loads: --unity-packages is Load,
   /// or the solution's directory is not a Unity project.
   /// </summary>
   internal static IReadOnlyList<string>? Select(string solutionPath, McpRoslynOptions options, out int declared)
   ```

   - **Unity project:** the solution's directory holds `ProjectSettings\ProjectVersion.txt` and an `Assets\`
     directory. Unity writes the solution and every `.csproj` into that directory, and each `Compile` path is
     relative to it. In any other solution the options do nothing, so one user-level registration can carry them for
     every project.
   - **Candidates:** the `.csproj` paths the solution declares, read by the same parser `SolutionDiscovery.ProjectCount`
     uses. That becomes `internal static IReadOnlyList<string> ProjectPaths(FileInfo solution)`, and
     `ProjectCount` counts its `.csproj`/`.vbproj` entries as before. The directory is not scanned, so `.csproj` files
     the solution doesn't name are never considered. Examples are leftovers of an assembly Unity no longer builds, or
     copies under `.claude\worktrees\`. That is also why a project whose sources are all gone needs no rule of its
     own: Unity stops writing it into the solution.
   - **Own code**, judged per source file. Each `Compile` item's `Include` is read, matched on local name so an
     old-style project with the MSBuild namespace reads too, and resolved against the project's directory to a full
     path. A source is own code when all three hold:
     1. it is under `<root>\Assets\`, or it matches a `--unity-include` glob;
     2. it is not under `<root>\Library\PackageCache\`. Unity overwrites that folder, so an include can't bring it
        in. Without this, `C:/MyPackages/**` would also pull in every cached package of a project inside
        `C:\MyPackages`;
     3. it does not match a `--unity-exclude` glob. **An exclude wins over an include and over `Assets\`.**
   - **A project loads when at least one of its sources is own code.** A project mixing excluded and other sources
     still loads; a glob can't split a project. Asset-store code without an asmdef compiles into the same
     `Assembly-CSharp` as the game, so it stays. A project with no `Compile` item has nothing to navigate and is not
     loaded. A `.csproj` that can't be read is loaded, so MSBuild reports it the way it does today.
   - Whether a project is a package depends on where its sources are, not on its name: `unity-websocket-sharp.csproj`
     is a package by its sources, though nothing in its name says so. The path test doesn't depend on Unity's
     "Generate .csproj files for" settings, which differ per machine; those decide which package projects exist, and
     each one is still judged by its sources.
   - **Globs.** Globs are matched with `Microsoft.Extensions.FileSystemGlobbing.Matcher(StringComparison.OrdinalIgnoreCase)`.
     A fully qualified glob (`Path.IsPathFullyQualified`, the test `reload_workspace` uses on `solutionPath`) is
     matched against the source's full path: the matcher's root is `Path.GetPathRoot(glob)`, and the pattern is the
     rest. Any other glob is relative to the Unity project root. Both forms are needed. `C:/MyPackages/**` in a
     single user-level registration covers the example company's packages everywhere: as `file:` packages
     (`C:\MyPackages\Unity\Packages\com.example.core\...` seen from another project) and as embedded
     packages inside `C:\MyPackages\Unity` itself, which are the same paths. `Assets/ThirdParty/**` only means
     something relative to each project. `Microsoft.Extensions.FileSystemGlobbing` already ships with the server,
     through `Microsoft.Extensions.Hosting`; it becomes a direct `PackageReference` at the same version, so the
     build doesn't depend on a transitive dependency.

4. **Loading.** `LoadUnsafeAsync` calls `UnityProjects.Select(path, options, out var declared)`. When it returns a
   list, it writes a solution filter to `Path.Combine(Path.GetTempPath(), $"mcpRoslyn-{Guid.NewGuid():N}.slnf")`:

   ```json
   { "solution": { "path": "<full path of the .sln/.slnx>", "projects": ["<full .csproj path>", "..."] } }
   ```

   It opens that filter with `OpenSolutionAsync` and deletes it in a `finally`. Roslyn reads `.slnf` itself
   (`SolutionFileReader.SolutionFilterReader`): it replaces the filter with the solution it names, keeps the
   declared projects that are in the filter, and resolves their references as for any solution. So:
   - `Solution.FilePath` and `Generation.SolutionPath` are the `.slnx`, not the temp file (measured). `project_overview`,
     `reload_workspace` and WS-005 discovery see the solution they did before.
   - The filter goes to the temp directory, not next to the solution, so it never shows up in the user's repository
     or wakes the staleness watcher.
   - All selected projects go to one BuildHost session, which evaluates them in parallel. `OpenProjectAsync` per
     project starts a BuildHost session per call, adds the projects it finds to the workspace one call after another,
     and throws `ArgumentException` ("'Game.Tests.Runtime' is already part of the workspace") when a project
     the loop asks for was already loaded as a reference. It also measured 2–3 s slower and leaves
     `Solution.FilePath` null.
   - **An empty project list in a `.slnf` means no filter, so the whole solution loads** (`SolutionFileReader`:
     `if (!projectFilter.IsEmpty)`). When nothing is selected, the load fails instead, with
     `No project of <solution> is left to load: no source is under Assets\ or matches --unity-include, or every one
     matches --unity-exclude`. At startup that is WS-008's `WORKSPACE_NOT_LOADED`; on a reload, the serving generation
     keeps serving (WS-006).

5. **Reporting.** After the load, if fewer projects loaded than the solution declares, one load diagnostic records
   it:

   ```csharp
   new WorkspaceLoadDiagnostic("SkippedUnityPackages",
       $"Loaded {loaded} of the {declared} projects {Path.GetFileName(path)} declares (--unity-packages Skip); " +
       "package projects that loaded code references loaded with it.")
   ```

   It is one diagnostic per load, not one per skipped project: the game's solution would otherwise carry 89 entries into every
   `project_overview` and `reload_workspace` answer (PERF-002). `ProjectName` is null. `Reclassify` only rewrites
   `Failure`, so it is untouched, and `get_compilation_errors`' `LoadFailures` doesn't count it. `reload_workspace`
   returns it with its other diagnostics. The log line at Information names the count and the globs.

6. **Reloads and staleness.** `ReloadAsync` goes through `LoadUnsafeAsync`, so every reload classifies again. A
   `reload_workspace(solutionPath)` onto another Unity solution filters it; onto a non-Unity solution, it doesn't.
   `TrackStaleness` stamps the solution file and the loaded projects. When Unity adds an assembly, it rewrites the
   `.slnx`, so the warning names it, and the reload classifies the new project. ponytail: a skipped project's
   `.csproj` is not stamped. If one changes so that it would now load without the `.slnx` changing, the warning
   doesn't say so until the next reload.

`SolutionDiscovery` is unchanged: it picks which solution, and this change picks which of its projects.

## Tests

- `UnityProjectsTests` (new), in the shape of `SolutionDiscoveryTests`: a temp root per test (`SetUp`/`TearDown`).
  It holds `ProjectSettings\ProjectVersion.txt`, `Assets\`, `Packages\` and `Library\PackageCache\`, and a
  `.slnx`/`.sln` plus `.csproj` files written as text. Nothing is loaded.
  - `Select_returns_null_outside_a_Unity_project`, also when only one of the two markers exists.
  - `Select_returns_null_with_Load`, also when includes and excludes are given.
  - `Only_projects_with_a_source_under_Assets_are_kept_by_default`: a cached package (also one whose name gives no
    sign of a package, `unity-websocket-sharp`), an embedded package, and a project whose sources are at an absolute
    path outside the root (a `file:` package) are skipped. A mixed `Assets` + `PackageCache` project is kept.
  - `An_include_keeps_an_embedded_or_local_package`: the same embedded and `file:` packages, kept by a relative glob
    (`Packages/c/**`) and by a fully qualified one (the temp root's full path + `/**`).
  - `An_include_never_brings_in_the_package_cache`: a fully qualified include covering the whole root still skips
    `Library\PackageCache\`.
  - `An_exclude_wins_over_an_include_and_over_Assets`: a project whose every source is under `Assets\ThirdParty\`
    and also matches an include is skipped. A project with one `Assets\Game\` source besides them is kept.
  - `A_project_with_no_source_is_skipped`.
  - `Only_projects_the_solution_declares_are_considered`: a `.csproj` in the root that the solution doesn't name,
    and one under `.claude\worktrees\x\`.
  - `Reads_both_sln_and_slnx`.
- `SolutionDiscoveryTests`: `ProjectPaths` returns the declared paths. The existing `ProjectCount` tests stay
  unchanged.
- `WorkspaceServiceTests`, against a fake Unity layout whose projects load without Unity. Each one is SDK-style
  `net10.0` with `EnableDefaultItems=false` and explicit `Compile` items, the way Unity writes them, and no package
  references (as `McpProtocolTests.WriteSolution`). `Assets\Game.csproj` references `Library\PackageCache\a@1\A.csproj`.
  `Library\PackageCache\b@1\B.csproj` is referenced by nothing, and `Packages\c\C.csproj` is embedded.
  - `Skip_loads_own_code_and_what_it_references`: 2 projects (Game, A). `Solution.FilePath` and
    `SolutionPath` are the `.slnx`. There is one `SkippedUnityPackages` diagnostic, and no `.slnf` is left in the
    solution directory.
  - `An_included_package_loads_with_own_code`: with `--unity-include Packages/c/**`, 3 projects.
  - `The_options_do_nothing_outside_a_Unity_project`: the fixture `TestSolution` with `UnityPackages.Skip` loads its
    4 projects and has no `SkippedUnityPackages` diagnostic.
  - `A_filter_that_leaves_nothing_fails_the_load_instead_of_loading_everything`: only package projects. Startup
    answers `WORKSPACE_NOT_LOADED` naming the filter; on a reload, the serving generation keeps serving.
  - `A_reload_classifies_again`: a project is added to the `.slnx` and its `.csproj` written. The warning names the
    `.slnx`, and after `ReloadAsync` the new project is loaded.
- `McpProtocolTests`: `Unity_packages_skip_over_stdio`. The exe is started with `--unity-packages skip
  --unity-include Packages/c/**` on the fake layout, and `project_overview` lists Game, A and C. This is the one test
  that runs `ParseArgs`, so it also covers the case-insensitive value.
- The full suite stays green with 0 warnings.

## Docs

- README "CLI arguments" table, three rows after `--log-file`:
  - `| --unity-packages <mode> | No | In a Unity project (ProjectSettings\ProjectVersion.txt and Assets\ beside the
    solution): Load (default) loads every project; Skip loads only own code — projects with a source under Assets\
    or matching --unity-include — plus the projects it references. Ignored in other solutions, so it can go in a
    user-level registration. |`
  - `| --unity-include <glob> | No | With --unity-packages Skip, sources that are own code too, e.g. your own
    embedded or file: packages (C:/MyPackages/**). A full path, or relative to the Unity project root. Never matches
    Library\PackageCache. Repeatable. |`
  - `| --unity-exclude <glob> | No | With --unity-packages Skip, sources that are not own code, even under Assets\ or
    matching --unity-include (e.g. Assets/ThirdParty/**); a project with no source left is not loaded. Repeatable. |`
- README "Workspace diagnostics" `Kind` table: a `SkippedUnityPackages` row: "`--unity-packages Skip` left projects of
  a Unity solution unloaded; the message says how many."
- README "Wiring into Claude Code": one example with
  `"args": ["--unity-packages", "Skip", "--unity-include", "C:/MyPackages/**"]`. README "Status" test count; a "Latest
  sessions" line.
- `ARCHITECTURE.md` "Which solution (WS-005)" paragraph, a sentence after it: "Which of its projects (#6): with
  `--unity-packages Skip` in a Unity project, `UnityProjects.Select` keeps the declared `.csproj` files with a
  `Compile` source that is own code — under `Assets\` or matching `--unity-include`, never under
  `Library\PackageCache`, and not matching `--unity-exclude`, which wins — and the load opens a temporary `.slnf`
  naming them; Roslyn loads their project references with them, and the generation still reports the `.slnx` as its
  solution." "Process lifecycle" step 2 lists the new arguments. The `Kind` list gains `SkippedUnityPackages`.
- `CHANGELOG.md`, under `## Unreleased (after v1.4.0)`: "- **#6** `--unity-packages Skip` loads only a Unity
  project's own code (`Assets\`, plus `--unity-include` globs) and the packages it references, and `--unity-exclude`
  leaves out code such as third-party assets: 120 → 31 projects and ~21 s → ~7.5 s on a Unity 6 game."
