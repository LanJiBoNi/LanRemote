namespace LanRemote.Shared;

public sealed class MonitorInfo
{
	public int X { get; init; }

	public int Y { get; init; }

	public int Width { get; init; }

	public int Height { get; init; }

	public bool Primary { get; init; }

	public string Name { get; init; } = string.Empty;


	public override string ToString()
	{
		return $"{Name} {Width}x{Height}{(Primary ? " (主)" : string.Empty)} @({X},{Y})";
	}

	public void Write(SpanWriter w)
	{
		w.I32(X);
		w.I32(Y);
		w.U16((ushort)Width);
		w.U16((ushort)Height);
		w.U8(Primary ? ((byte)1) : ((byte)0));
		w.Str(Name);
	}

	public static MonitorInfo Read(ref SpanReader r)
	{
		return new MonitorInfo
		{
			X = r.I32(),
			Y = r.I32(),
			Width = r.U16(),
			Height = r.U16(),
			Primary = (r.U8() != 0),
			Name = r.Str()
		};
	}
}
