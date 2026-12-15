using System;
using System.Buffers.Binary;
using System.Text;

namespace LanRemote.Shared;

public sealed class SpanWriter
{
	private byte[] _buffer;

	private int _length;

	public int Length => _length;

	public ReadOnlySpan<byte> Span => _buffer.AsSpan(0, _length);

	public SpanWriter(int capacity = 256)
	{
		_buffer = new byte[Math.Max(16, capacity)];
	}

	public byte[] ToArray()
	{
		return _buffer.AsSpan(0, _length).ToArray();
	}

	public void Reset()
	{
		_length = 0;
	}

	private void Ensure(int extra)
	{
		if (_length + extra > _buffer.Length)
		{
			int num;
			for (num = _buffer.Length; num < _length + extra; num *= 2)
			{
			}
			Array.Resize(ref _buffer, num);
		}
	}

	public void U8(byte value)
	{
		Ensure(1);
		_buffer[_length++] = value;
	}

	public void U16(ushort value)
	{
		Ensure(2);
		BinaryPrimitives.WriteUInt16LittleEndian(_buffer.AsSpan(_length, 2), value);
		_length += 2;
	}

	public void I16(short value)
	{
		U16((ushort)value);
	}

	public void U32(uint value)
	{
		Ensure(4);
		BinaryPrimitives.WriteUInt32LittleEndian(_buffer.AsSpan(_length, 4), value);
		_length += 4;
	}

	public void I32(int value)
	{
		U32((uint)value);
	}

	public void U64(ulong value)
	{
		Ensure(8);
		BinaryPrimitives.WriteUInt64LittleEndian(_buffer.AsSpan(_length, 8), value);
		_length += 8;
	}

	public void I64(long value)
	{
		U64((ulong)value);
	}

	public void Bytes(ReadOnlySpan<byte> value)
	{
		Ensure(value.Length);
		value.CopyTo(_buffer.AsSpan(_length));
		_length += value.Length;
	}

	public void Blob(ReadOnlySpan<byte> value)
	{
		U32((uint)value.Length);
		Bytes(value);
	}

	public void Str(string value)
	{
		int num = Encoding.UTF8.GetByteCount(value);
		if (num > 65535)
		{
			num = 65535;
		}
		U16((ushort)num);
		Ensure(num);
		Encoding.UTF8.GetBytes(value, _buffer.AsSpan(_length, num));
		_length += num;
	}
}
