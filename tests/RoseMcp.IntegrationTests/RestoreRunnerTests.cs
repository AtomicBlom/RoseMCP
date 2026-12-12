using Microsoft.Extensions.Logging.Abstractions;

using RoseMcp.TestSupport;

namespace RoseMcp.IntegrationTests;

/// <summary>
/// Restore as the worker runs it before a load, against real <c>dotnet restore</c> processes.
/// </summary>
public sealed class RestoreRunnerTests
{
	/// <summary>
	/// A solution's restore stops at a project it cannot take -- a platform no SDK knows here, as a workload that is
	/// not installed does on a machine without it -- and writes every other project nothing. Restored on its own,
	/// each other project restores, so only the one that cannot is reported, and by name.
	/// <para>
	/// Good imports its settings through <c>$(SolutionDir)</c>, which a project restored on its own has only where
	/// the restore passes it: run without the solution's properties, Good fails its own restore as well, and both
	/// projects are reported where only one cannot restore. That Good's output was written by its own restore, and
	/// not by the solution's, is in the progress: a project the solution's restore had written is not restored again.
	/// </para>
	/// </summary>
	[Test]
	public async Task A_project_that_cannot_restore_leaves_only_itself_unrestored()
	{
		using var fixture = FixtureSolution.Copy("Unrestorable", "Unrestorable.slnx");
		var good = fixture.Path("Unrestorable", "Good", "Good.csproj");
		var unknown = fixture.Path("Unrestorable", "Unknown", "Unknown.csproj");
		var progress = new CapturingProgress();

		var report = await new RestoreRunner(NullLogger<RestoreRunner>.Instance).EnsureRestoredAsync(
			fixture.SolutionPath,
			[unknown, good],
			skip: false,
			TestContext.Current!.Execution.CancellationToken,
			progress);

		report.Ran.ShouldBeTrue();
		report.Succeeded.ShouldBe(false);
		report.Failed.ShouldBe(["Unknown.csproj"]);
		report.Unrestored.ShouldBe(["Unknown.csproj"]);
		report.Output.ShouldNotBeNull().ShouldContain("NETSDK1139", Case.Sensitive);

		progress.Reports.Select(entry => entry.Message).ShouldContain("Running dotnet restore on Good.csproj alone");
		RestoreRunner.HasNoRestoreOutput(good).ShouldBeFalse("the project that can restore was restored on its own");
	}

	/// <summary>
	/// Where every project the load takes restores on its own, the restore succeeded as far as the load is concerned,
	/// though the solution's did not: what failed it is not something the load reads. It says so in its reason
	/// rather than degrading the workspace over a project that is not there.
	/// </summary>
	[Test]
	public async Task Every_project_restored_on_its_own_is_a_restore_that_succeeded()
	{
		using var fixture = FixtureSolution.Copy("Unrestorable", "Unrestorable.slnx");
		var good = fixture.Path("Unrestorable", "Good", "Good.csproj");

		var report = await new RestoreRunner(NullLogger<RestoreRunner>.Instance).EnsureRestoredAsync(
			fixture.SolutionPath,
			[good],
			skip: false,
			TestContext.Current!.Execution.CancellationToken);

		report.Succeeded.ShouldBe(true);
		report.Failed.ShouldBeEmpty();
		report.Output.ShouldBeNull();
		report.Reason.ShouldContain("1 project was restored on its own, and it succeeded", Case.Sensitive);
		report.Reason.ShouldContain("Its errors also name Unknown.csproj, which this load does not take.", Case.Sensitive);
		RestoreRunner.HasNoRestoreOutput(good).ShouldBeFalse();
	}
}
