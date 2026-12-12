using Microsoft.Build.Definition;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Evaluation.Context;
using Microsoft.Build.Exceptions;
using Microsoft.Build.Globbing;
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
/// file that appears after the load is judged in or out of the build. A project the design-time build evaluates
/// per framework -- one naming frameworks in <c>TargetFrameworks</c> and none in <c>TargetFramework</c> -- is
/// evaluated once more per framework for that, as that build does.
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
	/// Evaluates each project under <paramref name="globalProperties"/>, which must be the properties the design-time
	/// build used, since a configuration can decide what is imported: once, and once more for each framework of a
	/// project the design-time build evaluates per framework. MSBuild must already be registered through
	/// <see cref="MSBuildRegistration.Ensure"/>.
	/// </summary>
	/// <param name="projectPaths">The project files to evaluate. Repeats are evaluated once.</param>
	/// <param name="globalProperties">The properties the solution was loaded with.</param>
	/// <param name="logger">Where a project that cannot be evaluated is reported.</param>
	/// <param name="cancellationToken">Checked between evaluations.</param>
	/// <param name="buildLoggers">
	/// MSBuild loggers to hear every evaluation here, which MSBuild reports as it starts one -- including any it starts
	/// itself behind a query -- and which is how a test counts them. None by default.
	/// </param>
	public static EvaluationInputs Evaluate(
		IEnumerable<string> projectPaths,
		IReadOnlyDictionary<string, string> globalProperties,
		ILogger logger,
		CancellationToken cancellationToken,
		IEnumerable<Microsoft.Build.Framework.ILogger>? buildLoggers = null)
	{
		var imports = new Dictionary<string, IReadOnlySet<string>>(StringComparer.OrdinalIgnoreCase);
		var failures = new List<ProjectEvaluationFailure>();
		var discovery = new Dictionary<string, ConfigDiscovery>(StringComparer.OrdinalIgnoreCase);
		var sources = new Dictionary<string, ProjectSources>(StringComparer.OrdinalIgnoreCase);

		using var collection = new ProjectCollection(
			globalProperties.ToDictionary(property => property.Key, property => property.Value),
			buildLoggers,
			ToolsetDefinitionLocations.Default);

		// One context for the whole load, so the SDK each project resolves, the files it imports and the directories
		// its globs walk are read once rather than once per project and again per framework.
		var context = EvaluationContext.Create(EvaluationContext.SharingPolicy.Shared);

		foreach (var path in projectPaths.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase))
		{
			cancellationToken.ThrowIfCancellationRequested();

			try
			{
				var project = Load(collection, context, path, properties: null);

				imports[path] = project.Imports
					.Select(import => Path.GetFullPath(import.ImportedProject.FullPath))
					.ToHashSet(StringComparer.OrdinalIgnoreCase);

				var configs = Discovery(project);
				if (configs != ConfigDiscovery.Both) discovery[path] = configs;

				if (SourcesOf(collection, context, project, logger, cancellationToken) is { } compiled) sources[path] = compiled;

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
	/// The <c>Compile</c> globs of <paramref name="project"/>, and of each of its frameworks where it names any in
	/// <c>TargetFrameworks</c> and none in <c>TargetFramework</c>.
	/// <para>
	/// That is the condition on which the design-time build evaluates the project once per framework, with
	/// <c>TargetFramework</c> set, so a <c>Compile Remove</c> conditioned on a framework is seen only in the
	/// framework's own evaluation. Only such a project pays for more than the evaluation already made, one evaluation
	/// a framework.
	/// </para>
	/// <para>
	/// A project naming a single framework there is built the same way but loaded as one compilation, which Roslyn
	/// names without the framework, so nothing asks for that framework's answer by name: its evaluation answers for
	/// the project. The project's own evaluation has no <c>TargetFramework</c>, and a <c>Remove</c> conditioned on
	/// one is not in it.
	/// </para>
	/// <para>
	/// Null where the project's globs cannot be read, and a framework whose evaluation fails has no answer, nor does
	/// the project of one that names frameworks (<see cref="ProjectSources.From"/>): either way the caller falls back
	/// to the project's text, and the load, which the design-time build has already completed, goes on.
	/// </para>
	/// </summary>
	private static ProjectSources? SourcesOf(
		ProjectCollection collection,
		EvaluationContext context,
		Project project,
		ILogger logger,
		CancellationToken cancellationToken)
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
		string[] named = targetsSeveral
			? [.. project.GetPropertyValue("TargetFrameworks")
				.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
				.Distinct(StringComparer.OrdinalIgnoreCase)]
			: [];

		foreach (var framework in named)
		{
			cancellationToken.ThrowIfCancellationRequested();

			var properties = new Dictionary<string, string>(project.GlobalProperties, StringComparer.OrdinalIgnoreCase)
			{
				["TargetFramework"] = framework,
			};

			try
			{
				var inner = Load(collection, context, project.FullPath, properties);
				frameworks[framework] = GlobsOf(inner);
				collection.UnloadProject(inner);
			}
			catch (Exception exception) when (exception is not OperationCanceledException)
			{
				logger.LogWarning(
					exception,
					"Could not evaluate {Project} for {Framework}; its project file decides which new files that framework compiles.",
					project.FullPath,
					framework);
			}
		}

		return ProjectSources.From(own, named, frameworks);
	}

	/// <summary>
	/// Evaluates <paramref name="path"/> keeping a record of the item elements its evaluation took, which is what
	/// <see cref="Project.GetAllGlobs(string)"/> reads: asked of a project loaded without that record, it evaluates
	/// the project all over again to make one.
	/// </summary>
	/// <param name="collection">The collection the project is loaded into, and unloaded from by the caller.</param>
	/// <param name="context">The context every evaluation of one load shares.</param>
	/// <param name="path">The project file.</param>
	/// <param name="properties">The project's global properties; null for the collection's.</param>
	private static Project Load(
		ProjectCollection collection,
		EvaluationContext context,
		string path,
		IDictionary<string, string>? properties) =>
		Project.FromFile(path, new ProjectOptions
		{
			GlobalProperties = properties,
			ProjectCollection = collection,
			LoadSettings = ProjectLoadSettings.RecordEvaluatedItemElements,
			EvaluationContext = context,
		});

	/// <summary>
	/// The globs of one evaluation's <c>Compile</c> items, each less its excludes and the removes after it, rebuilt
	/// from the item specs MSBuild reports.
	/// <para>
	/// Every spec is rooted at the project's directory, which is where evaluation expands an item spec wherever it was
	/// declared. The glob MSBuild hands back roots each spec at the directory of the file that declared it instead --
	/// the SDK's own folder for the default <c>**/*.cs</c>, a <c>Directory.Build.targets</c>' folder for a
	/// <c>Remove</c> written there -- so matched through it, a relative spec reaches into a folder the build never
	/// looks in and misses the project's own. The specs come back with their properties expanded, so an absolute one
	/// names its folder outright, and only the full path is matched: matched relative to the project as well, the
	/// project's own folder would answer to an absolute spec written with <c>$(MSBuildThisFileDirectory)</c> for a
	/// folder of the same name beside the import.
	/// </para>
	/// </summary>
	private static CompileGlobs GlobsOf(Project project)
	{
		var directory = project.DirectoryPath;

		IMSBuildGlob Parse(IEnumerable<string> specs) =>
			new CompositeGlob(specs.Select(spec => MSBuildGlob.Parse(directory, ProjectCollection.Unescape(spec))));

		var items = project.GetAllGlobs("Compile")
			.Select(glob => (Include: Parse(glob.IncludeGlobs), Gaps: Parse(glob.Excludes.Concat(glob.Removes))))
			.ToArray();

		if (items.Length == 0) return CompileGlobs.Listing;

		return new CompileGlobs(true, path =>
		{
			var reached = false;

			foreach (var (include, gaps) in items)
			{
				if (!include.IsMatch(path)) continue;
				if (!gaps.IsMatch(path)) return GlobReach.Matched;

				reached = true;
			}

			return reached ? GlobReach.Excluded : GlobReach.Unreached;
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
