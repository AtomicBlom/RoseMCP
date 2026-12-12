using System.Diagnostics;

using RoseMcp.Server;

namespace RoseMcp.IntegrationTests.Windows;

/// <summary>
/// A stdio process reads where its client stands out of the client's own process: on Windows, the current directory
/// in the parameters block the client's PEB points at, through two offsets every 64-bit Windows shares.
/// <para>
/// Against real processes, since what is read is another process's memory and nothing short of one has that memory
/// laid out as Windows lays it out.
/// </para>
/// </summary>
public sealed class ClientProcessTests
{
	private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

	[Test]
	public async Task The_directory_another_process_stands_in_is_read_out_of_it(CancellationToken cancellationToken)
	{
		var standing = Directory.CreateTempSubdirectory("rosemcp-client-");

		try
		{
			using var client = Start(Path.Combine(Environment.SystemDirectory, "cmd.exe"), standing.FullName);

			try
			{
				var read = await ReadAsync(client.Id, cancellationToken);

				read.ShouldBe(Path.TrimEndingDirectorySeparator(standing.FullName), StringCompareShould.IgnoreCase);
			}
			finally
			{
				client.Kill(entireProcessTree: true);
				await client.WaitForExitAsync(cancellationToken);
			}
		}
		finally
		{
			standing.Delete(recursive: true);
		}
	}

	/// <summary>
	/// A 32-bit client under WOW64 keeps its directory in a 32-bit block, which the 64-bit offsets do not describe:
	/// it is not read, rather than read wrongly, and the session stays where its server started.
	/// </summary>
	[Test]
	public async Task A_32_bit_process_is_not_read(CancellationToken cancellationToken)
	{
		var standing = Directory.CreateTempSubdirectory("rosemcp-client-");

		try
		{
			var x86 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SystemX86), "cmd.exe");
			using var client = Start(x86, standing.FullName);

			try
			{
				// Ready once a 64-bit read of the same kind would be: the process is up and waiting on its input.
				await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
				client.HasExited.ShouldBeFalse();

				ClientProcess.WorkingDirectoryOf(client.Id).ShouldBeNull();
			}
			finally
			{
				client.Kill(entireProcessTree: true);
				await client.WaitForExitAsync(cancellationToken);
			}
		}
		finally
		{
			standing.Delete(recursive: true);
		}
	}

	[Test]
	public void A_process_that_is_gone_is_not_read()
	{
		using var client = Start(Path.Combine(Environment.SystemDirectory, "cmd.exe"), Path.GetTempPath());
		var id = client.Id;
		client.Kill(entireProcessTree: true);
		client.WaitForExit();

		ClientProcess.WorkingDirectoryOf(id).ShouldBeNull();
	}

	/// <summary>A shell standing in <paramref name="directory"/>, held open on input that never comes.</summary>
	private static Process Start(string shell, string directory) =>
		Process.Start(new ProcessStartInfo(shell, "/d /q /k")
		{
			WorkingDirectory = directory,
			UseShellExecute = false,
			CreateNoWindow = true,
			RedirectStandardInput = true,
			RedirectStandardOutput = true,
		})!;

	/// <summary>The directory read out of the process, given the moment a process needs before its block is there to read.</summary>
	private static async Task<string?> ReadAsync(int processId, CancellationToken cancellationToken)
	{
		var deadline = DateTime.UtcNow + Patience;

		while (true)
		{
			if (ClientProcess.WorkingDirectoryOf(processId) is { } read) return read;
			if (DateTime.UtcNow > deadline) return null;

			await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken);
		}
	}
}
