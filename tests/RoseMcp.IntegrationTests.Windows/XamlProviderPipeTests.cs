using System.Diagnostics;
using System.IO.Pipes;
using System.Text;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using RoseMcp.Contracts;
using RoseMcp.LiveApp.Xaml;
using RoseMcp.Tap.Protocol;

namespace RoseMcp.IntegrationTests.Windows;

/// <summary>
/// The channel every XAML verb rides, driven directly rather than through a target app.
/// <para>
/// A live-app test cannot reach this. The provider lives inside somebody else's process, so nothing
/// in the suite can drop the far end of a pipe the host owns -- which is why the reconnect path was
/// unverified for as long as it existed. Here the far end is a <c>NamedPipeClientStream</c> in this
/// process and dropping it is one <c>Dispose</c>. For the same reason this is where a provider can be
/// made to answer late, or greet as a stale copy would: both need the far end to misbehave on cue,
/// which a real provider in a real app will not do.
/// </para>
/// </summary>
public sealed class XamlProviderPipeTests
{
	private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

	/// <summary>
	/// How long <see cref="RefuseAsync"/> gives a wait to answer a refusal before refusing another
	/// provider. Paces the attempts only: a refusal releases a wait that had snapshotted before it at
	/// once, so the outcome never turns on this being long enough.
	/// </summary>
	private static readonly TimeSpan RefusalRetry = TimeSpan.FromMilliseconds(250);

	/// <summary>
	/// A provider connects, sends its greeting, and the host reads it. The ordinary first connection,
	/// and the baseline the reconnect case is measured against.
	/// </summary>
	[Test]
	public async Task Reads_the_greeting_of_a_provider_that_connects()
	{
		using var pipe = new XamlProviderPipe(NullLogger.Instance);

		pipe.Listen().ShouldBeNull();

		// The host waits on a thread of its own, which is not a nicety: the pipe is created with no
		// output buffer, so a client that writes before the server has accepted blocks in its write
		// until somebody reads. Two real processes never notice, because the host is not the thing
		// that is blocked; one thread driving both ends stops dead, measured at the write.
		var waiting = Task.Run(() => pipe.WaitForProvider(Patience));

		using var provider = await ConnectAsync(pipe.Name);
		await SendFrameAsync(provider, XamlWire.Greeting(pipe.Nonce));

		(await waiting).ShouldBe(XamlWire.Greeting(pipe.Nonce));
		pipe.Connected.ShouldBeTrue();
		pipe.Refused.ShouldBeNull();
	}

	/// <summary>
	/// A provider that has been and gone leaves the stream refusing the next connection until it is
	/// disconnected, so the host hangs up before listening again.
	/// <para>
	/// Without that, a session whose pipe drops is over: the host re-injects, a fresh provider dials
	/// the same name, and nothing is listening -- which reads as a provider that failed to load rather
	/// than as a channel that was never reopened. That is the recovery a dropped pipe depends on, and
	/// this is the only place it can be made to happen: the provider lives inside somebody else's
	/// process, so no live-app test can drop the far end.
	/// </para>
	/// <para>
	/// Both providers greet alike, because a re-injected one is given the same key. So the wait is
	/// shown to be pending until the second greets: a host that handed back the departed provider's
	/// greeting would answer it at once, and take a dead tap for a live one.
	/// </para>
	/// </summary>
	[Test]
	public async Task Listens_again_for_a_provider_that_reconnects_after_the_first_one_goes()
	{
		using var pipe = new XamlProviderPipe(NullLogger.Instance);
		pipe.Listen().ShouldBeNull();

		(await GreetAsync(pipe)).Dispose();

		// The provider is gone, and nothing told the host -- exactly as when a target's tap dies.
		using var second = await ConnectAsync(pipe.Name);
		var waiting = await StartWaitingAsync(pipe);

		await Task.Delay(200);
		waiting.IsCompleted.ShouldBeFalse("the wait was answered before the second provider greeted");

		await SendFrameAsync(second, XamlWire.Greeting(pipe.Nonce));

		(await waiting).ShouldBe(XamlWire.Greeting(pipe.Nonce));
		pipe.Connected.ShouldBeTrue();
	}

	/// <summary>
	/// A provider that goes while the host is between reads is seen differently from one that goes under a
	/// pending read, and the host listens again either way.
	/// <para>
	/// Under a pending read the departure comes back as a zero-length read and the stream stays
	/// connected. A read issued after the far end has closed fails at once instead, and the stream marks
	/// itself broken: no longer connected, yet still holding the departed client, so listening on it again
	/// throws until it is disconnected. Which of the two a real tap's death lands on is down to where the
	/// reader was when it happened, so the host is held between the greeting and its next read here, and
	/// the provider goes then.
	/// </para>
	/// </summary>
	[Test]
	public async Task Listens_again_for_a_provider_that_goes_while_the_host_is_between_reads()
	{
		using var logger = new HoldsTheReaderAfterTheGreeting();
		using var pipe = new XamlProviderPipe(logger);
		pipe.Listen().ShouldBeNull();

		var first = await GreetAsync(pipe);
		logger.Holding.Wait(Patience).ShouldBeTrue("the reader never said a provider connected, so it was never held between reads");

		first.Dispose();
		logger.Release();

		using var second = await GreetAsync(pipe);
		pipe.Connected.ShouldBeTrue();
	}

	/// <summary>
	/// Holds the pipe's reader inside the line it logs when a provider greets, which is after the greeting
	/// is answered and before the next read is issued -- the one place a test can stop it between reads.
	/// Holds once, and for no longer than <see cref="Patience"/>, so a test that never releases it fails
	/// rather than wedging.
	/// </summary>
	private sealed class HoldsTheReaderAfterTheGreeting : ILogger, IDisposable
	{
		private readonly ManualResetEventSlim _released = new();
		private int _held;

		/// <summary>Set once the reader is inside the greeting's log line.</summary>
		public ManualResetEventSlim Holding { get; } = new();

		/// <summary>Lets the held reader go on to its next read.</summary>
		public void Release() => _released.Set();

		public IDisposable? BeginScope<TState>(TState state)
			where TState : notnull => null;

		public bool IsEnabled(LogLevel logLevel) => true;

		public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
		{
			var isGreeting = state is IReadOnlyList<KeyValuePair<string, object?>> values
				&& values.Any(value => value.Key == "{OriginalFormat}"
					&& value.Value is string format
					&& format.StartsWith("A XAML provider connected", StringComparison.Ordinal));
			if (!isGreeting || Interlocked.Exchange(ref _held, 1) == 1) return;

			Holding.Set();
			_released.Wait(Patience);
		}

		public void Dispose()
		{
			_released.Set();
			_released.Dispose();
			Holding.Dispose();
		}
	}

	/// <summary>
	/// And the reconnected provider serves requests, which is the half that makes the reconnect worth
	/// anything: a channel that accepts a connection and then cannot carry a verb has recovered
	/// nothing.
	/// </summary>
	[Test]
	public async Task Serves_a_request_over_the_reconnected_pipe()
	{
		using var pipe = new XamlProviderPipe(NullLogger.Instance);
		pipe.Listen().ShouldBeNull();

		(await GreetAsync(pipe)).Dispose();
		using var second = await GreetAsync(pipe);

		// Answering on a thread of its own, because Request writes and then blocks on the reply.
		var answering = Task.Run(async () =>
		{
			var (id, request) = await ReadRequestAsync(second);
			request.ShouldBe("tree");
			await SendFrameAsync(second, TapWire.Frame(id, "one\ttwo"));
		});

		pipe.Request("tree", Patience).ShouldBe("one\ttwo");
		await answering;
	}

	/// <summary>
	/// The reply to a request the host gave up on is not the answer to the next one. The provider
	/// serves on the app's UI thread, which the host cannot cancel, so a request that timed out is
	/// still answered -- later, and ahead of the reply to whatever the host asked next. That frame is
	/// well formed and answers a different question; read by position, the next request would take it
	/// as its own, and every answer after that would be one behind.
	/// </summary>
	[Test]
	public async Task Drops_a_late_reply_by_its_id_and_answers_the_next_request_with_its_own()
	{
		using var pipe = new XamlProviderPipe(NullLogger.Instance);
		pipe.Listen().ShouldBeNull();

		using var provider = await GreetAsync(pipe);
		var gaveUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

		// A provider that serves in order, as the real one does, and is slow with the first request:
		// it answers only once the host has stopped waiting for it.
		var serving = Task.Run(async () =>
		{
			var (first, _) = await ReadRequestAsync(provider);
			await gaveUp.Task;
			await SendFrameAsync(provider, TapWire.Frame(first, "the tree, late"));

			var (second, request) = await ReadRequestAsync(provider);
			request.ShouldBe("selection");
			await SendFrameAsync(provider, TapWire.Frame(second, "the selection"));
		});

		pipe.Request("tree", TimeSpan.FromMilliseconds(300)).ShouldBeNull();
		gaveUp.SetResult();

		pipe.Request("selection", Patience).ShouldBe("the selection");
		await serving;
	}

	/// <summary>
	/// A request the host stopped waiting for before the provider had even read it still reaches the provider
	/// whole, and the request after it is read as itself. The pipe has no output buffer, so a write is done only
	/// once the far end reads it, and a provider that is busy -- or a test provider whose thread has not been
	/// scheduled yet -- leaves the host's write waiting out its bound. What the host abandons then has to be a
	/// whole frame: half of one is a length with nothing behind it, which makes the provider read the next
	/// request's bytes as this one's body, or wait for good on the rest of it.
	/// </summary>
	[Test]
	public async Task A_request_abandoned_before_the_provider_read_it_arrives_whole_and_the_next_is_read_as_itself()
	{
		using var pipe = new XamlProviderPipe(NullLogger.Instance);
		pipe.Listen().ShouldBeNull();

		using var provider = await GreetAsync(pipe);

		// Nothing is reading yet, so the host's write cannot complete inside the bound.
		pipe.Request("tree", TimeSpan.FromMilliseconds(100)).ShouldBeNull();

		var serving = Task.Run(async () =>
		{
			var (first, tree) = await ReadRequestAsync(provider);
			tree.ShouldBe("tree");
			await SendFrameAsync(provider, TapWire.Frame(first, "the tree, late"));

			var (second, selection) = await ReadRequestAsync(provider);
			selection.ShouldBe("selection");
			await SendFrameAsync(provider, TapWire.Frame(second, "the selection"));
		});

		pipe.Request("selection", Patience).ShouldBe("the selection");
		await serving;
	}

	/// <summary>
	/// A press of the panel's Ask button is collected by asking, since the app never speaks first, and each ask names
	/// the press already held -- which is how the provider knows its press arrived and lets the chip go back to rest.
	/// A provider with no press answers <c>none</c>, which is an answer and not a silence.
	/// </summary>
	[Test]
	public async Task Collects_a_press_of_ask_naming_the_press_it_already_holds()
	{
		using var pipe = new XamlProviderPipe(NullLogger.Instance);
		pipe.Listen().ShouldBeNull();

		using var provider = await GreetAsync(pipe);
		var asked = new List<string>();

		var serving = Task.Run(async () =>
		{
			var (first, none) = await ReadRequestAsync(provider);
			asked.Add(none);
			await SendFrameAsync(provider, TapWire.Frame(first, "none\n"));

			var (second, fresh) = await ReadRequestAsync(provider);
			asked.Add(fresh);
			await SendFrameAsync(provider, TapWire.Frame(second, "ask\t1\telement\tthe element Button · Ok picked in the app\t42\t0\t\t500\n"));

			var (third, held) = await ReadRequestAsync(provider);
			asked.Add(held);
			await SendFrameAsync(provider, TapWire.Frame(third, "ask\t1\telement\tthe element Button · Ok picked in the app\t42\t0\t\t500\n"));
		});

		XamlPanelRequests.Ask(pipe, 0, Patience).ShouldBe((true, null));

		var (answered, press) = XamlPanelRequests.Ask(pipe, 0, Patience);
		answered.ShouldBeTrue();
		press.ShouldNotBeNull();
		press.Sequence.ShouldBe(1);
		press.Kind.ShouldBe("element");
		press.Element.ShouldBe(42UL);
		press.OtherElement.ShouldBeNull();
		press.Colour.ShouldBeNull();

		XamlPanelRequests.Ask(pipe, press.Sequence, Patience).Press!.Sequence.ShouldBe(1);

		await serving;
		asked.ShouldBe(["ask 0", "ask 0", "ask 1"]);
	}

	/// <summary>
	/// A provider that does not answer an ask is told apart from one with nothing pressed, so a host that gave up
	/// waiting does not take the silence for "no press" -- it asks again on its next turn.
	/// </summary>
	[Test]
	public async Task An_ask_the_provider_does_not_answer_is_not_read_as_no_press()
	{
		using var pipe = new XamlProviderPipe(NullLogger.Instance);
		pipe.Listen().ShouldBeNull();

		using var provider = await GreetAsync(pipe);
		var reading = Task.Run(() => ReadRequestAsync(provider));

		XamlPanelRequests.Ask(pipe, 0, TimeSpan.FromMilliseconds(300)).Answered.ShouldBeFalse();
		(await reading).Request.ShouldBe("ask 0");
	}

	/// <summary>
	/// A press made long before it is collected -- the panel outlives every session, so one pressed while no host was
	/// connected reaches the next -- is acknowledged, so the chip goes back to rest, and not kept to open a window
	/// about: nobody is waiting on it.
	/// </summary>
	[Test]
	public async Task A_press_made_long_before_it_was_collected_is_acknowledged_and_not_kept()
	{
		using var pipe = new XamlProviderPipe(NullLogger.Instance);
		pipe.Listen().ShouldBeNull();

		using var provider = await GreetAsync(pipe);
		var asked = new List<string>();
		var twoHours = (long)TimeSpan.FromHours(2).TotalMilliseconds;

		var serving = Task.Run(async () =>
		{
			for (var turn = 0; turn < 2; turn++)
			{
				var (id, request) = await ReadRequestAsync(provider);
				asked.Add(request);
				await SendFrameAsync(provider, TapWire.Frame(id, $"ask\t1\telement\tthe element Button · Ok\t42\t0\t\t{twoHours}\n"));
			}
		});

		var collector = new XamlAskCollector();

		collector.Collect(pipe, Patience, DateTime.UtcNow).ShouldBeNull();
		collector.Latest.ShouldBeNull("a press two hours old opens nothing");

		collector.Collect(pipe, Patience, DateTime.UtcNow).ShouldBeNull();

		await serving;
		asked.ShouldBe(["ask 0", "ask 1"], "the old press is still acknowledged, so the panel's chip goes back to rest");
	}

	/// <summary>
	/// A provider that reconnects is asked again from nothing, and a press it answers with is taken whatever its
	/// number: a host that kept comparing against the press the last connection gave it would miss a new press that
	/// happened to carry the same one.
	/// </summary>
	[Test]
	public async Task A_press_after_the_provider_reconnects_is_taken_whatever_its_number()
	{
		using var pipe = new XamlProviderPipe(NullLogger.Instance);
		pipe.Listen().ShouldBeNull();

		var collector = new XamlAskCollector();

		using (var first = await GreetAsync(pipe))
		{
			var answering = Task.Run(async () =>
			{
				var (id, request) = await ReadRequestAsync(first);
				request.ShouldBe("ask 0");
				await SendFrameAsync(first, TapWire.Frame(id, "ask\t1\telement\tthe element Button · Ok\t42\t0\t\t100\n"));
			});

			collector.Collect(pipe, Patience, DateTime.UtcNow).ShouldNotBeNull().Readable.ShouldBe("the element Button · Ok");
			await answering;
		}

		using var second = await GreetAsync(pipe);

		var reanswering = Task.Run(async () =>
		{
			var (id, request) = await ReadRequestAsync(second);
			request.ShouldBe("ask 0", "a reconnected provider is asked from nothing");
			await SendFrameAsync(second, TapWire.Frame(id, "ask\t1\tcolour\tthe colour #C2185B\t0\t0\t#C2185B\t100\n"));
		});

		collector.Collect(pipe, Patience, DateTime.UtcNow).ShouldNotBeNull();
		collector.Latest.ShouldNotBeNull().Kind.ShouldBe("colour");
		await reanswering;
	}

	/// <summary>
	/// Switching the change marks answers with where the provider said the switch went, and when the read of the panel
	/// that follows does not answer, says so rather than reporting the switch's default as though it had been read.
	/// </summary>
	[Test]
	public async Task A_switch_of_the_change_marks_keeps_the_providers_answer_when_the_read_after_times_out()
	{
		using var pipe = new XamlProviderPipe(NullLogger.Instance);
		pipe.Listen().ShouldBeNull();

		using var provider = await GreetAsync(pipe);

		var serving = Task.Run(async () =>
		{
			var (id, request) = await ReadRequestAsync(provider);
			request.ShouldBe("changes off");
			await SendFrameAsync(provider, TapWire.Frame(id, "off\n"));

			// The selection read is never answered.
			(await ReadRequestAsync(provider)).Request.ShouldBe("selection");
		});

		var switched = XamlPanelRequests.SwitchChangeMarks(
			pipe,
			shown: false,
			Patience,
			() => pipe.Request("selection", TimeSpan.FromMilliseconds(300)) is null
				? new LiveXamlSelection { Detail = "The XAML provider did not answer within 0.3s, asked for what is selected." }
				: new LiveXamlSelection { ChangeMarks = true });

		await serving;

		switched.ChangeMarks.ShouldBe(false, "the provider said where the switch went");
		switched.Detail.ShouldNotBeNull().ShouldContain("did not answer within 0.3s");
	}

	/// <summary>
	/// The change marks are switched by name, and the answer is where the provider says the switch is afterwards --
	/// not what was asked for, since the person can press the panel's own button at any moment.
	/// </summary>
	[Test]
	public async Task Switches_the_change_marks_and_reads_where_the_provider_left_them()
	{
		using var pipe = new XamlProviderPipe(NullLogger.Instance);
		pipe.Listen().ShouldBeNull();

		using var provider = await GreetAsync(pipe);

		var serving = Task.Run(async () =>
		{
			var (first, off) = await ReadRequestAsync(provider);
			off.ShouldBe("changes off");
			await SendFrameAsync(provider, TapWire.Frame(first, "off\n"));

			var (second, on) = await ReadRequestAsync(provider);
			on.ShouldBe("changes on");

			// Somebody pressed the panel's button between the two: the provider's answer is the truth.
			await SendFrameAsync(provider, TapWire.Frame(second, "off\n"));

			var (third, _) = await ReadRequestAsync(provider);
			await SendFrameAsync(provider, TapWire.Frame(third, "something else\n"));
		});

		XamlPanelRequests.ChangeMarks(pipe, shown: false, Patience).ShouldBe(false);
		XamlPanelRequests.ChangeMarks(pipe, shown: true, Patience).ShouldBe(false);
		XamlPanelRequests.ChangeMarks(pipe, shown: true, Patience).ShouldBeNull();

		await serving;
	}

	/// <summary>
	/// The mismatch the protocol version exists for. The host and the provider ship together, so the
	/// way two versions meet is a stale copy, and one that greets without a version is older than the
	/// host. Refused before anything is asked of it, since it would read rows it was not written for
	/// and answer with data -- and said as a refusal, because from outside it looks exactly like a
	/// provider that never connected.
	/// </summary>
	[Test]
	public async Task Refuses_a_provider_older_than_the_host_and_says_why()
	{
		using var pipe = new XamlProviderPipe(NullLogger.Instance);
		pipe.Listen().ShouldBeNull();

		var waiting = await StartWaitingAsync(pipe);

		// Released as soon as the greeting is refused, rather than at the bound, which RefuseAsync holds it to.
		(await RefuseAsync(pipe, waiting, XamlWire.UnversionedGreeting)).ShouldBeNull();

		pipe.Connected.ShouldBeFalse();
		pipe.Refused.ShouldNotBeNull();
		pipe.Refused.ShouldContain("older than this host", Case.Sensitive);
	}

	/// <summary>
	/// The pipe grants every packaged app on the machine, so whatever reaches it first greets first. A
	/// greeting in the right shape without the key this session issued is not the provider it injected.
	/// </summary>
	[Test]
	public async Task Refuses_a_provider_that_does_not_present_the_sessions_key()
	{
		using var pipe = new XamlProviderPipe(NullLogger.Instance);
		pipe.Listen().ShouldBeNull();

		var waiting = await StartWaitingAsync(pipe);

		(await RefuseAsync(pipe, waiting, XamlWire.Greeting("not-this-sessions-key"))).ShouldBeNull();
		pipe.Connected.ShouldBeFalse();
		pipe.Refused!.ShouldContain("key", Case.Sensitive);
	}

	/// <summary>
	/// Refusing a provider hangs up on it and listens again, so something that reached the pipe first
	/// cannot keep the provider this session injected from connecting after it -- and the refusal is
	/// forgotten once a provider is accepted, or a working session would go on reporting it.
	/// </summary>
	[Test]
	public async Task Accepts_the_right_provider_after_refusing_one()
	{
		using var pipe = new XamlProviderPipe(NullLogger.Instance);
		pipe.Listen().ShouldBeNull();

		var refused = await StartWaitingAsync(pipe);
		(await RefuseAsync(pipe, refused, XamlWire.Greeting("not-this-sessions-key"))).ShouldBeNull();

		using var provider = await GreetAsync(pipe);

		pipe.Connected.ShouldBeTrue();
		pipe.Refused.ShouldBeNull();
	}

	/// <summary>
	/// A host with nobody on the far end says so by returning null rather than waiting forever. The
	/// bound is what turns "the app is wedged" into a call that comes back and names the channel.
	/// </summary>
	[Test]
	public void Gives_up_on_a_provider_that_never_connects()
	{
		using var pipe = new XamlProviderPipe(NullLogger.Instance);
		pipe.Listen().ShouldBeNull();

		pipe.WaitForProvider(TimeSpan.FromMilliseconds(250)).ShouldBeNull();
		pipe.Connected.ShouldBeFalse();
		pipe.Refused.ShouldBeNull();
	}

	private static async Task<NamedPipeClientStream> ConnectAsync(string name)
	{
		var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
		await client.ConnectAsync((int)Patience.TotalMilliseconds);

		return client;
	}

	/// <summary>One length-prefixed UTF-8 message, which is the whole framing.</summary>
	private static async Task SendFrameAsync(Stream stream, string payload)
	{
		var bytes = Encoding.UTF8.GetBytes(payload);
		var header = new byte[4];
		header[0] = (byte)(bytes.Length & 0xFF);
		header[1] = (byte)((bytes.Length >> 8) & 0xFF);
		header[2] = (byte)((bytes.Length >> 16) & 0xFF);
		header[3] = (byte)((bytes.Length >> 24) & 0xFF);

		await stream.WriteAsync(header);
		await stream.WriteAsync(bytes);
		await stream.FlushAsync();
	}

	private static async Task<string> ReadFrameAsync(Stream stream)
	{
		var header = new byte[4];
		await stream.ReadExactlyAsync(header);

		var length = header[0] | (header[1] << 8) | (header[2] << 16) | (header[3] << 24);
		var payload = new byte[length];
		await stream.ReadExactlyAsync(payload);

		return Encoding.UTF8.GetString(payload);
	}

	/// <summary>A request as the host sends it: the id to answer under, and the request itself.</summary>
	private static async Task<(uint Id, string Request)> ReadRequestAsync(Stream stream)
	{
		var frame = await ReadFrameAsync(stream);
		TapWire.TryReadFrame(frame, out var id, out var request).ShouldBeTrue($"a request with no id: '{frame}'");

		return (id, request);
	}

	/// <summary>A pipe names itself before anything connects, which needs no I/O at all.</summary>
	[Test]
	public void Names_itself_after_the_host_that_owns_it()
	{
		using var pipe = new XamlProviderPipe(NullLogger.Instance);

		pipe.Name.ShouldStartWith($"rosemcp-xaml-{Environment.ProcessId}-", Case.Sensitive);
	}

	/// <summary>
	/// One provider connecting and greeting the host as the provider this session injected does,
	/// handed back so the caller decides when it goes away.
	/// <para>
	/// Dialled before anything waits. A connect completes only once the host is listening, which after a
	/// provider has gone is after it has hung up and put a fresh greeting in place; a wait begun before
	/// then can snapshot the departed provider's greeting, already answered, and come back with it while
	/// this one has not greeted at all. The wait still goes on a thread of its own before the greeting is
	/// sent, for the reason the first test records.
	/// </para>
	/// </summary>
	/// <param name="pipe">The listening host.</param>
	private static async Task<NamedPipeClientStream> GreetAsync(XamlProviderPipe pipe)
	{
		var provider = await ConnectAsync(pipe.Name);
		var waiting = await StartWaitingAsync(pipe);

		await SendFrameAsync(provider, XamlWire.Greeting(pipe.Nonce));

		(await waiting).ShouldBe(XamlWire.Greeting(pipe.Nonce));

		return provider;
	}

	/// <summary>
	/// Starts a wait for the next provider on a thread of its own, and returns once that thread is running.
	/// A wait snapshots the greeting it is waiting on when it begins, and on a loaded machine a thread-pool
	/// item can start long after the test has gone on to connect. Returning only once the thread runs
	/// narrows that to the few instructions between the signal and the snapshot rather than closing it.
	/// What is left matters only to a refusal, which releases only the waits that snapshotted before it,
	/// and <see cref="RefuseAsync"/> covers it by refusing again. A wait begun after a reconnect's connect
	/// completes snapshots the fresh greeting however late it starts.
	/// </summary>
	/// <param name="pipe">The listening host.</param>
	private static async Task<Task<string?>> StartWaitingAsync(XamlProviderPipe pipe)
	{
		// Continuations run asynchronously, or the test would resume on the waiting thread itself and
		// hold it off the wait it was started for.
		var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var waiting = Task.Run(() =>
		{
			started.SetResult();
			return pipe.WaitForProvider(Patience);
		});

		await started.Task;
		return waiting;
	}

	/// <summary>
	/// Connects a provider that greets with <paramref name="greeting"/>, which the host refuses, and
	/// returns what <paramref name="waiting"/> answered -- failing unless that was well inside the wait's
	/// own bound, since a refusal is meant to release a wait at once.
	/// <para>
	/// A refusal releases only the waits that had snapshotted the greeting before it, and nothing outside
	/// the pipe can see when a wait does. One whose thread was held off between starting and snapshotting
	/// misses the refusal and waits for the next provider instead. So a provider is refused again each
	/// time the wait has not answered within <see cref="RefusalRetry"/>: whenever its snapshot happened,
	/// the next refusal after it is one it sees, and the retry only paces the attempts rather than being
	/// something the outcome depends on.
	/// </para>
	/// </summary>
	/// <param name="pipe">The listening host.</param>
	/// <param name="waiting">A wait begun by <see cref="StartWaitingAsync"/>.</param>
	/// <param name="greeting">A greeting the host refuses.</param>
	private static async Task<string?> RefuseAsync(XamlProviderPipe pipe, Task<string?> waiting, string greeting)
	{
		var elapsed = Stopwatch.StartNew();

		while (true)
		{
			using (var provider = await ConnectAsync(pipe.Name))
			{
				await SendFrameAsync(provider, greeting);

				var answered = await Task.WhenAny(waiting, Task.Delay(RefusalRetry));
				if (answered == waiting) return await waiting;
			}

			elapsed.Elapsed.ShouldBeLessThan(Patience / 2, "the wait was not released by a refusal, so it waits out its bound instead");
		}
	}

	/// <summary>
	/// What the host believes about a provider that has gone. A server pipe's <c>IsConnected</c> is
	/// its own state rather than the far end's, so it stays true after the client closes unless a read
	/// happened to fail on the departure first -- and every decision the reconnect turns on is asked of
	/// it.
	/// </summary>
	[Test]
	public async Task Reports_whether_it_still_believes_a_departed_provider_is_connected()
	{
		using var pipe = new XamlProviderPipe(NullLogger.Instance);
		pipe.Listen().ShouldBeNull();

		var provider = await GreetAsync(pipe);
		pipe.Connected.ShouldBeTrue();

		provider.Dispose();

		// The pipe's reader is what sees the departure, and its read resumes on a thread-pool thread, so how
		// soon it is seen is up to the pool rather than the pipe: at the start of a suite whose tests block
		// pool threads, that is seconds. Waited for up to the bound every other step here is given, rather
		// than paused for, since a fixed pause is a guess at how busy the machine is -- and a host that never
		// notices still fails, at the bound.
		var waited = Stopwatch.StartNew();
		while (pipe.Connected && waited.Elapsed < Patience)
		{
			await Task.Delay(TimeSpan.FromMilliseconds(10));
		}

		pipe.Connected.ShouldBeFalse("a host that still believes a departed provider is connected never hangs up and never listens again");
	}
}
