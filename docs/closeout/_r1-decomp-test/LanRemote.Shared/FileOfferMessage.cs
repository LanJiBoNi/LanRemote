namespace LanRemote.Shared;

public sealed class FileOfferMessage
{
	public ushort Id { get; init; }

	public FileDirection Direction { get; init; }

	public string Name { get; init; } = string.Empty;


	public long Size { get; init; }

	public byte[] Serialize()
	{
		SpanWriter spanWriter = new SpanWriter(64);
		spanWriter.U8(3);
		spanWriter.U16(Id);
		spanWriter.U8((byte)Direction);
		spanWriter.Str(Name);
		spanWriter.I64(Size);
		return spanWriter.ToArray();
	}
}
