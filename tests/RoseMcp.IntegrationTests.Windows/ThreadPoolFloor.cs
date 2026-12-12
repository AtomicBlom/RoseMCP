namespace RoseMcp.IntegrationTests.Windows;

/// <summary>
/// Sizes the thread pool for the blocking this suite does on purpose, before any test runs.
/// <para>
/// The host's XAML channel is synchronous: a request holds its caller until the reply or the bound, and so does
/// waiting for a provider. The tests call it as the host does, from pool threads, and their stand-in providers
/// dial with <c>NamedPipeClientStream</c>, whose connect holds a pool thread too while it waits. What moves the
/// channel -- the pipe's reader taking a greeting, a reply or a departure -- is an I/O completion, and that runs on
/// a pool thread as well. The pool starts with one thread per core and adds more slowly once they are all held,
/// and more slowly still on a busy machine, so with the suite's tests starting together the reader waits behind
/// them past their own bounds: a greeting unread after five seconds, a reconnect that times out, a departure seen
/// late -- each reported as the pipe failing to do what it does.
/// </para>
/// <para>
/// A floor well above what the tests hold at once -- two or three threads each, while they wait -- lets the pool
/// start a thread for the reader as soon as it needs one. It is a floor, not a cap: nothing is started until work
/// asks for it.
/// </para>
/// </summary>
public static class ThreadPoolFloor
{
	private const int Threads = 64;

	/// <summary>Raises the pool's minimum to <see cref="Threads"/>, or leaves it where it is already higher.</summary>
	[Before(HookType.TestSession)]
	public static void Raise()
	{
		ThreadPool.GetMinThreads(out var workers, out var completions);
		ThreadPool.SetMinThreads(Math.Max(workers, Threads), Math.Max(completions, Threads));
	}
}
