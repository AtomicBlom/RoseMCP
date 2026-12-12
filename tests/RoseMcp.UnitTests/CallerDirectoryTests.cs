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
/// Through the broker's own filter over pipes, as a stdio client reaches it, with a probe tool answering where the
/// call was measured from, since a workspace tool would need a worker process this suite does not start.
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

	private static async Task<string> Origin(McpClient client, string? sent, CancellationToken cancellationToken)
	{
		var result = await CancellableToolCall.InvokeAsync(
			client, Probe.Name, new Dictionary<string, object?>(), progress: null, cancellationToken, originDirectory: sent);

		return string.Concat(result.Content.OfType<TextContentBlock>().Select(block => block.Text));
	}

	/// <summary>Where the call it answers is measured from.</summary>
	[McpServerToolType]
	public sealed class Probe(CallerPaths paths)
	{
		public const string Name = "probe_origin";

		[McpServerTool(Name = Name), Description("The directory this call's relative paths are measured from.")]
		public string Origin() => paths.Origin;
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
