using System.Text;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

using RoseMcp.Solutions;
using RoseMcp.Worker.Xaml;

namespace RoseMcp.Worker;

/// <summary>
/// Keeps a solution snapshot honest against what is actually on disk.
/// <para>
/// This is the answer to stale diagnostics. The agent edits files with its own tools and never
/// tells the workspace, so before any read is served every tracked document is stat-checked and
/// re-read if it moved. A file watcher is a latency optimisation on top of this; correctness does
/// not depend on one, which matters because watchers drop events under exactly the conditions that
/// change the most files.
/// </para>
/// </summary>
public sealed class DiskSynchronizer
{
	private static readonly char[] SeparatorChars = [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar];

	/// <summary>
	/// Files whose appearance changes how projects evaluate, and which are not identified by their
	/// extension. Named in <see cref="BuildInfluencingFiles.Structural"/> so the restore inputs and
	/// the ambient-file sweep cannot drift from this one.
	/// </summary>
	private static readonly IReadOnlySet<string> StructuralNames = BuildInfluencingFiles.Structural;

	/// <summary>
	/// Directories that hold no source the project compiles. The same list the watcher ignores, for
	/// the same reasons.
	/// </summary>
	private static readonly HashSet<string> IgnoredDirectories =
		new(StringComparer.OrdinalIgnoreCase) { "bin", "obj", ".vs", "node_modules" };

	private readonly Dictionary<DocumentId, TrackedDocument> _documents = [];
	private readonly Dictionary<string, FileStamp?> _structuralFiles = new(StringComparer.OrdinalIgnoreCase);

	/// <summary>
	/// Whether each project globs its source files, which costs one read of the project file and
	/// never changes without the project file changing -- and that is a reload.
	/// </summary>
	private readonly Dictionary<string, bool> _globs = new(StringComparer.OrdinalIgnoreCase);

	/// <summary>
	/// Files found on disk and deliberately not added, so the reason is given once rather than on
	/// every read for as long as the file stays out of its project.
	/// </summary>
	private readonly HashSet<string> _declined = new(StringComparer.OrdinalIgnoreCase);

	/// <summary>
	/// Source files that were on disk when the solution loaded and that the design-time build
	/// compiled into no project, so the build leaves them out on purpose.
	/// <para>
	/// A <c>&lt;Compile Remove&gt;</c> does this, and it is usually written in an imported file
	/// rather than in the project, where reading the project's own text cannot find it. Absorbing one
	/// of these invents a compilation nobody has: a UWP project that removes <c>Properties/*.cs</c>
	/// keeps <c>AssemblyInfo.cs</c> in its folder, and adding it beside the assembly attributes the
	/// SDK generates reports CS0579 on every attribute it carries, against a project that builds
	/// clean.
	/// </para>
	/// <para>
	/// A set of paths taken at load rather than a rule applied to any path, because the design-time
	/// build is the authority only over files it has already seen. One appearing afterwards was never
	/// in front of it and is absorbed on its merits.
	/// </para>
	/// </summary>
	private readonly HashSet<string> _excludedByBuild = new(StringComparer.OrdinalIgnoreCase);

	/// <summary>
	/// Files other than source that no project takes as an additional file: every one on disk when the solution
	/// loaded, which the design-time build has already judged, and every one found since that nothing took.
	/// <para>
	/// What a project takes in is fixed until it evaluates again, which is a reload and clears this, so a file is
	/// judged once. Without it a read would match every readme, image and log in the tree against every project's
	/// globs, on every read.
	/// </para>
	/// </summary>
	private readonly HashSet<string> _settled = new(StringComparer.OrdinalIgnoreCase);

	/// <summary>
	/// The projects given XAML stub generation, whose markup the loader found on disk because the design-time build
	/// does not report it. A page written into one after the load is found the same way.
	/// </summary>
	private readonly HashSet<ProjectId> _stubbed = [];

	/// <summary>
	/// Whether any project takes in additional files a read could find appearing: one whose evaluation globs them,
	/// or one given XAML stubs. Without one, a walk looks at source files alone.
	/// </summary>
	private bool _takesAdditionalFiles;

	/// <summary>
	/// Which files each project hands the compiler, from the evaluation the solution loaded with: what decides whether a
	/// file appearing in a project's folder joins it, as a source or an additional file, and which of a multi-targeted
	/// project's compilations it joins.
	/// </summary>
	public SourceItems Sources { get; private set; } = SourceItems.None;

	/// <summary>
	/// Whether any project in the loaded solution could not be evaluated, so what it imports is unknown.
	/// </summary>
	private bool _anyUnevaluated;

	/// <summary>
	/// Places a build file was absent at load, where one appearing would change how a project evaluates.
	/// Looked at again on every read, so an appearance is noticed whether or not the watcher heard it.
	/// </summary>
	private readonly HashSet<string> _absentBuildFiles = new(StringComparer.OrdinalIgnoreCase);

	/// <summary>Whether a project in the loaded solution could not be evaluated, so what it imports is unknown.</summary>
	public bool AnyProjectUnevaluated => _anyUnevaluated;

	/// <summary>
	/// Rebuilds the tracking table from a freshly loaded solution.
	/// <para>
	/// The build files tracked are the ones that load actually read: every project's imports as its
	/// evaluation resolved them, plus the files that influence evaluation without being imported --
	/// <c>global.json</c>, <c>nuget.config</c>, <c>packages.config</c> and <c>rosemcp.json</c> among them --
	/// found walking up from each project and from the solution. Walking from each project as well as the
	/// solution is what reaches a <c>Directory.Build.props</c> nearer a project than its solution, and it is
	/// all that watches the build files of a project whose evaluation failed.
	/// </para>
	/// <para>
	/// The same walk remembers every place one of those files is absent, so a read can notice one appearing
	/// by looking rather than by trusting the watcher to have heard it.
	/// </para>
	/// </summary>
	/// <param name="solution">The solution as loaded.</param>
	/// <param name="solutionPath">The solution file, which is a build input in its own right.</param>
	/// <param name="inputs">What each project's evaluation imported.</param>
	/// <param name="cancellationToken">Checked while walking for the files the load left out.</param>
	public void Reset(
		Solution solution,
		string solutionPath,
		EvaluationInputs inputs,
		CancellationToken cancellationToken = default)
	{
		_documents.Clear();
		_structuralFiles.Clear();
		_absentBuildFiles.Clear();
		_globs.Clear();
		_declined.Clear();
		_excludedByBuild.Clear();
		_settled.Clear();
		_stubbed.Clear();
		Sources = inputs.Sources;

		foreach (var project in solution.Projects)
		{
			Track(project.Documents, TrackedDocumentKind.Source);
			Track(project.AdditionalDocuments, TrackedDocumentKind.Additional);
			Track(project.AnalyzerConfigDocuments, TrackedDocumentKind.AnalyzerConfig);

			if (CarriesXamlStubs(project)) _stubbed.Add(project.Id);

			if (project.FilePath is not { Length: > 0 } projectFile) continue;

			TrackStructural(projectFile);
			TrackOrAwait(BuildFileLocations(projectFile));
			TrackOrAwait([Path.Combine(Path.GetDirectoryName(Path.GetFullPath(projectFile)) ?? ".", "packages.config")]);
		}

		var solutionDirectory = Path.GetDirectoryName(Path.GetFullPath(solutionPath)) ?? ".";

		TrackStructural(solutionPath);
		TrackOrAwait(BuildFileLocations(solutionPath));
		TrackOrAwait(
		[
			Path.Combine(solutionDirectory, WorkspaceConfigFile.FileName),
			Path.Combine(solutionDirectory, WorkspaceConfigFile.NameFor(solutionPath)),
		]);

		foreach (var import in inputs.Files) TrackStructural(import);

		_takesAdditionalFiles = Sources.AnyAdditionalFiles || _stubbed.Count > 0;

		NoteBuildExclusions(solution, cancellationToken);

		_anyUnevaluated = inputs.Unevaluated.Count > 0;
	}

	/// <summary>
	/// Records the source files the load left out of every project, which needs every document
	/// tracked first, so nothing still in the snapshot is read as having been left out, and settles
	/// every other file on disk, which the load has already judged.
	/// <para>
	/// A project the design-time build filled with no documents is skipped, for a file of either kind. It has
	/// no opinion to record, and taking its silence for exclusion would leave a project whose build failed unable
	/// to absorb any new file at all -- trading a wrong answer about six attributes for a wrong answer about every
	/// file written into that project afterwards, and every page whose generator never sees it.
	/// </para>
	/// </summary>
	private void NoteBuildExclusions(Solution solution, CancellationToken cancellationToken)
	{
		foreach (var path in Untracked(solution, cancellationToken))
		{
			var judged = Owners(solution, path).Any(project => project.Documents.Any());
			if (!judged) continue;

			if (IsSource(path)) _excludedByBuild.Add(path);
			else _settled.Add(path);
		}
	}

	/// <summary>
	/// Tracks each of these build files that exists, and remembers where each absent one would go, so its
	/// appearing is noticed by the next read without the watcher.
	/// <para>
	/// An existing <c>.editorconfig</c> is left to the sweep, which already tracks it as an analyzer config
	/// document and patches an edit in. Only one appearing is a reason to reload, because which of them a
	/// project reads is fixed when it evaluates.
	/// </para>
	/// </summary>
	private void TrackOrAwait(IEnumerable<string> locations)
	{
		foreach (var location in locations)
		{
			var path = Path.GetFullPath(location);

			if (!File.Exists(path))
			{
				_absentBuildFiles.Add(path);
				continue;
			}

			var configuresAnalyzers = string.Equals(Path.GetFileName(path), ".editorconfig", StringComparison.OrdinalIgnoreCase);
			if (!configuresAnalyzers) TrackStructural(path);
		}
	}

	/// <summary>
	/// Starts tracking documents that have appeared in the snapshot since the last sweep -- the ones a
	/// mutation added, which is the only way a document reaches the snapshot without also being on disk
	/// first.
	/// <para>
	/// Without this a file the worker created is in the snapshot but not in the tracking table, so the next
	/// edit anyone makes to it would be invisible until something forced a reload. That is precisely the
	/// staleness this class exists to prevent. A file that appears on disk without a mutation is a
	/// different case and <see cref="AbsorbNewAsync"/> is what finds it.
	/// </para>
	/// </summary>
	public void TrackNew(Solution solution)
	{
		var known = _documents.Values.Select(document => document.Id).ToHashSet();

		foreach (var project in solution.Projects)
		{
			foreach (var document in project.Documents)
			{
				if (known.Contains(document.Id)) continue;
				if (document.FilePath is not { Length: > 0 } path) continue;

				_documents[document.Id] = new TrackedDocument(
					document.Id, path, TrackedDocumentKind.Source, FileStamp.For(path));
			}
		}
	}

	/// <summary>
	/// Adds files that have appeared on disk to the project whose directory holds them.
	/// <para>
	/// Without this a new source file is invisible. The sweep stats the documents it knows about and
	/// a new file is not one of them, so the workspace goes on compiling a solution that does not
	/// include it -- and every reference to the new type reports CS0103, which is indistinguishable
	/// from the code actually being wrong. That is the worst failure this server can have: not an
	/// error, but a confident answer about a file that is not there. An agent that writes C# creates
	/// files constantly, so it was also the failure most likely to happen.
	/// </para>
	/// <para>
	/// A reload would also fix it and is what this used to need, at the cost of a full design-time
	/// build per new file. Adding the document is the same operation a mutation that creates a file
	/// already performs, and the attribution is the honest part: containment in a project's
	/// directory, which is exactly what the SDK's default globs compile, and a refusal to claim
	/// anything for a project that lists its files instead.
	/// </para>
	/// <para>
	/// A file other than source joins as an additional document where a project takes it in as one:
	/// its evaluated <c>AdditionalFiles</c> globs match it, or it is markup the loader would have given
	/// a project's XAML stubs. That is a source generator's input, and a page whose markup the
	/// generator never sees leaves its code-behind reporting <c>InitializeComponent</c> and every
	/// named element as undefined -- errors the build does not have, cleared only by a reload.
	/// </para>
	/// </summary>
	public async Task<NewFileResult> AbsorbNewAsync(
		Solution solution,
		IReadOnlyList<string> created,
		CancellationToken cancellationToken)
	{
		// The watcher's list is used for one thing only: a project or build file appearing, which
		// nothing here can patch in and which a directory walk for source files would not see.
		// Found twice over: by the watcher, and by looking again at every place a build file was absent at load --
		// which is what makes an appearance the watcher never heard as good as one it did.
		var structural = created.Any(BuildInfluencingFiles.IsBuildFile) || _absentBuildFiles.Any(File.Exists);

		var update = new DiskTrackerUpdate();
		var added = new List<string>();
		var notInTheBuild = new List<NewFileResult.Outside>();
		var markup = new Dictionary<ProjectId, IReadOnlySet<string>>();

		foreach (var path in Untracked(solution, cancellationToken))
		{
			cancellationToken.ThrowIfCancellationRequested();

			if (!IsSource(path))
			{
				if (_settled.Contains(path)) continue;

				var taking = Owners(solution, path).Where(project => TakesAsAdditional(project, path, markup)).ToArray();
				if (taking.Length == 0)
				{
					update.Settled.Add(path);
					continue;
				}

				var stamped = FileStamp.For(path);

				var additional = await TryReadAsync(path, cancellationToken);
				if (additional is null) continue;

				foreach (var project in taking)
				{
					var id = DocumentId.CreateNewId(project.Id, Path.GetFileName(path));

					solution = solution.AddAdditionalDocument(id, Path.GetFileName(path), additional, Folders(project, path), path);
					update.Tracked.Add(new TrackedDocument(id, path, TrackedDocumentKind.Additional, stamped));

					solution = await ShowMetadataAsync(solution, project, path, cancellationToken);
				}

				added.Add(path);
				continue;
			}

			// Left out by the build itself, and silently: the exclusion was in place before anyone
			// asked, so it describes the project's ordinary shape rather than a file somebody has
			// just written and is about to wonder why nothing can see.
			if (_excludedByBuild.Contains(path)) continue;

			var owners = Owners(solution, path);
			if (owners.Count == 0) continue;

			// Only the compilations whose build compiles it. A multi-targeted project can leave a file out of
			// one framework and compile it in another, and a file added where the build leaves it out reports
			// errors the build does not have.
			var compiling = owners.Where(project => Compiles(project, path)).ToArray();

			if (compiling.Length == 0)
			{
				// Once. The file stays untracked for as long as it stays out of the project, and
				// repeating the notice on every read afterwards would bury everything else.
				if (!_declined.Contains(path))
				{
					update.Declined.Add(path);
					notInTheBuild.Add(new NewFileResult.Outside(path, owners.Max(project => Why(project, path))));
				}

				continue;
			}

			// Stamped before the read, the way the sweep stats before it reads: a write landing between
			// the two then leaves a stamp older than the file and the next sweep re-reads it. The other
			// order records the new stamp against the text read before the write, so that write stays
			// invisible until the file changes again.
			var stamp = FileStamp.For(path);

			var text = await TryReadAsync(path, cancellationToken);
			if (text is null) continue;

			// Every compilation that compiles it, not just one. A multi-targeted project is several
			// projects over one file, and a file missing from all but the first would report errors
			// for the frameworks it was left out of.
			foreach (var project in compiling)
			{
				var id = DocumentId.CreateNewId(project.Id, Path.GetFileName(path));

				solution = solution.AddDocument(id, Path.GetFileName(path), text, Folders(project, path), path);
				update.Tracked.Add(new TrackedDocument(id, path, TrackedDocumentKind.Source, stamp));
			}

			added.Add(path);
		}

		return new NewFileResult
		{
			Solution = solution,
			Added = added,
			StructuralChange = structural,
			NotInTheBuild = notInTheBuild,
			Tracker = update,
		};
	}

	/// <summary>
	/// Whether a build file changed that the sweep does not track but a project could import, when some
	/// project could not be evaluated.
	/// <para>
	/// A project that evaluated has its imports tracked, and the sweep stats each of them, so a change to
	/// any other build file cannot change how it builds. A project that did not evaluate has no known
	/// imports, so any <c>.props</c> or <c>.targets</c> changing might be one of them, and reloading is the
	/// only answer that cannot be stale.
	/// </para>
	/// </summary>
	/// <param name="changed">Build files the watcher saw change or go away.</param>
	public bool UntrackedImportChanged(IReadOnlyCollection<string> changed)
	{
		if (!_anyUnevaluated) return false;

		return changed.Any(path =>
			BuildInfluencingFiles.IsImportable(path) && !_structuralFiles.ContainsKey(Path.GetFullPath(path)));
	}

	/// <summary>
	/// Restamps files this worker has just written, so the next sweep sees them as already current.
	/// <para>
	/// Without this the table still holds the stamp from before the write, so the next barrier finds
	/// every file the mutation wrote and re-reads it as an external change: the revision advances, the
	/// compilation is thrown away and every source generator runs again, all for text the snapshot
	/// already holds. Called only where the snapshot was adopted along with the write, since that is
	/// what makes the two agree.
	/// </para>
	/// <para>
	/// A source file the mutation wrote and left out of the snapshot was left out because its project's build does
	/// not compile it, and the mutation said so. It counts as reported, so the next read does not find it on disk
	/// and say it again as a file that has just appeared.
	/// </para>
	/// </summary>
	public void AcceptSelfWrites(IReadOnlyCollection<string> paths)
	{
		if (paths.Count == 0) return;

		var written = paths.Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
		var covered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		foreach (var (id, tracked) in _documents.ToArray())
		{
			var path = Path.GetFullPath(tracked.Path);
			covered.Add(path);

			if (!written.Contains(path)) continue;

			_documents[id] = tracked with { Stamp = FileStamp.For(tracked.Path) };
		}

		foreach (var path in written.Where(path => IsSource(path) && !covered.Contains(path))) _declined.Add(path);
	}

	/// <summary>
	/// Reconciles the snapshot with disk. Runs on the session's single writer, so it never races a
	/// mutation, and returns the updated snapshot rather than mutating anything in place.
	/// </summary>
	public async Task<DiskSyncResult> SyncAsync(Solution solution, CancellationToken cancellationToken)
	{
		var update = new DiskTrackerUpdate();
		var changed = 0;
		var removed = 0;
		List<string>? deferred = null;

		foreach (var (id, tracked) in _documents.ToArray())
		{
			cancellationToken.ThrowIfCancellationRequested();

			var stamp = FileStamp.For(tracked.Path);

			if (stamp is null)
			{
				solution = Remove(solution, tracked);
				update.Untracked.Add(id);
				removed++;

				// Awaited like one that was absent at load. Once the document is removed nothing tracks the
				// path, and which .editorconfig files a project reads is fixed when it evaluates -- so one
				// that comes back, as it does after an editor's delete-and-rename save or a checkout that
				// rewrites it, would otherwise never be seen again. Every project goes on without it: a new
				// file written in spaces and LF, and rose_format, reading the same empty options, calling
				// that file formatted.
				if (tracked.Kind == TrackedDocumentKind.AnalyzerConfig) update.Awaited.Add(Path.GetFullPath(tracked.Path));

				continue;
			}

			if (stamp == tracked.Stamp) continue;

			var text = await TryReadAsync(tracked.Path, cancellationToken);
			if (text is null)
			{
				// Caught mid-write. Leave the stamp alone so the next sweep retries rather than
				// ingesting a truncated file as the truth.
				(deferred ??= []).Add(tracked.Path);
				continue;
			}

			solution = WithText(solution, tracked, text);
			update.Tracked.Add(tracked with { Stamp = stamp });
			changed++;
		}

		return new DiskSyncResult
		{
			Solution = solution,
			ChangedCount = changed,
			RemovedCount = removed,
			StructuralChange = DetectStructuralChange(update),
			Deferred = (IReadOnlyList<string>?)deferred ?? [],
			Tracker = update,
		};
	}

	/// <summary>
	/// Applies a sweep's tracking changes. Called with the snapshot they describe, so a
	/// reconciliation that ends any other way leaves the table describing the snapshot still in hand.
	/// </summary>
	public void Commit(DiskTrackerUpdate update)
	{
		foreach (var tracked in update.Tracked)
		{
			_documents[tracked.Id] = tracked;
		}

		foreach (var id in update.Untracked)
		{
			_documents.Remove(id);
		}

		foreach (var (path, stamp) in update.Structural)
		{
			_structuralFiles[path] = stamp;
		}

		foreach (var path in update.Declined)
		{
			_declined.Add(path);
		}

		foreach (var path in update.Settled)
		{
			_settled.Add(path);
		}

		foreach (var path in update.Awaited)
		{
			_absentBuildFiles.Add(path);
		}
	}

	/// <summary>
	/// Source files on disk that no document covers, and, where a project takes in additional files, every other
	/// file no document covers that has not been settled.
	/// <para>
	/// Found by walking the project directories rather than by trusting the watcher, for exactly the
	/// reason the rest of this class stats rather than trusts it: a dropped or late event has to cost
	/// latency and not correctness. A watcher event arrives some milliseconds after the write, so an
	/// agent that creates a file and immediately asks about it would get an answer that depended on
	/// the race -- which is worse than a slow answer and much worse than a wrong one, because it is
	/// both intermittent and confident.
	/// </para>
	/// <para>
	/// The cost is one pruned enumeration of the source tree per barrier, against the one stat per
	/// tracked document the sweep already pays. Enumerating a directory returns its entries in bulk,
	/// so this is the cheaper half of the two.
	/// </para>
	/// <para>
	/// A settled file the walk no longer finds is forgotten, so a tree whose files come and go -- logs, captures,
	/// anything a tool writes with a fresh name -- does not leave a path behind for each one until the next load. One
	/// that comes back is judged again, as any file appearing after the load is. A walk that could not read every
	/// directory forgets nothing, since a file it did not see may still be there.
	/// </para>
	/// </summary>
	private IReadOnlyList<string> Untracked(Solution solution, CancellationToken cancellationToken)
	{
		var tracked = _documents.Values
			.Select(document => Path.GetFullPath(document.Path))
			.ToHashSet(StringComparer.OrdinalIgnoreCase);

		var walk = new DirectoryWalk(_takesAdditionalFiles ? "*" : "*.cs", tracked, _settled);

		foreach (var root in Roots(solution))
		{
			walk.Walk(root, cancellationToken);
		}

		if (walk.ReadEverything) _settled.IntersectWith(walk.Settled);

		return walk.Found;
	}

	/// <summary>
	/// One walk of the project directories for files no document covers: what it found, the settled files it passed,
	/// and whether it read every directory it entered.
	/// </summary>
	/// <param name="pattern">The files to look at: every file, or only source.</param>
	/// <param name="tracked">The files a document covers.</param>
	/// <param name="settled">The files already judged and left out.</param>
	private sealed class DirectoryWalk(string pattern, HashSet<string> tracked, HashSet<string> settled)
	{
		/// <summary>The files no document covers that have not been settled.</summary>
		public List<string> Found { get; } = [];

		/// <summary>The settled files the walk found still on disk.</summary>
		public HashSet<string> Settled { get; } = new(StringComparer.OrdinalIgnoreCase);

		/// <summary>Whether every directory the walk entered could be read.</summary>
		public bool ReadEverything { get; private set; } = true;

		/// <summary>Walks <paramref name="directory"/> and every folder under it that holds the project's own files.</summary>
		public void Walk(string directory, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested();

			try
			{
				foreach (var file in Directory.EnumerateFiles(directory, pattern))
				{
					var path = Path.GetFullPath(file);

					if (tracked.Contains(path)) continue;

					if (settled.Contains(path))
					{
						Settled.Add(path);
						continue;
					}

					Found.Add(path);
				}

				foreach (var child in Directory.EnumerateDirectories(directory))
				{
					var name = Path.GetFileName(child);

					// Build output holds thousands of files and generated sources that belong to the
					// compiler rather than to the project, and a dot directory belongs to a tool.
					if (IgnoredDirectories.Contains(name) || name.StartsWith('.')) continue;

					Walk(child, cancellationToken);
				}
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
			{
				// A directory that cannot be read this time is one the next barrier tries again.
				ReadEverything = false;
			}
		}
	}

	/// <summary>
	/// The directories to walk: every project's own, with any that sits inside another dropped, so a
	/// project nested in another project's folder is not walked twice.
	/// </summary>
	private static IReadOnlyList<string> Roots(Solution solution)
	{
		var directories = solution.Projects
			.Select(project => project.FilePath)
			.OfType<string>()
			.Select(file => Path.GetDirectoryName(Path.GetFullPath(file)))
			.OfType<string>()
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.OrderBy(directory => directory.Length)
			.ToArray();

		var roots = new List<string>();

		foreach (var directory in directories)
		{
			if (roots.Any(root => Encloses(root, directory))) continue;

			roots.Add(directory);
		}

		return roots;
	}

	/// <summary>
	/// The projects that would compile a file in that place: the ones whose directory is the closest
	/// enclosing one. Closest, because a repository nests projects inside other projects' folders
	/// often enough that the outermost would claim half the tree.
	/// </summary>
	private static IReadOnlyList<Project> Owners(Solution solution, string path)
	{
		var owners = new List<Project>();
		var deepest = -1;

		foreach (var project in solution.Projects)
		{
			if (project.FilePath is not { Length: > 0 } file) continue;
			if (Path.GetDirectoryName(Path.GetFullPath(file)) is not { Length: > 0 } directory) continue;
			if (!Encloses(directory, path)) continue;

			if (directory.Length > deepest)
			{
				deepest = directory.Length;
				owners.Clear();
			}

			// Two projects sharing a directory both glob it, so both really do compile the file.
			if (directory.Length == deepest) owners.Add(project);
		}

		return owners;
	}

	/// <summary>
	/// Folders as Roslyn means them: the path from the project directory down to the file. Worth
	/// setting rather than leaving empty, because it is what tells an analyzer whether a namespace
	/// matches the folder the file lives in.
	/// </summary>
	private static IReadOnlyList<string> Folders(Project project, string path)
	{
		if (project.FilePath is not { Length: > 0 } file) return [];
		if (Path.GetDirectoryName(Path.GetFullPath(file)) is not { Length: > 0 } root) return [];
		if (Path.GetDirectoryName(path) is not { Length: > 0 } directory) return [];

		var relative = Path.GetRelativePath(root, directory);
		if (relative is "." || relative.StartsWith("..", StringComparison.Ordinal)) return [];

		return relative.Split(SeparatorChars, StringSplitOptions.RemoveEmptyEntries);
	}

	/// <summary>
	/// Whether <paramref name="project"/>'s build compiles <paramref name="path"/>: its evaluated globs match it, or
	/// its project file names it. A project that was not evaluated is taken at its text's word on whether it globs.
	/// </summary>
	private bool Compiles(Project project, string path) =>
		(Sources.For(project) is { } items ? items.Compile.Matches(path) : TextGlobs(project)) || Lists(project, path);

	/// <summary>Whether the loader gave <paramref name="project"/> XAML stub generation.</summary>
	private static bool CarriesXamlStubs(Project project) => project.AnalyzerReferences
		.OfType<AnalyzerFileReference>()
		.Any(reference => string.Equals(Path.GetFileName(reference.FullPath), SolutionLoader.XamlStubsAssembly, StringComparison.OrdinalIgnoreCase));

	/// <summary>
	/// Whether <paramref name="project"/> takes <paramref name="path"/> in as an additional file: its evaluated
	/// <c>AdditionalFiles</c> globs match it, or it is markup the loader would have found for the project's XAML
	/// stubs. The markup is read from the project once per read that needs it, into <paramref name="markup"/>.
	/// </summary>
	private bool TakesAsAdditional(Project project, string path, Dictionary<ProjectId, IReadOnlySet<string>> markup)
	{
		if (Sources.For(project)?.Additional.Matches(path) == true) return true;

		var isStubbedMarkup = _stubbed.Contains(project.Id)
			&& string.Equals(Path.GetExtension(path), ".xaml", StringComparison.OrdinalIgnoreCase)
			&& project.FilePath is { Length: > 0 };

		if (!isStubbedMarkup) return false;

		if (!markup.TryGetValue(project.Id, out var found))
		{
			found = XamlItemReader.Read(project.FilePath!).Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
			markup[project.Id] = found;
		}

		return found.Contains(path);
	}

	/// <summary>
	/// Shows analyzers and source generators the metadata the build would give <paramref name="path"/>, an additional
	/// file just absorbed into <paramref name="project"/>, by setting its section of the project's
	/// <see cref="AbsorbedMetadata"/> config in <paramref name="solution"/>.
	/// <para>
	/// The config is never tracked: it has no file on disk, and a sweep would take that for a deletion. Nothing is
	/// added where the evaluation settled no metadata for the file, which is every project that makes none visible.
	/// </para>
	/// </summary>
	private async Task<Solution> ShowMetadataAsync(
		Solution solution,
		Project project,
		string path,
		CancellationToken cancellationToken)
	{
		var metadata = Sources.For(project)?.Additional.Metadata?.Invoke(path);
		if (metadata is not { Count: > 0 }) return solution;
		if (project.FilePath is not { Length: > 0 } projectFile) return solution;

		var configPath = AbsorbedMetadata.PathFor(projectFile);
		var existing = solution.GetProject(project.Id)?.AnalyzerConfigDocuments
			.FirstOrDefault(document => string.Equals(document.FilePath, configPath, StringComparison.OrdinalIgnoreCase));

		var current = existing is null ? null : (await existing.GetTextAsync(cancellationToken)).ToString();
		var text = SourceText.From(AbsorbedMetadata.With(current, path, metadata), Encoding.UTF8);

		if (existing is not null) return solution.WithAnalyzerConfigDocumentText(existing.Id, text);

		var id = DocumentId.CreateNewId(project.Id, AbsorbedMetadata.FileName);

		return solution.AddAnalyzerConfigDocument(id, AbsorbedMetadata.FileName, text, ["obj"], configPath);
	}

	/// <summary>
	/// Why <paramref name="project"/> leaves out a file it does not compile: its evaluation's answer, else, for a
	/// project the load could not evaluate, that it names its files -- the only way its text leaves one out.
	/// </summary>
	private LeftOut Why(Project project, string path) => Sources.For(project)?.Compile.Why(path) ?? LeftOut.Unnamed;

	private bool TextGlobs(Project project)
	{
		if (project.FilePath is not { Length: > 0 } file) return true;

		var path = Path.GetFullPath(file);
		if (_globs.TryGetValue(path, out var known)) return known;

		bool globs;
		try
		{
			globs = ProjectItemStyle.GlobsSourceFiles(File.ReadAllText(path));
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			globs = true;
		}

		_globs[path] = globs;

		return globs;
	}

	/// <summary>
	/// Whether a project that lists its files names this one, which puts it in the build however it got
	/// onto disk. Read fresh rather than cached with <see cref="TextGlobs"/>, since naming a file is the edit a
	/// listing project gets most, and it is asked only of a file that has appeared beside one.
	/// </summary>
	private static bool Lists(Project project, string path)
	{
		if (project.FilePath is not { Length: > 0 } file) return false;
		if (Path.GetDirectoryName(Path.GetFullPath(file)) is not { Length: > 0 } directory) return false;

		try
		{
			return ProjectItemStyle.Lists(File.ReadAllText(file), directory, path);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			return false;
		}
	}

	private static bool IsSource(string path) =>
		string.Equals(Path.GetExtension(path), ".cs", StringComparison.OrdinalIgnoreCase);

	private static bool Encloses(string directory, string path) =>
		path.StartsWith(directory.TrimEnd(SeparatorChars) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

	private bool DetectStructuralChange(DiskTrackerUpdate update)
	{
		var changed = false;

		foreach (var (path, previous) in _structuralFiles)
		{
			var current = FileStamp.For(path);
			if (current == previous) continue;

			update.Structural.Add(new KeyValuePair<string, FileStamp?>(path, current));
			changed = true;
		}

		return changed;
	}

	private static Solution Remove(Solution solution, TrackedDocument tracked) => tracked.Kind switch
	{
		TrackedDocumentKind.Source => solution.RemoveDocument(tracked.Id),
		TrackedDocumentKind.Additional => solution.RemoveAdditionalDocument(tracked.Id),
		_ => solution.RemoveAnalyzerConfigDocument(tracked.Id),
	};

	private static Solution WithText(Solution solution, TrackedDocument tracked, SourceText text) => tracked.Kind switch
	{
		TrackedDocumentKind.Source => solution.WithDocumentText(tracked.Id, text, PreservationMode.PreserveValue),
		TrackedDocumentKind.Additional => solution.WithAdditionalDocumentText(tracked.Id, text, PreservationMode.PreserveValue),
		_ => solution.WithAnalyzerConfigDocumentText(tracked.Id, text, PreservationMode.PreserveValue),
	};

	private static async Task<SourceText?> TryReadAsync(string path, CancellationToken cancellationToken)
	{
		try
		{
			await using var stream = new FileStream(
				path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 4096, useAsync: true);

			using var buffer = new MemoryStream();
			await stream.CopyToAsync(buffer, cancellationToken);
			buffer.Position = 0;

			return SourceText.From(buffer, SourceEncoding.Utf8WithoutMark, canBeEmbedded: false);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			return null;
		}
	}

	private void Track(IEnumerable<TextDocument> documents, TrackedDocumentKind kind)
	{
		foreach (var document in documents)
		{
			if (document.FilePath is not { Length: > 0 } path) continue;

			_documents[document.Id] = new TrackedDocument(document.Id, path, kind, FileStamp.For(path));
		}
	}

	private void TrackStructural(string path) => _structuralFiles[Path.GetFullPath(path)] = FileStamp.For(path);

	/// <summary>
	/// Where a build file that affects how <paramref name="file"/>'s project evaluates can be, from its
	/// directory up, whether or not one is there: every <see cref="BuildInfluencingFiles.Ambient"/> name, and
	/// <c>.editorconfig</c>. Editing <c>Directory.Packages.props</c> rewrites the reference graph while every
	/// csproj stays untouched, and <c>global.json</c> and <c>nuget.config</c> are read without being imported
	/// at all, so an evaluation's import list cannot stand in for this walk.
	/// </summary>
	private static IEnumerable<string> BuildFileLocations(string file)
	{
		var directory = Path.GetDirectoryName(Path.GetFullPath(file));
		while (!string.IsNullOrEmpty(directory))
		{
			foreach (var name in BuildInfluencingFiles.Ambient) yield return Path.Combine(directory, name);

			yield return Path.Combine(directory, ".editorconfig");

			directory = Path.GetDirectoryName(directory);
		}
	}
}
