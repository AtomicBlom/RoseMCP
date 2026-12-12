using Microsoft.Extensions.Logging.Abstractions;

using RoseMcp.Contracts;

namespace RoseMcp.IntegrationTests;

/// <summary>
/// Whether a new file is in its project's build, judged from the project's evaluated <c>Compile</c> items rather
/// than its text: by <c>rose_add_file</c>, and by the read barrier for a file that appears on disk.
/// <para>
/// Each case is one the text gets wrong in a way nothing else in an answer shows. A project importing its SDK
/// through another file reads as listing its files, so a new file it compiles was left out and every use of it
/// reported an error the build did not have. A framework that removes a folder reads as compiling it, so a file
/// there was placed in that framework's compilation and its imports worked out against references it never
/// builds with.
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
	/// than because the project lists its files.
	/// </summary>
	[Test]
	public async Task A_file_the_compile_items_remove_is_out_of_the_build()
	{
		using var fixture = await WrappedAsync();
		await using var session = await TestSession.OpenAsync(fixture);

		var sketch = await AddAsync(
			session, fixture.Path("Members", "Library", "Drafts", "Sketch.cs"), "public sealed class Sketch\n{\n}");

		sketch.InTheBuild.ShouldBeFalse("the project removes everything under Drafts");
		sketch.Notices.ShouldContain(notice => notice.Contains("Compile items leave this file out", StringComparison.Ordinal));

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
