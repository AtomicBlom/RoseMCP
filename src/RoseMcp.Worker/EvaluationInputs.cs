using Microsoft.Build.Evaluation;
using Microsoft.Build.Exceptions;
using Microsoft.Extensions.Logging;
using RoseMcp.Contracts;

namespace RoseMcp.Worker;

/// <summary>
/// The files each project's evaluation read besides the project itself: every <c>.props</c> and
/// <c>.targets</c> it imported, resolved under the properties the solution was loaded with.
/// <para>
/// Roslyn's build host reports a project's documents, references and compiler command line, and
/// nothing about what it imported. Without that, the only build files a worker can notice changing
/// are the ones it knows by name -- so an edit to a file brought in with <c>&lt;Import&gt;</c>, or to
/// a <c>Directory.Build.props</c> nearer a project than its solution, changes how the project builds
/// and leaves the workspace answering from the evaluation before the edit, with nothing to say so.
/// </para>
/// <para>
/// Evaluated here rather than read from anything cheaper, because evaluation is the only thing that
/// resolves an import the way the build does: through properties, conditions and SDK resolution. It
/// costs tens of milliseconds a project, against seconds for the design-time build that precedes it.
/// It lists only imports that exist, so a build file that appears still has to be caught by its name.
/// </para>
/// <para>
/// The same evaluation says which source files each project compiles (<see cref="Sources"/>), which is how a
/// file that appears after the load is judged in or out of the build. A multi-targeted project is evaluated
/// once more per framework for that, as the design-time build loads it.
/// </para>
/// </summary>
public sealed class EvaluationInputs
{
	private readonly IReadOnlyDictionary<string, ConfigDiscovery> _discovery;

	/// <summary>What was learned from evaluating a solution's projects.</summary>
	/// <param name="imports">Each evaluated project's imports, keyed by the full path of its project file.</param>
	/// <param name="failures">Projects whose evaluation failed, each with what MSBuild said.</param>
	/// <param name="discovery">
	/// Which analyzer config files each evaluated project discovers, keyed like <paramref name="imports"/>, where
	/// it differs from <see cref="ConfigDiscovery.Both"/>. Null or missing an entry means both.
	/// </param>
	/// <param name="sources">Which source files each evaluated project compiles. Null means none was read.</param>
	public EvaluationInputs(
		IReadOnlyDictionary<string, IReadOnlySet<string>> imports,
		IReadOnlyList<ProjectEvaluationFailure> failures,
		IReadOnlyDictionary<string, ConfigDiscovery>? discovery = null,
		SourceItems? sources = null)
	{
		Imports = imports;
		Failures = failures;
		Unevaluated = [.. failures.Select(failure => failure.Project)];
		_discovery = discovery ?? new Dictionary<string, ConfigDiscovery>();
		Sources = sources ?? SourceItems.None;
	}

	/// <summary>Nothing evaluated.</summary>
	public static EvaluationInputs None { get; } = new(new Dictionary<string, IReadOnlySet<string>>(), []);

	/// <summary>Each evaluated project's imports, keyed by the full path of its project file.</summary>
	public IReadOnlyDictionary<string, IReadOnlySet<string>> Imports { get; }

	/// <summary>
	/// Projects whose evaluation failed here, so what they import is unknown. The design-time build can
	/// still have loaded them: a project whose targets ship only with Visual Studio's MSBuild evaluates
	/// there and not against the SDK.
	/// </summary>
	public IReadOnlyList<string> Unevaluated { get; }

	/// <summary>
	/// Each project in <see cref="Unevaluated"/>, with what MSBuild said and whether the project names an
	/// SDK, which decides whether its failure is expected.
	/// </summary>
	public IReadOnlyList<ProjectEvaluationFailure> Failures { get; }

	/// <summary>Which source files each evaluated project compiles, by its evaluated <c>Compile</c> globs.</summary>
	public SourceItems Sources { get; }

	/// <summary>Every file any project imported, each once.</summary>
	public IEnumerable<string> Files =>
		Imports.Values.SelectMany(files => files).Distinct(StringComparer.OrdinalIgnoreCase);

	/// <summary>
	/// Which analyzer config files <paramref name="projectPath"/> discovers. Both for a project that was not
	/// evaluated, since both is what a project that says nothing gets, and an evaluation that failed said nothing.
	/// </summary>
	public ConfigDiscovery DiscoveryFor(string projectPath) =>
		_discovery.TryGetValue(Path.GetFullPath(projectPath), out var discovery) ? discovery : ConfigDiscovery.Both;

	/// <summary>
	/// Evaluates each project once under <paramref name="globalProperties"/>, which must be the
	/// properties the design-time build used, since a configuration can decide what is imported.
	/// MSBuild must already be registered through <see cref="MSBuildRegistration.Ensure"/>.
	/// </summary>
	/// <param name="projectPaths">The project files to evaluate. Repeats are evaluated once.</param>
	/// <param name="globalProperties">The properties the solution was loaded with.</param>
	/// <param name="logger">Where a project that cannot be evaluated is reported.</param>
	/// <param name="cancellationToken">Checked between projects.</param>
	public static EvaluationInputs Evaluate(
		IEnumerable<string> projectPaths,
		IReadOnlyDictionary<string, string> globalProperties,
		ILogger logger,
		CancellationToken cancellationToken)
	{
		var imports = new Dictionary<string, IReadOnlySet<string>>(StringComparer.OrdinalIgnoreCase);
		var failures = new List<ProjectEvaluationFailure>();
		var discovery = new Dictionary<string, ConfigDiscovery>(StringComparer.OrdinalIgnoreCase);
		var sources = new Dictionary<string, ProjectSources>(StringComparer.OrdinalIgnoreCase);

		using var collection = new ProjectCollection(
			globalProperties.ToDictionary(property => property.Key, property => property.Value));

		foreach (var path in projectPaths.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase))
		{
			cancellationToken.ThrowIfCancellationRequested();

			try
			{
				var project = collection.LoadProject(path);

				imports[path] = project.Imports
					.Select(import => Path.GetFullPath(import.ImportedProject.FullPath))
					.ToHashSet(StringComparer.OrdinalIgnoreCase);

				var configs = Discovery(project);
				if (configs != ConfigDiscovery.Both) discovery[path] = configs;

				if (SourcesOf(collection, project, logger) is { } compiled) sources[path] = compiled;

				collection.UnloadProject(project);
			}
			catch (Exception exception) when (exception is not OperationCanceledException)
			{
				// Whatever evaluation throws means the same thing here: this project's imports are
				// unknown, and only the ambient walk watches its build files. An invalid project, a
				// missing SDK and a resolver error all end up here, and none of them should fail a
				// load the design-time build has already completed.
				failures.Add(Failure(path, exception));
				logger.LogWarning(
					exception,
					"Could not evaluate {Project} to read its imports; only its ambient build files are tracked.",
					path);
			}
		}

		return new EvaluationInputs(imports, failures, discovery, new SourceItems(sources));
	}

	/// <summary>
	/// What a failed evaluation reports: MSBuild's message without the project path it appends, so one
	/// cause failing every project folds to one message, and whether the project names an SDK.
	/// <para>
	/// A project file that cannot be read is counted as naming one. Such a project fails the design-time
	/// build too, so calling it expected would hide the one evaluation failure nobody can explain away.
	/// </para>
	/// </summary>
	private static ProjectEvaluationFailure Failure(string path, Exception exception)
	{
		var message = exception is InvalidProjectFileException invalid ? invalid.BaseMessage : exception.Message;

		bool namesSdk;
		try
		{
			namesSdk = ProjectItemStyle.NamesSdk(File.ReadAllText(path));
		}
		catch (Exception unreadable) when (unreadable is IOException or UnauthorizedAccessException)
		{
			namesSdk = true;
		}

		return new ProjectEvaluationFailure { Project = path, Message = message, NamesSdk = namesSdk };
	}

	/// <summary>
	/// The <c>Compile</c> globs of <paramref name="project"/>, and of each of its frameworks where it names several
	/// in <c>TargetFrameworks</c> and none in <c>TargetFramework</c>.
	/// <para>
	/// That is the condition on which the design-time build loads one compilation per framework, each evaluated
	/// with <c>TargetFramework</c> set, so a <c>Compile Remove</c> conditioned on a framework is seen only in the
	/// framework's own evaluation. Only such a project pays for more than the evaluation already made.
	/// </para>
	/// <para>
	/// Null where the project's globs cannot be read, and a framework whose evaluation fails keeps the project's
	/// answer: either way the caller is left with an answer no worse than the project's text, and the load,
	/// which the design-time build has already completed, goes on.
	/// </para>
	/// </summary>
	private static ProjectSources? SourcesOf(ProjectCollection collection, Project project, ILogger logger)
	{
		CompileGlobs own;
		try
		{
			own = GlobsOf(project);
		}
		catch (Exception exception) when (exception is not OperationCanceledException)
		{
			logger.LogWarning(
				exception,
				"Could not read the Compile items of {Project}; its project file decides which new files it compiles.",
				project.FullPath);
			return null;
		}

		var frameworks = new Dictionary<string, CompileGlobs>(StringComparer.OrdinalIgnoreCase);

		var targetsSeveral = string.IsNullOrWhiteSpace(project.GetPropertyValue("TargetFramework"));
		var named = targetsSeveral
			? project.GetPropertyValue("TargetFrameworks").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
			: [];

		foreach (var framework in named.Distinct(StringComparer.OrdinalIgnoreCase))
		{
			var properties = new Dictionary<string, string>(project.GlobalProperties, StringComparer.OrdinalIgnoreCase)
			{
				["TargetFramework"] = framework,
			};

			try
			{
				var inner = collection.LoadProject(project.FullPath, properties, toolsVersion: null);
				frameworks[framework] = GlobsOf(inner);
				collection.UnloadProject(inner);
			}
			catch (Exception exception) when (exception is not OperationCanceledException)
			{
				logger.LogWarning(
					exception,
					"Could not evaluate {Project} for {Framework}; the project's own Compile items answer for it.",
					project.FullPath,
					framework);
			}
		}

		return new ProjectSources(own, frameworks);
	}

	/// <summary>
	/// The globs of one evaluation's <c>Compile</c> items, each already less its excludes and the removes after it.
	/// <para>
	/// A path is matched relative to the project's directory as well as whole. MSBuild roots each glob it hands
	/// back at the directory of the file that declared the item -- the SDK's own folder, for the default
	/// <c>**/*.cs</c> -- while evaluation expands it against the project's, so a full path under the project matches
	/// nothing and the path relative to the project, joined to that root, matches what evaluation would. The whole
	/// path is for a glob an import wrote as an absolute path, which no root changes.
	/// </para>
	/// </summary>
	private static CompileGlobs GlobsOf(Project project)
	{
		var globs = project.GetAllGlobs("Compile")
			.Select(glob => glob.MsBuildGlob)
			.Where(glob => glob is not null)
			.ToArray();

		if (globs.Length == 0) return CompileGlobs.Listing;

		var directory = project.DirectoryPath;

		return new CompileGlobs(true, path =>
		{
			var relative = Path.GetRelativePath(directory, path);
			return globs.Any(glob => glob.IsMatch(relative) || glob.IsMatch(path));
		});
	}

	/// <summary>
	/// Which analyzer config files an evaluated project discovers. Each kind is turned off only by the property
	/// saying false, which is the condition the compiler's own targets test.
	/// </summary>
	private static ConfigDiscovery Discovery(Project project)
	{
		var discovery = ConfigDiscovery.Both;

		if (IsFalse(project, "DiscoverEditorConfigFiles")) discovery &= ~ConfigDiscovery.EditorConfig;
		if (IsFalse(project, "DiscoverGlobalAnalyzerConfigFiles")) discovery &= ~ConfigDiscovery.GlobalConfig;

		return discovery;
	}

	private static bool IsFalse(Project project, string property) =>
		string.Equals(project.GetPropertyValue(property).Trim(), "false", StringComparison.OrdinalIgnoreCase);
}
