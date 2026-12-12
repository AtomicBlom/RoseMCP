using Microsoft.CodeAnalysis;

namespace RoseMcp.Worker;

/// <summary>
/// Which source files each project compiles, as its evaluation says: the globs of its <c>Compile</c> items, less
/// what they exclude and what is removed after them, for each framework of a project that targets several.
/// <para>
/// A project's own text cannot answer this. A <c>&lt;Project&gt;</c> that imports its SDK through another file --
/// a wrapper SDK's <c>Sdk.props</c> and <c>Sdk.targets</c> -- globs its directory exactly as one naming the SDK does,
/// and its text reads as a project listing its files. A <c>Compile Remove</c> in an import, or one conditioned on a
/// framework, leaves out a file the text puts in. Either way a new file lands outside the compilation the build has
/// it in, where every use of what it declares is an error the build does not have, or inside one the build leaves
/// it out of.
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
	/// <param name="projects">Each evaluated project's sources, keyed by the full path of its project file.</param>
	public SourceItems(IReadOnlyDictionary<string, ProjectSources> projects) => _projects = projects;

	/// <summary>Nothing evaluated, so every answer falls back to a project's text.</summary>
	public static SourceItems None { get; } =
		new(new Dictionary<string, ProjectSources>(StringComparer.OrdinalIgnoreCase));

	/// <summary>
	/// The <c>Compile</c> globs <paramref name="project"/> evaluated, or null where it was not evaluated.
	/// <para>
	/// One compilation of a multi-targeted project answers with its own framework's, which the name the
	/// design-time build gave it carries in brackets: <c>App(net10.0)</c>. Any other answers with the project's,
	/// where the project has an answer of its own (<see cref="ProjectSources.From"/>).
	/// </para>
	/// </summary>
	public CompileGlobs? For(Project project)
	{
		if (project.FilePath is not { Length: > 0 } file) return null;
		if (!_projects.TryGetValue(Path.GetFullPath(file), out var sources)) return null;

		foreach (var (framework, globs) in sources.Frameworks)
		{
			if (project.Name.EndsWith($"({framework})", StringComparison.OrdinalIgnoreCase)) return globs;
		}

		return sources.Project;
	}
}

/// <summary>What one project file's evaluation compiles.</summary>
/// <param name="Project">
/// The answer for a compilation no framework answers for: the project's own evaluation for a project naming no
/// framework in <c>TargetFrameworks</c>, the one framework's for a project naming one, and null otherwise.
/// </param>
/// <param name="Frameworks">
/// Each framework's evaluation, keyed by framework, for a project that names several and no one. Empty otherwise.
/// </param>
public sealed record ProjectSources(CompileGlobs? Project, IReadOnlyDictionary<string, CompileGlobs> Frameworks)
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
		CompileGlobs own,
		IReadOnlyList<string> named,
		IReadOnlyDictionary<string, CompileGlobs> frameworks)
	{
		var none = new Dictionary<string, CompileGlobs>(StringComparer.OrdinalIgnoreCase);

		if (named.Count == 0) return new ProjectSources(own, none);
		if (named.Count == 1) return new ProjectSources(frameworks.GetValueOrDefault(named[0]), none);

		return new ProjectSources(null, frameworks);
	}
}

/// <summary>The globs of one evaluation's <c>Compile</c> items.</summary>
/// <param name="Globs">
/// Whether any <c>Compile</c> item is a glob. False for a project that names each file it compiles.
/// </param>
/// <param name="Reach">
/// Where a full path stands against them. A file named literally is not counted here: the project file's text says
/// that, read fresh, since naming a file is the edit a listing project gets most.
/// </param>
public sealed record CompileGlobs(bool Globs, Func<string, GlobReach> Reach)
{
	/// <summary>An evaluation with no <c>Compile</c> glob: every file it compiles is named.</summary>
	public static CompileGlobs Listing { get; } = new(false, _ => GlobReach.Unreached);

	/// <summary>Whether a glob takes <paramref name="path"/> in and nothing takes it out again.</summary>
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

/// <summary>
/// Where one evaluation's globs leave a path, which is also why a file they leave out is out: a project that globs
/// reaches no further than the folders its globs name, and one that reaches a file can still exclude it.
/// </summary>
public enum GlobReach
{
	/// <summary>No glob takes it in.</summary>
	Unreached,

	/// <summary>A glob takes it in, and an <c>Exclude</c> on that item or a <c>Remove</c> after it takes it out.</summary>
	Excluded,

	/// <summary>A glob takes it in and nothing takes it out.</summary>
	Matched,
}
