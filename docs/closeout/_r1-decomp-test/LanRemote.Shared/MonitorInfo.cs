using System;

namespace LanRemote.Shared;

public sealed class MonitorInfo
{
	public int X { get; init; }

	public int Y { get; init; }

	public int Width { get; init; }

	public int Height { get; init; }

	public bool Primary { get; init; }

	public int Hz { get; set; }

	public int ScalePercent { get; set; }

	public int Dpi { get; set; }

	public string Name { get; init; } = string.Empty;


	public override string ToString()
	{
		return $"{Name} {Width}x{Height}{((Hz > 0) ? $"@{Hz}" : string.Empty)}{((ScalePercent > 0) ? $" 缩放{ScalePercent}%" : string.Empty)}{(Primary ? " (主)" : string.Empty)} @({X},{Y})";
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

	public void WriteTail(SpanWriter w)
	{
		w.U16((ushort)Math.Clamp(Hz, 0, 1000));
		w.U16((ushort)Math.Clamp(ScalePercent, 0, 600));
		w.U16((ushort)Math.Clamp(Dpi, 0, 1000));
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

	public static void ReadTail(ref SpanReader r, MonitorInfo m)
	{
		m.Hz = r.U16();
		m.ScalePercent = r.U16();
		m.Dpi = r.U16();
	}
}
