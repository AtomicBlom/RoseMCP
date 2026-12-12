using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Rename;
using Microsoft.CodeAnalysis.Text;

using RoseMcp.Contracts;

namespace RoseMcp.Worker;

/// <summary>
/// Renames a symbol across the solution using Roslyn's own renamer, so overrides, interface
/// implementations, partial declarations and cref references all move together.
/// </summary>
public static class RenameService
{
	public static async Task<MutationResult<RenameResult>> RenameAsync(
		WorkspaceSnapshot snapshot,
		RenameRequest request,
		Action<string>? noteSelfWrite,
		CancellationToken cancellationToken,
		IWorkProgress? progress = null)
	{
		snapshot.RefuseIfMoved(request.ExpectedRevision);

		progress?.Report("Resolving the symbol", 0);

		var symbol = await request.Target.ResolveAsync(snapshot, cancellationToken);

		if (!symbol.Locations.Any(location => location.IsInSource))
		{
			throw new InvalidOperationException(
				$"'{symbol.Name}' comes from metadata, not source, so it cannot be renamed here.");
		}

		var options = new SymbolRenameOptions
		{
			RenameOverloads = request.RenameOverloads,
			RenameInComments = request.RenameInComments,
			RenameInStrings = request.RenameInStrings,

			// Renaming the file too would be a second, separate change to reason about. Keep the
			// rename to the symbol and let the caller move files deliberately.
			RenameFile = false,
		};

		// Roslyn's renamer offers no progress of its own, so the most that can be said is which
		// rename is under way. On a large solution this is where the time goes.
		progress?.Report($"Renaming {symbol.Name} to {request.NewName} across the solution", 10);

		// Only a type's name is looked for. A member two interfaces both bring in (CS0229) binds to nothing as
		// ambiguously, but which of the two a use meant is a coin flip, and looking would read every token of every
		// document that can see a local being renamed. A constructor is renamed by renaming its type.
		var type = symbol as INamedTypeSymbol
			?? (symbol is IMethodSymbol { MethodKind: MethodKind.Constructor } constructor ? constructor.ContainingType : null);

		var ambiguous = type is null
			? []
			: await AmbiguousUsesAsync(snapshot.Solution, type, request.NewName, cancellationToken);

		var renamed = await Renamer.RenameSymbolAsync(
			snapshot.Solution, symbol, options, request.NewName, cancellationToken);

		var outcome = await WithAmbiguousUsesRenamedAsync(snapshot.Solution, renamed, ambiguous, cancellationToken);
		var (agreed, disagreements) = await WithLinkedCopiesAgreedAsync(snapshot.Solution, outcome.Solution, cancellationToken);

		var conflicts = await FindConflictsAsync(
			snapshot.Solution, agreed, symbol.Name, request.NewName, cancellationToken, progress.Slice(70, 95));

		progress?.Report(request.Apply ? "Writing the changed files" : "Building the diff", 95);

		var written = await SolutionWriter.ApplyAsync(
			snapshot.Solution, agreed, request.Apply, noteSelfWrite, cancellationToken);

		// Against the old name, and before the caller can act on the result: markup is not part of the
		// compilation, so nothing else in this operation would ever have mentioned it.
		var xamlMentions = await Xaml.XamlReferenceScanner.FindAsync(
			snapshot.Solution, symbol.Name, cancellationToken);

		var notices = new List<string>(snapshot.Notices);

		if (written.ChangedFiles.Count == 0) notices.Add("The rename produced no changes.");

		notices.AddRange(AmbiguityNotices(outcome, symbol.Name, request.NewName, request.Apply));

		if (disagreements.Count > 0)
		{
			notices.Add("The frameworks of a multi-targeted project renamed the same text differently at "
				+ $"{string.Join(", ", disagreements)}, and each copy of the file was given the first framework's change "
				+ "there. Check those lines.");
		}

		if (xamlMentions.Count > 0)
		{
			notices.Add("xamlMentions were left alone. XAML is text to the compiler, so a binding or handler that "
				+ "no longer resolves will build and run and do nothing. Check them.");
		}

		var result = new RenameResult
		{
			Revision = snapshot.Revision,
			OldName = symbol.Name,
			NewName = request.NewName,
			Applied = request.Apply && written.ChangedFiles.Count > 0,
			ChangedFiles = written.ChangedFiles,
			Diff = written.Diff,
			Conflicts = conflicts,
			AmbiguousUses = [.. outcome.Taken.Select(use => use.Place)],
			AmbiguousUsesLeft =
			[
				.. outcome.Guesses.Concat(outcome.Touched)
					.OrderBy(use => use.Path, StringComparer.Ordinal)
					.ThenBy(use => use.Span.Start)
					.Select(use => use.Place),
			],
			XamlMentions = xamlMentions,
			Notices = notices,
		};

		// Only publish the new solution when it was actually written; a preview must not advance
		// the revision or the snapshot would disagree with disk.
		return new MutationResult<RenameResult>(result, result.Applied ? agreed : null);
	}

	/// <summary>
	/// What to say about the ambiguous uses: those given the new name, in the tense of an apply or a preview, and
	/// each reason one kept the old name. Nothing checks what a use binds to once the rename lands, so none of this
	/// says what it does bind to: only that the renamed type is no longer a candidate.
	/// </summary>
	private static IEnumerable<string> AmbiguityNotices(AmbiguousOutcome outcome, string oldName, string newName, bool applied)
	{
		if (outcome.Taken.Count > 0)
		{
			var renamed = applied
				? $"Also renamed {outcome.Taken.Count} use(s) of '{oldName}' listed in ambiguousUses, which bound"
				: $"An apply would rename {outcome.Taken.Count} more use(s) of '{oldName}', listed in ambiguousUses, which bind";

			yield return $"{renamed} to nothing because the name is ambiguous between this type and one an assembly the "
				+ "project references declares (CS0104). Left alone, each would lose this type as a candidate once the rename "
				+ "lands, and bind to the other where only one is left. "
				+ $"Each {(applied ? "now names" : "would name")} {newName}: check that is the one it meant.";
		}

		if (outcome.Guesses.Count > 0)
		{
			yield return $"{outcome.Guesses.Count} use(s) of '{oldName}' in ambiguousUsesLeft keep the old name: each is "
				+ "ambiguous between this type and another declared in this solution, so nothing says which it was written "
				+ "against. Once the rename lands this type is no longer a candidate, so each binds to another or stays "
				+ "ambiguous between the rest; rename or qualify the ones that meant this type.";
		}

		if (outcome.Touched.Count > 0)
		{
			yield return $"{string.Join(", ", outcome.Touched.Select(use => use.Place))} in ambiguousUsesLeft are as the "
				+ "renamer left them, which is not the new name: it had changed the text there, and writing over it could "
				+ "undo what it did. Check that each names the type it meant.";
		}
	}

	/// <summary>
	/// Every use of <paramref name="type"/>'s name that binds to nothing because it is ambiguous between
	/// <paramref name="type"/> and another type: <c>CS0104</c>, a type named the same in two imported namespaces.
	/// <para>
	/// Roslyn's renamer takes only what binds to the type, so these stay as they are -- and a rename is the usual
	/// way out of exactly this ambiguity, when an implicit using brings in a framework type of the same name. Left
	/// with the old name, each use loses the renamed type as a candidate the moment the rename lands, and where one
	/// other is left it binds to that one, which can compile. So they are found before the rename, while the
	/// ambiguity still says which types each could have meant.
	/// </para>
	/// <para>
	/// Looked for wherever the type can be seen: every project compiling a file that declares it, which for a
	/// multi-targeted project is a project per framework, and every project depending on one of those. A name
	/// resolves to one framework's type, and a framework older than the other candidate sees no ambiguity at all --
	/// so a search from that project alone finds nothing exactly where a newer framework, or a project referencing
	/// one, binds to the other type once the rename lands. A file several frameworks compile is one file, so a use
	/// is listed once however many of them find it.
	/// </para>
	/// </summary>
	private static async Task<IReadOnlyList<AmbiguousUse>> AmbiguousUsesAsync(
		Solution solution,
		INamedTypeSymbol type,
		string newName,
		CancellationToken cancellationToken)
	{
		var declarations = type.OriginalDefinition.Locations
			.Where(location => location.IsInSource)
			.Select(location => (location.SourceTree!.FilePath, location.SourceSpan))
			.ToHashSet();

		var declaring = type.OriginalDefinition.Locations
			.Where(location => location.IsInSource)
			.Select(location => solution.GetDocument(location.SourceTree))
			.OfType<Document>()
			.SelectMany(document => document.GetLinkedDocumentIds().Add(document.Id))
			.Select(id => id.ProjectId)
			.ToHashSet();

		var graph = solution.GetProjectDependencyGraph();
		var seeing = declaring
			.SelectMany(graph.GetProjectsThatTransitivelyDependOnThisProject)
			.Concat(declaring)
			.ToHashSet();

		// An attribute is written without its suffix, and the renamer writes the uses it takes the same way: without
		// the suffix where the new name has one.
		var shortName = WithoutAttributeSuffix(type.Name);
		var shortReplacement = WithoutAttributeSuffix(newName) ?? newName;

		var uses = new Dictionary<(string Path, int Start), AmbiguousUse>();

		foreach (var document in solution.Projects.Where(project => seeing.Contains(project.Id)).SelectMany(project => project.Documents))
		{
			if (document.FilePath is not { Length: > 0 } path) continue;

			var root = await document.GetSyntaxRootAsync(cancellationToken);
			if (root is null) continue;

			// Into trivia too, where a documentation comment's cref is. Beside a framework type a cref binds to the
			// solution's own and the renamer takes it, but between two of the solution's own it binds to nothing.
			var named = root.DescendantTokens(descendIntoTrivia: true)
				.Where(token => token.IsKind(SyntaxKind.IdentifierToken))
				.Where(token => token.ValueText == type.Name
					|| (token.ValueText == shortName && token.Parent is { } parent && SyntaxFacts.IsAttributeName(parent)))
				.ToArray();

			if (named.Length == 0) continue;

			var model = await document.GetSemanticModelAsync(cancellationToken);
			if (model is null) continue;

			foreach (var token in named)
			{
				var foundAlready = uses.ContainsKey((path, token.SpanStart));
				if (foundAlready || token.Parent is not { } node) continue;

				var info = model.GetSymbolInfo(node, cancellationToken);
				var bindsToNothing = info.Symbol is null && info.CandidateReason == CandidateReason.Ambiguous;
				if (!bindsToNothing) continue;

				var meansThisType = false;
				var others = new List<ISymbol>();
				var otherIsDeclaredHere = false;

				foreach (var candidate in info.CandidateSymbols.Select(AsType).Distinct(SymbolEqualityComparer.Default))
				{
					var source = candidate.Locations.Any(location => location.IsInSource)
						? candidate
						: await SymbolFinder.FindSourceDefinitionAsync(candidate, solution, cancellationToken);

					if (source is not null && IsDeclaredAt(source, declarations))
					{
						meansThisType = true;
						continue;
					}

					others.Add(candidate);
					otherIsDeclaredHere |= source is not null;
				}

				if (!meansThisType || others.Count == 0) continue;

				var position = token.GetLocation().GetLineSpan().StartLinePosition;
				var alternatives = string.Join(", ", others.Select(other => other.ToDisplayString()).Distinct().Order(StringComparer.Ordinal));
				var replacement = token.ValueText == type.Name ? newName : shortReplacement;

				uses[(path, token.SpanStart)] = new AmbiguousUse(
					document.Id,
					path,
					token.Span,
					token.Text,
					SyntaxFacts.GetKeywordKind(replacement) == SyntaxKind.None ? replacement : "@" + replacement,
					$"{path}:{position.Line + 1}:{position.Character + 1} ({alternatives})",
					otherIsDeclaredHere);
			}
		}

		return [.. uses.Values.OrderBy(use => use.Path, StringComparer.Ordinal).ThenBy(use => use.Span.Start)];
	}

	/// <summary>
	/// <paramref name="renamed"/> with the new name given to each of <paramref name="uses"/> whose other candidates all
	/// come from referenced assemblies, and which uses it was given to and which it was not.
	/// <para>
	/// A framework type that arrived after the solution's own type of the same name is what makes an ambiguity like
	/// this in code that compiled before, so the use was written against the solution's type, and renaming it keeps
	/// what it means. Where another candidate is declared in the solution too, nothing says which of the two the use
	/// was written against: renaming it would be a guess, so it keeps the old name and is listed.
	/// </para>
	/// <para>
	/// Each use's span is in the document as it was, so it is moved past whatever the renamer changed before it in the
	/// same document. A use the renamer itself changed is taken as it is where it now reads as the new name, and left
	/// alone otherwise rather than written over.
	/// </para>
	/// </summary>
	private static async Task<AmbiguousOutcome> WithAmbiguousUsesRenamedAsync(
		Solution before,
		Solution renamed,
		IReadOnlyList<AmbiguousUse> uses,
		CancellationToken cancellationToken)
	{
		var taken = new List<AmbiguousUse>();
		var touched = new List<AmbiguousUse>();
		var guesses = uses.Where(use => use.OtherIsDeclaredHere).ToArray();

		foreach (var group in uses.Where(use => !use.OtherIsDeclaredHere).GroupBy(use => use.Document))
		{
			if (before.GetDocument(group.Key) is not { } original || renamed.GetDocument(group.Key) is not { } current)
			{
				touched.AddRange(group);
				continue;
			}

			var changes = (await current.GetTextChangesAsync(original, cancellationToken)).ToArray();
			var text = await current.GetTextAsync(cancellationToken);
			var edits = new List<TextChange>();

			foreach (var use in group)
			{
				// A rename that keeps the old name as a prefix or a suffix can come back from the differ as an insertion
				// at either end of the identifier, so one there touches the use as much as one across it.
				var renamerTouchedIt = changes.Any(change => change.Span.Start <= use.Span.End
					&& use.Span.Start <= change.Span.End
					&& (change.Span.IsEmpty || (change.Span.End != use.Span.Start && change.Span.Start != use.Span.End)));

				var start = use.Span.Start + changes
					.Where(change => change.Span.End <= use.Span.Start && !(change.Span.IsEmpty && change.Span.Start == use.Span.Start))
					.Sum(change => (change.NewText?.Length ?? 0) - change.Span.Length);

				if (renamerTouchedIt)
				{
					(Reads(text, start, use.Replacement) ? taken : touched).Add(use);
					continue;
				}

				var stillWritten = Reads(text, start, use.Text);
				if (!stillWritten)
				{
					touched.Add(use);
					continue;
				}

				edits.Add(new TextChange(new TextSpan(start, use.Text.Length), use.Replacement));
				taken.Add(use);
			}

			renamed = renamed.WithDocumentText(group.Key, text.WithChanges(edits));
		}

		return new AmbiguousOutcome(renamed, taken, guesses, touched);
	}

	/// <summary>
	/// <paramref name="after"/> with every copy of a changed file holding the same text, and the lines where copies
	/// changed it in ways that could not both be kept, as <c>file:line</c>.
	/// <para>
	/// A multi-targeted project is a project per framework, each compiling its own copy of a file, and a rename can
	/// change the copies differently: a use ambiguous under one framework binds under another, and code inside an
	/// <c>#if</c> is compiled by only some of them. The file is one file, which <see cref="SolutionWriter"/> writes once
	/// from the first copy it meets, so each copy is given every change any copy made. Otherwise what is written depends
	/// on the order the frameworks loaded in, and the snapshot published afterwards holds a text for a file that disk
	/// does not.
	/// </para>
	/// <para>
	/// The copies are compared by the text each leaves in a region of the file, not change by change, because Roslyn
	/// describes one edit more than one way: a copy the renamer rewrote is diffed by its syntax, which reports
	/// <c>Door</c> inserted in front of <c>Lock</c>, while a copy edited here reports <c>Lock</c> replaced by
	/// <c>DoorLock</c>. Where two copies leave different text in one region, the first copy's is kept.
	/// </para>
	/// </summary>
	private static async Task<(Solution Solution, IReadOnlyList<string> Disagreements)> WithLinkedCopiesAgreedAsync(
		Solution before,
		Solution after,
		CancellationToken cancellationToken)
	{
		var disagreements = new List<string>();
		var settled = new HashSet<DocumentId>();

		var changed = after.GetChanges(before).GetProjectChanges()
			.SelectMany(change => change.GetChangedDocuments())
			.ToArray();

		foreach (var id in changed)
		{
			if (settled.Contains(id) || after.GetDocument(id) is not { } document) continue;

			var copies = document.GetLinkedDocumentIds().Insert(0, id)
				.Where(copy => before.GetDocument(copy) is not null && after.GetDocument(copy) is not null)
				.ToArray();

			settled.UnionWith(copies);
			if (copies.Length < 2) continue;

			var texts = new List<SourceText>();
			foreach (var copy in copies) texts.Add(await after.GetDocument(copy)!.GetTextAsync(cancellationToken));

			if (texts.All(text => text.ContentEquals(texts[0]))) continue;

			var original = await before.GetDocument(id)!.GetTextAsync(cancellationToken);
			var changes = new List<(int Copy, TextChange Change)>();

			for (var copy = 0; copy < copies.Length; copy++)
			{
				var made = await after.GetDocument(copies[copy])!.GetTextChangesAsync(before.GetDocument(copies[copy])!, cancellationToken);
				changes.AddRange(made.Select(change => (copy, change)));
			}

			var merged = new List<TextChange>();

			foreach (var (span, members) in Regions(changes))
			{
				var unchanged = original.ToString(span);

				var results = Enumerable.Range(0, copies.Length)
					.Select(copy => Applied(original, span, members.Where(member => member.Copy == copy).Select(member => member.Change)))
					.Where(result => !string.Equals(result, unchanged, StringComparison.Ordinal))
					.Distinct(StringComparer.Ordinal)
					.ToArray();

				if (results.Length == 0) continue;

				if (results.Length > 1)
				{
					disagreements.Add($"{document.FilePath}:{original.Lines.GetLinePosition(span.Start).Line + 1}");
				}

				merged.Add(new TextChange(span, results[0]));
			}

			after = after.WithDocumentText(copies, original.WithChanges(merged));
		}

		return (after, [.. disagreements.Distinct(StringComparer.Ordinal)]);
	}

	/// <summary>
	/// <paramref name="changes"/> grouped by the region of the original text they reach, in order. Changes are one
	/// region where they overlap, or where one is an insertion at the other's edge: <c>Door</c> inserted in front of
	/// <c>Lock</c> and <c>Lock</c> replaced by <c>DoorLock</c> are one edit described two ways. Two replacements that
	/// only meet end to start are two edits, and two regions.
	/// </summary>
	private static List<(TextSpan Span, List<(int Copy, TextChange Change)> Members)> Regions(
		IEnumerable<(int Copy, TextChange Change)> changes)
	{
		var regions = new List<(TextSpan Span, List<(int Copy, TextChange Change)> Members)>();

		foreach (var change in changes.OrderBy(change => change.Change.Span.Start).ThenBy(change => change.Change.Span.End))
		{
			var span = change.Change.Span;

			if (regions.Count > 0)
			{
				var (region, members) = regions[^1];
				var insertionAtEnd = members.Any(member => member.Change.Span.IsEmpty && member.Change.Span.Start == region.End);
				var meets = span.Start < region.End || (span.Start == region.End && (span.IsEmpty || insertionAtEnd));

				if (meets)
				{
					members.Add(change);
					regions[^1] = (TextSpan.FromBounds(region.Start, Math.Max(region.End, span.End)), members);
					continue;
				}
			}

			regions.Add((span, [change]));
		}

		return regions;
	}

	/// <summary>
	/// The text <paramref name="changes"/>, all inside <paramref name="region"/> and none overlapping, turn the
	/// region of <paramref name="original"/> into.
	/// </summary>
	private static string Applied(SourceText original, TextSpan region, IEnumerable<TextChange> changes)
	{
		var text = new StringBuilder();
		var at = region.Start;

		foreach (var change in changes.OrderBy(change => change.Span.Start).ThenBy(change => change.Span.End))
		{
			text.Append(original.ToString(TextSpan.FromBounds(at, change.Span.Start))).Append(change.NewText);
			at = change.Span.End;
		}

		return text.Append(original.ToString(TextSpan.FromBounds(at, region.End))).ToString();
	}

	/// <summary>The type a candidate is: an attribute's name binds to its constructor, a name anywhere else to the type.</summary>
	private static ISymbol AsType(ISymbol candidate) =>
		(candidate is IMethodSymbol { MethodKind: MethodKind.Constructor } constructor ? constructor.ContainingType : candidate).OriginalDefinition;

	/// <summary>
	/// Whether <paramref name="candidate"/> is declared at one of <paramref name="declarations"/>. Compared by place
	/// rather than as symbols, because each framework of a multi-targeted project has a compilation of its own, and
	/// the type the name resolved to is one framework's while the candidate is whichever compilation bound the use.
	/// </summary>
	private static bool IsDeclaredAt(ISymbol candidate, HashSet<(string FilePath, TextSpan Span)> declarations) =>
		candidate.Locations.Any(location => location.IsInSource && declarations.Contains((location.SourceTree!.FilePath, location.SourceSpan)));

	/// <summary>
	/// <paramref name="name"/> without the <c>Attribute</c> suffix an attribute is written without, or null where it has
	/// none.
	/// </summary>
	private static string? WithoutAttributeSuffix(string name)
	{
		const string Suffix = "Attribute";

		var hasSuffix = name.Length > Suffix.Length && name.EndsWith(Suffix, StringComparison.Ordinal);

		return hasSuffix ? name[..^Suffix.Length] : null;
	}

	/// <summary>
	/// Whether <paramref name="text"/> has the identifier <paramref name="identifier"/> at <paramref name="start"/>, and
	/// not only the start of a longer one.
	/// </summary>
	private static bool Reads(SourceText text, int start, string identifier)
	{
		var end = start + identifier.Length;
		var fits = start >= 0 && end <= text.Length;
		if (!fits || text.ToString(new TextSpan(start, identifier.Length)) != identifier) return false;

		return end == text.Length || !SyntaxFacts.IsIdentifierPartCharacter(text[end]);
	}

	/// <summary>What became of the ambiguous uses a rename found.</summary>
	/// <param name="Solution">The renamed solution, with the uses that were taken given the new name.</param>
	/// <param name="Taken">The uses that now name the renamed type, whether the renamer gave them the name or this did.</param>
	/// <param name="Guesses">The uses that kept the old name because another candidate is declared in the solution too.</param>
	/// <param name="Touched">The uses that kept the old name because the renamer had changed the text there.</param>
	private sealed record AmbiguousOutcome(
		Solution Solution,
		IReadOnlyList<AmbiguousUse> Taken,
		IReadOnlyList<AmbiguousUse> Guesses,
		IReadOnlyList<AmbiguousUse> Touched);

	/// <summary>One use of the old name that is ambiguous between the renamed type and another.</summary>
	/// <param name="Document">The document it was found in.</param>
	/// <param name="Path">Its file, which every copy of the document another framework compiles shares.</param>
	/// <param name="Span">Its identifier, in the document as it was before the rename.</param>
	/// <param name="Text">The identifier as written there: an attribute is written without its suffix.</param>
	/// <param name="Replacement">What it becomes, in the same form.</param>
	/// <param name="Place">Where it is and what else it could mean, as <c>file:line:column (other)</c>, for the result.</param>
	/// <param name="OtherIsDeclaredHere">
	/// Whether another candidate is declared in this solution, rather than in an assembly it references.
	/// </param>
	private sealed record AmbiguousUse(
		DocumentId Document,
		string Path,
		TextSpan Span,
		string Text,
		string Replacement,
		string Place,
		bool OtherIsDeclaredHere);

	/// <summary>
	/// The errors the rename brings into the projects it changed, each as <c>file:line:column: id: message</c>: in each
	/// project's declarations, where a new name that clashes with another in its scope is reported (<c>CS0101</c>,
	/// <c>CS0102</c>), and in every file the rename changed, where a use that no longer binds is. A warning that the
	/// new name hides an inherited member counts too, since hiding one changes what a call binds to.
	/// <para>
	/// Found by compiling before and after, because the renamed solution carries nothing that says so: Roslyn's renamer
	/// works out which conflicts it could not resolve and returns the solution anyway, and neither the conflicts nor an
	/// annotation marking them reaches the public API, so a scan of the result finds none even for a type renamed to a
	/// name its namespace already holds.
	/// </para>
	/// <para>
	/// An error still where an error of the same id was is the same error, whatever its message now names: see
	/// <see cref="WithoutErrorsStillInPlace"/>. One on a line the rename rewrote is matched by its message with both
	/// names taken out, since a message naming the type names it by whichever name it has. Positions are followed
	/// through the rename's own text changes, and only in files that had an error to follow.
	/// </para>
	/// <para>
	/// What compiles is not checked: a use that binds to another symbol of the new name and still compiles is not an
	/// error, and only comparing what every use bound to before and after would find it. Nor is a method body in a file
	/// the rename did not change -- where an import that brings in a type of the new name from elsewhere makes a use
	/// ambiguous -- since that is most of a solution compiled twice over for one rename, and is left to
	/// <c>rose_diagnostics</c>.
	/// </para>
	/// </summary>
	private static async Task<IReadOnlyList<string>> FindConflictsAsync(
		Solution before,
		Solution after,
		string oldName,
		string newName,
		CancellationToken cancellationToken,
		IWorkProgress? progress)
	{
		var changed = after.GetChanges(before).GetProjectChanges()
			.Select(change => (change.ProjectId, Documents: change.GetChangedDocuments().ToArray()))
			.Where(change => change.Documents.Length > 0)
			.ToArray();

		var names = new Regex(
			$@"\b(?:{Regex.Escape(oldName)}|{Regex.Escape(newName)})\b",
			RegexOptions.CultureInvariant,
			TimeSpan.FromSeconds(1));

		var messages = new Dictionary<DiagnosticEntry, string>(ReferenceEqualityComparer.Instance);
		var was = new List<DiagnosticEntry>();
		var now = new List<DiagnosticEntry>();
		var inspected = 0;

		foreach (var (projectId, documents) in changed)
		{
			if (before.GetProject(projectId) is not { } old || after.GetProject(projectId) is not { } project) continue;

			progress?.Report(
				$"Checking {project.Name} for conflicts ({inspected + 1}/{changed.Length})",
				100.0 * inspected / changed.Length);

			inspected++;

			foreach (var diagnostic in await ConflictingAsync(old, documents, cancellationToken))
			{
				was.Add(Entry(diagnostic, project.Name, names));
			}

			foreach (var diagnostic in await ConflictingAsync(project, documents, cancellationToken))
			{
				var entry = Entry(diagnostic, project.Name, names);
				messages[entry] = diagnostic.GetMessage(CultureInfo.InvariantCulture);
				now.Add(entry);
			}
		}

		var followed = was.Select(entry => entry.FilePath).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
		var movement = await TextMovement.OfChangesAsync(before, after, followed, cancellationToken);
		var (wasLeft, nowLeft) = WithoutErrorsStillInPlace(was, now, movement);
		var (introduced, _) = DiagnosticDelta.Compare(wasLeft, nowLeft, movement);

		return
		[
			.. introduced
				.Select(entry => $"{entry.FilePath}:{entry.Line}:{entry.Column}: {entry.Id}: {messages[entry]}")
				.Distinct(StringComparer.Ordinal),
		];
	}

	/// <summary>
	/// <paramref name="was"/> and <paramref name="now"/> without the errors that stayed where they were: each error
	/// after the rename at the place an error of the same id moved to, paired with that one.
	/// <para>
	/// Paired whatever the two messages say, because a rename changes what a message names without bringing the error
	/// in. An ambiguity between three types, one of them renamed away, is an ambiguity between the other two: its message
	/// names a different pair, and it was an error before the rename as much as after.
	/// </para>
	/// </summary>
	private static (List<DiagnosticEntry> Was, List<DiagnosticEntry> Now) WithoutErrorsStillInPlace(
		IReadOnlyList<DiagnosticEntry> was,
		IReadOnlyList<DiagnosticEntry> now,
		TextMovement movement)
	{
		var places = new Dictionary<string, Queue<DiagnosticEntry>>(StringComparer.Ordinal);

		foreach (var entry in was)
		{
			if (movement.Map(entry.FilePath, entry.Line, entry.Column) is not { } moved) continue;

			var place = Place(entry, moved.Line, moved.Column);
			if (!places.TryGetValue(place, out var queue)) places[place] = queue = new Queue<DiagnosticEntry>();

			queue.Enqueue(entry);
		}

		var stayed = new HashSet<DiagnosticEntry>(ReferenceEqualityComparer.Instance);
		var arrived = new List<DiagnosticEntry>();

		foreach (var entry in now)
		{
			var wasThere = places.TryGetValue(Place(entry, entry.Line, entry.Column), out var queue)
				&& queue.TryDequeue(out var same)
				&& stayed.Add(same);

			if (!wasThere) arrived.Add(entry);
		}

		return ([.. was.Where(entry => !stayed.Contains(entry))], arrived);

		static string Place(DiagnosticEntry entry, int line, int column) =>
			$"{entry.Id}|{entry.Project}|{entry.FilePath}|{line}:{column}";
	}

	/// <summary>
	/// The diagnostics in <paramref name="project"/> a rename can cause: errors in its declarations and in the
	/// <paramref name="documents"/> the rename changed, and the warnings that a member now hides an inherited one.
	/// Declarations are asked of the whole project because a clash is reported on either of the two declarations, and
	/// the one it lands on need not be in a file the rename changed.
	/// </summary>
	private static async Task<IReadOnlyList<Diagnostic>> ConflictingAsync(
		Project project,
		IReadOnlyList<DocumentId> documents,
		CancellationToken cancellationToken)
	{
		var compilation = await project.GetCompilationAsync(cancellationToken);
		if (compilation is null) return [];

		var found = new List<Diagnostic>(compilation.GetDeclarationDiagnostics(cancellationToken));

		foreach (var id in documents)
		{
			if (project.GetDocument(id) is not { } document) continue;
			if (await document.GetSemanticModelAsync(cancellationToken) is not { } model) continue;

			found.AddRange(model.GetSyntaxDiagnostics(cancellationToken: cancellationToken));
			found.AddRange(model.GetMethodBodyDiagnostics(cancellationToken: cancellationToken));
		}

		return
		[
			.. found.Where(diagnostic => !diagnostic.IsSuppressed
				&& (diagnostic.Severity == DiagnosticSeverity.Error || diagnostic.Id is "CS0108" or "CS0114")),
		];
	}

	/// <summary>
	/// A diagnostic as <see cref="DiagnosticDelta"/> compares it, with the old and the new name taken out of its
	/// message so the same error before and after the rename reads the same.
	/// </summary>
	private static DiagnosticEntry Entry(Diagnostic diagnostic, string project, Regex names)
	{
		var span = diagnostic.Location.GetLineSpan();

		return new DiagnosticEntry
		{
			Id = diagnostic.Id,
			Severity = diagnostic.Severity.ToString(),
			Message = names.Replace(diagnostic.GetMessage(CultureInfo.InvariantCulture), "…"),
			Project = project,
			FilePath = string.IsNullOrEmpty(span.Path) ? null : span.Path,
			Line = span.StartLinePosition.Line + 1,
			Column = span.StartLinePosition.Character + 1,
		};
	}
}
