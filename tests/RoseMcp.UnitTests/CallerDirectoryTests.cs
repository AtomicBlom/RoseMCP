using System.ComponentModel;
using System.IO.Pipelines;

using Microsoft.Extensions.DependencyInjection;

using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

using RoseMcp.Broker;

namespace RoseMcp.UnitTests;

/// <summary>
/// Which directory a call is measured from, as the broker's call filter decides it: the directory a relay sent, else
/// where the host reads its one caller standing at that call, else the broker's own.
/// <para>
/// Through the broker's own filter over pipes, as a stdio client reaches it, with probe tools answering where the
/// call was measured from and which solution routing chose, since a workspace tool would need a worker process this
/// suite does not start.
/// </para>
/// </summary>
public sealed class CallerDirectoryTests
{
	/// <summary>
	/// A stdio broker hosted in the client's own server process has no relay to send where the session stands, so it
	/// reads it at each call: a session that moved into a worktree after starting the server is measured from the
	/// worktree.
	/// </summary>
	[Test]
	public async Task A_call_with_no_relay_is_measured_from_where_the_caller_stands_at_that_call(CancellationToken cancellationToken)
	{
		using var root = new TemporaryDirectory();
		var started = Directory.CreateDirectory(Path.Combine(root.Path, "Shop")).FullName;
		var worktree = Directory.CreateDirectory(Path.Combine(root.Path, "card")).FullName;
		var standing = started;

		await using var broker = await Broker.StartAsync(started, () => standing, cancellationToken);
		await using var client = await broker.ConnectAsync(cancellationToken);

		(await Origin(client, sent: null, cancellationToken)).ShouldBe(started);

		standing = worktree;
		(await Origin(client, sent: null, cancellationToken)).ShouldBe(worktree, "the session moved after the server started");
	}

	/// <summary>
	/// What a relay sends is the session's directory, and wins over anything the host reads, which in a broker a relay
	/// started is the relay's own process standing where it started.
	/// </summary>
	[Test]
	public async Task A_directory_a_relay_sends_wins_over_where_the_host_reads_its_caller(CancellationToken cancellationToken)
	{
		using var root = new TemporaryDirectory();
		var started = Directory.CreateDirectory(Path.Combine(root.Path, "Shop")).FullName;
		var worktree = Directory.CreateDirectory(Path.Combine(root.Path, "card")).FullName;

		await using var broker = await Broker.StartAsync(started, () => started, cancellationToken);
		await using var client = await broker.ConnectAsync(cancellationToken);

		(await Origin(client, sent: worktree, cancellationToken)).ShouldBe(worktree);
		(await Origin(client, sent: "card", cancellationToken)).ShouldBe(started, "a relative directory would be measured from the broker again");
	}

	/// <summary>
	/// A worktree removed under a session leaves it standing in a directory that does not exist. That directory is
	/// kept rather than replaced by the broker's own, which for a broker a relay started is the checkout the relay
	/// started in, where a relative write would land in another copy of the file.
	/// </summary>
	[Test]
	public async Task A_directory_that_has_gone_is_kept_rather_than_replaced_by_the_brokers_own(CancellationToken cancellationToken)
	{
		using var root = new TemporaryDirectory();
		var started = Directory.CreateDirectory(Path.Combine(root.Path, "Shop")).FullName;
		var removed = Path.Combine(root.Path, "removed-worktree");

		await using var broker = await Broker.StartAsync(started, callerDirectory: null, cancellationToken);
		await using var client = await broker.ConnectAsync(cancellationToken);

		(await Origin(client, sent: removed, cancellationToken)).ShouldBe(removed);
		(await Origin(client, sent: null, cancellationToken)).ShouldBe(started, "with nothing sent and nothing to read, the broker's own directory answers");
	}

	/// <summary>
	/// A worktree nested in its repository and removed under a session leaves nothing below the session but the main
	/// checkout above it. Resolving from the removed directory would walk up to that checkout's solution and answer from
	/// a copy of the code the session is not in, so the call is refused with where it stands and that it has gone.
	/// </summary>
	[Test]
	public async Task A_session_in_a_removed_nested_worktree_is_told_so_rather_than_answered_from_the_main_checkout(CancellationToken cancellationToken)
	{
		using var root = new TemporaryDirectory();
		var repository = Directory.CreateDirectory(Path.Combine(root.Path, "Shop")).FullName;
		var solution = Path.Combine(repository, "Shop.slnx");
		await File.WriteAllTextAsync(solution, "<Solution />", cancellationToken);
		var removed = Path.Combine(repository, ".claude", "worktrees", "card");

		await using var broker = await Broker.StartAsync(repository, callerDirectory: null, cancellationToken);
		await using var client = await broker.ConnectAsync(cancellationToken);

		(await Workspace(client, sent: repository, creating: null, cancellationToken)).ShouldBe((solution, false));

		var (text, isError) = await Workspace(client, sent: removed, creating: null, cancellationToken);
		isError.ShouldBeTrue(text);
		text.ShouldContain(removed);
		text.ShouldContain("does not exist");
	}

	/// <summary>
	/// A file a call will create is routed by the nearest directory above it that exists, which under a removed
	/// worktree is the checkout it was nested in. It is refused instead, the same as a bare call, whether the session's
	/// directory came from a relay or from the host reading its one caller.
	/// </summary>
	[Test]
	public async Task A_new_file_under_a_removed_worktree_is_not_routed_to_the_checkout_above_it(CancellationToken cancellationToken)
	{
		using var root = new TemporaryDirectory();
		var repository = Directory.CreateDirectory(Path.Combine(root.Path, "Shop")).FullName;
		await File.WriteAllTextAsync(Path.Combine(repository, "Shop.slnx"), "<Solution />", cancellationToken);
		var removed = Path.Combine(repository, ".claude", "worktrees", "card");

		await using var broker = await Broker.StartAsync(repository, () => removed, cancellationToken);
		await using var client = await broker.ConnectAsync(cancellationToken);

		var (text, isError) = await Workspace(client, sent: null, creating: Path.Combine("src", "Basket.cs"), cancellationToken);
		isError.ShouldBeTrue(text);
		text.ShouldContain(removed);
		text.ShouldContain("does not exist");
	}

	private static async Task<string> Origin(McpClient client, string? sent, CancellationToken cancellationToken)
	{
		var result = await CancellableToolCall.InvokeAsync(
			client, Probe.Name, new Dictionary<string, object?>(), progress: null, cancellationToken, originDirectory: sent);

		return string.Concat(result.Content.OfType<TextContentBlock>().Select(block => block.Text));
	}

	private static async Task<(string Text, bool IsError)> Workspace(
		McpClient client, string? sent, string? creating, CancellationToken cancellationToken)
	{
		var result = await CancellableToolCall.InvokeAsync(
			client,
			Probe.RoutedName,
			new Dictionary<string, object?> { ["creating"] = creating },
			progress: null,
			cancellationToken,
			originDirectory: sent);

		return (string.Concat(result.Content.OfType<TextContentBlock>().Select(block => block.Text)), result.IsError ?? false);
	}

	/// <summary>Where the call it answers is measured from, and which workspace it would be routed to.</summary>
	[McpServerToolType]
	public sealed class Probe(CallerPaths paths, WorkspaceManager workspaces)
	{
		public const string Name = "probe_origin";
		public const string RoutedName = "probe_workspace";

		[McpServerTool(Name = Name), Description("The directory this call's relative paths are measured from.")]
		public string Origin() => paths.Origin;

		[McpServerTool(Name = RoutedName), Description("The solution this call would be answered from.")]
		public string Routed([Description("A file the call would create.")] string? creating = null) =>
			workspaces.WorkspaceFor(WorkspaceHints.ForNewFile(null, paths.Of(creating)));
	}

	/// <summary>A broker serving MCP over pipes, as a stdio host serves its one client, with the probe beside its tools.</summary>
	private sealed class Broker : IAsyncDisposable
	{
		private readonly ServiceProvider _services;
		private readonly Pipe _toServer;
		private readonly Pipe _toClient;
		private readonly CancellationTokenSource _stop;
		private readonly Task _running;

		private Broker(ServiceProvider services, Pipe toServer, Pipe toClient, CancellationTokenSource stop, Task running)
		{
			_services = services;
			_toServer = toServer;
			_toClient = toClient;
			_stop = stop;
			_running = running;
		}

		public static Task<Broker> StartAsync(string defaultRoot, Func<string?>? callerDirectory, CancellationToken cancellationToken)
		{
			var toServer = new Pipe();
			var toClient = new Pipe();

			var services = new ServiceCollection();
			services.AddLogging();
			services
				.AddRoseMcpBroker(broker =>
				{
					broker.DefaultWorkspaceRoot = defaultRoot;
					broker.CallerDirectory = callerDirectory;
				})
				.WithTools<Probe>()
				.WithStreamServerTransport(toServer.Reader.AsStream(), toClient.Writer.AsStream());

			var provider = services.BuildServiceProvider();
			var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			var running = provider.GetRequiredService<McpServer>().RunAsync(stop.Token);

			return Task.FromResult(new Broker(provider, toServer, toClient, stop, running));
		}

		/// <summary>The broker's one client.</summary>
		public Task<McpClient> ConnectAsync(CancellationToken cancellationToken) =>
			McpClient.CreateAsync(
				new StreamClientTransport(_toServer.Writer.AsStream(), _toClient.Reader.AsStream()),
				cancellationToken: cancellationToken);

		public async ValueTask DisposeAsync()
		{
			await _stop.CancelAsync();

			try
			{
				await _running;
			}
			catch (OperationCanceledException)
			{
				// Stopped, as asked.
			}

			_stop.Dispose();
			await _services.DisposeAsync();
		}
	}
}
