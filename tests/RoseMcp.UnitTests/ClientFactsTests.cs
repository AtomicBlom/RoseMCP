using RoseMcp.Broker;
using RoseMcp.Server;

namespace RoseMcp.UnitTests;

/// <summary>
/// The facts a relay gathers about its session that come from the machine rather than the client: the branch
/// its folder is on, read from the checkout's own files, and the process that started it.
/// </summary>
public sealed class ClientFactsTests
{
	[Test]
	public void A_head_names_its_branch_or_the_commit_it_is_detached_at()
	{
		GitBranch.FromHeadLine("ref: refs/heads/orchid/rosemcp-458\n").ShouldBe("orchid/rosemcp-458");
		GitBranch.FromHeadLine(new string('A', 40)).ShouldBe("detached at aaaaaaa");
		GitBranch.FromHeadLine("ref: refs/remotes/origin/main").ShouldBeNull("only a local branch is checked out");
		GitBranch.FromHeadLine("garbage").ShouldBeNull();
		GitBranch.FromHeadLine(null).ShouldBeNull();
	}

	[Test]
	public void The_branch_is_read_from_the_checkout_holding_a_folder()
	{
		using var checkout = new TemporaryDirectory();
		Directory.CreateDirectory(Path.Combine(checkout.Path, ".git"));
		File.WriteAllText(Path.Combine(checkout.Path, ".git", "HEAD"), "ref: refs/heads/main\n");

		var nested = Directory.CreateDirectory(Path.Combine(checkout.Path, "src", "Shop")).FullName;

		GitBranch.Of(nested).ShouldBe("main", "the checkout is found from any folder inside it");
	}

	/// <summary>A worktree's <c>.git</c> is a file naming the directory its own <c>HEAD</c> is in.</summary>
	[Test]
	public void A_worktree_is_followed_to_its_own_head()
	{
		using var root = new TemporaryDirectory();
		var linked = Directory.CreateDirectory(Path.Combine(root.Path, "main", ".git", "worktrees", "card")).FullName;
		File.WriteAllText(Path.Combine(linked, "HEAD"), "ref: refs/heads/orchid/card\n");

		var worktree = Directory.CreateDirectory(Path.Combine(root.Path, "card")).FullName;
		File.WriteAllText(Path.Combine(worktree, ".git"), "gitdir: ../main/.git/worktrees/card\n");

		GitBranch.Of(worktree).ShouldBe("orchid/card");
	}

	/// <summary>
	/// A main checkout and a worktree of it are one repository, named by the git directory they share; a worktree's
	/// own git directory says which in its <c>commondir</c>.
	/// </summary>
	[Test]
	public void A_worktree_belongs_to_the_repository_its_main_checkout_does()
	{
		using var root = new TemporaryDirectory();
		var main = Directory.CreateDirectory(Path.Combine(root.Path, "main")).FullName;
		var linked = Directory.CreateDirectory(Path.Combine(main, ".git", "worktrees", "card")).FullName;
		File.WriteAllText(Path.Combine(linked, "commondir"), "../..\n");

		var worktree = Directory.CreateDirectory(Path.Combine(root.Path, "card")).FullName;
		File.WriteAllText(Path.Combine(worktree, ".git"), "gitdir: ../main/.git/worktrees/card\n");

		var other = Directory.CreateDirectory(Path.Combine(root.Path, "other", ".git")).FullName;

		var repository = Path.Combine(main, ".git");
		GitBranch.RepositoryOf(Path.Combine(main, "src")).ShouldBe(repository, "found from any folder inside the checkout");
		GitBranch.RepositoryOf(worktree).ShouldBe(repository);
		GitBranch.RepositoryOf(Path.GetDirectoryName(other)).ShouldBe(other);
		GitBranch.RepositoryOf(Path.Combine(Path.GetTempPath(), "rose-no-such-folder", Guid.NewGuid().ToString("N"))).ShouldBeNull();
		GitBranch.RepositoryOf(null).ShouldBeNull();

		GitBranch.CheckoutOf(Path.Combine(main, "src")).ShouldBe(main, "each checkout is its own, though they share a repository");
		GitBranch.CheckoutOf(worktree).ShouldBe(worktree);
		GitBranch.CheckoutOf(null).ShouldBeNull();
	}

	[Test]
	public void A_folder_outside_any_checkout_has_no_branch()
	{
		GitBranch.Of(Path.Combine(Path.GetTempPath(), "rose-no-such-folder", Guid.NewGuid().ToString("N"))).ShouldBeNull();
		GitBranch.Of(null).ShouldBeNull();
		GitBranch.Of("   ").ShouldBeNull();
	}

	[Test]
	public void A_file_root_is_kept_as_a_local_path()
	{
		var folder = Path.Combine(Path.GetTempPath(), "rose roots", "Shop");

		ClientIntroduction.PathOf(new Uri(folder).AbsoluteUri).ShouldBe(folder);
		ClientIntroduction.PathOf("https://example.com/repo").ShouldBe("https://example.com/repo");
	}

	/// <summary>The relay's client is the process that started it, found where the platform says; shells are walked past.</summary>
	[Test]
	public void The_process_that_started_this_one_is_found()
	{
		ClientProcess.IsShell("cmd").ShouldBeTrue();
		ClientProcess.IsShell("bash").ShouldBeTrue();
		ClientProcess.IsShell("claude").ShouldBeFalse();

		if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;

		var parent = ClientProcess.ParentOf(Environment.ProcessId);
		parent.ShouldNotBeNull();
		parent.ShouldNotBe(Environment.ProcessId);

		ClientProcess.Find().ShouldNotBeNull();
	}

	/// <summary>
	/// A process's directory is read from the process, so this process reads its own as it stands; a process that
	/// does not exist has none.
	/// </summary>
	[Test]
	public void The_directory_a_process_stands_in_is_read_from_it()
	{
		var own = ClientProcess.WorkingDirectoryOf(Environment.ProcessId);

		if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
		{
			own.ShouldBe(Path.TrimEndingDirectorySeparator(Environment.CurrentDirectory));
		}
		else
		{
			own.ShouldBeNull("only Windows and Linux are read");
		}

		ClientProcess.WorkingDirectoryOf(int.MaxValue).ShouldBeNull();
	}
}
