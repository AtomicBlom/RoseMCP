namespace RoseMcp.Contracts;

/// <summary>What creating a file did, and everything a caller would otherwise have to check.</summary>
public sealed record AddFileResult : WorkspaceMutationResult
{
	public required long Revision { get; init; }

	/// <summary>
	/// The project that compiles it, chosen by which project's directory contains the path. Reported
	/// because it is a decision the caller did not make and cannot see from the file.
	/// </summary>
	public required string Project { get; init; }

	/// <summary>
	/// The namespace the file declares, whether the code said it or it was derived from the folder.
	/// A namespace that does not match the folder is IDE0130, so which one this is matters. Empty for
	/// a file of top-level statements, which declares none: they and the types beside them are in the
	/// global namespace.
	/// </summary>
	public required string Namespace { get; init; }

	/// <summary>The types the file declares.</summary>
	public required IReadOnlyList<string> Types { get; init; }

	/// <summary>
	/// False when the owning project does not compile the file: it lists the files it compiles rather
	/// than globbing them, none of its Compile globs reaches the file, or its Compile items exclude or
	/// remove this one. Judged from the project's evaluated items where the load evaluated it, else from
	/// its text. The file exists and the build cannot see it, and neither can the workspace: it is left
	/// out of the solution as the build leaves it out, and not compiled. Not an error and not a notice: it
	/// is the one fact about a new file that nothing else would reveal, because a compilation that does
	/// not include it reports no problems with it at all.
	/// </summary>
	public required bool InTheBuild { get; init; }

	/// <summary>Namespaces imported to make the code resolve, and which name wanted each.</summary>
	public IReadOnlyList<string> ImportsAdded { get; init; } = [];

	/// <summary>
	/// Names that could be imported from more than one namespace, with the candidates. Nothing was
	/// added for these: the wrong import compiles and binds to the wrong type, which is the failure
	/// with no symptom at all.
	/// </summary>
	public IReadOnlyList<string> ImportsAmbiguous { get; init; } = [];

	/// <summary>Names nothing in scope could resolve, with why not.</summary>
	public IReadOnlyList<string> Unresolved { get; init; } = [];

	/// <summary>Errors the new file introduced, whoever they are in.</summary>
	public IReadOnlyList<DiagnosticEntry> IntroducedDiagnostics { get; init; } = [];

	/// <summary>How many errors the new file made go away, which it does when it declares what they were missing.</summary>
	public int ResolvedDiagnosticCount { get; init; }

	public bool Verified { get; init; }

	/// <summary>
	/// Errors the checked projects report that were there before the file and still are, so a project
	/// that was already failing is not read as clean because this file broke nothing. A project whose
	/// errors read as a missing restore before the change is named in a notice instead.
	/// </summary>
	public int PreexistingErrorCount { get; init; }

	public IReadOnlyList<string> ProjectsChecked { get; init; } = [];
}
