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
public sealed partial class RestoreRunner(ILogger<RestoreRunner> logger)
{
	/// <summary>Restore is slow and this runs on the open path, so give it real headroom.</summary>
	private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(10);

	public async Task<RestoreReport> EnsureRestoredAsync(
		string solutionPath,
		IReadOnlyList<string> projectPaths,
		bool skip,
		CancellationToken cancellationToken,
		IWorkProgress? progress = null,
		BuildProperties? build = null)
	{
		if (skip)
		{
			// Still measured. --no-restore asks this to skip the work, not to stop knowing whether the
			// solution is in a state its answers can be trusted from.
			return new RestoreReport
			{
				Ran = false,
				Reason = "Skipped: --no-restore was passed.",
				Unrestored = StillUnrestored(projectPaths),
			};
		}

		var stale = projectPaths.Where(NeedsRestore).ToArray();
		if (stale.Length == 0)
		{
			return new RestoreReport { Ran = false, Reason = "Not needed: every project has up-to-date restore output." };
		}

		var reason = $"{stale.Length} of {projectPaths.Count} project(s) had missing or stale restore output, "
			+ $"starting with '{Path.GetFileName(stale[0])}'.";
		logger.LogInformation("Running dotnet restore. {Reason}", reason);
		progress?.Report("Running dotnet restore");

		var started = DateTime.UtcNow;
		var (exitCode, output) = await RunAsync(solutionPath, build, cancellationToken);
		var succeeded = exitCode == 0;
		var tail = succeeded ? null : Tail(output);
		IReadOnlyList<string> failed = [];

		if (!succeeded)
		{
			logger.LogWarning("dotnet restore failed with exit code {ExitCode}.", exitCode);

			if (await RestoreEachAsync(stale, started, build, progress, cancellationToken) is { } each)
			{
				failed = each.Failed;
				succeeded = failed.Count == 0;
				tail = succeeded ? null : each.Output;
				reason += succeeded
					? " The solution's restore failed, and each project was then restored on its own."
					: $" The solution's restore failed, and {failed.Count} project(s) failed their own restore too.";
			}
		}

		// Every project, not the stale ones alone. What restore did is now on disk, and a project that
		// looked fresh can still hold a cache recording its own failure inside a run that exited 0.
		var unrestored = StillUnrestored(projectPaths);

		if (succeeded && unrestored.Count > 0)
		{
			logger.LogWarning(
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
		};
	}

	/// <summary>
	/// Restores each of <paramref name="stale"/> on its own, after the solution's restore failed, and says which
	/// failed that too; or null where a package source could not be reached, since then none of them can restore.
	/// <para>
	/// A solution's restore stops at the first project it cannot take. A project targeting a platform whose
	/// workload is not installed fails it with <c>NETSDK1147</c>, and every other project in the solution is left
	/// with no restore output, so its package references resolve to nothing -- though <c>dotnet restore</c> of each
	/// one alone succeeds. Restored one at a time, only the projects that really cannot restore stay unrestored.
	/// </para>
	/// <para>
	/// One at a time, because each restore also restores the projects it references, and two at once would write
	/// the same assets files. A project restored since <paramref name="since"/> without a recorded failure came
	/// with an earlier one and is not restored again.
	/// </para>
	/// </summary>
	private async Task<(IReadOnlyList<string> Failed, string? Output)?> RestoreEachAsync(
		IReadOnlyList<string> stale,
		DateTime since,
		BuildProperties? build,
		IWorkProgress? progress,
		CancellationToken cancellationToken)
	{
		var failed = new List<string>();
		var output = new StringBuilder();

		foreach (var project in stale)
		{
			if (RestoredSince(project, since)) continue;

			var name = Path.GetFileName(project);
			progress?.Report($"Running dotnet restore on {name} alone");

			var (exitCode, text) = await RunAsync(project, build, cancellationToken);
			if (exitCode == 0) continue;

			if (UnreachableSource().IsMatch(text))
			{
				logger.LogWarning("dotnet restore of {Project} could not reach a package source, so no project can restore.", name);

				return null;
			}

			logger.LogWarning("dotnet restore of {Project} failed on its own too, with exit code {ExitCode}.", name, exitCode);
			failed.Add(name);
			output.Append(name).Append(":\n").Append(Tail(text, lines: 10)).Append('\n');
		}

		return (failed, failed.Count == 0 ? null : output.ToString().Trim());
	}

	/// <summary>Whether this project has restore output written since <paramref name="since"/>, and not a failure.</summary>
	private static bool RestoredSince(string projectPath, DateTime since) =>
		!HasNoRestoreOutput(projectPath) && AssetsFiles(projectPath).Any(assets => File.GetLastWriteTimeUtc(assets) >= since);

	/// <summary>
	/// <c>NU1301</c>: a package source could not be loaded. Every project restoring from that source fails the same
	/// way, so restoring them one at a time would only take that much longer to say so.
	/// </summary>
	[GeneratedRegex(@"\bNU1301\b", RegexOptions.CultureInvariant)]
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
	private static IReadOnlyList<string> StillUnrestored(IEnumerable<string> projectPaths) =>
		[.. projectPaths.Where(HasNoRestoreOutput).Select(Path.GetFileName).OfType<string>()];

	/// <summary>
	/// Whether this project came out of restore with nothing usable: no assets file anywhere one
	/// could be, or an assets file whose cache records that project's own restore failing.
	/// <para>
	/// Public so a test can stage a directory layout and prove this reads disk the way it says. The
	/// degraded state turns on this answer, and it is reached only through a filesystem probe.
	/// </para>
	/// </summary>
	public static bool HasNoRestoreOutput(string projectPath) =>
		AssetsFiles(projectPath) is not { Length: > 0 } assets || assets.All(RestoreRecordedFailure);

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
	private static bool NeedsRestore(string projectPath)
	{
		if (AssetsFiles(projectPath) is not { Length: > 0 } assets) return true;

		// The newest of them, because a project restored under several sets of properties keeps one
		// assets file per set and only the newest describes what a load will find.
		var assetsWrittenAt = assets.Max(File.GetLastWriteTimeUtc);

		return RestoreInputs(projectPath).Any(input => File.GetLastWriteTimeUtc(input) > assetsWrittenAt);
	}

	/// <summary>
	/// Every project.assets.json this project might have, which is not always the one in <c>obj/</c>.
	/// <para>
	/// A repository that builds one source tree against several SDK versions moves
	/// BaseIntermediateOutputPath so their restores stay apart -- <c>obj/2027/</c> for a Revit add-in
	/// built against four Revit APIs -- because otherwise each restore overwrites the last. Looking
	/// only in obj/ reports such a project as unrestored on every load, and then runs a restore that
	/// cannot help.
	/// </para>
	/// </summary>
	private static string[] AssetsFiles(string projectPath)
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

	private static async Task<(int ExitCode, string Output)> RunAsync(
		string target,
		BuildProperties? build,
		CancellationToken cancellationToken)
	{
		var startInfo = new ProcessStartInfo("dotnet")
		{
			WorkingDirectory = Path.GetDirectoryName(target),
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			UseShellExecute = false,
			CreateNoWindow = true,
		};
		startInfo.ArgumentList.Add("restore");
		startInfo.ArgumentList.Add(target);

		// The same properties the load will use. A repository that derives its target framework from
		// the configuration also derives where restore writes project.assets.json, so restoring under
		// different properties leaves the assets file somewhere the design-time build will not look.
		foreach (var argument in build?.AsRestoreArguments() ?? [])
		{
			startInfo.ArgumentList.Add(argument);
		}

		using var process = Process.Start(startInfo)
			?? throw new InvalidOperationException("Could not start 'dotnet restore'.");

		var output = new StringBuilder();
		var readStandardOutput = AppendAsync(process.StandardOutput, output);
		var readStandardError = AppendAsync(process.StandardError, output);

		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		timeout.CancelAfter(Timeout);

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
}
