using Microsoft.Build.Evaluation;
using Microsoft.Extensions.Logging;

namespace RoseMcp.Worker;

/// <summary>
/// Where restore writes a project's <c>project.assets.json</c>, as MSBuild evaluates it: <c>ProjectAssetsFile</c>,
/// under the properties the solution's restore runs with.
/// <para>
/// Restore writes into <c>MSBuildProjectExtensionsPath</c>, which is the project's own <c>obj/</c> only by default.
/// <c>UseArtifactsOutput</c> moves it to <c>artifacts/obj/&lt;project&gt;/</c> beside the <c>Directory.Build.props</c>
/// that asks for it, and a <c>BaseIntermediateOutputPath</c> or <c>MSBuildProjectExtensionsPath</c> set outside the
/// project folder moves it anywhere at all. Probed only in <c>obj/</c>, every such project reads as having no restore
/// output after a restore that worked: the workspace calls itself degraded, restore runs again on every load, and a
/// name an edit leaves unresolved there reads as restore's.
/// </para>
/// <para>
/// Asked only about a project with no assets file in its own <c>obj/</c> (<see cref="RestoreRunner.HasNoRestoreOutput"/>),
/// which is where almost every project keeps one, so a solution laid out the usual way evaluates nothing here. A
/// project that is asked about costs one evaluation, against the restore its missing output would otherwise run.
/// Each project is evaluated once per load, since nothing restore writes can move its own output: the property is
/// decided before any file restore writes is imported.
/// </para>
/// <para>
/// MSBuild must already be registered through <see cref="MSBuildRegistration.Ensure"/>, and the restore it serves runs
/// one project at a time, so nothing here is guarded for concurrent use.
/// </para>
/// </summary>
public sealed class EvaluatedAssetsFiles : IDisposable
{
	private readonly ProjectCollection _collection;
	private readonly ILogger _logger;
	private readonly Dictionary<string, string?> _evaluated = new(RestoreRunner.PathComparer);

	/// <summary>Evaluates under the properties a restore of <paramref name="solutionPath"/> runs with.</summary>
	/// <param name="solutionPath">The solution whose restore writes the output.</param>
	/// <param name="globalProperties">
	/// The properties the solution is loaded and restored with, which win over the ones a solution build defines.
	/// </param>
	/// <param name="logger">Where a project that cannot be evaluated is noted.</param>
	public EvaluatedAssetsFiles(string solutionPath, IReadOnlyDictionary<string, string> globalProperties, ILogger logger)
	{
		// A solution's restore defines SolutionDir and its siblings for every project in it, so an ArtifactsPath or a
		// BaseIntermediateOutputPath built on $(SolutionDir) has to be evaluated with them to land where restore wrote.
		var properties = RestoreRunner.SolutionPropertyValues(solutionPath)
			.ToDictionary(property => property.Key, property => property.Value, StringComparer.OrdinalIgnoreCase);

		foreach (var (name, value) in globalProperties) properties[name] = value;

		_collection = new ProjectCollection(properties);
		_logger = logger;
	}

	/// <summary>
	/// Every project evaluated so far whose evaluation said where its assets file goes, keyed by the full path of its
	/// project file.
	/// </summary>
	public IReadOnlyDictionary<string, string> Known =>
		_evaluated
			.Where(entry => entry.Value is not null)
			.ToDictionary(entry => entry.Key, entry => entry.Value!, RestoreRunner.PathComparer);

	/// <summary>
	/// Where restore writes <paramref name="projectPath"/>'s assets file, whether or not one is there; null where the
	/// project could not be evaluated or names no such place.
	/// </summary>
	public string? Of(string projectPath)
	{
		var full = Path.GetFullPath(projectPath);
		if (_evaluated.TryGetValue(full, out var known)) return known;

		var evaluated = Evaluate(full);
		_evaluated[full] = evaluated;

		return evaluated;
	}

	public void Dispose() => _collection.Dispose();

	/// <summary>
	/// <c>ProjectAssetsFile</c>, which is what the build reads the packages from; where a project does not define it,
	/// the file restore names in <c>MSBuildProjectExtensionsPath</c>, which is where it writes.
	/// </summary>
	private string? Evaluate(string projectPath)
	{
		Project project;
		try
		{
			project = _collection.LoadProject(projectPath);
		}
		catch (Exception exception) when (exception is not OperationCanceledException)
		{
			// A project that does not evaluate here keeps the answer its obj/ gave. The load evaluates every project
			// again once the design-time build is done, and that is where a failure is reported.
			_logger.LogDebug(exception, "Could not evaluate {Project} to learn where restore writes its assets file.", projectPath);

			return null;
		}

		try
		{
			var assets = project.GetPropertyValue("ProjectAssetsFile").Trim();
			if (assets.Length == 0 && project.GetPropertyValue("MSBuildProjectExtensionsPath").Trim() is { Length: > 0 } extensions)
			{
				assets = Path.Combine(extensions, "project.assets.json");
			}

			return assets.Length == 0 ? null : Path.GetFullPath(assets, project.DirectoryPath);
		}
		finally
		{
			_collection.UnloadProject(project);
		}
	}
}
