using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

using Microsoft.Extensions.Logging;

using RoseMcp.Contracts;
using RoseMcp.Solutions;

namespace RoseMcp.Worker;

/// <summary>
/// Decides whether the solution needs a restore, and runs one if so.
/// <para>
/// This matters more than it looks. The design-time build that loads projects reads the real
/// compiler command line, so analyzers and source generators arrive exactly as csc would see them
/// -- but only once restore has produced project.assets.json. Without it the analyzer list is
/// empty and generators silently produce nothing.
/// </para>
/// </summary>
public sealed partial class RestoreRunner
{
	/// <summary>Restore is slow and this runs on the open path, so give it real headroom.</summary>
	private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(10);

	/// <summary>
	/// How long the restores of single projects may take between them, once the solution's restore has failed.
	/// <para>
	/// A project that cannot restore fails the solution's restore on every load until somebody fixes it, so
	/// whatever the pass costs, every load pays. Past this the projects not yet tried stay unrestored, a restore
	/// still running is stopped, and the reason names them as not reached, which is what the load would have said
	/// without the pass, rather than a load that waits out one restore per project. The first project tried is not
	/// held to it, having a restore's own timeout.
	/// </para>
	/// </summary>
	public static readonly TimeSpan EachBudget = TimeSpan.FromMinutes(3);

	/// <summary>
	/// The most <see cref="RestoreReport.Output"/> holds, in characters. It travels in every status answer, so a
	/// solution of a hundred projects that each failed on their own says what the first few failed on and names
	/// the rest rather than quoting all of them.
	/// </summary>
	public const int OutputLimit = 6000;

	/// <summary>How many of the sections left out of <see cref="RestoreReport.Output"/> are named, the rest counted.</summary>
	private const int LeftOutNamed = 5;

	/// <summary>How two project paths are compared: as the file system they name compares them.</summary>
	public static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

	private readonly ILogger<RestoreRunner> _logger;
	private readonly Func<Command, CancellationToken, Task<(int ExitCode, string Output)>> _run;
	private readonly TimeSpan _eachBudget;
	private readonly TimeProvider _time;

	public RestoreRunner(ILogger<RestoreRunner> logger)
		: this(logger, RunAsync, EachBudget, TimeProvider.System)
	{
	}

	/// <summary>
	/// A runner whose restores are <paramref name="run"/> rather than <c>dotnet restore</c> processes.
	/// <para>
	/// Public so a test can script what each restore answers and see what was asked of it: which restores run
	/// after a solution's fails is decided here, and a real process can neither fail on demand nor run out of time
	/// in a test's budget.
	/// </para>
	/// </summary>
	/// <param name="logger">Where the decisions are logged.</param>
	/// <param name="run">
	/// Runs one restore and answers its exit code and everything it printed, throwing
	/// <see cref="OperationCanceledException"/> once the command's <see cref="Command.Timeout"/> passes.
	/// </param>
	/// <param name="eachBudget">How long the restores of single projects may take between them.</param>
	/// <param name="time">
	/// What <paramref name="eachBudget"/> is measured by, so a test can spend it with the restores it scripts rather
	/// than racing a wall clock a busy machine can spend before the first project is tried.
	/// </param>
	public RestoreRunner(
		ILogger<RestoreRunner> logger,
		Func<Command, CancellationToken, Task<(int ExitCode, string Output)>> run,
		TimeSpan eachBudget,
		TimeProvider time)
	{
		_logger = logger;
		_run = run;
		_eachBudget = eachBudget;
		_time = time;
	}

	public async Task<RestoreReport> EnsureRestoredAsync(
		string solutionPath,
		IReadOnlyList<string> projectPaths,
		bool skip,
		CancellationToken cancellationToken,
		IWorkProgress? progress = null,
		BuildProperties? build = null,
		Func<string, string?>? assetsFileOf = null)
	{
		if (skip)
		{
			// Still measured. --no-restore asks this to skip the work, not to stop knowing whether the
			// solution is in a state its answers can be trusted from.
			return new RestoreReport
			{
				Ran = false,
				Reason = "Skipped: --no-restore was passed.",
				Unrestored = StillUnrestored(projectPaths, assetsFileOf),
			};
		}

		var stale = projectPaths.Where(project => NeedsRestore(project, assetsFileOf)).ToArray();
		if (stale.Length == 0)
		{
			return new RestoreReport { Ran = false, Reason = "Not needed: every project has up-to-date restore output." };
		}

		var reason = $"{stale.Length} of {projectPaths.Count} project(s) had missing or stale restore output, "
			+ $"starting with '{Path.GetFileName(stale[0])}'.";
		_logger.LogInformation("Running dotnet restore. {Reason}", reason);
		progress?.Report("Running dotnet restore");

		var started = DateTime.UtcNow;
		var (exitCode, output) = await _run(SolutionCommand(solutionPath, build), cancellationToken);
		var succeeded = exitCode == 0;
		var tail = succeeded ? null : Tail(output);
		IReadOnlyList<string> failed = [];
		IReadOnlyList<string> failedPaths = [];

		if (!succeeded)
		{
			_logger.LogWarning("dotnet restore failed with exit code {ExitCode}.", exitCode);

			var each = await RestoreEachAsync(solutionPath, projectPaths, stale, output, started, build, progress, assetsFileOf, cancellationToken);
			reason += each.Reason;

			if (each.Ran)
			{
				failed = each.Failed;
				failedPaths = each.FailedPaths;
				succeeded = failed.Count == 0 && each.NotReached.Count == 0;
				tail = succeeded ? null : Joined(each.Failures, Tail(output, lines: 10));
			}
		}

		// Every project, not the stale ones alone. What restore did is now on disk, and a project that
		// looked fresh can still hold a cache recording its own failure inside a run that exited 0.
		var unrestored = StillUnrestored(projectPaths, assetsFileOf);

		if (succeeded && unrestored.Count > 0)
		{
			_logger.LogWarning(
				"dotnet restore succeeded but left {Count} of {Total} project(s) with no restore output, "
					+ "starting with '{First}'.",
				unrestored.Count,
				projectPaths.Count,
				unrestored[0]);
		}

		return new RestoreReport
		{
			Ran = true,
			Reason = reason,
			Succeeded = succeeded,
			Output = tail,
			Unrestored = unrestored,
			Failed = failed,
			FailedPaths = failedPaths,
		};
	}

	/// <summary>
	/// Restores on its own each project the solution's failed restore left stale or named in an error, and says
	/// which failed that too; or, where that cannot help, says why it was not tried.
	/// <para>
	/// A solution's restore stops at the first project it cannot take. A project targeting a platform whose
	/// workload is not installed fails it with <c>NETSDK1147</c>, and every other project in the solution is left
	/// with no restore output, so its package references resolve to nothing -- though <c>dotnet restore</c> of each
	/// one alone succeeds. Restored one at a time, only the projects that really cannot restore stay unrestored.
	/// </para>
	/// <para>
	/// The projects the solution's errors name are tried first, and tried though their output looks fresh: one of
	/// them broke the solution's restore, and it can hold an assets file from a restore that once worked, newer than
	/// its inputs. Left out, or left behind projects that were only stale, it is never tried, and the restore reads
	/// as a success or blames a project that did nothing wrong. Not tried at all where the solution's output names
	/// no project an error was raised in -- the solution file's own error, or none parsed -- or where a package
	/// source cannot be reached (<c>NU1301</c>), which fails every project alike and would fail each again, one
	/// timeout at a time; nor where the restore was a project's rather than a solution's, which has no other
	/// restore to run.
	/// </para>
	/// <para>
	/// One at a time, because each restore also restores the projects it references, and two at once would write
	/// the same assets files. A project restored since <paramref name="since"/> without a recorded failure came
	/// with an earlier one and is not restored again. A project <c>dotnet restore</c> writes nothing for
	/// (<see cref="RestoreWritesFor"/>) is not tried unless an error names it, since the pass would pay a restore on
	/// every load to learn nothing.
	/// </para>
	/// <para>
	/// Bounded by <see cref="EachBudget"/>, since a project that cannot restore fails the solution's restore on
	/// every load. The first project tried has a restore's whole timeout, so a slow restore that works is not cut
	/// off by a budget meant to bound the ones after it; each later one has what is left. A restore the budget stops
	/// is not reached rather than failed: it is no evidence the project cannot restore.
	/// </para>
	/// </summary>
	private async Task<EachPass> RestoreEachAsync(
		string solutionPath,
		IReadOnlyList<string> projectPaths,
		IReadOnlyList<string> stale,
		string solutionOutput,
		DateTime since,
		BuildProperties? build,
		IWorkProgress? progress,
		Func<string, string?>? assetsFileOf,
		CancellationToken cancellationToken)
	{
		if (IsProjectPath(Path.GetFullPath(solutionPath)))
		{
			return EachPass.NotRun(" It restored a project rather than a solution, so there was no other restore to run on its own.");
		}

		if (UnreachableSource().IsMatch(solutionOutput))
		{
			_logger.LogWarning("dotnet restore could not reach a package source, so no project is restored on its own.");

			return EachPass.NotRun(" It could not reach a package source (NU1301), which no project can restore without, so none was restored on its own.");
		}

		var errors = SolutionErrors(solutionOutput);
		if (errors.Count == 0)
		{
			_logger.LogWarning("dotnet restore failed with no error line, so no project is restored on its own.");

			return EachPass.NotRun(" Its output has no error line saying what failed, so no project was restored on its own.");
		}

		if (errors.Any(error => error.Project is null))
		{
			_logger.LogWarning("dotnet restore failed on an error no project accounts for, so no project is restored on its own.");

			return EachPass.NotRun(" Its output names an error no project accounts for, so no project was restored on its own.");
		}

		var named = errors.Select(error => error.Project!).ToHashSet(PathComparer);
		var staleSet = stale.Select(Path.GetFullPath).ToHashSet(PathComparer);

		var first = new List<string>();
		var then = new List<string>();
		var legacy = new List<string>();
		foreach (var project in projectPaths)
		{
			var full = Path.GetFullPath(project);
			if (named.Contains(full)) first.Add(project);
			else if (!staleSet.Contains(full)) continue;
			else if (RestoreWritesFor(project)) then.Add(project);
			else legacy.Add(Path.GetFileName(project));
		}

		var failed = new List<string>();
		var failedPaths = new List<string>();
		var failures = new List<(string Name, string Output)>();
		var notReached = new List<string>();
		var attempts = 0;
		var finished = 0;
		var started = _time.GetTimestamp();

		foreach (var project in first.Concat(then))
		{
			if (RestoredSince(project, since, assetsFileOf)) continue;

			var name = Path.GetFileName(project);
			var left = _eachBudget - _time.GetElapsedTime(started);
			if (attempts > 0 && left <= TimeSpan.Zero)
			{
				notReached.Add(name);
				continue;
			}

			var timeout = attempts == 0 || left > Timeout ? Timeout : left;
			var stoppedByBudget = timeout < Timeout;
			attempts++;
			progress?.Report($"Running dotnet restore on {name} alone");

			var command = ProjectCommand(solutionPath, project, build, timeout);
			int exitCode;
			string text;
			try
			{
				(exitCode, text) = await _run(command, cancellationToken);
			}
			catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && stoppedByBudget)
			{
				_logger.LogWarning("dotnet restore of {Project} on its own was stopped when the budget for restoring projects on their own ran out.", name);
				notReached.Add(name);
				continue;
			}
			catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
			{
				_logger.LogWarning("dotnet restore of {Project} on its own did not finish within {Seconds:0} seconds.", name, command.Timeout.TotalSeconds);
				finished++;
				failed.Add(name);
				failedPaths.Add(Path.GetFullPath(project));
				failures.Add((name, $"Did not finish within {command.Timeout.TotalSeconds:0} seconds, and was stopped."));
				continue;
			}

			finished++;
			if (exitCode == 0) continue;

			if (UnreachableSource().IsMatch(text))
			{
				_logger.LogWarning("dotnet restore of {Project} could not reach a package source, so no project can restore.", name);

				return EachPass.NotRun($" Restored on its own, {name} could not reach a package source (NU1301), which no project can restore without.");
			}

			_logger.LogWarning("dotnet restore of {Project} failed on its own too, with exit code {ExitCode}.", name, exitCode);
			failed.Add(name);
			failedPaths.Add(Path.GetFullPath(project));
			failures.Add((name, Tail(text, lines: 10)));
		}

		return new EachPass(true, Described(finished, failed, legacy, notReached, named, projectPaths), failed, failures, notReached, failedPaths);
	}

	/// <summary>
	/// What the pass did, as sentences that follow the reason the solution's restore ran. <c>finished</c> counts the
	/// projects whose restores ran to an answer, success or failure; a restore the budget stopped is in
	/// <c>notReached</c> instead.
	/// </summary>
	private string Described(
		int finished,
		IReadOnlyList<string> failed,
		IReadOnlyList<string> legacy,
		IReadOnlyList<string> notReached,
		IReadOnlyCollection<string> named,
		IReadOnlyList<string> projectPaths)
	{
		var text = new StringBuilder(" The solution's restore failed");
		var one = finished == 1;

		if (finished == 0) text.Append(", and no project it left stale needed restoring on its own.");
		else if (failed.Count == 0) text.Append(one ? ", so 1 project was restored on its own, and it succeeded." : $", so {finished} projects were restored on their own, and each succeeded.");
		else text.Append($", so {Plural(finished, "project")} {(one ? "was" : "were")} restored on {(one ? "its" : "their")} own, and {failed.Count} failed: {string.Join(", ", failed)}.");

		var loaded = projectPaths.Select(Path.GetFullPath).ToHashSet(PathComparer);
		var elsewhere = named.Where(project => !loaded.Contains(project)).Select(Path.GetFileName).OfType<string>().ToArray();
		if (elsewhere.Length > 0)
		{
			text.Append($" Its errors also name {string.Join(", ", elsewhere)}, which this load does not take.");
		}

		if (legacy.Count > 0)
		{
			var single = legacy.Count == 1;
			text.Append($" {Plural(legacy.Count, "project")} naming no SDK and no PackageReference {(single ? "was" : "were")} not restored on {(single ? "its" : "their")} own, "
				+ $"since dotnet restore writes nothing for such a project: {string.Join(", ", legacy)}.");
		}

		if (notReached.Count > 0)
		{
			text.Append($" {Plural(notReached.Count, "project")} {(notReached.Count == 1 ? "was" : "were")} not restored within the {_eachBudget.TotalSeconds:0} seconds "
				+ $"restoring projects on their own may take: {string.Join(", ", notReached)}.");
		}

		return text.ToString();
	}

	private static string Plural(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count} {noun}s";

	/// <summary>
	/// Each project's failure and the solution's own, under <see cref="OutputLimit"/>, the note naming what was left
	/// out included. The projects come first, since what each failed on is what the reason quotes; a section that
	/// does not fit is named instead, and sections give way from the last to make room for that note.
	/// </summary>
	private static string Joined(IReadOnlyList<(string Name, string Output)> failures, string solutionTail)
	{
		var sections = failures
			.Select(failure => (failure.Name, Text: $"{failure.Name}:\n{failure.Output}"))
			.Append((Name: "the solution's restore", Text: $"The solution's restore:\n{solutionTail}"))
			.Select((section, index) => (Index: index, section.Name, Text: section.Text.Length > OutputLimit ? section.Text[..OutputLimit] : section.Text))
			.ToArray();

		var kept = new List<(int Index, string Name, string Text)>();
		var left = new List<(int Index, string Name, string Text)>();
		var length = 0;

		foreach (var section in sections)
		{
			var joined = kept.Count == 0 ? section.Text.Length : length + 1 + section.Text.Length;
			if (kept.Count > 0 && joined > OutputLimit)
			{
				left.Add(section);
				continue;
			}

			kept.Add(section);
			length = joined;
		}

		string Note() => left.Count == 0 ? string.Empty : LeftOutNote([.. left.OrderBy(section => section.Index).Select(section => section.Name)]);

		while (kept.Count > 1 && length + Note().Length > OutputLimit)
		{
			var last = kept[^1];
			kept.RemoveAt(kept.Count - 1);
			left.Add(last);
			length -= last.Text.Length + 1;
		}

		var text = string.Join('\n', kept.Select(section => section.Text));
		var note = Note();
		var room = OutputLimit - note.Length;

		return (text.Length > room ? text[..Math.Max(0, room)] : text) + note;
	}

	/// <summary>The line naming the sections left out, the first few by name and the rest counted.</summary>
	private static string LeftOutNote(IReadOnlyList<string> names)
	{
		var more = names.Count > LeftOutNamed ? $", and {names.Count - LeftOutNamed} more" : string.Empty;

		return $"\nLeft out to keep this short: {string.Join(", ", names.Take(LeftOutNamed))}{more}.";
	}

	/// <summary>Whether this project has restore output written since <paramref name="since"/>, and not a failure.</summary>
	private static bool RestoredSince(string projectPath, DateTime since, Func<string, string?>? assetsFileOf) =>
		!HasNoRestoreOutput(projectPath, assetsFileOf)
		&& AssetsFiles(projectPath, assetsFileOf).Any(assets => File.GetLastWriteTimeUtc(assets) >= since);

	/// <summary>
	/// Whether <c>dotnet restore</c> writes anything for a project: one naming an SDK, or one naming none that takes
	/// packages by <c>PackageReference</c>, which NuGet's targets restore whatever the project's style. One with
	/// neither -- a <c>packages.config</c> project, or one with no packages -- is passed over.
	/// </summary>
	private static bool RestoreWritesFor(string projectPath)
	{
		if (ProjectItemStyle.FileNamesSdk(projectPath)) return true;

		try
		{
			return File.ReadAllText(projectPath).Contains("PackageReference", StringComparison.OrdinalIgnoreCase);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			return true;
		}
	}

	/// <summary>
	/// Every error a restore's output reports, each with the project it was raised in, or null for one raised in no
	/// project -- the solution file's own, or the command line's.
	/// <para>
	/// MSBuild's console logger writes an error as <c>origin(line,column): error CODE: message</c>, where the origin
	/// is the project itself or a file it imports; for an imported file the project follows in brackets, with the
	/// target framework it was evaluated for where it targets several (<c>[A.csproj::TargetFramework=net10.0]</c>).
	/// Warnings are not errors: a restore that succeeds writes them too, and they say nothing about why one failed.
	/// </para>
	/// </summary>
	/// <param name="output">Everything the restore printed.</param>
	public static IReadOnlyList<(string Code, string? Project)> SolutionErrors(string output)
	{
		var errors = new List<(string Code, string? Project)>();

		foreach (Match match in ErrorLine().Matches(output))
		{
			// The bracket first, since an origin that is a project is also where the bracket points; either may be
			// something else -- a targets file, or a bracket the message itself ends with.
			var project = new[] { match.Groups["project"].Value.Split("::", 2)[0], match.Groups["origin"].Value }
				.Select(candidate => candidate.Trim())
				.FirstOrDefault(IsProjectPath);

			errors.Add((match.Groups["code"].Value, project is null ? null : Path.GetFullPath(project)));
		}

		return errors;
	}

	private static bool IsProjectPath(string candidate) =>
		candidate.Length > 0
		&& Path.IsPathFullyQualified(candidate)
		&& Path.GetExtension(candidate).EndsWith("proj", StringComparison.OrdinalIgnoreCase);

	/// <summary>
	/// One error line: an origin, which a node prefix (<c>1&gt;</c>) may lead and a position may follow, then
	/// <c>error</c>, a code where it has one, the message, and the bracketed project where the line ends with one.
	/// </summary>
	[GeneratedRegex(
		@"^[ \t]*(?:\d+>)?(?<origin>[^\r\n]*?)(?:\(\d+(?:,\d+)*\))?[ \t]*:[ \t]*error(?:[ \t]+(?<code>[A-Za-z]+\d+))?[ \t]*:[^\r\n]*?(?:\[(?<project>[^\[\]\r\n]+)\])?[ \t\r]*$",
		RegexOptions.CultureInvariant | RegexOptions.Multiline)]
	private static partial Regex ErrorLine();

	/// <summary>
	/// <c>NU1301</c> on an error line: a package source could not be loaded. Every project restoring from that
	/// source fails the same way, so restoring them one at a time would only take that much longer to say so.
	/// </summary>
	[GeneratedRegex(@"\berror\s+NU1301\b", RegexOptions.CultureInvariant)]
	private static partial Regex UnreachableSource();

	/// <summary>
	/// Which of these projects has no usable restore output, by file name.
	/// <para>
	/// Deliberately not <see cref="NeedsRestore"/> asked a second time. That one compares timestamps,
	/// which is the right question to ask <em>before</em> restore -- being too eager there costs a
	/// no-op restore and nothing else. It is the wrong question afterwards, because NuGet decides
	/// freshness by the hash in <c>project.nuget.cache</c> rather than by modification time. Touch
	/// <c>global.json</c>, or edit a csproj without changing a package reference, and restore compares
	/// hashes, prints "All projects are up-to-date for restore", exits 0 and rewrites nothing -- so a
	/// timestamp check asked again returns exactly what it returned before, and a healthy solution
	/// reports every project unrestored while naming non-SDK projects as the cause.
	/// </para>
	/// <para>
	/// What actually distinguishes the case worth reporting is that <c>dotnet restore</c> passes
	/// silently over projects it does not understand and writes them no assets file at all. So the
	/// postcondition is the existence of restore output, plus the cache beside it not recording a
	/// failure for that one project inside a solution restore that exited 0.
	/// </para>
	/// </summary>
	private static IReadOnlyList<string> StillUnrestored(IEnumerable<string> projectPaths, Func<string, string?>? assetsFileOf) =>
		[.. projectPaths.Where(project => HasNoRestoreOutput(project, assetsFileOf)).Select(Path.GetFileName).OfType<string>()];

	/// <summary>
	/// Whether this project came out of restore with nothing usable: no assets file anywhere one
	/// could be, or an assets file whose cache records that project's own restore failing.
	/// <para>
	/// Public so a test can stage a directory layout and prove this reads disk the way it says. The
	/// degraded state turns on this answer, and it is reached only through a filesystem probe.
	/// </para>
	/// </summary>
	/// <param name="projectPath">The project file.</param>
	/// <param name="assetsFileOf">
	/// Where MSBuild's evaluation puts a project's assets file (<see cref="EvaluatedAssetsFiles"/>), asked only when the
	/// project has none in its own <c>obj/</c>; null to look nowhere else.
	/// </param>
	public static bool HasNoRestoreOutput(string projectPath, Func<string, string?>? assetsFileOf = null) =>
		AssetsFiles(projectPath, assetsFileOf) is not { Length: > 0 } assets || assets.All(RestoreRecordedFailure);

	/// <summary>
	/// Whether the cache beside an assets file records that project's own restore failing. A solution
	/// restore exits 0 when one project inside it fails, and <c>project.nuget.cache</c> is where the
	/// project that failed says so.
	/// <para>
	/// A cache that is absent, unreadable or not the shape expected counts as no failure. The assets
	/// file is already evidence that restore produced something for this project, and a probe that
	/// cannot read one file must not be the thing that declares a whole workspace degraded.
	/// </para>
	/// </summary>
	private static bool RestoreRecordedFailure(string assetsPath)
	{
		var cache = Path.Combine(Path.GetDirectoryName(assetsPath) ?? ".", "project.nuget.cache");
		if (!File.Exists(cache)) return false;

		try
		{
			using var document = JsonDocument.Parse(File.ReadAllBytes(cache));

			return document.RootElement.ValueKind == JsonValueKind.Object
				&& document.RootElement.TryGetProperty("success", out var success)
				&& success.ValueKind == JsonValueKind.False;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
		{
			return false;
		}
	}

	/// <summary>
	/// Restore output is stale when the assets file is missing or older than any input that feeds
	/// it. Checking the project alone is not enough -- a Directory.Packages.props edit changes the
	/// resolved graph without touching a single csproj.
	/// </summary>
	private static bool NeedsRestore(string projectPath, Func<string, string?>? assetsFileOf)
	{
		if (AssetsFiles(projectPath, assetsFileOf) is not { Length: > 0 } assets) return true;

		// The newest of them, because a project restored under several sets of properties keeps one
		// assets file per set and only the newest describes what a load will find.
		var assetsWrittenAt = assets.Max(File.GetLastWriteTimeUtc);

		return RestoreInputs(projectPath).Any(input => File.GetLastWriteTimeUtc(input) > assetsWrittenAt);
	}

	/// <summary>
	/// Every project.assets.json this project might have: the ones in its own <c>obj/</c>, else the one MSBuild's
	/// evaluation puts somewhere else.
	/// <para>
	/// <c>obj/</c> first because nearly every project keeps its assets file there, and looking costs a directory
	/// listing where asking <paramref name="assetsFileOf"/> can cost an evaluation. Only a project with nothing there is
	/// asked about, which is the project the probe would otherwise call unrestored: one whose restore writes under
	/// <c>artifacts/</c>, or wherever a <c>BaseIntermediateOutputPath</c> outside the project folder sends it.
	/// </para>
	/// </summary>
	/// <param name="projectPath">The project file.</param>
	/// <param name="assetsFileOf">Where MSBuild's evaluation puts a project's assets file, or null to look nowhere else.</param>
	private static string[] AssetsFiles(string projectPath, Func<string, string?>? assetsFileOf)
	{
		var own = AssetsFilesInObj(projectPath);
		if (own.Length > 0 || assetsFileOf?.Invoke(projectPath) is not { } evaluated) return own;

		return File.Exists(evaluated) ? [evaluated] : [];
	}

	/// <summary>
	/// Every project.assets.json in this project's own <c>obj/</c>, which is not always <c>obj/project.assets.json</c>.
	/// <para>
	/// A repository that builds one source tree against several SDK versions moves
	/// BaseIntermediateOutputPath so their restores stay apart -- <c>obj/2027/</c> for a Revit add-in
	/// built against four Revit APIs -- because otherwise each restore overwrites the last. Looking
	/// only in obj/ itself reports such a project as unrestored on every load, and then runs a restore
	/// that cannot help.
	/// </para>
	/// </summary>
	private static string[] AssetsFilesInObj(string projectPath)
	{
		var obj = Path.Combine(Path.GetDirectoryName(projectPath) ?? ".", "obj");
		if (!Directory.Exists(obj)) return [];

		var here = Path.Combine(obj, "project.assets.json");
		if (File.Exists(here)) return [here];

		// One level down and no further: below that are the per-configuration build intermediates,
		// which never hold an assets file, and walking them is a directory tree per project per load.
		return [.. Directory.EnumerateDirectories(obj)
				.Select(directory => Path.Combine(directory, "project.assets.json"))
				.Where(File.Exists)];
	}

	/// <summary>
	/// What a restore's freshness is measured against: the project itself, and the ambient files from
	/// its directory up.
	/// <para>
	/// <see cref="BuildInfluencingFiles.Ambient"/> rather than the wider structural set, because an
	/// <c>.editorconfig</c> decides what the analyzers and the formatter do and says nothing about
	/// package resolution. Including it would re-run NuGet every time a formatting rule changed.
	/// </para>
	/// </summary>
	private static IEnumerable<string> RestoreInputs(string projectPath)
	{
		yield return projectPath;

		var directory = Path.GetDirectoryName(Path.GetFullPath(projectPath));
		while (!string.IsNullOrEmpty(directory))
		{
			foreach (var name in BuildInfluencingFiles.Ambient)
			{
				var candidate = Path.Combine(directory, name);
				if (File.Exists(candidate)) yield return candidate;
			}

			directory = Path.GetDirectoryName(directory);
		}
	}

	/// <summary>The solution's restore: the solution file, from its own folder, under the load's properties.</summary>
	private static Command SolutionCommand(string solutionPath, BuildProperties? build) =>
		new(solutionPath, SolutionFolder(solutionPath), [solutionPath, .. RestoreProperties(build)], Timeout);

	/// <summary>
	/// One project's restore, run as the solution's restore would run it.
	/// <para>
	/// From the solution's folder, because that is where the <c>dotnet</c> host looks for the <c>global.json</c>
	/// that picks the SDK, and a project folder can find another one or none. With the properties a solution
	/// build defines for every project in it, because a <c>Directory.Build.props</c> that imports
	/// <c>$(SolutionDir)build/common.props</c> evaluates to a path relative to itself without them, and fails
	/// every project's restore that the solution's restore passed.
	/// </para>
	/// </summary>
	private static Command ProjectCommand(string solutionPath, string projectPath, BuildProperties? build, TimeSpan timeout) =>
		new(projectPath, SolutionFolder(solutionPath), [projectPath, .. SolutionProperties(solutionPath), .. RestoreProperties(build)], timeout);

	/// <summary>
	/// The properties MSBuild defines for every project built through <paramref name="solutionPath"/>, as command-line
	/// arguments, each value escaped for that command line.
	/// </summary>
	public static IEnumerable<string> SolutionProperties(string solutionPath) =>
		SolutionPropertyValues(solutionPath).Select(property => $"-p:{property.Key}={Escaped(property.Value)}");

	/// <summary>
	/// The properties MSBuild defines for every project built through <paramref name="solutionPath"/>, by name, with
	/// their values as they are rather than escaped for a command line.
	/// </summary>
	public static IReadOnlyList<KeyValuePair<string, string>> SolutionPropertyValues(string solutionPath)
	{
		var full = Path.GetFullPath(solutionPath);

		return
		[
			new("SolutionDir", $"{SolutionFolder(full)}{Path.DirectorySeparatorChar}"),
			new("SolutionPath", full),
			new("SolutionName", Path.GetFileNameWithoutExtension(full)),
			new("SolutionFileName", Path.GetFileName(full)),
			new("SolutionExt", Path.GetExtension(full)),
		];
	}

	/// <summary>
	/// A property value as MSBuild's command line reads it back. <c>;</c> and <c>,</c> separate values there, so a
	/// path holding either is cut short or refused (<c>MSB1006</c>) and every project's restore fails on it; and
	/// <c>%</c> starts an escape, so it is escaped first.
	/// </summary>
	private static string Escaped(string value) =>
		value.Replace("%", "%25", StringComparison.Ordinal)
			.Replace(";", "%3B", StringComparison.Ordinal)
			.Replace(",", "%2C", StringComparison.Ordinal);

	private static string SolutionFolder(string solutionPath) =>
		Path.GetDirectoryName(Path.GetFullPath(solutionPath)) ?? ".";

	/// <summary>
	/// The same properties the load will use. A repository that derives its target framework from the
	/// configuration also derives where restore writes project.assets.json, so restoring under different
	/// properties leaves the assets file somewhere the design-time build will not look.
	/// </summary>
	private static IEnumerable<string> RestoreProperties(BuildProperties? build) => build?.AsRestoreArguments() ?? [];

	private static async Task<(int ExitCode, string Output)> RunAsync(Command command, CancellationToken cancellationToken)
	{
		var startInfo = new ProcessStartInfo("dotnet")
		{
			WorkingDirectory = command.WorkingDirectory,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			UseShellExecute = false,
			CreateNoWindow = true,
		};
		startInfo.ArgumentList.Add("restore");

		foreach (var argument in command.Arguments)
		{
			startInfo.ArgumentList.Add(argument);
		}

		using var process = Process.Start(startInfo)
			?? throw new InvalidOperationException("Could not start 'dotnet restore'.");

		var output = new StringBuilder();
		var readStandardOutput = AppendAsync(process.StandardOutput, output);
		var readStandardError = AppendAsync(process.StandardError, output);

		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		timeout.CancelAfter(command.Timeout);

		try
		{
			await process.WaitForExitAsync(timeout.Token);
		}
		catch (OperationCanceledException)
		{
			TryKill(process);
			throw;
		}

		await Task.WhenAll(readStandardOutput, readStandardError);
		return (process.ExitCode, output.ToString());
	}

	private static async Task AppendAsync(TextReader reader, StringBuilder sink)
	{
		var text = await reader.ReadToEndAsync();
		lock (sink) sink.Append(text);
	}

	/// <summary>
	/// Ends a restore that ran out of time. Both failures mean the job is already done -- there is
	/// nothing left to kill -- and neither may replace the timeout the caller is about to report,
	/// which is the actual reason the restore failed.
	/// <para>
	/// <c>Win32Exception</c> as well as <c>InvalidOperationException</c>: <c>Process.Kill</c> throws
	/// the first when the operating system refuses, which happens for a process that is mid-exit, and
	/// only the second means "already gone" in the managed sense. Catching one and not the other left
	/// the timeout path throwing "Access is denied" instead, about a process nobody needed any more.
	/// </para>
	/// </summary>
	private static void TryKill(Process process)
	{
		try
		{
			process.Kill(entireProcessTree: true);
		}
		catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
		{
			// Already gone, or going. Nothing to do.
		}
	}

	/// <summary>Restore failures are long and front-loaded with noise; the useful part is at the end.</summary>
	private static string Tail(string output, int lines = 30)
	{
		var all = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
		return string.Join('\n', all.TakeLast(lines)).Trim();
	}

	/// <summary>One <c>dotnet restore</c>: what it restores, the folder it runs in, and every argument after <c>restore</c>.</summary>
	/// <param name="Target">The solution or the project restored.</param>
	/// <param name="WorkingDirectory">The folder the command runs in, which decides the <c>global.json</c> that applies.</param>
	/// <param name="Arguments">Every argument after <c>restore</c>, the target first.</param>
	/// <param name="Timeout">How long it may run before it is stopped.</param>
	public sealed record Command(string Target, string WorkingDirectory, IReadOnlyList<string> Arguments, TimeSpan Timeout);

	/// <summary>What restoring projects one at a time did, or why it was not tried.</summary>
	/// <param name="Ran">Whether projects were restored one at a time; false leaves the solution's failure standing.</param>
	/// <param name="Reason">Sentences that follow the reason the solution's restore ran.</param>
	/// <param name="Failed">The projects whose own restore failed, by file name.</param>
	/// <param name="Failures">What each of those printed, the end of it.</param>
	/// <param name="NotReached">
	/// The projects the budget left unrestored, by file name: never tried, or stopped when it ran out. A restore
	/// that leaves any is no success, whatever the ones it reached did.
	/// </param>
	/// <param name="FailedPaths">The projects in <paramref name="Failed"/>, by full path, in the same order.</param>
	private sealed record EachPass(
		bool Ran,
		string Reason,
		IReadOnlyList<string> Failed,
		IReadOnlyList<(string Name, string Output)> Failures,
		IReadOnlyList<string> NotReached,
		IReadOnlyList<string> FailedPaths)
	{
		public static EachPass NotRun(string reason) => new(false, reason, [], [], [], []);
	}
}
