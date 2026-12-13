using System.Runtime.CompilerServices;

using Microsoft.Extensions.Logging.Abstractions;

using RoseMcp.Contracts;

namespace RoseMcp.IntegrationTests;

/// <summary>
/// Whether a new file is in its project's build, judged from the project's evaluated items rather than its text:
/// the <c>Compile</c> items it builds, and the <c>AdditionalFiles</c> it hands its generators. By
/// <c>rose_add_file</c>, and by the read barrier for a file that appears on disk.
/// <para>
/// Each case is one the text gets wrong in a way nothing else in an answer shows. A project importing its SDK
/// through another file reads as listing its files, and a new file it compiles, left out, leaves every use of it
/// reporting an error the build does not have. A framework that removes a folder reads as compiling it, and a file
/// placed there in that framework's compilation has its imports worked out against references it never builds
/// with. An item declared in an import is expanded against the project's folder, not the import's, and a glob
/// matched against the import's reaches a folder the build never looks in.
/// </para>
/// </summary>
public sealed class EvaluatedSourcesTests
{
	/// <summary>
	/// A <c>&lt;Project&gt;</c> naming no SDK, which imports one through files of its own -- as a wrapper SDK's
	/// <c>Sdk.props</c> and <c>Sdk.targets</c> do -- globs its directory like any SDK project.
	/// </summary>
	[Test]
	public async Task A_project_importing_its_sdk_through_another_file_compiles_a_new_file()
	{
		using var fixture = await WrappedAsync();
		await using var session = await TestSession.OpenAsync(fixture);

		var readout = await AddAsync(
			session, fixture.Path("Members", "Library", "Readout.cs"), "public sealed class Readout\n{\n}");

		readout.InTheBuild.ShouldBeTrue("the SDK the wrapper imports globs the project's directory");
		readout.Notices.ShouldNotContain(notice => notice.Contains("lists the files it compiles", StringComparison.Ordinal));

		var user = await AddAsync(
			session,
			fixture.Path("Members", "Library", "ReadoutUser.cs"),
			"public static class ReadoutUser\n{\n    public static Readout Make() => new();\n}");

		user.IntroducedDiagnostics.ShouldBeEmpty("a type in a file the build compiles is in reach");

		var cancellation = TestContext.Current!.Execution.CancellationToken;
		var appeared = fixture.Path("Members", "Library", "Appeared.cs");
		await File.WriteAllTextAsync(appeared, "namespace Library;\n\npublic static class Appeared\n{\n}\n", cancellation);

		var snapshot = await session.ReadAsync(cancellation);

		snapshot.Solution.GetDocumentIdsWithFilePath(appeared).ShouldNotBeEmpty("a file on disk the build compiles joins");
		snapshot.Notices.ShouldNotContain(notice => notice.Contains("lists the files it compiles", StringComparison.Ordinal));
	}

	/// <summary>
	/// A file the project's <c>Compile</c> items remove is out of the build, and said to be for that reason rather
	/// than because the project lists its files. Nothing compiles it, so nothing reports what is wrong with it: a
	/// compile of it would describe a build nobody has, which <c>rose_diagnostics</c> would not show afterwards.
	/// </summary>
	[Test]
	public async Task A_file_the_compile_items_remove_is_out_of_the_build()
	{
		using var fixture = await WrappedAsync();
		await using var session = await TestSession.OpenAsync(fixture);

		var sketch = await AddAsync(
			session,
			fixture.Path("Members", "Library", "Drafts", "Sketch.cs"),
			"public sealed class Sketch\n{\n    public int Width => Missing.Value;\n}");

		sketch.InTheBuild.ShouldBeFalse("the project removes everything under Drafts");
		sketch.Notices.ShouldContain(notice => notice.Contains("Compile items leave this file out", StringComparison.Ordinal));
		sketch.Verified.ShouldBeFalse("no compilation of the build includes it");
		sketch.IntroducedDiagnostics.ShouldBeEmpty("an error in a file nothing compiles is no error of the build's");

		var cancellation = TestContext.Current!.Execution.CancellationToken;
		var appeared = fixture.Path("Members", "Library", "Drafts", "Scrap.cs");
		await File.WriteAllTextAsync(appeared, "namespace Library.Drafts;\n\npublic static class Scrap\n{\n}\n", cancellation);

		var snapshot = await session.ReadAsync(cancellation);

		snapshot.Solution.GetDocumentIdsWithFilePath(appeared).ShouldBeEmpty("the build leaves it out");
		snapshot.Notices.ShouldContain(notice => notice.Contains("Scrap.cs", StringComparison.Ordinal)
			&& notice.Contains("Compile items leave it out", StringComparison.Ordinal));
	}

	/// <summary>
	/// A multi-targeted project that removes a folder from one framework compiles a file there in the other only:
	/// the file goes into that framework's compilation, and one appearing on disk joins that compilation alone. A
	/// file both frameworks compile goes into both, since a compilation left without it reports errors for its
	/// framework that the build does not have.
	/// </summary>
	[Test]
	public async Task A_file_one_framework_removes_goes_to_the_framework_that_compiles_it()
	{
		using var fixture = FixtureSolution.Copy("Hierarchy", "Hierarchy.slnx");
		var cancellation = TestContext.Current!.Execution.CancellationToken;

		await File.WriteAllTextAsync(
			fixture.Path("Hierarchy", "Core", "Core.csproj"),
			"""
			<Project Sdk="Microsoft.NET.Sdk">
			  <PropertyGroup>
			    <TargetFrameworks>net10.0;net9.0</TargetFrameworks>
			    <Nullable>enable</Nullable>
			    <ImplicitUsings>enable</ImplicitUsings>
			  </PropertyGroup>
			  <ItemGroup Condition="'$(TargetFramework)' == 'net10.0'">
			    <Compile Remove="Nine\**" />
			  </ItemGroup>
			</Project>
			""",
			cancellation);

		await using var session = await TestSession.OpenAsync(fixture);

		var placed = await AddAsync(
			session, fixture.Path("Hierarchy", "Core", "Nine", "OnlyNine.cs"), "public sealed class OnlyNine\n{\n}");

		placed.Project.ShouldBe("Core(net9.0)", "net10.0 removes the folder, so only net9.0 compiles the file");
		placed.InTheBuild.ShouldBeTrue();

		var appeared = fixture.Path("Hierarchy", "Core", "Nine", "Appeared.cs");
		await File.WriteAllTextAsync(appeared, "namespace Core.Nine;\n\npublic static class Appeared\n{\n}\n", cancellation);

		var snapshot = await session.ReadAsync(cancellation);

		snapshot.Solution.GetDocumentIdsWithFilePath(appeared)
			.Select(id => snapshot.Solution.GetProject(id.ProjectId)!.Name)
			.ShouldBe(["Core(net9.0)"], "the framework that removes the folder does not compile what appears in it");

		var sharedPath = fixture.Path("Hierarchy", "Core", "Shared.cs");
		var shared = await AddAsync(session, sharedPath, "public sealed class Shared\n{\n}");

		shared.InTheBuild.ShouldBeTrue();

		var after = await session.ReadAsync(cancellation);

		after.Solution.GetDocumentIdsWithFilePath(sharedPath)
			.Select(id => after.Solution.GetProject(id.ProjectId)!.Name)
			.ShouldBe(
				["Core(net10.0)", "Core(net9.0)"],
				ignoreOrder: true,
				"both frameworks compile a file outside the removed folder, so both get it");
	}

	/// <summary>
	/// A <c>Remove</c> in a <c>Directory.Build.targets</c> takes out what the build takes out, whatever path it is
	/// written with. One naming the project's own folder removes that folder; one naming a folder beside the import
	/// leaves the project's folder of the same name alone, and a type declared there is in reach of its neighbours.
	/// Matched through MSBuild's own glob, rooted at the import's folder, the first is missed and the second hits.
	/// A file the build leaves out is written and left out of the workspace, and said to be out once.
	/// </summary>
	[Test]
	public async Task A_remove_an_import_writes_as_an_absolute_path_takes_out_what_the_build_does()
	{
		using var fixture = FixtureSolution.Copy("Members", "Members.slnx");
		var cancellation = TestContext.Current!.Execution.CancellationToken;

		await File.WriteAllTextAsync(
			fixture.Path("Members", "Directory.Build.targets"),
			"""
			<Project>
			  <ItemGroup>
			    <Compile Remove="$(MSBuildProjectDirectory)\Generated\**" />
			    <Compile Remove="$(MSBuildThisFileDirectory)Tools\**" />
			  </ItemGroup>
			</Project>
			""",
			cancellation);

		await using var session = await TestSession.OpenAsync(fixture);

		var emittedPath = fixture.Path("Members", "Library", "Generated", "Emitted.cs");
		var emitted = await AddAsync(session, emittedPath, "public sealed class Emitted\n{\n}");

		emitted.InTheBuild.ShouldBeFalse("the import removes the project's Generated folder");
		emitted.Notices.ShouldContain(notice => notice.Contains("Compile items leave this file out", StringComparison.Ordinal));

		var wrench = await AddAsync(session, fixture.Path("Members", "Library", "Tools", "Wrench.cs"), "public sealed class Wrench\n{\n}");

		wrench.InTheBuild.ShouldBeTrue("the import removes the Tools folder beside itself, not the project's");

		var user = await AddAsync(
			session,
			fixture.Path("Members", "Library", "WrenchUser.cs"),
			"public static class WrenchUser\n{\n    public static Library.Tools.Wrench Make() => new();\n}");

		user.IntroducedDiagnostics.ShouldBeEmpty("a type in a file the build compiles is in reach");

		var appeared = fixture.Path("Members", "Library", "Generated", "Appeared.cs");
		await File.WriteAllTextAsync(appeared, "namespace Library.Generated;\n\npublic static class Appeared\n{\n}\n", cancellation);

		var snapshot = await session.ReadAsync(cancellation);

		snapshot.Solution.GetDocumentIdsWithFilePath(appeared).ShouldBeEmpty("the build leaves it out");
		snapshot.Solution.GetDocumentIdsWithFilePath(emittedPath).ShouldBeEmpty("a file the build leaves out is out of the workspace too");
		snapshot.Notices.ShouldContain(notice => notice.Contains("Appeared.cs", StringComparison.Ordinal)
			&& notice.Contains("Compile items leave it out", StringComparison.Ordinal));
		snapshot.Notices.ShouldNotContain(
			notice => notice.Contains("Emitted.cs", StringComparison.Ordinal), "writing it already said it was out");
	}

	/// <summary>
	/// A <c>Remove</c> in a <c>Directory.Build.targets</c> written as a relative path is relative to the project
	/// that imports it, which is where evaluation expands it: it takes out of a project's own <c>**\*.cs</c> what
	/// the build takes out, not what sits beside the import.
	/// </summary>
	[Test]
	public async Task A_remove_an_import_writes_as_a_relative_path_is_relative_to_the_project()
	{
		using var fixture = FixtureSolution.Copy("Members", "Members.slnx");
		var cancellation = TestContext.Current!.Execution.CancellationToken;

		await File.WriteAllTextAsync(
			fixture.Path("Members", "Library", "Library.csproj"),
			"""
			<Project Sdk="Microsoft.NET.Sdk">
			  <PropertyGroup>
			    <TargetFramework>net10.0</TargetFramework>
			    <Nullable>enable</Nullable>
			    <ImplicitUsings>enable</ImplicitUsings>
			    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
			  </PropertyGroup>
			  <ItemGroup>
			    <Compile Include="**\*.cs" Exclude="bin\**;obj\**" />
			  </ItemGroup>
			</Project>
			""",
			cancellation);

		await File.WriteAllTextAsync(
			fixture.Path("Members", "Directory.Build.targets"),
			"""<Project><ItemGroup><Compile Remove="Generated\**" /></ItemGroup></Project>""",
			cancellation);

		await using var session = await TestSession.OpenAsync(fixture);

		var emitted = await AddAsync(
			session, fixture.Path("Members", "Library", "Generated", "Emitted.cs"), "public sealed class Emitted\n{\n}");

		emitted.InTheBuild.ShouldBeFalse("the import's Remove is relative to the project, whose Generated folder it removes");
		emitted.Notices.ShouldContain(notice => notice.Contains("Compile items leave this file out", StringComparison.Ordinal));

		var kept = await AddAsync(session, fixture.Path("Members", "Library", "Kept.cs"), "public sealed class Kept\n{\n}");

		kept.InTheBuild.ShouldBeTrue("the project's own glob reaches it and nothing removes it");
	}

	/// <summary>
	/// Includes and excludes declared in a <c>Directory.Build.props</c>, in a project that otherwise names its files.
	/// A linked glob written with the import's folder reaches only that folder, not the project's folder of the same
	/// name, and a file there is out because nothing names it -- which naming it fixes, so it is not said to be
	/// excluded. A relative include reaches the project's own folder, and an exclude written with the project's
	/// folder takes out what it names.
	/// </summary>
	[Test]
	public async Task Globs_an_import_declares_reach_what_the_build_reaches()
	{
		using var fixture = FixtureSolution.Copy("Members", "Members.slnx");
		var cancellation = TestContext.Current!.Execution.CancellationToken;

		await File.WriteAllTextAsync(
			fixture.Path("Members", "Library", "Library.csproj"),
			"""
			<Project Sdk="Microsoft.NET.Sdk">
			  <PropertyGroup>
			    <TargetFramework>net10.0</TargetFramework>
			    <Nullable>enable</Nullable>
			    <ImplicitUsings>enable</ImplicitUsings>
			    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
			  </PropertyGroup>
			  <ItemGroup>
			    <Compile Include="Greeter.cs" />
			  </ItemGroup>
			</Project>
			""",
			cancellation);

		await File.WriteAllTextAsync(
			fixture.Path("Members", "Directory.Build.props"),
			"""
			<Project>
			  <Import Project="$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(MSBuildThisFileDirectory)..'))" />
			  <ItemGroup>
			    <Compile Include="$(MSBuildThisFileDirectory)Shared\**\*.cs" Link="Shared\%(RecursiveDir)%(Filename)%(Extension)" />
			    <Compile Include="Additions\**\*.cs" Exclude="$(MSBuildProjectDirectory)\Additions\Scratch\**" />
			  </ItemGroup>
			</Project>
			""",
			cancellation);

		await using var session = await TestSession.OpenAsync(fixture);

		var linked = await AddAsync(
			session, fixture.Path("Members", "Library", "Shared", "Unlinked.cs"), "public sealed class Unlinked\n{\n}");

		linked.InTheBuild.ShouldBeFalse("the linked glob reaches the Shared folder beside the import, not the project's");
		linked.Notices.ShouldContain(notice => notice.Contains("Add it to the project file", StringComparison.Ordinal));
		linked.Notices.ShouldNotContain(notice => notice.Contains("an Exclude or a Remove", StringComparison.Ordinal));

		var added = await AddAsync(
			session, fixture.Path("Members", "Library", "Additions", "Added.cs"), "public sealed class Added\n{\n}");

		added.InTheBuild.ShouldBeTrue("a relative include in an import reaches the project's own folder");

		var scratch = await AddAsync(
			session, fixture.Path("Members", "Library", "Additions", "Scratch", "Draft.cs"), "public sealed class Draft\n{\n}");

		scratch.InTheBuild.ShouldBeFalse("the import's exclude names the project's Scratch folder");
		scratch.Notices.ShouldContain(notice => notice.Contains("an Exclude or a Remove", StringComparison.Ordinal));

		var appeared = fixture.Path("Members", "Library", "Shared", "Appeared.cs");
		await File.WriteAllTextAsync(appeared, "namespace Library.Shared;\n\npublic static class Appeared\n{\n}\n", cancellation);

		var snapshot = await session.ReadAsync(cancellation);

		snapshot.Solution.GetDocumentIdsWithFilePath(appeared).ShouldBeEmpty("no glob of the project's reaches it");
		snapshot.Notices.ShouldContain(notice => notice.Contains("Appeared.cs", StringComparison.Ordinal)
			&& notice.Contains("Add it to the project file", StringComparison.Ordinal));
	}

	/// <summary>
	/// A project naming one framework in <c>TargetFrameworks</c> is built with that framework set, so a
	/// <c>Remove</c> conditioned on it applies -- though the project is loaded as one compilation, which carries no
	/// framework in its name to ask for that framework's answer by.
	/// </summary>
	[Test]
	public async Task A_single_entry_in_target_frameworks_answers_with_that_frameworks_evaluation()
	{
		using var fixture = FixtureSolution.Copy("Hierarchy", "Hierarchy.slnx");
		var cancellation = TestContext.Current!.Execution.CancellationToken;

		await File.WriteAllTextAsync(
			fixture.Path("Hierarchy", "Core", "Core.csproj"),
			"""
			<Project Sdk="Microsoft.NET.Sdk">
			  <PropertyGroup>
			    <TargetFrameworks>net10.0</TargetFrameworks>
			    <Nullable>enable</Nullable>
			    <ImplicitUsings>enable</ImplicitUsings>
			  </PropertyGroup>
			  <ItemGroup Condition="'$(TargetFramework)' == 'net10.0'">
			    <Compile Remove="Nine\**" />
			  </ItemGroup>
			</Project>
			""",
			cancellation);

		await using var session = await TestSession.OpenAsync(fixture);

		var placed = await AddAsync(
			session, fixture.Path("Hierarchy", "Core", "Nine", "OnlyNine.cs"), "public sealed class OnlyNine\n{\n}");

		placed.InTheBuild.ShouldBeFalse("the one framework the project builds removes the folder");
		placed.Notices.ShouldContain(notice => notice.Contains("Compile items leave this file out", StringComparison.Ordinal));

		var beside = await AddAsync(session, fixture.Path("Hierarchy", "Core", "Beside.cs"), "public sealed class Beside\n{\n}");

		beside.InTheBuild.ShouldBeTrue(
			"the framework's evaluation globs the project's folder, which the evaluation without one does not");
	}

	/// <summary>
	/// Reading the imports and the <c>Compile</c> items costs one evaluation a project, and one more a framework of a
	/// project evaluated per framework: the shape of the design-time build, and no more. A project loaded without a
	/// record of its item elements is evaluated again the first time its globs are asked for.
	/// </summary>
	[Test]
	public async Task Each_project_is_evaluated_once_and_once_more_per_framework()
	{
		using var fixture = FixtureSolution.Copy("Hierarchy", "Hierarchy.slnx");
		var cancellation = TestContext.Current!.Execution.CancellationToken;

		MSBuildRegistration.Ensure(fixture.SolutionPath);

		string[] projects =
		[
			fixture.Path("Hierarchy", "App", "App.csproj"),
			fixture.Path("Hierarchy", "App.Tests", "App.Tests.csproj"),
			fixture.Path("Hierarchy", "Core", "Core.csproj"),
		];

		var (failures, evaluations) = await Task.Run(() => Evaluate(projects, cancellation), cancellation);

		failures.ShouldBeEmpty();
		evaluations.ShouldBe(5, "App and App.Tests once each, and Core once and once for each of its two frameworks");
	}

	/// <summary>
	/// Evaluates <paramref name="projects"/>, counting the evaluations MSBuild starts. Kept out of the test so that
	/// nothing naming an MSBuild type is compiled before the test has registered MSBuild, which is what resolves it.
	/// </summary>
	[MethodImpl(MethodImplOptions.NoInlining)]
	private static (IReadOnlyList<ProjectEvaluationFailure> Failures, int Evaluations) Evaluate(
		string[] projects,
		CancellationToken cancellation)
	{
		var evaluations = new EvaluationCount();

		var inputs = EvaluationInputs.Evaluate(
			projects, new Dictionary<string, string>(), NullLogger.Instance, cancellation, [evaluations]);

		return (inputs.Failures, evaluations.Count);
	}

	/// <summary>Counts the evaluations MSBuild starts, as it reports each one beginning.</summary>
	private sealed class EvaluationCount : Microsoft.Build.Framework.ILogger
	{
		private int _count;

		/// <summary>How many evaluations have started.</summary>
		public int Count => Volatile.Read(ref _count);

		/// <inheritdoc/>
		public Microsoft.Build.Framework.LoggerVerbosity Verbosity { get; set; } = Microsoft.Build.Framework.LoggerVerbosity.Quiet;

		/// <inheritdoc/>
		public string? Parameters { get; set; }

		/// <inheritdoc/>
		public void Initialize(Microsoft.Build.Framework.IEventSource eventSource) =>
			eventSource.StatusEventRaised += (_, raised) =>
			{
				if (raised is Microsoft.Build.Framework.ProjectEvaluationStartedEventArgs) Interlocked.Increment(ref _count);
			};

		/// <inheritdoc/>
		public void Shutdown()
		{
		}
	}

	/// <summary>
	/// A package that hands its generator a project's markup globs it into an item type of its own and takes that
	/// type in as <c>AdditionalFiles</c> by reference, which MSBuild's own globs for <c>AdditionalFiles</c> do not
	/// follow. A page written after the load joins as an additional document, so the generator sees it without a
	/// reload; so does a file of a type named in <c>AdditionalFileItemNames</c>, which the compile target takes in
	/// the same way. A reference whose condition does not hold takes nothing in, and a file nothing takes in stays
	/// out.
	/// <para>
	/// The page carries the metadata the build would show the generator, which is how a generator that serves one
	/// item type among several picks its own files out of <c>AdditionalFiles</c>: a page without it is another
	/// package's input to such a generator, and nothing is generated for it.
	/// </para>
	/// </summary>
	[Test]
	public async Task A_file_an_item_reference_takes_into_additional_files_joins_when_it_appears()
	{
		using var fixture = FixtureSolution.Copy("Members", "Members.slnx");
		var cancellation = TestContext.Current!.Execution.CancellationToken;

		var build = Directory.CreateDirectory(fixture.Path("Members", "build")).FullName;

		await File.WriteAllTextAsync(
			Path.Combine(build, "Views.targets"),
			"""
			<Project>
			  <ItemGroup>
			    <CompilerVisibleItemMetadata Include="AdditionalFiles" MetadataName="SourceItemType" />
			  </ItemGroup>
			  <ItemGroup Condition="'$(ViewsEnabled)' == 'true'">
			    <ViewMarkup Include="$(MSBuildProjectDirectory)\**\*.view" Exclude="$(MSBuildProjectDirectory)\obj\**;$(MSBuildProjectDirectory)\bin\**" />
			    <AdditionalFiles Include="@(ViewMarkup)" SourceItemType="ViewMarkup" />
			  </ItemGroup>
			  <ItemGroup>
			    <Sketch Include="$(MSBuildProjectDirectory)\**\*.sketch" />
			  </ItemGroup>
			  <ItemGroup Condition="'$(ViewsEnabled)' != 'true'">
			    <AdditionalFiles Include="@(Sketch)" />
			  </ItemGroup>
			</Project>
			""",
			cancellation);

		await File.WriteAllTextAsync(
			fixture.Path("Members", "Library", "Library.csproj"),
			"""
			<Project Sdk="Microsoft.NET.Sdk">
			  <PropertyGroup>
			    <TargetFramework>net10.0</TargetFramework>
			    <Nullable>enable</Nullable>
			    <ImplicitUsings>enable</ImplicitUsings>
			    <ViewsEnabled>true</ViewsEnabled>
			    <AdditionalFileItemNames>$(AdditionalFileItemNames);Glossary</AdditionalFileItemNames>
			  </PropertyGroup>
			  <ItemGroup>
			    <Glossary Include="**\*.terms" />
			  </ItemGroup>
			  <Import Project="..\build\Views.targets" />
			</Project>
			""",
			cancellation);

		await using var session = await TestSession.OpenAsync(fixture);

		var page = fixture.Path("Members", "Library", "Views", "Shell.view");
		var terms = fixture.Path("Members", "Library", "Words.terms");
		var sketch = fixture.Path("Members", "Library", "Rough.sketch");
		var readme = fixture.Path("Members", "Library", "README.md");

		Directory.CreateDirectory(Path.GetDirectoryName(page)!);
		await File.WriteAllTextAsync(page, "<Shell />", cancellation);
		await File.WriteAllTextAsync(terms, "shell: the outermost view", cancellation);
		await File.WriteAllTextAsync(sketch, "<Rough />", cancellation);
		await File.WriteAllTextAsync(readme, "# Library", cancellation);

		var snapshot = await session.ReadAsync(cancellation);
		var library = snapshot.Solution.Projects.Single(project => project.Name == "Library");
		var additional = library.AdditionalDocuments.Select(document => document.FilePath).ToArray();

		additional.ShouldContain(page, "the package's markup glob, reached through the item reference, takes it in");
		additional.ShouldContain(terms, "AdditionalFileItemNames names the type whose glob takes it in");
		additional.ShouldNotContain(sketch, "the reference to its type is conditioned out");
		additional.ShouldNotContain(readme, "nothing takes it in");
		snapshot.Solution.GetDocumentIdsWithFilePath(page)
			.Select(id => snapshot.Solution.GetDocument(id))
			.ShouldAllBe(document => document == null, "markup is no source file");

		var shown = library.AnalyzerOptions.AnalyzerConfigOptionsProvider
			.GetOptions(library.AnalyzerOptions.AdditionalFiles.Single(file => file.Path == page));

		shown.TryGetValue("build_metadata.AdditionalFiles.SourceItemType", out var itemType)
			.ShouldBeTrue("the project makes SourceItemType visible, and the item taking the page in sets it");
		itemType.ShouldBe("ViewMarkup");
	}

	/// <summary>
	/// A metadata condition written in terms of the item's own metadata, <c>%(Extension)</c>, holds for one file and not
	/// the next, and has no value for the evaluation as a whole. The metadata it guards is left out, the page still
	/// joins with the rest of what the build gives it, and the project's sources are still judged from its
	/// evaluation: a <c>Compile Remove</c> in an import still keeps a draft out, which the project's text, reading an
	/// SDK project as one globbing everything, would not.
	/// </summary>
	[Test]
	public async Task A_condition_on_an_item_s_own_metadata_leaves_the_rest_to_the_evaluation()
	{
		using var fixture = FixtureSolution.Copy("Members", "Members.slnx");
		var cancellation = TestContext.Current!.Execution.CancellationToken;

		var build = Directory.CreateDirectory(fixture.Path("Members", "build")).FullName;

		await File.WriteAllTextAsync(
			Path.Combine(build, "Views.targets"),
			"""
			<Project>
			  <ItemGroup>
			    <CompilerVisibleItemMetadata Include="AdditionalFiles" MetadataName="SourceItemType" />
			    <CompilerVisibleItemMetadata Include="AdditionalFiles" MetadataName="IsPartial" />
			    <ViewMarkup Include="$(MSBuildProjectDirectory)\**\*.view" Exclude="$(MSBuildProjectDirectory)\obj\**;$(MSBuildProjectDirectory)\bin\**" />
			    <AdditionalFiles Include="@(ViewMarkup)" SourceItemType="ViewMarkup">
			      <IsPartial Condition="'%(Extension)' == '.partial'">true</IsPartial>
			    </AdditionalFiles>
			    <Compile Remove="Drafts\**" />
			  </ItemGroup>
			</Project>
			""",
			cancellation);

		await File.WriteAllTextAsync(
			fixture.Path("Members", "Library", "Library.csproj"),
			"""
			<Project Sdk="Microsoft.NET.Sdk">
			  <PropertyGroup>
			    <TargetFramework>net10.0</TargetFramework>
			    <Nullable>enable</Nullable>
			    <ImplicitUsings>enable</ImplicitUsings>
			  </PropertyGroup>
			  <Import Project="..\build\Views.targets" />
			</Project>
			""",
			cancellation);

		await using var session = await TestSession.OpenAsync(fixture);

		var page = fixture.Path("Members", "Library", "Views", "Shell.view");
		var draft = fixture.Path("Members", "Library", "Drafts", "Sketch.cs");
		var kept = fixture.Path("Members", "Library", "Kept.cs");

		Directory.CreateDirectory(Path.GetDirectoryName(page)!);
		Directory.CreateDirectory(Path.GetDirectoryName(draft)!);
		await File.WriteAllTextAsync(page, "<Shell />", cancellation);
		await File.WriteAllTextAsync(draft, "public sealed class Sketch\n{\n}\n", cancellation);
		await File.WriteAllTextAsync(kept, "public sealed class Kept\n{\n}\n", cancellation);

		var snapshot = await session.ReadAsync(cancellation);
		var library = snapshot.Solution.Projects.Single(project => project.Name == "Library");
		var sources = library.Documents.Select(document => document.FilePath).ToArray();

		sources.ShouldContain(kept, "the project's own glob reaches it");
		sources.ShouldNotContain(draft, "the import's Compile Remove takes it out, which only the evaluation knows");
		library.AdditionalDocuments.Select(document => document.FilePath)
			.ShouldContain(page, "the item reference takes it in whatever its metadata's conditions");

		var shown = library.AnalyzerOptions.AnalyzerConfigOptionsProvider
			.GetOptions(library.AnalyzerOptions.AdditionalFiles.Single(file => file.Path == page));

		shown.TryGetValue("build_metadata.AdditionalFiles.SourceItemType", out var itemType).ShouldBeTrue();
		itemType.ShouldBe("ViewMarkup");
		shown.TryGetValue("build_metadata.AdditionalFiles.IsPartial", out _)
			.ShouldBeFalse("its condition depends on the file, which no glob can say");
	}

	/// <summary>
	/// A file a project names outright as an additional file -- <c>NativeMethods.txt</c>, <c>stylecop.json</c>, a
	/// public API list -- is the project's whether or not it was there when the project loaded, as the build has it.
	/// One written afterwards joins as an additional document, so the analyzer reading it sees it without a reload.
	/// <para>
	/// The design-time build reports a named file that is not there, so the load has a document for it until a read
	/// finds the file missing and drops it. The file is written after such a read, which is where only the name can
	/// bring it back.
	/// </para>
	/// </summary>
	[Test]
	public async Task A_file_a_project_names_as_an_additional_file_joins_when_it_appears()
	{
		using var fixture = FixtureSolution.Copy("Members", "Members.slnx");
		var cancellation = TestContext.Current!.Execution.CancellationToken;

		await File.WriteAllTextAsync(
			fixture.Path("Members", "Library", "Library.csproj"),
			"""
			<Project Sdk="Microsoft.NET.Sdk">
			  <PropertyGroup>
			    <TargetFramework>net10.0</TargetFramework>
			    <Nullable>enable</Nullable>
			    <ImplicitUsings>enable</ImplicitUsings>
			  </PropertyGroup>
			  <ItemGroup>
			    <AdditionalFiles Include="NativeMethods.txt" />
			  </ItemGroup>
			</Project>
			""",
			cancellation);

		await using var session = await TestSession.OpenAsync(fixture);

		var named = fixture.Path("Members", "Library", "NativeMethods.txt");
		var other = fixture.Path("Members", "Library", "OtherMethods.txt");

		var before = await session.ReadAsync(cancellation);

		before.Solution.Projects
			.Single(project => project.Name == "Library")
			.AdditionalDocuments
			.ShouldNotContain(document => document.FilePath == named, "a read that finds the file missing drops it");

		await File.WriteAllTextAsync(named, "CreateFileW", cancellation);
		await File.WriteAllTextAsync(other, "CloseHandle", cancellation);

		var snapshot = await session.ReadAsync(cancellation);
		var additional = snapshot.Solution.Projects
			.Single(project => project.Name == "Library")
			.AdditionalDocuments
			.Select(document => document.FilePath)
			.ToArray();

		additional.ShouldContain(named, "the project names it");
		additional.ShouldNotContain(other, "nothing names it, and the project has no glob for additional files");
	}

	/// <summary>
	/// A project can compile another item type's files by reference, <c>&lt;Compile Include="@(Pieces)" /&gt;</c>,
	/// which MSBuild's globs for <c>Compile</c> do not follow. A file that type's glob reaches is in the build, whether
	/// <c>rose_add_file</c> writes it or it appears on disk, and one beyond it is not, with the advice for a file
	/// nothing names.
	/// </summary>
	[Test]
	public async Task A_file_an_item_reference_takes_into_compile_is_in_the_build()
	{
		using var fixture = FixtureSolution.Copy("Members", "Members.slnx");
		var cancellation = TestContext.Current!.Execution.CancellationToken;

		await File.WriteAllTextAsync(
			fixture.Path("Members", "Library", "Library.csproj"),
			"""
			<Project Sdk="Microsoft.NET.Sdk">
			  <PropertyGroup>
			    <TargetFramework>net10.0</TargetFramework>
			    <Nullable>enable</Nullable>
			    <ImplicitUsings>enable</ImplicitUsings>
			    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
			  </PropertyGroup>
			  <ItemGroup>
			    <Pieces Include="Pieces\**\*.cs" />
			    <Compile Include="Greeter.cs" />
			    <Compile Include="@(Pieces)" />
			  </ItemGroup>
			</Project>
			""",
			cancellation);

		await using var session = await TestSession.OpenAsync(fixture);

		var nut = await AddAsync(session, fixture.Path("Members", "Library", "Pieces", "Nut.cs"), "public sealed class Nut\n{\n}");

		nut.InTheBuild.ShouldBeTrue("the Pieces glob reaches it, and Compile takes Pieces in");

		var loose = await AddAsync(session, fixture.Path("Members", "Library", "Loose.cs"), "public sealed class Loose\n{\n}");

		loose.InTheBuild.ShouldBeFalse("no glob reaches it and nothing names it");
		loose.Notices.ShouldContain(notice => notice.Contains("Add it to the project file", StringComparison.Ordinal));

		var bolt = fixture.Path("Members", "Library", "Pieces", "Bolt.cs");
		await File.WriteAllTextAsync(bolt, "namespace Library.Pieces;\n\npublic static class Bolt\n{\n}\n", cancellation);

		var snapshot = await session.ReadAsync(cancellation);

		snapshot.Solution.GetDocumentIdsWithFilePath(bolt).ShouldNotBeEmpty("the Pieces glob reaches it");
	}

	/// <summary>
	/// The Members fixture with its library importing the .NET SDK through a wrapper's own props and targets, and
	/// removing everything under <c>Drafts</c>. The wrapper is not called <c>Sdk.props</c>, so only an evaluation
	/// can tell the project globs.
	/// </summary>
	private static async Task<FixtureSolution> WrappedAsync()
	{
		var fixture = FixtureSolution.Copy("Members", "Members.slnx");
		var cancellation = TestContext.Current!.Execution.CancellationToken;

		var build = Directory.CreateDirectory(fixture.Path("Members", "build")).FullName;

		await File.WriteAllTextAsync(
			Path.Combine(build, "Wrapper.props"),
			"""<Project><Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" /></Project>""",
			cancellation);

		await File.WriteAllTextAsync(
			Path.Combine(build, "Wrapper.targets"),
			"""<Project><Import Project="Sdk.targets" Sdk="Microsoft.NET.Sdk" /></Project>""",
			cancellation);

		await File.WriteAllTextAsync(
			fixture.Path("Members", "Library", "Library.csproj"),
			"""
			<Project>
			  <Import Project="..\build\Wrapper.props" />
			  <PropertyGroup>
			    <TargetFramework>net10.0</TargetFramework>
			    <Nullable>enable</Nullable>
			    <ImplicitUsings>enable</ImplicitUsings>
			  </PropertyGroup>
			  <ItemGroup>
			    <Compile Remove="Drafts\**" />
			  </ItemGroup>
			  <Import Project="..\build\Wrapper.targets" />
			</Project>
			""",
			cancellation);

		return fixture;
	}

	private static Task<AddFileResult> AddAsync(WorkspaceSession session, string filePath, string code)
	{
		var diagnostics = new DiagnosticsService(NullLogger<DiagnosticsService>.Instance);
		var request = new AddFileRequest { FilePath = filePath, Code = code };

		return session.MutateAsync(
			(snapshot, token) => AddFileService.AddAsync(snapshot, diagnostics, request, session.NoteSelfWrite, token),
			TestContext.Current!.Execution.CancellationToken);
	}
}
