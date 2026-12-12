using RoseMcp.Contracts;

namespace RoseMcp.Worker;

/// <summary>What compiling after an edit found, or that nothing was compiled.</summary>
public sealed record Verification
{
	public static readonly Verification NotRun = new();

	/// <summary>
	/// False when no compilation happened. Kept separate from an empty introduced list because the
	/// two look identical to a caller and mean opposite things.
	/// </summary>
	public bool Ran { get; init; }

	/// <summary>Errors that exist now and did not before.</summary>
	public IReadOnlyList<DiagnosticEntry> Introduced { get; init; } = [];

	/// <summary>Errors that existed before and do not now.</summary>
	public int ResolvedCount { get; init; }

	/// <summary>Errors the checked projects reported before the edit and still report, whoever caused them.</summary>
	public int PreexistingCount { get; init; }

	/// <summary>
	/// How many of <see cref="PreexistingCount"/> an analyzer reported rather than the compiler or a
	/// generator. Counted because the write ran analyzers where it wrote and <c>rose_diagnostics</c> leaves
	/// them out unless asked, so without it a count of errors beside that tool's answer of none reads as
	/// the two tools disagreeing.
	/// </summary>
	public int PreexistingAnalyzerCount { get; init; }

	/// <summary>
	/// Where <see cref="PreexistingCount"/> is, by project, the most first. A count alone reads as breakage the
	/// caller cannot place, and finding it takes a build.
	/// </summary>
	public IReadOnlyList<Tally> PreexistingIn { get; init; } = [];

	/// <summary>
	/// The files holding the analyzer errors among <see cref="PreexistingCount"/>, the most first. An analyzer
	/// error already there is most often an <c>IDE0055</c> in a file written some other way, and the file is the
	/// one thing that says so.
	/// </summary>
	public IReadOnlyList<Tally> PreexistingAnalyzerFiles { get; init; } = [];

	/// <summary>
	/// The compiled projects whose errors were restore's before the edit (<see cref="DiagnosticsService.AreRestores"/>),
	/// with how many of their errors are set aside: names that do not resolve, which a missing restore explains.
	/// <para>
	/// Those errors are in none of <see cref="Introduced"/>, <see cref="PreexistingCount"/> and
	/// <see cref="ResolvedCount"/>, on either side of the edit, so the three cover the same errors. A project whose
	/// packages resolve to nothing has thousands of errors that say only that, and counted with the rest they bury
	/// the one this edit made; a type from a package that never restored is evidence about the restore, not about
	/// the edit. Named instead, as a solution-wide <c>rose_diagnostics</c> names them. Asked of the errors before the
	/// edit, so a project that compiled clean is never made restore's by the edit's own unresolved name. Only a name
	/// that does not resolve is set aside, so any other error there is counted as anywhere else; and of the new ones,
	/// only a name no import would answer (<see cref="MissingImports.ImportWouldAnswerAsync"/>), so the
	/// <c>List&lt;int&gt;</c> an edit writes without its <c>using</c> in such a project is still in
	/// <see cref="Introduced"/>, where its suggestion and its automatic import come from.
	/// </para>
	/// </summary>
	public IReadOnlyList<Tally> Unrestored { get; init; } = [];

	/// <summary>
	/// How many of the errors in <see cref="Unrestored"/> were not there before the edit: new names that do not resolve and that no import
	/// would answer.
	/// </summary>
	public int IntroducedInUnrestored { get; init; }

	/// <summary>
	/// What to say about the errors that are not this edit's, one line each, the restore's first: which projects'
	/// errors are restore's, where the errors already there are, and the part of them an analyzer reported.
	/// </summary>
	public IEnumerable<string> OthersErrors()
	{
		if (UnrestoredNotice() is { } unrestored) yield return unrestored;
		if (PreexistingWhere() is { } where) yield return where;
		if (PreexistingAdvice() is { } advice) yield return advice;
	}

	/// <summary>The sentence for <see cref="Unrestored"/>, or null where it is empty.</summary>
	public string? UnrestoredNotice()
	{
		if (Unrestored.Count == 0) return null;

		var one = Unrestored.Count == 1;
		var errors = Unrestored.Sum(project => project.Count);
		var fresh = IntroducedInUnrestored switch
		{
			0 => string.Empty,
			_ when errors == 1 => ", which is new,",
			_ => $", {IntroducedInUnrestored} of them new,",
		};

		return $"{Listed(Unrestored.Select(project => project.Name), "project")} {(one ? "has" : "have")} errors that read as a "
			+ "missing restore -- names that do not resolve, where no restore output was found or the project's own restore "
			+ "failed -- so "
			+ $"{(one ? "its" : "their")} {(errors == 1 ? "error" : Plural(errors, "error"))}{fresh} {(errors == 1 ? "is" : "are")} counted apart from this edit's, in neither "
			+ "introducedDiagnostics nor preexistingErrorCount. rose_workspace_status says what restore did; rose_diagnostics "
			+ "with project lists them.";
	}

	/// <summary>
	/// The sentence saying which projects hold <see cref="PreexistingCount"/>, or null where it is zero. The count is
	/// the field's and not said again; each project's share is, where there is more than one.
	/// </summary>
	public string? PreexistingWhere()
	{
		if (PreexistingCount == 0 || PreexistingIn.Count == 0) return null;

		if (PreexistingCount == 1) return $"The error already there is in {PreexistingIn[0].Name}.";

		return PreexistingIn.Count == 1
			? $"The errors already there are all in {PreexistingIn[0].Name}."
			: $"The errors already there are in {Listed(PreexistingIn.Select(project => $"{project.Name} ({project.Count})"), "project")}.";
	}

	/// <summary>
	/// A few of <paramref name="items"/> and how many more there are, so a line naming where something is stays a
	/// line rather than growing back into the list it stands for. Three, as a degraded reason names them.
	/// </summary>
	private static string Listed(IEnumerable<string> items, string noun)
	{
		var all = items.ToArray();
		var rest = all.Length - 3;

		if (rest > 0) return $"{string.Join(", ", all.Take(3))} and {rest} more {noun}{(rest == 1 ? string.Empty : "s")}";

		return all.Length switch
		{
			0 => string.Empty,
			1 => all[0],
			_ => $"{string.Join(", ", all[..^1])} and {all[^1]}",
		};
	}

	private static string Plural(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count} {noun}s";

	/// <summary>
	/// The sentence for <see cref="PreexistingAnalyzerCount"/>, or null where it is zero: the one case the
	/// count of errors already there needs explaining is when part of it is a kind another tool hides. Names the
	/// files they are in where it knows them, since an analyzer error already there is usually a file written some
	/// other way.
	/// </summary>
	public string? PreexistingAdvice()
	{
		if (PreexistingAnalyzerCount == 0) return null;

		var what = PreexistingAnalyzerCount == 1 ? "is an analyzer error" : "are analyzer errors";
		var where = PreexistingAnalyzerFiles.Count == 0
			? string.Empty
			: $", in {Listed(PreexistingAnalyzerFiles.Select(file => file.Name), "file")}";

		return $"{PreexistingAnalyzerCount} of the {PreexistingCount} errors already there {what}{where}, which "
			+ "rose_diagnostics leaves out unless includeAnalyzers=true.";
	}

	/// <summary>
	/// Whether the checked projects report no error at all now, this edit's or anyone else's, restore's included.
	/// </summary>
	public bool HasNoErrors => Introduced.Count == 0 && PreexistingCount == 0 && Unrestored.Count == 0;

	/// <summary>The projects that were compiled.</summary>
	public IReadOnlyList<string> Projects { get; init; } = [];

	/// <summary>
	/// The projects whose analyzers ran, which is where an IDE0055 or an IDE0005 comes from. A subset
	/// of <see cref="Projects"/>: the analyzers are run where the edit wrote, and everything else in
	/// scope is compiled without them.
	/// </summary>
	public IReadOnlyList<string> AnalyzedProjects { get; init; } = [];

	/// <summary>
	/// What the verification itself has to say, as opposed to what it found. Written here rather than
	/// by each write tool so a tool added later cannot promise a check that did not happen.
	/// </summary>
	public IReadOnlyList<string> Notices { get; init; } = [];

	/// <summary>
	/// What would import the names that did not resolve, one line each.
	/// <para>
	/// Computed here rather than by each caller so a write tool added later cannot forget it. The
	/// compilation this reads has just been built to work out what the edit broke, so the answer
	/// is a lookup rather than work.
	/// </para>
	/// </summary>
	public IReadOnlyList<string> Suggestions { get; init; } = [];

	/// <summary>
	/// The .editorconfig and .globalconfig files on disk that apply to a file the edit wrote and that its project
	/// was never given, so the compile ran under Roslyn's default severities where the build will not. Each is
	/// named in <see cref="Notices"/>.
	/// </summary>
	public IReadOnlyList<string> UnreadConfigs { get; init; } = [];

	/// <summary>
	/// The sentence for a compile that found no errors in <paramref name="compiled"/>, which is not the build's
	/// answer while <see cref="UnreadConfigs"/> holds anything: a rule one of them raises to an error was not
	/// applied, and saying clean without that is the confident wrong answer verifying exists to prevent.
	/// </summary>
	public string Clean(string compiled) =>
		UnreadConfigs.Count == 0
			? $"{compiled} compiles clean."
			: $"{compiled} compiles clean without the {UnreadConfigs.Count} analyzer config file(s) named above, so a "
				+ "build that reads them can still fail.";

	/// <summary>How many errors one project or one file holds.</summary>
	/// <param name="Name">
	/// The project's name, or the file's full path, which the broker names relative to the caller's directory: a
	/// file's name alone would make two <c>Program.cs</c> one.
	/// </param>
	/// <param name="Count">How many errors it holds.</param>
	public sealed record Tally(string Name, int Count);
}
