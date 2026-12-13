using System.Xml.Linq;

namespace RoseMcp.Worker;

/// <summary>
/// Whether a project compiles the source files in its directory by default, read off the project
/// file rather than evaluated.
/// <para>
/// This decides whether a file that has just appeared is <em>in</em> the build or merely near it. An
/// SDK-style project globs its directory, so a new file beside its siblings is compiled the moment
/// it exists. A legacy project lists every file it compiles, so the same file is not in the build at
/// all until the project file names it -- and reporting diagnostics for it would be inventing a
/// compilation nobody has.
/// </para>
/// <para>
/// The project's evaluated <c>Compile</c> globs answer whether it globs, wherever the load evaluated it
/// (<see cref="SourceItems"/>); this text is what answers for a project it could not. A parse and not a
/// build, for the same reason <c>SolutionResolver</c> reads project lists that way: this runs on the read
/// barrier, and paying for an evaluation there would cost more than the answer is worth. It follows that a
/// property set in an imported file rather than in the project is not seen -- so the answer is only used to
/// <em>decline</em> to guess, never to overrule something known.
/// </para>
/// </summary>
public static class ProjectItemStyle
{
	/// <summary>
	/// True when the project's own text says nothing to stop the SDK's default globs.
	/// <para>
	/// The benefit of the doubt goes to globbing, because that is what the overwhelming majority of
	/// projects do and because the alternative failure is worse: declining to add a file that really
	/// is compiled leaves every answer about it wrong in a way that looks exactly like an answer
	/// about code with no problems.
	/// </para>
	/// <para>
	/// An SDK is named in any of three spellings -- the attribute on <c>Project</c>, an <c>Sdk</c> element,
	/// an <c>Import</c> carrying an <c>Sdk</c> attribute -- or imported by path: a <c>&lt;Project&gt;</c> that
	/// imports a wrapper SDK's <c>Sdk.props</c> gets the default globs through it, as one naming the SDK does.
	/// </para>
	/// </summary>
	public static bool GlobsSourceFiles(string projectFileText)
	{
		if (string.IsNullOrWhiteSpace(projectFileText)) return true;

		if (Disables(projectFileText, "EnableDefaultCompileItems")) return false;
		if (Disables(projectFileText, "EnableDefaultItems")) return false;

		try
		{
			var root = XDocument.Parse(projectFileText).Root;
			if (root is null) return true;

			if (root.Attribute("Sdk") is not null) return true;

			return root.Descendants().Any(element =>
				element.Name.LocalName == "Sdk" || element.Attribute("Sdk") is not null || ImportsSdkProps(element));
		}
		catch (System.Xml.XmlException)
		{
			// A project file that will not parse is not a project file this can have an opinion on.
			return true;
		}
	}

	/// <summary>
	/// True when the project's own text names an SDK, in any of the three spellings: the attribute on
	/// <c>Project</c>, an <c>Sdk</c> element, or an <c>Import</c> carrying an <c>Sdk</c> attribute.
	/// <para>
	/// Text that will not parse, or is empty, answers true: this cannot tell what such a project is, and
	/// both callers are wrong in the more visible direction that way -- a file added rather than declined,
	/// an evaluation failure reported as degrading rather than expected.
	/// </para>
	/// </summary>
	public static bool NamesSdk(string projectFileText)
	{
		if (string.IsNullOrWhiteSpace(projectFileText)) return true;

		try
		{
			var root = XDocument.Parse(projectFileText).Root;
			if (root is null) return true;

			if (root.Attribute("Sdk") is not null) return true;

			return root.Descendants().Any(element =>
				element.Name.LocalName == "Sdk" || element.Attribute("Sdk") is not null);
		}
		catch (System.Xml.XmlException)
		{
			return true;
		}
	}

	/// <summary>
	/// Whether the project file at <paramref name="projectFile"/> names an SDK, as <see cref="NamesSdk"/> reads its
	/// text. A file that is missing or cannot be read answers true, for the reason text that will not parse does.
	/// </summary>
	public static bool FileNamesSdk(string? projectFile)
	{
		if (string.IsNullOrEmpty(projectFile) || !File.Exists(projectFile)) return true;

		try
		{
			return NamesSdk(File.ReadAllText(projectFile));
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			return true;
		}
	}

	/// <summary>
	/// Whether the project's own text names <paramref name="path"/> in a <c>Compile</c> item and does not
	/// remove it again, which puts the file in the build of a project that lists its files whether it is
	/// on disk yet or not.
	/// <para>
	/// Only a literal path counts. A wildcard or a property is something only evaluation can answer, and
	/// globbing is <see cref="GlobsSourceFiles"/>'s question; this is the other half, for the projects
	/// that answer no to it. A name it cannot read is a name it does not count, so where it is wrong it
	/// reports as outside the build a file that is in it, which is the cautious way round.
	/// </para>
	/// <para>
	/// A condition is the same: whether one holds is evaluation's to say, so a name under one -- on the item,
	/// its group, or a <c>Choose</c> -- does not count, and a <c>Remove</c> under one still takes the name back.
	/// Counted, a name only one framework's condition puts in would place the file in every framework's
	/// compilation.
	/// </para>
	/// </summary>
	/// <param name="projectFileText">The project file's text.</param>
	/// <param name="projectDirectory">The directory the project file is in, which its paths are relative to.</param>
	/// <param name="path">The source file, as a full path.</param>
	public static bool Lists(string projectFileText, string projectDirectory, string path)
	{
		if (string.IsNullOrWhiteSpace(projectFileText)) return false;

		try
		{
			var root = XDocument.Parse(projectFileText).Root;
			if (root is null) return false;

			var target = Path.GetFullPath(path);
			var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

			bool Names(string? items) =>
				items is not null
				&& items
					.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
					.Where(item => !item.Contains('*', StringComparison.Ordinal) && !item.Contains("$(", StringComparison.Ordinal))
					.Select(item => Path.GetFullPath(Path.Combine(projectDirectory, item.Replace('\\', Path.DirectorySeparatorChar))))
					.Any(item => string.Equals(item, target, comparison));

			var compiles = root.Descendants().Where(element => element.Name.LocalName == "Compile").ToArray();

			return compiles.Any(element => !Conditional(element) && Names(element.Attribute("Include")?.Value))
				&& !compiles.Any(element => Names(element.Attribute("Remove")?.Value));
		}
		catch (System.Xml.XmlException)
		{
			return false;
		}
	}

	/// <summary>
	/// Whether only a condition puts <paramref name="element"/> in: it, or something it sits in, carries a
	/// non-empty <c>Condition</c>, or it is inside a <c>Choose</c>, whose <c>Otherwise</c> carries none and is
	/// conditional all the same.
	/// </summary>
	private static bool Conditional(XElement element) =>
		element.AncestorsAndSelf().Any(scope =>
			scope.Name.LocalName == "Choose" || !string.IsNullOrWhiteSpace(scope.Attribute("Condition")?.Value));

	/// <summary>
	/// Whether <paramref name="element"/> is an <c>Import</c> of a file called <c>Sdk.props</c>, the name an MSBuild
	/// SDK gives the file that brings in its properties and, for a .NET SDK, its default items. Matched on the file
	/// name alone, since the path to it is usually a property only evaluation can expand.
	/// </summary>
	private static bool ImportsSdkProps(XElement element) =>
		element.Name.LocalName == "Import"
			&& element.Attribute("Project")?.Value is { } imported
			&& string.Equals(Path.GetFileName(imported.Replace('\\', '/')), "Sdk.props", StringComparison.OrdinalIgnoreCase);

	/// <summary>
	/// Whether a property is set to false anywhere in the text. Matched textually rather than by
	/// element, so a condition on it is not read as a value -- which is the safe way round: a
	/// property that might be turning the globs off is treated as though it does, and the only
	/// consequence is that a new file is reported rather than added.
	/// </summary>
	private static bool Disables(string text, string property) =>
		text.Contains($"<{property}>false<", StringComparison.OrdinalIgnoreCase);
}
