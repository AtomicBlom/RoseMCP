using Microsoft.CodeAnalysis;
using RoseMcp.Contracts;

namespace RoseMcp.UnitTests;

/// <summary>
/// When a build file the sweep does not track is still a reason to reload: only when some project could
/// not be evaluated, and so has no import list for the sweep to watch.
/// </summary>
public sealed class DiskSynchronizerTests
{
	/// <summary>
	/// A project that could not be evaluated has no known imports, so a <c>.props</c> or <c>.targets</c>
	/// changing anywhere might be one of them -- and reloading is the only answer that cannot be stale.
	/// </summary>
	[Test]
	public void An_untracked_import_changing_reloads_when_a_project_could_not_be_evaluated()
	{
		using var tree = LoadedTree.Create();
		var synchronizer = new DiskSynchronizer();

		synchronizer.Reset(
			tree.Solution,
			tree.SolutionPath,
			new EvaluationInputs(
				new Dictionary<string, IReadOnlySet<string>>(),
				[new ProjectEvaluationFailure { Project = tree.ProjectPath, Message = "The SDK could not be found.", NamesSdk = true }]));

		synchronizer.UntrackedImportChanged([tree.PathTo("build", "Shared.props")]).ShouldBeTrue();
		synchronizer.UntrackedImportChanged([tree.PathTo("App", "App.csproj.user")]).ShouldBeFalse(
			"only a file a project could import counts");
	}

	/// <summary>
	/// With every project evaluated, each import is tracked and statted by the sweep, so a build file
	/// outside that set cannot change how anything builds.
	/// </summary>
	[Test]
	public void An_untracked_import_changing_is_no_reason_when_every_project_was_evaluated()
	{
		using var tree = LoadedTree.Create();
		var synchronizer = new DiskSynchronizer();

		synchronizer.Reset(
			tree.Solution,
			tree.SolutionPath,
			new EvaluationInputs(
				new Dictionary<string, IReadOnlySet<string>>(StringComparer.OrdinalIgnoreCase)
				{
					[tree.ProjectPath] = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
				},
				[]));

		synchronizer.UntrackedImportChanged([tree.PathTo("build", "Shared.props")]).ShouldBeFalse();
	}

	/// <summary>
	/// A build file appearing where none was at load is found by looking again, not by the watcher having
	/// heard it -- so a watcher that lost the event, or never started, still sends the session round a
	/// reload.
	/// </summary>
	[Test]
	[Arguments("App", "Directory.Build.props")]
	[Arguments("", "Directory.Packages.props")]
	[Arguments("", ".editorconfig")]
	[Arguments("App", "packages.config")]
	[Arguments("", "rosemcp.json")]
	public async Task A_build_file_appearing_where_none_was_at_load_is_a_structural_change(string folder, string name)
	{
		var token = TestContext.Current!.Execution.CancellationToken;
		using var tree = LoadedTree.Create();
		var synchronizer = new DiskSynchronizer();

		synchronizer.Reset(
			tree.Solution,
			tree.SolutionPath,
			new EvaluationInputs(
				new Dictionary<string, IReadOnlySet<string>>(StringComparer.OrdinalIgnoreCase)
				{
					[tree.ProjectPath] = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
				},
				[]));

		var before = await synchronizer.AbsorbNewAsync(tree.Solution, [], token);
		before.StructuralChange.ShouldBeFalse("nothing has appeared yet");

		await File.WriteAllTextAsync(tree.PathTo(folder, name), "<Project />", token);

		var after = await synchronizer.AbsorbNewAsync(tree.Solution, [], token);
		after.StructuralChange.ShouldBeTrue($"{name} appearing changes how the project evaluates");
	}

	/// <summary>
	/// An <c>.editorconfig</c> caught missing by one sweep -- an editor's delete-and-rename save, a checkout
	/// rewriting it -- is removed from every project, and its coming back has to send the session round a
	/// reload. Otherwise the workspace goes on without it: new files written in spaces and LF, and
	/// rose_format calling them formatted, because it reads the same empty options.
	/// </summary>
	[Test]
	public async Task An_editorconfig_that_goes_and_comes_back_is_a_structural_change()
	{
		var token = TestContext.Current!.Execution.CancellationToken;
		using var tree = LoadedTree.Create(editorConfig: true);
		var config = tree.PathTo(".editorconfig");

		var synchronizer = new DiskSynchronizer();
		synchronizer.Reset(tree.Solution, tree.SolutionPath, Evaluated(tree), token);

		File.Delete(config);

		var swept = await synchronizer.SyncAsync(tree.Solution, token);
		synchronizer.Commit(swept.Tracker);

		swept.RemovedCount.ShouldBe(1);
		(await synchronizer.AbsorbNewAsync(swept.Solution, [], token)).StructuralChange.ShouldBeFalse("it is still gone");

		await File.WriteAllTextAsync(config, "root = true", token);

		var absorbed = await synchronizer.AbsorbNewAsync(swept.Solution, [], token);
		absorbed.StructuralChange.ShouldBeTrue("the projects read it again only once they are re-evaluated");
	}

	/// <summary>
	/// A file the load saw and compiled into nothing is excluded on purpose -- a <c>Compile Remove</c>
	/// somewhere in the project's imports -- so absorbing it reports errors against a project that
	/// builds clean.
	/// </summary>
	[Test]
	public async Task A_file_the_load_compiled_into_no_project_is_left_alone()
	{
		var token = TestContext.Current!.Execution.CancellationToken;
		using var tree = LoadedTree.Create(["Program.cs"]);

		var excluded = tree.PathTo("App", "Properties", "AssemblyInfo.cs");
		Directory.CreateDirectory(Path.GetDirectoryName(excluded)!);
		await File.WriteAllTextAsync(excluded, "[assembly: System.Reflection.AssemblyTitle(\"App\")]", token);

		var synchronizer = new DiskSynchronizer();
		synchronizer.Reset(tree.Solution, tree.SolutionPath, Evaluated(tree), token);

		var absorbed = await synchronizer.AbsorbNewAsync(tree.Solution, [], token);

		absorbed.Added.ShouldBeEmpty();
		absorbed.NotInTheBuild.ShouldBeEmpty();
	}

	/// <summary>
	/// The exclusion covers what the load looked at and nothing else, so a file written afterwards is
	/// still absorbed -- which is the whole reason this walk exists.
	/// </summary>
	[Test]
	public async Task A_file_written_after_the_load_is_still_absorbed()
	{
		var token = TestContext.Current!.Execution.CancellationToken;
		using var tree = LoadedTree.Create(["Program.cs"]);

		var synchronizer = new DiskSynchronizer();
		synchronizer.Reset(tree.Solution, tree.SolutionPath, Evaluated(tree), token);

		var written = tree.PathTo("App", "Added.cs");
		await File.WriteAllTextAsync(written, "class Added;", token);

		var absorbed = await synchronizer.AbsorbNewAsync(tree.Solution, [], token);

		absorbed.Added.ShouldHaveSingleItem();
		absorbed.Added.ShouldContain(written);
	}

	/// <summary>
	/// A project the build filled with no documents has said nothing about what it excludes, so its
	/// silence is not read as exclusion -- otherwise a project whose build failed could never absorb
	/// a file again.
	/// </summary>
	[Test]
	public async Task A_project_the_load_left_empty_still_absorbs()
	{
		var token = TestContext.Current!.Execution.CancellationToken;
		using var tree = LoadedTree.Create();

		var onDisk = tree.PathTo("App", "Program.cs");
		await File.WriteAllTextAsync(onDisk, "class Program;", token);

		var synchronizer = new DiskSynchronizer();
		synchronizer.Reset(tree.Solution, tree.SolutionPath, Evaluated(tree), token);

		var absorbed = await synchronizer.AbsorbNewAsync(tree.Solution, [], token);

		absorbed.Added.ShouldContain(onDisk);
	}

	/// <summary>
	/// A project whose text names no SDK -- it imports one through a file of its own -- but whose evaluation globs
	/// its directory compiles a file that appears there. Taking the text's word leaves the file out, and every use
	/// of what it declares reports an error the build does not have.
	/// </summary>
	[Test]
	public async Task A_file_the_evaluated_globs_reach_is_absorbed_whatever_the_project_text_says()
	{
		var token = TestContext.Current!.Execution.CancellationToken;
		using var tree = LoadedTree.Create(["Program.cs"]);

		await File.WriteAllTextAsync(tree.ProjectPath, """<Project><Import Project="..\Wrapper.props" /></Project>""", token);

		var synchronizer = new DiskSynchronizer();
		synchronizer.Reset(tree.Solution, tree.SolutionPath, Evaluated(tree, new CompileGlobs(true, _ => GlobReach.Matched)), token);

		var written = tree.PathTo("App", "Readout.cs");
		await File.WriteAllTextAsync(written, "class Readout;", token);

		var absorbed = await synchronizer.AbsorbNewAsync(tree.Solution, [], token);

		absorbed.Added.ShouldContain(written);
		absorbed.NotInTheBuild.ShouldBeEmpty();
	}

	/// <summary>
	/// A file the evaluated globs leave out -- a <c>Compile Remove</c> the project file's text may not even hold --
	/// is not absorbed, and is reported as left out by a project that globs rather than by one listing its files.
	/// </summary>
	[Test]
	public async Task A_file_the_evaluated_globs_leave_out_is_declined()
	{
		var token = TestContext.Current!.Execution.CancellationToken;
		using var tree = LoadedTree.Create(["Program.cs"]);

		var synchronizer = new DiskSynchronizer();
		synchronizer.Reset(tree.Solution, tree.SolutionPath, Evaluated(tree, ExcludingDrafts(tree)), token);

		var written = tree.PathTo("App", "Drafts", "Sketch.cs");
		Directory.CreateDirectory(Path.GetDirectoryName(written)!);
		await File.WriteAllTextAsync(written, "class Sketch;", token);

		var absorbed = await synchronizer.AbsorbNewAsync(tree.Solution, [], token);

		absorbed.Added.ShouldBeEmpty();
		absorbed.NotInTheBuild.ShouldBe([new NewFileResult.Outside(written, LeftOut.Excluded)]);
	}

	/// <summary>
	/// A file in a folder no glob of a globbing project reaches is out because nothing names it, which naming it in
	/// the project file fixes: not the same advice as for a file an <c>Exclude</c> takes out.
	/// </summary>
	[Test]
	public async Task A_file_no_evaluated_glob_reaches_is_declined_as_unnamed_by_a_globbing_project()
	{
		var token = TestContext.Current!.Execution.CancellationToken;
		using var tree = LoadedTree.Create(["Program.cs"]);

		var source = Path.Combine(Path.GetDirectoryName(tree.ProjectPath)!, "Source");
		var globs = new CompileGlobs(
			true, path => path.StartsWith(source, StringComparison.OrdinalIgnoreCase) ? GlobReach.Matched : GlobReach.Unreached);

		var synchronizer = new DiskSynchronizer();
		synchronizer.Reset(tree.Solution, tree.SolutionPath, Evaluated(tree, globs), token);

		var written = tree.PathTo("App", "Readout.cs");
		await File.WriteAllTextAsync(written, "class Readout;", token);

		var absorbed = await synchronizer.AbsorbNewAsync(tree.Solution, [], token);

		absorbed.Added.ShouldBeEmpty();
		absorbed.NotInTheBuild.ShouldBe([new NewFileResult.Outside(written, LeftOut.Unreached)]);
	}

	/// <summary>
	/// A source file this worker wrote and left out of the snapshot -- <c>rose_add_file</c> into a folder the build
	/// excludes, which said so as it wrote -- is not announced again by the next read as a file that has appeared.
	/// </summary>
	[Test]
	public async Task A_file_a_mutation_wrote_and_left_out_is_not_reported_again()
	{
		var token = TestContext.Current!.Execution.CancellationToken;
		using var tree = LoadedTree.Create(["Program.cs"]);

		var synchronizer = new DiskSynchronizer();
		synchronizer.Reset(tree.Solution, tree.SolutionPath, Evaluated(tree, ExcludingDrafts(tree)), token);

		var written = tree.PathTo("App", "Drafts", "Sketch.cs");
		Directory.CreateDirectory(Path.GetDirectoryName(written)!);
		await File.WriteAllTextAsync(written, "class Sketch;", token);

		synchronizer.AcceptSelfWrites([written]);

		var absorbed = await synchronizer.AbsorbNewAsync(tree.Solution, [], token);

		absorbed.Added.ShouldBeEmpty("the build leaves it out");
		absorbed.NotInTheBuild.ShouldBeEmpty("the write already said why");
	}

	/// <summary>Globs taking in everything in the project's folder but <c>Drafts</c>, which a <c>Remove</c> takes out.</summary>
	private static CompileGlobs ExcludingDrafts(LoadedTree tree)
	{
		var drafts = Path.Combine(Path.GetDirectoryName(tree.ProjectPath)!, "Drafts");

		return new CompileGlobs(
			true, path => path.StartsWith(drafts, StringComparison.OrdinalIgnoreCase) ? GlobReach.Excluded : GlobReach.Matched);
	}

	/// <summary>Every project evaluated, importing nothing, with <paramref name="globs"/> as its Compile items.</summary>
	private static EvaluationInputs Evaluated(LoadedTree tree, CompileGlobs globs) =>
		new(
			new Dictionary<string, IReadOnlySet<string>>(StringComparer.OrdinalIgnoreCase)
			{
				[tree.ProjectPath] = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
			},
			[],
			sources: new SourceItems(new Dictionary<string, ProjectSources>(StringComparer.OrdinalIgnoreCase)
			{
				[tree.ProjectPath] = new ProjectSources(globs, new Dictionary<string, CompileGlobs>()),
			}));

	/// <summary>Every project evaluated, importing nothing.</summary>
	private static EvaluationInputs Evaluated(LoadedTree tree) =>
		new(
			new Dictionary<string, IReadOnlySet<string>>(StringComparer.OrdinalIgnoreCase)
			{
				[tree.ProjectPath] = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
			},
			[]);

	/// <summary>A solution file and one project on disk, loaded into an ad hoc workspace.</summary>
	private sealed class LoadedTree : IDisposable
	{
		private readonly string _root;
		private readonly AdhocWorkspace _workspace;

		private LoadedTree(string root, AdhocWorkspace workspace, string solutionPath, string projectPath)
		{
			_root = root;
			_workspace = workspace;
			SolutionPath = solutionPath;
			ProjectPath = projectPath;
		}

		public string SolutionPath { get; }

		public string ProjectPath { get; }

		public Solution Solution => _workspace.CurrentSolution;

		/// <param name="compiled">
		/// Files written under the project and given to it as documents, standing for what a
		/// design-time build compiled. A tree with none of them stands for a project the build could
		/// not fill.
		/// </param>
		/// <param name="editorConfig">Whether an .editorconfig sits at the root and the project reads it.</param>
		public static LoadedTree Create(string[]? compiled = null, bool editorConfig = false)
		{
			compiled ??= [];
			var root = Directory.CreateTempSubdirectory("rosemcp-sync-").FullName;
			var solutionPath = Path.Combine(root, "Loaded.slnx");
			var projectPath = Path.Combine(root, "App", "App.csproj");

			Directory.CreateDirectory(Path.GetDirectoryName(projectPath)!);
			File.WriteAllText(solutionPath, "<Solution />");

			// SDK-style, so the default globs are what decides a new file's fate and the exclusion
			// recorded at load is what these tests actually exercise.
			File.WriteAllText(projectPath, """<Project Sdk="Microsoft.NET.Sdk" />""");

			var projectId = ProjectId.CreateNewId();
			var documents = new List<DocumentInfo>();

			foreach (var name in compiled)
			{
				var path = Path.Combine(Path.GetDirectoryName(projectPath)!, name);

				Directory.CreateDirectory(Path.GetDirectoryName(path)!);
				File.WriteAllText(path, $"// {name}");

				documents.Add(DocumentInfo.Create(
					DocumentId.CreateNewId(projectId),
					Path.GetFileName(path),
					filePath: path));
			}

			var configs = new List<DocumentInfo>();

			if (editorConfig)
			{
				var path = Path.Combine(root, ".editorconfig");
				File.WriteAllText(path, "root = true");

				configs.Add(DocumentInfo.Create(DocumentId.CreateNewId(projectId), ".editorconfig", filePath: path));
			}

			var workspace = new AdhocWorkspace();
			workspace.AddProject(ProjectInfo.Create(
				projectId,
				VersionStamp.Create(),
				"App",
				"App",
				LanguageNames.CSharp,
				filePath: projectPath,
				documents: documents).WithAnalyzerConfigDocuments(configs));

			return new LoadedTree(root, workspace, solutionPath, projectPath);
		}

		public string PathTo(params string[] parts) => Path.Combine([_root, .. parts]);

		public void Dispose()
		{
			_workspace.Dispose();
			Directory.Delete(_root, recursive: true);
		}
	}
}
