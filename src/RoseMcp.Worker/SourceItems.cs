using Microsoft.CodeAnalysis;

namespace RoseMcp.Worker;

/// <summary>
/// Which files each project hands the compiler, as its evaluation says: its <c>Compile</c> and its
/// <c>AdditionalFiles</c> items -- each glob less what it excludes and what is removed after it, and each file the
/// evaluation names -- for each framework of a project that targets several.
/// <para>
/// A project's own text cannot answer this. A <c>&lt;Project&gt;</c> that imports its SDK through another file --
/// a wrapper SDK's <c>Sdk.props</c> and <c>Sdk.targets</c> -- globs its directory exactly as one naming the SDK does,
/// and its text reads as a project listing its files. A <c>Compile Remove</c> in an import, or one conditioned on a
/// framework, leaves out a file the text puts in. Either way a new file lands outside the compilation the build has
/// it in, where every use of what it declares is an error the build does not have, or inside one the build leaves
/// it out of. Additional files are the same question for a source generator's inputs: a package's targets that glob
/// a project's markup into <c>AdditionalFiles</c> decide what its generator sees, and a page written after the load
/// that the generator never sees leaves its code-behind reporting every member the generator would have written.
/// </para>
/// <para>
/// Taken at load from the evaluation that reads each project's imports, plus one a framework for a project the
/// design-time build evaluates per framework, so a read pays nothing for it. A project that could not be evaluated
/// has no answer here, and the caller falls back to its text.
/// </para>
/// </summary>
public sealed class SourceItems
{
	private readonly IReadOnlyDictionary<string, ProjectSources> _projects;

	/// <summary>What was evaluated.</summary>
	/// <param name="projects">Each evaluated project's items, keyed by the full path of its project file.</param>
	public SourceItems(IReadOnlyDictionary<string, ProjectSources> projects) => _projects = projects;

	/// <summary>Nothing evaluated, so every answer falls back to a project's text.</summary>
	public static SourceItems None { get; } =
		new(new Dictionary<string, ProjectSources>(StringComparer.OrdinalIgnoreCase));

	/// <summary>Whether any evaluation takes files into <c>AdditionalFiles</c>, by a glob or by name.</summary>
	public bool AnyAdditionalFiles => _projects.Values.Any(sources =>
		sources.Project?.Additional.TakesAny == true || sources.Frameworks.Values.Any(items => items.Additional.TakesAny));

	/// <summary>
	/// The items <paramref name="project"/> evaluated, or null where it was not evaluated.
	/// <para>
	/// One compilation of a multi-targeted project answers with its own framework's, which the name the
	/// design-time build gave it carries in brackets: <c>App(net10.0)</c>. Any other answers with the project's,
	/// where the project has an answer of its own (<see cref="ProjectSources.From"/>).
	/// </para>
	/// </summary>
	public EvaluatedItems? For(Project project)
	{
		if (project.FilePath is not { Length: > 0 } file) return null;
		if (!_projects.TryGetValue(Path.GetFullPath(file), out var sources)) return null;

		foreach (var (framework, items) in sources.Frameworks)
		{
			if (project.Name.EndsWith($"({framework})", StringComparison.OrdinalIgnoreCase)) return items;
		}

		return sources.Project;
	}
}

/// <summary>What one project file's evaluation hands the compiler.</summary>
/// <param name="Project">
/// The answer for a compilation no framework answers for: the project's own evaluation for a project naming no
/// framework in <c>TargetFrameworks</c>, the one framework's for a project naming one, and null otherwise.
/// </param>
/// <param name="Frameworks">
/// Each framework's evaluation, keyed by framework, for a project that names several and no one. Empty otherwise.
/// </param>
public sealed record ProjectSources(EvaluatedItems? Project, IReadOnlyDictionary<string, EvaluatedItems> Frameworks)
{
	/// <summary>
	/// What a project file's evaluations answer for: its own evaluation, the frameworks it names in
	/// <c>TargetFrameworks</c> where it sets no <c>TargetFramework</c>, and the evaluation of each of those that
	/// succeeded.
	/// <para>
	/// A project naming no framework there answers with its own evaluation. One naming a single framework is loaded
	/// as one compilation, which that framework's evaluation answers for. One naming any has no answer of its own:
	/// the design-time build never evaluates it without a framework, and that evaluation globs nothing, so a
	/// compilation whose framework failed to evaluate would read it as a project naming its files, decline every new
	/// file and advise adding it to the project file -- a duplicate <c>Compile</c> item the SDK refuses to build. Such
	/// a compilation is left with no answer, which sends the caller to the project's text.
	/// </para>
	/// </summary>
	/// <param name="own">The project's evaluation as it stands, with no framework set.</param>
	/// <param name="named">The frameworks it names in <c>TargetFrameworks</c> where it sets no <c>TargetFramework</c>.</param>
	/// <param name="frameworks">The evaluation of each named framework that could be evaluated.</param>
	public static ProjectSources From(
		EvaluatedItems own,
		IReadOnlyList<string> named,
		IReadOnlyDictionary<string, EvaluatedItems> frameworks)
	{
		var none = new Dictionary<string, EvaluatedItems>(StringComparer.OrdinalIgnoreCase);

		if (named.Count == 0) return new ProjectSources(own, none);
		if (named.Count == 1) return new ProjectSources(frameworks.GetValueOrDefault(named[0]), none);

		return new ProjectSources(null, frameworks);
	}
}

/// <summary>One evaluation's items, by the item type the compiler reads them as.</summary>
/// <param name="Compile">The source files it compiles.</param>
/// <param name="Additional">The files it hands analyzers and source generators as additional texts.</param>
public sealed record EvaluatedItems(ItemGlobs Compile, ItemGlobs Additional)
{
	/// <summary>An evaluation with no glob for either: every file it has is named.</summary>
	public static EvaluatedItems Listing { get; } = new(ItemGlobs.Listing, ItemGlobs.Listing);
}

/// <summary>One evaluation's items of one type: the globs that take files in, and the files it names.</summary>
/// <param name="Globs">
/// Whether any item of the type is a glob. False for a project that names each file it has of that type.
/// </param>
/// <param name="Reach">
/// Where a full path stands against them: taken in by a glob or a name, taken out again by an exclude or a remove, or
/// never reached.
/// </param>
public sealed record ItemGlobs(bool Globs, Func<string, GlobReach> Reach)
{
	/// <summary>An evaluation with no glob of the type: nothing it does not already name is taken in.</summary>
	public static ItemGlobs Listing { get; } = new(false, _ => GlobReach.Unreached);

	/// <summary>
	/// Whether the evaluation names any file of the type outright. A name is followed as well as a glob, so a file
	/// named but absent when the project loaded -- <c>NativeMethods.txt</c>, <c>stylecop.json</c> -- is taken in when
	/// it appears.
	/// </summary>
	public bool Names { get; init; }

	/// <summary>Whether anything of the type is taken in at all, by a glob or a name.</summary>
	public bool TakesAny => Globs || Names;

	/// <summary>
	/// The metadata a file these take in shows analyzers and source generators, keyed as the build's own analyzer
	/// config keys it: <c>build_metadata.AdditionalFiles.SourceItemType</c>. Empty for a file nothing takes in, and
	/// short of a value the evaluation cannot settle without the file's own metadata; null where the project makes no
	/// metadata visible to the compiler.
	/// </summary>
	public Func<string, IReadOnlyDictionary<string, string>>? Metadata { get; init; }

	/// <summary>Whether a glob or a name takes <paramref name="path"/> in and nothing takes it out again.</summary>
	public bool Matches(string path) => Reach(path) == GlobReach.Matched;

	/// <summary>
	/// Why <paramref name="path"/> is out of the build, for one these globs do not match: excluded by a glob that
	/// reaches it, else beyond the reach of every glob, else in a project with no glob at all.
	/// </summary>
	public LeftOut Why(string path) =>
		Reach(path) == GlobReach.Excluded ? LeftOut.Excluded
			: Globs ? LeftOut.Unreached
			: LeftOut.Unnamed;
}

/// <summary>
/// Where one evaluation's items of a type leave a path, which is also why a file they leave out is out: a project
/// that globs reaches no further than the folders its globs name, and one that reaches a file can still exclude it.
/// </summary>
public enum GlobReach
{
	/// <summary>No glob takes it in, and nothing names it.</summary>
	Unreached,

	/// <summary>A glob takes it in, and an <c>Exclude</c> on that item or a <c>Remove</c> after it takes it out.</summary>
	Excluded,

	/// <summary>A glob or a name takes it in and nothing takes it out.</summary>
	Matched,
}

/// <summary>
/// Why a project's build leaves out a source file in its folder, which decides what the caller is told to do about
/// it. Ordered by how specific the reason is, so of several compilations of one project file the most specific
/// answers.
/// </summary>
public enum LeftOut
{
	/// <summary>The project names each file it compiles, and not this one: naming it puts it in.</summary>
	Unnamed,

	/// <summary>The project globs, but no glob of its reaches this file: naming it puts it in.</summary>
	Unreached,

	/// <summary>A glob reaches the file and an <c>Exclude</c> or a <c>Remove</c> takes it out again.</summary>
	Excluded,
}
