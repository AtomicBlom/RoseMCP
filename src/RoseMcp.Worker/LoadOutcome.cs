using System.Collections.Immutable;

using Microsoft.CodeAnalysis;

using RoseMcp.Contracts;

namespace RoseMcp.Worker;

/// <summary>
/// What the last load of this solution cost and how it went, kept so status can still say.
/// <para>
/// Status re-describes the solution from the live snapshot every time, which is what makes its
/// counts honest about disk. These three facts are not properties of the snapshot though -- they
/// belong to the load that produced it -- so re-describing dropped them, and every status answer
/// reported no restore, no load diagnostics and a load time of zero.
/// </para>
/// <para>
/// That mattered beyond the missing numbers. A failed restore reaches <c>degradedReasons</c> only
/// through <see cref="Restore"/>, so with nothing to read the workspace called itself healthy in
/// exactly the situation it exists to warn about: analyzers and generators silently absent because
/// their packages were never restored.
/// </para>
/// </summary>
public sealed record LoadOutcome
{
	/// <summary>How long the design-time build took, in seconds.</summary>
	public required double Seconds { get; init; }

	/// <summary>Whether restore ran and whether it worked, or null if it was never attempted.</summary>
	public required RestoreReport? Restore { get; init; }

	/// <summary>What MSBuild complained about while opening. Empty is the good case.</summary>
	public required IReadOnlyList<WorkspaceDiagnostic> Diagnostics { get; init; }

	/// <summary>
	/// Every project this worker's own MSBuild could not evaluate during the load. Kept here for the reason
	/// <see cref="Restore"/> is: the evaluation happens once per load, so a status that re-describes the
	/// snapshot without it would drop the one fact that says this process's MSBuild has gone wrong.
	/// </summary>
	public required IReadOnlyList<ProjectEvaluationFailure> EvaluationFailures { get; init; }

	/// <summary>
	/// Every reason in the load's own description of the workspace, degrading or not, empty where it found none.
	/// Kept so a read can say its workspace is degraded without describing the solution again, which runs every
	/// project's generators: this is the newest full description there is until a status call makes another.
	/// </summary>
	public IReadOnlyList<WorkspaceReason> Reasons { get; init; } = [];

	/// <summary>
	/// Where restore writes the assets file of each project that had none in its own <c>obj/</c>, keyed by the full path
	/// of its project file (<see cref="EvaluatedAssetsFiles"/>). Kept so a project whose restore output is somewhere
	/// else is found there for as long as this load serves, rather than called unrestored once the load is over.
	/// </summary>
	public IReadOnlyDictionary<string, string> AssetsFiles { get; init; } = ImmutableDictionary<string, string>.Empty;

	/// <summary>
	/// Snapshots what the load produced. Copied rather than referenced because the workspace it
	/// came from is disposed on the next reload, and a status call is not going to be holding the
	/// lock that would make reading a live collection safe.
	/// </summary>
	public static LoadOutcome From(LoadResult load) => new()
	{
		Seconds = load.Report.LoadSeconds,
		Restore = load.Report.Restore,
		Diagnostics = [.. load.Workspace.Diagnostics],
		EvaluationFailures = load.Inputs.Failures,
		Reasons = WorkspaceStatusReporter.ReasonsOf(load.Report),
		AssetsFiles = load.AssetsFiles,
	};
}
