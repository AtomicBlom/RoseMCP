using RoseMcp.Broker;

namespace RoseMcp.Server;

/// <summary>
/// The directory a relayed session stands in: what every relative path its calls carry is measured from, and the
/// folder the broker is told names the session.
/// <para>
/// A client starts its stdio servers once, and its session can then move. Claude Code moves into a worktree it
/// enters and into a folder the person switches the session to, and a desktop session starts its servers in the
/// project it was opened on while it works in a worktree of that project. The relay's own directory stays where it
/// was started, so measuring from it answers from a checkout the session has left -- the main checkout's copy of a
/// file in place of the worktree's, a write landing there, or no solution at all in the scratch folder a session
/// began in. The client's own process directory moves with its session, and a shell's <c>cd</c> inside the session
/// does not move it, so it is read again for every call.
/// </para>
/// <para>
/// It is followed only where it speaks for the session. A host such as an editor sets its servers' directory from
/// its configuration, and its own process directory is wherever the editor was launched from, which says nothing
/// about any session. So whether to follow is decided once, when the relay starts: the client's directory is
/// followed if it then was the relay's own, or another checkout of the same repository, which is the session working
/// in a worktree of the project its servers were started in. Otherwise the relay's own directory names the session
/// throughout.
/// </para>
/// </summary>
public sealed class SessionDirectory
{
	private readonly Func<string?>? _client;

	private SessionDirectory(string started, Func<string?>? client)
	{
		Started = started;
		_client = client;
	}

	/// <summary>The directory the relay was started in.</summary>
	public string Started { get; }

	/// <summary>Whether this follows the client's directory, rather than standing where the relay was started.</summary>
	public bool FollowsClient => _client is not null;

	/// <summary>
	/// Where the session stands now: the client's directory where this follows it and it is a directory that exists,
	/// else where the relay was started.
	/// </summary>
	public string Current => _client?.Invoke() is { } client && Directory.Exists(client) ? client : Started;

	/// <summary>A session that stays where the relay was started.</summary>
	public static SessionDirectory Fixed(string started) => new(started, null);

	/// <summary>
	/// A session that follows <paramref name="clientDirectory"/> where, read now, it speaks for the session (see
	/// <see cref="Speaks"/>), and otherwise stays where the relay was started.
	/// </summary>
	/// <param name="started">The directory the relay was started in.</param>
	/// <param name="clientDirectory">Reads the client's directory as it is at the moment of asking; null where it cannot.</param>
	public static SessionDirectory Following(string started, Func<string?> clientDirectory) =>
		new(started, Speaks(started, clientDirectory()) ? clientDirectory : null);

	/// <summary>The session of the client that started this process: the process past any shell, as <see cref="ClientProcess.Find"/> finds it.</summary>
	public static SessionDirectory OfClient(string started)
	{
		var client = new Lazy<int?>(() => ClientProcess.Find()?.Id);

		return Following(started, () => client.Value is { } id ? ClientProcess.WorkingDirectoryOf(id) : null);
	}

	/// <summary>
	/// Whether a client standing in <paramref name="client"/> when its relay started in <paramref name="started"/>
	/// is one whose directory is its session's: the same directory, or another checkout of the same repository.
	/// <para>
	/// Another checkout, and not merely the same repository: a client inside the relay's own checkout that started
	/// the relay somewhere else in it chose that folder on purpose -- a test runner starting a server in a fixture,
	/// a tool starting one in a subproject -- and following the client would undo the choice.
	/// </para>
	/// </summary>
	public static bool Speaks(string started, string? client)
	{
		if (string.IsNullOrWhiteSpace(client)) return false;
		if (SamePath(started, client)) return true;

		var repository = GitBranch.RepositoryOf(started);
		var checkout = GitBranch.CheckoutOf(started);
		var anotherCheckout = checkout is not null && !SamePath(checkout, GitBranch.CheckoutOf(client));

		return repository is not null && anotherCheckout && SamePath(repository, GitBranch.RepositoryOf(client));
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
