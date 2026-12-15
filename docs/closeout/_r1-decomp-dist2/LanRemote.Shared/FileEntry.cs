namespace LanRemote.Shared;

public sealed class FileEntry
{
	public string Name { get; init; } = string.Empty;


	public long Size { get; init; }

	public bool IsDirectory { get; init; }
}
