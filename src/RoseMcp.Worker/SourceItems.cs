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
/// Taken from the evaluation the load already makes to read each project's imports, so a read pays nothing for it.
/// A project that could not be evaluated has no answer here, and the caller falls back to its text.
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
	/// design-time build gave it carries in brackets: <c>App(net10.0)</c>. Any other answers with the project's.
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
/// <param name="Project">The project's own evaluation: the only one of a project that targets one framework.</param>
/// <param name="Frameworks">
/// Each framework's evaluation, keyed by framework, for a project that names several and no one. Empty otherwise.
/// </param>
public sealed record ProjectSources(CompileGlobs Project, IReadOnlyDictionary<string, CompileGlobs> Frameworks);

/// <summary>The globs of one evaluation's <c>Compile</c> items.</summary>
/// <param name="Globs">
/// Whether any <c>Compile</c> item is a glob. False for a project that names each file it compiles.
/// </param>
/// <param name="Matches">
/// Whether a full path is matched by one of them and not excluded from it or removed after it. A file named
/// literally is not counted here: the project file's text says that, read fresh, since naming a file is the edit a
/// listing project gets most.
/// </param>
public sealed record CompileGlobs(bool Globs, Func<string, bool> Matches)
{
	/// <summary>An evaluation with no <c>Compile</c> glob: every file it compiles is named.</summary>
	public static CompileGlobs Listing { get; } = new(false, _ => false);
}
