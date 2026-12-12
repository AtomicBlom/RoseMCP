using RoseMcp.Settings;

namespace RoseMcp.UnitTests;

/// <summary>
/// The per-machine record of accepted reasons. Every broker on the machine writes it -- the tray's, and any
/// stdio server's beside it -- so a change is a read, a change and a write under a lock held across
/// processes, and a write is a rename, never a file half-written. What it holds is the person's own choices,
/// so nothing here may lose one: not a race, not a crash, not a file somebody broke by hand.
/// </summary>
public sealed class WorkspaceHealthFileTests
{
	[Test]
	public void The_record_lives_beside_the_settings() =>
		WorkspaceHealthFile.PathFor(@"D:\local").ShouldBe(Path.Combine(@"D:\local", "BinaryVibrance", "RoseMCP", "workspace-health.json"));

	[Test]
	public void Nothing_written_yet_reads_as_nothing_recorded()
	{
		using var home = new TemporaryLocalAppData();

		WorkspaceHealthFile.Read(home.Path).Solutions.ShouldBeEmpty();
	}

	[Test]
	public void What_is_written_is_what_is_read()
	{
		using var home = new TemporaryLocalAppData();
		var accepted = new DateTime(2026, 10, 2, 9, 20, 0, DateTimeKind.Utc);

		var written = WorkspaceHealthFile.Update(record => record with { Solutions = [Solution("A", accepted)] }, home.Path);

		written.Succeeded.ShouldBeTrue(written.Failure);

		var read = WorkspaceHealthFile.Read(home.Path).Solutions.ShouldHaveSingleItem();
		read.Solution.ShouldBe(Path.Combine(Path.GetTempPath(), "A.slnx"));
		read.Accepted.ShouldHaveSingleItem().AcceptedUtc.ShouldBe(accepted);
		read.Accepted[0].Note.ShouldBe("Expected.");
	}

	/// <summary>
	/// Many changes at once each land: the one that lost the race reads what the winner wrote and changes
	/// that, rather than writing over it from what it read before.
	/// </summary>
	[Test]
	public async Task Changes_made_at_once_all_land()
	{
		using var home = new TemporaryLocalAppData();

		await Task.WhenAll(Enumerable.Range(0, 16).Select(index => Task.Run(() =>
			WorkspaceHealthFile.Update(record => record with { Solutions = [.. record.Solutions, Solution($"S{index}")] }, home.Path)
				.Succeeded.ShouldBeTrue())));

		WorkspaceHealthFile.Read(home.Path).Solutions.Count.ShouldBe(16);
	}

	/// <summary>
	/// Another process holding the record is waited for, not written over: the lock file is held exclusively for
	/// the read, the change and the write, which is what keeps two brokers from each saving what they read first.
	/// <para>
	/// The holder lets go from this test's own thread, for the reason <see cref="OnItsOwnThread"/> gives, and the
	/// change is given <see cref="Patience"/>, so a change that has finished while the lock is still held got past
	/// the lock or failed, and the assertion says which.
	/// </para>
	/// </summary>
	[Test]
	public async Task A_change_waits_for_another_writer_to_finish()
	{
		using var home = new TemporaryLocalAppData();
		var path = WorkspaceHealthFile.PathFor(home.Path);
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);

		Task<WorkspaceHealthWrite> waiting;

		using (new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
		{
			waiting = OnItsOwnThread(() => WorkspaceHealthFile.Update(record => record with { Solutions = [Solution("A")] }, home.Path, Patience));

			Thread.Sleep(300);
			waiting.IsCompleted.ShouldBeFalse($"a change must wait for the process holding the lock, and this one {Outcome(waiting)}");
		}

		var written = await waiting;

		written.Succeeded.ShouldBeTrue(written.Failure);
		WorkspaceHealthFile.Read(home.Path).Solutions.ShouldHaveSingleItem();
	}

	/// <summary>A change that changes nothing writes nothing, so seeing the same reasons again costs no write.</summary>
	[Test]
	public void A_change_that_changes_nothing_writes_nothing()
	{
		using var home = new TemporaryLocalAppData();

		WorkspaceHealthFile.Update(record => record, home.Path).Succeeded.ShouldBeTrue();

		File.Exists(WorkspaceHealthFile.PathFor(home.Path)).ShouldBeFalse();
	}

	/// <summary>
	/// A file somebody broke by hand still holds what they meant, so it is moved aside rather than written over,
	/// and the change lands in a fresh one.
	/// </summary>
	[Test]
	public void A_file_that_does_not_parse_is_moved_aside_rather_than_written_over()
	{
		using var home = new TemporaryLocalAppData();
		var path = WorkspaceHealthFile.PathFor(home.Path);
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		File.WriteAllText(path, "{ \"solutions\": [ broken");

		WorkspaceHealthFile.Read(home.Path).Solutions.ShouldBeEmpty();
		WorkspaceHealthFile.Update(record => record with { Solutions = [Solution("A")] }, home.Path).Succeeded.ShouldBeTrue();

		WorkspaceHealthFile.Read(home.Path).Solutions.ShouldHaveSingleItem();
		var aside = Directory.GetFiles(Path.GetDirectoryName(path)!, "workspace-health.json.unreadable-*").ShouldHaveSingleItem();
		File.ReadAllText(aside).ShouldBe("{ \"solutions\": [ broken");
	}

	/// <summary>A newer build's record is read, and never written over by a build that would drop what it does not know.</summary>
	[Test]
	public void A_newer_builds_record_is_never_written_over()
	{
		using var home = new TemporaryLocalAppData();
		var path = WorkspaceHealthFile.PathFor(home.Path);
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		File.WriteAllText(path, """{ "version": 99, "solutions": [] }""");

		WorkspaceHealthFile.Update(record => record with { Solutions = [Solution("A")] }, home.Path).Failure.ShouldNotBeNull().ShouldContain("newer RoseMCP", Case.Sensitive);

		File.ReadAllText(path).ShouldContain("99", Case.Sensitive);
	}

	/// <summary>Nothing is left beside the record but the record and its lock: a write's temporary file is renamed into place or removed.</summary>
	[Test]
	public void A_write_leaves_no_temporary_file()
	{
		using var home = new TemporaryLocalAppData();

		WorkspaceHealthFile.Update(record => record with { Solutions = [Solution("A")] }, home.Path).Succeeded.ShouldBeTrue();

		Directory.GetFiles(Path.GetDirectoryName(WorkspaceHealthFile.PathFor(home.Path))!)
			.Select(Path.GetFileName)
			.Order(StringComparer.Ordinal)
			.ShouldBe(["workspace-health.json", "workspace-health.json.lock"]);
	}

	/// <summary>
	/// A file another process holds is not a file that holds nothing. A change that cannot read it, or cannot
	/// replace it, fails and leaves it as it was, rather than moving it aside and writing a record holding only
	/// the change -- which would lose every acceptance to a moment's sharing violation.
	/// </summary>
	[Test]
	[Arguments(FileShare.Read)]
	[Arguments(FileShare.None)]
	public void A_file_another_process_holds_keeps_its_acceptances(FileShare share)
	{
		using var home = new TemporaryLocalAppData();
		var path = WorkspaceHealthFile.PathFor(home.Path);
		WorkspaceHealthFile.Update(record => record with { Solutions = [Solution("Kept")] }, home.Path).Succeeded.ShouldBeTrue();

		using (new FileStream(path, FileMode.Open, FileAccess.Read, share))
		{
			// Where the holder's sharing allows the replace, as a Unix lock does, the change lands beside what was
			// there; where it does not, the change fails. Either way nothing that was there is lost.
			WorkspaceHealthFile.Update(record => record with { Solutions = [.. record.Solutions, Solution("Added")] }, home.Path, TimeSpan.FromMilliseconds(100));
		}

		WorkspaceHealthFile.Read(home.Path).Solutions.ShouldContain(solution => solution.Solution.EndsWith("Kept.slnx", StringComparison.Ordinal));
		Directory.GetFiles(Path.GetDirectoryName(path)!, "workspace-health.json.unreadable-*").ShouldBeEmpty();
	}

	/// <summary>
	/// A reader holds the record only for the moment a read takes, so a write that meets one waits it out rather
	/// than losing the change: Windows refuses to replace a file anybody has open, however they share it.
	/// <para>
	/// The reader lets go from this test's own thread, for the reason <see cref="OnItsOwnThread"/> gives.
	/// </para>
	/// </summary>
	[Test]
	public async Task A_write_waits_out_a_reader_rather_than_losing_its_change()
	{
		using var home = new TemporaryLocalAppData();
		var path = WorkspaceHealthFile.PathFor(home.Path);
		WorkspaceHealthFile.Update(record => record with { Solutions = [Solution("A")] }, home.Path).Succeeded.ShouldBeTrue();

		WorkspaceHealthFile.TryRead(home.Path, out var read).ShouldBeTrue();
		read.Solutions.ShouldHaveSingleItem();

		Task<WorkspaceHealthWrite> writing;

		// A reader holding the file as this one opens it.
		using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
		{
			writing = OnItsOwnThread(() => WorkspaceHealthFile.Update(record => record with { Solutions = [.. record.Solutions, Solution("B")] }, home.Path, Patience));
			Thread.Sleep(200);
		}

		var written = await writing;

		written.Succeeded.ShouldBeTrue(written.Failure);
		WorkspaceHealthFile.Read(home.Path).Solutions.Count.ShouldBe(2);
	}

	/// <summary>
	/// A record an earlier build wrote names what an acceptance covers <c>project</c>; it reads back covering the
	/// same thing, and is written back in this version's shape.
	/// </summary>
	[Test]
	public void A_version_1_record_keeps_what_it_covered()
	{
		using var home = new TemporaryLocalAppData();
		var path = WorkspaceHealthFile.PathFor(home.Path);
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		File.WriteAllText(path, """
			{
			  "version": 1,
			  "solutions": [
			    {
			      "solution": "D:\\repo\\Shop.slnx",
			      "accepted": [ { "kind": "project-not-loaded", "project": "Legacy.Tests", "acceptedUtc": "2026-10-02T09:20:00Z", "agentsRead": "Nothing" } ],
			      "seen": [ { "kind": "project-not-loaded", "project": "Legacy.Tests", "firstSeenUtc": "2026-10-01T09:20:00Z", "lastSeenUtc": "2026-10-02T09:20:00Z" } ]
			    }
			  ]
			}
			""");

		var solution = WorkspaceHealthFile.Read(home.Path).Solutions.ShouldHaveSingleItem();
		solution.Accepted.ShouldHaveSingleItem().Covering.ShouldBe("Legacy.Tests");
		solution.Seen.ShouldHaveSingleItem().Covering.ShouldBe("Legacy.Tests");

		WorkspaceHealthFile.Update(record => record with { Solutions = [.. record.Solutions, Solution("A")] }, home.Path).Succeeded.ShouldBeTrue();

		var written = File.ReadAllText(path);
		written.ShouldContain($"\"version\": {WorkspaceHealthFile.CurrentVersion}", Case.Sensitive);
		written.ShouldNotContain("\"project\"", Case.Sensitive);
		WorkspaceHealthFile.Read(home.Path).Solutions[0].Accepted.ShouldHaveSingleItem().Covering.ShouldBe("Legacy.Tests");
	}

	/// <summary>A write that cannot land says why, so the person accepting a reason is told what stopped it.</summary>
	[Test]
	public void A_write_that_cannot_land_says_why()
	{
		using var home = new TemporaryLocalAppData();
		var path = WorkspaceHealthFile.PathFor(home.Path);
		WorkspaceHealthFile.Update(record => record with { Solutions = [Solution("A")] }, home.Path).Succeeded.ShouldBeTrue();

		using (new FileStream(path + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
		{
			var refused = WorkspaceHealthFile.Update(record => record with { Solutions = [] }, home.Path, TimeSpan.FromMilliseconds(100));

			refused.Succeeded.ShouldBeFalse();
			refused.Failure.ShouldNotBeNull().ShouldContain("workspace-health.json.lock", Case.Sensitive);
		}
	}

	/// <summary>
	/// Longer than any test here holds the record, so a change still waiting cannot give up before the holder lets
	/// go, and one that finished early did so by getting past the holder or failing.
	/// </summary>
	private static readonly TimeSpan Patience = TimeSpan.FromMinutes(1);

	/// <summary>
	/// Starts <paramref name="change"/> on a thread of its own, for a test that holds the record and lets go from its
	/// own thread.
	/// <para>
	/// Every change in this process queues on one gate, held by the change waiting for this test's holder, and the
	/// suite runs many changes at once, each blocking a thread-pool thread on that gate. A holder let go from an
	/// <c>await</c>'s continuation needs a free pool thread to run, so with the pool starved it waits on the very
	/// change that is waiting on it, until the change runs out of patience and finishes with the record still held.
	/// A sleep on the test's own thread needs nothing from the pool, and a change on a thread of its own starts at
	/// once rather than whenever the pool reaches it.
	/// </para>
	/// </summary>
	private static Task<WorkspaceHealthWrite> OnItsOwnThread(Func<WorkspaceHealthWrite> change) =>
		Task.Factory.StartNew(change, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

	/// <summary>How a change that has finished ended, for an assertion that has to say which way.</summary>
	private static string Outcome(Task<WorkspaceHealthWrite> change) => change.Status switch
	{
		TaskStatus.RanToCompletion when change.Result.Succeeded => "wrote its change",
		TaskStatus.RanToCompletion => $"failed: {change.Result.Failure}",
		TaskStatus.Faulted => $"threw {change.Exception!.InnerException}",
		_ => $"ended {change.Status}",
	};

	private static SolutionHealthRecord Solution(string name, DateTime? accepted = null) => new()
	{
		Solution = Path.Combine(Path.GetTempPath(), $"{name}.slnx"),
		Accepted =
		[
			new AcceptedReasonRecord
			{
				Kind = "project-not-loaded",
				Covering = "Legacy.Tests",
				AcceptedUtc = accepted ?? DateTime.UtcNow,
				AgentsRead = "Note",
				Note = "Expected.",
			},
		],
	};
}
