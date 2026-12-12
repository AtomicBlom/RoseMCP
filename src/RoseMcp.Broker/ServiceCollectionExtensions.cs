using System.Text.Json;
using System.Text.Json.Nodes;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using ModelContextProtocol;
using ModelContextProtocol.Protocol;

using RoseMcp.Broker.Tools;
using RoseMcp.Contracts;
using RoseMcp.Logging;

namespace RoseMcp.Broker;

/// <summary>
/// The single registration path, shared by the console host and the tray app.
/// <para>
/// Having one of these is the reason the broker is a library. Two hosts each wiring up their own
/// services is two chances for them to disagree about what is loaded.
/// </para>
/// </summary>
public static class ServiceCollectionExtensions
{
	/// <summary>
	/// What the client is told during initialize: the version with the commit as build metadata, so a
	/// child or a relay comparing builds compares commits. See <see cref="BuildIdentity"/>.
	/// </summary>
	private static readonly string ServerVersion = BuildIdentity.Of(typeof(ServiceCollectionExtensions).Assembly).ToHandshake();

	/// <summary>
	/// Sent to the client during initialize, which means the model reads it before it decides how to
	/// approach anything. That makes it the highest-leverage text in the server: a tool description is
	/// read only once that tool is already a candidate, whereas this is what stops the reflex reach
	/// for grep in the first place.
	/// <para>
	/// A routing table, then the facts no description can carry. It was 11,340 characters of three to
	/// six lines of reasoning per tool, and the routing -- which tool for which situation -- was the
	/// first clause of each bullet, buried under it. The SDK's own guidance is that instructions
	/// "should not duplicate tool, prompt, or resource descriptions already exposed elsewhere", and
	/// every cut sentence still exists once, in the description of the tool it is about, where it is
	/// read at the moment of choosing.
	/// </para>
	/// <para>
	/// What earns a place under the table is what no description can say, because it is about the
	/// server rather than about one tool: that there is no setup call, that every result names the
	/// workspace that answered, that several solutions refuse rather than guess, that generated code
	/// is not on disk, and that thousands of errors about System.Object mean the wrong MSBuild
	/// configuration -- the one failure whose symptom points nowhere near its cause.
	/// </para>
	/// </summary>
	private const string Instructions = """
		Roslyn semantics over the user's C# solution, kept in sync with disk. For C#, reach for these
		before grep, find-and-replace or a text edit:

		- find a declaration: rose_search_symbols; what a type or a file contains: rose_outline;
		  where a type could be split: rose_find_split_options
		- what a symbol is, and its code: rose_symbol_info with includeSource
		- usages: rose_find_references; implementors and overrides: rose_find_implementations
		- does it compile: rose_diagnostics
		- start a file: rose_add_file, which picks its project and namespace
		- change a member: rose_replace_member, rose_add_member, rose_delete_member; just its body:
		  rose_replace_body, or its find and replace for part of one; just
		  the prose or the attributes: rose_replace_doc_comment, rose_set_attribute
		- rename: rose_rename_symbol; add, remove or retype a parameter across every override,
		  implementation and call site: rose_change_signature; move a member between types:
		  rose_move_member; split a file: rose_move_type_to_file
		- imports: pass usings on the write, or rose_add_using for code written another way;
		  which namespace a name needs: rose_resolve_name
		- one mechanical change at every call a pattern matches: rose_replace_pattern
		- analyzer fixes: rose_list_code_fixes then rose_apply_code_fix; formatting: rose_format
		- what depends on what: rose_project_graph; is bin/ this code: rose_build_freshness
		- generated code is not on disk: rose_list_generated_documents, rose_read_generated_document

		Every write is addressed by name rather than by line, parsed before the file is opened,
		formatted to the repository's own .editorconfig, then compiled -- so the result says what the
		edit broke and there is no build in the loop. It gives each changed file's lines, not your code
		back; includeDiff adds the diff. Grep matches comments and strings, and misses overrides and
		implementations.

		No setup call: every tool finds the enclosing solution from a path or your session's directory,
		which a relative path is measured from too, whatever workspaceKey comes with it. The first call
		loads it; rose_workspace_open starts a large one early without waiting, and rose_workspace_list
		says what is already warm. Every result names the workspace that answered and carries a
		revision, and a directory holding several solutions refuses and lists them rather than guessing.
		Edits by other tools are absorbed on the next call; only a rebuilt analyzer or generator needs
		rose_workspace_reload. If answers look wrong, ask rose_workspace_status -- thousands of errors
		about System.Object means the solution loaded under an MSBuild configuration it does not declare.
		""";

	/// <summary>
	/// Appended to <see cref="Instructions"/> only on Windows, because the tools it describes are only
	/// registered there. Instructions that name a tool the client cannot see are worse than silence:
	/// they spend context teaching an approach that fails on the first call.
	/// </summary>
	private const string DebuggingInstructions = """

		Debugging a running .NET process: rose_debug_attach takes a pid, rose_debug_launch an
		executable, rose_debug_launch_uwp an app user-model id; then rose_debug_events with kinds and
		waitSeconds waits for one thing rather than polling. rose_debug_add_tracepoint logs hits
		without stopping the app; rose_debug_set_breakpoint stops with a stack and locals and
		auto-continues after a timeout, so an unattended stop cannot wedge the app. At a stop,
		rose_debug_step, rose_debug_continue and rose_debug_evaluate (field chains only, and no
		debuggee code is run). rose_debug_detach leaves the target running.

		A running UWP or WinUI app, or one a dropped-in tap serves, is inspected and edited in
		place against the same session.
		rose_xaml_tree and rose_xaml_properties read the live visual tree and one element's real
		values, with where each was set. rose_xaml_apply live-edits it from the XAML file with no
		relaunch -- what Visual Studio calls XAML Hot Reload -- and the first call for a file records
		only a baseline, so make it before editing; the change lives on the objects in the tree
		rather than in the app's markup, so it is gone if the app rebuilds that part of the UI.
		rose_xaml_selection reads what the user clicked -- read it before asking them to point, since
		the toolbar is already in their app -- and rose_xaml_select_element picks one outright by
		handle or name, involving nobody.
		""";

	/// <summary>
	/// The options every broker tool type is registered with, and that anything rewriting a result's
	/// text block afterwards writes it with. They differ from the SDK's only in the encoder, so the
	/// text a client reads spells + and &lt; as themselves rather than as escapes, and one instance
	/// is what keeps a rewritten result spelled as the SDK spelled the plain one.
	/// </summary>
	internal static readonly JsonSerializerOptions ToolSerializerOptions = ToolJson.Readable(McpJsonUtilities.DefaultOptions);

	public static IMcpServerBuilder AddRoseMcpBroker(
		this IServiceCollection services,
		Action<BrokerOptions>? configure = null)
	{
		if (configure is not null) services.Configure(configure);

		// Stateless, and a singleton only so the options are read once. Every tool that takes a path
		// argument takes this too, because a path is not resolvable without it.
		services.AddSingleton<CallerPaths>();

		// Singleton, so every session shares one set of workers. In http mode that is what lets a
		// reconnecting client reattach to an already-loaded solution rather than reload it.
		services.AddSingleton<WorkspaceManager>();

		// What the person accepted about each workspace's health and what each session acknowledged, shared for
		// the reason the workers are: an acceptance made in one session's workspace is the same workspace in the next.
		services.AddSingleton<WorkspaceHealth>();

		// Live-app sessions are per running target, separate from the per-solution workers, but shared
		// across connections the same way and supervised the same way.
		services.AddSingleton<LiveAppSessionManager>();

		// Read only by /operator/hello, and disposed with the host, which is what kills a git still
		// counting when the broker stops.
		services.AddSingleton(_ => CheckoutDistanceReader.ForBroker());

		// Which relays are connected, and which instance of the broker this is; read by the admin routes.
		// On the broker's clock, which says when a relay let go of its watch for the client table's grace.
		services.AddSingleton(provider => new RelayConnections(provider.GetRequiredService<IOptions<BrokerOptions>>().Value.TimeProvider));

		// Who each client is and when it last called: written by every call and by what relays say of their
		// sessions, read by the admin and operator routes.
		services.AddSingleton<ConnectedClients>();

		// The notes a person sends agent sessions from a window, each waiting for its session's next answer: written by
		// the operator routes and by rose_reply, claimed by every call. In memory, so a restart forgets them.
		services.AddSingleton(provider => new AgentNotes(
			provider.GetRequiredService<ConnectedClients>(),
			provider.GetRequiredService<IOptions<BrokerOptions>>(),
			provider.GetService<ILogger<AgentNotes>>()));

		// Every call each client made, kept on disk: written by every call, read by the operator routes, and
		// disposed with the host, which writes what is still queued. The host's lifetime, where there is one,
		// flushes it as the host stops, for a host that stops without disposing its services.
		services.AddSingleton(provider => new ActivityRecord(
			provider.GetRequiredService<IOptions<BrokerOptions>>(),
			provider.GetRequiredService<RelayConnections>(),
			provider.GetRequiredService<ConnectedClients>(),
			provider.GetService<ILogger<ActivityRecord>>() ?? NullLogger<ActivityRecord>.Instance,
			provider.GetService<IHostApplicationLifetime>()));

		// What the operator routes read, made from the singletons above and holding nothing of its own; and the waits
		// that keep a window's view current, which the host stopping ends so an open poll never holds up a stop.
		services.AddSingleton<OperatorViews>();
		services.AddSingleton(provider => new LongPoll(provider.GetService<IHostApplicationLifetime>()));

		// A person debugging without an agent: what is running and installed, read from Windows unless a test has put
		// its own in first, and the attach, launch and share the operator routes do through the session manager.
		services.TryAddSingleton<IRunningApps, WindowsRunningApps>();
		services.TryAddSingleton<IInstalledApps, WindowsInstalledApps>();
		services.AddSingleton<OperatorDebugging>();

		// No inspector unless a host that has an operator endpoint replaces this. A stdio broker
		// genuinely cannot open one, and saying so beats a tool argument that silently does nothing.
		services.TryAddSingleton<IInspectorPresenter>(NoInspector.WithoutAnEndpoint);

		// The live-app debugger is ICorDebug and dbgshim, and RoseMcp.LiveApp is net11.0-windows, so
		// none of it is there on a Linux build. The launch sites already know that, but registration
		// did not, and a declared tool that cannot run is worse than an absent one: the caller only
		// finds out at the call, having already chosen the approach the tool implied was available.
		// The same gate decides what is registered below and what is read for aliases here.
		Type[] toolTypes = OperatingSystem.IsWindows()
			? [typeof(BrokerTools), typeof(BrokerAnalysisTools), typeof(NoteTools), typeof(LiveAppDebugTools)]
			: [typeof(BrokerTools), typeof(BrokerAnalysisTools), typeof(NoteTools)];

		// One instance, shared by the filter that applies it and by anything asking what a tool
		// accepts, so a test cannot pass against a map the running server does not use.
		var aliases = ArgumentAliases.From(toolTypes);
		services.AddSingleton(aliases);

		// Registered one generic call at a time rather than from toolTypes: the overload taking a list
		// of types is annotated RequiresUnreferencedCode, and the one that would bind instead reads a
		// Type[] as a tool instance and registers nothing at all. ArgumentAliases.Scanned is what
		// keeps this list and that one honest, since a tool registered here but never read for
		// aliases is a tool whose arguments can silently go missing.
		var builder = services
			.AddMcpServer(server =>
			{
				server.ServerInfo = new() { Name = "rose-mcp", Version = ServerVersion };
				server.ServerInstructions = OperatingSystem.IsWindows()
					? Instructions + DebuggingInstructions
					: Instructions;
			})
			.WithTools<BrokerTools>(ToolSerializerOptions)
			.WithTools<BrokerAnalysisTools>(ToolSerializerOptions)
			.WithTools<NoteTools>(ToolSerializerOptions);

		if (OperatingSystem.IsWindows()) builder = builder.WithTools<LiveAppDebugTools>(ToolSerializerOptions);

		return builder
			.WithCallCorrelation()
			.WithActivityRecord()
			.WithWaitingNotes()
			.WithArgumentAliases(aliases)
			.WithIgnoredArgumentNotices()
			.WithCallOrigin()
			.WithClientRecord()
			.WithToolErrorMessages()
			.WithLeanListing();
	}

	/// <summary>
	/// Gives every tool call this server answers its correlation id for the length of the call: the one
	/// the previous hop sent, or a fresh one when this is the first Rose process the call has reached.
	/// <para>
	/// Public because the stdio relay is an MCP boundary of its own and has to start the call there --
	/// it is the outermost process, so its id is the one every later hop repeats. Placed first in every
	/// pipeline it is in, so that whatever the later filters log is already written for the call. See
	/// <see cref="CallCorrelation"/>.
	/// </para>
	/// </summary>
	public static IMcpServerBuilder WithCallCorrelation(this IMcpServerBuilder builder) =>
		builder.WithRequestFilters(filters => filters.AddCallToolFilter(next => async (context, cancellationToken) =>
		{
			using var correlation = CallCorrelation.Begin(context.Params?.Meta);

			return await next(context, cancellationToken);
		}));

	/// <summary>
	/// Records every tool call in the <see cref="ActivityRecord"/>: the client that made it, its arguments as they
	/// arrived, how it ended and what it answered, with what the routing adds on the way -- the workspace or debug
	/// session, the target, a write's diffs -- through the <see cref="CallRecording"/> it makes ambient.
	/// <para>
	/// A filter, for the reason <see cref="WithCallOrigin"/> is one: every call passes through it, so no tool can be
	/// added that the record misses. Second, after the correlation id, so an entry carries the id every log line of
	/// the call does; and before every other, so the arguments are the ones the client sent rather than the
	/// spellings the alias filter corrected, a refusal any later filter makes is recorded as the call's failure, and
	/// the answer is the one the client was given, its notices included. An exception arriving here has already been
	/// put in the caller's words by the error boundary inside it.
	/// </para>
	/// <para>
	/// A relay's own read of what its session has open is not one of the session's calls, and is not recorded. The
	/// operator routes a window reads through are not MCP calls and never pass here, which is what keeps a window's
	/// own reads -- and an inspector's step forwarded to a live-app host -- out of what an agent did. Recording
	/// never fails a call: a record that cannot start is a call that goes unrecorded.
	/// </para>
	/// </summary>
	private static IMcpServerBuilder WithActivityRecord(this IMcpServerBuilder builder) =>
		builder.WithRequestFilters(filters => filters.AddCallToolFilter(next => async (context, cancellationToken) =>
		{
			var parameters = context.Params;
			var server = context.Server;
			CallRecording? recording = null;

			try
			{
				var record = CallSession.IsRelayRead(parameters?.Meta) ? null : server.Services?.GetService<ActivityRecord>();

				recording = record?.Begin(
					parameters?.Name,
					parameters?.Arguments,
					CallSession.Of(null, parameters?.Meta),
					server.SessionId,
					server.ClientInfo?.Name,
					OriginDirectory(parameters));
			}
			catch (Exception exception)
			{
				server.Services?.GetService<ILoggerFactory>()?
					.CreateLogger(typeof(ActivityRecord))
					.LogWarning(exception, "{Tool} could not be recorded in the activity record.", parameters?.Name);
			}

			if (recording is null) return await next(context, cancellationToken);

			using (recording)
			{
				try
				{
					var result = await next(context, cancellationToken);
					recording.Finish(result);

					return result;
				}
				catch (OperationCanceledException)
				{
					recording.Cancel();
					throw;
				}
				catch (Exception exception)
				{
					recording.Fail(exception.Message);
					throw;
				}
			}
		}));

	/// <summary>
	/// Normalises the argument spellings the tools declare aliases for, before the SDK binds them.
	/// <para>
	/// A filter rather than a second parameter per tool, for the reason <see cref="WithCallOrigin"/>
	/// is one: 31 tools take <c>workspace</c> and 23 take <c>filePath</c>, so the alternative is 54
	/// extra parameters, every one of them in the schema teaching a client that both spellings are
	/// real. Here the listing still offers exactly one name.
	/// </para>
	/// <para>
	/// Placed first, so what the later filters and the tool itself see is the corrected call rather
	/// than the one that arrived.
	/// </para>
	/// </summary>
	private static IMcpServerBuilder WithArgumentAliases(this IMcpServerBuilder builder, ArgumentAliases aliases) =>
		builder.WithRequestFilters(filters => filters.AddCallToolFilter(next => async (context, cancellationToken) =>
		{
			var tool = ArgumentAliases.NameOf(context);
			var correction = aliases.Read(tool, context.Params?.Arguments);

			if (correction.Refusal is { } refusal) throw new McpException(refusal);

			if (correction.Arguments is { } corrected && context.Params is { } parameters)
			{
				parameters.Arguments = corrected;

				// Logged rather than returned. Which spelling a caller reaches for is evidence about
				// whether the parameter is named wrongly, and that question is answered by reading a
				// run of calls rather than by telling one caller its own call was fine.
				context.Server.Services?.GetService<ILoggerFactory>()?
					.CreateLogger(typeof(ArgumentAliases))
					.LogDebug("{Tool} was called with {Applied}.", tool, string.Join(", ", correction.Applied));
			}

			return await next(context, cancellationToken);
		}));

	/// <summary>
	/// Picks the two facts about the calling session out of the request and makes them available for the
	/// length of the call: the directory it lives in, out of <c>_meta</c> or, where the call carries none, from
	/// the host's <see cref="BrokerOptions.CallerDirectory"/>; and which session it is, from the transport.
	/// <para>
	/// A filter rather than tool parameters, so no tool declares either and no tool can forget one -- the
	/// same reasoning that puts attribution in one place. See <see cref="CallOrigin"/> for why the broker
	/// needs telling which directory, and <see cref="CallSession"/> for what owning a live-app session
	/// means. The host's reader is asked here, once per call, so every path of one call is measured from one
	/// directory however the session moves while it runs.
	/// </para>
	/// </summary>
	private static IMcpServerBuilder WithCallOrigin(this IMcpServerBuilder builder) =>
		builder.WithRequestFilters(filters => filters.AddCallToolFilter(next => async (context, cancellationToken) =>
		{
			var standing = OriginDirectory(context.Params)
				?? context.Server.Services?.GetService<IOptions<BrokerOptions>>()?.Value.CallerDirectory?.Invoke();
			using var origin = CallOrigin.Use(standing);
			var meta = context.Params?.Meta;
			using var session = CallSession.Use(
				context.Server.SessionId, CallSession.Of(context.Server.SessionId, meta), CallSession.Of(null, meta));

			return await next(context, cancellationToken);
		}));

	/// <summary>
	/// Reads the origin directory a relay sent, ignoring anything malformed. A client is free to send
	/// whatever it likes here, and a bad value must fall back to inference rather than fail the call.
	/// </summary>
	private static string? OriginDirectory(CallToolRequestParams? parameters)
	{
		if (parameters?.Meta?[CallOrigin.MetaKey] is not JsonValue value) return null;

		if (!value.TryGetValue(out string? directory) || string.IsNullOrWhiteSpace(directory)) return null;

		// Fully qualified, because this is the base every relative path argument is measured from: a
		// relative origin would be measured from the broker again, which is the thing sending it is for.
		// A directory that is gone is kept, because the session stands in it -- a worktree removed under
		// it -- and the broker's own directory is somewhere the session is not: for a broker a relay
		// started, the checkout the relay started in, whose copy of a file a relative write would land in.
		// A call that needs a solution near a directory that is gone is told there is none.
		return Path.IsPathFullyQualified(directory) ? directory : null;
	}

	/// <summary>
	/// Records every call and every listing in <see cref="ConnectedClients"/>, against the client that made it:
	/// the session a relay named, else the transport's session, else the one unnamed client.
	/// <para>
	/// A filter, for the reason <see cref="WithCallOrigin"/> is one: every call passes through it, so no tool can
	/// be added that a client's last call misses. The call is recorded as it starts, since a long call is the
	/// client being busy rather than gone. The relay's name is read with no transport session in the way,
	/// because the table keys a relayed client by its relay's name however the transport carried the call.
	/// </para>
	/// </summary>
	private static IMcpServerBuilder WithClientRecord(this IMcpServerBuilder builder) =>
		builder.WithRequestFilters(filters =>
		{
			filters.AddCallToolFilter(next => async (context, cancellationToken) =>
			{
				var server = context.Server;
				var meta = context.Params?.Meta;
				var clients = server.Services?.GetService<ConnectedClients>();

				// A relay's own read of what its session has open is not one of the session's calls.
				if (CallSession.IsRelayRead(meta)) clients?.ReadByRelay(CallSession.Of(null, meta), server.SessionId);
				else clients?.Called(CallSession.Of(null, meta), server.SessionId, server.ClientInfo?.Name, server.ClientInfo?.Version);

				return await next(context, cancellationToken);
			});

			filters.AddListToolsFilter(next => async (context, cancellationToken) =>
			{
				var result = await next(context, cancellationToken);

				var server = context.Server;
				server.Services?.GetService<ConnectedClients>()?.Listed(
					CallSession.Of(null, context.Params?.Meta), server.SessionId, server.ClientInfo?.Name, server.ClientInfo?.Version);

				return result;
			});
		});

	/// <summary>
	/// Applies <see cref="ToolListing.Trim"/> at the one place every listing passes through, so no tool
	/// can be added that skips it -- to copies, through <see cref="ToolListing.Trimmed"/>, since the
	/// tools a listing returns are the ones the SDK answers calls with.
	/// </summary>
	private static IMcpServerBuilder WithLeanListing(this IMcpServerBuilder builder) =>
		builder.WithRequestFilters(filters => filters.AddListToolsFilter(next => async (context, cancellationToken) =>
		{
			var result = await next(context, cancellationToken);

			result.Tools = [.. result.Tools.Select(ToolListing.Trimmed)];

			return result;
		}));
}
