namespace RoseMcp.Broker;

/// <summary>
/// The branch checked out in the git checkout holding a directory, and the repository that checkout belongs
/// to, read from the checkout's own files.
/// <para>
/// Read rather than asked of git, because it is asked on behalf of an agent session, by a relay that must
/// not hold up the session or outlive it: a <c>HEAD</c> file is a line long, and reading one cannot prompt,
/// hang or leave a child process behind. A worktree's <c>.git</c> is a file naming the directory its
/// <c>HEAD</c> is in, which is followed the same way. Anything unexpected -- no checkout, a file that cannot
/// be read, a <c>HEAD</c> in a shape this does not know -- is no branch rather than an error, since the branch
/// only ever labels something, and no repository, which a caller takes as nothing in common.
/// </para>
/// </summary>
public static class GitBranch
{
	/// <summary>The most of a <c>HEAD</c> or <c>.git</c> file read: either is one short line.</summary>
	private const int MaxRead = 4096;

	/// <summary>How a <c>HEAD</c> on a branch begins.</summary>
	private const string SymbolicHead = "ref: refs/heads/";

	/// <summary>How a worktree's <c>.git</c> file begins.</summary>
	private const string GitDirectoryLine = "gitdir:";

	/// <summary>
	/// The branch checked out in the checkout holding <paramref name="directory"/>; "detached at" and seven
	/// digits of the commit for a detached head; null where there is no checkout or it cannot be read.
	/// </summary>
	public static string? Of(string? directory) => FromCheckout(directory, (_, git) => FromHead(git));

	/// <summary>
	/// The repository the checkout holding <paramref name="directory"/> belongs to, as the full path of its common
	/// git directory: one answer for a repository's main checkout and every worktree of it, and null where there is
	/// no checkout or it cannot be read.
	/// </summary>
	public static string? RepositoryOf(string? directory) => FromCheckout(directory, (_, git) => CommonDirectoryOf(git));

	/// <summary>
	/// The top directory of the checkout holding <paramref name="directory"/>: the one its <c>.git</c> is in. A main
	/// checkout and each worktree of it are checkouts of their own; null where there is no checkout.
	/// </summary>
	public static string? CheckoutOf(string? directory) => FromCheckout(directory, (checkout, _) => checkout);

	/// <summary>
	/// Whether the checkout holding <paramref name="directory"/> is a linked worktree of its repository rather than the
	/// repository's main checkout: one whose git directory names its repository's in a <c>commondir</c> file, which a
	/// linked worktree's git directory has and a repository's own does not. A <c>.git</c> file says less than that, since
	/// a submodule's checkout and one cloned with <c>--separate-git-dir</c> have one too and each is its repository's
	/// main checkout. False where there is no checkout or it cannot be read.
	/// </summary>
	public static bool IsLinkedWorktree(string? directory) =>
		FromCheckout(directory, (checkout, git) => File.Exists(Path.Combine(git, "commondir")) ? checkout : null) is not null;

	/// <summary>
	/// Finds the checkout holding <paramref name="directory"/> and reads <paramref name="read"/> from it: the
	/// checkout's top directory, and its git directory.
	/// </summary>
	private static string? FromCheckout(string? directory, Func<string, string, string?> read)
	{
		if (string.IsNullOrWhiteSpace(directory)) return null;

		try
		{
			for (var current = new DirectoryInfo(directory); current is not null; current = current.Parent)
			{
				var dotGit = Path.Combine(current.FullName, ".git");

				if (Directory.Exists(dotGit)) return read(current.FullName, dotGit);
				if (File.Exists(dotGit)) return GitDirectoryOf(dotGit) is { } linked ? read(current.FullName, linked) : null;
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
		{
			return null;
		}

		return null;
	}

	/// <summary>
	/// A worktree's git directory names its repository's in a <c>commondir</c> file, relative to itself where it is
	/// not absolute; a git directory without one is its repository's own.
	/// </summary>
	private static string CommonDirectoryOf(string gitDirectory)
	{
		var commonFile = Path.Combine(gitDirectory, "commondir");
		var common = File.Exists(commonFile) ? FirstLine(commonFile)?.Trim() : null;

		var resolved = string.IsNullOrEmpty(common) ? gitDirectory
			: Path.IsPathRooted(common) ? common
			: Path.Combine(gitDirectory, common);

		return Path.TrimEndingDirectorySeparator(Path.GetFullPath(resolved));
	}

	/// <summary>The branch a <c>HEAD</c> line names: a ref under <c>refs/heads/</c>, or a commit for a detached head.</summary>
	public static string? FromHeadLine(string? line)
	{
		var head = line?.Trim();
		if (string.IsNullOrEmpty(head)) return null;

		if (head.StartsWith(SymbolicHead, StringComparison.Ordinal))
		{
			var branch = head[SymbolicHead.Length..].Trim();
			return branch.Length == 0 ? null : branch;
		}

		var isCommit = head.Length is 40 or 64 && head.All(char.IsAsciiHexDigit);

		return isCommit ? $"detached at {head[..7].ToLowerInvariant()}" : null;
	}

	private static string? FromHead(string gitDirectory)
	{
		var head = Path.Combine(gitDirectory, "HEAD");

		return File.Exists(head) ? FromHeadLine(FirstLine(head)) : null;
	}

	/// <summary>The directory a worktree's <c>.git</c> file points at, relative to the file where it is not absolute.</summary>
	private static string? GitDirectoryOf(string dotGitFile)
	{
		var line = FirstLine(dotGitFile)?.Trim();
		if (line is null || !line.StartsWith(GitDirectoryLine, StringComparison.Ordinal)) return null;

		var target = line[GitDirectoryLine.Length..].Trim();
		if (target.Length == 0) return null;

		var resolved = Path.IsPathRooted(target) ? target : Path.Combine(Path.GetDirectoryName(dotGitFile)!, target);

		return Directory.Exists(resolved) ? resolved : null;
	}

	private static string? FirstLine(string path)
	{
		using var reader = new StreamReader(path);

		var buffer = new char[MaxRead];
		var read = reader.ReadBlock(buffer, 0, buffer.Length);
		var text = new string(buffer, 0, read);
		var end = text.IndexOfAny(['\r', '\n']);

		return end < 0 ? text : text[..end];
	}
}
