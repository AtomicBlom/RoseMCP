using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace RoseMcp.Worker;

/// <summary>
/// An immutable view of the solution, already reconciled with disk, plus the revision it belongs
/// to. Expensive analysis runs against this off the session's writer, which is safe precisely
/// because Roslyn solutions are immutable.
/// </summary>
public sealed record WorkspaceSnapshot
{
	public required Solution Solution { get; init; }

	/// <summary>The revision this snapshot represents. Two results sharing it describe one world.</summary>
	public required long Revision { get; init; }

	/// <summary>
	/// True when the snapshot could not be fully reconciled -- the solution file has gone missing
	/// and the unload grace period is running, so this is the last known good state rather than
	/// current truth.
	/// </summary>
	public bool Stale { get; init; }

	/// <summary>
	/// Which files each project hands the compiler -- the sources it compiles and the additional files its generators
	/// read -- as the evaluation behind <see cref="Solution"/> says. A snapshot made for one edit's own use carries
	/// none, and a question about a new file then falls back to the project file's text.
	/// </summary>
	public SourceItems Sources { get; init; } = SourceItems.None;

	/// <summary>
	/// Things that happened during reconciliation and that a caller should know about: projects
	/// reloaded, documents dropped, files that could not be read this time. A snapshot handed to a read
	/// also leads with the workspace being degraded, where it is, so every answer passing these on says so.
	/// </summary>
	public IReadOnlyList<string> Notices { get; init; } = [];

	/// <summary>
	/// The projects, by full path, whose own restore failed at the load this snapshot comes from
	/// (<see cref="Contracts.RestoreReport.FailedPaths"/>), empty where every project restored or restore did not run.
	/// <para>
	/// Carried here because disk cannot say it: a project whose restore failed can keep the assets file of a restore
	/// that once worked, so the probe for restore output finds one, while the packages it names may be gone or out
	/// of date. A fact about the load travels with the load, and every read and write starts from a snapshot.
	/// </para>
	/// </summary>
	public IReadOnlyCollection<string> RestoreFailed { get; init; } = [];

	/// <summary>
	/// Where the load this snapshot comes from found restore writing the assets file of each project that had none in
	/// its own <c>obj/</c>, keyed by the full path of its project file (<see cref="EvaluatedAssetsFiles"/>).
	/// <para>
	/// Carried here for the reason <see cref="RestoreFailed"/> is: the probe for restore output asks it of a project
	/// with nothing in <c>obj/</c>, and without it a project restoring under <c>artifacts/</c> reads as unrestored, so
	/// the first name an edit leaves unresolved there is taken for restore's.
	/// </para>
	/// </summary>
	public IReadOnlyDictionary<string, string> AssetsFiles { get; init; } = ImmutableDictionary<string, string>.Empty;

	/// <summary>
	/// This snapshot with <paramref name="notice"/> leading its notices, or this snapshot where there is no
	/// notice or it already carries this one -- so noting the same thing twice says it once.
	/// </summary>
	/// <param name="notice">What every answer read from this snapshot should say, or null for nothing.</param>
	public WorkspaceSnapshot Noting(string? notice) =>
		notice is null || Notices.Contains(notice, StringComparer.Ordinal) ? this : this with { Notices = [notice, .. Notices] };

	/// <summary>
	/// Refuses a write whose caller was looking at an older world than this one.
	/// <para>
	/// One place rather than the same three lines in ten services, and the sentence now says what to
	/// pass next. "Re-read and try again" left the caller to work out that the revision they need is
	/// the one their next read returns -- or that they may simply leave the argument off, which is
	/// what a caller who did not mean to guard the write wanted in the first place.
	/// </para>
	/// </summary>
	/// <param name="expected">The revision the caller last saw, or null where they did not say.</param>
	/// <exception cref="InvalidOperationException">The workspace has moved past it.</exception>
	public void RefuseIfMoved(long? expected)
	{
		if (expected is not { } wanted || wanted == Revision) return;

		throw new InvalidOperationException(
			$"The workspace is at revision {Revision}, not the expected {wanted}. Something changed "
				+ "underneath this request -- another tool's edit, or a change on disk. Read again and "
				+ "pass the revision that read returns, or leave expectedRevision off to apply regardless.");
	}
}
