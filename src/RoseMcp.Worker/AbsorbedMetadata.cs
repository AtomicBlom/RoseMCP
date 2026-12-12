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
/// </summary>
public static class AbsorbedMetadata
{
	/// <summary>The config's file name, in the project's <c>obj</c> folder, which no walk for new files enters.</summary>
	public const string FileName = "RoseMcp.Absorbed.globalconfig";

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

		var text = new StringBuilder("is_global = true\n");

		foreach (var (name, lines) in sections)
		{
			text.Append('\n').Append(name).Append('\n');

			foreach (var line in lines) text.Append(line).Append('\n');
		}

		return text.ToString();
	}

	/// <summary>
	/// The header of <paramref name="path"/>'s section, named as a global config names a file: by its full path, with
	/// forward slashes, which is how Roslyn normalizes the path it matches the name against.
	/// </summary>
	private static string SectionFor(string path) => $"[{Path.GetFullPath(path).Replace('\\', '/')}]";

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
