using Microsoft.CodeAnalysis;

namespace RoseMcp.UnitTests;

/// <summary>
/// Which compilation's evaluated <c>Compile</c> globs answer for a Roslyn project: a multi-targeted project's
/// compilation answers with its own framework's, since a framework can remove what another compiles.
/// </summary>
public sealed class SourceItemsTests
{
	private static readonly string ProjectFile = Path.Combine(Path.GetTempPath(), "rose-unit", "App", "App.csproj");

	[Test]
	public void A_compilation_of_a_multi_targeted_project_answers_with_its_frameworks_globs()
	{
		var sources = Sources(
			project: new ItemGlobs(true, _ => GlobReach.Matched),
			frameworks: new() { ["net10.0"] = new ItemGlobs(true, _ => GlobReach.Excluded), ["net9.0"] = new ItemGlobs(true, _ => GlobReach.Matched) });

		using var workspace = new AdhocWorkspace();
		var ten = Add(workspace, "App(net10.0)");
		var nine = Add(workspace, "App(net9.0)");

		sources.For(ten)!.Compile.Matches("Any.cs").ShouldBeFalse("net10.0's own evaluation removes it");
		sources.For(nine)!.Compile.Matches("Any.cs").ShouldBeTrue();
	}

	[Test]
	public void A_project_targeting_one_framework_answers_with_its_own_globs()
	{
		var sources = Sources(project: ItemGlobs.Listing, frameworks: []);

		using var workspace = new AdhocWorkspace();
		var globs = sources.For(Add(workspace, "App"));

		globs.ShouldNotBeNull();
		globs.Compile.Globs.ShouldBeFalse("its evaluation named every file it compiles");
	}

	/// <summary>
	/// Why a file is out decides the advice: an <c>Exclude</c> or a <c>Remove</c> is lifted in the project's items,
	/// while a file nothing reaches -- in a project that globs elsewhere, or one with no glob at all -- is put in by
	/// naming it. A project that globs is not taken to have excluded every file it does not compile.
	/// </summary>
	[Test]
	[Arguments(GlobReach.Excluded, true, LeftOut.Excluded)]
	[Arguments(GlobReach.Unreached, true, LeftOut.Unreached)]
	[Arguments(GlobReach.Unreached, false, LeftOut.Unnamed)]
	public void A_file_left_out_is_left_out_for_where_the_globs_leave_it(GlobReach reach, bool globs, LeftOut why)
	{
		new ItemGlobs(globs, _ => reach).Why("Any.cs").ShouldBe(why);
	}

	/// <summary>
	/// A framework whose evaluation failed has no answer, nor does the project: the evaluation without a framework
	/// globs nothing, and taken for the framework's it would decline every new file and advise naming it in the
	/// project file, which the SDK refuses as a duplicate <c>Compile</c> item. The caller reads the project's text.
	/// A framework that evaluated keeps its own answer.
	/// </summary>
	[Test]
	public void A_framework_whose_evaluation_failed_has_no_answer()
	{
		var evaluated = Compiling(new ItemGlobs(true, _ => GlobReach.Matched));
		var sources = From(
			own: EvaluatedItems.Listing,
			named: ["netstandard2.0", "net10.0-windows"],
			frameworks: new() { ["netstandard2.0"] = evaluated });

		using var workspace = new AdhocWorkspace();

		sources.For(Add(workspace, "App(net10.0-windows)")).ShouldBeNull("its evaluation failed");
		sources.For(Add(workspace, "App")).ShouldBeNull("the project's own evaluation is not one the build makes");
		sources.For(Add(workspace, "App(netstandard2.0)")).ShouldBeSameAs(evaluated);
	}

	/// <summary>
	/// A project naming one framework in <c>TargetFrameworks</c> is loaded as one compilation, which that framework's
	/// evaluation answers for, and nothing answers for when that evaluation failed.
	/// </summary>
	[Test]
	public void A_single_named_framework_answers_for_the_project_or_nothing_does()
	{
		var evaluated = Compiling(new ItemGlobs(true, _ => GlobReach.Matched));

		using var workspace = new AdhocWorkspace();
		var project = Add(workspace, "App");

		From(EvaluatedItems.Listing, ["net10.0"], new() { ["net10.0"] = evaluated }).For(project).ShouldBeSameAs(evaluated);
		From(EvaluatedItems.Listing, ["net10.0"], []).For(project).ShouldBeNull("its one framework failed to evaluate");
		From(evaluated, [], []).For(project).ShouldBeSameAs(evaluated, "a project naming no framework answers itself");
	}

	/// <summary>No answer for a project the load did not evaluate, so the caller reads the project's text.</summary>
	[Test]
	public void A_project_that_was_not_evaluated_has_no_answer()
	{
		using var workspace = new AdhocWorkspace();

		SourceItems.None.For(Add(workspace, "App")).ShouldBeNull();
	}

	private static SourceItems Sources(ItemGlobs project, Dictionary<string, ItemGlobs> frameworks) =>
		new(new Dictionary<string, ProjectSources>(StringComparer.OrdinalIgnoreCase)
		{
			[ProjectFile] = new ProjectSources(Compiling(project), frameworks.ToDictionary(pair => pair.Key, pair => Compiling(pair.Value))),
		});

	private static SourceItems From(EvaluatedItems own, string[] named, Dictionary<string, EvaluatedItems> frameworks) =>
		new(new Dictionary<string, ProjectSources>(StringComparer.OrdinalIgnoreCase)
		{
			[ProjectFile] = ProjectSources.From(own, named, frameworks),
		});

	/// <summary>An evaluation with <paramref name="globs"/> as its Compile items and no additional files.</summary>
	private static EvaluatedItems Compiling(ItemGlobs globs) => new(globs, ItemGlobs.Listing);

	private static Project Add(AdhocWorkspace workspace, string name) =>
		workspace.AddProject(ProjectInfo.Create(
			ProjectId.CreateNewId(), VersionStamp.Create(), name, "App", LanguageNames.CSharp, filePath: ProjectFile));
}
