using Microsoft.CodeAnalysis;

namespace RoseMcp.Worker;

/// <summary>What absorbing files that appeared on disk did.</summary>
public sealed record NewFileResult
{
	public required Solution Solution { get; init; }

	/// <summary>Paths added to the compilation, with the project each joined.</summary>
	public required IReadOnlyList<string> Added { get; init; }

	/// <summary>
	/// A project file, a build file, or an .editorconfig appeared. None of those can be patched into
	/// a snapshot -- they change how projects evaluate rather than what is in them -- so the caller
	/// reloads.
	/// </summary>
	public required bool StructuralChange { get; init; }

	/// <summary>
	/// Source files that are inside a project's directory but were not added, because no compilation of that
	/// project compiles them: it lists the files it compiles and not these, or its globs leave them out. Said out
	/// loud rather than dropped: the file exists, it looks compiled, and it is not -- which is a thing nobody would
	/// guess at from an answer that simply did not mention it.
	/// </summary>
	public required IReadOnlyList<Outside> NotInTheBuild { get; init; }

	/// <summary>
	/// The tracking changes absorbing worked out. Applied by the caller in the same step that takes
	/// the snapshot above, never as the walk goes.
	/// </summary>
	public required DiskTrackerUpdate Tracker { get; init; }

	public bool AnythingChanged => Added.Count > 0 || StructuralChange;

	/// <summary>A source file inside a project's directory that the project does not compile.</summary>
	/// <param name="Path">The file.</param>
	/// <param name="ProjectGlobs">
	/// Whether the project globs its files, so a glob's exclude or a remove leaves this one out, rather than
	/// naming each file and not this one.
	/// </param>
	public sealed record Outside(string Path, bool ProjectGlobs);
}
