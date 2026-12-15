using System;
using System.Buffers.Binary;
using System.Text;

namespace LanRemote.Shared;

public ref struct SpanReader
{
	private readonly ReadOnlySpan<byte> _span;

	private int _position;

	public int Remaining => _span.Length - _position;

	public SpanReader(ReadOnlySpan<byte> span)
	{
		_span = span;
		_position = 0;
	}

	private ReadOnlySpan<byte> Take(int count)
	{
		if (count < 0 || _position + count > _span.Length)
		{
			throw new ProtocolException("消息体长度不足");
		}
		ReadOnlySpan<byte> result = _span.Slice(_position, count);
		_position += count;
		return result;
	}

	public byte U8()
	{
		return Take(1)[0];
	}

	public ushort U16()
	{
		return BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
	}

	public short I16()
	{
		return (short)U16();
	}

	public uint U32()
	{
		return BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
	}

	public int I32()
	{
		return (int)U32();
	}

	public ulong U64()
	{
		return BinaryPrimitives.ReadUInt64LittleEndian(Take(8));
	}

	public long I64()
	{
		return (long)U64();
	}

	public ReadOnlySpan<byte> Bytes(int count)
	{
		return Take(count);
	}

	public ReadOnlySpan<byte> Rest()
	{
		return Take(Remaining);
	}

	public string Str()
	{
		return Encoding.UTF8.GetString(Take(U16()));
	}

	public ReadOnlySpan<byte> Blob()
	{
		return Take(checked((int)U32()));
	}
}
