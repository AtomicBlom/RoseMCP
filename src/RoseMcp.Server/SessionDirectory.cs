using RoseMcp.Broker;

namespace RoseMcp.Server;

/// <summary>
/// The directory a stdio session stands in: what every relative path its calls carry is measured from, and the
/// folder the broker is told names the session.
/// <para>
/// A client starts its stdio servers once, and its session can then move. Claude Code moves into a worktree it
/// enters and into a folder the person switches the session to, and a desktop session starts its servers in the
/// project it was opened on while it works in a worktree of that project. This process's own directory stays where
/// it was started, so measuring from it answers from a checkout the session has left -- the main checkout's copy of
/// a file in place of the worktree's, a write landing there, or no solution at all in the scratch folder a session
/// began in. The client's own process directory moves with its session, and a shell's <c>cd</c> inside the session
/// does not move it, so it is read again for every call.
/// </para>
/// <para>
/// It is followed only where it speaks for the session. A host such as an editor sets its servers' directory from
/// its configuration, and its own process directory is wherever the editor was launched from, which says nothing
/// about any session. So whether to follow is decided once, when this process starts (see <see cref="Speaks"/>):
/// the client's directory is followed if it then was this process's own, or a linked worktree of the same
/// repository, which is the session working in a worktree of the project its servers were started in. Otherwise
/// the directory this process started in names the session throughout.
/// </para>
/// <para>
/// A followed directory that is gone, or can no longer be read, leaves the session where it was last read standing
/// rather than where this process started. A worktree removed under a session then sends its calls from the
/// worktree, where the broker finds no solution and says so, rather than from the main checkout, where a relative
/// write would land in the main checkout's copy of the file.
/// </para>
/// </summary>
public sealed class SessionDirectory
{
	private readonly Func<string?>? _client;

	/// <summary>Where the client was last read standing in a directory that exists, where this follows it.</summary>
	private string _last;

	private SessionDirectory(string started, Func<string?>? client, string? clientStoodIn, string? clientProcess, string reason)
	{
		Started = started;
		_client = client;
		_last = client is not null && clientStoodIn is not null ? clientStoodIn : started;
		ClientStoodIn = clientStoodIn;
		Client = clientProcess;
		Reason = reason;
	}

	/// <summary>The directory this process was started in.</summary>
	public string Started { get; }

	/// <summary>Whether this follows the client's directory, rather than standing where this process was started.</summary>
	public bool FollowsClient => _client is not null;

	/// <summary>Where the client stood when this process started; null where that could not be read.</summary>
	public string? ClientStoodIn { get; }

	/// <summary>The client's process, by name and id, where it was found.</summary>
	public string? Client { get; }

	/// <summary>Why this follows the client, or why it does not, as <see cref="Log"/> says it.</summary>
	public string Reason { get; }

	/// <summary>
	/// Where the session stands now: where this follows the client, the client's directory where it exists, else
	/// the last directory it was read standing in that did; else where this process was started.
	/// </summary>
	public string Current
	{
		get
		{
			if (_client is null) return Started;

			var standing = _client();
			var exists = standing is not null && Directory.Exists(standing);
			if (!exists) return Volatile.Read(ref _last);

			Volatile.Write(ref _last, standing!);
			return standing!;
		}
	}

	/// <summary>A session that stays where this process was started.</summary>
	public static SessionDirectory Fixed(string started) =>
		new(started, null, null, null, "the host gave it a fixed directory");

	/// <summary>
	/// A session that follows <paramref name="clientDirectory"/> where, read now, it speaks for the session (see
	/// <see cref="Speaks"/>), and otherwise stays where this process was started.
	/// </summary>
	/// <param name="started">The directory this process was started in.</param>
	/// <param name="clientDirectory">Reads the client's directory as it is at the moment of asking; null where it cannot.</param>
	/// <param name="clientProcess">The client's process, by name and id, for the log; null where it was not found.</param>
	public static SessionDirectory Following(string started, Func<string?> clientDirectory, string? clientProcess = null)
	{
		var standing = clientDirectory();
		var (speaks, reason) = Judge(started, standing);

		return new(started, speaks ? clientDirectory : null, standing, clientProcess, reason);
	}

	/// <summary>The session of the client that started this process: the process past any shell, as <see cref="ClientProcess.Find"/> finds it.</summary>
	public static SessionDirectory OfClient(string started)
	{
		var client = ClientProcess.Find();
		var described = client is { } process ? $"{process.Name ?? "an unnamed process"} ({process.Id})" : null;

		return Following(started, () => client is { } found ? ClientProcess.WorkingDirectoryOf(found.Id) : null, described);
	}

	/// <summary>
	/// Says once whether this follows its client and why, with the process it found and where that stood, so a
	/// report of a session answered from the wrong checkout can be answered from the log.
	/// </summary>
	public void Log(ILogger logger) =>
		logger.LogInformation(
			"This session {Stance}. Its client, {Client}, stood in {ClientDirectory} when it started this process in {Started}: {Reason}.",
			FollowsClient ? "follows its client's directory" : "stays where it was started",
			Client ?? "not found",
			ClientStoodIn ?? "a directory that could not be read",
			Started,
			Reason);

	/// <summary>
	/// Whether a client standing in <paramref name="client"/> when it started this process in
	/// <paramref name="started"/> is one whose directory is its session's: the same directory, or a linked worktree
	/// of the same repository other than the checkout this process started in.
	/// <para>
	/// A linked worktree, and not any other checkout: a worktree is made for a piece of work, and a client standing
	/// in one stands there for its session, as the desktop app does in the worktree it made for a session opened on
	/// a project. A main checkout is where an editor is launched from as readily as where a session works, so a
	/// client standing in one that started this process in a worktree chose the worktree, and following it would
	/// send every call from the main checkout.
	/// </para>
	/// <para>
	/// Another checkout, and not merely the same repository: a client inside the checkout this process started in,
	/// that started it somewhere else in it, chose that folder on purpose -- a test runner starting a server in a
	/// fixture, a tool starting one in a subproject -- and following the client would undo the choice.
	/// </para>
	/// </summary>
	public static bool Speaks(string started, string? client) => Judge(started, client).Speaks;

	/// <summary>Whether <paramref name="client"/> speaks for the session, as <see cref="Speaks"/>, and why.</summary>
	private static (bool Speaks, string Reason) Judge(string started, string? client)
	{
		if (string.IsNullOrWhiteSpace(client))
		{
			return (false, "where it stands could not be read, as it cannot for a 32-bit client, another user's process, "
				+ "or on a platform with neither /proc nor ntdll");
		}

		if (SamePath(started, client)) return (true, "it started this process where it stood, so where it stands is its session's");

		var repository = GitBranch.RepositoryOf(started);
		var sameRepository = repository is not null && SamePath(repository, GitBranch.RepositoryOf(client));
		if (!sameRepository)
		{
			return (false, "that is neither where it started this process nor a checkout of the same repository, which is "
				+ "what an editor's own directory looks like");
		}

		var checkout = GitBranch.CheckoutOf(started);
		var sameCheckout = checkout is not null && SamePath(checkout, GitBranch.CheckoutOf(client));
		if (sameCheckout)
		{
			return (false, "that is elsewhere in the checkout this process started in, so the folder it was started in was "
				+ "chosen on purpose");
		}

		if (!GitBranch.IsLinkedWorktree(client))
		{
			return (false, "that is the repository's main checkout, which an editor is launched from as readily as a "
				+ "session works in, so the worktree this process was started in was chosen on purpose");
		}

		return (true, "that is a linked worktree of the repository this process started in, where a session works that "
			+ "was opened on the project its servers were started in");
	}

	private static bool SamePath(string left, string? right)
	{
		if (right is null) return false;

		var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

		return string.Equals(
			Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
			Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
			comparison);
	}
}
