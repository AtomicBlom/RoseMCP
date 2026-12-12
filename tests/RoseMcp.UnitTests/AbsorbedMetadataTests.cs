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

	/// <summary>
	/// The build can write its own section for an absorbed file while this config stands: a <c>dotnet build</c> after
	/// the page appeared. Two global configs at one level setting one key in one section leave it unset, so this
	/// config sits below the build's, and the build's value is the one a generator sees.
	/// </summary>
	[Test]
	[Arguments("ViewMarkup")]
	[Arguments("Rebuilt")]
	public void Gives_way_to_the_build_s_own_section_for_the_same_file(string built)
	{
		var shell = Path.Combine(Folder, "Views", "Shell.view");

		var absorbed = AbsorbedMetadata.With(null, shell, Type("ViewMarkup"));
		var generated = $"""
			is_global = true
			build_property.TargetFramework = net10.0

			[{Path.GetFullPath(shell).Replace('\\', '/')}]
			build_metadata.AdditionalFiles.SourceItemType = {built}
			""";

		Read(shell, (absorbed, AbsorbedMetadata.FileName), (generated, "App.GeneratedMSBuildEditorConfig.editorconfig"))
			.ShouldBe(built);
	}

	/// <summary>
	/// A section is named as the build names it, with every character that means something in a section name escaped:
	/// a <c>,</c> or a brace would make the name a pattern, and a <c>#</c> or a <c>;</c> would start a comment and leave
	/// the file's keys under the section before it.
	/// </summary>
	[Test]
	[Arguments("C#", "Shell.view")]
	[Arguments("Views", "Shell,Main.view")]
	[Arguments("Views;Old", "Shell.view")]
	[Arguments("{Themes}", "[Dark]!.view")]
	public void Names_a_path_holding_section_syntax_so_that_it_still_names_the_file(string folder, string file)
	{
		var before = Path.Combine(Folder, "Views", "Before.view");
		var path = Path.Combine(Folder, folder, file);

		var config = AbsorbedMetadata.With(null, before, Type("Before"));
		config = AbsorbedMetadata.With(config, path, Type("ViewMarkup"));

		Read(config, path).ShouldBe("ViewMarkup");
		Read(config, before).ShouldBe("Before", "the file's keys stay in its own section");
	}

	private static Dictionary<string, string> Type(string value) =>
		new() { ["build_metadata.AdditionalFiles.SourceItemType"] = value };

	/// <summary>The <c>SourceItemType</c> Roslyn shows a generator for <paramref name="path"/> under <paramref name="config"/>.</summary>
	private static string? Read(string config, string path) => Read(path, (config, AbsorbedMetadata.FileName));

	/// <summary>
	/// The <c>SourceItemType</c> Roslyn shows a generator for <paramref name="path"/> under several configs, each read
	/// from the file name given, in the project's <c>obj</c> folder.
	/// </summary>
	private static string? Read(string path, params (string Text, string Name)[] configs)
	{
		var parsed = configs.Select(config => AnalyzerConfig.Parse(config.Text, Path.Combine(Folder, "obj", config.Name)));
		var options = AnalyzerConfigSet.Create(parsed.ToImmutableArray()).GetOptionsForSourcePath(path);

		return options.AnalyzerOptions.TryGetValue("build_metadata.AdditionalFiles.SourceItemType", out var value) ? value : null;
	}
}
