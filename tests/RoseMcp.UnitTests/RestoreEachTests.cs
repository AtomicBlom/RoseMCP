using Microsoft.Extensions.Logging.Abstractions;

namespace RoseMcp.UnitTests;

/// <summary>
/// What a restore does once the solution's has failed: which projects it then restores on their own, how it runs
/// each, and what it says about them.
/// <para>
/// Driven through a scripted restore rather than <c>dotnet restore</c>, because the decisions are about what a
/// restore answered -- a failure, a timeout, an unreachable source -- and a real process gives none of them on
/// demand. A scripted restore that succeeds writes the assets file a real one would, since what is restored is
/// read back from disk.
/// </para>
/// </summary>
public sealed class RestoreEachTests : IDisposable
{
	private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("rosemcp-restore-each-");

	public void Dispose() => _root.Delete(recursive: true);

	/// <summary>
	/// A project restored on its own runs as the solution's restore ran it: from the solution's folder, which decides
	/// the <c>global.json</c> that picks the SDK, and with the properties a solution build sets, without which a
	/// <c>Directory.Build.props</c> built on <c>$(SolutionDir)</c> fails every project the solution's restore passed.
	/// </summary>
	[Test]
	public async Task A_project_restored_on_its_own_runs_as_the_solutions_restore_does(CancellationToken cancellationToken)
	{
		var mobile = Project("Mobile");
		var core = Project("Core");
		var script = new Script(command => command.Target == mobile || command.Target == Solution
			? Failed(Error(mobile, "NETSDK1147"))
			: Restored(command));

		var report = await Runner(script).EnsureRestoredAsync(Solution, [mobile, core], skip: false, cancellationToken);

		var each = script.Commands.Skip(1).ToArray();
		each.Select(command => command.Target).ShouldBe([mobile, core]);
		each.ShouldAllBe(command => command.WorkingDirectory == _root.FullName);
		each.ShouldAllBe(command => command.Arguments.Contains($"-p:SolutionDir={_root.FullName}{Path.DirectorySeparatorChar}"));
		each.ShouldAllBe(command => command.Arguments.Contains($"-p:SolutionPath={Solution}"));
		each.ShouldAllBe(command => command.Arguments.Contains("-p:SolutionName=Shop"));

		report.Succeeded.ShouldBe(false);
		report.Failed.ShouldBe(["Mobile.csproj"]);
		report.FailedPaths.ShouldBe([Path.GetFullPath(mobile)], "by path, since two projects can share a file name");
		report.Unrestored.ShouldBe(["Mobile.csproj"]);
		report.Output.ShouldNotBeNull().ShouldStartWith("Mobile.csproj:");
		report.Output.ShouldContain("The solution's restore:", Case.Sensitive, "the solution's own output stays beside each project's");
	}

	/// <summary>
	/// A package source that cannot be reached fails every project alike, so the solution's restore saying so is
	/// enough: restoring each project on its own would only wait out the same failure once per project.
	/// </summary>
	[Test]
	public async Task An_unreachable_source_restores_no_project_on_its_own(CancellationToken cancellationToken)
	{
		var app = Project("App");
		var core = Project("Core");
		var script = new Script(_ => Failed(
			$"{app} : error NU1301: Unable to load the service index for source https://nowhere.invalid/v3/index.json."));

		var report = await Runner(script).EnsureRestoredAsync(Solution, [app, core], skip: false, cancellationToken);

		script.Commands.Select(command => command.Target).ShouldBe([Solution]);
		report.Succeeded.ShouldBe(false);
		report.Failed.ShouldBeEmpty("the failure is the solution's, not any project's");
		report.Reason.ShouldContain("NU1301", Case.Sensitive);
	}

	/// <summary>
	/// An error no project accounts for -- the solution file's own -- is one no project's restore can get past, so
	/// none is tried and the failure stays the solution's.
	/// </summary>
	[Test]
	public async Task An_error_no_project_accounts_for_restores_no_project_on_its_own(CancellationToken cancellationToken)
	{
		var app = Project("App");
		var script = new Script(_ => Failed($"{Solution} : error MSB5009: Error parsing the project section."));

		var report = await Runner(script).EnsureRestoredAsync(Solution, [app], skip: false, cancellationToken);

		script.Commands.Count.ShouldBe(1);
		report.Succeeded.ShouldBe(false);
		report.Failed.ShouldBeEmpty();
	}

	/// <summary>
	/// <c>dotnet restore</c> passes over a project naming no SDK and taking no PackageReference, writing it nothing, so restoring one on its own
	/// costs a restore on every load and changes nothing. It is not tried, the reason says so, and it stays
	/// unrestored for the unrestored reason to cover.
	/// </summary>
	[Test]
	public async Task A_project_naming_no_sdk_is_not_restored_on_its_own(CancellationToken cancellationToken)
	{
		var legacy = Project("Legacy", sdk: false);
		var core = Project("Core");
		var script = new Script(command => command.Target == Solution ? Failed(Error(core, "NU1101")) : Restored(command));

		var report = await Runner(script).EnsureRestoredAsync(Solution, [legacy, core], skip: false, cancellationToken);

		script.Commands.Select(command => command.Target).ShouldBe([Solution, core]);
		report.Succeeded.ShouldBe(true);
		report.Unrestored.ShouldBe(["Legacy.csproj"]);
		report.Reason.ShouldContain("naming no SDK and no PackageReference was not restored on its own", Case.Sensitive);
	}

	/// <summary>
	/// The project that broke the solution's restore can hold an assets file from a restore that once worked, newer
	/// than its inputs. Tried only if stale, it would never be tried, nothing would fail, and the restore would read
	/// as a success; an error naming it is enough to try it.
	/// </summary>
	[Test]
	public async Task A_project_an_error_names_is_restored_on_its_own_though_its_output_looks_fresh(CancellationToken cancellationToken)
	{
		var mobile = Project("Mobile", restored: true);
		var core = Project("Core");
		var script = new Script(command => command.Target == mobile || command.Target == Solution
			? Failed(Error(mobile, "NETSDK1147", targetsFile: true))
			: Restored(command));

		var report = await Runner(script).EnsureRestoredAsync(Solution, [mobile, core], skip: false, cancellationToken);

		script.Commands.Select(command => command.Target).ShouldBe([Solution, mobile, core]);
		report.Succeeded.ShouldBe(false);
		report.Failed.ShouldBe(["Mobile.csproj"]);
	}

	/// <summary>
	/// A project whose restore runs out of time failed to restore, which is that project's to report; it does not
	/// end the load, and the projects after it are still tried.
	/// </summary>
	[Test]
	public async Task A_project_restore_that_runs_out_of_time_is_that_projects_failure(CancellationToken cancellationToken)
	{
		var mobile = Project("Mobile");
		var core = Project("Core");
		var script = new Script(command =>
		{
			if (command.Target == Solution) return Failed(Error(mobile, "NETSDK1147"));
			if (command.Target == mobile) throw new OperationCanceledException();

			return Restored(command);
		});

		var report = await Runner(script).EnsureRestoredAsync(Solution, [mobile, core], skip: false, cancellationToken);

		script.Commands.Select(command => command.Target).ShouldBe([Solution, mobile, core]);
		report.Failed.ShouldBe(["Mobile.csproj"]);
		report.Output.ShouldNotBeNull().ShouldContain("Did not finish within", Case.Sensitive);
		RestoreRunner.HasNoRestoreOutput(core).ShouldBeFalse();
	}

	/// <summary>
	/// A project that cannot restore fails the solution's restore on every load, so the projects tried on their own
	/// stop at a budget rather than every load paying a restore per project. The ones not reached are named, and
	/// stay unrestored.
	/// <para>
	/// The budget is spent on a clock the scripted restore moves, not on the wall clock: a budget short enough to run
	/// out in a test can run out on a busy machine before the first project is tried.
	/// </para>
	/// </summary>
	[Test]
	public async Task Projects_are_restored_on_their_own_only_within_a_budget(CancellationToken cancellationToken)
	{
		var mobile = Project("Mobile");
		var core = Project("Core");
		var clock = new SteppedClock();
		var script = new Script(command =>
		{
			if (command.Target == Solution) return Failed(Error(mobile, "NETSDK1147"));

			clock.Advance(RestoreRunner.EachBudget + TimeSpan.FromSeconds(1));
			return Failed(Error(mobile, "NETSDK1147"));
		});

		var report = await Runner(script, clock).EnsureRestoredAsync(Solution, [mobile, core], skip: false, cancellationToken);

		script.Commands.Select(command => command.Target).ShouldBe([Solution, mobile]);
		report.Failed.ShouldBe(["Mobile.csproj"]);
		report.Unrestored.ShouldBe(["Mobile.csproj", "Core.csproj"]);
		report.Reason.ShouldContain("not restored within the 180 seconds", Case.Sensitive);
		report.Reason.ShouldContain("Core.csproj", Case.Sensitive);
	}

	/// <summary>
	/// The projects the solution's errors name are tried before the ones it only left stale. One of them broke the
	/// restore; tried in solution order, a slow project ahead of it can spend the budget, and the restore then
	/// blames the slow one while the cause is never tried.
	/// </summary>
	[Test]
	public async Task The_projects_the_errors_name_are_restored_first(CancellationToken cancellationToken)
	{
		var app = Project("App");
		var mobile = Project("Mobile");
		var clock = new SteppedClock();
		var script = new Script(command =>
		{
			if (command.Target == Solution) return Failed(Error(mobile, "NETSDK1147"));
			if (command.Target == mobile) return Takes(clock, command, TimeSpan.FromSeconds(1), () => Failed(Error(mobile, "NETSDK1147")));

			return Takes(clock, command, TimeSpan.FromSeconds(200), () => Restored(command));
		});

		var report = await Runner(script, clock).EnsureRestoredAsync(Solution, [app, mobile], skip: false, cancellationToken);

		script.Commands.Select(command => command.Target).ShouldBe([Solution, mobile, app]);
		report.Failed.ShouldBe(["Mobile.csproj"]);
		report.Unrestored.ShouldBe(["App.csproj", "Mobile.csproj"]);
	}

	/// <summary>
	/// The first project tried has a restore's whole timeout, not the budget: a restore that is slow and works is
	/// not cut off by a limit meant to bound the projects after it.
	/// </summary>
	[Test]
	public async Task The_first_project_tried_has_a_restores_whole_timeout(CancellationToken cancellationToken)
	{
		var mobile = Project("Mobile");
		var clock = new SteppedClock();
		var script = new Script(command => command.Target == Solution
			? Failed(Error(mobile, "NETSDK1147"))
			: Takes(clock, command, RestoreRunner.EachBudget + TimeSpan.FromSeconds(20), () => Restored(command)));

		var report = await Runner(script, clock).EnsureRestoredAsync(Solution, [mobile], skip: false, cancellationToken);

		report.Succeeded.ShouldBe(true);
		report.Failed.ShouldBeEmpty();
		report.Unrestored.ShouldBeEmpty();
	}

	/// <summary>
	/// A restore the budget stops is not reached rather than failed: that it had less time than a restore's own
	/// timeout is no evidence the project cannot restore, and the restore-failed reason would otherwise name it as a
	/// cause.
	/// </summary>
	[Test]
	public async Task A_restore_the_budget_stops_is_not_reached_rather_than_failed(CancellationToken cancellationToken)
	{
		var mobile = Project("Mobile");
		var core = Project("Core");
		var clock = new SteppedClock();
		var script = new Script(command =>
		{
			if (command.Target == Solution) return Failed(Error(mobile, "NETSDK1147"));
			if (command.Target == mobile) return Takes(clock, command, TimeSpan.FromSeconds(1), () => Failed(Error(mobile, "NETSDK1147")));

			return Takes(clock, command, RestoreRunner.EachBudget, () => Restored(command));
		});

		var report = await Runner(script, clock).EnsureRestoredAsync(Solution, [mobile, core], skip: false, cancellationToken);

		script.Commands.Select(command => command.Target).ShouldBe([Solution, mobile, core]);
		report.Failed.ShouldBe(["Mobile.csproj"]);
		report.Unrestored.ShouldBe(["Mobile.csproj", "Core.csproj"]);
		report.Output.ShouldNotBeNull().ShouldNotContain("Did not finish", Case.Sensitive);
		report.Reason.ShouldContain("1 project was not restored within the 180 seconds restoring projects on their own may take: Core.csproj.", Case.Sensitive);
	}

	/// <summary>
	/// A restore that leaves a project the budget never reached is no success, though every project it reached
	/// restored: that project's packages are still missing, and the solution's failure still stands for it.
	/// </summary>
	[Test]
	public async Task A_restore_that_leaves_a_project_unreached_did_not_succeed(CancellationToken cancellationToken)
	{
		var mobile = Project("Mobile");
		var core = Project("Core");
		var clock = new SteppedClock();
		var script = new Script(command => command.Target == Solution
			? Failed(Error(mobile, "NETSDK1147"))
			: Takes(clock, command, RestoreRunner.EachBudget + TimeSpan.FromSeconds(10), () => Restored(command)));

		var report = await Runner(script, clock).EnsureRestoredAsync(Solution, [mobile, core], skip: false, cancellationToken);

		script.Commands.Select(command => command.Target).ShouldBe([Solution, mobile]);
		report.Succeeded.ShouldBe(false);
		report.Failed.ShouldBeEmpty();
		report.Unrestored.ShouldBe(["Core.csproj"]);
	}

	/// <summary>
	/// A project naming no SDK is still restored by <c>dotnet restore</c> where it takes packages by
	/// <c>PackageReference</c>, so one the solution's restore left stale is tried like any other.
	/// </summary>
	[Test]
	public async Task A_project_naming_no_sdk_that_takes_packages_is_restored_on_its_own(CancellationToken cancellationToken)
	{
		var legacy = Project("Legacy", sdk: false, packages: true);
		var core = Project("Core");
		var script = new Script(command => command.Target == Solution ? Failed(Error(core, "NU1101")) : Restored(command));

		var report = await Runner(script).EnsureRestoredAsync(Solution, [legacy, core], skip: false, cancellationToken);

		script.Commands.Select(command => command.Target).ShouldBe([Solution, core, legacy]);
		report.Succeeded.ShouldBe(true);
		report.Reason.ShouldNotContain("naming no SDK", Case.Sensitive);
	}

	/// <summary>
	/// A project opened in place of a solution was the restore that failed, so there is no other restore to run on
	/// its own -- and running it again with solution properties pointing at the project's own folder would restore it
	/// as no load does.
	/// </summary>
	[Test]
	public async Task A_project_opened_as_the_solution_restores_nothing_on_its_own(CancellationToken cancellationToken)
	{
		var mobile = Project("Mobile");
		var script = new Script(_ => Failed(Error(mobile, "NETSDK1147")));

		var report = await new RestoreRunner(NullLogger<RestoreRunner>.Instance, script.RunAsync, RestoreRunner.EachBudget, TimeProvider.System)
			.EnsureRestoredAsync(mobile, [mobile], skip: false, cancellationToken);

		script.Commands.Select(command => command.Target).ShouldBe([mobile]);
		script.Commands.ShouldAllBe(command => !command.Arguments.Any(argument => argument.StartsWith("-p:Solution", StringComparison.Ordinal)));
		report.Succeeded.ShouldBe(false);
		report.Reason.ShouldContain("restored a project rather than a solution", Case.Sensitive);
	}

	/// <summary>
	/// A solution path holding <c>;</c> or <c>,</c> is passed whole: MSBuild's command line separates values on both,
	/// so unescaped the property is cut short or refused, and every project's restore fails on it.
	/// </summary>
	[Test]
	public void Solution_properties_keep_a_path_holding_separators_whole()
	{
		var solution = Path.Combine(_root.FullName, "a;b,c%d", "Shop.slnx");

		var properties = RestoreRunner.SolutionProperties(solution).ToArray();

		properties.ShouldContain($"-p:SolutionPath={Path.Combine(_root.FullName, "a%3Bb%2Cc%25d", "Shop.slnx")}");
		properties.ShouldAllBe(property => !property.Contains(';') && !property.Contains(','));
	}

	/// <summary>
	/// A solution's restore that failed with no error line at all says that, rather than naming an error no project
	/// accounts for, which reads as an error that was found.
	/// </summary>
	[Test]
	public async Task A_failure_with_no_error_line_says_so(CancellationToken cancellationToken)
	{
		var core = Project("Core");
		var script = new Script(_ => Failed("Something went wrong before any project was read."));

		var report = await Runner(script).EnsureRestoredAsync(Solution, [core], skip: false, cancellationToken);

		script.Commands.Select(command => command.Target).ShouldBe([Solution]);
		report.Reason.ShouldContain("has no error line saying what failed", Case.Sensitive);
		report.Reason.ShouldNotContain("no project accounts for", Case.Sensitive);
	}

	/// <summary>
	/// What the projects that failed printed is held under a ceiling, because it travels in every status answer;
	/// past it the projects left out are named rather than quoted, and that note is under the ceiling too. Tried
	/// over a spread of output widths, since whether the note would push past it depends on how close the sections
	/// that fit come to the ceiling.
	/// </summary>
	[Test]
	public async Task What_failed_projects_printed_is_held_under_a_ceiling(CancellationToken cancellationToken)
	{
		var projects = Enumerable.Range(1, 40).Select(index => Project($"Mobile{index}")).ToArray();

		for (var width = 150; width <= 400; width += 5)
		{
			var noise = string.Concat(Enumerable.Repeat($"{new string('x', width)}\n", 9));
			var script = new Script(command => command.Target == Solution
				? Failed(Error(projects[0], "NETSDK1147"))
				: Failed(noise + Error(command.Target, "NETSDK1147")));

			var report = await Runner(script).EnsureRestoredAsync(Solution, projects, skip: false, cancellationToken);

			report.Failed.Count.ShouldBe(40);
			var output = report.Output.ShouldNotBeNull();
			output.Length.ShouldBeLessThanOrEqualTo(RestoreRunner.OutputLimit, $"with lines {width} wide");
			output.ShouldStartWith("Mobile1.csproj:");
			output.ShouldContain("Left out to keep this short: ", Case.Sensitive);
			output.ShouldEndWith(" more.");
		}
	}

	/// <summary>
	/// Each error a restore printed names the project it was raised in, whether the project is the origin or follows
	/// an imported file in brackets with the framework it was evaluated for. An error raised in no project -- the
	/// solution file's own -- names none, and a warning is not an error.
	/// </summary>
	[Test]
	public void Each_error_names_the_project_it_was_raised_in()
	{
		var mobile = Project("Mobile");
		var core = Project("Core");

		var output = string.Join('\n',
			"  Determining projects to restore...",
			$"{core} : warning NU1603: Core depends on Some.Package (>= 1.0.0) but Some.Package 1.0.0 was not found.",
			Error(mobile, "NETSDK1147", targetsFile: true),
			$"  1>{core} : error NU1101: Unable to find package Missing.Package.",
			$"{Solution} : error MSB5009: Error parsing the project section.",
			"  Failed to restore " + core + " (in 1.2 sec).");

		RestoreRunner.SolutionErrors(output).ShouldBe(
		[
			("NETSDK1147", mobile),
			("NU1101", core),
			("MSB5009", null),
		]);
	}

	private string Solution => Path.Combine(_root.FullName, "Shop.slnx");

	private RestoreRunner Runner(Script script, TimeProvider? time = null)
	{
		File.WriteAllText(Solution, "<Solution />");

		return new RestoreRunner(NullLogger<RestoreRunner>.Instance, script.RunAsync, RestoreRunner.EachBudget, time ?? TimeProvider.System);
	}

	/// <summary>
	/// Stages a project, stale unless <paramref name="restored"/>, when it holds an assets file written after the
	/// project and before the restore starts. One naming no SDK takes a package by <c>PackageReference</c> where
	/// <paramref name="packages"/> says so.
	/// </summary>
	private string Project(string name, bool sdk = true, bool restored = false, bool packages = false)
	{
		var directory = Directory.CreateDirectory(Path.Combine(_root.FullName, name));
		var path = Path.Combine(directory.FullName, $"{name}.csproj");
		var legacy = packages
			? "<Project ToolsVersion=\"15.0\"><ItemGroup><PackageReference Include=\"Newtonsoft.Json\" Version=\"13.0.3\" /></ItemGroup></Project>"
			: "<Project ToolsVersion=\"15.0\" />";
		File.WriteAllText(path, sdk ? "<Project Sdk=\"Microsoft.NET.Sdk\" />" : legacy);
		File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-10));

		if (restored)
		{
			var assets = Path.Combine(directory.CreateSubdirectory("obj").FullName, "project.assets.json");
			File.WriteAllText(assets, "{}");
			File.SetLastWriteTimeUtc(assets, DateTime.UtcNow.AddSeconds(-2));
		}

		return path;
	}

	/// <summary>An error line as MSBuild's console logger writes it, raised in the project or in a file it imports.</summary>
	private static string Error(string project, string code, bool targetsFile = false) => targetsFile
		? $@"C:\dotnet\sdk\Microsoft.NET.Sdk.ImportWorkloads.targets(38,5): error {code}: The workload is not installed. [{project}::TargetFramework=net10.0-android]"
		: $"{project} : error {code}: It cannot be restored.";

	private static (int ExitCode, string Output) Failed(string output) => (1, output);

	/// <summary>
	/// A restore that takes <paramref name="duration"/> on <paramref name="clock"/>, honouring the command's timeout as
	/// the real runner does: past it the clock stops there and the restore is stopped, having written nothing.
	/// </summary>
	private static (int ExitCode, string Output) Takes(
		SteppedClock clock,
		RestoreRunner.Command command,
		TimeSpan duration,
		Func<(int ExitCode, string Output)> answer)
	{
		if (duration > command.Timeout)
		{
			clock.Advance(command.Timeout);
			throw new OperationCanceledException();
		}

		clock.Advance(duration);
		return answer();
	}

	/// <summary>Writes what a restore that worked would leave, and says it worked.</summary>
	private static (int ExitCode, string Output) Restored(RestoreRunner.Command command)
	{
		var obj = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(command.Target)!, "obj"));
		File.WriteAllText(Path.Combine(obj.FullName, "project.assets.json"), "{}");

		return (0, "Restored.");
	}

	/// <summary>A restore that answers as told and remembers what it was asked.</summary>
	private sealed class Script(Func<RestoreRunner.Command, (int ExitCode, string Output)> answer)
	{
		public List<RestoreRunner.Command> Commands { get; } = [];

		public Task<(int ExitCode, string Output)> RunAsync(RestoreRunner.Command command, CancellationToken cancellationToken)
		{
			Commands.Add(command);

			return Task.FromResult(answer(command));
		}
	}

	/// <summary>A clock that stands still until a test moves it.</summary>
	private sealed class SteppedClock : TimeProvider
	{
		private long _ticks;

		public override long TimestampFrequency => TimeSpan.TicksPerSecond;

		public override long GetTimestamp() => Interlocked.Read(ref _ticks);

		public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
	}
}
