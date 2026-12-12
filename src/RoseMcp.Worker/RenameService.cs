using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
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

		var ambiguous = await AmbiguousUsesAsync(snapshot.Solution, symbol, cancellationToken);

		var renamed = await Renamer.RenameSymbolAsync(
			snapshot.Solution, symbol, options, request.NewName, cancellationToken);

		renamed = await WithAmbiguousUsesRenamedAsync(
			snapshot.Solution, renamed, ambiguous, symbol.Name, request.NewName, cancellationToken);

		var conflicts = await FindConflictsAsync(renamed, cancellationToken, progress.Slice(70, 95));

		progress?.Report(request.Apply ? "Writing the changed files" : "Building the diff", 95);

		var outcome = await SolutionWriter.ApplyAsync(
			snapshot.Solution, renamed, request.Apply, noteSelfWrite, cancellationToken);

		// Against the old name, and before the caller can act on the result: markup is not part of the
		// compilation, so nothing else in this operation would ever have mentioned it.
		var xamlMentions = await Xaml.XamlReferenceScanner.FindAsync(
			snapshot.Solution, symbol.Name, cancellationToken);

		var notices = new List<string>(snapshot.Notices);

		if (outcome.ChangedFiles.Count == 0) notices.Add("The rename produced no changes.");

		if (ambiguous.Count > 0)
		{
			notices.Add($"Also renamed {ambiguous.Count} use(s) of '{symbol.Name}' listed in ambiguousUses, which bound to nothing "
				+ "because the name was ambiguous between this symbol and another (CS0104). Left alone, each would bind to the "
				+ $"other once the rename lands. Each now names {request.NewName}: check that is the one it meant.");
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
			Applied = request.Apply && outcome.ChangedFiles.Count > 0,
			ChangedFiles = outcome.ChangedFiles,
			Diff = outcome.Diff,
			Conflicts = conflicts,
			AmbiguousUses = [.. ambiguous.Select(use => use.Place)],
			XamlMentions = xamlMentions,
			Notices = notices,
		};

		// Only publish the new solution when it was actually written; a preview must not advance
		// the revision or the snapshot would disagree with disk.
		return new MutationResult<RenameResult>(result, result.Applied ? renamed : null);
	}

	/// <summary>
	/// Every use of <paramref name="symbol"/>'s name that binds to nothing because it is ambiguous between
	/// <paramref name="symbol"/> and something else: <c>CS0104</c>, a type named the same in two imported namespaces.
	/// <para>
	/// Roslyn's renamer takes only what binds to the symbol, so these stay as they are -- and a rename is the usual
	/// way out of exactly this ambiguity, when an implicit using brings in a framework type of the same name. Left
	/// with the old name, each use stops being ambiguous the moment the rename lands and binds to the other
	/// candidate, which can compile. So they are found before the rename, while the ambiguity still says which
	/// symbol each could have meant.
	/// </para>
	/// </summary>
	private static async Task<IReadOnlyList<AmbiguousUse>> AmbiguousUsesAsync(
		Solution solution,
		ISymbol symbol,
		CancellationToken cancellationToken)
	{
		var uses = new List<AmbiguousUse>();
		var renamed = symbol.OriginalDefinition;

		// Only where the symbol can be seen: the projects declaring it and those that depend on them. Anywhere else the
		// name cannot be ambiguous with it, and this reads every token of every document it looks at.
		var declaring = symbol.Locations
			.Where(location => location.IsInSource)
			.Select(location => solution.GetDocumentId(location.SourceTree))
			.OfType<DocumentId>()
			.Select(id => id.ProjectId)
			.ToHashSet();

		var graph = solution.GetProjectDependencyGraph();
		var seeing = declaring
			.SelectMany(graph.GetProjectsThatTransitivelyDependOnThisProject)
			.Concat(declaring)
			.ToHashSet();

		foreach (var document in solution.Projects.Where(project => seeing.Contains(project.Id)).SelectMany(project => project.Documents))
		{
			var root = await document.GetSyntaxRootAsync(cancellationToken);
			if (root is null) continue;

			var named = root.DescendantTokens()
				.Where(token => token.IsKind(SyntaxKind.IdentifierToken) && token.ValueText == symbol.Name)
				.ToArray();

			if (named.Length == 0) continue;

			var model = await document.GetSemanticModelAsync(cancellationToken);
			if (model is null) continue;

			foreach (var token in named)
			{
				if (token.Parent is not { } node) continue;

				var info = model.GetSymbolInfo(node, cancellationToken);
				var bindsToNothing = info.Symbol is null && info.CandidateReason == CandidateReason.Ambiguous;
				if (!bindsToNothing) continue;

				foreach (var candidate in info.CandidateSymbols)
				{
					var definition = await SymbolFinder.FindSourceDefinitionAsync(candidate.OriginalDefinition, solution, cancellationToken)
						?? candidate.OriginalDefinition;

					if (!SymbolEqualityComparer.Default.Equals(definition, renamed)) continue;

					uses.Add(new AmbiguousUse(document.Id, token.Span, Place(document, token)));
					break;
				}
			}
		}

		return uses;
	}

	/// <summary>
	/// <paramref name="renamed"/> with each of <paramref name="uses"/> given the new name. Each use's span is in the
	/// document as it was, so it is moved past whatever the renamer changed before it in the same document, and a use
	/// whose text is no longer the old name there is left alone rather than overwritten.
	/// </summary>
	private static async Task<Solution> WithAmbiguousUsesRenamedAsync(
		Solution before,
		Solution renamed,
		IReadOnlyList<AmbiguousUse> uses,
		string oldName,
		string newName,
		CancellationToken cancellationToken)
	{
		var written = SyntaxFacts.GetKeywordKind(newName) == SyntaxKind.None ? newName : "@" + newName;

		foreach (var group in uses.GroupBy(use => use.Document))
		{
			if (before.GetDocument(group.Key) is not { } original || renamed.GetDocument(group.Key) is not { } current) continue;

			var changes = (await current.GetTextChangesAsync(original, cancellationToken)).ToArray();
			var text = await current.GetTextAsync(cancellationToken);

			var edits = new List<TextChange>();

			foreach (var use in group)
			{
				var shifted = use.Span.Start + changes
					.Where(change => change.Span.End <= use.Span.Start)
					.Sum(change => (change.NewText?.Length ?? 0) - change.Span.Length);

				var span = new TextSpan(shifted, use.Span.Length);
				var stillTheOldName = span.End <= text.Length && text.ToString(span).TrimStart('@') == oldName;

				if (stillTheOldName) edits.Add(new TextChange(span, written));
			}

			renamed = renamed.WithDocumentText(group.Key, text.WithChanges(edits));
		}

		return renamed;
	}

	/// <summary>Where a token sits, as <c>file:line</c>.</summary>
	private static string Place(Document document, SyntaxToken token) =>
		$"{document.FilePath ?? document.Name}:{token.GetLocation().GetLineSpan().StartLinePosition.Line + 1}";

	/// <summary>One use of the old name that is ambiguous between the renamed symbol and another.</summary>
	/// <param name="Document">The document it is in.</param>
	/// <param name="Span">Its identifier, in the document as it was before the rename.</param>
	/// <param name="Place">Where it is, as <c>file:line</c>, for the result.</param>
	private sealed record AmbiguousUse(DocumentId Document, TextSpan Span, string Place);

	/// <summary>
	/// Places where the new name would bind to something else or shadow an existing member. Roslyn
	/// marks these with a conflict annotation rather than refusing, so they have to be surfaced
	/// deliberately -- applying them silently is how a rename quietly changes behaviour.
	/// </summary>
	private static async Task<IReadOnlyList<string>> FindConflictsAsync(
		Solution solution,
		CancellationToken cancellationToken,
		IWorkProgress? progress)
	{
		var conflicts = new List<string>();
		var inspected = 0;
		var total = solution.ProjectIds.Count;

		foreach (var project in solution.Projects)
		{
			progress?.Report(
				$"Checking {project.Name} for conflicts ({inspected + 1}/{total})",
				total == 0 ? 100 : 100.0 * inspected / total);

			inspected++;

			foreach (var document in project.Documents)
			{
				var root = await document.GetSyntaxRootAsync(cancellationToken);
				if (root is null) continue;

				foreach (var node in root.GetAnnotatedNodesAndTokens(ConflictAnnotation.Kind))
				{
					var line = node.GetLocation()?.GetLineSpan().StartLinePosition.Line + 1 ?? 0;
					var description = ConflictAnnotation.GetDescription(
						node.GetAnnotations(ConflictAnnotation.Kind).First());

					conflicts.Add($"{document.FilePath}:{line}: {description}");
				}
			}
		}

		return conflicts;
	}
}
