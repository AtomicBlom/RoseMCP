using RoseMcp.Server;

namespace RoseMcp.UnitTests;

/// <summary>
/// Where a relayed session stands: the client's own directory, followed for the whole session where it spoke for the
/// session when the relay started, and otherwise the directory the relay was started in.
/// </summary>
public sealed class SessionDirectoryTests
{
	/// <summary>A client that started its relay where it stood moves with its session, as Claude Code does into a folder it is switched to.</summary>
	[Test]
	public void A_client_that_started_the_relay_where_it_stood_is_followed_wherever_it_goes()
	{
		using var root = new TemporaryDirectory();
		var scratch = Directory.CreateDirectory(Path.Combine(root.Path, "scratch")).FullName;
		var shop = Directory.CreateDirectory(Path.Combine(root.Path, "Shop")).FullName;
		var standing = scratch;

		var directory = SessionDirectory.Following(scratch, () => standing);
		directory.FollowsClient.ShouldBeTrue();
		directory.Current.ShouldBe(scratch);

		standing = shop;
		directory.Current.ShouldBe(shop, "the session moved after its relay started");
		directory.Started.ShouldBe(scratch);
	}

	/// <summary>
	/// A desktop session starts its servers in the project it was opened on and works in a worktree of it: the two
	/// are one repository, so the worktree is where the session stands.
	/// </summary>
	[Test]
	public void A_client_in_a_worktree_of_the_relays_repository_is_followed()
	{
		using var root = new TemporaryDirectory();
		var main = Directory.CreateDirectory(Path.Combine(root.Path, "Shop")).FullName;
		var linked = Directory.CreateDirectory(Path.Combine(main, ".git", "worktrees", "card")).FullName;
		File.WriteAllText(Path.Combine(linked, "commondir"), "../..\n");

		var worktree = Directory.CreateDirectory(Path.Combine(main, ".claude", "worktrees", "card")).FullName;
		File.WriteAllText(Path.Combine(worktree, ".git"), $"gitdir: {linked}\n");

		var directory = SessionDirectory.Following(main, () => worktree);

		directory.FollowsClient.ShouldBeTrue();
		directory.Current.ShouldBe(worktree);
	}

	/// <summary>
	/// A client that started its server in another folder of its own checkout -- a test runner starting one in a
	/// fixture -- chose that folder, and following the client would undo the choice.
	/// </summary>
	[Test]
	public void A_client_elsewhere_in_the_relays_own_checkout_is_not_followed()
	{
		using var root = new TemporaryDirectory();
		var checkout = Directory.CreateDirectory(Path.Combine(root.Path, "Shop")).FullName;
		Directory.CreateDirectory(Path.Combine(checkout, ".git"));
		var fixture = Directory.CreateDirectory(Path.Combine(checkout, "tests", "fixtures", "Cart")).FullName;
		var runner = Directory.CreateDirectory(Path.Combine(checkout, "tests", "bin")).FullName;

		var directory = SessionDirectory.Following(fixture, () => runner);

		directory.FollowsClient.ShouldBeFalse();
		directory.Current.ShouldBe(fixture);
	}

	/// <summary>
	/// An editor sets its servers' directory from its configuration, and its own is wherever it was launched from:
	/// that says nothing about the session, so the relay's directory stands for it however the editor's moves.
	/// </summary>
	[Test]
	public void A_client_standing_somewhere_unrelated_is_not_followed()
	{
		using var root = new TemporaryDirectory();
		var workspace = Directory.CreateDirectory(Path.Combine(root.Path, "Shop")).FullName;
		Directory.CreateDirectory(Path.Combine(workspace, ".git"));
		var install = Directory.CreateDirectory(Path.Combine(root.Path, "Editor")).FullName;
		var standing = install;

		var directory = SessionDirectory.Following(workspace, () => standing);
		directory.FollowsClient.ShouldBeFalse();

		standing = workspace;
		directory.Current.ShouldBe(workspace);
		SessionDirectory.Following(workspace, () => null).FollowsClient.ShouldBeFalse("a directory that cannot be read speaks for nothing");
	}

	/// <summary>A followed directory that is gone, or cannot be read, leaves the session where its relay started rather than nowhere.</summary>
	[Test]
	public void A_followed_directory_that_is_gone_falls_back_to_where_the_relay_started()
	{
		using var root = new TemporaryDirectory();
		var started = Directory.CreateDirectory(Path.Combine(root.Path, "Shop")).FullName;
		string? standing = started;

		var directory = SessionDirectory.Following(started, () => standing);

		standing = Path.Combine(root.Path, "removed");
		directory.Current.ShouldBe(started);

		standing = null;
		directory.Current.ShouldBe(started);
	}

	[Test]
	public void A_fixed_directory_never_moves()
	{
		var directory = SessionDirectory.Fixed(Path.GetTempPath());

		directory.FollowsClient.ShouldBeFalse();
		directory.Current.ShouldBe(Path.GetTempPath());
	}
}
