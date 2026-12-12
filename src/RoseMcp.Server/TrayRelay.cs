using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Threading.Channels;

using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

using RoseMcp.Broker;
using RoseMcp.Contracts;

namespace RoseMcp.Server;

/// <summary>
/// Forwards this session's tool calls to a broker that is already running -- the tray's, almost
/// always -- instead of starting workers of our own, and outlives that broker being replaced.
/// <para>
/// The tray hosts a broker and serves MCP over http, so delegating to it needs no new protocol:
/// this is an MCP client of an endpoint that already exists. What it buys is the pair of things
/// neither transport gives alone -- one warm worker per solution shared by every session, because
/// the tray owns them all, and a correct answer to "which workspace did you mean", because a stdio
/// process can see where its client's session stands (<see cref="SessionDirectory"/>) and an http
/// broker never can.
/// </para>
/// <para>
/// That second half is contributed rather than decided here: the directory goes out with every call
/// and the broker ranks it against the arguments. See <see cref="CallToolAsync"/> for what deciding
/// it in this process cost.
/// </para>
/// <para>
/// The tools are not redeclared here. Listing is forwarded too, so the surface cannot drift from
/// the tray's.
/// </para>
/// <para>
/// A deploy restarts the broker and leaves this process running, since an installed relay sits apart
/// from what a deploy replaces. So the relay watches the broker, reconnects to the new one by itself,
/// and compares what the new one offers with what its client last saw: the same tool definitions and
/// instructions mean the client hears nothing at the protocol level, and different ones mean one
/// <c>notifications/tools/list_changed</c>, after which the client lists the tools again without
/// reconnecting. Either way the first result after a restart carries one line saying what happened.
/// See <c>docs/decisions/a-deploy-replaces-the-relay-only-when-its-protocol-or-runtime-changes.md</c>.
/// </para>
/// <para>
/// It also tells the broker whom it serves -- the client's folder, roots, branch, process, name and label,
/// and whether the client holds the broker's tools -- once the client has made its first request, again
/// after every reconnect, and whenever any of that changes. See
/// <c>docs/decisions/a-relay-names-its-session-to-the-broker.md</c>.
/// </para>
/// </summary>
public sealed class TrayRelay : IAsyncDisposable
{
	/// <summary>
	/// How long to keep trying to reach the tray again before giving up on a call.
	/// <para>
	/// Deploying restarts the tray, so a session that has been open all day meets a dead endpoint
	/// routinely rather than exceptionally. Long enough to ride out the restart itself, short enough
	/// that a tray which is actually gone does not hang the call: the caller is told to try again,
	/// and by then it is usually back.
	/// </para>
	/// </summary>
	private static readonly TimeSpan ReconnectWindow = TimeSpan.FromSeconds(10);

	/// <summary>
	/// How long a session that has just started waits for a tray before owning its workers instead.
	/// Short on purpose: this runs before the session can do anything, and a tray that is slow to
	/// answer is indistinguishable from one that is not there. Being wrong costs a private set of
	/// workers, not correctness.
	/// </summary>
	private static readonly TimeSpan StartupWindow = TimeSpan.FromSeconds(2);

	/// <summary>
	/// How long reading a broker's tools and instance may take. Bounded on its own rather than by the
	/// call that found the broker gone, because that call may be cancelled while the comparison is the
	/// only thing that would tell an idle client its tools changed.
	/// </summary>
	private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(10);

	/// <summary>The pause between the watch's reconnect attempts: a tray mid-deploy is down for as long as the copy takes.</summary>
	private static readonly TimeSpan RetryPause = TimeSpan.FromSeconds(2);

	/// <summary>How long a ping may take to say the broker is still there when its watch ended.</summary>
	private static readonly TimeSpan PingBudget = TimeSpan.FromSeconds(3);

	private static readonly IReadOnlyDictionary<string, object?> NoArguments = new Dictionary<string, object?>();

	private readonly RelayUpstream _upstream;
	private readonly ILogger _logger;
	/// <summary>Where the session stands, which every call is sent from and its relative paths are measured from.</summary>
	private readonly SessionDirectory _directory;

	/// <summary>
	/// The name this relay gives the session it serves, minted once for the life of the process and sent on every
	/// call. The tray's http transport has no session of its own to tell relayed clients apart by, and without this
	/// every one of them is the same caller to it: one agent acknowledging a reason would quiet it for all of them.
	/// See <see cref="CallSession.Of"/>. Sent with the relay's own listings and reads too, so the broker never
	/// takes them for a client of its own.
	/// </summary>
	private readonly string _session;
	private readonly SemaphoreSlim _reconnecting = new(1, 1);
	private readonly CancellationTokenSource _lifetime = new();
	private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
	private readonly Lock _servedGate = new();
	private readonly PendingNotice _notice = new();
	private readonly DebugSessionMemory _debugSessions = new();

	/// <summary>
	/// Which of the tray's tools may be re-sent after the connection dies, learned from the tool list
	/// this relay forwards anyway.
	/// </summary>
	private readonly RelayRetryPolicy _retries = new();

	private McpClient _tray;

	/// <summary>The broker instance the relay is connected to, where the broker said. Written only under the reconnect gate.</summary>
	private string? _instance;

	/// <summary>
	/// How many reconnects have finished adopting a broker. Written only under the reconnect gate; the
	/// watch reads it when it begins, which is how a reconnect tells a watch that reached the broker
	/// being adopted from one that reached a broker restarted since.
	/// </summary>
	private int _adoptions;

	/// <summary>
	/// Completed except while a reconnect has published a new connection and is still reading what that
	/// broker offers. Calls wait on it: one answered by the new broker before the reading is done would
	/// carry no line, and the client would have an answer from a broker it was not told had restarted.
	/// Written with the connection, under <see cref="_publishing"/>, so no call reads one without the other.
	/// </summary>
	private Task _adopted = Task.CompletedTask;

	/// <summary>
	/// Guards the connection and its <see cref="_adopted"/> as a pair. Read apart, a call could take the
	/// finished reading of the connection before and then the new connection, and be answered by a
	/// broker the relay has not finished reading.
	/// </summary>
	private readonly Lock _publishing = new();

	/// <summary>The broker's tools and instructions as last read.</summary>
	private ToolSurface _surface;

	/// <summary>
	/// What the client holds: the tools as it last listed them through here, and the instructions it
	/// was given when it connected or last told had changed. Guarded by <see cref="_servedGate"/>.
	/// </summary>
	private ToolSurface _served;

	/// <summary>The scope of the watch in progress, cancelled when its connection is replaced so the watch moves to the new one.</summary>
	private CancellationTokenSource? _watch;

	private Task _watching = Task.CompletedTask;

	/// <summary>What the relay knows of its client, sent to the broker by <see cref="IntroduceAgain"/>.</summary>
	private readonly ClientIntroduction _introduction;

	/// <summary>Guards <see cref="_introducing"/> and <see cref="_introductionQueued"/>.</summary>
	private readonly Lock _introducingGate = new();

	/// <summary>The last introduction started, which every later one waits on, so they reach the broker in order.</summary>
	private Task _introducing = Task.CompletedTask;

	/// <summary>Whether an introduction is waiting to start; one waiting already sends the latest facts, so another is not queued behind it.</summary>
	private bool _introductionQueued;

	private TrayRelay(
		RelayUpstream upstream,
		McpClient tray,
		string? instance,
		ToolSurface surface,
		SessionDirectory directory,
		string session,
		ILoggerFactory loggerFactory)
	{
		_upstream = upstream;
		_tray = tray;
		_instance = instance;
		_surface = surface;
		_served = surface;
		_directory = directory;
		_session = session;
		_logger = loggerFactory.CreateLogger<TrayRelay>();
		Instructions = surface.Instructions;

		_introduction = new ClientIntroduction(
			session,
			directory,
			Environment.GetEnvironmentVariable(ClientIntroduction.LabelVariable),
			ClientProcess.Find,
			_logger);
	}

	/// <summary>
	/// The broker's server instructions, which the relay gives its own client when it connects.
	/// Without them a relayed session would get none at all, since its client never sees the broker's
	/// handshake.
	/// </summary>
	public string? Instructions { get; }

	/// <summary>The collection the relay's server is given, whose change sends the client <c>notifications/tools/list_changed</c>.</summary>
	public ToolListSignal ToolsChanged { get; } = new();

	/// <summary>
	/// Completes when the broker is gone for good: a broker this relay started has exited, and the
	/// session ends with it. A tray never completes it, since a tray is reconnected to.
	/// </summary>
	public Task Ended => _ended.Task;

	/// <summary>
	/// Connects to a tray if one is listening, or returns null so the caller can serve the session
	/// another way: a broker of its own, or for an installed relay the install's broker.
	/// </summary>
	public static async Task<TrayRelay?> TryConnectAsync(
		ServerOptions options,
		SessionDirectory directory,
		ILoggerFactory loggerFactory,
		CancellationToken cancellationToken)
	{
		var logger = loggerFactory.CreateLogger<TrayRelay>();
		var endpoint = new Uri($"http://{options.Host}:{options.Port}/");

		if (!await IsListeningAsync(options, cancellationToken))
		{
			logger.LogInformation("No tray at {Endpoint}; this session is served another way.", endpoint);
			return null;
		}

		var upstream = new TrayUpstream(endpoint, loggerFactory);

		try
		{
			var relay = await ConnectAsync(upstream, directory, loggerFactory, StartupWindow, cancellationToken);

			logger.LogInformation(
				"Relaying to the tray at {Endpoint} as relay {Relay}; its workers are shared.", endpoint, upstream.RelayId);

			return relay;
		}
		catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
		{
			await upstream.DisposeAsync();

			logger.LogInformation(
				"The tray at {Endpoint} did not take this session ({Reason}); it is served another way.", endpoint, exception.Message);

			return null;
		}
	}

	/// <summary>
	/// Connects through <paramref name="upstream"/>, reads what the broker offers, and starts watching
	/// it. The relay owns the upstream once this returns and disposes it; where this throws, the
	/// caller still does.
	/// </summary>
	/// <param name="upstream">The broker to relay to.</param>
	/// <param name="directory">Where the session stands, which every call is sent from.</param>
	/// <param name="loggerFactory">Where the relay logs.</param>
	/// <param name="within">How long the broker has to answer the connection.</param>
	/// <param name="cancellationToken">Ends the connecting.</param>
	public static async Task<TrayRelay> ConnectAsync(
		RelayUpstream upstream,
		SessionDirectory directory,
		ILoggerFactory loggerFactory,
		TimeSpan within,
		CancellationToken cancellationToken)
	{
		var tray = await upstream.ConnectAsync(within, cancellationToken);

		try
		{
			using var reading = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			reading.CancelAfter(ReadBudget);

			var session = CallSession.Mint();
			var hello = await upstream.HelloAsync(tray, reading.Token);
			var tools = await ListAsync(tray, session, reading.Token);

			var relay = new TrayRelay(
				upstream, tray, hello?.Instance, ToolSurface.Of(tools, tray.ServerInstructions), directory, session, loggerFactory);

			relay._retries.Learn(tools);
			directory.Log(relay._logger);
			relay.SayIfAnotherBuild(tray);
			relay.SayIfAnotherProtocol(hello);

			// Not any call's work: it outlives every call, and reconnects on behalf of all of them.
			relay._watching = Detached.Run(relay.WatchAsync);

			return relay;
		}
		catch
		{
			await tray.DisposeAsync();
			throw;
		}
	}

	/// <summary>
	/// Whether a tray is listening, asked without building anything.
	/// <para>
	/// A plain request rather than an MCP handshake, so the decision costs one round trip and needs
	/// no logger. That matters more than it looks: a logger factory built before the host exists
	/// claims a log file of its own, which left every relayed session with two -- one holding the
	/// handshake and one holding everything after it.
	/// </para>
	/// </summary>
	public static async Task<bool> IsListeningAsync(ServerOptions options, CancellationToken cancellationToken)
	{
		try
		{
			using var probe = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
			using var answer = await probe.GetAsync(
				new Uri($"http://{options.Host}:{options.Port}/admin/workspaces"), cancellationToken);

			return answer.IsSuccessStatusCode;
		}
		catch (Exception) when (!cancellationToken.IsCancellationRequested)
		{
			return false;
		}
	}

	/// <summary>Forwards a listing, and keeps it as what the client now holds.</summary>
	public ValueTask<ListToolsResult> ListToolsAsync(CancellationToken cancellationToken) =>
		InvokeAsync(
			async (tray, token) =>
			{
				var tools = await ListAsync(tray, _session, token);

				// The same list the client gets, read once on the way past. It decides whether a call may
				// be re-sent after the connection dies, and it is what the client now holds, which is what
				// a broker met after a restart is compared with.
				_retries.Learn(tools);

				bool heldChanged;
				lock (_servedGate)
				{
					var listed = ToolSurface.Of(tools, _served.Instructions);
					heldChanged = !string.Equals(listed.Fingerprint, _served.Fingerprint, StringComparison.Ordinal);
					_served = listed;
				}

				// What the client holds is part of what the broker is told of it: a client that has just
				// listed the tools a restart changed holds the broker's tools again.
				if (heldChanged) IntroduceAgain();

				return new ListToolsResult { Tools = tools };
			},
			retryable: true,
			cancellationToken);

	/// <summary>
	/// Forwards one call, adding the directory its session stands in at that call and the name it serves under,
	/// and changing nothing else.
	/// <para>
	/// A fact, not a conclusion, and that distinction is the whole of it. This used to resolve the
	/// working directory to a solution and write the answer into the <c>workspace</c> argument, which
	/// went wrong three ways at once. It looked for an argument by name, so
	/// <c>rose_workspace_open</c> -- alone in calling its own <c>path</c> -- had an explicitly named
	/// solution treated as an omission and was refused for an ambiguity it had already settled. It
	/// resolved before reading the arguments, so a call carrying a file path that containment would
	/// have decided was refused too. And it ran for every tool, so <c>rose_debug_launch_uwp</c>, which
	/// takes no workspace and needs no solution, failed with a solution-ambiguity error.
	/// </para>
	/// <para>
	/// Sending the directory instead leaves one ordering, in the broker, over the whole set of
	/// arguments. It cannot pre-empt what the caller said, cannot miss an argument it does not know
	/// the name of, and cannot refuse on behalf of a tool that never asked.
	/// </para>
	/// <para>
	/// The one thing added on the way back is the restart notice, on the first result after a
	/// reconnect. It is claimed only once a result is in hand, so a call that fails on its way here
	/// leaves the line for the next one.
	/// </para>
	/// </summary>
	public async ValueTask<CallToolResult> CallToolAsync(
		CallToolRequestParams request,
		McpServer client,
		CancellationToken cancellationToken)
	{
		var arguments = request.Arguments?.ToDictionary(pair => pair.Key, pair => (object?)pair.Value)
			?? [];

		await using var progress = OrderedProgress.For(client, request.ProgressToken);

		// Read once per call, so a retry is sent from where the call was made.
		var origin = _directory.Current;
		if (_introduction.Stale(origin)) IntroduceAgain();

		var result = await InvokeAsync(
			(tray, token) => CancellableToolCall.InvokeAsync(
				tray, request.Name, arguments, progress, token, origin, session: _session),
			_retries.MayRetry(request.Name),
			cancellationToken);

		if (DebugSessionMemory.Changes(request.Name)) await RememberDebugSessionsAsync(cancellationToken);

		return _notice.Claim() is { } notice ? IgnoredArguments.Noticed(result, [notice.Describe()]) : result;
	}

	/// <summary>
	/// Takes the server one of the client's requests arrived on, which carries the client's name and what it
	/// declared, and tells the broker whom this relay serves the first time there is anyone to name. Called on
	/// every listing and call before it is forwarded; it starts the introduction and returns at once, so no
	/// request waits on it.
	/// </summary>
	public void Introduce(McpServer client)
	{
		if (_introduction.Learn(client)) IntroduceAgain();
	}

	/// <summary>Asks the client its roots again and tells the broker, as the client's <c>roots/list_changed</c> asks.</summary>
	public void RootsChanged()
	{
		_introduction.RootsChanged();
		IntroduceAgain();
	}

	/// <summary>
	/// Starts telling the broker whom this relay serves, after any introduction already under way, unless one
	/// is already waiting -- it will send the latest facts when it starts -- or the client has not yet made a
	/// request, so there is nobody to name, or the relay is ending.
	/// <para>
	/// Not any call's work: it is detached from whichever call or reconnect asked for it, bounded by
	/// <see cref="ReadBudget"/> and by the relay's lifetime, and never throws, so neither a broker from before
	/// the route nor a client that will not say its roots can fail anything the session asked for.
	/// </para>
	/// </summary>
	private void IntroduceAgain()
	{
		if (!_introduction.Known) return;

		lock (_introducingGate)
		{
			if (_introductionQueued || _lifetime.IsCancellationRequested) return;

			_introductionQueued = true;
			var previous = _introducing;
			_introducing = Detached.Run(() => IntroduceAfterAsync(previous));
		}
	}

	private async Task IntroduceAfterAsync(Task previous)
	{
		await previous;

		lock (_introducingGate)
		{
			_introductionQueued = false;
		}

		RelayClient? client = null;
		var delivered = false;

		try
		{
			using var bounded = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
			bounded.CancelAfter(ReadBudget);

			string held;
			string offered;
			lock (_servedGate)
			{
				held = _served.Fingerprint;
				offered = Volatile.Read(ref _surface).Fingerprint;
			}

			client = await _introduction.GatherAsync(held, string.Equals(held, offered, StringComparison.Ordinal), bounded.Token);
			delivered = await _upstream.IntroduceAsync(client, bounded.Token);
		}
		catch (Exception exception)
		{
			_logger.LogDebug(exception, "Could not tell {Upstream} whom this relay serves.", _upstream.Name);
		}

		if (client is null) return;

		if (delivered) _introduction.Delivered(client);
		else _introduction.Undelivered(client);
	}

	/// <summary>
	/// Stops watching, then closes the connection and the upstream. A broker this relay started goes
	/// with its connection, and its workers with it.
	/// <para>
	/// The reconnect gate and the lifetime source are left undisposed on purpose: a call still unwinding
	/// as the host stops may release the one or read the other's token, and neither holds anything to
	/// free while no wait handle has been asked of it and no timer set on it.
	/// </para>
	/// </summary>
	public async ValueTask DisposeAsync()
	{
		await _lifetime.CancelAsync();

		try
		{
			await _watching;
		}
		catch (Exception exception)
		{
			_logger.LogDebug(exception, "The watch ended with an error as the relay closed.");
		}

		// Never faults, and the lifetime it is bounded by is cancelled: an introduction in flight ends now.
		Task introducing;
		lock (_introducingGate)
		{
			introducing = _introducing;
		}

		await introducing;

		await DisposeQuietlyAsync(_tray);
		await _upstream.DisposeAsync();
	}

	/// <summary>The broker's tools, asked for under the relay's session, so the broker counts the listing as this session's rather than an unnamed client's.</summary>
	private static async Task<Tool[]> ListAsync(McpClient tray, string session, CancellationToken cancellationToken)
	{
		var options = new RequestOptions { Meta = new JsonObject { [CallSession.MetaKey] = session } };

		return [.. (await tray.ListToolsAsync(options, cancellationToken)).Select(tool => tool.ProtocolTool)];
	}

	/// <summary>
	/// Logs where the broker is another build than this relay, naming both commits.
	/// <para>
	/// Said, not refused, and only in the log, at information: the relay forwards rather than answers,
	/// so every tool a session sees is the broker's whichever build the relay is. An installed relay is
	/// older than the broker after every deploy that left the relay protocol alone, which is the
	/// ordinary state. What the line buys is the explanation for a session whose relay was started from
	/// some other copy.
	/// </para>
	/// </summary>
	private void SayIfAnotherBuild(McpClient tray)
	{
		var mismatch = BuildIdentity.Mismatch(
			_upstream.Name,
			BuildIdentity.FromHandshake(tray.ServerInfo?.Version),
			BuildIdentity.Of(typeof(TrayRelay).Assembly));

		if (mismatch is not null) _logger.LogInformation("{Mismatch}", mismatch);
	}

	/// <summary>Warns where the broker speaks another relay protocol, which is the one difference a reconnect cannot mend.</summary>
	private void SayIfAnotherProtocol(RelayHello? hello)
	{
		if (hello is null || hello.RelayProtocol == RelayProtocol.Version) return;

		_logger.LogWarning(
			"{Upstream} speaks relay protocol {Theirs} and this relay {Ours}; reconnecting the MCP client starts the relay installed with it.",
			_upstream.Name,
			hello.RelayProtocol,
			RelayProtocol.Version);
	}

	/// <summary>
	/// Reads which debug sessions this session has open, after a call that may have started or ended
	/// one, so a restart can name the ones that ended. Best effort: a reading that fails leaves the
	/// last one standing and never fails the call it follows.
	/// </summary>
	private async Task RememberDebugSessionsAsync(CancellationToken cancellationToken)
	{
		var tray = _tray;
		if (!_surface.Declares(ToolNames.DebugList)) return;

		var reading = _debugSessions.Begin();

		try
		{
			var listing = await CancellableToolCall.InvokeAsync(
				tray, ToolNames.DebugList, NoArguments, progress: null, cancellationToken, _directory.Current, session: _session, relayRead: true);

			_debugSessions.Record(reading, DebugSessionMemory.Read(listing));
		}
		catch (Exception exception)
		{
			_logger.LogDebug(exception, "Could not read which debug sessions are open, so a restart notice may not name them.");
		}
	}

	/// <summary>The connection calls use now, and the reading of it a reconnect may still be doing.</summary>
	private (McpClient Tray, Task Adopted) Published()
	{
		lock (_publishing)
		{
			return (_tray, _adopted);
		}
	}

	/// <summary>
	/// Runs one call against the tray, reconnecting if the connection has died underneath us, and
	/// trying once more only where re-sending is safe.
	/// </summary>
	/// <param name="call">The work to do against the tray.</param>
	/// <param name="retryable">
	/// Whether re-issuing this call can do no harm. A transport failure does not say whether the far
	/// side ran the call: a restarted tray never did, and a broken socket to a living tray may have
	/// applied the rename already. So a write is reported rather than repeated, and the caller is told
	/// what it does not know.
	/// </param>
	/// <param name="cancellationToken">The caller's token, which abandons the call rather than retrying it.</param>
	private async ValueTask<T> InvokeAsync<T>(
		Func<McpClient, CancellationToken, Task<T>> call,
		bool retryable,
		CancellationToken cancellationToken)
	{
		// A reconnect still reading the broker it reached holds calls back until it has, so the line it
		// decides on goes on the first result the new broker gives.
		var (tray, adopted) = Published();
		while (!adopted.IsCompleted)
		{
			await adopted.WaitAsync(cancellationToken);
			(tray, adopted) = Published();
		}

		using var cancelling = cancellationToken.Register(
			() => _logger.LogDebug("The client cancelled this call."));

		try
		{
			return await call(tray, cancellationToken);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			_logger.LogDebug("The call ended because the client cancelled it.");
			throw;
		}
		catch (Exception exception) when (IsTransportFailure(exception) && !cancellationToken.IsCancellationRequested)
		{
			_logger.LogWarning(exception, "{Upstream} stopped answering; reconnecting.", _upstream.Name);

			// Reconnected either way, so the next call does not pay for this one's failure.
			var reconnected = await ReconnectAsync(tray, ReconnectWindow, cancellationToken);

			// One retry, not a loop: a second transport failure means the tray is genuinely unreachable
			// rather than merely restarted, and retrying past that turns a clear failure into a hang. The
			// retried call finds a tray with nothing loaded, so it pays the solution load again, which is
			// correct and is why the failure message elsewhere promises a slow call rather than a fast one.
			if (retryable) return await call(reconnected, cancellationToken);

			throw new McpException(
				"The connection to the tray dropped part-way through this call, which is not one that can "
					+ "be re-sent: the tray may have applied it before the connection went. The connection is "
					+ "back, so read the workspace and call again if it did not.",
				exception);
		}
	}

	/// <summary>
	/// Replaces the dead connection, unless another call got there first. Concurrent calls all fail
	/// at once when the tray goes down, and each of them reconnecting would leave one session
	/// holding several sockets to a tray that has only just come back.
	/// <para>
	/// The watch and the calls share it, so whichever notices first reconnects and the rest find the
	/// new connection waiting. What the new broker offers is compared inside it, so one restart is one
	/// comparison and at most one <c>list_changed</c>, and a call retrying after it finds the restart
	/// notice already waiting for its result. <paramref name="within"/> counts the wait for the gate
	/// too, so a call queued behind a watch that is still failing to reach the tray gets one more
	/// attempt rather than a second window of its own.
	/// </para>
	/// </summary>
	/// <param name="stale">The connection found wanting; one already replaced is not replaced again.</param>
	/// <param name="within">How long reaching the broker may take, the wait for the gate included.</param>
	/// <param name="cancellationToken">The caller's token.</param>
	/// <param name="watchBeganAt">
	/// For a watch that reached another broker, how many adoptions had finished when it began; an
	/// adoption finishing since means the broker it reached is the one adopted.
	/// </param>
	private async Task<McpClient> ReconnectAsync(McpClient stale, TimeSpan within, CancellationToken cancellationToken, int? watchBeganAt = null)
	{
		var asked = Stopwatch.GetTimestamp();
		await _reconnecting.WaitAsync(cancellationToken);

		try
		{
			if (!ReferenceEquals(_tray, stale)) return _tray;

			// The watch reads the connection and the instance without the gate, so it can pair a connection
			// still being adopted with the instance before it, and find "another" broker that is the one
			// being adopted. An adoption finishing since the watch began is what says so: the instance
			// cannot, since an adopt whose hello went unanswered leaves none to compare.
			var adoptedSinceTheWatchBegan = watchBeganAt is { } began && began != Volatile.Read(ref _adoptions);
			if (adoptedSinceTheWatchBegan) return _tray;

			await DisposeQuietlyAsync(stale);

			if (!_upstream.Reconnects)
			{
				_ended.TrySetResult();

				throw new McpException(
					$"{_upstream.Name} has stopped, and this session cannot start another while a deploy may be "
						+ "replacing its files. Reconnect the MCP client (/mcp) to start a session on the build now installed.");
			}

			var left = within - Stopwatch.GetElapsedTime(asked);

			McpClient fresh;

			try
			{
				fresh = await _upstream.ConnectAsync(left > TimeSpan.Zero ? left : TimeSpan.Zero, cancellationToken);
			}
			catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
			{
				throw new McpException(
					$"{_upstream.Name} is not answering, so this session has nowhere to run the call. It restarts "
						+ "during a deploy, so trying again in a moment usually works, and the call after a restart is "
						+ "slow because the solution loads again.",
					exception);
			}

			// Calls are held from the moment the connection is published until the adopt is over, so none is
			// answered by the new broker before the relay knows what to tell the client about it.
			var adopting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			lock (_publishing)
			{
				_adopted = adopting.Task;
				_tray = fresh;
			}

			try
			{
				_logger.LogInformation("Reconnected to {Upstream}.", _upstream.Name);

				// A reconnect is usually a deploy, which is exactly when the tray becomes another build.
				SayIfAnotherBuild(fresh);

				// Not the call's work, though a call may have found the broker gone: what it reads serves
				// every call after this one.
				await Detached.Run(() => AdoptAsync(fresh));
			}
			finally
			{
				// Counted once the adopt is over, never when the connection is published: a watch that began
				// in between paired this connection with the instance before it.
				Interlocked.Increment(ref _adoptions);
				adopting.TrySetResult();

				// A broker met by a reconnect is usually a new one, which knows nothing of this session.
				IntroduceAgain();
			}

			CancelQuietly(Volatile.Read(ref _watch));

			return fresh;
		}
		finally
		{
			_reconnecting.Release();
		}
	}

	/// <summary>
	/// Reads what a newly connected broker offers and decides what the client is told: one
	/// <c>list_changed</c> where its tools or instructions differ from what the client holds, nothing
	/// where they match, and a line on the next result wherever anything happened at all.
	/// </summary>
	private async Task AdoptAsync(McpClient fresh)
	{
		using var reading = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
		reading.CancelAfter(ReadBudget);

		var hello = await _upstream.HelloAsync(fresh, reading.Token);

		ToolSurface? surface = null;

		try
		{
			var tools = await ListAsync(fresh, _session, reading.Token);

			_retries.Learn(tools);
			surface = ToolSurface.Of(tools, fresh.ServerInstructions);
		}
		catch (Exception exception) when (!_lifetime.IsCancellationRequested)
		{
			_logger.LogWarning(exception, "Could not read the tools of {Upstream}; the client is asked to list them again.", _upstream.Name);
		}

		ToolSurfaceChange? change;

		lock (_servedGate)
		{
			change = surface is null ? null : _served.ChangesTo(surface);

			// The client cannot be given new instructions short of reconnecting, so once it has been told
			// they changed they count as served; otherwise every later reconnect would say so again.
			if (surface is not null && change is { InstructionsChanged: true }) _served = _served.WithInstructions(surface.Instructions);
		}

		var restarted = hello is null || _instance is null || !string.Equals(hello.Instance, _instance, StringComparison.Ordinal);
		var ended = _debugSessions.Take();
		int? otherProtocol = hello is not null && hello.RelayProtocol != RelayProtocol.Version ? hello.RelayProtocol : null;
		var refresh = change is not { IsEmpty: true };

		var worthSaying = restarted || ended.Count > 0 || refresh || otherProtocol is not null;
		if (worthSaying)
		{
			_notice.Add(new RestartNotice
			{
				Build = BuildIdentity.FromHandshake(fresh.ServerInfo?.Version),
				Restarted = restarted,
				EndedSessions = ended,
				Tools = change,
				BrokerRelayProtocol = otherProtocol,
			});
		}

		_instance = hello?.Instance;
		if (surface is not null) _surface = surface;

		SayIfAnotherProtocol(hello);

		if (!refresh) return;

		_logger.LogInformation("{Upstream} offers other tools than the client holds; telling it to list them again.", _upstream.Name);

		try
		{
			ToolsChanged.Raise();
		}
		catch (Exception exception)
		{
			_logger.LogDebug(exception, "Could not tell the client its tool list changed.");
		}
	}

	/// <summary>
	/// Watches the broker for as long as the relay lives, and reconnects when it goes.
	/// <para>
	/// A watch that closed is a reason to look, not proof: the broker is asked before anything is
	/// replaced, because reconnecting to a broker that is still there opens a new connection, and the
	/// debug sessions this session started belong to the old one. A broker that is really gone is
	/// reconnected to until it is back -- a tray mid-deploy is down for as long as the copy takes --
	/// unless it was one this relay started, which ends the relay instead. A watch that reached another
	/// broker instance is not asked about: the old connection reaches that new broker too, which answers
	/// it, so asking would keep the relay on it.
	/// </para>
	/// </summary>
	private async Task WatchAsync()
	{
		var token = _lifetime.Token;

		while (!token.IsCancellationRequested)
		{
			// Read before the connection, so a connection published by a reconnect still adopting it is
			// paired with the count from before that adopt finished.
			var began = Volatile.Read(ref _adoptions);
			var watched = _tray;
			var ended = WatchEnd.Closed;

			using (var scope = CancellationTokenSource.CreateLinkedTokenSource(token))
			{
				// A full fence, so the read of the connection below cannot be ordered ahead of this write and
				// miss a reconnect that cancelled the scope before it was published.
				Interlocked.Exchange(ref _watch, scope);
				if (!ReferenceEquals(watched, _tray)) continue;

				try
				{
					ended = await _upstream.WatchAsync(watched, _instance, scope.Token);
				}
				catch (OperationCanceledException) when (token.IsCancellationRequested)
				{
					return;
				}
				catch (Exception exception)
				{
					_logger.LogDebug(exception, "The watch on {Upstream} ended.", _upstream.Name);
				}
			}

			if (token.IsCancellationRequested) return;
			if (!ReferenceEquals(watched, _tray)) continue;

			if (ended.AnotherInstance is not null)
			{
				_logger.LogWarning("{Upstream} is another broker than this relay is connected to; reconnecting.", _upstream.Name);
				await ReconnectUntilBackAsync(watched, began, token);

				continue;
			}

			if (await AnswersAsync(watched, token))
			{
				await PauseAsync(token);

				// The same broker, which may have let this session's row go while the watch was down; saying
				// whom the relay serves again costs one request and puts it back as it was.
				IntroduceAgain();
				continue;
			}

			if (!_upstream.Reconnects)
			{
				_logger.LogWarning("{Upstream} has stopped; this session ends with it.", _upstream.Name);
				_ended.TrySetResult();

				return;
			}

			_logger.LogWarning("{Upstream} has gone; reconnecting.", _upstream.Name);
			await ReconnectUntilBackAsync(watched, watchBeganAt: null, token);
		}
	}

	/// <summary>Reconnects until a broker answers or the relay ends, pausing between attempts.</summary>
	/// <param name="stale">The connection the watch found wanting.</param>
	/// <param name="watchBeganAt">For a watch that reached another broker, the adoptions it began at.</param>
	/// <param name="token">The relay's lifetime.</param>
	private async Task ReconnectUntilBackAsync(McpClient stale, int? watchBeganAt, CancellationToken token)
	{
		while (!token.IsCancellationRequested)
		{
			try
			{
				await ReconnectAsync(stale, ReconnectWindow, token, watchBeganAt);
				return;
			}
			catch (OperationCanceledException) when (token.IsCancellationRequested)
			{
				return;
			}
			catch (Exception exception)
			{
				_logger.LogDebug(exception, "{Upstream} is not back yet.", _upstream.Name);
			}

			if (!await PauseAsync(token)) return;
		}
	}

	/// <summary>
	/// Whether the broker behind <paramref name="client"/> still answers. Any answer counts: on the
	/// 2026-07-28 revision there is no <c>ping</c>, and a live broker refuses it with a protocol
	/// error, which proves it is there as well as a reply would. Only a failure to reach it at all
	/// says it has gone.
	/// </summary>
	private static async Task<bool> AnswersAsync(McpClient client, CancellationToken token)
	{
		using var bounded = CancellationTokenSource.CreateLinkedTokenSource(token);
		bounded.CancelAfter(PingBudget);

		try
		{
			await client.PingAsync(cancellationToken: bounded.Token);
			return true;
		}
		catch (McpProtocolException)
		{
			return true;
		}
		catch (Exception)
		{
			return false;
		}
	}

	/// <summary>Waits <see cref="RetryPause"/>, or returns false at once when the relay is ending.</summary>
	private static async Task<bool> PauseAsync(CancellationToken token)
	{
		try
		{
			await Task.Delay(RetryPause, token);
			return true;
		}
		catch (OperationCanceledException)
		{
			return false;
		}
	}

	/// <summary>Cancels a watch's scope, which may already have been disposed by the watch finishing.</summary>
	private static void CancelQuietly(CancellationTokenSource? scope)
	{
		try
		{
			scope?.Cancel();
		}
		catch (ObjectDisposedException)
		{
			// The watch it scoped has already ended, which is what cancelling it was for.
		}
	}

	private async Task DisposeQuietlyAsync(McpClient client)
	{
		try
		{
			await client.DisposeAsync();
		}
		catch (Exception exception)
		{
			_logger.LogDebug(exception, "Disposing the dead tray connection failed, which is expected.");
		}
	}

	/// <summary>
	/// The connection died, as opposed to the call failing. Mirrors what the broker treats as a dead
	/// worker, plus the http failures a socket to a stopped tray produces.
	/// <para>
	/// A cancellation counts, and it is the one that was missing. The caller's own cancellation is
	/// caught before this is ever consulted, so an <see cref="OperationCanceledException"/> arriving
	/// here was raised by the transport rather than asked for -- which is exactly what a request on a
	/// client whose session has been disposed throws, instantly and as a
	/// <c>TaskCanceledException</c> out of <c>HttpClient</c>.
	/// </para>
	/// <para>
	/// Leaving it out is what made the second failure after a tray restart worse than the first. The
	/// first call fails on the socket, reconnects, cannot, and reports why; the dead client stays in
	/// the field, so every call after it fails this way instead -- unrecognised, so no reconnect, no
	/// message, and a bare shrug for a caller who has just been told something useful once.
	/// </para>
	/// </summary>
	private static bool IsTransportFailure(Exception exception) => exception
		is ClientTransportClosedException
		or HttpRequestException
		or IOException
		or ObjectDisposedException
		or OperationCanceledException
		or InvalidOperationException { Source: "ModelContextProtocol.Core" };

	/// <summary>
	/// Relays progress in the order it arrived.
	/// <para>
	/// Reporting each notification as it lands without waiting for it lets them overtake each other,
	/// which was observed: a four-project status arrived 4/4, 2/4, 1/4. A percentage that only ever
	/// rises is the whole reason a bar is worth looking at, so notifications are queued and sent by
	/// one pump that awaits each in turn.
	/// </para>
	/// </summary>
	private sealed class OrderedProgress : IProgress<ProgressNotificationValue>, IAsyncDisposable
	{
		private readonly Channel<ProgressNotificationValue> _queue =
			Channel.CreateUnbounded<ProgressNotificationValue>(new UnboundedChannelOptions { SingleReader = true });

		private readonly Task _pump;

		private OrderedProgress(McpServer client, ProgressToken token) => _pump = PumpAsync(client, token);

		/// <summary>Null when the caller did not ask for progress, so nothing is queued or sent.</summary>
		public static OrderedProgress? For(McpServer client, ProgressToken? token) =>
			token is { } asked ? new OrderedProgress(client, asked) : null;

		public void Report(ProgressNotificationValue value) => _queue.Writer.TryWrite(value);

		public async ValueTask DisposeAsync()
		{
			_queue.Writer.TryComplete();
			await _pump;
		}

		private async Task PumpAsync(McpServer client, ProgressToken token)
		{
			await foreach (var value in _queue.Reader.ReadAllAsync())
			{
				try
				{
					await client.NotifyProgressAsync(token, value);
				}
				catch (Exception)
				{
					// A client that has stopped listening must not fail the call it asked for.
				}
			}
		}
	}
}
