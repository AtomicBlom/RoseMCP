using System.Text.Json.Serialization;

namespace RoseMcp.Contracts;

/// <summary>What the worker did about restore before loading, and whether it worked.</summary>
public sealed record RestoreReport
{
	public required bool Ran { get; init; }

	/// <summary>Why restore was or was not run, in words a caller can act on.</summary>
	public required string Reason { get; init; }

	/// <summary>Null when restore did not run, so a skipped restore never reads as a failure.</summary>
	public bool? Succeeded { get; init; }

	/// <summary>
	/// Tail of the restore output, present only on failure. Where projects were restored on their own after the
	/// solution's restore failed, the end of what each that failed printed, then the solution's own, held under a few
	/// thousand characters with any section left out named.
	/// </summary>
	public string? Output { get; init; }

	/// <summary>
	/// Projects that still have no usable restore output once restore has been dealt with, by file
	/// name, whether it ran or was skipped.
	/// <para>
	/// The postcondition asked rather than assumed, and the two are different questions.
	/// <c>dotnet restore</c> restores the projects it understands, passes silently over the ones it
	/// does not -- non-SDK csproj, which on a UWP solution is most of them -- and exits 0 either way,
	/// so <see cref="Succeeded"/> is a fact about the command and not about the solution. Measured on
	/// Drawboard's monorepo it reported success with 62 of 105 projects holding no
	/// <c>project.assets.json</c> at all.
	/// </para>
	/// <para>
	/// A project in this list resolves no package references, and that does not present as a restore
	/// problem. It presents as types, analyzers and generators that are simply absent -- the silent
	/// nothing this server exists to catch, one layer earlier than the analyzer checks look for it.
	/// </para>
	/// </summary>
	public IReadOnlyList<string> Unrestored { get; init; } = [];

	/// <summary>
	/// The projects whose own restore failed, by file name, once the solution's had.
	/// <para>
	/// A solution's restore stops at the first project it cannot take -- one targeting a platform whose workload is
	/// not installed fails it with <c>NETSDK1147</c> -- and leaves every other project behind it unrestored, though
	/// each restores on its own. So when the solution's restore fails, each project it left stale, and each one its
	/// errors name, is restored on its own, the named ones first, and only those that fail that too are listed here.
	/// A project <c>dotnet restore</c> writes nothing for -- naming no SDK and no <c>PackageReference</c> -- is not
	/// tried unless an error names it, and the pass stops at a time budget, a restore the budget stops being not
	/// reached rather than failed; <see cref="Reason"/> says which those were, and any of them with no restore output
	/// is in <see cref="Unrestored"/> rather than here.
	/// </para>
	/// <para>
	/// Empty where the solution's restore succeeded, where every project tried then restored on its own (and
	/// <see cref="Succeeded"/> is true unless the budget left one unreached), and where the solution's restore failed
	/// on something no project accounts for -- a package source that could not be reached, an error in the solution
	/// file itself, or no error line at all -- or was a project's own restore, since then the failure belongs to the
	/// solution rather than to any project in it.
	/// </para>
	/// </summary>
	public IReadOnlyList<string> Failed { get; init; } = [];

	/// <summary>
	/// The projects in <see cref="Failed"/>, by full path, in the same order. For the worker alone and never
	/// serialized: a solution can hold two projects of one file name -- a <c>Tests.csproj</c> beside each library --
	/// and only the path says which one failed, while a status answer names projects as <see cref="Failed"/> does.
	/// </summary>
	[JsonIgnore]
	public IReadOnlyList<string> FailedPaths { get; init; } = [];
}
