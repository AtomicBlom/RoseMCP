namespace RoseMcp.Contracts;

/// <summary>Outcome of a rename: what it was renamed to, and what it could not safely change.</summary>
public sealed record RenameResult : WorkspaceMutationResult
{
	public required long Revision { get; init; }

	public required string OldName { get; init; }

	public required string NewName { get; init; }

	/// <summary>
	/// Places Roslyn flagged as conflicting -- the new name would bind to something else, or shadow
	/// an existing member. Surfaced rather than silently applied.
	/// </summary>
	public required IReadOnlyList<string> Conflicts { get; init; }

	/// <summary>
	/// Uses of the old name that bound to nothing, being ambiguous between the renamed symbol and another
	/// (<c>CS0104</c>), and were renamed with it, as <c>file:line</c>. Roslyn's renamer leaves them, since nothing
	/// binds there, and left alone each one binds to the other candidate once the ambiguity is gone -- so a rename
	/// made to resolve it would quietly retarget the code. Listed because which one each was meant to name is the
	/// caller's to check.
	/// </summary>
	public IReadOnlyList<string> AmbiguousUses { get; init; } = [];

	/// <summary>
	/// Places in markup that name the old identifier. Not changed -- markup is text to the compiler,
	/// so a binding that no longer resolves builds and runs and shows nothing. Reported so the one
	/// breakage no C# tool can see is at least visible.
	/// </summary>
	public IReadOnlyList<XamlMention> XamlMentions { get; init; } = [];
}
