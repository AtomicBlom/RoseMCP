using Microsoft.Extensions.Logging.Abstractions;
using RoseMcp.Contracts;
using RoseMcp.TestSupport;

namespace RoseMcp.IntegrationTests;

public sealed class RenameTests
{
	[Test]
	public async Task Renames_across_projects_and_writes_the_files()
	{
		using var fixture = FixtureSolution.Copy("Simple", "Simple.sln");
		await using var session = await TestSession.OpenAsync(fixture);

		var result = await RenameAsync(session, fixture, "Product");

		result.Applied.ShouldBeTrue();
		result.ChangedFiles.Count.ShouldBe(2);
		result.OldName.ShouldBe("Multiply");
		result.Conflicts.ShouldBeEmpty();

		var calculator = await File.ReadAllTextAsync(
			fixture.Path("Simple", "Core", "Calculator.cs"), TestContext.Current!.Execution.CancellationToken);
		var program = await File.ReadAllTextAsync(
			fixture.Path("Simple", "App", "Program.cs"), TestContext.Current!.Execution.CancellationToken);

		calculator.ShouldContain("Product", Case.Sensitive);
		calculator.ShouldNotContain("Multiply", Case.Sensitive);
		program.ShouldContain("Calculator.Product", Case.Sensitive);
	}

	/// <summary>
	/// A refactoring that reports only a file count asks to be trusted. The diff is how a caller
	/// checks, so it has to be real rather than a placeholder.
	/// </summary>
	[Test]
	public async Task Returns_a_unified_diff_of_what_changed()
	{
		using var fixture = FixtureSolution.Copy("Simple", "Simple.sln");
		await using var session = await TestSession.OpenAsync(fixture);

		var result = await RenameAsync(session, fixture, "Product");

		result.Diff.ShouldNotBeNull().ShouldContain("-\tpublic static int Multiply(int left, int right) => left * right;", Case.Sensitive);
		result.Diff.ShouldNotBeNull().ShouldContain("+\tpublic static int Product(int left, int right) => left * right;", Case.Sensitive);
		result.Diff.ShouldNotBeNull().ShouldContain("@@", Case.Sensitive);
	}

	[Test]
	public async Task Preview_reports_the_diff_without_touching_disk()
	{
		using var fixture = FixtureSolution.Copy("Simple", "Simple.sln");
		await using var session = await TestSession.OpenAsync(fixture);

		var before = await File.ReadAllTextAsync(
			fixture.Path("Simple", "Core", "Calculator.cs"), TestContext.Current!.Execution.CancellationToken);

		var result = await RenameAsync(session, fixture, "Product", apply: false);

		result.Applied.ShouldBeFalse("a preview writes nothing");
		result.Diff.ShouldNotBeEmpty();

		var after = await File.ReadAllTextAsync(
			fixture.Path("Simple", "Core", "Calculator.cs"), TestContext.Current!.Execution.CancellationToken);

		after.ShouldBe(before);

		// A preview must not advance the revision, or the snapshot would disagree with disk.
		var snapshot = await session.ReadAsync(TestContext.Current!.Execution.CancellationToken);
		snapshot.Revision.ShouldBe(result.Revision);
	}

	[Test]
	public async Task Advances_the_revision_when_it_applies()
	{
		using var fixture = FixtureSolution.Copy("Simple", "Simple.sln");
		await using var session = await TestSession.OpenAsync(fixture);

		var before = (await session.ReadAsync(TestContext.Current!.Execution.CancellationToken)).Revision;
		await RenameAsync(session, fixture, "Product");
		var after = (await session.ReadAsync(TestContext.Current!.Execution.CancellationToken)).Revision;

		after.ShouldBeGreaterThan(before);
	}

	/// <summary>
	/// The optimistic-concurrency guard that keeps two clients sharing one broker from silently
	/// overwriting each other in http mode.
	/// </summary>
	[Test]
	public async Task Refuses_to_apply_against_a_stale_revision()
	{
		using var fixture = FixtureSolution.Copy("Simple", "Simple.sln");
		await using var session = await TestSession.OpenAsync(fixture);

		await session.ReadAsync(TestContext.Current!.Execution.CancellationToken);

		var error = await Should.ThrowAsync<InvalidOperationException>(
			() => RenameAsync(session, fixture, "Product", expectedRevision: 9999)).OfExactType();

		error.Message.ShouldContain("9999", Case.Sensitive);

		var calculator = await File.ReadAllTextAsync(
			fixture.Path("Simple", "Core", "Calculator.cs"), TestContext.Current!.Execution.CancellationToken);
		calculator.ShouldContain("Multiply", Case.Sensitive);
	}

	[Test]
	public async Task Refuses_to_rename_a_symbol_that_comes_from_metadata()
	{
		using var fixture = FixtureSolution.Copy("Simple", "Simple.sln");
		await using var session = await TestSession.OpenAsync(fixture);

		// Console in Program.cs resolves to System.Console, which lives in a reference assembly.
		var request = new RenameRequest
		{
			Target = new SymbolTarget { FilePath = fixture.Path("Simple", "App", "Program.cs"), Line = 3, Column = 1 },
			NewName = "Terminal",
		};

		var error = await Should.ThrowAsync<InvalidOperationException>(
			() => session.MutateAsync(
				(snapshot, token) => RenameService.RenameAsync(snapshot, request, null, token),
				TestContext.Current!.Execution.CancellationToken)).OfExactType();

		error.Message.ShouldContain("metadata", Case.Sensitive);
	}

	/// <summary>
	/// A type named like one an implicit using brings in -- <c>Lock</c>, beside <c>System.Threading.Lock</c> -- makes
	/// every use of it <c>CS0104</c>, and renaming it is the way out. Those uses bind to nothing, so Roslyn's renamer
	/// leaves them; left with the old name they bind to the framework's type once the rename lands. They go with
	/// the rename and are named in the result, while a use of the framework's type, written in full, is not touched.
	/// </summary>
	[Test]
	public async Task Takes_the_uses_an_ambiguity_left_unbound_and_names_them()
	{
		using var fixture = FixtureSolution.Copy("Members", "Members.slnx");
		var cancellation = TestContext.Current!.Execution.CancellationToken;

		await WriteLockAsync(fixture, "Members", "Library");

		var rulesPath = fixture.Path("Members", "Library", "Rules.cs");
		await File.WriteAllTextAsync(
			rulesPath,
			"using Library.Entities;\r\n\r\nnamespace Library;\r\n\r\npublic static class Rules\r\n{\r\n"
				+ "\tpublic static Lock Make() => new Lock(3);\r\n\r\n"
				+ "\tpublic static System.Threading.Lock Guard() => new System.Threading.Lock();\r\n}\r\n",
			cancellation);

		await using var session = await TestSession.OpenAsync(fixture);

		var result = await RenameNamedAsync(session, "Library.Entities.Lock", "DoorLock");

		result.AmbiguousUses.ShouldBe([$"{rulesPath}:7:16 (System.Threading.Lock)", $"{rulesPath}:7:35 (System.Threading.Lock)"]);
		result.AmbiguousUsesLeft.ShouldBeEmpty();
		result.Conflicts.ShouldBeEmpty();
		result.Notices.ShouldContain(notice => notice.Contains("CS0104", StringComparison.Ordinal));

		var rules = await File.ReadAllTextAsync(rulesPath, cancellation);

		rules.ShouldContain("public static DoorLock Make() => new DoorLock(3);", Case.Sensitive);
		rules.ShouldContain("public static System.Threading.Lock Guard() => new System.Threading.Lock();", Case.Sensitive);

		(await DiagnosticsAsync(session, rulesPath)).ShouldBeEmpty();
	}

	/// <summary>
	/// A multi-targeted project is a project per framework, and a name resolves to one of them. Where that one is
	/// a framework older than the type the ambiguity is with, it sees no ambiguity at all, so the uses are found in
	/// the framework that has them -- every copy of each file the symbol is declared in -- and named once. Code inside
	/// an <c>#if</c> only the newer framework compiles is renamed in that framework's copy alone, and every copy
	/// still ends with the text that is written. The two frameworks change the shared lines the same way, one through
	/// the renamer and one through the ambiguity, so the result says nothing of a disagreement.
	/// </summary>
	[Test]
	public async Task Takes_the_ambiguous_uses_of_every_framework_a_project_targets()
	{
		using var fixture = FixtureSolution.Copy("Ambiguity", "Ambiguity.slnx");
		var cancellation = TestContext.Current!.Execution.CancellationToken;
		var rulesPath = fixture.Path("Ambiguity", "Library", "Rules.cs");

		await using var session = await TestSession.OpenAsync(fixture);

		var result = await RenameNamedAsync(session, "Library.Entities.Lock", "DoorLock");

		result.AmbiguousUses.ShouldContain($"{rulesPath}:7:16 (System.Threading.Lock)");
		result.AmbiguousUses.ShouldContain($"{rulesPath}:7:35 (System.Threading.Lock)");
		result.AmbiguousUses.ShouldContain($"{rulesPath}:10:16 (System.Threading.Lock)");
		result.AmbiguousUses.ShouldContain($"{rulesPath}:10:36 (System.Threading.Lock)");
		result.AmbiguousUses.ShouldBeUnique();
		result.Conflicts.ShouldBeEmpty();
		result.Notices.ShouldNotContain(notice => notice.Contains("differently", StringComparison.Ordinal));

		var rules = await File.ReadAllTextAsync(rulesPath, cancellation);
		rules.ShouldContain("public static DoorLock Make() => new DoorLock(3);", Case.Sensitive);
		rules.ShouldContain("public static DoorLock Newer() => new DoorLock(10);", Case.Sensitive);

		var snapshot = await session.ReadAsync(cancellation);
		var copies = snapshot.Solution.GetDocumentIdsWithFilePath(rulesPath);
		copies.Length.ShouldBe(2, "one copy per framework");

		foreach (var copy in copies)
		{
			var text = await snapshot.Solution.GetDocument(copy).ShouldNotBeNull().GetTextAsync(cancellation);
			text.ToString().ShouldBe(rules, $"the copy in {snapshot.Solution.GetProject(copy.ProjectId)?.Name}");
		}

		(await DiagnosticsAsync(session, rulesPath)).ShouldBeEmpty();
	}

	/// <summary>
	/// A project that references a multi-targeted one references one of its frameworks, which need not be the one
	/// the name resolved to. Its uses are found through the framework it does reference.
	/// </summary>
	[Test]
	public async Task Takes_the_ambiguous_uses_of_a_project_referencing_another_framework_of_the_declaring_one()
	{
		using var fixture = FixtureSolution.Copy("Ambiguity", "Ambiguity.slnx");
		var cancellation = TestContext.Current!.Execution.CancellationToken;
		var doorsPath = fixture.Path("Ambiguity", "Consumer", "Doors.cs");

		await using var session = await TestSession.OpenAsync(fixture);

		var result = await RenameNamedAsync(session, "Library.Entities.Lock", "DoorLock");

		result.AmbiguousUses.ShouldContain($"{doorsPath}:7:29 (System.Threading.Lock)");
		result.Conflicts.ShouldBeEmpty();

		var doors = await File.ReadAllTextAsync(doorsPath, cancellation);
		doors.ShouldContain("public static int Strength(DoorLock fitted) => fitted.Strength;", Case.Sensitive);

		(await DiagnosticsAsync(session, doorsPath)).ShouldBeEmpty();
	}

	/// <summary>
	/// A use's place is found before the rename, and the renamer may have changed the same line ahead of it: here it
	/// lengthens a qualified name. The use is renamed where it moved to, not where it was.
	/// </summary>
	[Test]
	public async Task Renames_an_ambiguous_use_where_the_renamer_moved_it()
	{
		using var fixture = FixtureSolution.Copy("Members", "Members.slnx");
		var cancellation = TestContext.Current!.Execution.CancellationToken;

		await WriteLockAsync(fixture, "Members", "Library");

		var rulesPath = fixture.Path("Members", "Library", "Rules.cs");
		await File.WriteAllTextAsync(
			rulesPath,
			"using Library.Entities;\r\n\r\nnamespace Library;\r\n\r\npublic static class Rules\r\n{\r\n"
				+ "\tpublic static Library.Entities.Lock Qualified() => new Lock(1);\r\n}\r\n",
			cancellation);

		await using var session = await TestSession.OpenAsync(fixture);

		var result = await RenameNamedAsync(session, "Library.Entities.Lock", "DoorLock");

		result.AmbiguousUses.ShouldBe([$"{rulesPath}:7:57 (System.Threading.Lock)"]);
		result.Conflicts.ShouldBeEmpty();

		var rules = await File.ReadAllTextAsync(rulesPath, cancellation);
		rules.ShouldContain("public static Library.Entities.DoorLock Qualified() => new DoorLock(1);", Case.Sensitive);
	}

	/// <summary>
	/// A member two interfaces both bring in is ambiguous too (<c>CS0229</c>), and binds to nothing the same way, but
	/// renaming one of the two must not rename the use: which one it meant is a coin flip. Only a type's name is
	/// looked for.
	/// </summary>
	[Test]
	public async Task Leaves_a_member_two_interfaces_bring_in_alone_when_one_is_renamed()
	{
		using var fixture = FixtureSolution.Copy("Members", "Members.slnx");
		var cancellation = TestContext.Current!.Execution.CancellationToken;

		var doorsPath = fixture.Path("Members", "Library", "Doors.cs");
		await File.WriteAllTextAsync(
			doorsPath,
			"namespace Library;\r\n\r\n"
				+ "public interface IFront\r\n{\r\n\tint Width { get; }\r\n}\r\n\r\n"
				+ "public interface IBack\r\n{\r\n\tint Width { get; }\r\n}\r\n\r\n"
				+ "public interface IDoor : IFront, IBack\r\n{\r\n}\r\n\r\n"
				+ "public static class Measure\r\n{\r\n\tpublic static int Of(IDoor door) => door.Width;\r\n}\r\n",
			cancellation);

		await using var session = await TestSession.OpenAsync(fixture);

		var result = await RenameNamedAsync(session, "Library.IFront.Width", "Breadth");

		result.AmbiguousUses.ShouldBeEmpty();
		result.AmbiguousUsesLeft.ShouldBeEmpty();
		result.Conflicts.ShouldBeEmpty();

		var doors = await File.ReadAllTextAsync(doorsPath, cancellation);
		doors.ShouldContain("public interface IFront\r\n{\r\n\tint Breadth { get; }", Case.Sensitive);
		doors.ShouldContain("public static int Of(IDoor door) => door.Width;", Case.Sensitive);
	}

	/// <summary>
	/// A use ambiguous between two types neither of which is the one renamed is nothing to do with the rename.
	/// </summary>
	[Test]
	public async Task Leaves_an_ambiguity_between_two_other_types_alone()
	{
		using var fixture = FixtureSolution.Copy("Members", "Members.slnx");
		var cancellation = TestContext.Current!.Execution.CancellationToken;

		await WriteLockAsync(fixture, "Members", "Library");
		await WriteVaultLockAsync(fixture);

		var vaultsPath = fixture.Path("Members", "Library", "Strongroom.cs");
		var vaults = "using Library.Vaults;\r\n\r\nnamespace Library;\r\n\r\npublic static class Strongroom\r\n{\r\n"
			+ "\tpublic static Lock? Fitted;\r\n}\r\n";
		await File.WriteAllTextAsync(vaultsPath, vaults, cancellation);

		await using var session = await TestSession.OpenAsync(fixture);

		var result = await RenameNamedAsync(session, "Library.Entities.Lock", "DoorLock");

		result.AmbiguousUses.ShouldBeEmpty();
		result.AmbiguousUsesLeft.ShouldBeEmpty();
		result.Conflicts.ShouldBeEmpty();

		(await File.ReadAllTextAsync(vaultsPath, cancellation)).ShouldBe(vaults);
	}

	/// <summary>
	/// Where the other candidate is the solution's own type rather than one a framework brought in later, nothing says
	/// which of the two a use was written against, so renaming it would be a guess. It is listed, not renamed. It was
	/// an error before the rename and is one after, between a different pair of types, so it is not a conflict.
	/// </summary>
	[Test]
	public async Task Lists_without_renaming_a_use_whose_other_candidate_the_solution_declares()
	{
		using var fixture = FixtureSolution.Copy("Members", "Members.slnx");
		var cancellation = TestContext.Current!.Execution.CancellationToken;

		await WriteLockAsync(fixture, "Members", "Library");
		await WriteVaultLockAsync(fixture);

		var strongroomPath = fixture.Path("Members", "Library", "Strongroom.cs");
		var strongroom = "using Library.Entities;\r\nusing Library.Vaults;\r\n\r\nnamespace Library;\r\n\r\npublic static class Strongroom\r\n{\r\n"
			+ "\tpublic static Lock? Fitted;\r\n}\r\n";
		await File.WriteAllTextAsync(strongroomPath, strongroom, cancellation);

		await using var session = await TestSession.OpenAsync(fixture);

		var result = await RenameNamedAsync(session, "Library.Entities.Lock", "DoorLock");

		result.AmbiguousUses.ShouldBeEmpty();
		result.AmbiguousUsesLeft.ShouldBe([$"{strongroomPath}:8:16 (Library.Vaults.Lock, System.Threading.Lock)"]);
		result.Conflicts.ShouldBeEmpty();
		result.Notices.ShouldContain(notice => notice.Contains("ambiguousUsesLeft", StringComparison.Ordinal));

		(await File.ReadAllTextAsync(strongroomPath, cancellation)).ShouldBe(strongroom);
	}

	/// <summary>
	/// A preview writes nothing, so it says what an apply would rename rather than that it renamed it.
	/// </summary>
	[Test]
	public async Task A_preview_says_which_ambiguous_uses_it_would_rename()
	{
		using var fixture = FixtureSolution.Copy("Members", "Members.slnx");
		var cancellation = TestContext.Current!.Execution.CancellationToken;

		await WriteLockAsync(fixture, "Members", "Library");

		var rulesPath = fixture.Path("Members", "Library", "Rules.cs");
		var rules = "using Library.Entities;\r\n\r\nnamespace Library;\r\n\r\npublic static class Rules\r\n{\r\n"
			+ "\tpublic static Lock Make() => new Lock(3);\r\n}\r\n";
		await File.WriteAllTextAsync(rulesPath, rules, cancellation);

		await using var session = await TestSession.OpenAsync(fixture);

		var result = await RenameNamedAsync(session, "Library.Entities.Lock", "DoorLock", apply: false);

		result.Applied.ShouldBeFalse();
		result.AmbiguousUses.Count.ShouldBe(2);
		result.Conflicts.ShouldBeEmpty();
		result.Diff.ShouldNotBeNull().ShouldContain("+\tpublic static DoorLock Make() => new DoorLock(3);", Case.Sensitive);

		var notice = result.Notices.Single(notice => notice.Contains("CS0104", StringComparison.Ordinal));
		notice.ShouldContain("would rename", Case.Sensitive);
		notice.ShouldNotContain("Also renamed", Case.Sensitive);

		(await File.ReadAllTextAsync(rulesPath, cancellation)).ShouldBe(rules);
	}

	/// <summary>
	/// An attribute is written without its suffix, so an ambiguous use of one is a token that is not the type's name.
	/// It is renamed the way the renamer writes the bound ones: without the suffix where the new name has one.
	/// </summary>
	[Test]
	public async Task Takes_an_ambiguous_attribute_written_without_its_suffix()
	{
		using var fixture = FixtureSolution.Copy("Members", "Members.slnx");
		var cancellation = TestContext.Current!.Execution.CancellationToken;

		Directory.CreateDirectory(fixture.Path("Members", "Library", "Entities"));
		await File.WriteAllTextAsync(
			fixture.Path("Members", "Library", "Entities", "FlagsAttribute.cs"),
			"namespace Library.Entities;\r\n\r\npublic sealed class FlagsAttribute : Attribute\r\n{\r\n}\r\n",
			cancellation);

		var doorsPath = fixture.Path("Members", "Library", "Doors.cs");
		await File.WriteAllTextAsync(
			doorsPath,
			"using Library.Entities;\r\n\r\nnamespace Library;\r\n\r\n[Flags]\r\npublic enum Doors\r\n{\r\n\tNone = 0,\r\n}\r\n",
			cancellation);

		await using var session = await TestSession.OpenAsync(fixture);

		var result = await RenameNamedAsync(session, "Library.Entities.FlagsAttribute", "BitsAttribute");

		result.AmbiguousUses.ShouldBe([$"{doorsPath}:5:2 (System.FlagsAttribute)"]);
		result.Conflicts.ShouldBeEmpty();

		var doors = await File.ReadAllTextAsync(doorsPath, cancellation);
		doors.ShouldContain("[Bits]", Case.Sensitive);
		(await DiagnosticsAsync(session, doorsPath)).ShouldBeEmpty();
	}

	/// <summary>
	/// A documentation comment's reference is a use of the name too. Beside a framework type a cref binds to the
	/// solution's own, so the renamer takes it; between two of the solution's own types it binds to nothing like any
	/// other ambiguous use, and is listed with them. It is in the comment's trivia, which a walk of the tokens does
	/// not descend into unless asked.
	/// </summary>
	[Test]
	public async Task Finds_an_ambiguous_cref()
	{
		using var fixture = FixtureSolution.Copy("Members", "Members.slnx");
		var cancellation = TestContext.Current!.Execution.CancellationToken;

		await WriteLockAsync(fixture, "Members", "Library");
		await WriteVaultLockAsync(fixture);

		var rulesPath = fixture.Path("Members", "Library", "Rules.cs");
		await File.WriteAllTextAsync(
			rulesPath,
			"using Library.Entities;\r\n\r\nnamespace Library;\r\n\r\n/// <summary>Makes a <see cref=\"Lock\"/>.</summary>\r\n"
				+ "public static class Rules\r\n{\r\n}\r\n",
			cancellation);

		var strongroomPath = fixture.Path("Members", "Library", "Strongroom.cs");
		var strongroom = "using Library.Entities;\r\nusing Library.Vaults;\r\n\r\nnamespace Library;\r\n\r\n"
			+ "/// <summary>Holds a <see cref=\"Lock\"/>.</summary>\r\npublic static class Strongroom\r\n{\r\n}\r\n";
		await File.WriteAllTextAsync(strongroomPath, strongroom, cancellation);

		await using var session = await TestSession.OpenAsync(fixture);

		var result = await RenameNamedAsync(session, "Library.Entities.Lock", "DoorLock");

		result.AmbiguousUses.ShouldBeEmpty();
		result.AmbiguousUsesLeft.ShouldBe([$"{strongroomPath}:6:33 (Library.Vaults.Lock, System.Threading.Lock)"]);
		result.Conflicts.ShouldBeEmpty();

		(await File.ReadAllTextAsync(rulesPath, cancellation)).ShouldContain("<see cref=\"DoorLock\"/>", Case.Sensitive);
		(await File.ReadAllTextAsync(strongroomPath, cancellation)).ShouldBe(strongroom);
	}

	/// <summary>
	/// A new name that clashes with a type already in the namespace is a rename the compiler refuses (<c>CS0101</c>),
	/// and the result says so rather than reporting no conflicts.
	/// </summary>
	[Test]
	public async Task Names_the_clash_a_new_name_makes()
	{
		using var fixture = FixtureSolution.Copy("Members", "Members.slnx");
		var cancellation = TestContext.Current!.Execution.CancellationToken;

		await WriteLockAsync(fixture, "Members", "Library");
		await File.WriteAllTextAsync(
			fixture.Path("Members", "Library", "Entities", "Key.cs"),
			"namespace Library.Entities;\r\n\r\npublic sealed class Key\r\n{\r\n}\r\n",
			cancellation);

		await using var session = await TestSession.OpenAsync(fixture);

		var result = await RenameNamedAsync(session, "Library.Entities.Lock", "Key", apply: false);

		result.Conflicts.ShouldNotBeEmpty();
		result.Conflicts.ShouldContain(conflict => conflict.Contains("CS0101", StringComparison.Ordinal));
	}

	private static async Task WriteLockAsync(FixtureSolution fixture, params string[] project)
	{
		Directory.CreateDirectory(fixture.Path([.. project, "Entities"]));
		await File.WriteAllTextAsync(
			fixture.Path([.. project, "Entities", "Lock.cs"]),
			"namespace Library.Entities;\r\n\r\npublic sealed class Lock(int strength)\r\n{\r\n\tpublic int Strength { get; } = strength;\r\n}\r\n",
			TestContext.Current!.Execution.CancellationToken);
	}

	private static async Task WriteVaultLockAsync(FixtureSolution fixture)
	{
		Directory.CreateDirectory(fixture.Path("Members", "Library", "Vaults"));
		await File.WriteAllTextAsync(
			fixture.Path("Members", "Library", "Vaults", "Lock.cs"),
			"namespace Library.Vaults;\r\n\r\npublic sealed class Lock\r\n{\r\n}\r\n",
			TestContext.Current!.Execution.CancellationToken);
	}

	private static Task<Contracts.RenameResult> RenameNamedAsync(
		WorkspaceSession session,
		string symbol,
		string newName,
		bool apply = true)
	{
		var request = new RenameRequest
		{
			Target = new SymbolTarget { Symbol = symbol },
			NewName = newName,
			Apply = apply,
		};

		return session.MutateAsync(
			(snapshot, token) => RenameService.RenameAsync(snapshot, request, session.NoteSelfWrite, token),
			TestContext.Current!.Execution.CancellationToken);
	}

	private static async Task<IReadOnlyList<DiagnosticEntry>> DiagnosticsAsync(WorkspaceSession session, string path)
	{
		var cancellation = TestContext.Current!.Execution.CancellationToken;
		var diagnostics = await new DiagnosticsService(NullLogger<DiagnosticsService>.Instance).AnalyseAsync(
			await session.ReadAsync(cancellation),
			new DiagnosticsRequest { Scope = DiagnosticScope.Document, Target = path },
			cancellation);

		return diagnostics.Diagnostics;
	}

	private static Task<Contracts.RenameResult> RenameAsync(
		WorkspaceSession session,
		FixtureSolution fixture,
		string newName,
		bool apply = true,
		long? expectedRevision = null)
	{
		var request = new RenameRequest
		{
			Target = new SymbolTarget { FilePath = fixture.Path("Simple", "Core", "Calculator.cs"), Line = 7, Column = 20 },
			NewName = newName,
			Apply = apply,
			ExpectedRevision = expectedRevision,
		};

		return session.MutateAsync(
			(snapshot, token) => RenameService.RenameAsync(snapshot, request, session.NoteSelfWrite, token),
			TestContext.Current!.Execution.CancellationToken);
	}

	/// <summary>
	/// A rename by name. Renames arrive in batches more than any other edit, and a position found by
	/// reading the file is wrong the moment an earlier rename in the same batch lands.
	/// </summary>
	[Test]
	public async Task Renames_a_symbol_named_rather_than_pointed_at()
	{
		using var fixture = FixtureSolution.Copy("Simple", "Simple.sln");
		await using var session = await TestSession.OpenAsync(fixture);

		var request = new RenameRequest
		{
			Target = new SymbolTarget { Symbol = "Core.Calculator.Multiply" },
			NewName = "Times",
		};

		var result = await session.MutateAsync(
			(snapshot, token) => RenameService.RenameAsync(snapshot, request, session.NoteSelfWrite, token),
			TestContext.Current!.Execution.CancellationToken);

		result.OldName.ShouldBe("Multiply");
		result.Applied.ShouldBeTrue();

		var program = await File.ReadAllTextAsync(
			fixture.Path("Simple", "App", "Program.cs"), TestContext.Current!.Execution.CancellationToken);

		program.ShouldContain("Times", Case.Sensitive);
		program.ShouldNotContain("Multiply", Case.Sensitive);
	}

	/// <summary>
	/// A positional record property by name, though other types declare a Name too. No declaration
	/// of the property's name exists for a search to find -- a parameter declares it -- so the
	/// rename has to ask the record for its members, as every read does.
	/// </summary>
	[Test]
	public async Task Renames_a_positional_record_property_named_rather_than_pointed_at()
	{
		using var fixture = FixtureSolution.Copy("Members", "Members.slnx");
		await using var session = await TestSession.OpenAsync(fixture);

		var request = new RenameRequest
		{
			Target = new SymbolTarget { Symbol = "Library.Labelled.Name" },
			NewName = "Label",
		};

		var result = await session.MutateAsync(
			(snapshot, token) => RenameService.RenameAsync(snapshot, request, session.NoteSelfWrite, token),
			TestContext.Current!.Execution.CancellationToken);

		result.Applied.ShouldBeTrue();
		result.OldName.ShouldBe("Name");

		var records = await File.ReadAllTextAsync(
			fixture.Path("Members", "Library", "Records.cs"), TestContext.Current!.Execution.CancellationToken);

		records.ShouldContain("record Labelled(string Label, int Count)", Case.Sensitive);
		records.ShouldContain("labelled.Label", Case.Sensitive);
	}

	/// <summary>
	/// Two overloads are two symbols, and renaming the wrong one is a change that compiles. The name
	/// is refused with both listed rather than resolved to the first.
	/// </summary>
	[Test]
	public async Task Refuses_a_rename_of_an_ambiguous_name()
	{
		using var fixture = FixtureSolution.Copy("Members", "Members.slnx");
		await using var session = await TestSession.OpenAsync(fixture);

		var request = new RenameRequest
		{
			Target = new SymbolTarget { Symbol = "Library.Greeter.Greet" },
			NewName = "Hail",
		};

		var thrown = await Should.ThrowAsync<ArgumentException>(
			() => session.MutateAsync(
				(snapshot, token) => RenameService.RenameAsync(snapshot, request, session.NoteSelfWrite, token),
				TestContext.Current!.Execution.CancellationToken)).OfExactType();

		thrown.Message.ShouldContain("matches 2 declarations", Case.Sensitive);
		thrown.Message.ShouldContain("Name the parameter types", Case.Sensitive);
	}
}
