using System.Threading.Channels;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.Extensions.Logging;

using RoseMcp.Logging;

namespace RoseMcp.Worker;

/// <summary>
/// The consistency core: one solution, one writer, and a guarantee that no read is ever served from a
/// snapshot older than disk.
/// <para>
/// Every operation is queued onto a single-consumer channel, so mutations are strictly ordered. Reads
/// queue a barrier that drains everything ahead of it, reconciles the snapshot with disk, and returns
/// an immutable <see cref="WorkspaceSnapshot"/>. The expensive part of a read -- compiling, running
/// analyzers, finding references -- then happens off the writer against that snapshot, so concurrent
/// reads still parallelise. Roslyn's immutability is what makes both halves of that safe.
/// </para>
/// <para>
/// The MSBuildWorkspace is used only as a loader. Its solution is taken once, at construction and again
/// at each reload, and the session owns the authoritative <see cref="Solution"/> from then on, because
/// the only public way to push changes back into a Workspace is TryApplyChanges, which writes to disk --
/// the opposite of what absorbing an external edit means.
/// </para>
/// </summary>
public sealed class WorkspaceSession : IAsyncDisposable
{
	private readonly Channel<WorkItem> _queue = Channel.CreateUnbounded<WorkItem>(
		new UnboundedChannelOptions { SingleReader = true });

	private readonly DiskSynchronizer _synchronizer = new();

	/// <summary>
	/// The analyzer assemblies rebuilt on disk since this process loaded them. Checked by the barrier and never
	/// a reason to reload in place, which would load the same copies again.
	/// </summary>
	private readonly RebuiltAnalyzers _rebuiltAnalyzers;

	/// <summary>
	/// Paths written by the mutation in flight, and the gate over them. Collected here rather than
	/// returned by the mutation because the callback is handed to the services by the tool layer, so
	/// this is the one place every write passes through.
	/// </summary>
	private readonly List<string> _selfWritten = [];

	private readonly Lock _selfWriteGate = new();

	private readonly SolutionWatcher _watcher;
	private readonly CancellationTokenSource _shutdown = new();
	private readonly SolutionLoader _loader;
	private readonly WorkerOptions _options;
	private readonly ILogger<WorkspaceSession> _logger;

	/// <summary>Where a reload announces itself, since every waiting caller is waiting on it.</summary>
	private readonly SharedWorkProgress? _sharedWork;
	private readonly Task _pump;

	private MSBuildWorkspace _workspace;
	private Solution _current;
	private long _revision;
	private DateTime? _missingSince;
	private int _disposed;

	private WorkspaceSession(
		LoadResult load,
		SolutionLoader loader,
		WorkerOptions options,
		ILogger<WorkspaceSession> logger,
		ILogger<SolutionWatcher> watcherLogger,
		SharedWorkProgress? sharedWork)
	{
		_workspace = load.Workspace;
		_current = load.Solution;
		Build = load.Build;
		Load = LoadOutcome.From(load);
		_loader = loader;
		_options = options;
		_logger = logger;
		_sharedWork = sharedWork;
		_revision = 1;

		_watcher = new SolutionWatcher(options.SolutionPath, watcherLogger);

		_synchronizer.Reset(_current, options.SolutionPath, load.Inputs);
		_rebuiltAnalyzers = new RebuiltAnalyzers(loader.AnalyzerLoader.CopiedStamp, AppContext.BaseDirectory);
		_rebuiltAnalyzers.Track(_current);
		_pump = Task.Run(PumpAsync);
	}

	/// <summary>
	/// True once the solution has gone for good. The worker is finished at that point; every
	/// further call fails fast rather than pretending to serve a solution that is not there.
	/// </summary>
	public bool Unloaded { get; private set; }

	/// <summary>The revision as of the last completed operation.</summary>
	public long Revision => Interlocked.Read(ref _revision);

	/// <summary>The MSBuild properties the current solution was loaded under.</summary>
	public BuildProperties Build { get; private set; }

	/// <summary>
	/// What the load that produced the current solution cost and how it went. Replaced on reload, so
	/// status describes the load it is actually looking at rather than the first one of the process.
	/// </summary>
	public LoadOutcome Load { get; private set; }

	/// <summary>
	/// The analyzer assemblies the last read found rebuilt since this process loaded them, by full path. Read
	/// without queueing, so the worker can say what its reads have found without waiting behind one.
	/// </summary>
	public IReadOnlyList<string> RebuiltAnalyzerPaths => _rebuiltAnalyzers.Current;

	public static WorkspaceSession Create(
		LoadResult load,
		SolutionLoader loader,
		WorkerOptions options,
		ILogger<WorkspaceSession> logger,
		ILogger<SolutionWatcher> watcherLogger,
		SharedWorkProgress? sharedWork = null) => new(load, loader, options, logger, watcherLogger, sharedWork);

	/// <summary>
	/// Tells the watcher a write is about to be ours, so it is absorbed silently instead of
	/// bouncing back on the next barrier as an external edit, and remembers the path so the
	/// tracking table can be restamped once the write has landed.
	/// </summary>
	public void NoteSelfWrite(string path)
	{
		_watcher.NoteSelfWrite(path);

		lock (_selfWriteGate)
		{
			_selfWritten.Add(path);
		}
	}

	/// <summary>
	/// Drains pending mutations, reconciles with disk, and returns the resulting snapshot. This is
	/// the only way to obtain a solution to read from.
	/// </summary>
	public Task<WorkspaceSnapshot> ReadAsync(CancellationToken cancellationToken) =>
		EnqueueAsync(ReconcileAsync, cancellationToken);

	/// <summary>
	/// Runs <paramref name="mutation"/> on the writer against a freshly reconciled snapshot. The
	/// new solution it returns becomes authoritative and the revision advances.
	/// </summary>
	public Task<T> MutateAsync<T>(
		Func<WorkspaceSnapshot, CancellationToken, Task<MutationResult<T>>> mutation,
		CancellationToken cancellationToken)
	{
		return EnqueueAsync(async token =>
		{
			var snapshot = await ReconcileAsync(token);
			var result = await mutation(snapshot, token);
			var written = TakeSelfWrites();

			if (result.Solution is not null)
			{
				_current = result.Solution;
				Interlocked.Increment(ref _revision);

				// A mutation is the only thing that can add a document, and an untracked document is
				// one whose later edits nobody would notice.
				_synchronizer.TrackNew(_current);

				// The snapshot and disk now say the same thing, so the stamps have to as well.
				// Skipped where no solution was adopted: disk moved and the snapshot did not, and
				// only the sweep can be trusted to reconcile that.
				_synchronizer.AcceptSelfWrites(written);
			}

			return result.Value;
		}, cancellationToken);
	}

	/// <summary>
	/// Takes the paths the mutation just wrote and clears the list. Drained whether or not the
	/// snapshot was adopted, so a dry run or a failure cannot leave paths behind for the next
	/// mutation to restamp on its behalf.
	/// </summary>
	private List<string> TakeSelfWrites()
	{
		lock (_selfWriteGate)
		{
			if (_selfWritten.Count == 0) return [];

			var written = new List<string>(_selfWritten);
			_selfWritten.Clear();

			return written;
		}
	}

	/// <summary>
	/// Brings the snapshot back in line with disk. Always runs on the writer.
	/// <para>
	/// A text-level sweep handles ordinary edits. A structural change -- a project file, a props
	/// file, or the solution itself -- cannot be patched into an existing snapshot at all, so the
	/// solution is reopened instead. Doing that here, inside the barrier, is what stops a caller
	/// from ever seeing a snapshot that predates a branch switch.
	/// </para>
	/// <para>
	/// What decides between the two is what changed, never how it came to change. A branch switch, a
	/// watcher that lost events and a burst of generated files are all read the same way, because the
	/// sweep, the walk and the build-file probes find every change without trusting the event stream, and a
	/// reload is paid only when one of them finds an evaluation input moved.
	/// </para>
	/// </summary>
	private async Task<WorkspaceSnapshot> ReconcileAsync(CancellationToken cancellationToken)
	{
		var notices = new List<string>();
		var report = _watcher.Drain();

		// Never reconcile mid-checkout. Half the tree is the old branch and half is the new, and ingesting that
		// produces a snapshot that never existed in any commit. What git wrote while this waited is drained
		// afterwards and kept with what was already heard, then read like any other change: that git was busy
		// is not a reason to reload.
		if (report.HasFlag(WatchSignal.GitOperationInFlight))
		{
			await WaitForGitAsync(cancellationToken);
			report = report.Then(_watcher.Drain());
		}

		var signal = report.Signal;

		if (signal.HasFlag(WatchSignal.SolutionMissing))
		{
			var stale = HandleMissingSolution(notices);
			if (stale)
			{
				return new WorkspaceSnapshot
				{
					Solution = _current,
					Revision = Revision,
					Sources = _synchronizer.Sources,
					RestoreFailed = Load.Restore?.FailedPaths ?? [],
					AssetsFiles = Load.AssetsFiles,
					Stale = true,
					Notices = notices,
				};
			}

			signal |= WatchSignal.FullResyncRequired;
		}
		else
		{
			_missingSince = null;
		}

		var sync = await _synchronizer.SyncAsync(_current, cancellationToken);

		// Files that appeared rather than changed. The sweep cannot find these -- it stats what it
		// already knows -- and until they are absorbed the workspace answers questions about a
		// solution that does not contain them, which is not an error but a confident wrong answer.
		var appeared = await _synchronizer.AbsorbNewAsync(sync.Solution, report.BuildFilesAppeared, cancellationToken);

		// Only ever true when a project could not be evaluated: every other project's imports are tracked, and
		// the sweep has already stated each of them.
		var untrackedImport = _synchronizer.UntrackedImportChanged(report.BuildFilesChanged);

		// Lost events lose nothing the sweep, the walk and the probes do not find again, except the one thing
		// the watcher's own list answers -- which, like the line above, only matters for an unevaluated project.
		var eventsLost = signal.HasFlag(WatchSignal.EventsLost) && _synchronizer.AnyProjectUnevaluated;

		// A full resync is asked for when the solution file comes back after going missing: the snapshot served
		// stale in the meantime describes nothing about the file that returned.
		var mustReload = sync.StructuralChange
			|| appeared.StructuralChange
			|| untrackedImport
			|| eventsLost
			|| signal.HasFlag(WatchSignal.FullResyncRequired);

		if (mustReload)
		{
			notices.Add((sync.StructuralChange, appeared.StructuralChange, untrackedImport, eventsLost) switch
			{
				(true, _, _, _) => "Project or solution files changed on disk; the solution was reloaded.",
				(_, true, _, _) => "A project or build file appeared on disk; the solution was reloaded.",
				(_, _, true, _) => "A .props or .targets file changed that a project which could not be evaluated may import; the solution was reloaded.",
				(_, _, _, true) => "The file watcher lost events, and a project that could not be evaluated may import a build file that changed unheard; the solution was reloaded.",
				_ => "The solution file is back on disk after going missing; the solution was reloaded.",
			});

			// The sweep is deliberately not committed on this path: a reload rebuilds the tracking
			// table outright, and one that throws has to leave the table still describing the
			// snapshot in hand. Committing first would tell the next sweep every stamp matches disk,
			// which is how a worker goes on serving a snapshot older than disk with nothing to say so.
			await ReloadAsync(cancellationToken);
		}
		else
		{
			// The stamps and document ids describe this snapshot, so they are applied with it. Said
			// before the assignment only because nothing between the two can fail.
			_synchronizer.Commit(sync.Tracker);
			_synchronizer.Commit(appeared.Tracker);

			if (sync.AnythingChanged || appeared.AnythingChanged)
			{
				_current = appeared.Solution;
				Interlocked.Increment(ref _revision);

				if (sync.ChangedCount > 0) notices.Add($"Absorbed {sync.ChangedCount} external file change(s).");
				if (sync.RemovedCount > 0) notices.Add($"{sync.RemovedCount} tracked document(s) no longer exist on disk.");

				if (appeared.Added.Count > 0)
				{
					notices.Add($"Added {appeared.Added.Count} new file(s) that appeared on disk: "
						+ string.Join(", ", appeared.Added.Take(5).Select(Path.GetFileName)));
				}
			}
		}

		// Said whether or not anything else changed, because the file exists, it looks compiled, and
		// it is not -- and nothing in an answer that simply omits it would suggest otherwise.
		foreach (var outside in appeared.NotInTheBuild.Take(5))
		{
			var name = Path.GetFileName(outside.Path);

			notices.Add(outside.Why switch
			{
				LeftOut.Excluded => $"{name} appeared in a project's folder whose Compile items leave it out -- an "
					+ "Exclude or a Remove matches it -- so it is not in the build and nothing here can see it.",
				LeftOut.Unreached => $"{name} appeared in a project's folder that none of its Compile globs reaches, "
					+ "so it is not in the build and nothing here can see it. Add it to the project file.",
				_ => $"{name} appeared beside a project that lists the files it compiles rather than globbing them, "
					+ "so it is not in the build and nothing here can see it. Add it to the project file.",
			});
		}

		if (sync.Deferred.Count > 0)
		{
			notices.Add($"{sync.Deferred.Count} file(s) were being written and will be re-read on the next call: "
				+ string.Join(", ", sync.Deferred.Take(5).Select(Path.GetFileName)));
		}

		// Said on every read until the process goes, and never folded into mustReload above: a reload here
		// takes its analyzers from the same loader, which hands back the copies it already loaded.
		if (RebuiltAnalyzers.Notice(_rebuiltAnalyzers.Check()) is { } rebuilt) notices.Add(rebuilt);

		return new WorkspaceSnapshot
		{
			Solution = _current,
			Revision = Revision,
			Sources = _synchronizer.Sources,
			RestoreFailed = Load.Restore?.FailedPaths ?? [],
			AssetsFiles = Load.AssetsFiles,
			Notices = notices,
		};
	}

	/// <summary>
	/// Handles the solution file being absent. Returns true when the caller should be served the
	/// last good snapshot marked stale.
	/// <para>
	/// The absence is deliberately not trusted straight away. Editors save atomically by deleting
	/// and renaming, and checking out a branch that lacks the file removes and restores it inside
	/// one operation. Unloading on the first sighting would tear down a live workspace over a
	/// millisecond-long gap.
	/// </para>
	/// </summary>
	private bool HandleMissingSolution(List<string> notices)
	{
		_missingSince ??= DateTime.UtcNow;

		var missingFor = DateTime.UtcNow - _missingSince.Value;
		if (missingFor < _options.UnloadGracePeriod)
		{
			notices.Add($"The solution file is missing; waiting {(_options.UnloadGracePeriod - missingFor).TotalSeconds:F0}s "
				+ "before unloading in case this is an atomic save or a branch switch. Results are from the last good snapshot.");

			return true;
		}

		// Grace expired. One last look before tearing anything down.
		if (File.Exists(_options.SolutionPath))
		{
			_missingSince = null;
			return false;
		}

		_logger.LogWarning(
			"{SolutionPath} has been missing for {Seconds}s; unloading.",
			_options.SolutionPath,
			missingFor.TotalSeconds);

		Unloaded = true;

		throw new SolutionUnloadedException(_options.SolutionPath);
	}

	/// <summary>Waits for git to release its lock, so reconciliation sees a settled tree.</summary>
	private async Task WaitForGitAsync(CancellationToken cancellationToken)
	{
		_sharedWork?.Report("Waiting for git to finish");

		var deadline = DateTime.UtcNow + _options.GitSettleTimeout;

		while (DateTime.UtcNow < deadline)
		{
			await Task.Delay(_options.GitSettleInterval, cancellationToken);
			if (!_watcher.IsGitOperationInFlight()) return;
		}

		_logger.LogWarning("A git operation is still in flight after {Seconds}s; reconciling anyway.",
			_options.GitSettleTimeout.TotalSeconds);
	}

	/// <summary>Reopens the solution from scratch, replacing the workspace and the tracking table.</summary>
	private async Task ReloadAsync(CancellationToken cancellationToken)
	{
		_logger.LogInformation("Reloading {SolutionPath}.", _options.SolutionPath);

		using var reloading = _sharedWork?.Begin("Reloading the solution");

		var previous = _workspace;
		var load = await _loader.LoadAsync(_options, cancellationToken, _sharedWork);

		_workspace = load.Workspace;
		_current = load.Solution;
		Build = load.Build;
		Load = LoadOutcome.From(load);
		_synchronizer.Reset(_current, _options.SolutionPath, load.Inputs, cancellationToken);
		_rebuiltAnalyzers.Track(_current);
		Interlocked.Increment(ref _revision);

		previous.Dispose();
	}

	/// <summary>
	/// The single writer. Work items run strictly in order, which is what lets a read barrier
	/// promise that every mutation queued before it has already been applied.
	/// </summary>
	private async Task PumpAsync()
	{
		await foreach (var item in _queue.Reader.ReadAllAsync())
		{
			if (_shutdown.IsCancellationRequested)
			{
				item.Cancel();
				continue;
			}

			using (item.Call.Resume())
			{
				await item.RunAsync(_shutdown.Token);
			}
		}
	}

	private async Task<T> EnqueueAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken)
	{
		var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

		await _queue.Writer.WriteAsync(new WorkItem(async token =>
		{
			try
			{
				completion.TrySetResult(await work(token));
			}
			catch (OperationCanceledException)
			{
				completion.TrySetCanceled(token);
			}
			catch (Exception exception)
			{
				completion.TrySetException(exception);
			}
		}, () => completion.TrySetCanceled(), CallCorrelation.Capture()), cancellationToken);

		// The caller's token abandons the wait; it does not abandon the queued work, which must run
		// to completion or the writer's ordering guarantee breaks.
		return await completion.Task.WaitAsync(cancellationToken);
	}

	public async ValueTask DisposeAsync()
	{
		if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

		_queue.Writer.TryComplete();
		await _shutdown.CancelAsync();

		try
		{
			await _pump;
		}
		catch (OperationCanceledException)
		{
			// Expected during shutdown.
		}

		_watcher.Dispose();
		_workspace.Dispose();
		_shutdown.Dispose();
	}

	/// <summary>
	/// One queued operation, with the call that queued it. The pump runs on the context it was started
	/// with at load, so without the call carried here every reload, restore and mutation the pump runs
	/// for a call would be logged as though no call had asked for it.
	/// </summary>
	private sealed record WorkItem(Func<CancellationToken, Task> RunAsync, Action Cancel, CallCorrelation.Captured Call);
}
