using System.Buffers;
using System.Text;

namespace RoseMcp.Worker;

/// <summary>
/// The global analyzer config that shows analyzers and source generators the metadata of the additional files a read
/// absorbed after the load.
/// <para>
/// The build writes an item's compiler-visible metadata -- each <c>CompilerVisibleItemMetadata</c> a project declares,
/// such as <c>SourceItemType</c> -- into the analyzer config it generates, and that is the only place a generator can
/// read it. One that filters its additional files on <c>build_metadata.AdditionalFiles.SourceItemType</c> takes a file
/// without it for another package's input and generates nothing for it. The config the build generated was written
/// before the file existed, so the file's section goes in a config of the project's own that exists only in the
/// snapshot: the next load's design-time build writes the section into its own, and this one is gone with the snapshot.
/// </para>
/// <para>
/// It sits a level below the build's, <c>global_level = -1</c>, because the build can write a section for the same
/// file while this one stands -- a <c>dotnet build</c>, or the IDE's own design-time build, after the page appeared --
/// and the sweep reads that config again. Two global configs at one level that set one key in one section leave it
/// unset, whatever the values, so the generator would lose the page it had. A level below, the build's value wins
/// wherever it has one, and this one's stands where it has none.
/// </para>
/// </summary>
public static class AbsorbedMetadata
{
	/// <summary>The config's file name, in the project's <c>obj</c> folder, which no walk for new files enters.</summary>
	public const string FileName = "RoseMcp.Absorbed.globalconfig";

	/// <summary>The characters the build escapes in a section name, each of which means something in one.</summary>
	private static readonly SearchValues<char> SectionSyntax = SearchValues.Create("!#*,;?[]{}");

	/// <summary>MSBuild paths ignore case on Windows and nowhere else.</summary>
	private static readonly StringComparison PathComparison =
		OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

	/// <summary>Where <paramref name="projectFile"/>'s config is said to be. Nothing is ever written there.</summary>
	public static string PathFor(string projectFile) =>
		Path.Combine(Path.GetDirectoryName(Path.GetFullPath(projectFile)) ?? ".", "obj", FileName);

	/// <summary>
	/// <paramref name="config"/> with <paramref name="path"/>'s section set to <paramref name="metadata"/>, in place of
	/// any it had: a file deleted and written again is absorbed again, and two sections for one file in one config leave
	/// its value to whichever Roslyn reads last.
	/// </summary>
	/// <param name="config">The config as this class last wrote it, or null for none yet.</param>
	/// <param name="path">The additional file's full path.</param>
	/// <param name="metadata">
	/// Its metadata, keyed as the build keys it. A value spanning lines is left out, since a config line cannot hold it.
	/// </param>
	public static string With(string? config, string path, IReadOnlyDictionary<string, string> metadata)
	{
		var header = SectionFor(path);

		var sections = Sections(config).Where(section => !string.Equals(section.Header, header, PathComparison)).ToList();
		sections.Add((header,
		[
			.. metadata
				.Where(pair => pair.Value.IndexOfAny(['\r', '\n']) < 0)
				.OrderBy(pair => pair.Key, StringComparer.Ordinal)
				.Select(pair => $"{pair.Key} = {pair.Value}"),
		]));

		var text = new StringBuilder("is_global = true\nglobal_level = -1\n");

		foreach (var (name, lines) in sections)
		{
			text.Append('\n').Append(name).Append('\n');

			foreach (var line in lines) text.Append(line).Append('\n');
		}

		return text.ToString();
	}

	/// <summary>
	/// The header of <paramref name="path"/>'s section, named as the build names it: by its full path, with forward
	/// slashes on Windows, which is how Roslyn normalizes the path it matches the name against, and with every
	/// character a section name gives a meaning to escaped. Unescaped, a <c>,</c> or a brace makes the name a pattern
	/// that no longer names the file, and a <c>#</c> or a <c>;</c> starts a comment, so the header does not parse and
	/// the file's keys land in the section before it.
	/// </summary>
	private static string SectionFor(string path)
	{
		var full = Path.GetFullPath(path);
		if (OperatingSystem.IsWindows()) full = full.Replace('\\', '/');

		var header = new StringBuilder("[");

		foreach (var character in full)
		{
			if (SectionSyntax.Contains(character)) header.Append('\\');

			header.Append(character);
		}

		return header.Append(']').ToString();
	}

	/// <summary>Each section of a config this class wrote, in order: its header and its lines.</summary>
	private static IEnumerable<(string Header, List<string> Lines)> Sections(string? config)
	{
		if (config is null) yield break;

		(string Header, List<string> Lines)? current = null;

		foreach (var raw in config.Split('\n'))
		{
			var line = raw.TrimEnd('\r');

			if (line.StartsWith('['))
			{
				if (current is { } finished) yield return finished;

				current = (line, []);
				continue;
			}

			if (line.Length > 0) current?.Lines.Add(line);
		}

		if (current is { } last) yield return last;
	}
}
