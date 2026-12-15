using System;
using System.Security.Cryptography;
using System.Text;

namespace LanRemote.Shared;

public static class Auth
{
	public static byte[] DeriveKey(string token, ReadOnlySpan<byte> salt)
	{
		return Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(Normalize(token)), salt, 20000, HashAlgorithmName.SHA256, 32);
	}

	public static string Normalize(string token)
	{
		if (string.IsNullOrEmpty(token))
		{
			return string.Empty;
		}
		char[] array = new char[token.Length];
		int length = 0;
		foreach (char c in token)
		{
			if (c != '-' && c != ' ' && c != '_' && c != '\t' && c != '\r' && c != '\n')
			{
				array[length++] = char.ToUpperInvariant(c);
			}
		}
		return new string(array, 0, length);
	}

	public static byte[] ComputeResponse(byte[] sessionKey, ReadOnlySpan<byte> nonce)
	{
		return HMACSHA256.HashData(sessionKey, nonce);
	}

	public static bool FixedEquals(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
	{
		if (a.Length == b.Length)
		{
			return CryptographicOperations.FixedTimeEquals(a, b);
		}
		return false;
	}

	public static string GenerateCode(int length = 8)
	{
		Span<byte> data = stackalloc byte[length];
		RandomNumberGenerator.Fill(data);
		char[] array = new char[length];
		for (int i = 0; i < length; i++)
		{
			array[i] = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"[data[i] % "ABCDEFGHJKLMNPQRSTUVWXYZ23456789".Length];
		}
		return new string(array);
	}
}
