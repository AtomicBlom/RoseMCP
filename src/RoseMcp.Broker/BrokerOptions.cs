using RoseMcp.Contracts;

namespace RoseMcp.Broker;

/// <summary>Where to find the worker executable, and how workers are configured.</summary>
public sealed class BrokerOptions
{
	/// <summary>
	/// Explicit path to the worker executable. When unset it is taken from the <c>ROSEMCP_WORKER</c>
	/// environment variable, then discovered next to the broker, and failing that in the sibling project
	/// output so the repository works without being published first.
	/// </summary>
	public string? WorkerPath { get; set; }

	/// <summary>Passed through to every worker.</summary>
	public bool NoRestore { get; set; }
	/// <summary>
	/// Where to look for a solution when nothing else in the call resolved one -- the last step of
	/// <see cref="WorkspaceManager.WorkspaceFor"/>, after the workspace argument, the paths the call
	/// carries and the calling session's directory. What is already open is deliberately not part of that
	/// decision. Defaults to the process working directory, which for an MCP server launched by an editor
	/// is the project root, and is what makes every tool work with no setup call first.
	/// </summary>
	public string DefaultWorkspaceRoot { get; set; } = Environment.CurrentDirectory;

	/// <summary>
	/// Whether <see cref="DefaultWorkspaceRoot"/> is where the caller stands when a call does not say:
	/// true for a stdio broker, whose client chose its working directory, and false for an http one,
	/// whose own directory is the tray's or the server's and holds none of the caller's files. A result's
	/// paths, a read's and a write's, are made relative only to a directory known to be the caller's.
	/// <para>
	/// False unless the host that knows says otherwise, because the two mistakes cost different amounts.
	/// A stdio host that forgets it answers with absolute paths, which are longer and still right; an
	/// http host that inherited true would hand back paths relative to the tray's directory, which round-
	/// trip through Rose and name a different file, or none, in the caller's own file tools.
	/// </para>
	/// </summary>
	public bool DefaultRootIsTheCaller { get; set; }

	/// <summary>
	/// Reads where the caller stands now, for a host whose one caller can move while the broker runs: a stdio broker,
	/// whose client's session moves into a worktree it enters, or to a folder it is switched to, after starting the
	/// broker somewhere else. Asked once for each call that carries no directory of its own, and that call is measured
	/// from the answer, as a relayed call is from the directory its relay sends (<see cref="CallOrigin"/>); null, or
	/// an answer of null, leaves the call to <see cref="DefaultWorkspaceRoot"/>.
	/// <para>
	/// A reader rather than a value, because the directory that matters is the one at the call: a broker that read it
	/// once, when it started, answers every call after the session moves from a checkout the session has left.
	/// </para>
	/// </summary>
	public Func<string?>? CallerDirectory { get; set; }

	/// <summary>
	/// Whether this broker has exactly one client for its whole life: true for a stdio broker, false for the
	/// tray and an http server, whichever sessions reach them.
	/// <para>
	/// It decides what a call carrying no session id means. Over stdio that is the one client, so whatever
	/// it acknowledges is its own. Over http a call with no session id is any client at all -- the transport
	/// serves each request without a session -- and an acknowledgement taken from one would silence a reason
	/// for every agent on the machine, so it is refused rather than shared. False unless the host that knows
	/// says otherwise, because refusing costs an agent a line it could not stop hearing, and sharing costs
	/// every other agent a reason it never heard.
	/// </para>
	/// </summary>
	public bool ServesOneClient { get; set; }

	/// <summary>
	/// Where local application data is, for the per-machine record of accepted reasons beside
	/// <c>settings.json</c>; null for this user's own. A test sets it so it never writes the record a person
	/// relies on.
	/// </summary>
	public string? LocalAppData { get; set; }

	/// <summary>
	/// How long a change to the record of accepted reasons waits for another process to let go of it before it is
	/// given up and said to have failed. A test shortens it, so a file it holds on purpose costs it no time.
	/// </summary>
	public TimeSpan HealthRecordWait { get; set; } = Settings.WorkspaceHealthFile.DefaultWait;

	/// <summary>
	/// Where the activity record is kept, or null for its own place: the directory
	/// <see cref="ActivityRecord.RootVariable"/> names, else <c>Activity</c> under the logs, which
	/// <c>ROSEMCP_LOG_ROOT</c> moves for a test run. A test sets it so it never writes the record a person reads.
	/// </summary>
	public string? ActivityDirectory { get; set; }

	/// <summary>
	/// How long the activity record keeps an entry. Asked each time the record prunes rather than once, so a person
	/// changing the setting is heeded by a broker already running; the machine's settings file by default, and
	/// replaced by a test that must not depend on what the machine it runs on has chosen.
	/// </summary>
	public Func<TimeSpan> ActivityRetention { get; set; } =
		() => TimeSpan.FromDays(Settings.RoseSettingsFile.Read().ActivityRetentionDays);

	/// <summary>
	/// Opens one of the activity record's files for writing, created new or opened to append. A file on disk, shared
	/// for reading and deleting, everywhere but a test, which replaces it to make a write fail or stall the way a full
	/// or slow disk does, which no folder can be made to do on demand.
	/// </summary>
	public Func<string, FileMode, Stream> OpenActivityFile { get; set; } =
		(path, mode) => new FileStream(path, mode, FileAccess.Write, FileShare.Read | FileShare.Delete);

	/// <summary>
	/// How long a freshly started worker has to complete its MCP handshake.
	/// <para>
	/// Set explicitly because the SDK's own default is 60 seconds, and a worker begins loading its
	/// solution the moment the process starts -- deliberately, so the design-time build overlaps the
	/// handshake, but it means the two compete for the machine. With several workers doing that at
	/// once, a cold one loses 60 seconds and the call fails rather than waits, reporting a timeout
	/// that names the SDK and says nothing about load. Slow is the honest answer there; failing is
	/// not, because nothing is wrong.
	/// </para>
	/// <para>
	/// Long rather than unbounded. A worker whose process died takes its transport with it and fails
	/// immediately, so this only governs one that is alive and silent, and that should be noticed
	/// rather than waited on forever.
	/// </para>
	/// </summary>
	public TimeSpan WorkerHandshakeTimeout { get; set; } = TimeSpan.FromMinutes(3);

	/// <summary>
	/// What a long-lived broker -- the tray, or the server over http -- sets
	/// <see cref="IdleEvictionAfter"/> to. Long enough that a session stepping away for a meeting comes
	/// back to a warm solution, short enough that several sessions ended over a day do not leave a
	/// gigabyte or more each behind them.
	/// </summary>
	public static readonly TimeSpan LongLivedIdleEviction = TimeSpan.FromMinutes(30);

	/// <summary>
	/// How long a worker may go unused before it is stopped to free its memory, or null to keep every
	/// worker until the broker goes.
	/// <para>
	/// Null by default, because a broker serving one client over stdio ends its workers when that client
	/// ends, which is already the bound. A broker that outlives its clients sets it: there, a warm worker
	/// per solution is the design, and nothing else stops a machine collecting one per solution any
	/// session ever opened. Only tool calls routed to a worker count as use; listing, status and opening
	/// a workspace that is already open do not, so watching one does not keep it warm.
	/// </para>
	/// <para>
	/// Also how long a stopped worker's row stays visible, so a person can see that it was evicted, and
	/// why, before it goes.
	/// </para>
	/// </summary>
	public TimeSpan? IdleEvictionAfter { get; set; }

	/// <summary>
	/// How long a worker's solution file may be missing before the worker is stopped, when eviction is
	/// on. Not immediately, because a branch switch removes and restores a solution file within seconds
	/// and the worker rides that out on its last good snapshot; minutes, because a removed worktree is
	/// not coming back and its worker is memory nobody can use.
	/// </summary>
	public TimeSpan SolutionGoneGrace { get; set; } = TimeSpan.FromMinutes(2);

	/// <summary>
	/// How often the sweep looks: for workers to evict, when eviction is on, and for workers holding a
	/// rebuilt analyzer to reload, which can be asked for in every host. A minute is far finer than limits
	/// counted in minutes need, and costs a file-existence check per worker.
	/// </summary>
	public TimeSpan EvictionSweepInterval { get; set; } = TimeSpan.FromMinutes(1);

	/// <summary>
	/// How long a worker whose reads found a rebuilt analyzer goes unused before it is replaced, where
	/// <see cref="ReloadsRebuiltAnalyzersWhenIdle"/> says to. A minute: long enough that an agent between two
	/// calls of one task is not made to wait for a design-time build, short enough that the workspace has the
	/// new build by the time somebody comes back to it.
	/// </summary>
	public TimeSpan RebuiltAnalyzerReloadAfter { get; set; } = TimeSpan.FromMinutes(1);

	/// <summary>
	/// Whether a worker holding a rebuilt analyzer is replaced once it has gone unused for
	/// <see cref="RebuiltAnalyzerReloadAfter"/>. Asked at the moment of deciding rather than once, so a person
	/// changing the setting is heeded by a broker already running; the machine's settings file by default,
	/// read only when some worker holds a rebuilt analyzer, and replaced by a test that must not depend on
	/// what the machine it runs on has chosen.
	/// </summary>
	public Func<bool> ReloadsRebuiltAnalyzersWhenIdle { get; set; } =
		() => Settings.RoseSettingsFile.Read().ReloadRebuiltAnalyzersWhenIdle;

	/// <summary>
	/// How long a live-app session whose host has stopped answering stays listed, as ended, before the
	/// session manager drops it. On in every host, stdio included: a dead host has nothing left to read
	/// and is otherwise polled every second for the life of the broker. Long enough that a person
	/// glancing at the tray, an inspector and an agent's next <c>rose_debug_list</c> all see the session
	/// ended and why, rather than finding it simply gone.
	/// </summary>
	public TimeSpan EndedSessionGrace { get; set; } = TimeSpan.FromSeconds(30);

	/// <summary>
	/// Which packaged app a running process is, by its id: what lets the session manager see that an app attached to
	/// by its process is the one a package launch names, since a process has one debugger. Read from the process's
	/// package identity everywhere but a test, which says what its pretend processes run as.
	/// </summary>
	public Func<int, string?> AppUserModelIdOf { get; set; } = PackagedProcess.AppUserModelIdOf;

	/// <summary>
	/// The .NET apps a process frames when it is <c>ApplicationFrameHost</c>, or null when it is not: what lets an attach
	/// that names the frame host reach the app inside it. Read from the desktop everywhere but a test, which says what its
	/// pretend frame host frames.
	/// </summary>
	public Func<int, IReadOnlyList<FramedApp>?> FramedAppsOf { get; set; } = FrameHost.AppsFramedBy;

	/// <summary>
	/// Starts the transport to the live-app host a session talks to, in place of the host process for the target's
	/// architecture; null starts that process. Set only by a test that stands a host of its own in for the real one,
	/// so the session manager's rules can be driven where no debugger can run.
	/// </summary>
	public Func<LiveAppTarget, ModelContextProtocol.Client.IClientTransport>? LiveAppHost { get; set; }

	/// <summary>
	/// Whether a session loads the XAML provider into its target as soon as it is attached, so the in-app toolbar is there
	/// for a person without an agent having asked a XAML question first. On everywhere but a test that has to make the
	/// session's first load itself: the session's own load runs in the background, and when its bound expires the provider
	/// can still arrive and be connected before the test asks -- so the test's request finds it resident and never loads
	/// the provider whose wait it is measuring.
	/// </summary>
	public bool AttachesUiTooling { get; set; } = true;

	/// <summary>
	/// The clock idle eviction reads: when a worker started, was last used and stopped, when the sweep
	/// ticks and what it takes "now" to be -- and when the session manager found a live-app host gone
	/// and how long ago that was. The system clock everywhere but a test, which replaces it to
	/// put a sweep at a moment it chooses -- far past the idle limit, inside the instant a hold covers --
	/// rather than waiting for real time to land there, which it practically never does.
	/// </summary>
	public TimeProvider TimeProvider { get; set; } = TimeProvider.System;
}
