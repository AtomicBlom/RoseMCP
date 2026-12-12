namespace RoseMcp.Contracts;

/// <summary>Outcome of a rename: what it was renamed to, and what it could not safely change.</summary>
public sealed record RenameResult : WorkspaceMutationResult
{
	public required long Revision { get; init; }

	public required string OldName { get; init; }

	public required string NewName { get; init; }

	/// <summary>
	/// Errors the rename brings in, as <c>file:line:column: id: message</c> -- the new name clashes with another in
	/// its scope, or a use no longer binds -- and warnings that a member now hides an inherited one. Found by compiling
	/// before and after: the declarations of every project the rename changed, and all of every file it changed. A use
	/// that binds to another symbol after the rename and still compiles is not an error and is not here, and neither
	/// the method bodies of files the rename did not change nor projects it did not change are compiled;
	/// <c>rose_diagnostics</c> shows those. Surfaced rather than refused, so a preview can show them before anything
	/// is written.
	/// </summary>
	public required IReadOnlyList<string> Conflicts { get; init; }

	/// <summary>
	/// Uses of the renamed type's old name that bound to nothing, being ambiguous between it and types from referenced
	/// assemblies only (<c>CS0104</c>), and that were renamed with it -- or would be, on a preview -- each as
	/// <c>file:line:column (other candidates)</c>. Roslyn's renamer leaves them, since nothing binds there, and left
	/// alone each loses the renamed type as a candidate once the rename lands and binds to the other where only one is
	/// left -- so a rename made to resolve the ambiguity would quietly retarget the code. Listed because which one each
	/// was meant to name is the caller's to check.
	/// </summary>
	public IReadOnlyList<string> AmbiguousUses { get; init; } = [];

	/// <summary>
	/// Uses of the old name ambiguous between the renamed type and another that were not given the new name, in the
	/// same form as <see cref="AmbiguousUses"/>. Either another candidate is declared in this solution, so nothing says
	/// which the use was written against, or the renamer had already changed the text there and what it wrote is kept.
	/// Nothing checks what any of them names once the rename lands, so each is the caller's to settle.
	/// </summary>
	public IReadOnlyList<string> AmbiguousUsesLeft { get; init; } = [];

	/// <summary>
	/// Places in markup that name the old identifier. Not changed -- markup is text to the compiler,
	/// so a binding that no longer resolves builds and runs and shows nothing. Reported so the one
	/// breakage no C# tool can see is at least visible.
	/// </summary>
	public IReadOnlyList<XamlMention> XamlMentions { get; init; } = [];
}
