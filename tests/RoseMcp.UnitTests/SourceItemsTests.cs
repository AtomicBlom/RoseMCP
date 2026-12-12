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
			project: new CompileGlobs(true, _ => GlobReach.Matched),
			frameworks: new() { ["net10.0"] = new CompileGlobs(true, _ => GlobReach.Excluded), ["net9.0"] = new CompileGlobs(true, _ => GlobReach.Matched) });

		using var workspace = new AdhocWorkspace();
		var ten = Add(workspace, "App(net10.0)");
		var nine = Add(workspace, "App(net9.0)");

		sources.For(ten)!.Matches("Any.cs").ShouldBeFalse("net10.0's own evaluation removes it");
		sources.For(nine)!.Matches("Any.cs").ShouldBeTrue();
	}

	[Test]
	public void A_project_targeting_one_framework_answers_with_its_own_globs()
	{
		var sources = Sources(project: CompileGlobs.Listing, frameworks: []);

		using var workspace = new AdhocWorkspace();
		var globs = sources.For(Add(workspace, "App"));

		globs.ShouldNotBeNull();
		globs.Globs.ShouldBeFalse("its evaluation named every file it compiles");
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
		new CompileGlobs(globs, _ => reach).Why("Any.cs").ShouldBe(why);
	}

	/// <summary>No answer for a project the load did not evaluate, so the caller reads the project's text.</summary>
	[Test]
	public void A_project_that_was_not_evaluated_has_no_answer()
	{
		using var workspace = new AdhocWorkspace();

		SourceItems.None.For(Add(workspace, "App")).ShouldBeNull();
	}

	private static SourceItems Sources(CompileGlobs project, Dictionary<string, CompileGlobs> frameworks) =>
		new(new Dictionary<string, ProjectSources>(StringComparer.OrdinalIgnoreCase)
		{
			[ProjectFile] = new ProjectSources(project, frameworks),
		});

	private static Project Add(AdhocWorkspace workspace, string name) =>
		workspace.AddProject(ProjectInfo.Create(
			ProjectId.CreateNewId(), VersionStamp.Create(), name, "App", LanguageNames.CSharp, filePath: ProjectFile));
}
