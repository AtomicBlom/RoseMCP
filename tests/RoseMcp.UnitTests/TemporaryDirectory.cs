namespace RoseMcp.UnitTests;

/// <summary>A directory of a test's own under the temp folder, removed when the test is done with it.</summary>
internal sealed class TemporaryDirectory : IDisposable
{
	public string Path { get; } = Directory.CreateDirectory(
		System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rose-unit", Guid.NewGuid().ToString("N"))).FullName;

	public void Dispose()
	{
		try
		{
			Directory.Delete(Path, recursive: true);
		}
		catch (IOException)
		{
			// Left for the temp folder's own clean-up.
		}
	}
}
