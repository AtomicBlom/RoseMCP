using System.Text.RegularExpressions;
using Microsoft.Build.Construction;
using Microsoft.Build.Definition;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Evaluation.Context;
using Microsoft.Build.Exceptions;
using Microsoft.Build.Execution;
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
/// The same evaluation says which files each project hands the compiler (<see cref="Sources"/>) -- the sources it
/// compiles and the additional files it gives analyzers and generators -- which is how a file that appears after
/// the load is judged in or out of the build. A project the design-time build evaluates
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

	/// <summary>
	/// Which files each evaluated project hands the compiler, by its evaluated items: the sources it compiles and the
	/// additional files its analyzers and generators read.
	/// </summary>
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
	/// The <c>Compile</c> and <c>AdditionalFiles</c> items of <paramref name="project"/>, and of each of its frameworks
	/// where it names any in <c>TargetFrameworks</c> and none in <c>TargetFramework</c>.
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
		EvaluatedItems own;
		try
		{
			own = ItemsOf(project, logger);
		}
		catch (Exception exception) when (exception is not OperationCanceledException)
		{
			logger.LogWarning(
				exception,
				"Could not read the items of {Project}; its project file decides which new files it compiles.",
				project.FullPath);
			return null;
		}

		var frameworks = new Dictionary<string, EvaluatedItems>(StringComparer.OrdinalIgnoreCase);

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
				frameworks[framework] = ItemsOf(inner, logger);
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

	/// <summary>An item reference written plainly, <c>@(Type)</c>: no transform and no separator, so the items it brings are the files themselves.</summary>
	private static readonly Regex ItemReference = new(@"@\(\s*([A-Za-z_][\w.-]*)\s*\)", RegexOptions.CultureInvariant);

	/// <summary>
	/// What one evaluation hands the compiler as sources and as additional texts. The items that take in another
	/// type's are found once for both, and a condition is evaluated against one instance of the evaluation, made only
	/// if one is needed.
	/// <para>
	/// The additional files are read under a catch of their own. Reading them follows more references and settles
	/// metadata, and a failure there leaves a project with no additional files to take in until it loads again; sent
	/// back to its text instead, it would also lose the evaluation's answer about its sources, which the text gets
	/// wrong for a project importing its SDK or removing files in an import.
	/// </para>
	/// </summary>
	private static EvaluatedItems ItemsOf(Project project, ILogger logger)
	{
		var references = Referencing(project);

		ProjectInstance? instance = null;
		bool Holds(string condition) => (instance ??= project.CreateProjectInstance()).EvaluateCondition(condition);

		var compile = GlobsOf(project, "Compile", references, Holds);

		ItemGlobs additional;
		try
		{
			additional = GlobsOf(project, "AdditionalFiles", references, Holds);
		}
		catch (Exception exception) when (exception is not OperationCanceledException)
		{
			logger.LogWarning(
				exception,
				"Could not read the additional files of {Project}; one appearing there joins it at the next load.",
				project.FullPath);

			additional = ItemGlobs.Listing;
		}

		return new EvaluatedItems(compile, additional);
	}

	/// <summary>
	/// Every item an evaluation declares outside a target whose <c>Include</c> takes in another type's items, by the
	/// type it declares. One that also excludes something is left out, since what it keeps of the other type is no
	/// glob either has.
	/// </summary>
	private static ILookup<string, ProjectItemElement> Referencing(Project project) => project.GetLogicalProject()
		.OfType<ProjectItemElement>()
		.Where(element => element.Include.Contains("@(", StringComparison.Ordinal) && element.Exclude.Length == 0)
		.Where(element => !element.AllParents.Any(parent => parent is ProjectTargetElement))
		.ToLookup(element => element.ItemType, StringComparer.OrdinalIgnoreCase);

	/// <summary>
	/// The item types whose items <paramref name="itemType"/> takes in whole, each with the item that takes them in:
	/// each plain <c>@(Type)</c> in the <c>Include</c> of an item of it whose conditions hold, and for
	/// <c>AdditionalFiles</c>, each type named in <c>AdditionalFileItemNames</c>, which the compile target turns into
	/// additional files the same way, through no item of the project's.
	/// <para>
	/// A condition is evaluated against the finished evaluation, which is what MSBuild evaluates an item's against:
	/// items are evaluated after every property. One inside a <c>Choose</c> is passed over, since whether its branch
	/// is taken depends on the branches beside it.
	/// </para>
	/// <para>
	/// A list rather than an iterator: an iterator is a type of the worker's implementing an enumerable of a tuple
	/// naming an MSBuild type, and a test that reflects over the worker's types without MSBuild fails to load it.
	/// </para>
	/// </summary>
	/// <param name="project">The evaluation.</param>
	/// <param name="itemType">The item type whose references are wanted.</param>
	/// <param name="references">The items of <paramref name="itemType"/> that take in another type's.</param>
	/// <param name="holds">Whether a condition holds in this evaluation.</param>
	private static List<(string Type, ProjectItemElement? Through)> TakenIn(
		Project project,
		string itemType,
		IEnumerable<ProjectItemElement> references,
		Func<string, bool> holds)
	{
		var taken = new List<(string Type, ProjectItemElement? Through)>();

		foreach (var element in references)
		{
			var chosen = element.AllParents.Any(parent => parent is ProjectChooseElement);
			if (chosen) continue;

			if (!AllHold(element, holds)) continue;

			foreach (Match reference in ItemReference.Matches(element.Include)) taken.Add((reference.Groups[1].Value, element));
		}

		if (!string.Equals(itemType, "AdditionalFiles", StringComparison.OrdinalIgnoreCase)) return taken;

		var named = project.GetPropertyValue("AdditionalFileItemNames")
			.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

		foreach (var type in named) taken.Add((type, null));

		return taken;
	}

	/// <summary>
	/// Whether every condition on <paramref name="element"/> and on what it sits in holds. One on an item's own metadata
	/// does not (<see cref="PerFile"/>).
	/// </summary>
	private static bool AllHold(ProjectElement element, Func<string, bool> holds) =>
		element.AllParents.Prepend(element)
			.Select(scope => scope.Condition)
			.Where(condition => !string.IsNullOrWhiteSpace(condition))
			.All(condition => !PerFile(condition) && holds(condition));

	/// <summary>
	/// Whether <paramref name="text"/> names an item's own metadata, <c>%(Extension)</c>, which has a value file by file
	/// and none for the evaluation as a whole. Evaluated against the evaluation, a condition naming it throws, and what
	/// it decides differs from one file to the next, which no glob can say.
	/// </summary>
	private static bool PerFile(string text) => text.Contains("%(", StringComparison.Ordinal);

	/// <summary>
	/// One evaluation's items of <paramref name="itemType"/>: the globs of its items, each less its excludes and the
	/// removes after it, together with the globs of every item type its items take in whole, and every file the
	/// evaluation names outright.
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
	/// <para>
	/// MSBuild's globs stop at an item reference. A package that gives its generator a project's markup writes
	/// <c>&lt;AdditionalFiles Include="@(ViewMarkup)" /&gt;</c> beside a glob of its own type, and the SDK does the
	/// same for every type named in <c>AdditionalFileItemNames</c>, so the additional files are a glob MSBuild reports
	/// under another name, which is followed here (<see cref="TakenIn"/>); so is a <c>Compile</c> item that takes in
	/// another type's. A <c>Remove</c> of <paramref name="itemType"/> itself is not applied to what such a reference
	/// brings: only a file that appears after the load is judged by this, and the design-time build has already
	/// judged every file there was.
	/// </para>
	/// <para>
	/// A file named without a wildcard is taken in by its name, as the evaluation left it: after every condition and
	/// every <c>Remove</c>. That is how a project hands an analyzer a file of its own -- <c>NativeMethods.txt</c>,
	/// <c>stylecop.json</c> -- and one absent when the project loaded is taken in when it appears.
	/// </para>
	/// </summary>
	private static ItemGlobs GlobsOf(
		Project project,
		string itemType,
		ILookup<string, ProjectItemElement> references,
		Func<string, bool> holds)
	{
		var directory = project.DirectoryPath;
		var visible = VisibleMetadata(project, itemType);

		IMSBuildGlob Parse(IEnumerable<string> specs) =>
			new CompositeGlob(specs.Select(spec => MSBuildGlob.Parse(directory, ProjectCollection.Unescape(spec))));

		var globs = new List<(IMSBuildGlob Include, IMSBuildGlob Gaps, IReadOnlyDictionary<string, string> Metadata)>();
		var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		var pending = new Queue<(string Type, ProjectItemElement[] Through)>([(itemType, [])]);

		while (pending.TryDequeue(out var next))
		{
			if (!seen.Add(next.Type)) continue;

			foreach (var glob in project.GetAllGlobs(next.Type))
			{
				var metadata = MetadataOf(project, itemType, visible, glob.ItemElement, next.Through, holds);
				globs.Add((Parse(glob.IncludeGlobs), Parse(glob.Excludes.Concat(glob.Removes)), metadata));
			}

			foreach (var (taken, through) in TakenIn(project, next.Type, references[next.Type], holds))
			{
				pending.Enqueue((taken, through is null ? next.Through : [through, .. next.Through]));
			}
		}

		var named = Named(project, itemType, visible);

		GlobReach Reach(string path)
		{
			if (named.ContainsKey(path)) return GlobReach.Matched;

			var reached = false;

			foreach (var (include, gaps, _) in globs)
			{
				if (!include.IsMatch(path)) continue;
				if (!gaps.IsMatch(path)) return GlobReach.Matched;

				reached = true;
			}

			return reached ? GlobReach.Excluded : GlobReach.Unreached;
		}

		IReadOnlyDictionary<string, string> Metadata(string path)
		{
			if (named.TryGetValue(path, out var given)) return given;

			var taking = globs.FirstOrDefault(glob => glob.Include.IsMatch(path) && !glob.Gaps.IsMatch(path));

			return taking.Metadata ?? new Dictionary<string, string>();
		}

		return new ItemGlobs(globs.Count > 0, Reach)
		{
			Names = named.Count > 0,
			Metadata = visible.Length == 0 ? null : Metadata,
		};
	}

	/// <summary>
	/// The metadata of <paramref name="itemType"/> the project makes visible to analyzers and generators, by name:
	/// each <c>CompilerVisibleItemMetadata</c> item naming the type. The build writes their values for every file of
	/// the type into the analyzer config it generates, which is the only place a generator can read them.
	/// </summary>
	private static string[] VisibleMetadata(Project project, string itemType) =>
	[
		.. project.GetItems("CompilerVisibleItemMetadata")
			.Where(item => string.Equals(item.EvaluatedInclude, itemType, StringComparison.OrdinalIgnoreCase))
			.Select(item => item.GetMetadataValue("MetadataName").Trim())
			.Where(name => name.Length > 0)
			.Distinct(StringComparer.OrdinalIgnoreCase),
	];

	/// <summary>
	/// What a file <paramref name="declared"/> takes in would carry of the <paramref name="visible"/> metadata once it is
	/// an item of <paramref name="itemType"/>, keyed as the build's analyzer config keys it.
	/// <para>
	/// Weakest first: the defaults <paramref name="itemType"/> defines, those of the type <paramref name="declared"/>
	/// declares, what <paramref name="declared"/> itself sets, then what each item taking that type in sets on the way,
	/// the one declaring <paramref name="itemType"/> last -- which is the order MSBuild copies metadata through an item
	/// reference in. A value written in terms of an item's own metadata, <c>%(Filename)</c>, depends on the file and is
	/// left out, as is one under a condition that does not hold or one that names such metadata (<see cref="PerFile"/>).
	/// </para>
	/// </summary>
	private static IReadOnlyDictionary<string, string> MetadataOf(
		Project project,
		string itemType,
		string[] visible,
		ProjectItemElement declared,
		ProjectItemElement[] through,
		Func<string, bool> holds)
	{
		var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
		if (visible.Length == 0) return new Dictionary<string, string>();

		void Defaults(string type)
		{
			if (!project.ItemDefinitions.TryGetValue(type, out var definition)) return;

			foreach (var name in visible)
			{
				var value = definition.GetMetadataValue(name);
				if (value.Length > 0) values[name] = value;
			}
		}

		void Sets(ProjectItemElement element)
		{
			foreach (var metadata in element.Metadata)
			{
				var isVisible = visible.Contains(metadata.Name, StringComparer.OrdinalIgnoreCase);
				if (!isVisible) continue;

				if (PerFile(metadata.Condition))
				{
					values[metadata.Name] = null;
					continue;
				}

				var applies = string.IsNullOrWhiteSpace(metadata.Condition) || holds(metadata.Condition);
				if (!applies) continue;

				var perFile = PerFile(metadata.Value) || metadata.Value.Contains("@(", StringComparison.Ordinal);
				values[metadata.Name] = perFile ? null : project.ExpandString(metadata.Value);
			}
		}

		Defaults(itemType);
		Defaults(declared.ItemType);
		Sets(declared);

		foreach (var element in through) Sets(element);

		return values
			.Where(pair => !string.IsNullOrEmpty(pair.Value))
			.ToDictionary(pair => VisibleKey(itemType, pair.Key), pair => pair.Value!, StringComparer.OrdinalIgnoreCase);
	}

	/// <summary>
	/// Every file the evaluation names as <paramref name="itemType"/> without a wildcard, by full path, with the
	/// <paramref name="visible"/> metadata the evaluation gave it.
	/// <para>
	/// An item is named when the element that made it lists its path as a fragment of its own: a glob in the same
	/// <c>Include</c>, <c>a.txt;Docs\*.txt</c>, makes items of the element that are not. An item an element took in by
	/// reference is not named by it, and the reference is followed as a glob instead.
	/// </para>
	/// </summary>
	private static Dictionary<string, IReadOnlyDictionary<string, string>> Named(Project project, string itemType, string[] visible)
	{
		var named = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
		var listed = new Dictionary<ProjectItemElement, HashSet<string>>();

		foreach (var item in project.GetItems(itemType))
		{
			if (!listed.TryGetValue(item.Xml, out var paths))
			{
				paths = Listed(project, item.Xml);
				listed[item.Xml] = paths;
			}

			if (FullPath(project.DirectoryPath, item.EvaluatedInclude) is not { } path) continue;
			if (!paths.Contains(path)) continue;

			named[path] = visible
				.Select(name => (Name: name, Value: item.GetMetadataValue(name)))
				.Where(pair => pair.Value.Length > 0)
				.ToDictionary(pair => VisibleKey(itemType, pair.Name), pair => pair.Value, StringComparer.OrdinalIgnoreCase);
		}

		return named;
	}

	/// <summary>
	/// The full paths <paramref name="element"/>'s <c>Include</c> lists outright: each fragment with no wildcard and no
	/// item reference, its properties expanded.
	/// </summary>
	private static HashSet<string> Listed(Project project, ProjectItemElement element)
	{
		var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		foreach (var fragment in element.Include.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
		{
			var isLiteral = !fragment.Contains("@(", StringComparison.Ordinal) && !fragment.Contains("%(", StringComparison.Ordinal);
			if (!isLiteral) continue;

			var expanded = project.ExpandString(fragment);

			var isPath = expanded.Length > 0 && expanded.IndexOfAny(['*', '?', ';']) < 0;
			if (!isPath) continue;

			if (FullPath(project.DirectoryPath, expanded) is { } path) paths.Add(path);
		}

		return paths;
	}
	/// <summary>The key the build's analyzer config gives a visible item metadata value.</summary>
	private static string VisibleKey(string itemType, string name) => $"build_metadata.{itemType}.{name}";

	/// <summary>An item's include as a full path, or null for one that is no path at all.</summary>
	private static string? FullPath(string directory, string include)
	{
		try
		{
			return Path.GetFullPath(Path.Combine(directory, include));
		}
		catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
		{
			return null;
		}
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
