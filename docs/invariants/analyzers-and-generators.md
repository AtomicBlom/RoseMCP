# Analyzers and generators

Read before changing analyzer loading, `RoseMcp.XamlStubs`, or anything handing Roslyn an `AnalyzerReference`.

- **Analyzer assemblies are never loaded from where they live.** They are shadow-copied first. A
  loaded assembly is held open for the life of the process, and this process lives for hours, so
  loading them in place means the user cannot rebuild their own generator -- `dotnet build` fails
  with MSB3021. There is a regression test for this; do not "simplify" it away.
- **A rebuilt analyzer is said on every read, and never reloaded in place.** An assembly cannot be
  unloaded, and the loader copies each path once per process, so after somebody rebuilds their
  generator or analyzer every diagnostic, generated file and fix still comes from the build that was
  loaded -- and with nothing to say so, the agent iterating on an analyzer reads its old behaviour as
  the new one's. The read barrier compares each analyzer reference on disk, once per distinct path,
  with the stamp the loader recorded when it copied the file (not a stamp taken at the end of the
  load, which a rebuild landing mid-load would slip past), and every read and status name the
  assembly and say that `rose_workspace_reload` picks it up. It is a notice, not a degraded reason:
  the answers are stale in one named way, not untrusted. It never reloads the solution in place,
  because that takes the same copies from the same loader, so the record survives an in-place
  reload, and a file missing mid-rebuild keeps the verdict it had. The worker's own analyzers -- the
  XAML stub generator -- are left out: they change only with a new worker. The broker hears of it
  from the worker's info, asked after every call, and where a person has turned the setting on the
  sweep starts a new worker once the old one has gone a minute unused (see
  [transport-and-lifetime.md](transport-and-lifetime.md)).
- **Each analyzer directory loads into an `AssemblyLoadContext` of its own, and a dependency is
  never resolved by simple name alone.** A solution spanning several target frameworks carries a
  generator per framework and the versions differ -- one 96-project solution holds four versions of
  `Microsoft.Extensions.Logging.Generators`, and a package ships the same version twice again under
  `roslyn3.11` and `roslyn4.x`. A context holds one assembly per identity, so loading them together
  means the second of each pair does not load; a map keyed on the simple name means whichever
  arrived last answers for all of them, and the runtime rejects the mismatch with
  `FUSION_E_REF_DEF_MISMATCH` (0x80131040). Either way the result is not an error but an analyzer
  that produces nothing, silently, while MSBuild goes on passing it to the compiler. The directory
  is the unit of isolation because that is the unit a package is laid out in: one file per name, so
  one version of each. Satellite assemblies belong to the directory above the culture folder they
  sit in, not to that folder. `AnalyzerVersionIsolationTests` fails with the production HRESULT if
  this is undone.
- **A context resolves from its whole directory, not only from what MSBuild declared.** The analyzer
  list a project carries is the set of entry points, not the closure of what they call: the SDK's
  `Microsoft.CodeAnalysis.CSharp.NetAnalyzers` calls into `Microsoft.CodeAnalysis.NetAnalyzers`
  beside it, and the interop generators into `Microsoft.Interop.SourceGeneration`, none of which any
  project lists. Resolve only the declared set and those assemblies load as a fraction of their
  types and none of their fixers -- which reads as a file with nothing to fix in it. Probing the
  directory is also what shadow-copies a dependency nothing asked for by name, so the lock this
  loader exists to avoid is not reintroduced through the dependency.
- **The compiler's own assemblies always come from the host.** `Microsoft.CodeAnalysis*`,
  `System.Collections.Immutable` and `System.Reflection.Metadata` resolve to the default context
  even when an analyzer directory ships its own. An analyzer that loads a second Roslyn is handed a
  `GeneratorInitializationContext` whose type it does not recognise as the one it was built
  against, which fails in a way that reads as the generator being broken rather than as two
  compilers being loaded.
- **A XAML project's generated half is synthesised, and says so.** The markup compiler runs only in a
  real build, so `MSBuildWorkspace` hands us code-behind missing its base type, its `x:Name` fields
  and `InitializeComponent` -- 2030 phantom errors in one project of a 50-project UWP app.
  `RoseMcp.XamlStubs` parses the markup and generates that partial. Element types resolve out of the
  Roslyn type universe; anything that does not resolve is left out and reported, never faked. Check
  changes against the `.g.i.cs` files a real build leaves in `obj` -- that comparison is what found
  the four things reasoning had missed, and it agrees exactly today.
  <br>
  **The markup a project owns is what the SDK's default glob would give it, not every `.xaml` beneath
  it.** The design-time build reports no XAML items, so `XamlItemReader` globs the project's folder,
  and it skips what the SDK skips: build output, every folder whose name starts with a dot, and the
  folders the project's own `DefaultItemExcludes` names. Miss one and another project's views are
  attached to this one -- an agent's worktrees under `.claude` hold a whole copy of the repository,
  and a project that carries others in a submodule keeps them out with `External/**` -- and the workspace
  reports markup that nothing in the project compiles.
- **Nothing is stubbed where the markup compiler is itself a generator.** Uno Platform writes WinUI
  markup against WinUI's names, but its XAML compiler is a source generator shipped beside `Uno.UI`,
  so it runs in the workspace and its partials are already there. Generators cannot see each other's
  output, so the emitter's check for an existing `InitializeComponent` never catches it, and a stub on
  top duplicates every named field -- hundreds of CS0102 and CS0229 in a project that builds clean.
  The signal is which assembly defines the dialect's marker type, not which SDK the project is on:
  Uno's Windows target takes those types from the Windows App SDK, and needs the ordinary treatment.
  <br>
  **Markup in no dialect RoseMCP knows is not reported broken where its own generator compiles it.**
  A framework outside those dialects writes markup in a namespace of its own and compiles it with a generator
  of its own, so no dialect is chosen and nothing is stubbed -- and none is needed. Saying the
  code-behind reports errors that are not real would then be the false statement, on every load. The
  stub generator cannot tell the two apart, for the same reason as above, so it names the classes it
  left alone and the worker asks the finished compilation: where every one has an
  `InitializeComponent` a generated file declares, `XamlCompiledElsewhere` names that generator and
  `xaml-no-dialect` is not raised. One class nothing compiles keeps the reason.
  <br>
  **Nor where the project has no code-behind for it.** The markup an SDK-style project holds is found by
  globbing its folder, so a test project's fixtures for builds of their own come in with it, though its
  `Compile` items leave their code out. Their classes are declared nowhere in the project, so nothing
  calls an `InitializeComponent` or a named element that is not there, and there are no false errors
  to warn about. The worker counts the classes the project's own source declares
  (`XamlCompiledElsewhere.Declaring`), and `xaml-no-dialect` is raised only where that is more than none.
  A count nobody worked out is null, not zero, and keeps the reason: a default of zero would turn the
  warning off for every report built on a path that never asked. Markup naming no class has a count of
  none without a compilation, and the worker sets it so.
- **Never hand Roslyn a custom `AnalyzerReference`.** Its serializer switches on the concrete type --
  `AnalyzerFileReference`, `AnalyzerImageReference`, and an interface nested inside an internal class
  -- and throws `Unexpected value` on everything else. It checksums a project's analyzer references
  whenever it builds the index behind `FindDerivedClasses`, which every member-level find-references
  and rename reaches through `FindImplementedInterfaceMembers`. The stub generator used to be an
  in-memory subclass, for the good reason that there was then no analyzer assembly to ship or
  version-match, and that made those two tools throw on every solution containing XAML -- while
  type-level searches, which never build that index, went on working and hid it. It is a real
  assembly now, loaded as an `AnalyzerFileReference` through the shadow-copying loader, which is
  also what keeps it rebuildable. Two tests in `XamlWorkspaceTests` fail with `Unexpected value` if
  anyone wraps it again; the fixture's `Greeter` exists only to force that walk. Roslyn constructs
  the generator itself now, so there is no callback to hand it -- it reports through one generated
  document, which `GeneratedDocumentService` hides and `XamlStubReportReader` parses.
