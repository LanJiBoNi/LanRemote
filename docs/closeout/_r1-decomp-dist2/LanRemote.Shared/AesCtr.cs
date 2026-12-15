using System;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace LanRemote.Shared;

internal sealed class AesCtr : IDisposable
{
	private readonly Aes _aes;

	private readonly ICryptoTransform _ecb;

	private byte[] _counter = Array.Empty<byte>();

	private byte[] _keystream = Array.Empty<byte>();

	public AesCtr(byte[] key)
	{
		_aes = Aes.Create();
		_aes.Mode = CipherMode.ECB;
		_aes.Padding = PaddingMode.None;
		_aes.Key = key;
		_ecb = _aes.CreateEncryptor();
	}

	public void Transform(Span<byte> data, ulong nonce)
	{
		if (data.Length != 0)
		{
			int num = data.Length + 15 >> 4;
			int num2 = num * 16;
			if (_counter.Length < num2)
			{
				_counter = new byte[num2];
				_keystream = new byte[num2];
			}
			Span<byte> span = _counter.AsSpan(0, num2);
			for (int i = 0; i < num; i++)
			{
				BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(i * 16, 8), nonce);
				BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(i * 16 + 8, 8), (ulong)i);
			}
			if (_ecb.TransformBlock(_counter, 0, num2, _keystream, 0) != num2)
			{
				throw new CryptographicException("AES-CTR keystream 生成失败");
			}
			XorInPlace(data, _keystream.AsSpan(0, data.Length));
		}
	}

	private static void XorInPlace(Span<byte> data, ReadOnlySpan<byte> key)
	{
		int i = 0;
		if (Vector.IsHardwareAccelerated && data.Length >= Vector<byte>.Count)
		{
			Span<Vector<byte>> span = MemoryMarshal.Cast<byte, Vector<byte>>(data);
			ReadOnlySpan<Vector<byte>> readOnlySpan = MemoryMarshal.Cast<byte, Vector<byte>>(key);
			int num = Math.Min(span.Length, readOnlySpan.Length);
			for (int j = 0; j < num; j++)
			{
				span[j] ^= readOnlySpan[j];
			}
			i = num * Vector<byte>.Count;
		}
		for (; i < data.Length; i++)
		{
			data[i] ^= key[i];
		}
	}

	public void Dispose()
	{
		_ecb.Dispose();
		_aes.Dispose();
	}
}
