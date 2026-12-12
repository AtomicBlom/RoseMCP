using System.Collections.Immutable;

using Microsoft.CodeAnalysis;

namespace RoseMcp.UnitTests;

/// <summary>
/// The global analyzer config that carries an absorbed additional file's metadata, read back the way Roslyn reads it
/// for a generator: a file's section is the only way a generator sees its metadata at all.
/// </summary>
public sealed class AbsorbedMetadataTests
{
	private static readonly string Folder = Path.Combine(Path.GetTempPath(), "rosemcp-absorbed", "App");

	/// <summary>Each file gets a section of its own, with its metadata under the key the build gives it.</summary>
	[Test]
	public void Gives_each_file_its_own_section()
	{
		var shell = Path.Combine(Folder, "Views", "Shell.view");
		var menu = Path.Combine(Folder, "Views", "Menu.view");

		var config = AbsorbedMetadata.With(null, shell, Type("ViewMarkup"));
		config = AbsorbedMetadata.With(config, menu, Type("MenuMarkup"));

		Read(config, shell).ShouldBe("ViewMarkup");
		Read(config, menu).ShouldBe("MenuMarkup");
	}

	/// <summary>
	/// A file absorbed again -- deleted and written back -- replaces its section rather than adding a second, which
	/// would leave its value to whichever section Roslyn read last.
	/// </summary>
	[Test]
	public void Replaces_the_section_of_a_file_absorbed_again()
	{
		var shell = Path.Combine(Folder, "Views", "Shell.view");

		var config = AbsorbedMetadata.With(null, shell, Type("ViewMarkup"));
		config = AbsorbedMetadata.With(config, shell, Type("Sketch"));

		Read(config, shell).ShouldBe("Sketch");
		config.Split('\n').Count(line => line.StartsWith('[')).ShouldBe(1);
	}

	/// <summary>A value spanning lines cannot be written on a config line, so it is left out rather than cut short.</summary>
	[Test]
	public void Leaves_out_a_value_spanning_lines()
	{
		var shell = Path.Combine(Folder, "Views", "Shell.view");

		var config = AbsorbedMetadata.With(null, shell, Type("View\nMarkup"));

		Read(config, shell).ShouldBeNull();
	}

	private static Dictionary<string, string> Type(string value) =>
		new() { ["build_metadata.AdditionalFiles.SourceItemType"] = value };

	/// <summary>The <c>SourceItemType</c> Roslyn shows a generator for <paramref name="path"/> under <paramref name="config"/>.</summary>
	private static string? Read(string config, string path)
	{
		var parsed = AnalyzerConfig.Parse(config, Path.Combine(Folder, "obj", AbsorbedMetadata.FileName));
		var options = AnalyzerConfigSet.Create(ImmutableArray.Create(parsed)).GetOptionsForSourcePath(path);

		return options.AnalyzerOptions.TryGetValue("build_metadata.AdditionalFiles.SourceItemType", out var value) ? value : null;
	}
}
