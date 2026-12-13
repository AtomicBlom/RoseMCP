using Microsoft.Extensions.Logging.Abstractions;
using static RoseMcp.Worker.RestoreRunner;

namespace RoseMcp.UnitTests;

/// <summary>
/// The postcondition a restore is judged by: whether a project came out of it holding output a load
/// can use.
/// <para>
/// Worth its own fixture because that answer alone decides whether a workspace calls itself
/// degraded, and the whole check is a filesystem probe -- there is nothing to reason about without a
/// directory staged for it to read.
/// </para>
/// </summary>
public sealed class RestoreOutputTests
{
	/// <summary>
	/// The reading these exist to rule out. NuGet decides freshness by the hash in
	/// <c>project.nuget.cache</c>, not by modification time, so editing <c>global.json</c> -- an SDK
	/// pin with nothing to say about packages -- leaves every assets file older than an input while
	/// restore, correctly, rewrites none of them. Judging the postcondition on timestamps reports a
	/// fully restored solution as holding no restore output at all, and the reason printed blames
	/// non-SDK projects in a solution that has none.
	/// </summary>
	[Test]
	public void An_assets_file_older_than_its_inputs_is_still_restore_output()
	{
		var root = Directory.CreateTempSubdirectory("rosemcp-restore-");
		try
		{
			var project = StageProject(root, "App", assets: "{}", cache: Cache(success: true));

			var ambient = Path.Combine(root.FullName, "global.json");
			File.WriteAllText(ambient, "{ \"sdk\": { \"version\": \"10.0.401\" } }");

			// The order a no-op restore leaves behind: the ambient file edited after the assets file was
			// last written, and restore declining to write it again because no package input moved.
			File.SetLastWriteTimeUtc(project.Assets, DateTime.UtcNow.AddHours(-1));
			File.SetLastWriteTimeUtc(ambient, DateTime.UtcNow);

			HasNoRestoreOutput(project.File).ShouldBeFalse();
		}
		finally
		{
			root.Delete(recursive: true);
		}
	}

	/// <summary>
	/// The case the check is for: <c>dotnet restore</c> passes silently over a project it does not
	/// understand and exits 0 having written it nothing.
	/// </summary>
	[Test]
	public void A_project_with_no_assets_file_has_no_restore_output()
	{
		var root = Directory.CreateTempSubdirectory("rosemcp-restore-");
		try
		{
			var project = StageProject(root, "Legacy", assets: null);

			HasNoRestoreOutput(project.File).ShouldBeTrue();
		}
		finally
		{
			root.Delete(recursive: true);
		}
	}

	[Test]
	public void A_project_with_no_obj_directory_at_all_has_no_restore_output()
	{
		var root = Directory.CreateTempSubdirectory("rosemcp-restore-");
		try
		{
			var project = Path.Combine(root.FullName, "Fresh", "Fresh.csproj");
			Directory.CreateDirectory(Path.GetDirectoryName(project)!);
			File.WriteAllText(project, "<Project />");

			HasNoRestoreOutput(project).ShouldBeTrue();
		}
		finally
		{
			root.Delete(recursive: true);
		}
	}

	/// <summary>
	/// A solution restore exits 0 when one project inside it fails, so the exit code cannot be what
	/// reports that project. Its own cache is where it says so.
	/// </summary>
	[Test]
	public void An_assets_file_whose_cache_records_a_failure_is_not_restore_output()
	{
		var root = Directory.CreateTempSubdirectory("rosemcp-restore-");
		try
		{
			var project = StageProject(root, "Broken", assets: "{}", cache: Cache(success: false));

			HasNoRestoreOutput(project.File).ShouldBeTrue();
		}
		finally
		{
			root.Delete(recursive: true);
		}
	}

	/// <summary>
	/// A cache that cannot be read decides nothing. The assets file beside it is already evidence
	/// restore produced something, and one unparseable file must not be what declares a whole
	/// workspace degraded.
	/// </summary>
	[Test]
	[Arguments("")]
	[Arguments("not json at all")]
	[Arguments("[]")]
	[Arguments("{ \"version\": 2 }")]
	public void An_unreadable_cache_leaves_the_assets_file_speaking_for_itself(string cache)
	{
		var root = Directory.CreateTempSubdirectory("rosemcp-restore-");
		try
		{
			var project = StageProject(root, "Odd", assets: "{}", cache: cache);

			HasNoRestoreOutput(project.File).ShouldBeFalse();
		}
		finally
		{
			root.Delete(recursive: true);
		}
	}

	/// <summary>
	/// A repository that keeps one restore per SDK version moves BaseIntermediateOutputPath, so the
	/// assets file sits a level below <c>obj/</c> and the cache sits beside it there rather than at
	/// the top.
	/// </summary>
	[Test]
	public void An_assets_file_below_obj_is_found_with_the_cache_beside_it()
	{
		var root = Directory.CreateTempSubdirectory("rosemcp-restore-");
		try
		{
			var project = StageProject(root, "Addin", assets: "{}", cache: Cache(success: true), below: "2027");

			HasNoRestoreOutput(project.File).ShouldBeFalse();

			File.WriteAllText(project.Cache!, Cache(success: false));

			HasNoRestoreOutput(project.File).ShouldBeTrue();
		}
		finally
		{
			root.Delete(recursive: true);
		}
	}

	/// <summary>
	/// One restore of several failing says nothing about the project: only the set holding no usable
	/// output at all does. A project restored under four sets of properties keeps one assets file per
	/// set, and a load reads the one that matches the properties it was given.
	/// </summary>
	[Test]
	public void One_good_assets_file_among_several_is_enough()
	{
		var root = Directory.CreateTempSubdirectory("rosemcp-restore-");
		try
		{
			var project = StageProject(root, "Addin", assets: "{}", cache: Cache(success: false), below: "2026");
			StageAssets(Path.Combine(root.FullName, "Addin", "obj", "2027"), assets: "{}", cache: Cache(success: true));

			HasNoRestoreOutput(project.File).ShouldBeFalse();
		}
		finally
		{
			root.Delete(recursive: true);
		}
	}

	/// <summary>
	/// A project that restores under <c>artifacts/</c> -- <c>UseArtifactsOutput</c>, or a
	/// <c>BaseIntermediateOutputPath</c> outside the project folder -- has nothing in its own <c>obj/</c>, so its
	/// output is found only where MSBuild's evaluation says restore writes it, and judged there as anywhere else.
	/// </summary>
	[Test]
	public void An_assets_file_restore_wrote_outside_the_project_is_found_where_the_evaluation_puts_it()
	{
		var root = Directory.CreateTempSubdirectory("rosemcp-restore-");
		try
		{
			var project = StageArtifactsProject(root, "Lib");

			HasNoRestoreOutput(project.File, _ => project.Assets).ShouldBeTrue("restore has not written there yet");

			StageAssets(Path.GetDirectoryName(project.Assets)!, assets: "{}", cache: Cache(success: true));

			HasNoRestoreOutput(project.File).ShouldBeTrue("nothing is in its own obj/, and nothing says where else to look");
			HasNoRestoreOutput(project.File, _ => project.Assets).ShouldBeFalse();
			HasNoRestoreOutput(project.File, _ => null).ShouldBeTrue("an evaluation that could not say is no evidence");

			File.WriteAllText(project.Cache, Cache(success: false));

			HasNoRestoreOutput(project.File, _ => project.Assets).ShouldBeTrue("the cache beside it records the restore failing");
		}
		finally
		{
			root.Delete(recursive: true);
		}
	}

	/// <summary>
	/// Nearly every project keeps its assets file in its own <c>obj/</c>, where a directory listing finds it. Asking
	/// where the evaluation puts it can cost an evaluation, so only a project with nothing there is asked about, and
	/// a solution laid out the usual way pays for none.
	/// </summary>
	[Test]
	public void Only_a_project_with_nothing_in_its_own_obj_is_asked_where_else_restore_wrote()
	{
		var root = Directory.CreateTempSubdirectory("rosemcp-restore-");
		try
		{
			var asked = new List<string>();
			var usual = StageProject(root, "App", assets: "{}", cache: Cache(success: true));
			var elsewhere = StageArtifactsProject(root, "Lib");
			StageAssets(Path.GetDirectoryName(elsewhere.Assets)!, assets: "{}", cache: Cache(success: true));

			string? AssetsFileOf(string project)
			{
				asked.Add(project);
				return elsewhere.Assets;
			}

			HasNoRestoreOutput(usual.File, AssetsFileOf).ShouldBeFalse();
			asked.ShouldBeEmpty("its own obj/ answered");

			HasNoRestoreOutput(elsewhere.File, AssetsFileOf).ShouldBeFalse();
			asked.ShouldBe([elsewhere.File]);
		}
		finally
		{
			root.Delete(recursive: true);
		}
	}

	/// <summary>
	/// The load's restore asks the same of a project restoring under <c>artifacts/</c>: once restore has written
	/// there, the project is restored -- no unrestored reason, though restore reported success -- and the next load
	/// finds output newer than its inputs and does not restore again.
	/// </summary>
	[Test]
	public async Task A_project_restoring_outside_its_folder_is_restored_and_needs_no_restore_after(CancellationToken cancellationToken)
	{
		var root = Directory.CreateTempSubdirectory("rosemcp-restore-");
		try
		{
			var solution = Path.Combine(root.FullName, "Shop.slnx");
			File.WriteAllText(solution, "<Solution />");

			var project = StageArtifactsProject(root, "Lib");
			File.SetLastWriteTimeUtc(project.File, DateTime.UtcNow.AddMinutes(-10));

			var restores = 0;
			var runner = new RestoreRunner(
				NullLogger<RestoreRunner>.Instance,
				(_, _) =>
				{
					restores++;
					StageAssets(Path.GetDirectoryName(project.Assets)!, assets: "{}", cache: Cache(success: true));

					return Task.FromResult((0, "Restored."));
				},
				EachBudget,
				TimeProvider.System);

			var first = await runner.EnsureRestoredAsync(solution, [project.File], skip: false, cancellationToken, assetsFileOf: _ => project.Assets);

			(first.Ran, first.Succeeded).ShouldBe((true, true));
			first.Unrestored.ShouldBeEmpty();
			WorkspaceStatusReporter.UnrestoredReason(first).ShouldBeNull();

			var second = await runner.EnsureRestoredAsync(solution, [project.File], skip: false, cancellationToken, assetsFileOf: _ => project.Assets);

			second.Ran.ShouldBeFalse(second.Reason);
			restores.ShouldBe(1);
		}
		finally
		{
			root.Delete(recursive: true);
		}
	}

	/// <summary>
	/// A name an edit leaves unresolved in a project restoring under <c>artifacts/</c> is the edit's, once the load has
	/// said where that project's output is; found nowhere, the same name reads as a missing restore's.
	/// </summary>
	[Test]
	public void A_project_whose_output_the_load_found_elsewhere_owns_its_unresolved_names()
	{
		var root = Directory.CreateTempSubdirectory("rosemcp-restore-");
		try
		{
			var project = StageArtifactsProject(root, "Lib");
			StageAssets(Path.GetDirectoryName(project.Assets)!, assets: "{}", cache: Cache(success: true));

			var found = new Dictionary<string, string>(PathComparer) { [project.File] = project.Assets };

			DiagnosticsService.AreRestores(project.File, ["CS0246"], [], found).ShouldBeFalse();
			DiagnosticsService.AreRestores(project.File, ["CS0246"], [], Nowhere).ShouldBeTrue();
		}
		finally
		{
			root.Delete(recursive: true);
		}
	}

	/// <summary>
	/// A project whose own restore failed at the load can still hold the assets file of a restore that once worked,
	/// naming packages that are gone, so the probe finds output and its unresolved names would read as its code's.
	/// The restore report's word for it is what makes them restore's, matched by the project's path; and even then
	/// only a name that does not resolve is, since nothing else is what a missing package explains.
	/// </summary>
	[Test]
	public void A_project_whose_own_restore_failed_has_restores_errors_though_it_kept_old_output()
	{
		var root = Directory.CreateTempSubdirectory("rosemcp-restore-");
		try
		{
			var project = StageProject(root, "Mobile", assets: "{}", cache: Cache(success: true));

			HasNoRestoreOutput(project.File).ShouldBeFalse("the old output is still there");

			DiagnosticsService.AreRestores(project.File, ["CS0246"], [], Nowhere).ShouldBeFalse();
			DiagnosticsService.AreRestores(project.File, ["CS0246"], [project.File], Nowhere).ShouldBeTrue();
			DiagnosticsService.AreRestores(project.File, ["CS1503"], [project.File], Nowhere).ShouldBeFalse();
		}
		finally
		{
			root.Delete(recursive: true);
		}
	}

	/// <summary>
	/// A solution can hold two projects of one file name -- a <c>Tests.csproj</c> beside each library -- and the
	/// restore that failed was one of them. Matched by file name, the other would have its unresolved names set
	/// aside as restore's though its own restore worked, and an edit's error there would leave the answer.
	/// </summary>
	[Test]
	public void A_project_sharing_a_file_name_with_one_whose_restore_failed_is_not_restores()
	{
		var root = Directory.CreateTempSubdirectory("rosemcp-restore-");
		try
		{
			var core = StageProject(root.CreateSubdirectory("Core"), "Tests", assets: "{}", cache: Cache(success: true));
			var shop = StageProject(root.CreateSubdirectory("Shop"), "Tests", assets: "{}", cache: Cache(success: true));

			DiagnosticsService.AreRestores(core.File, ["CS0246"], [shop.File], Nowhere).ShouldBeFalse("Shop's Tests failed, not Core's");
			DiagnosticsService.AreRestores(shop.File, ["CS0246"], [shop.File], Nowhere).ShouldBeTrue();
		}
		finally
		{
			root.Delete(recursive: true);
		}
	}

	/// <summary>What a load knows where it evaluated no project: nowhere to look but each project's own <c>obj/</c>.</summary>
	private static readonly IReadOnlyDictionary<string, string> Nowhere = new Dictionary<string, string>();

	/// <summary>
	/// A project laid out as <c>UseArtifactsOutput</c> lays it out: no <c>obj/</c> in its folder, and its restore output
	/// under <c>artifacts/obj/&lt;name&gt;/</c> beside it, where nothing is written until a test writes it.
	/// </summary>
	private static (string File, string Assets, string Cache) StageArtifactsProject(DirectoryInfo root, string name)
	{
		var directory = Directory.CreateDirectory(Path.Combine(root.FullName, name));

		var file = Path.Combine(directory.FullName, $"{name}.csproj");
		File.WriteAllText(file, "<Project />");

		var output = Path.Combine(root.FullName, "artifacts", "obj", name);

		return (file, Path.Combine(output, "project.assets.json"), Path.Combine(output, "project.nuget.cache"));
	}

	private static string Cache(bool success) =>
		$"{{ \"version\": 2, \"dgSpecHash\": \"vVBYfzCoCrg=\", \"success\": {(success ? "true" : "false")} }}";

	/// <summary>
	/// A project directory with the restore output a test wants it to have. <paramref name="below"/>
	/// names a subdirectory of <c>obj/</c> for the moved-BaseIntermediateOutputPath layout; the
	/// default is the ordinary one.
	/// </summary>
	private static (string File, string Assets, string? Cache) StageProject(
		DirectoryInfo root,
		string name,
		string? assets,
		string? cache = null,
		string below = "")
	{
		var directory = Path.Combine(root.FullName, name);
		Directory.CreateDirectory(directory);

		var file = Path.Combine(directory, $"{name}.csproj");
		File.WriteAllText(file, "<Project />");

		var obj = Path.Combine(directory, "obj");

		// The directory exists either way. A build makes one whether or not restore ever wrote into it,
		// so its absence is not what distinguishes a project restore passed over.
		Directory.CreateDirectory(obj);

		if (assets is null) return (file, Path.Combine(obj, "project.assets.json"), null);

		var staged = StageAssets(Path.Combine(obj, below), assets, cache);
		return (file, staged.Assets, staged.Cache);
	}

	private static (string Assets, string? Cache) StageAssets(string directory, string assets, string? cache)
	{
		Directory.CreateDirectory(directory);

		var assetsPath = Path.Combine(directory, "project.assets.json");
		File.WriteAllText(assetsPath, assets);

		if (cache is null) return (assetsPath, null);

		var cachePath = Path.Combine(directory, "project.nuget.cache");
		File.WriteAllText(cachePath, cache);

		return (assetsPath, cachePath);
	}
}
