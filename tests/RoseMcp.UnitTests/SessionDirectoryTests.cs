using Microsoft.Extensions.Logging;

using RoseMcp.Server;

namespace RoseMcp.UnitTests;

/// <summary>
/// Where a stdio session stands: the client's own directory, followed for the whole session where it spoke for the
/// session when the process started, and otherwise the directory the process was started in.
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
		var repository = Repository.Create(root.Path);
		var worktree = repository.Worktree("card");

		var directory = SessionDirectory.Following(repository.Main, () => worktree);

		directory.FollowsClient.ShouldBeTrue();
		directory.Current.ShouldBe(worktree);
		directory.Reason.ShouldContain("linked worktree", Case.Sensitive);

		var nested = repository.Worktree("nested", underMain: true);
		SessionDirectory.Following(repository.Main, () => nested).FollowsClient.ShouldBeTrue("a worktree inside the main checkout is a checkout of its own");
	}

	/// <summary>
	/// A project opened on a worktree of its own runs its sessions in other worktrees of the same repository, and a
	/// client standing in one of those is followed as from the main checkout.
	/// </summary>
	[Test]
	public void A_client_in_another_worktree_of_the_relays_repository_is_followed()
	{
		using var root = new TemporaryDirectory();
		var repository = Repository.Create(root.Path);
		var project = repository.Worktree("project");
		var session = repository.Worktree("card");

		var directory = SessionDirectory.Following(project, () => session);

		directory.FollowsClient.ShouldBeTrue();
		directory.Current.ShouldBe(session);
	}

	/// <summary>
	/// An editor launched from a repository's main checkout that starts its server in a worktree chose the worktree:
	/// following the editor would send every call from the main checkout, the same failure as never following a
	/// session into its worktree, turned around.
	/// </summary>
	[Test]
	public void A_client_in_the_main_checkout_of_a_relay_started_in_a_worktree_is_not_followed()
	{
		using var root = new TemporaryDirectory();
		var repository = Repository.Create(root.Path);
		var worktree = repository.Worktree("card");
		var standing = repository.Main;

		var directory = SessionDirectory.Following(worktree, () => standing);

		directory.FollowsClient.ShouldBeFalse();
		directory.Current.ShouldBe(worktree);
		directory.Reason.ShouldContain("main checkout", Case.Sensitive);

		standing = repository.Worktree("other");
		directory.Current.ShouldBe(worktree, "a session not followed at the start is not followed later");
	}

	/// <summary>
	/// A main checkout can have a <c>.git</c> file rather than a directory -- a submodule's checkout, whose git directory
	/// is in its superproject's, or one cloned with <c>--separate-git-dir</c> -- and is still the main checkout, so an
	/// editor standing in one that starts its server in a worktree is not followed either.
	/// </summary>
	[Test]
	[Arguments("Shop", "Shop.git")]
	[Arguments("Mall/Shop", "Mall/.git/modules/Shop")]
	public void A_client_in_a_main_checkout_whose_git_directory_is_elsewhere_is_not_followed(string checkout, string gitDirectory)
	{
		using var root = new TemporaryDirectory();
		var repository = Repository.Create(root.Path, checkout, gitDirectory);
		var worktree = repository.Worktree("card");

		var directory = SessionDirectory.Following(worktree, () => repository.Main);

		directory.FollowsClient.ShouldBeFalse();
		directory.Reason.ShouldContain("main checkout", Case.Sensitive);
		SessionDirectory.Speaks(repository.Main, worktree).ShouldBeTrue("the other way round is still the desktop case");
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
		var elsewhere = Directory.CreateDirectory(Path.Combine(root.Path, "Downloads")).FullName;
		var standing = install;

		var directory = SessionDirectory.Following(workspace, () => standing);
		directory.FollowsClient.ShouldBeFalse();

		standing = elsewhere;
		directory.Current.ShouldBe(workspace, "the editor moved, and the session did not move with it");
		SessionDirectory.Following(workspace, () => null).FollowsClient.ShouldBeFalse("a directory that cannot be read speaks for nothing");
	}

	/// <summary>
	/// A followed directory that is gone -- a worktree removed under the session -- or that can no longer be read
	/// leaves the session where it last stood, not where its relay started: the broker then says there is no solution
	/// near a directory that does not exist, where the relay's directory would answer from the main checkout.
	/// </summary>
	[Test]
	public void A_followed_directory_that_is_gone_keeps_the_session_where_it_last_stood()
	{
		using var root = new TemporaryDirectory();
		var started = Directory.CreateDirectory(Path.Combine(root.Path, "Shop")).FullName;
		var worktree = Directory.CreateDirectory(Path.Combine(root.Path, "card")).FullName;
		string? standing = started;

		var directory = SessionDirectory.Following(started, () => standing);

		standing = worktree;
		directory.Current.ShouldBe(worktree);

		Directory.Delete(worktree);
		directory.Current.ShouldBe(worktree, "the worktree was removed while the session stood in it");

		standing = null;
		directory.Current.ShouldBe(worktree, "nothing could be read, so nothing says the session moved");

		standing = Path.Combine(root.Path, "never-was");
		directory.Current.ShouldBe(worktree);
	}

	[Test]
	public void A_fixed_directory_never_moves()
	{
		var directory = SessionDirectory.Fixed(Path.GetTempPath());

		directory.FollowsClient.ShouldBeFalse();
		directory.Current.ShouldBe(Path.GetTempPath());
	}

	/// <summary>
	/// A session answered from the wrong checkout is diagnosed from the log, so what was decided is said once, with
	/// the process that was found, where it stood, where the process started and why.
	/// </summary>
	[Test]
	public void What_was_decided_is_logged_with_the_client_and_the_reason()
	{
		using var root = new TemporaryDirectory();
		var repository = Repository.Create(root.Path);
		var worktree = repository.Worktree("card");
		var logger = new Lines();

		SessionDirectory.Following(worktree, () => repository.Main, "claude (1717)").Log(logger);

		var line = logger.Written.ShouldHaveSingleItem();
		line.ShouldContain("stays where it was started", Case.Sensitive);
		line.ShouldContain("claude (1717)", Case.Sensitive);
		line.ShouldContain(repository.Main, Case.Insensitive);
		line.ShouldContain(worktree, Case.Insensitive);
		line.ShouldContain("main checkout", Case.Sensitive);
	}

	/// <summary>A repository on disk as git lays it out: a main checkout, and worktrees whose <c>.git</c> files name it.</summary>
	private sealed class Repository
	{
		private readonly string _root;
		private readonly string _gitDirectory;

		private Repository(string root, string main, string gitDirectory)
		{
			_root = root;
			Main = main;
			_gitDirectory = gitDirectory;
		}

		public string Main { get; }

		public static Repository Create(string root)
		{
			var main = Directory.CreateDirectory(Path.Combine(root, "Shop")).FullName;
			var gitDirectory = Directory.CreateDirectory(Path.Combine(main, ".git")).FullName;

			return new Repository(root, main, gitDirectory);
		}

		/// <summary>
		/// A main checkout whose <c>.git</c> is a file naming its git directory elsewhere, as a submodule's checkout and
		/// a clone made with <c>--separate-git-dir</c> have. Both paths are relative to <paramref name="root"/>.
		/// </summary>
		public static Repository Create(string root, string checkout, string gitDirectory)
		{
			var main = Directory.CreateDirectory(Path.Combine(root, checkout)).FullName;
			var git = Directory.CreateDirectory(Path.Combine(root, gitDirectory)).FullName;
			File.WriteAllText(Path.Combine(git, "HEAD"), "ref: refs/heads/main\n");
			File.WriteAllText(Path.Combine(main, ".git"), $"gitdir: {Path.GetRelativePath(main, git)}\n");

			return new Repository(root, main, git);
		}

		/// <summary>
		/// A linked worktree: beside the main checkout, as a worktrees folder holds one, or under it, as
		/// <c>.claude/worktrees</c> does.
		/// </summary>
		public string Worktree(string name, bool underMain = false)
		{
			var linked = Directory.CreateDirectory(Path.Combine(_gitDirectory, "worktrees", name)).FullName;
			File.WriteAllText(Path.Combine(linked, "commondir"), "../..\n");

			var parent = underMain ? Path.Combine(Main, ".claude", "worktrees") : Path.Combine(_root, "worktrees");
			var worktree = Directory.CreateDirectory(Path.Combine(parent, name)).FullName;
			File.WriteAllText(Path.Combine(worktree, ".git"), $"gitdir: {linked}\n");

			return worktree;
		}
	}

	/// <summary>Every line written, formatted as the file sink writes it.</summary>
	private sealed class Lines : ILogger
	{
		public List<string> Written { get; } = [];

		public IDisposable? BeginScope<TState>(TState state)
			where TState : notnull => null;

		public bool IsEnabled(LogLevel logLevel) => true;

		public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
			Written.Add(formatter(state, exception));
	}
}
