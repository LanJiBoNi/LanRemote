using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Net.Sockets;
using System.Threading;

namespace LanRemote.Shared;

public sealed class FramedConnection : IDisposable
{
	private readonly Stream _stream;

	private readonly AesCtr? _enc;

	private readonly AesCtr? _dec;

	private readonly bool _leaveOpen;

	private readonly object _writeLock = new object();

	private long _sendSeq;

	private long _recvSeq;

	private long _bytesSent;

	private long _bytesReceived;

	private bool _disposed;

	public bool IsEncrypted => _enc != null;

	public long BytesSent => Interlocked.Read(ref _bytesSent);

	public long BytesReceived => Interlocked.Read(ref _bytesReceived);

	public FramedConnection(Stream stream, byte[]? key, bool leaveOpen = false)
	{
		_stream = stream ?? throw new ArgumentNullException("stream");
		_leaveOpen = leaveOpen;
		if (key != null)
		{
			if (key.Length != 32)
			{
				throw new ArgumentException("会话密钥必须为 32 字节", "key");
			}
			_enc = new AesCtr(key);
			_dec = new AesCtr(key);
		}
	}

	public bool TryWrite(MessageType type, ReadOnlySpan<byte> payload)
	{
		if (_disposed)
		{
			return false;
		}
		lock (_writeLock)
		{
			int num = 5 + payload.Length;
			byte[] array = ArrayPool<byte>.Shared.Rent(num);
			try
			{
				array[0] = (byte)type;
				BinaryPrimitives.WriteInt32LittleEndian(array.AsSpan(1, 4), payload.Length);
				if (payload.Length > 0)
				{
					payload.CopyTo(array.AsSpan(5));
				}
				if (_enc != null && payload.Length > 0)
				{
					_enc.Transform(array.AsSpan(5, payload.Length), (ulong)Interlocked.Increment(ref _sendSeq));
				}
				_stream.Write(array, 0, num);
				_stream.Flush();
				Interlocked.Add(ref _bytesSent, num);
				return true;
			}
			catch (Exception ex) when (((ex is IOException || ex is ObjectDisposedException || ex is SocketException) ? 1 : 0) != 0)
			{
				return false;
			}
			finally
			{
				ArrayPool<byte>.Shared.Return(array);
			}
		}
	}

	public bool TryRead(MessageBuffer target)
	{
		if (_disposed)
		{
			return false;
		}
		Span<byte> dst = stackalloc byte[5];
		if (!ReadExact(dst))
		{
			return false;
		}
		MessageType type = (MessageType)dst[0];
		int num = BinaryPrimitives.ReadInt32LittleEndian(dst.Slice(1, 4));
		if (num < 0 || num > 67108864)
		{
			throw new ProtocolException($"非法的消息长度 {num}");
		}
		target.EnsureCapacity(num);
		if (num > 0 && !ReadExact(target.Data.AsSpan(0, num)))
		{
			return false;
		}
		if (_dec != null && num > 0)
		{
			_dec.Transform(target.Data.AsSpan(0, num), (ulong)Interlocked.Increment(ref _recvSeq));
		}
		target.Type = type;
		target.Length = num;
		Interlocked.Add(ref _bytesReceived, num + 5);
		return true;
	}

	private bool ReadExact(Span<byte> dst)
	{
		int num;
		for (int i = 0; i < dst.Length; i += num)
		{
			try
			{
				num = _stream.Read(dst.Slice(i));
			}
			catch (Exception ex) when (((ex is IOException || ex is ObjectDisposedException || ex is SocketException) ? 1 : 0) != 0)
			{
				return false;
			}
			if (num <= 0)
			{
				return false;
			}
		}
		return true;
	}

	public void Dispose()
	{
		if (_disposed)
		{
			return;
		}
		_disposed = true;
		_enc?.Dispose();
		_dec?.Dispose();
		if (_leaveOpen)
		{
			return;
		}
		try
		{
			_stream.Dispose();
		}
		catch
		{
		}
	}
}
