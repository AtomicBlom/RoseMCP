using Microsoft.Extensions.Logging.Abstractions;

using RoseMcp.Contracts;
using RoseMcp.TestSupport;

namespace RoseMcp.IntegrationTests;

/// <summary>
/// Status is what a caller consults to decide whether to trust everything else, so a field it
/// cannot fill is worse than a field it does not have.
/// </summary>
public sealed class WorkspaceStatusTests
{
	/// <summary>
	/// These three belong to the load, not to the snapshot status re-describes, and were dropped on
	/// the way through -- every status answer reported a load time of zero, no restore and no load
	/// diagnostics, on every solution.
	/// <para>
	/// The restore one was not merely missing. A failed restore reaches degradedReasons only through
	/// that field, so with nothing to read the workspace called itself healthy in exactly the
	/// situation it exists to warn about.
	/// </para>
	/// </summary>
	[Test]
	public async Task Status_still_knows_what_the_load_cost_and_how_it_went()
	{
		using var fixture = FixtureSolution.Copy("Simple", "Simple.sln");
		await using var host = Host(fixture);

		await host.StartAsync(TestContext.Current!.Execution.CancellationToken);
		var status = await host.GetStatusAsync(TestContext.Current!.Execution.CancellationToken);

		status.LoadSeconds.ShouldBeGreaterThan(0, "a load that took no time did not happen");
		status.Restore.ShouldNotBeNull();
	}

	/// <summary>
	/// Null meant "did not multi-target" and was read as "has no framework", which is the signature
	/// of a solution loaded under a configuration it does not declare. A permanent false alarm on
	/// the one signal worth trusting.
	/// </summary>
	[Test]
	public async Task Every_project_reports_the_framework_it_was_built_for()
	{
		using var fixture = FixtureSolution.Copy("Simple", "Simple.sln");
		await using var host = Host(fixture);

		await host.StartAsync(TestContext.Current!.Execution.CancellationToken);
		var status = await host.GetStatusAsync(TestContext.Current!.Execution.CancellationToken);

		status.Projects.ShouldNotBeEmpty();
		foreach (var project in status.Projects)
		{
			string.IsNullOrWhiteSpace(project.TargetFramework).ShouldBeFalse(
						"every project reports the framework it was built for");
		}
	}

	/// <summary>
	/// A project with no XAML framework and markup under it warns that its code-behind reports errors nothing stood
	/// in for -- but only where it has code-behind. Markup whose class the project does not declare is not the
	/// project's to build, as a test project's fixtures for builds of their own are not, and warning about it would
	/// mark a healthy project degraded. The count is worked out on every call, so code-behind written beside the
	/// markup raises the warning at the next one.
	/// </summary>
	[Test]
	public async Task Markup_the_project_has_no_code_behind_for_is_not_a_missing_dialect()
	{
		var token = TestContext.Current!.Execution.CancellationToken;
		using var fixture = FixtureSolution.Copy("Simple", "Simple.sln");

		var fixtures = fixture.Path("Simple", "Core", "Fixtures", "Elsewhere");
		Directory.CreateDirectory(fixtures);
		await File.WriteAllTextAsync(Path.Combine(fixtures, "View.xaml"), ViewMarkup, token);

		await using var host = Host(fixture);
		await host.StartAsync(token);

		var before = await host.GetStatusAsync(token);
		before.Projects.Single(project => project.Name == "Core").XamlMarkupCount.ShouldBe(1);
		before.Health.ShouldNotContain(reason => reason.Kind == ReasonKinds.XamlNoDialect);

		await File.WriteAllTextAsync(Path.Combine(fixtures, "View.xaml.cs"), ViewCodeBehind, token);

		(await host.GetStatusAsync(token)).Health.ShouldContain(reason => reason.Kind == ReasonKinds.XamlNoDialect
			&& reason.Projects.Contains("Core"));
	}

	/// <summary>
	/// Markup that names no class with <c>x:Class</c> has no code-behind to report false errors, so it raises nothing,
	/// though no dialect was chosen for it. Its count needs no compilation, and leaving it unworked would keep the
	/// warning.
	/// </summary>
	[Test]
	public async Task Markup_naming_no_class_is_not_a_missing_dialect()
	{
		var token = TestContext.Current!.Execution.CancellationToken;
		using var fixture = FixtureSolution.Copy("Simple", "Simple.sln");

		var resources = fixture.Path("Simple", "Core", "Resources");
		Directory.CreateDirectory(resources);
		await File.WriteAllTextAsync(Path.Combine(resources, "Theme.xaml"), "<Panel xmlns=\"https://example.invalid/ui\" />", token);

		await using var host = Host(fixture);
		await host.StartAsync(token);
		var status = await host.GetStatusAsync(token);

		status.Projects.Single(project => project.Name == "Core").XamlMarkupCount.ShouldBe(1);
		status.Health.ShouldNotContain(reason => reason.Kind == ReasonKinds.XamlNoDialect);
	}

	/// <summary>
	/// The shape the warning was wrong about: a test project holding markup fixtures with their code-behind, each built
	/// by a build of its own, and a <c>Compile Remove</c> keeping that code out of the project. The markup is still
	/// globbed, but nothing the project compiles declares its class, so nothing reports false errors.
	/// </summary>
	[Test]
	public async Task Fixtures_the_project_removes_from_its_compile_items_are_not_a_missing_dialect()
	{
		var token = TestContext.Current!.Execution.CancellationToken;
		using var fixture = FixtureSolution.Copy("Simple", "Simple.sln");

		var project = fixture.Path("Simple", "Core", "Core.csproj");
		var text = await File.ReadAllTextAsync(project, token);
		await File.WriteAllTextAsync(
			project,
			text.Replace("</Project>", "  <ItemGroup>\n    <Compile Remove=\"Fixtures\\**\" />\n  </ItemGroup>\n</Project>", StringComparison.Ordinal),
			token);

		var fixtures = fixture.Path("Simple", "Core", "Fixtures", "Elsewhere");
		Directory.CreateDirectory(fixtures);
		await File.WriteAllTextAsync(Path.Combine(fixtures, "View.xaml"), ViewMarkup, token);
		await File.WriteAllTextAsync(Path.Combine(fixtures, "View.xaml.cs"), ViewCodeBehind, token);

		await using var host = Host(fixture);
		await host.StartAsync(token);
		var status = await host.GetStatusAsync(token);

		status.Projects.Single(core => core.Name == "Core").XamlMarkupCount.ShouldBe(1);
		status.Health.ShouldNotContain(reason => reason.Kind == ReasonKinds.XamlNoDialect);
	}

	/// <summary>
	/// MSBuild calls it a Failure when NuGet's vulnerability audit cannot reach its feed, naming
	/// projects that went on to compile perfectly. Blaming them for it marked most of a solution as
	/// failed, and a workspace that is always degraded says nothing.
	/// </summary>
	[Test]
	public async Task A_project_that_resolved_its_references_is_not_called_a_failure()
	{
		using var fixture = FixtureSolution.Copy("Simple", "Simple.sln");
		await using var host = Host(fixture);

		await host.StartAsync(TestContext.Current!.Execution.CancellationToken);
		var status = await host.GetStatusAsync(TestContext.Current!.Execution.CancellationToken);

		foreach (var project in status.Projects)
		{
			project.LoadedSuccessfully.ShouldBeTrue();
		}
		status.DegradedReasons.ShouldNotContain(reason => reason.Contains("did not load", StringComparison.Ordinal));
	}

	/// <summary>
	/// A project the design-time build loads and this worker's own MSBuild cannot evaluate is the shape of a
	/// worker that has lost its SDK: the build host is a process of its own and still loads everything, so
	/// nothing else in the status says anything is wrong. The load's report has to say so, and so does every
	/// status after it, which re-describes the snapshot and would drop a fact that belongs to the load.
	/// <para>
	/// The project chooses an SDK that does not exist only where neither the design-time build's nor
	/// restore's property is set, which is exactly the worker's own evaluation.
	/// </para>
	/// </summary>
	[Test]
	public async Task A_project_the_worker_cannot_evaluate_degrades_the_load_and_every_status_after_it()
	{
		var token = TestContext.Current!.Execution.CancellationToken;
		using var fixture = FixtureSolution.Copy("Simple", "Simple.sln");

		await File.WriteAllTextAsync(fixture.Path("Simple", "Core", "Core.csproj"), UnevaluableHere, token);

		var loader = new SolutionLoader(
			new RestoreRunner(NullLogger<RestoreRunner>.Instance),
			new ShadowCopyAnalyzerAssemblyLoader(NullLogger<ShadowCopyAnalyzerAssemblyLoader>.Instance),
			NullLogger<SolutionLoader>.Instance);

		var load = await loader.LoadAsync(new WorkerOptions { SolutionPath = fixture.SolutionPath }, token);
		load.Workspace.Dispose();

		load.Report.Projects.ShouldAllBe(project => project.LoadedSuccessfully, "the design-time build loads Core");
		load.Report.State.ShouldBe(WorkspaceState.Degraded);
		load.Report.EvaluationFailures.Select(failure => Path.GetFileName(failure.Project)).ShouldBe(["Core.csproj"]);
		load.Report.EvaluationFailures[0].NamesSdk.ShouldBeTrue();
		load.Report.DegradedReasons.ShouldContain(
			reason => reason.StartsWith("1 project that names an SDK could not be evaluated", StringComparison.Ordinal));

		await using var host = Host(fixture);
		await host.StartAsync(token);

		var first = await host.GetStatusAsync(token);
		var later = await host.GetStatusAsync(token);

		foreach (var status in new[] { first, later })
		{
			status.State.ShouldBe(WorkspaceState.Degraded);
			status.EvaluationFailures.Count.ShouldBe(1);
			status.DegradedReasons.ShouldContain(reason => reason.Contains("Core", StringComparison.Ordinal)
				&& reason.Contains("could not be evaluated", StringComparison.Ordinal));
		}
	}

	/// <summary>
	/// A tool call that failed to load an assembly for the worker's own code leaves a worker that fails that
	/// tool on every call while diagnostics and status answer normally. Status has to stop calling it healthy,
	/// and keep saying so: the fault belongs to the process, not to any one status call.
	/// </summary>
	[Test]
	public async Task An_assembly_a_tool_could_not_load_degrades_every_status_after_it()
	{
		var token = TestContext.Current!.Execution.CancellationToken;
		using var fixture = FixtureSolution.Copy("Simple", "Simple.sln");
		await using var host = Host(fixture);

		await host.StartAsync(token);
		(await host.GetStatusAsync(token)).DegradedReasons.ShouldNotContain(
			reason => reason.Contains("could not load", StringComparison.Ordinal));

		host.RecordAssemblyLoadFault(new AssemblyLoadFault
		{
			Assembly = "System.IO.Compression",
			Tool = "rose_find_references",
			Message = "Could not load file or assembly 'System.IO.Compression, Version=10.0.0.0'.",
			RuntimeDirectoryMissing = false,
		});

		foreach (var _ in Enumerable.Range(0, 2))
		{
			var status = await host.GetStatusAsync(token);

			status.State.ShouldBe(WorkspaceState.Degraded);
			status.DegradedReasons.ShouldContain(reason =>
				reason.Contains("System.IO.Compression (rose_find_references)", StringComparison.Ordinal)
				&& reason.Contains("rose_workspace_reload starts a fresh worker", StringComparison.Ordinal));
		}
	}

	/// <summary>
	/// A read cannot report what its workspace could not see, so a read from a degraded workspace says so, once
	/// -- including for a fault no status call has described yet, which is when a clean answer is least to be
	/// trusted. Status lists the reasons itself and a write's verdict is its own compile, so neither carries it.
	/// </summary>
	[Test]
	public async Task A_read_from_a_degraded_workspace_says_so_and_status_and_writes_do_not()
	{
		const string Degraded = "This workspace is degraded";
		var token = TestContext.Current!.Execution.CancellationToken;
		using var fixture = FixtureSolution.Copy("Simple", "Simple.sln");
		await using var host = Host(fixture);

		await host.StartAsync(token);
		(await host.ReadAsync(token)).Notices.ShouldNotContain(
			notice => notice.StartsWith(Degraded, StringComparison.Ordinal), "a healthy workspace says nothing");

		host.RecordAssemblyLoadFault(new AssemblyLoadFault
		{
			Assembly = "System.IO.Compression",
			Tool = "rose_find_references",
			Message = "Could not load file or assembly 'System.IO.Compression, Version=10.0.0.0'.",
			RuntimeDirectoryMissing = false,
		});

		var snapshot = await host.ReadAsync(token);
		var notice = snapshot.Notices[0];
		notice.ShouldStartWith(Degraded, Case.Sensitive);
		notice.ShouldContain("System.IO.Compression (rose_find_references)", Case.Sensitive);
		snapshot.Notices.Count(candidate => candidate.StartsWith(Degraded, StringComparison.Ordinal)).ShouldBe(1);

		var diagnostics = await new DiagnosticsService(NullLogger<DiagnosticsService>.Instance)
			.AnalyseAsync(snapshot, new DiagnosticsRequest(), token);
		diagnostics.Notices.Count(candidate => candidate == notice).ShouldBe(1);

		var status = await host.GetStatusAsync(token);
		status.State.ShouldBe(WorkspaceState.Degraded);
		status.Notices.ShouldNotContain(candidate => candidate.StartsWith(Degraded, StringComparison.Ordinal));

		(await host.ReadAsync(token)).Notices.ShouldContain(notice, "a status call's description is what the next read reads");

		var session = await host.SessionAsync();
		var seenByWrite = await session.MutateAsync(
			(writing, _) => Task.FromResult(new MutationResult<IReadOnlyList<string>>(writing.Notices, null)),
			token);
		seenByWrite.ShouldNotContain(candidate => candidate.StartsWith(Degraded, StringComparison.Ordinal));
	}

	/// <summary>
	/// A load that is degraded on its own says so on the first read, before any status call has described it,
	/// and stops saying so once a reload fixes it -- even though a status call described the broken load in
	/// between, since that description belongs to a load that is gone.
	/// </summary>
	[Test]
	public async Task A_read_says_what_its_own_load_found_and_forgets_it_when_a_reload_fixes_it()
	{
		const string Degraded = "This workspace is degraded";
		var token = TestContext.Current!.Execution.CancellationToken;
		using var fixture = FixtureSolution.Copy("Simple", "Simple.sln");
		var core = fixture.Path("Simple", "Core", "Core.csproj");
		var healthy = await File.ReadAllTextAsync(core, token);

		await File.WriteAllTextAsync(core, UnevaluableHere, token);
		await using var host = Host(fixture);
		await host.StartAsync(token);

		var first = await host.ReadAsync(token);
		first.Notices[0].ShouldStartWith(Degraded, Case.Sensitive);
		first.Notices[0].ShouldContain("1 project that names an SDK could not be evaluated", Case.Sensitive);

		(await host.GetStatusAsync(token)).State.ShouldBe(WorkspaceState.Degraded);

		await File.WriteAllTextAsync(core, healthy, token);

		var repaired = await host.ReadAsync(token);
		repaired.Notices.ShouldContain(notice => notice.Contains("reloaded", StringComparison.OrdinalIgnoreCase));
		repaired.Notices.ShouldNotContain(notice => notice.StartsWith(Degraded, StringComparison.Ordinal));
	}

	/// <summary>
	/// A project the design-time build loads and this worker's own MSBuild cannot evaluate: it chooses an SDK
	/// that does not exist only where neither the design-time build's nor restore's property is set, which is
	/// exactly the worker's own evaluation.
	/// </summary>
	private const string UnevaluableHere = """
		<Project>
		  <PropertyGroup>
		    <InWorkerEvaluation>true</InWorkerEvaluation>
		    <InWorkerEvaluation Condition="'$(DesignTimeBuild)' == 'true' or '$(MSBuildIsRestoring)' == 'true' or '$(ExcludeRestorePackageImports)' == 'true'">false</InWorkerEvaluation>
		  </PropertyGroup>
		  <Import Project="Sdk.props" Sdk="RoseMcp.Fixture.Missing.Sdk" Condition="'$(InWorkerEvaluation)' == 'true'" />
		  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" Condition="'$(InWorkerEvaluation)' != 'true'" />
		  <PropertyGroup>
		    <TargetFramework>net10.0</TargetFramework>
		    <Nullable>enable</Nullable>
		    <ImplicitUsings>enable</ImplicitUsings>
		  </PropertyGroup>
		  <Import Project="Sdk.targets" Sdk="Microsoft.NET.Sdk" Condition="'$(InWorkerEvaluation)' != 'true'" />
		</Project>
		""";

	/// <summary>Markup in a namespace no stub dialect knows, naming a class nothing else builds.</summary>
	private const string ViewMarkup =
		"<Panel xmlns=\"https://example.invalid/ui\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" x:Class=\"Elsewhere.View\" />";

	/// <summary>The code-behind for <see cref="ViewMarkup"/>, calling the <c>InitializeComponent</c> nothing writes.</summary>
	private const string ViewCodeBehind = "namespace Elsewhere;\n\npublic partial class View\n{\n\tpublic View() => InitializeComponent();\n}\n";

	private static WorkspaceHost Host(FixtureSolution fixture) => new(
		new WorkerOptions { SolutionPath = fixture.SolutionPath },
		new SolutionLoader(
			new RestoreRunner(NullLogger<RestoreRunner>.Instance),
			new ShadowCopyAnalyzerAssemblyLoader(NullLogger<ShadowCopyAnalyzerAssemblyLoader>.Instance),
			NullLogger<SolutionLoader>.Instance),
		new SharedWorkProgress(),
		NullLoggerFactory.Instance,
		new NeverStops(),
		NullLogger<WorkspaceHost>.Instance);
}
