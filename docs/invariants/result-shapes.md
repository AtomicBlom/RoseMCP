# What a result may say

Read before adding a tool, adding a field to a result, or changing an error path.

- **An error says what went wrong, not that something did.** The SDK replaces the message of any
  exception it does not recognise with "An error occurred invoking 'rose_rename_symbol'." A
  call-tool filter at each MCP boundary forwards the real message instead, and the worker adds the
  solution it owns. Convert at the boundary, never at the throw sites: the exception type carries
  meaning further in -- services separate a caller's mistake from an impossible state, the manager
  separates either from a dead worker, and retry decisions turn on that.
- **No error names a CLR concept the caller did not send.** The caller's vocabulary is the tool's
  schema, and a framework's parameter name is never in it: Roslyn's `(Parameter 'symbol')` reached
  callers of a tool with no `symbol` argument, and of one whose `symbol` was the one thing they got
  right, and every reading of it sent them to fix something that was not broken. So every boundary
  passes its message through `ToolArgumentShape.WithoutParameterNames`, which says a parameter the
  schema declares as that argument and drops any other, wherever in the message it sits; it is
  idempotent, because a worker's refusal is composed in the worker and again in the broker that
  relays it. The other half is telling a refusal from a leak, since Rose and every framework refuse
  with the same `ArgumentException` and `InvalidOperationException`: `ToolFailure` reads the
  deepest frame that is not a throw helper, and only code in a RoseMcp assembly, the MCP SDK's binder,
  a JSON failure or an I/O failure counts as a refusal and keeps its words. Anything else is framed as
  the named component's failure inside the named tool, with its message kept and its parameter name
  gone -- and so is a fault the runtime raises, a null dereference or a bad cast, even inside Rose,
  since nobody throws one to tell a caller something. By frame rather than by a marker type, because a marker needs every throw site to remember it
  and calls the one that forgot a fault; the frame is known for every exception with nothing to
  remember. `ParameterNameBoundaryTests` holds all three boundaries to it.
- **Every tool answers with a record, and the live-app prefixes excuse only workspace
  attribution.** A sentence names nothing a caller can check and gives an agent nothing to branch
  on but its wording: "closed" says which workspace to nobody holding two, and "detached" which
  session. A workspace's result derives from `WorkspaceScopedResult`, which the broker fills in one
  place. A live-app result answers about a debugged process, which belongs to no workspace and has
  no revision, so the `rose_debug_` and `rose_xaml_` prefixes excuse it from that and from nothing
  else: it is still a record, and a result that ends or resumes a session names the session, the
  one the caller passed, since a caller may hold several and one that is no longer open has nothing
  else to read it from. An outcome that is not a failure -- nothing was open, nothing was stopped --
  is a field, and an outcome that leaves something at risk, a detach that could not take the
  debugger off its target, is still an error rather than a field that can be read past.
  `ToolResultShapeTests` holds the record over the whole surface without consulting the prefixes,
  so the exemption cannot quietly widen into excusing prose.
- **An argument name the tool does not declare is said, on every call that carries one.** An
  argument name is part of a tool's vocabulary, so a name the tool does not know is a caller error
  the tool can see -- exactly as a wrong-shaped value is. The binder drops it rather than refusing it
  and binds the declared argument at its default, so nothing past the binder can tell it was sent:
  without this, `rose_outline(type: ...)` is refused for want of a type it was given, and
  `rose_find_references(symbols: [...], projet: ...)` searches every project and answers a question
  nobody asked. `ToolArgumentShape` reads the schema once for both halves: a refusal gains a
  sentence naming the argument and the nearest declared name, at every MCP boundary; a call that
  succeeds gains a notice saying the same, in its `notices` -- added to a result type that has none,
  since the listing carries no output schema and one name for one kind of remark is less surprising
  than two. The notice is the broker's alone, after the alias filter: it is the only process that
  sees what the caller sent, and a spelling it accepts in place of a declared name is not unknown.
  Named, never refused, and never answered with a further alias -- clients attach extras of their
  own, and an alias teaches nobody the real name.
- **A result's text is written with one encoder, `ToolJson.Encoder`, in every host.** A typed
  tool's answer reaches a client twice, as structured content and as a text block holding the same
  JSON, and most clients hand the model the text. The SDK writes that text with the framework's
  default encoder unless a registration passes options, and the default spells every `+ < > ' "`,
  backtick and `&` as a six-character escape inside the string, where no client decodes it: a diff
  becomes unreadable and several times longer. So every `WithTools` and `WithToolsFromAssembly` passes
  `ToolJson.Readable(McpJsonUtilities.DefaultOptions)`, and anything that rewrites a result's text
  block afterwards -- the ignored-argument notice is one -- writes it with the same options: the
  broker keeps one instance for its registrations and its filters. A registration that leaves the
  options off, or a filter that picks its own, is a second spelling of the same answer that changes
  from one call to the next with nothing in the call saying why. The broker's and the worker's
  registrations are each held by a test; the live-app host's is held by review, since its text block
  is read by nothing but the broker, which reads only structured content, and reaching it directly
  takes a debugged target.
- **A listing is trimmed on copies, never on the tools the SDK answers calls with.** The SDK decides
  from a tool's own output schema whether its result carries `structuredContent`, and a listing hands
  out the SDK's own `Tool` instances. Trimmed in place, every tool would lose its schema the first time
  anything listed them -- and a client always lists first -- after which every result, to every client,
  would be text alone, and a relay reading its notices or the debug sessions out of structured content
  would read nothing. `ToolListing.Trimmed` copies, and `ToolSurfaceTests` lists and then calls.
- **Advice names an argument only where the tool takes it and it reaches.** A write that leaves a
  name unresolved suggests the import, and a suggestion is followed literally: telling the caller of
  a tool without `usings` to pass it sends an argument the tool never sees, and telling
  `rose_change_signature`'s caller to pass it for a name left at a call site sends them round to the
  same error, since its `usings` go only where a declaration changes. So `EditPipeline.VerifyAsync`
  takes the files the tool's own `usings` reaches, with no default for a new tool to inherit, and
  `MissingImports` names `usings` only for those. Anywhere else it names `rose_add_using` and every
  file the name failed in, each by its path -- relative to the calling session's directory where it
  lies under it, as the result names every path, which is where a path sent back is measured from --
  since that is what `filePath` is matched against and a name answered once for its first file
  leaves the others failing after the advice is taken.
- **A name matching two symbols is refused, and the address a result hands back resolves.** These
  are the two halves of addressing code by name, and each fails by producing a well-formed answer
  about something else. A resolver keyed on a candidate's name, containing type and assembly
  collapses every overload of a method into one, so `System.IO.File.WriteAllTextAsync` resolved to
  whichever overload the enumeration reached first and `rose_find_references` answered that nothing
  called it -- a confident zero, with nothing in it saying the question had been ambiguous. What
  separates overloads is their parameters, so the key carries them and the refusal lists every
  candidate. Then what it lists has to parse, which is the other half: `SymbolAddress`'s format
  exists so an address read out of one answer can be handed to the next call, and dropping a
  parameter's type arguments spelled `Scan(System.ReadOnlyMemory)` for a method taking
  `ReadOnlyMemory<char>` -- naming a type that does not exist, and matching nothing. Type arguments
  come off the path, where a caller should not have to know how a declaration spells its type
  parameters, and stay on parameter types, which are what tell two overloads apart.
- **Every tool resolves a name through `SymbolResolver`, against the compilation.** A second resolver
  answers some address differently, and which tool a caller met first decides what it learns about
  the grammar: a positional record property was readable and not renameable, and a type named for its
  namespace reachable by neither. See
  [the decision](../decisions/a-name-is-resolved-by-the-compilation-in-one-place.md).
- **A read falls back to metadata when source declares nothing the address reaches, and only
  then.** Both edges of that condition are a wrong answer. Narrowed to "the name is carried nowhere
  in the solution", the fallback never fires for any library symbol whose last segment something
  here also declares: `Microsoft.CodeAnalysis.Document`, `System.Collections.Generic.List` and
  `ISymbol.Name` were all refused on this repository, each answered with unrelated source members
  in other namespaces as though they were near misses -- so the larger a solution grew, the more
  library symbols it refused. Widened to cover every refusal, it answers from a referenced assembly
  while source did reach something, which is a confident answer about somebody else's class: an
  ambiguous match is several declarations here, a declaration ruled out by where it lives was still
  found, and a type declaring no explicit constructor is still the type the caller meant.
  The resolver decides it in one place, filling its metadata answer only when source reached
  nothing, and `SymbolNotFoundException` marks exactly the refusals where that held -- saying, on a
  read, that referenced assemblies were searched too. A lone segment reaches metadata through the declaration index, because no metadata name
  lookup finds `StringBuilder` spelled that way and the source search has always accepted a bare
  last segment -- demanding the namespace only of metadata is strictest where the caller knows
  least.
- **A project a caller names is refused when nothing carries it, never widened and never emptied.**
  Both wrong answers are well-formed: the whole solution's generated documents reported as one
  project's, or an empty reference list that reads as a symbol nobody uses and invites a deletion.
  `ProjectNames` is the one way a tool turns a `project` argument into projects -- by name ignoring
  case, by a multi-targeted project's name without its framework, or by the path to its project
  file -- and its refusal lists the names there are. `ProjectNamesTests` fails any other worker type
  that compares a project's name with a string itself.
- **Every facet a result returns is a filter the tool owes, and an overflow is answered with a
  smaller question, never a bigger artefact.** A fact computed on every item is a fact a caller wants
  to select on; one it can read and not ask about leaves two ways to narrow a large answer, reading
  all of it or text-searching it, and the second throws away the precision the semantic search was
  paid for. `ProducedFactTests` fails a facet with no argument of its name. Past its cap,
  `rose_find_references` returns the shape of its references instead of the first few in path order
  -- counts by project, test project, generated code and member, each group keyed by the value its
  narrowing argument takes -- because a first-N cut is an arbitrary sample that reads as the whole
  answer. A filter that keeps nothing says so and describes every reference instead, since an empty
  list reads as a symbol nobody uses. `truncated` means one thing, that raising the cap lists more,
  so an answer that lists nothing because it was asked to is not truncated. Nothing spills to a file
  the caller did not name: a read that writes to disk unasked leaves files nobody owns, and telling the
  caller to grep them concedes the reason the tool exists. `rose_diagnostics`, `rose_search_symbols` and
  `rose_debug_events` answer past their caps the same way; a search keeps its closest matches and an
  event page its events, since neither is a sample, and adds the shape of the rest. See
  [the decision](../decisions/a-list-past-its-cap-describes-itself.md).
- **Status may not report a field it cannot fill.** `GetStatusAsync` once passed `restore: null`,
  `loadSeconds: 0` and no load diagnostics, hard-coded, so every status answer on every solution
  carried the same three blanks. That is worse than omitting them: a failed restore reaches
  `degradedReasons` only through the restore report, so the workspace called itself healthy in
  exactly the situation it exists to warn about. Equally, do not report a signal that cannot mean
  what it says -- `targetFramework` was read from the project name, which carries a TFM only when a
  project multi-targets, leaving a permanent false alarm on the field that flags a wrong
  configuration. And whether a project's semantics can be trusted is asked of the compilation, never
  of MSBuild's chatter: MSBuild raises a `Failure` when NuGet's vulnerability audit cannot reach its
  feed, which names every project it could not audit and says nothing about whether they compiled.
  <br>
  The corollary decides result *types*, which is where it gets applied wrongly. A call that answers
  before a load has finished cannot fill a revision, a project list or a load-diagnostic list, and
  MCP gives a tool one output schema -- so `rose_workspace_open` returns a `WorkspaceSummary` and
  `rose_workspace_status` a `WorkspaceStatusReport`, rather than one shape with the awkward half
  nulled out. **Say it with the state, not with a null.** `WorkspaceState.Loading` is a fact about
  the workspace that implies a next action; a null field says only that something is unknown, and it
  can be missed in a way a required discriminator cannot. It is also the only shape carrying the
  activity log's percentages, so a poll can watch a load rather than merely wait for it. Do not
  reintroduce a second tool for this: `rose_workspace_open` was `rose_workspace_status` under another
  name, down to the same two lines of body, and not waiting is what gives it something to be.
- **A batch answers each entry, and one entry's mistake is that entry's status.** A tool that takes
  a list of independent requests -- tracepoints, breakpoints, ids to remove, symbols to read -- answers
  with one entry per request in the order given, each with a `status` that is the outcome or the
  reason there was none, so a caller can match an answer to what it sent without counting. Refusing
  the whole call for one bad entry sends the caller back to retry the good ones piece by piece, which
  is the turn count a batch exists to save; only what makes the call impossible as a whole is an
  error, and an empty list is one, since an answer with no entries reads as a call that worked. An
  entry that is waiting rather than wrong -- a breakpoint whose module has not loaded -- is a success
  that says so, never a refusal -- and one that will never bind, because the loaded module cannot
  carry it, says that instead, with why, since a caller told to wait waits for nothing. See [the decision](../decisions/a-plural-intent-is-one-call.md).
- **A fact about the load travels with the load.** Status re-describes the live snapshot on every call,
  so anything learned once per load -- the restore and where it wrote each project's output, the load
  diagnostics, the projects the worker's own MSBuild could not evaluate -- reaches a later status only
  through `LoadOutcome`, which a reload
  replaces. Passed to the load's report and not to `LoadOutcome`, it is said once and then the workspace
  reads `Loaded` again with nothing changed.
- **A project naming an SDK that the worker cannot evaluate degrades; a legacy one is a notice.** The
  design-time build runs in Roslyn's build host, a process of its own, so a worker whose MSBuild has lost
  its SDK still loads every project and reports nothing else wrong. An SDK project is exactly what the
  SDK's MSBuild exists to evaluate, so its failing here is this process going wrong. A project naming no
  SDK fails here by design -- its targets ship only with Visual Studio's MSBuild -- and calling that
  degraded would mark every UWP solution degraded. The reason calls the worker broken only when every SDK
  project failed here *and* the design-time build loaded each of them; a broken import or a malformed
  `Directory.Build.props` fails both, and restart advice for that is wrong.
- **An assembly the worker's own code cannot load is a fact about the worker, and status keeps it.** A
  framework or Roslyn assembly that fails to load once fails on every later call that reaches the same
  code, while the tools that do not reach it answer normally -- so the workspace reads `Loaded` while two
  tools are dead, and the loader's message names a file and nothing else. The worker's call-tool filter
  reads it off the exception (`AssemblyLoadFault`), says what it means and that `rose_workspace_reload`
  starts a fresh worker, and records it on the `WorkspaceHost`, which status reads on every call and a reload does
  not clear. A missing source file throws the same exception type naming a path, and a code fixer's or
  generator's own dependency names an assembly the worker was not started with -- decided by the missing
  assembly against the trusted platform list and the worker's directory, not by the throwing frame, since
  the JIT reports a missing dependency in its caller's frame, which can be Roslyn's. Neither is this, and
  telling a caller to restart the worker over them would be wrong advice.
- **A read from a degraded workspace says so, once, in one line.** A read cannot report what its
  workspace could not see: a project whose design-time build failed resolves nothing and so reports
  nothing, and a generator that did not load writes nothing for the compiler to complain about. So
  `diagnostics: []` from a degraded workspace is not the fact it is from a healthy one, and without a
  notice the two read the same -- an agent treats the zero as a gate and moves on. The snapshot a read
  is handed leads its notices with the first reason's opening sentence, cut to a ceiling since one can
  quote every message MSBuild gave, a count of the others and a pointer to `rose_workspace_status`;
  every read passes the snapshot's notices on, and a batch says them once rather than on every entry. The reasons in full, each with its fix, are status's: the notice rides
  on every read, and every reason on every read would be read past. It is decided in the worker, in
  `WorkspaceHost.ReadAsync`, rather than beside attribution in the broker, because the broker holds only
  the last status a client asked for, which cannot see a reload the worker made on its own or an
  assembly a tool failed to load a call ago -- exactly when a clean answer is least to be trusted. What
  it reads is the newest full description of the current load, the load's own or a status call's since,
  plus the process's assembly faults, so no read pays for running every project's generators. Status and
  writes do not carry it: status lists the reasons itself, and a write's verdict is the compile it ran.
  A read that builds its notices without the snapshot's drops this with them.
  <br>
  The notice is written for whoever is asking. A reason the person accepted saying nothing, or one the
  calling session acknowledged, is left out; one accepted with a note is said in the person's words. The
  broker knows those and the worker does not, so it sends them with every call it forwards
  (`ReasonHearing`, in `_meta`), and the worker leaves out only what that list covers **for the reason's
  kind and every project the reason names**, or for a reason naming none every subject it is about -- the
  assemblies that would not load, the platform chosen -- never a reason wholesale, never a kind wholesale. A reason
  nobody accepted leads, and a kind or a project nobody accepted is said as it always was, because the
  failure this way round is a clean answer from a workspace somebody quieted for a different reason. See
  [the decision](../decisions/a-reason-is-accepted-by-the-person-per-solution-kind-and-project.md).
- **A reason's kind is named in code, and its text says it.** Status gives every degraded reason and every
  structured notice a `health` entry -- kind, effect, projects, first seen, acceptance -- beside the text in
  full, and both are written from one list in `WorkspaceStatusReporter.WithReasons`, which is what lets a
  read pair them back up. An acceptance is keyed on the kind and the project, so a reason given a kind
  derived from its wording, or the wrong projects, is either silenced by an acceptance that was never about
  it or never covered by the one that was. A note is health too, and never makes a workspace degraded.
- **What says nothing is counted, not listed.** A status answer for a solution of two hundred
  projects that all loaded was two hundred entries saying so, about 25k tokens before the part that
  mattered; a solution-wide diagnostics pass over two unrestored projects was 44k errors saying only
  that restore did not run, burying every real one. So status lists the projects with something wrong
  and carries `projectCount` for the rest, and a solution-wide pass names an unrestored project with
  its error count instead of listing them. The trimmed half stays one argument away (`includeProjects`,
  or naming the project), and neither is trimmed where it is a diff's baseline -- verification
  compares the whole solution before and after, and leaving a project out there hides what an edit
  broke in it. What verification reports is held to the same rule: in a compiled project whose errors
  were restore's before the edit (`DiagnosticsService.AreRestores`: a name that does not resolve, where
  no restore output was found or the project's own restore failed, matched by path), the names that do
  not resolve are named with their count, in neither `introducedDiagnostics` nor
  `preexistingErrorCount`, because a type from a package that never restored is evidence about the
  restore and not the edit. Asked of the errors before the edit, not after: a project with no packages,
  or whose only package is an analyzer that failed to restore, compiles clean, and the first name an
  edit leaves unresolved there would make it restore's, and a name the edit misspelled, which no
  import answers, would leave the answer as the restore's. Of the new unresolved names, only those no
  import would answer are set aside (`MissingImports.ImportWouldAnswerAsync`): one unresolved name
  already there makes a project restore's, and the `List<int>` the next edit writes without its
  `using` is still that edit's, listed, suggested and imported. Only those ids are set aside, on both sides of the edit, so
  `introducedDiagnostics`, `preexistingErrorCount` and `resolvedDiagnosticCount` cover the same errors:
  a type mismatch, or a member missing from a type that did resolve, is counted as any other error is,
  in a restore's project or not. And the errors already there are said to be somewhere: a count alone
  reads as breakage nobody can place, so a write names the projects holding them, and the files holding
  the analyzer ones by path, since two files of one name are two files.
- **A restore that one project failed is that project's reason.** A solution's restore stops at the
  first project it cannot take -- a platform whose workload is not installed, `NETSDK1147` -- and
  writes every other project nothing, though each restores on its own. Reported as the solution's
  failure, that blocks every answer, names no project, and leaves the rest without their packages, so
  their errors describe the missing restore rather than their code. So `RestoreRunner` restores on its
  own each project the failed restore left stale or named on an error line -- the project that broke it
  can hold an assets file newer than its inputs, and left out it is never tried and the restore reads
  as a success -- and `restore.failed` lists the ones that fail that too; the reason then covers those
  projects by name, as `MayAffectSomeProjects` unless they are every project, says the codes their
  errors carry (warnings name codes too, and say nothing about why a restore failed), and any other
  project with no restore output keeps the unrestored reason. Each runs as the solution's restore
  would run it, from the solution's folder and with `SolutionDir` and its siblings set: a
  `Directory.Build.props` built on `$(SolutionDir)` fails every project restored without them, and
  the folder decides which `global.json` picks the SDK; a `;` or `,` in the solution's path is
  escaped, since MSBuild's command line splits values on both. A failure no project accounts for -- a
  package source that cannot be reached (`NU1301`), the solution file's own error, or no error line at
  all -- fails every project alike, so the pass is not tried and it stays the solution's reason; so
  does a project opened as the solution, which has no other restore to run. A project that cannot
  restore fails the solution's restore on every load, so the pass is bounded: it passes over projects
  `dotnet restore` writes nothing for (naming no SDK and no `PackageReference`) and stops at a time
  budget. The budget must not pick the culprit, so the projects the errors name go first, the first
  project tried has a restore's whole timeout, a restore the budget stops is not reached rather than
  failed, and a restore that leaves any project unreached is no success.
- **Restore output is looked for where restore writes it.** One probe (`RestoreRunner.HasNoRestoreOutput`)
  decides whether a load restores, which projects `restore.unrestored` names, and whether a project's
  unresolved names are restore's. Restore writes into `MSBuildProjectExtensionsPath`, which is the
  project's `obj/` only by default: `UseArtifactsOutput` moves it to `artifacts/obj/<project>/`, and a
  `BaseIntermediateOutputPath` outside the project folder moves it anywhere. Looked for in `obj/` alone,
  such a project reads as unrestored after a restore that worked, so the workspace degrades, every load
  restores again, and a name that does not resolve there for a reason of its own reads as restore's
  and is set aside from what a write reports. So a
  project with no assets file in its own `obj/`, or one level below it, is evaluated for
  `ProjectAssetsFile` under the load's properties and the ones a solution build defines, and judged
  there (`EvaluatedAssetsFiles`). Only such a project, since an evaluation costs what a directory
  listing does not, and a solution laid out the usual way then evaluates nothing. Once per load: the
  answer travels on the load into every snapshot, so a later question looks where the load looked. `obj/`
  is still asked first, so a project that moved its output and kept an old assets file in `obj/` is
  judged by that one.
- **A fixer that declines is the same as no fixer.** `rose_list_code_fixes` dropped a diagnostic
  whose providers offered nothing from `fixes` and from `unfixableIds` both, so it disappeared from
  the answer entirely -- which is exactly what the second list exists to prevent. CS0103 is what
  found it: two fixers claim it and neither had anything to say.
- **A stale build output is a notice, never a degraded reason.** `Degraded` means these answers
  cannot be trusted, and they are exactly as good with a stale `bin` as without one, because they
  come from source. It is also the ordinary state of a solution somebody is editing, so putting it
  in `degradedReasons` would mark almost every workspace on the machine degraded -- the same
  emptying of the word that narrowed the MSBuild-failure count and took `targetFramework` out of the
  project name. It is still said, because what it warns about does not present as a build failure:
  it presents as a test failing for a reason that has nothing to do with the change. An analyzer
  rebuilt after the worker loaded it is the same kind of fact and is said the same way, on every
  read, as a notice (see [analyzers-and-generators.md](analyzers-and-generators.md)).
- **What every item of a list shares is said once, and a narrowing says what it left out.** An
  outline that repeated its file, project and source line on every member cost ten times what the
  member names did, and on a large type overran what a client accepts -- so the caller read the file,
  which is the read the tool exists to replace. Put a field that is constant across a result's items
  on the result, or on the thing the items belong to, and leave out a flag an item does not have.
  The other half is the one a cap or a filter breaks: an empty or short list reads as the whole
  answer, so whatever narrowed it carries a total and a notice. `ResultBudgetTests` holds the per-item
  cost. See [the decision](../decisions/an-outline-is-cheap-by-default.md).
  <br>
  `rose_find_references` lists its references by file for the same reason: the path, the project and
  whether it is a test project are said once per file rather than on every hit. And the part of each
  path every file shares, the directory the caller runs in, is said once as `relativeTo`, by the broker,
  which is the only process that knows it; see
  [the decision](../decisions/a-path-a-read-returns-is-relative-to-the-caller.md).
  <br>
  A write's `changedFiles` is the one list a narrowing must not reach early: `WorkspaceManager` reads
  all of it to say which sibling solution compiles the same files, so a worker that cut it would hide
  a sibling whose files fell past the cut. Every write names twenty at most, and the broker cuts the
  list after the manager has answered -- and names the paths relative to the caller's directory only
  after that too, since the sibling check reads them absolute.
- **A write result says what the writer owns, once, and never the caller's input back.** What an
  edit wrote is nearly always what its caller sent, so an applied write leaves its diff off unless
  `includeDiff` asks, and says instead where each file changed and what it normalised (`changedFiles`:
  lines, and line endings rewritten, which no diff can show). A preview keeps the diff, because a
  preview is the diff; past sixteen thousand characters even that is left out, with a notice naming
  where it still is -- `git diff` for an applied write, a narrower preview for one that is not. A path is
  named once: a result about one file names it as the first changed file rather than in a field of its
  own, relative to the calling session's directory where it lies under it, so it means one file
  however it is sent back (see [solution-routing.md](solution-routing.md)). And a notice is said
  only where it is true of this call and is not already a field: whether it was a preview is
  `applied`, whether anything compiled is `verified`, the errors introduced, resolved and already there
  are counts, and the dependents a narrowed scope skipped are a list. The one thing a count cannot
  say is that part of the errors already there are analyzer errors, which `rose_diagnostics` leaves
  out unless `includeAnalyzers=true`, so a count beside its zero reads as the two tools disagreeing:
  a write says how many, where there are any. What holds for every call -- that
  analyzers run where a write lands -- is in the descriptions. A line stating *which* compile ran is a
  fact about the call and stays. A notice that fires on every call carries no information and teaches
  the caller to skim the channel the rare ones arrive on; one guarded on the kind of edit rather than on
  the case that makes it true ends up contradicting the field beside it. `WriteForCaller` and
  `WritePaths` do the shaping in the broker for every write, so a writing tool added later is shaped
  without knowing it is, and `WriteResultTests` fails a write result type `WritePaths` does not know.
