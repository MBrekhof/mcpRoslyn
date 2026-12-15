# #6: answer `initialize` before the solution loads

Target path in the repo: `docs/plans/2026-12-15-initialize-before-load.md`.

**Issue:** #6. **Measured (2026-12-11..15, published exe `198dd72`, Unity 6000.6 project, `Game.slnx`, 120
projects):** `initialize` answers after 31–44 s. Claude Code's MCP connect timeout (`MCP_TIMEOUT`) defaults to
30 000 ms, so the client gives up first and the server shows as failed (`MCP server mcpRoslyn connection timed out
after 30000ms`). `MSBuildWorkspace.OpenSolutionAsync` on the same solution, outside the server, takes 20.2–21.2 s
on a warm machine (3 runs); the rest is process start, BuildHost start and the first, cold evaluation.

Path: `Program.cs:28` registers `WorkspaceLoaderHostedService` before `AddMcpServer().WithStdioServerTransport()`
(30–36), and its `StartAsync` is `ws.LoadAsync(ct)` (98). The generic host starts hosted services one after another
and awaits each `StartAsync`, so the SDK's stdio hosted service starts reading only once the whole solution has
loaded. The `initialize` request sits unread in stdin until then.

The v1 design assumed this was fine: "Cold start ... expected 5–30 s" and `WORKSPACE_NOT_LOADED` — "startup hasn't
completed (rare; eager load makes this nearly impossible)" (`2026-05-15-mcproslyn-design.md:55,230,281`). 30 s is
now the client's limit, not a comfortable upper bound. WS-008 already made "server up, no solution yet" an ordinary
state that every tool reports; this change lets the server be in that state while the load is still running.

## Change

1. `WorkspaceLoaderHostedService` derives from `BackgroundService` and loads in `ExecuteAsync(stoppingToken)`. Since
   .NET 10, `BackgroundService.StartAsync` runs all of `ExecuteAsync` through `Task.Run` and returns a completed task
   (Microsoft Learn, ".NET 10 breaking change: BackgroundService runs all of ExecuteAsync as a Task"; also
   `BackgroundService.cs` on dotnet/runtime `release/10.0`). Before .NET 10 the synchronous part of `ExecuteAsync`
   ran inside `StartAsync`. Here that part is short anyway: `LoadAsync` awaits the gate, then
   `OpenSolutionAsync`. The server targets `net10.0` (`mcpRoslyn.csproj`) and references
   `Microsoft.Extensions.Hosting` 10.0.8, so the .NET 10 behaviour is the one that applies. The host goes on to start
   the stdio transport at once, and `initialize` is answered while the solution loads.
   `StopAsync` cancels `stoppingToken`, which `LoadAsync` already treats as the caller's cancellation: thrown, not
   recorded as a startup failure (WS-008). Nothing else throws out of `LoadAsync`, so the host's
   `BackgroundServiceExceptionBehavior.StopHost` is never reached.

   ```csharp
   internal sealed class WorkspaceLoaderHostedService(IWorkspaceService ws) : BackgroundService
   {
       protected override Task ExecuteAsync(CancellationToken stoppingToken) => ws.LoadAsync(stoppingToken);
   }
   ```

2. `WorkspaceService` gets `private readonly TaskCompletionSource _startupLoad = new(TaskCreationOptions.RunContinuationsAsynchronously);`.
   `LoadAsync` completes it in its `finally`, after releasing the gate — on success, on a recorded failure and on
   cancellation alike. It never faults: a failure stays in `_startupFailure` and reaches callers through
   `NotLoaded()` as today.

3. `IWorkspaceService.StartupLoadTask` exposes `_startupLoad.Task`, next to `WarmupTask`:

   ```csharp
   /// <summary>
   /// Completes when the startup <see cref="LoadAsync"/> has ended — loaded, failed or cancelled. It never faults:
   /// a failure is what <c>WORKSPACE_NOT_LOADED</c> reports (WS-008). Every other entry point waits for it, so a call
   /// made while the solution is still loading answers once it has loaded instead of failing (#6).
   /// </summary>
   Task StartupLoadTask { get; }
   ```

4. Every public entry point except `LoadAsync` first awaits `_startupLoad.Task.WaitAsync(ct)`:
   `GetFreshSolutionAsync`, `GetFreshSolutionWithDiagnosticsAsync`, `GetIndexedSolutionAsync` and `ReloadAsync`.
   - `GetIndexedSolutionAsync` is the one that needs it most: it reads `_current` without the gate (267), so a call
     arriving during the load threw `Workspace not loaded.` at once, while the gated paths happened to queue behind
     the gate `LoadAsync` holds. The gated paths need it too: a call that takes the gate before `LoadAsync` does
     (both start at the same moment now) found nothing published.
   - After the wait the existing checks run unchanged. A failed startup answers `WORKSPACE_NOT_LOADED` naming the
     cause; a cancelled one `Workspace not loaded.` (only reachable during shutdown).
   - The wait takes the caller's token, so a cancelled tool call stops waiting.
   - `SymbolIndex` / `InvocationIndex` (258, 261) stay as they are. They are for tests that awaited `WarmupTask`.
   - `StaleReasons`, `Diagnostics`, `LoadedProjectCount` and `SolutionPath` don't wait. They read the published
     generation without the gate already, and answer empty until one is published.

5. `ToolBase.ExecuteAsync` awaits `workspace.StartupLoadTask.WaitAsync(ct)` before it reads `LoadCount`. Otherwise a
   call that waited for the startup load would see `LoadCount` move from 0 to 1 and warn "the workspace was reloaded
   while this call ran", which isn't true.

6. `reload_workspace` during the startup load waits for it (step 4), then reloads as it does today: the solution is
   evaluated a second time. Merging the two would save that load, but it would also need a separate path for a
   reload that asks for a different `solutionPath`, and nobody has asked for that yet. If the startup load failed, the
   reload is the WS-008 recovery path, unchanged.

7. Shutdown during the load: the host stops `WorkspaceLoaderHostedService` before the container disposes
   `WorkspaceService`. The load is cancelled, `_startupLoad` completes, waiting calls return, and `DisposeAsync` gets
   the gate. ponytail: if the host stops before `BackgroundService`'s `Task.Run` has started `ExecuteAsync`,
   `LoadAsync` never runs and `_startupLoad` never completes. Waiting calls then end only through their own tokens,
   and the process is already exiting.

No flag. The client-visible change is only *when* the first wait happens: in `initialize` (where the client's
connect timeout applies) or in the first tool call. The answers are the same, and every failure WS-008 reports is
reported in the same way.

What is lost: Claude Code shows the server's stderr only during `initialize` (README "CLI arguments"). Load timings
and MSBuild warnings now come after it, so they only reach `--log-file`. A load failure still reaches the agent as
`WORKSPACE_NOT_LOADED` with its cause.

Rejected: registering the loader after `AddMcpServer()` so the transport starts first. That depends on the order in
which the SDK registers its own hosted service, and the host's `StartAsync` would still block. It would also leave
step 4 to do anyway.

## Tests

- `WorkspaceServiceTests`, with a new test seam `internal Func<Task>? BeforeSolutionOpen` awaited in
  `LoadUnsafeAsync` before `OpenSolutionAsync`. It is the load-side counterpart of `BeforeIndexBuild`.
  - `Calls_made_during_the_startup_load_wait_for_it`: the seam is held, `LoadAsync` is started and not awaited.
    `GetFreshSolutionAsync`, `GetFreshSolutionWithDiagnosticsAsync` and `GetIndexedSolutionAsync` are not complete
    after 500 ms. Once the seam is released, they return the fixture's 4 projects.
  - `A_call_waiting_for_the_startup_load_honours_its_cancellation`: while the seam is held, a call with a cancelled
    token throws `OperationCanceledException`. The load then completes normally.
  - `A_startup_load_that_fails_answers_its_waiting_calls_with_the_cause`: a missing `.sln` path, seam held, a call
    waiting. On release the call throws `WorkspaceNotLoadedException` naming the path, the same as WS-008 without
    the wait.
  - `A_reload_during_the_startup_load_runs_after_it`: `ReloadAsync` is started while the seam is held. It completes
    after `LoadAsync`, and `LoadCount` is 2.
  - The existing `A_startup_cancelled_mid_load_throws_and_is_not_recorded_as_a_load_failure` gains one assertion: a
    call made afterwards answers `Workspace not loaded.` instead of waiting forever.
  - `The_loader_hosted_service_returns_before_the_load_finishes`: `new WorkspaceLoaderHostedService(sut).StartAsync`
    completes while the seam is held. `StopAsync` then cancels the load, and `StartupLoadTask` completes.
- `ToolTests/ProjectOverviewToolTests`: `A_call_during_the_startup_load_answers_without_a_reload_warning`. A
  `ProjectOverviewTool` is built over a `WorkspaceService` whose load is held. The call answers after release with
  4 projects and no `Warnings`.
- `McpProtocolTests`: `The_first_tool_call_after_initialize_waits_for_the_load`. The built exe is started on the
  fixture, and `project_overview` is called as soon as `McpClient.CreateAsync` returns. It answers 4 projects, with
  no `isError` and no warning. Over stdio, a test can't tell that `initialize` didn't wait. The hosted-service test
  above covers that.
- The full suite stays green with 0 warnings (239 tests before this change).

## Docs

- README "CLI arguments", `--log-file` row: "... only surfaces MCP stderr during the `initialize` handler, which now
  answers before the solution has loaded (#6), so load timings and MSBuild warnings only reach this file."
- README "Status" test count; a "Latest sessions" line.
- `ARCHITECTURE.md` "Process lifecycle" step 4: "`WorkspaceLoaderHostedService` (a `BackgroundService`) starts
  `WorkspaceService.LoadAsync` without blocking the host, so the MCP SDK answers `initialize` while the solution
  loads; every tool call waits for that load (`StartupLoadTask`) and then answers, or reports `WORKSPACE_NOT_LOADED`
  naming the cause (WS-008, #6)." Step 5 moves before step 4. Line 16, "Solution loaded once at startup", gets
  "in the background".
- `docs/plans/2026-05-15-mcproslyn-design.md:281`, after the `WORKSPACE_NOT_LOADED` line: "*(Superseded by #6: the
  load now runs in the background after `initialize`, and tools wait for it; this code now means the load failed.)*"
- `CHANGELOG.md`, under `## Unreleased (after v1.4.0)`: "- **#6** `initialize` answers before the solution has
  loaded, so a large solution no longer exceeds the client's connect timeout; the first tool call waits for the
  load instead."
