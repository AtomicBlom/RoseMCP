namespace RoseMcp.Contracts;

/// <summary>Outcome of a rename: what it was renamed to, and what it could not safely change.</summary>
public sealed record RenameResult : WorkspaceMutationResult
{
	public required long Revision { get; init; }

	public required string OldName { get; init; }

	public required string NewName { get; init; }

	/// <summary>
	/// Errors the rename brings in, as <c>file:line:column: id: message</c> -- the new name clashes with another in
	/// its scope, or a use now binds to something else or to two things -- and warnings that a member now hides an
	/// inherited one. Checked in the declarations of every project the rename changed and in every file it changed;
	/// a file it did not change can still be broken by the new name, which <c>rose_diagnostics</c> shows. Surfaced
	/// rather than refused, so a preview can show them before anything is written.
	/// </summary>
	public required IReadOnlyList<string> Conflicts { get; init; }

	/// <summary>
	/// Uses of the renamed type's old name that bound to nothing, being ambiguous between it and a type from a
	/// referenced assembly (<c>CS0104</c>), and that were renamed with it -- or would be, on a preview -- each as
	/// <c>file:line:column (other candidate)</c>. Roslyn's renamer leaves them, since nothing binds there, and left
	/// alone each one binds to the other candidate once the ambiguity is gone -- so a rename made to resolve it would
	/// quietly retarget the code. Listed because which one each was meant to name is the caller's to check.
	/// </summary>
	public IReadOnlyList<string> AmbiguousUses { get; init; } = [];

	/// <summary>
	/// Uses of the old name ambiguous between the renamed type and another that kept the old name, in the same form
	/// as <see cref="AmbiguousUses"/>. Either another candidate is declared in this solution, so nothing says which
	/// of the two the use was written against, or the renamer had already changed the text there. Each binds to
	/// the other candidate once the rename lands, so each is the caller's to settle.
	/// </summary>
	public IReadOnlyList<string> AmbiguousUsesLeft { get; init; } = [];

	/// <summary>
	/// Places in markup that name the old identifier. Not changed -- markup is text to the compiler,
	/// so a binding that no longer resolves builds and runs and shows nothing. Reported so the one
	/// breakage no C# tool can see is at least visible.
	/// </summary>
	public IReadOnlyList<XamlMention> XamlMentions { get; init; } = [];
}
