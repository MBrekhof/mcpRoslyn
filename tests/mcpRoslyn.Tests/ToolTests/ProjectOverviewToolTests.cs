using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using mcpRoslyn.Options;
using mcpRoslyn.Tests.TestHelpers;
using mcpRoslyn.Tools;
using mcpRoslyn.Workspace;
using NUnit.Framework;

namespace mcpRoslyn.Tests.ToolTests;

[TestFixture]
public sealed class ProjectOverviewToolTests
{
    [Test]
    public async Task Returns_all_four_fixture_projects()
    {
        await using var host = await TestHost.CreateAsync<ProjectOverviewTool>();
        var result = await host.Tool.InvokeAsync();

        result.Result.Should().NotBeNull();
        result.Result!.Projects.Should().HaveCount(4);
        result.Result.Projects.Select(p => p.Name)
            .Should().BeEquivalentTo(new[] { "TestLib", "TestApp", "TestWeb", "TestTests" });
    }

    [Test]
    public async Task A_call_during_the_startup_load_answers_without_a_reload_warning()
    {
        // The call waits for the startup load, so LoadCount moves from 0 to 1 while it runs; that is not a reload.
        await using var workspace = new WorkspaceService(
            new McpRoslynOptions { SolutionPath = FixturePaths.TestSolutionPath }, NullLogger<WorkspaceService>.Instance);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        workspace.BeforeSolutionOpen = () => release.Task;
        var tool = new ProjectOverviewTool(workspace, NullLogger<ProjectOverviewTool>.Instance);

        try
        {
            var load = workspace.LoadAsync();
            var call = tool.InvokeAsync();
            await Task.Delay(500);
            call.IsCompleted.Should().BeFalse("the solution is held unopened");

            release.SetResult();
            await load;
            var result = await call;
            result.Error.Should().BeNull();
            result.Result!.Projects.Should().HaveCount(4);
            result.Warnings.Should().BeNull();
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Test]
    public async Task TestWeb_lists_its_project_reference_to_TestLib()
    {
        await using var host = await TestHost.CreateAsync<ProjectOverviewTool>();
        var result = await host.Tool.InvokeAsync();
        var web = result.Result!.Projects.Single(p => p.Name == "TestWeb");
        web.ProjectReferences.Should().Contain("TestLib");
    }

    [Test]
    public async Task Reports_target_framework_and_IsPackable_from_csproj()
    {
        await using var host = await TestHost.CreateAsync<ProjectOverviewTool>();
        var result = await host.Tool.InvokeAsync();
        var projects = result.Result!.Projects;

        projects.Should().OnlyContain(p => p.TargetFramework == "net10.0");
        projects.Single(p => p.Name == "TestWeb").IsPackable.Should().BeFalse();
        projects.Single(p => p.Name == "TestLib").IsPackable.Should().BeNull(
            "TestLib.csproj declares no IsPackable, and the tool reports what the file says rather than guessing the SDK default");
    }

    [Test]
    public async Task TestTests_lists_xunit_abstractions_package()
    {
        await using var host = await TestHost.CreateAsync<ProjectOverviewTool>();
        var result = await host.Tool.InvokeAsync();
        var tests = result.Result!.Projects.Single(p => p.Name == "TestTests");
        tests.PackageReferences.Should().Contain(p => p.Name.Contains("xunit.abstractions"));
    }
}
