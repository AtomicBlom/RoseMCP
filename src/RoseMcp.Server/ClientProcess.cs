using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace RoseMcp.Server;

/// <summary>
/// The process a stdio relay serves: the one that started it, past any shell in between.
/// <para>
/// A client starts its stdio servers itself, so the relay's parent is the client -- unless the client was
/// configured to start it through a shell, as <c>cmd /c</c> is often written into a Windows configuration,
/// in which case the client is the shell's parent. Only shells are walked past, and only a few levels, so
/// whatever is found is something that chose to start the relay.
/// </para>
/// <para>
/// A process id outlives its process, and Windows hands it to the next process it starts, so a parent that
/// started after its child is not the parent at all and the walk stops there. Anything that cannot be read --
/// another user's process, a platform with neither <c>/proc</c> nor <c>ntdll</c> -- ends the walk where it is.
/// </para>
/// </summary>
public static class ClientProcess
{
	private const int MaxShells = 4;

	private const uint ProcessQueryLimitedInformation = 0x1000;

	private const int ProcessBasicInformationClass = 0;

	private const uint ProcessQueryInformation = 0x0400;

	private const uint ProcessVmRead = 0x0010;

	/// <summary>Where a 64-bit PEB holds the address of the process's parameters block.</summary>
	private const int PebProcessParametersOffset = 0x20;

	/// <summary>Where a 64-bit parameters block holds the current directory's path.</summary>
	private const int ParametersCurrentDirectoryOffset = 0x38;

	/// <summary>The programs a client might start the relay through rather than directly.</summary>
	private static readonly HashSet<string> Shells = new(StringComparer.OrdinalIgnoreCase)
	{
		"cmd", "powershell", "pwsh", "conhost", "sh", "bash", "dash", "zsh", "env",
	};

	/// <summary>The process that started this one, past any shell, with its name; null where it cannot be found.</summary>
	public static (int Id, string? Name)? Find()
	{
		using var self = Process.GetCurrentProcess();

		var child = self.Id;
		var childStarted = StartedUtc(self);
		(int Id, string? Name)? found = null;

		for (var level = 0; level <= MaxShells; level++)
		{
			if (ParentOf(child) is not { } parentId) break;

			using var parent = Open(parentId);
			if (parent is null) break;

			var parentStarted = StartedUtc(parent);
			var reused = parentStarted is { } born && childStarted is { } childBorn && born > childBorn;
			if (reused) break;

			var name = NameOf(parent);
			found = (parentId, name);

			if (name is null || !IsShell(name)) break;

			child = parentId;
			childStarted = parentStarted;
		}

		return found;
	}

	/// <summary>Whether a process of this name is a shell a client might start the relay through.</summary>
	public static bool IsShell(string processName) => Shells.Contains(processName);

	/// <summary>
	/// The directory <paramref name="processId"/> stands in now: <c>/proc/&lt;id&gt;/cwd</c> on Linux, and on Windows
	/// the current directory in the process's own parameters block, which is where Windows keeps it. Null where it
	/// cannot be read -- another user's process, a 32-bit process under WOW64, whose directory is kept in its 32-bit
	/// block, or a platform with neither.
	/// </summary>
	public static string? WorkingDirectoryOf(int processId)
	{
		try
		{
			var directory = OperatingSystem.IsWindows() ? WindowsWorkingDirectoryOf(processId)
				: OperatingSystem.IsLinux() ? new DirectoryInfo($"/proc/{processId.ToString(CultureInfo.InvariantCulture)}/cwd").LinkTarget
				: null;

			return string.IsNullOrEmpty(directory) ? null : Path.TrimEndingDirectorySeparator(directory);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException)
		{
			return null;
		}
	}

	/// <summary>
	/// Reads the <c>CurrentDirectory</c> of a 64-bit process's <c>RTL_USER_PROCESS_PARAMETERS</c>, found through its PEB.
	/// Both offsets are the same in every 64-bit Windows, x64 and ARM64 alike, which is why only a 64-bit reader
	/// reads, and only a 64-bit target is read.
	/// </summary>
	private static string? WindowsWorkingDirectoryOf(int processId)
	{
		if (!Environment.Is64BitProcess) return null;

		var handle = OpenProcess(ProcessQueryInformation | ProcessVmRead, inheritHandle: false, processId);
		if (handle == IntPtr.Zero) return null;

		try
		{
			var isWow64 = IsWow64Process(handle, out var wow64) && wow64;
			if (isWow64) return null;

			var status = NtQueryInformationProcess(
				handle, ProcessBasicInformationClass, out var information, Marshal.SizeOf<ProcessBasicInformation>(), out _);
			if (status != 0) return null;

			var pointer = new byte[IntPtr.Size];
			if (!ReadFully(handle, information.PebBaseAddress + PebProcessParametersOffset, pointer)) return null;

			var parameters = (IntPtr)BitConverter.ToInt64(pointer);

			// A UNICODE_STRING: its length in bytes, its capacity, four bytes of padding, then the buffer's address.
			var currentDirectory = new byte[16];
			if (!ReadFully(handle, parameters + ParametersCurrentDirectoryOffset, currentDirectory)) return null;

			var length = BitConverter.ToUInt16(currentDirectory, 0);
			var buffer = (IntPtr)BitConverter.ToInt64(currentDirectory, 8);
			if (length == 0 || buffer == IntPtr.Zero) return null;

			var text = new byte[length];

			return ReadFully(handle, buffer, text) ? Encoding.Unicode.GetString(text) : null;
		}
		finally
		{
			CloseHandle(handle);
		}
	}

	private static bool ReadFully(IntPtr process, IntPtr address, byte[] buffer) =>
		ReadProcessMemory(process, address, buffer, buffer.Length, out var read) && read == buffer.Length;

	/// <summary>The id of the process that started <paramref name="processId"/>, where the platform says.</summary>
	public static int? ParentOf(int processId)
	{
		try
		{
			if (OperatingSystem.IsWindows()) return WindowsParentOf(processId);
			if (OperatingSystem.IsLinux()) return LinuxParentOf(processId);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or FormatException or DllNotFoundException or EntryPointNotFoundException)
		{
			return null;
		}

		return null;
	}

	/// <summary>The parent id in <c>/proc/&lt;id&gt;/stat</c>: the second field after the command, which is in parentheses and may contain anything.</summary>
	private static int? LinuxParentOf(int processId)
	{
		var stat = File.ReadAllText($"/proc/{processId.ToString(CultureInfo.InvariantCulture)}/stat");
		var afterCommand = stat.LastIndexOf(')');
		if (afterCommand < 0) return null;

		var fields = stat[(afterCommand + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
		if (fields.Length < 2) return null;

		var parent = int.Parse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture);

		return parent > 0 ? parent : null;
	}

	private static int? WindowsParentOf(int processId)
	{
		var handle = OpenProcess(ProcessQueryLimitedInformation, inheritHandle: false, processId);
		if (handle == IntPtr.Zero) return null;

		try
		{
			var status = NtQueryInformationProcess(
				handle, ProcessBasicInformationClass, out var information, Marshal.SizeOf<ProcessBasicInformation>(), out _);
			if (status != 0) return null;

			var parent = (int)information.InheritedFromUniqueProcessId;

			return parent > 0 ? parent : null;
		}
		finally
		{
			CloseHandle(handle);
		}
	}

	private static Process? Open(int processId)
	{
		try
		{
			return Process.GetProcessById(processId);
		}
		catch (ArgumentException)
		{
			return null;
		}
	}

	private static string? NameOf(Process process)
	{
		try
		{
			return process.ProcessName;
		}
		catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException)
		{
			return null;
		}
	}

	private static DateTime? StartedUtc(Process process)
	{
		try
		{
			return process.StartTime.ToUniversalTime();
		}
		catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
		{
			return null;
		}
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct ProcessBasicInformation
	{
		public IntPtr ExitStatus;
		public IntPtr PebBaseAddress;
		public IntPtr AffinityMask;
		public IntPtr BasePriority;
		public IntPtr UniqueProcessId;
		public IntPtr InheritedFromUniqueProcessId;
	}

	[DllImport("ntdll.dll")]
	private static extern int NtQueryInformationProcess(
		IntPtr process, int informationClass, out ProcessBasicInformation information, int length, out int returnLength);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern IntPtr OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);

	[DllImport("kernel32.dll", SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool CloseHandle(IntPtr handle);

	[DllImport("kernel32.dll", SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool ReadProcessMemory(IntPtr process, IntPtr address, byte[] buffer, nint size, out nint read);

	[DllImport("kernel32.dll", SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool IsWow64Process(IntPtr process, [MarshalAs(UnmanagedType.Bool)] out bool wow64);
}
