namespace RoseMcp.Contracts;

/// <summary>
/// What each tool says about itself, shared by the broker facade and the worker so the two cannot
/// disagree.
/// <para>
/// They did disagree. Both hosts carried their own copy, five of them had drifted, and in every case
/// it was the broker's -- the one an MCP client actually reads -- that said less. A description is
/// the only thing that gets read when a tool is already under consideration, so a stale copy is a
/// tool that loses to grep for a reason nobody can see.
/// </para>
/// <para>
/// Each one says what the tool does, why to prefer it over the obvious alternative, and what it
/// costs or will not do. The second of those is the part that matters: an agent reaching for grep is
/// not choosing badly between known options, it is not aware there was a choice.
/// </para>
/// </summary>
public static class ToolDescriptions
{
	/// <summary>
	/// How the four tools that address one symbol describe their arguments. Shared so the naming
	/// half cannot be explained on one tool and left off another, which is how a caller learns that
	/// a position is the only way in.
	/// </summary>
	public const string SymbolArgument =
		"The symbol by name, as Namespace.Type.Member. Add a parameter list to pick an overload, and "
			+ "Type.Type or Type..ctor for a constructor. Preferred over a position: it needs no grep "
			+ "first and does not go stale when an earlier edit moves the line.";

	/// <summary>
	/// The reads that are plural by intent take a list, each name answered on its own, and only a list:
	/// one spelling, so a caller with one symbol learns nothing extra to ask about several. The grammar
	/// is <see cref="SymbolArgument"/>'s, kept short here since that is where it is explained.
	/// </summary>
	public const string SymbolsArgument =
		"Symbols by name, as Namespace.Type.Member, each answered on its own. Add a parameter list to pick an "
			+ "overload, Type..ctor for a constructor. Preferred over a position.";

	public const string FilePathArgument =
		"Path to the file: absolute, or relative to where your session is running. Give it with line and "
			+ "column to point at a symbol, or on its own to say which file a name is declared in.";

	public const string LineArgument =
		"One-based line number. Only needed when pointing at a position rather than naming a symbol -- "
			+ "which is the way to reach a local variable or a parameter, since neither is declared "
			+ "under a name this can find.";

	public const string ColumnArgument = "One-based column, pointing at the identifier itself.";

	/// <summary>
	/// auto compiles the file's own projects for a body change or an effectively private member, and
	/// their dependents otherwise -- a public member added, reshaped or removed breaks its dependents
	/// by construction. The reasoning is here rather than in the argument text, which a caller reads
	/// only to decide whether to narrow it.
	/// </summary>
	public const string VerifyScopeArgument =
		"How much to compile: auto (the default), file, dependents, or solution. file is fastest, and "
			+ "names the dependents it left out.";

	/// <summary>
	/// The workspace argument, on nearly every tool. It was 258 characters and appeared thirty times
	/// -- 21% of every <c>inputSchema</c> byte on the wire, spending the caller's context on an
	/// argument they are being told to leave out. The clause it drops, about a directory holding
	/// several solutions, is already in the error the broker returns when that happens, which is the
	/// only moment it is worth reading.
	/// </summary>
	public const string WorkspaceArgument =
		"Solution, project or file path picking the workspace. Usually omitted: inferred from other "
			+ "arguments or the working directory.";

	/// <summary>
	/// The key every result carries, accepted wherever <see cref="WorkspaceArgument"/> is. Short for
	/// the same reason that one is: it appears on every routed tool. Why a key resolves only while its
	/// workspace is loaded, and what to do when it does not, is in the error that says so.
	/// </summary>
	public const string WorkspaceKeyArgument =
		"Instead of workspace, the key a result carried.";

	/// <summary>Which live-app session, on every tool that works against one.</summary>
	public const string SessionArgument = "The session id returned by rose_debug_attach.";

	/// <summary>
	/// The arguments themselves, from here rather than from each host's own copy.
	/// <para>
	/// Both hosts declared their own, and eight had drifted -- in every case the worker's said more
	/// and the broker's, the one an MCP client actually reads, said less: whether a solution-relative
	/// path is accepted was stated only on the side no client can see. One constant per argument is
	/// what a parity test can assert; two copies are what it found.
	/// </para>
	/// </summary>
	public const string ApplyArgument =
		"Write the change; false previews it as a diff.";

	/// <summary>
	/// Shared by every writing tool. An applied write says where each file changed rather than echoing what
	/// the caller sent, so the diff is opt-in there; a preview carries it regardless.
	/// </summary>
	public const string IncludeDiffArgument =
		"Also return an applied write's diff.";

	public const string ExpectedRevisionArgument =
		"Refuse if the workspace has moved past this revision.";

	public const string VerifyArgument =
		"Compile afterwards, with analyzers where it wrote, and report what the change broke and resolved.";

	public const string VerifySolutionArgument =
		"Compile the whole solution afterwards and report what the change broke.";

	public const string MemberArgument =
		"The member, as Namespace.Type.Member. Add a parameter list to pick an overload.";

	public const string DeclarationArgument =
		"The member or type, as Namespace.Type.Member. Add a parameter list to pick an overload.";

	public const string PartialFilePathArgument =
		"Which file, when the name is declared in more than one -- a partial type or member. The whole "
			+ "path: absolute, or relative to where your session is running.";

	public const string UsingsArgument =
		"Imports the code needs, ensured in the same file: System.Text, static System.Math, or Json = "
			+ "System.Text.Json. One already in scope is reported, not added.";

	public const string SignatureUsingsArgument =
		"Imports the parameter types need, as System.Text, ensured in each file whose declaration changes.";

	public const string ProjectFilterArgument =
		"Limit to one project, by name or by the path to its project file.";

	public const string SingleFilePathArgument =
		"Path to the file: absolute, or relative to where your session is running.";

	public const string DiagnosticFilePathArgument =
		"One file to analyse. Giving it is what says the scope is that document.";

	public const string DiagnosticProjectArgument =
		"One project to analyse, by name or path. Giving it is what says the scope is that project.";

	public const string DiagnosticScopeArgument = "document, project, or solution. Defaults to solution.";

	public const string MinimumSeverityArgument =
		"Lowest severity to report: hidden, info, warning, or error. Defaults to warning.";

	public const string IncludeAnalyzersArgument =
		"Run analyzers as well as the compiler, as a write does where it wrote. Much slower over a whole solution.";

	public const string MaxDiagnosticsArgument = "Most diagnostics to list; past it, their shape instead.";

	public const string DiagnosticIdFilterArgument = "Only diagnostics with this id, as CS0103.";

	public const string DiagnosticIsGeneratedArgument = "true: only diagnostics in generated code; false: only the rest.";

	public const string MaxReferencesArgument = "Most references to list across the symbols; past it, their shape instead.";

	public const string DefinitionsOnlyArgument =
		"Return where it is declared, how many uses there are and their shape, without listing them.";

	public const string ReferenceProjectArgument =
		"Only references compiled by this project, named or given as the path to its project file.";

	public const string ContainingMemberArgument =
		"Only references inside this member: Type.Member, or a name alone for every type's.";

	public const string IsTestProjectArgument = "true: only references in test projects; false: only the rest.";

	public const string IsGeneratedArgument = "true: only references in generated code; false: only the rest.";

	public const string IncludePreviewsArgument =
		"Give each location its line of source. On by default; off is much smaller.";

	public const string MaxImplementationsArgument = "Maximum matches to return.";

	public const string SearchQueryArgument = "Name or abbreviation to search for.";

	public const string MaxSearchMatchesArgument = "Most matches to list, closest first; past it, the shape of the rest too.";

	public const string SearchKindArgument = "Only matches of this kind: NamedType, Method, Property, Field, Event or Namespace.";

	public const string IncludeInheritedArgument = "Also list what the base classes contribute. Off by default.";

	public const string IncludeDocumentationArgument =
		"Add the first sentence of each type's and member's summary. Off by default.";

	public const string IncludeSignaturesArgument =
		"Add each member's full signature, which tells overloads apart. Off by default.";

	public const string IncludeTriviaArgument =
		"Match the body's text, not its tokens, so find can lie inside a // comment or string, or take "
			+ "whole comments with the code under them. Spacing matters; replace is written as given. A match "
			+ "cutting into a comment or string and on into code is refused.";

	public const string AttributeParameterArgument =
		"Put the attribute on this parameter of the named member, by name, rather than on the member "
			+ "itself. A parameter's attribute is otherwise reachable only by rewriting the whole signature.";

	public const string ArityArgument =
		"How many type arguments the use site supplies, where the name is not written with them.";

	public const string MaxCandidatesArgument = "Maximum candidates to return.";

	public const string HintNameArgument =
		"Hint name of the generated document, for example Widget.Greeting.g.cs.";

	public const string NewNameArgument = "The new name.";

	public const string RenameOverloadsArgument = "Also rename overloads of the same method.";

	public const string RenameInCommentsArgument = "Also rename occurrences inside comments.";

	public const string RenameInStringsArgument = "Also rename occurrences inside string literals.";

	public const string DiagnosticIdArgument = "The diagnostic id to fix, for example CA1822.";

	public const string FixScopeFilePathArgument = "A file in the scope to fix; the fix has to start somewhere.";

	/// <summary>
	/// Defaults to document, where <c>rose_diagnostics</c>' scope defaults to solution -- the same
	/// name and the same values at opposite ends of the range, which is worth saying rather than
	/// leaving to be discovered. Reading the whole solution is cheap and answers a question the caller
	/// probably has; rewriting every occurrence in it is a change they have to have asked for.
	/// </summary>
	public const string FixScopeArgument =
		"document, project, or solution. Defaults to document -- narrower than rose_diagnostics, since "
			+ "this one writes.";

	public const string RemoveUnusedUsingsArgument =
		"Also drop using directives the file does not need. Off by default.";

	public const string MovedTypeArgument =
		"The type to move out, as Namespace.Type. Type arguments and qualification are ignored.";

	public const string AddToTypeArgument = "The type to add to, as Namespace.Type.";

	public const string MembersCodeArgument = "One or more whole declarations.";

	public const string AfterArgument = "Put them after this member, by name; Greet(string, int) picks an overload.";

	public const string BeforeArgument = "Put them before this member, by name; Greet(string, int) picks an overload.";

	public const string ParametersArgument =
		"The parameters it should have, written as they would go between the parentheses. Leave it off to keep them.";

	public const string AccessibilityArgument =
		"public, internal, protected, private, protected internal or private protected. Leave it off to keep it.";

	public const string ArgumentsArgument =
		"What to pass at existing call sites for a new parameter with no default, as name=expression.";

	public const string NamespacesArgument =
		"Imports to ensure: a namespace as System.Text, a type's static members as static System.Math, or an "
			+ "alias as Json = System.Text.Json. The using keyword and semicolon are optional.";

	public const string MoveMemberArgument =
		"The member to move, as Namespace.Type.Member. Add a parameter list to pick an overload.";

	public const string TargetTypeArgument = "The type it moves into, as Namespace.Type.";

	public const string NewFilePathArgument =
		"Where the file goes: absolute, or relative to where your session is running.";

	public const string ExtraUsingsArgument =
		"Imports on top of whatever the code turns out to need: System.Text, static System.Math, or Json = "
			+ "System.Text.Json.";

	public const string NewFileProjectArgument =
		"Which project compiles it, where the path is inside more than one project's directory.";

	public const string ResolveUsingsArgument =
		"Work out the namespaces the code needs and add the ones with a single answer.";

	public const string CommentArgument =
		"The comment: plain text taken as the summary, or the whole thing as XML.";

	public const string AttributeActionArgument =
		"set, add, or remove. Defaults to set, which replaces the one of that name and refuses where "
			+ "there are several.";

	public const string ConfigurationArgument = "MSBuild configuration to load under, for example Debug-2027.";

	public const string PlatformArgument = "MSBuild platform to load under, for example x64.";

	public const string PropertiesArgument = "Further MSBuild properties, each as Name=Value.";

	public const string IncludeSourceArgument =
		"Also return each declaration's source text.";

	public const string OutlineTypeArgument =
		"The type, as Namespace.Type. One of this and filePath.";

	public const string OutlineTypesArgument =
		"Types, as Namespace.Type, each outlined on its own. One of this and filePath.";

	public const string OutlineFilePathArgument =
		"The file to outline, only what it declares. One of this and symbols.";

	public const string OutlineMembersArgument =
		"Only members whose name contains this, ignoring case.";

	public const string MaxOutlineMembersArgument =
		"Maximum members to list, across every type.";

	/// <summary>
	/// rose_symbol_info's cap, its own rather than the outline's because the outline's spans every type
	/// in a file and this one has only the type asked about. The filter is shared: "only members whose
	/// name contains this" is the same sentence whichever tool narrows by it.
	/// </summary>
	public const string MaxSymbolMembersArgument =
		"Maximum members to list, across the symbols.";

	/// <summary>
	/// Its own rather than the outline's, which names outlining. The type argument is shared, because
	/// "the type, as Namespace.Type" is the same sentence whatever is then done with it.
	/// </summary>
	public const string SplitOptionsFilePathArgument =
		"The file to read. One of this and symbol; every type it declares is answered for.";

	public const string ResolveNameArgument =
		"The name as the code spells it: Encoding, List<int>, Encoding.UTF8, or System.Text.Encoding.";

	public const string ResolveFilePathArgument =
		"The file it is used in. Scopes the search to what that project can reach, and is the only way to "
			+ "know what is in scope there already.";

	public const string FormatFilePathsArgument =
		"Paths of the files to format: absolute, or relative to where your session is running.";

	public const string SplitFilePathArgument =
		"Path to the file to split: absolute, or relative to where your session is running.";

	public const string TargetPathArgument =
		"Where to put it. Relative to the file being split rather than to your session, unlike every other "
			+ "path here; defaults to <typeName>.cs beside it.";

	public const string DeclarationCodeArgument =
		"The whole declaration, attributes and documentation comment included.";

	public const string ReplaceArgument = "What to put in place of find. Empty removes the matched code.";

	public const string PositionArgument =
		"start or end, to insert code rather than replace the body. end means before a closing return or "
			+ "throw, since anything after one is unreachable.";

	public const string CallSitesArgument =
		"qualify to write the new type in front of every call, or usingStatic to import it in each "
			+ "calling file. Defaults to qualify.";

	public const string FileCodeArgument =
		"The C#: a whole file, or just the declarations, in which case a namespace is added.";

	public const string FixTitleArgument =
		"Which fix, when the diagnostic offers several. Matched against the fix titles; the first offered "
			+ "runs when it is omitted.";

	public const string BodyCodeArgument =
		"The body: statements, a block in braces, or => expression;. Leave it off when using find, and "
			+ "pass just the statements to insert when using position.";

	public const string FindArgument =
		"Code to find inside this body and replace, matched on the tokens so indentation and line endings "
			+ "do not matter. A comment in it is refused, since the matching cannot see one.";

	public const string AttributeArgument =
		"The attribute as it appears in source, brackets optional: Obsolete(\"use Parse\").";




	/// <summary>
	/// The live-app arguments, cited by the broker's tools and by the host's alike.
	/// <para>
	/// Four layers spelled each of these: the broker declared it, the session forwarded it, the host
	/// declared it again and the session object took it. <c>justMyXaml</c> had two descriptions, one
	/// on each declaring end, and nothing said they should agree -- so a caller reading the broker's
	/// and a maintainer reading the host's were told different things about the same argument.
	/// </para>
	/// </summary>
	public const string ProcessIdArgument =
		"A local process owned by the current user. ApplicationFrameHost, which owns a packaged app's window, "
			+ "attaches to the app inside it.";

	/// <summary>
	/// Whether to open the inspector window on the new session.
	/// <para>
	/// Under the per-argument budget, so it says what the values mean and when to touch them, and
	/// leaves out that only an http broker can honour it -- a caller that hits that gets the whole
	/// sentence back in the session's notice, which is where it is actually useful.
	/// </para>
	/// </summary>
	public const string ShowInspectorArgument =
		"Open the RoseMCP Inspector on this session: userPreference (default) honours what the person "
			+ "chose in the Inspector, always opens it, never does not. Leave it alone unless somebody asked "
			+ "to see it, or asked not to be interrupted.";

	public const string ExecutablePathArgument = "Path to a local .NET executable (.exe).";

	public const string LaunchArgumentsArgument = "Optional command-line arguments.";

	public const string AppUserModelIdArgument = "The app user-model id, e.g. MyApp_1a2b3c4d5e6f7!App.";

	public const string AfterSequenceArgument =
		"Return only events past this cursor -- every answer carries the one it was written at. 0 is "
			+ "everything buffered.";

	/// <summary>
	/// How a caller gets back to one event after a page of them was cut short. Said as the answer to
	/// that problem rather than as "read one event", because the caller reaching for it has a
	/// truncated page in front of it and is looking for a way out, not for a lookup.
	/// </summary>
	public const string EventSequenceArgument =
		"Return just this one event, whole: every field it carries, logged values included -- use it "
			+ "when a page came back truncated. Empty if not buffered: below oldestAvailable it was "
			+ "dropped, above totalObserved it has not happened. Overrides the rest.";

	public const string EventExceptionTypeArgument = "Only exceptions of this type, by full or short name.";

	public const string MaxEventsArgument =
		"Maximum events in this page (default 500). Lower it when you only need to see whether something "
			+ "is happening.";

	/// <summary>
	/// A list of objects rather than a list of locations sharing one message and one condition,
	/// because neither is shared in practice: a message interpolates the locals of the method it is
	/// in, and a condition names them, so the entry, exit and branch of one path each want their own.
	/// No JSON example: the item schema already spells the shape, and every quote in an example costs
	/// six characters of the surface's budget once the listing escapes it.
	/// </summary>
	public const string TracepointsArgument =
		"One entry per method on the path, each with its own message and condition; only location is required.";

	/// <summary>A list of objects for the reason <see cref="TracepointsArgument"/> gives.</summary>
	public const string BreakpointsArgument =
		"One entry per method to break on, each with its own condition and timeout; only location is required.";

	/// <summary>
	/// The debugger's location grammar, said to be the one the rest of the surface uses. It is the
	/// same <c>Namespace.Type.Method</c> a <c>symbol</c> argument takes -- and nothing said so, so a
	/// caller who had just addressed the same method by name for an edit had no reason to think this
	/// took the same string. The assembly prefix is a choice rather than a requirement, because the
	/// module is found by what it declares and not by what it is called.
	/// </summary>
	public const string TracepointLocationArgument =
		"The method to trace, as the Namespace.Type.Method the rose_* tools take; it binds in whichever "
			+ "loaded module declares the type. Put Assembly! in front to choose when several do. Add "
			+ "@IL_001f to log inside it.";

	/// <summary>
	/// The interpolation grammar, said as examples rather than as a rule, because the rule is
	/// <see cref="ValuePath"/> and nobody reading a tracepoint's arguments wants to be told that.
	/// The no-code-runs part is here rather than left to the wiki: it is the reason a property
	/// cannot be logged, and a caller hitting that limit without knowing why reads it as a bug.
	/// </summary>
	public const string LogMessageArgument =
		"Optional message logged on each hit. {name} interpolates an argument or local, walking "
			+ "fields and elements: {count}, {state.Inner.Count}, {items[0].Name}. Read from memory, "
			+ "so no property getters. {{ is a literal brace.";

	public const string LogEveryNthHitArgument = "Optional: log only every Nth hit; every hit is still counted.";

	/// <summary>
	/// A list because removing is plural for the same reason adding is: the tracepoints that
	/// instrumented one path are finished with together.
	/// </summary>
	public const string TracepointIdsArgument =
		"The ids rose_debug_add_tracepoint returned. One already gone is reported as not found.";

	public const string BreakpointLocationArgument =
		"The method to break on, as the Namespace.Type.Method the rose_* tools take; it binds in whichever "
			+ "loaded module declares the type. Put Assembly! in front to choose when several do. Add "
			+ "@IL_001f to stop inside it rather than at its start.";

	public const string AutoContinueSecondsArgument =
		"Seconds a hit is held before the target auto-continues on its own; default 30.";

	public const string BreakpointIdsArgument =
		"The ids rose_debug_set_breakpoint returned. One already gone is reported as not found.";

	public const string StepModeArgument = "in, over, or out.";

	public const string EvaluateExpressionArgument =
		"A field-access expression, e.g. this.field or state.Inner.Count.";

	/// <summary>
	/// The way out of the 200-character cap. Said as a number with a unit and a ceiling, because the
	/// caller reaching for it is holding a value it can see the start of and needs to know both that
	/// more is available and how much it may ask for.
	/// </summary>
	public const string EvaluateMaxLengthArgument =
		"How many characters of a string value to return; 200 by default, up to 65536. Raise it to "
			+ "read a URL, a request body or a connection string whole. fullLength on the answer says "
			+ "how long the value is when what came back is only its start.";

	public const string FrameThreadIdArgument =
		"The thread to read, or omitted for the one the debugger is holding. rose_live_app_threads lists them.";

	public const string FrameOffsetArgument =
		"Where in the stack to start, zero being the innermost frame. Omitted starts at the innermost.";

	public const string FrameLimitArgument =
		"How many frames to return. Omitted returns a page of the innermost ones.";

	public const string FrameIndexArgument =
		"Which frame, by its index in the stack rose_live_app_frames reports for this thread.";

	/// <summary>
	/// The grammar a value carries and a caller passes back. Spelled out because the slot forms are
	/// not guessable, and passing back a variable's own path is the reliable way to reach a value
	/// whose name is a compiler temporary or is shared between two blocks.
	/// </summary>
	public const string ValuePathArgument =
		"The value to expand, as the path a variable reported: arg:0 or local:2 for a frame's own "
			+ "values, then .field and [3] into what they hold. The name of an argument or local also "
			+ "works as a root.";

	public const string HoldSecondsArgument =
		"How long to suspend the stop's auto-continue timer for, capped at ten minutes. Omitted holds "
			+ "for five.";

	public const string HoldReleaseArgument =
		"True gives the stop back to its safety timer instead of holding it.";

	public const string PauseSecondsArgument =
		"How long an unattended pause lasts before the target continues on its own. Omitted uses the "
			+ "same safety interval a breakpoint gets.";

	public const string MethodQueryArgument =
		"Part of a method's name, optionally qualified: Refresh, or Widget.Refresh. The pieces match "
			+ "in order, anywhere in the name. Under two characters is refused.";

	public const string MethodSearchLimitArgument =
		"How many matches to return, best first. The total says how many there were.";

	public const string MethodSourceLocationArgument =
		"The method to read, as Namespace.Type.Method, with Assembly! in front to choose between "
			+ "modules declaring the same type. Any @IL_001f on the end is ignored: the whole method is read "
			+ "either way.";

	/// <summary>
	/// How a live element is named to the tools that read one. All three spellings, because a caller
	/// has all three to hand -- the tree and the selection report a handle and an address, and an
	/// x:Name is in the markup -- and could use only the handle at each tool. The address is the form
	/// that exists for the elements that matter: everything inside a control template is unnamed.
	/// </summary>
	public const string XamlElementArgument =
		"The element: its handle, an x:Name as #name, or the address rose_xaml_tree and "
			+ "rose_xaml_selection report. A name that matches several elements is refused.";

	public const string XamlRootArgument =
		"Root the tree at this element's subtree; omit for the whole tree. A handle, an x:Name as "
			+ "#name, or an address.";

	public const string XamlRootNameArgument =
		"Root the tree at this named element's subtree; omit for the whole tree.";

	public const string XamlOffsetArgument = "Skip this many nodes, for paging a large tree.";

	public const string XamlLimitArgument =
		"Return at most this many nodes; 0 for all. Total says how many matched.";

	public const string XamlHandleArgument = "The element handle from rose_xaml_tree.";

	public const string XamlNewMarkupArgument =
		"The new XAML to apply, when it is markup rather than a file. Pass oldXaml with it.";

	public const string EventKindsArgument =
		"Event kinds to return; omit for all. The cursor still advances over what is filtered out, and "
			+ "'skipped' says how many those were. A name that is not a kind is refused.";

	public const string TracepointConditionArgument =
		"Optional gate on each hit: name OP literal over the method's arguments or locals, e.g. count >= 100. "
			+ "No expressions.";

	public const string BreakpointConditionArgument =
		"Optional gate on each hit: name OP literal over the method's arguments or locals, e.g. id == 42. "
			+ "No expressions.";

	/// <summary>
	/// Capped at 60 so the call cannot outlive the caller's own timeout, and a wait that ends empty
	/// has lost nothing: events are buffered and the same cursor picks up whatever arrives next.
	/// </summary>
	public const string WaitSecondsArgument =
		"Seconds to wait for a matching event rather than returning what is there now; 0 answers at "
			+ "once. Use it with kinds to wait for one thing instead of polling. Capped at 60.";

	public const string IncludeDefaultsArgument =
		"Include the framework defaults, not only what the framework reports as set. Note that those "
			+ "are not quite the same question as what the XAML sets: a property the framework "
			+ "materialises while being inspected counts as set from then on.";

	public const string XamlFilePathArgument =
		"The XAML file to apply. What it holds now is diffed against what this session last sent to "
			+ "the app, so an edit-and-apply loop needs only this.";

	public const string XamlOldMarkupArgument =
		"The previous XAML. Only needed for the first apply of a file this session has not seen "
			+ "before, or with newXaml for markup that is not on disk.";

	/// <summary>
	/// Off by default because such an element -- an empty Grid with no Background, something with
	/// IsHitTestVisible false -- can cover the whole window and shadow everything the user can
	/// actually click.
	/// </summary>
	public const string IncludeAllElementsArgument =
		"Also pick elements the framework would not route a click to. Off by default; turn it on only "
			+ "to inspect an invisible host deliberately.";

	/// <summary>
	/// Decided on the element's source -- ms-appx: is the app's markup, ms-resource: the framework's
	/// -- and it falls back to the framework's own pick when nothing under the click came from the
	/// app. That mechanism is in the doc comment rather than in the argument text, which a caller
	/// reads to decide whether to pass it.
	/// </summary>
	public const string JustMyXamlArgument =
		"Prefer the element the app's own XAML declares over a control template's parts, the way "
			+ "Visual Studio's Just My XAML does. On by default. Off selects template internals.";

	/// <summary>
	/// Arming lays a pointer-capturing layer over the app and waits for a click, and picking by
	/// handle does not take it away -- so a session that never disarms leaves the person using the app
	/// in a mode they did not ask for.
	/// </summary>
	public const string ArmArgument =
		"False disarms select mode instead of arming it, the same as the toolbar's Idle button. "
			+ "Disarm when you have finished: arming captures the pointer until something does.";

	/// <summary>
	/// Which mode to arm. Both lay the same pointer-capturing layer over the app, so both are the
	/// same act of arming; what differs is what a pointer move does with the element under it.
	/// </summary>
	public const string XamlModeArgument =
		"Which mode to arm: 'select', where the next click picks an element, or 'rulers', where the "
			+ "picked element shows its margin and padding and whatever the pointer is over is measured "
			+ "against it. Ignored when arm is false.";

	public const string WorkspaceOpen = """
		Starts loading a solution and returns within about a second, without waiting for the load.
		Never required: every other tool loads the enclosing solution itself and waits for it, so
		asking a real question early is safe. Use this only when a large solution is about to be needed
		and you have other work to do first. Call it again to see how far the load has got -- it answers
		from the broker's own view (state, project count once known, running operations with
		percentages), so polling never waits on the load it reports on, and calling it on a solution
		already loading or loaded changes nothing. rose_workspace_status gives the loaded detail and
		waits for it.
		""";

	public const string WorkspaceStatus = """
		What state a solution's workspace is in and whether its answers can be trusted: the MSBuild
		configuration it chose, the restore, load diagnostics, projects with problems, and
		degradedReasons -- each with its fix. health gives each reason a kind, what it does to answers,
		the projects it covers, whether the person accepted it, and the id rose_workspace_acknowledge
		takes to stop your reads repeating it. Ask it when answers
		look wrong rather than assuming the code is. Thousands of errors about System.Object undefined
		mean a configuration the solution does not declare; rose_workspace_reload takes another. It
		waits for the load, unlike rose_workspace_open; an evicted or crashed worker is reported, not
		restarted.
		""";

	public const string WorkspaceAcknowledge = """
		Stops this session's reads repeating a degraded reason it already knows about, by the id
		rose_workspace_status gives it in health. It lasts until the session ends, and covers that
		reason's kind for the projects it named: a new kind, or another project failing, is still said.
		propose=true instead asks the person to accept it for every session, and changes nothing until
		they confirm; note is what you suggest agents read about it then. Use it once you have read a
		reason and it does not bear on your task, rather than reading past it on every answer.
		""";

	public const string AcknowledgeReasonsArgument =
		"Ids from rose_workspace_status health, as project-not-loaded:Core.";

	public const string ProposeArgument =
		"Ask the person to accept them for every session, rather than acknowledging for this one.";

	public const string ProposedNoteArgument =
		"With propose, what you suggest agents read about it in place of Rose's line.";

	public const string Reply = """
		Answers a note the person sent this session from the RoseMCP window. A note arrives in a result's
		notices, written by the person rather than by the tool, saying what it is about and giving the
		noteId this takes. Answering here puts your words under their note in the window they are reading,
		where an answer only in the conversation may never reach them. It answers only a note sent to this
		session, and cannot send or change one; answering again adds another answer.
		""";

	public const string NoteIdArgument =
		"The noteId the note's notice gave.";

	public const string ReplyTextArgument =
		"Your answer, as the person reads it under their note: up to 4,000 characters.";

	public const string IncludeProjectsArgument =
		"Also list the projects that loaded cleanly.";

	public const string WorkspaceReload = """
		Restarts a solution's Roslyn host from scratch. Rarely needed -- edits by other tools are
		absorbed on the next call -- but it is the only way to pick up a rebuilt analyzer or source
		generator, since an assembly once loaded cannot be unloaded from a process; reads name one rebuilt
		since the worker loaded it. Also how to change
		the MSBuild configuration a solution loaded under, which is the fix when everything reports
		System.Object undefined. It costs a full design-time build, so use it for those and not to
		refresh state.
		""";

	public const string WorkspaceClose = """
		Stops the worker for a workspace and releases the memory its solution was holding. A loaded
		solution costs a gigabyte or more, so this is worth doing when moving off one for good.
		""";

	public const string WorkspaceList = """
		Every solution this broker holds a worker for, warm or stopped, without loading or waking any of
		them: each one's key to pass back as the workspace argument, its state, how long it has been idle
		and how many calls are running on it. Use it to see what is already open before choosing a
		workspace, or to find out why a solution is cold again. A worker idle past idleEvictionAfter is
		stopped to free its memory and listed as Evicted; the next call on it starts a fresh one by
		itself, so there is nothing to reopen.
		""";

	public const string Diagnostics = """
		Compiler diagnostics, and optionally analyzer ones, from a live Roslyn compilation of the
		current state of disk -- edits by other tools are absorbed before the analysis runs, so results
		are never stale. Pass filePath for one file or project for one project; leave both off for the
		solution. Use it as the edit loop in place of building after every change, from a warm
		compilation. It is not a substitute for a build: it compiles but does not emit and runs no
		MSBuild targets, so it cannot see emit-time errors, anything a build step generates or repacks,
		or a failure in a project reference's own build, and analyzers are opt-in here while they can
		be errors there. Diagnostics inside source-generated code are included, tagged with the hint
		name that reads that code back. To repair what it reports, ask rose_list_code_fixes. Past
		maxResults the answer is their shape: counts by id, project and file, each a value id, project
		or filePath takes.
		""";

	public const string SymbolInfo = """
		What a symbol is: full signature, kind, accessibility, containing type, documented summary, each
		declaration with its first and last line, and what it overrides or implements -- usually where
		an override's documentation lives. Name several in one call as Namespace.Type.Member, which needs no grep and
		survives an edit moving a line; a file position reaches a local or a parameter. includeSource
		adds the declaration's text, so understanding it does not end in a file read. A referenced
		assembly's types and members answer too, as StringBuilder or
		System.Text.StringBuilder.AppendLine(string); such a type lists what can be called on it, with
		signatures and obsolete marks, filtered by members. Overloads are refused rather than guessed --
		add the parameter types. isFromSource false means it cannot be edited.
		""";

	public const string FindReferences = """
		Every reference to a symbol, resolved semantically across the solution. Unlike a text search
		this follows overrides, interface implementations and aliases, and will not match comments,
		strings or unrelated identifiers that share a name. Name symbols as Namespace.Type.Member, several per call;
		a position still reaches a local or a parameter, and needs the column on the identifier itself,
		since one on a neighbour answers completely and correctly about a different symbol. Hits are
		listed by file, each naming its containing member. Past maxResults the answer is their shape:
		counts by project, test project, generated code and member, each group a value project,
		isTestProject, isGenerated or containingMember takes. definitionsOnly gives the shape alone;
		includePreviews=false drops the source lines. For the opposite direction, use
		rose_find_implementations.
		""";

	public const string FindImplementations = """
		What implements, overrides or derives from a symbol: implementing types for an interface,
		derived types for a class, overriding members for a virtual or abstract one; the answer says
		which. Grep cannot answer this: an implementation need not name the interface near the member.
		Name the symbol as Namespace.Type.Member, a referenced assembly's type included, so "what here
		implements IDisposable" is one call. Lists this solution's source only, counting what it left
		out.
		""";

	public const string SearchSymbols = """
		Finds declarations across the solution by name pattern. Understands the abbreviations people
		actually type, so SLoader matches SolutionLoader. Use this to locate a type or member before
		asking for its references, its implementations, or renaming it. Past maxResults the closest are
		listed with counts of all by kind and project, each a value kind or project takes.
		""";

	public const string ListGeneratedDocuments = """
		Lists the documents this solution's source generators produce. These exist only inside the
		compilation and are never written to disk, so no file search or directory listing will ever
		find them. If the list is empty the notices say whether the project has no generators or has
		generators that failed to load -- which is the difference between nothing to see and a
		broken workspace.
		""";

	public const string ReadGeneratedDocument = """
		Returns the full text of one source-generated document, by the hint name from
		rose_list_generated_documents or from a diagnostic's generatedHintName. Use this whenever a
		diagnostic points at a file that does not exist on disk; there is no other way to read it.
		""";

	public const string RenameSymbol = """
		Renames a symbol everywhere it is used, through Roslyn's renamer, so overrides, interface
		implementations, partial declarations and cref references all move together -- none of which
		find-and-replace gets right. Name the symbol as Namespace.Type.Member: a line and column read
		from the file is wrong once an earlier rename in a batch lands. A position still reaches a local
		or a parameter. conflicts lists errors the rename brings into changed files and changed projects'
		declarations, applied rather than refused -- pass apply=false first; a use that rebinds and
		still compiles is not one. A use of a type ambiguous with an assembly's type of the same name
		(CS0104) is renamed too, in ambiguousUses; one that could also mean a type in the solution is
		left, in ambiguousUsesLeft. XAML still naming the old identifier is reported, not changed. A
		symbol from metadata is refused.
		""";

	public const string MoveTypeToFile = """
		Moves one top-level type out of a file that declares several, into a file named after it. The
		declaration goes across with its doc comments and attributes, indented and spaced exactly as
		it was, and using directives the split makes unnecessary are dropped from both files -- which
		is what stops the result from failing a build that treats unused usings as errors. Use this
		rather than reading a file and writing two; pass apply=false to preview the diff. Declines
		rather than guessing when the type is the only one in its file, when the target already
		exists, or when preprocessor directives are involved.
		""";

	public const string FormatDocuments = """
		Formats C# files to their .editorconfig: indentation, braces, line endings, trailing
		whitespace and final newline. Call this after writing or editing a C# file
		by any other means: hand-written C# routinely lands with spaces where the repository wants
		tabs and LF where it wants CRLF, a failed build wherever IDE0055 is an error. apply=false checks
		without writing, and returns the diff. It applies dotnet format's whitespace
		check (IDE0055), which has no rule for where a line wraps or how deep a wrapped line sits,
		so clean does not vouch for those. A wrapped list whose items begin at different depths is reported, as is a
		multi-line literal whose endings dotnet format will reject; neither is rewritten.
		""";

	public const string ReplacePattern = """
		Rewrites every call or statement matching a C# pattern, matched by what the code binds to rather
		than how it is spelled: named or reordered arguments, aliases, using static and both forms of an
		extension call all match. Use it rather than sed or a throwaway Roslyn script for one mechanical
		change across many files, such as moving to another assertion library. A rule is a find and a
		replace written as C# with placeholders; the first rule to match a site wins, and a rule an
		earlier one hides is refused. A capture keeps its own text. A replacement that would not compile
		at its site is left alone and reported with the compiler's reason. The result is a summary, not a
		diff: counts per rule with the overloads it covers, skipped sites by reason, and the calls to
		the rules' methods that no rule matched. Preview with apply=false first.
		""";

	/// <summary>
	/// The rules, and the example that teaches their shape: the object form is the one thing about this
	/// argument a caller cannot guess from its name.
	/// </summary>
	public const string RulesArgument =
		"Ordered {find, replace} rules; at each site the first that matches wins. Example: {\"find\": "
			+ "\"Assert.Equal($e$, $a$)\", \"replace\": \"$a$.ShouldBe($e$)\"}. A find ending in ; matches a statement.";

	/// <summary>The placeholder grammar, which is carried here because a find is where it is written.</summary>
	public const string PatternFindArgument =
		"A call, or a call statement ending in ;. $x$ is any expression, $x:Type$ one of Type or a subtype, "
			+ "$x:id$ an identifier such as a lambda's parameter, $T$ a type argument. Naming an argument, as "
			+ "filter: $p$, picks the overloads with that parameter. Comparisons, as ($a$ > $b$), match by operator.";

	public const string PatternReplaceArgument =
		"C# using the placeholders the find captured. Each keeps the text it matched.";

	public const string PatternUsingsArgument =
		"Namespaces the patterns are written against beyond the project's own: Shouldly, or static "
			+ "System.Math. One a written replacement needs is imported into that file.";

	public const string PatternFilePathsArgument =
		"Files or directories to rewrite in: absolute, or relative to where your session is running. "
			+ "Defaults to the whole solution.";

	/// <summary>
	/// Not the shared apply text, which promises the diff: at the size a mass rewrite runs to, the diff
	/// is left out, and a preview is the summary.
	/// </summary>
	public const string PatternApplyArgument =
		"Write the change. False returns the same summary without touching disk, with the diff while it "
			+ "is small enough to read.";

	public const string ListCodeFixes = """
		What the solution's own analyzers offer to fix in one file: the diagnostic, the titles of the
		fixes available for it, and whether that fix can be applied to a whole project or solution at
		once. Diagnostic ids nothing can fix are listed separately, so an empty answer is not
		mistaken for clean code. Apply one with rose_apply_code_fix rather than editing by hand.
		""";

	public const string ApplyCodeFix = """
		Applies an analyzer's own fix for a diagnostic id across a document, project or solution, using
		Roslyn's fix-all. Use it rather than editing each occurrence: the fix is the analyzer author's,
		so it is the change the rule actually wants, and one call covers every site. Ask
		rose_list_code_fixes first for what is on offer -- a diagnostic several providers claim, or
		claim and then decline, is reported there rather than guessed at here. With fixTitle it matches
		a title case-insensitively; without one it runs the first the provider offers, which for a
		diagnostic with several fixes may not be the one you meant. Only the analyzers that report the
		id are run, so this costs far less than a full analyzer pass.
		""";

	public const string ReplaceMember = """
		Writes over one member -- a method, property, field, constructor, or a whole type -- addressed
		by name rather than by line and column. Use it instead of a text edit: the code is parsed as a
		declaration first and the call refuses without touching the file if it does not parse, and what
		it writes is formatted to the repository's own .editorconfig. A name also does not go stale the
		way a line number does the moment an earlier edit lands. The documentation comment is kept
		unless the code supplies one, and so are attributes the code leaves off, with a notice --
		dropping one silently takes the member out of whatever it enrolled it in. A name matching two
		overloads is refused. It then compiles: the file's own projects for a body change, their
		dependents too when the edit reshapes something visible outside them, with the analyzers where
		it wrote -- so edit and check is one call rather than an edit and a build.
		""";

	public const string ReplaceBody = """
		Replaces a member's body and nothing else: the signature that comes out is the one that was
		there, copied rather than rewritten, so it cannot drift. Use it rather than a line-range edit,
		which is how a member gets broken -- splicing against moved line numbers drops a brace, and the
		damage is found at the next build. Three payloads, exactly one per call. code is the whole body:
		statements, a block, or => expression;. find and replace change part of it, matched on the
		tokens inside this one member, so indentation cannot cause a miss; nothing, more than one match,
		or a comment in find is refused -- includeTrivia matches the text instead, which reaches a //
		comment or the words inside a string. position (start or end) with code inserts, end meaning
		before a closing return or throw. A field or property initialiser counts as a body, which is
		what reaches a string constant. What is written is always a whole body: parsed, refused if it
		does not parse, formatted, then compiled.
		""";

	public const string AddMember = """
		Adds one or more members to a type, addressed by name, placed with after or before rather
		than appended blindly. Use this rather than finding the closing brace and inserting text:
		the code is parsed first and refused if it does not parse, it lands with a blank line around
		it and the repository's own indentation, and a member the type already declares is refused
		instead of written as a duplicate the compiler would reject. It returns the errors the
		addition introduced, so there is no build in the loop. Imports the new code needs are
		worked out and added; pass usings to name one explicitly. An enum takes values the same
		way, commas and a trailing comma kept right, and a value that collides with another or
		renumbers the ones after it is reported.
		""";

	public const string ChangeSignature = """
		Changes a member's parameters, its accessibility, or both, and everything that must change with
		them: the declaration you named, what it overrides or implements, every override and
		implementation of that, the arguments at every call site, and its param tags. Use it rather than
		grep and an edit per layer -- a missed forwarder compiles at some layers and not others. Give the
		full parameter list as it should read; what changed is worked out from it. Existing parameters
		cannot be reordered, a new one needs a default or an arguments entry, and a type its files do
		not import goes in usings. Every use left alone is listed with
		the reason, including the ones that still compile because a new parameter has a default -- a
		forwarder passing the old default is the bug that hides. Accessibility works on any member or
		type: overrides move with it, and an interface implementation that would stop being one is
		refused. Verified against the whole solution.
		""";

	public const string BuildFreshness = """
		Whether each project's build output is newer than the sources it was built from, and which
		files are newer if not. Ask it before running anything out of bin -- a test, a tool, a
		generator -- because a green build a few edits ago does not answer the question, and a stale
		assembly presents as a test failing for a reason that has nothing to do with the change. It
		compares timestamps only, so it cannot tell whether the last build succeeded; a project with no
		output at all is reported as never built.
		""";

	public const string AddUsing = """
		Ensures a file has the imports named -- namespaces, static imports of a type, and aliases --
		placed by the file's own ordering and grouping so IDE0055 stays quiet. Use it
		rather than editing the import block, which guesses at sort position, whether System comes
		first, whether groups are separated and where a file header has to stay. Refuses one already in scope -- a
		global using, an implicit using from the SDK, or the file's own namespace -- since importing it
		again is IDE0005; a using of a namespace does not cover a static import of a type inside it.
		Both of those are build errors where the analyzers are turned up, which is where this matters.
		An argument that is not exactly one import is refused before the file is touched. Reports what
		was added, what was already covered and why, and how many errors the import resolved. Prefer
		the usings argument of the tool writing the code; this is for code that arrived some other way.
		""";

	public const string MoveMember = """
		Moves a member from one type to another and takes its call sites with it, in one change. Use
		this rather than adding it to the new type and deleting it from the old: those are two writes,
		and a failure between them leaves the member declared twice. callSites=qualify writes the new
		type in front of each call, callSites=usingStatic imports it statically in each calling file,
		chosen once rather than per file. The declaration moves as written, documentation comment and
		attributes included. An instance member moves only when nothing calls it and it reads nothing
		of its type that the target lacks, such as a test method between fixtures; anything else is
		refused with what was found.
		""";

	public const string Outline = """
		What a type or a file declares: each member's name, kind, accessibility and line. Name a type
		or give a file path -- one of the two. Use it instead of reading the file to find out what is
		in it, which is the read before most edits and the one that puts the file in front of you.
		members filters a large type by name. includeSignatures adds the compiler's signatures, enough
		to implement an interface from; includeDocumentation adds each summary's first sentence. Generated members are
		marked, having no file to edit. includeInherited adds what base classes contribute.
		""";

	public const string FindSplitOptions = """
		Where a type could be split, and what each piece would take with it. An island is a set of
		members that would move together. A state island reads fields nothing else reads and would
		become a type of its own; a reach island is everything one member is the only way into, and
		would become that member's private world. Each arrives with the fields it owns and the line
		ranges it occupies, which is what says whether the split is an afternoon or a fortnight: the
		same members in one block or scattered over four ranges are different jobs. Finding no islands
		is the usual answer and a real one -- it means the type holds together, and is worth more than
		a split invented to have something to report. Name a type or give a file path. It reads every
		member body, so it costs more than an outline.
		""";

	public const string ProjectGraph = """
		How the solution's projects depend on each other: what each one references, everything that
		transitively references it, its framework, where its output goes, and whether it is a test
		project. Two questions this answers that nothing else does -- where a new type is allowed to
		live, and how far a change to a public member reaches. The second is the transitive list, and
		reading project files gets it wrong, because what breaks is everything depending on the project
		rather than everything naming the member.
		""";

	public const string DeleteMember = """
		Removes a member from a type, addressed by name, taking its documentation comment and its
		attributes with it. Use this rather than cutting a line range: the span is resolved from the
		compilation instead of counted by hand, so it cannot take a brace or a modifier with it, and
		a region opened above the member and closed below it comes out balanced rather than as
		CS1024. It refuses an ambiguous name instead of removing one of two overloads, which is the
		deletion with no symptom at all -- it compiles, and the behaviour that was meant to change
		did not. Deleting something still referenced is allowed and reported: the call sites come
		back as the errors the removal introduced, in the same call, checked across the projects
		that depend on this one when the member was visible to them.
		""";

	public const string AddFile = """
		Creates a C# file: in the project whose directory contains the path, with the namespace the
		folder implies, in the repository's own tabs, braces, line endings and final newline, and with
		the imports the code needs worked out and added. Use it rather than writing the file with a text
		tool -- that is what starts most work, and so the earliest place a session stops being able to
		ask semantic questions at all. It parses the code before placing anything, so a refusal writes
		nothing, and it refuses a path that already exists rather than overwriting it. Pass just the
		declarations and a file-scoped namespace is added; pass a whole file and its own namespace is
		kept, with a notice when that disagrees with the folder, since IDE0130 is a build error where it
		is turned up. It says which project claimed the file -- loudly when that project lists the files
		it compiles rather than globbing them, because then the file exists, looks compiled, and is not.
		""";

	public const string ReplaceDocComment = """
		Replaces a declaration's documentation comment, addressed by name, without touching the code
		under it. Use it rather than rose_replace_member or a text edit when only the prose is
		changing: composing a whole member to change one sentence is a trade nobody takes. Pass the
		summary as plain text or the whole comment as XML, without the /// markers; it writes them in
		the file's own indentation and line endings, and refuses a comment already carrying them. It
		goes exactly where the old comment was so a blank line above the member and a licence header
		stay where they are, and refuses XML that does not parse, which would otherwise land as CS1570.
		It compiles afterwards, because a comment can break a build: a param tag for a parameter that
		is gone is CS1572 and a parameter with no tag is CS1573, wherever documentation is generated.
		""";

	public const string SetAttribute = """
		Adds, replaces or removes one attribute on a declaration, addressed by the declaration's name
		and the attribute's. Use it rather than splicing text into the brackets: the attribute is
		parsed first and refused if it does not parse, it lands in a list of its own below the
		documentation comment and indented for where it goes, and removing the last attribute in a
		bracket takes the brackets with it rather than leaving an empty pair that does not compile.
		action=set replaces the one attribute of that name and refuses when the declaration carries
		several -- four InlineData attributes is the ordinary shape of a test, and replacing the first
		would compile while changing the wrong case. action=add puts another one on; action=remove
		takes one away, and refuses if it is not there. Obsolete and ObsoleteAttribute are the same
		attribute here. It compiles across the dependents, since an attribute is visible to everything
		that uses the member.
		""";

	public const string ResolveName = """
		Finds which namespace an unresolved name needs. Give the name as the code spells it --
		Encoding, List<int>, Encoding.UTF8, System.Text.Encoding -- and it searches this project's
		source, the projects it references and every referenced assembly. Use it when a write reports
		CS0246, CS0103 or CS1061 and you cannot say what the import is; when you can, pass usings on the
		write instead. Two candidates are both returned, never a first pick: the wrong import compiles
		and binds to the wrong type. It also says what an import would not fix -- a nested type, a
		mismatched arity, a type in a project this one does not reference, or a namespace already in
		scope. The IDE's own add-import fix is not reachable through rose_apply_code_fix, so this is how
		to ask.
		""";
}
