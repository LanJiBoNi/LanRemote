using System;
using System.Buffers;
using LanRemote.Shared;

namespace LanRemote.Agent.Encoding;

internal sealed class AnnexBSplitter
{
	private byte[] _pending = new byte[131072];

	private int _pendingLength;

	private byte[] _accessUnit = new byte[524288];

	private int _accessUnitLength;

	private bool _hasSlice;

	private bool _keyframe;

	public bool Hevc { get; set; }

	public long ClockOffsetMs { get; set; }

	public bool ClockAligned { get; set; }

	public Func<(long OffsetMs, bool Aligned)>? Clock { get; set; }

	public void Reset()
	{
		_pendingLength = 0;
		_accessUnitLength = 0;
		_hasSlice = false;
		_keyframe = false;
	}

	public void Feed(ReadOnlySpan<byte> data, Action<byte[], int, bool> emit)
	{
		EnsurePending(_pendingLength + data.Length);
		data.CopyTo(_pending.AsSpan(_pendingLength));
		_pendingLength += data.Length;
		int num = FindStartCode(_pending, 0, _pendingLength);
		while (num >= 0)
		{
			int num2 = FindStartCode(_pending, num + 3, _pendingLength);
			if (num2 < 0)
			{
				break;
			}
			HandleNal(_pending.AsSpan(num + 3, num2 - num - 3), emit);
			num = num2;
		}
		if (num > 0)
		{
			int num3 = _pendingLength - num;
			Buffer.BlockCopy(_pending, num, _pending, 0, num3);
			_pendingLength = num3;
		}
		else if (num < 0)
		{
			int num4 = Math.Min(_pendingLength, 3);
			Buffer.BlockCopy(_pending, _pendingLength - num4, _pending, 0, num4);
			_pendingLength = num4;
		}
	}

	private void HandleNal(ReadOnlySpan<byte> nal, Action<byte[], int, bool> emit)
	{
		int num = nal.Length;
		while (num > 0 && nal[num - 1] == 0)
		{
			num--;
		}
		if (num <= 0)
		{
			return;
		}
		int num2 = (Hevc ? ((nal[0] >> 1) & 0x3F) : (nal[0] & 0x1F));
		bool flag;
		if (Hevc)
		{
			flag = num2 <= 31;
		}
		else
		{
			bool flag2 = (((uint)(num2 - 1) <= 1u || num2 == 5) ? true : false);
			flag = flag2;
		}
		bool flag3 = flag;
		bool flag4 = false;
		if (Hevc)
		{
			flag = num2 == 35;
			if (!flag)
			{
				bool flag2 = (uint)(num2 - 32) <= 2u;
				flag = flag2 && _hasSlice;
			}
			if (flag)
			{
				flag4 = true;
			}
			else if (flag3 && num > 2 && (nal[2] & 0x80u) != 0 && _hasSlice)
			{
				flag4 = true;
			}
		}
		else if (num2 == 9)
		{
			flag4 = true;
		}
		else if (num2 == 7 && _hasSlice)
		{
			flag4 = true;
		}
		else if (flag3 && num > 1 && (nal[1] & 0x80u) != 0 && _hasSlice)
		{
			flag4 = true;
		}
		if (flag4 && _accessUnitLength > 0)
		{
			Emit(emit);
		}
		EnsureAccessUnit(_accessUnitLength + num + 4);
		_accessUnit[_accessUnitLength++] = 0;
		_accessUnit[_accessUnitLength++] = 0;
		_accessUnit[_accessUnitLength++] = 0;
		_accessUnit[_accessUnitLength++] = 1;
		nal.Slice(0, num).CopyTo(_accessUnit.AsSpan(_accessUnitLength));
		_accessUnitLength += num;
		bool num3;
		if (!Hevc)
		{
			num3 = num2 == 5;
		}
		else
		{
			if (num2 < 16)
			{
				goto IL_01fb;
			}
			num3 = num2 <= 23;
		}
		if (num3)
		{
			_keyframe = true;
		}
		goto IL_01fb;
		IL_01fb:
		if (flag3)
		{
			_hasSlice = true;
		}
	}

	private void Emit(Action<byte[], int, bool> emit)
	{
		if (_accessUnitLength == 0)
		{
			return;
		}
		if (!_hasSlice)
		{
			_accessUnitLength = 0;
			_keyframe = false;
			return;
		}
		int num = 6 + _accessUnitLength;
		byte[] array = ArrayPool<byte>.Shared.Rent(num);
		try
		{
			long num2 = ClockOffsetMs;
			bool flag = ClockAligned;
			if (Clock != null)
			{
				(num2, flag) = Clock();
			}
			uint ptsMs = (uint)(flag ? (Environment.TickCount64 + num2) : 0u);
			VideoPayload.WriteH264Header(array, _keyframe, ptsMs);
			_accessUnit.AsSpan(0, _accessUnitLength).CopyTo(array.AsSpan(6));
			emit(array, num, _keyframe);
		}
		catch
		{
			ArrayPool<byte>.Shared.Return(array);
			throw;
		}
		_accessUnitLength = 0;
		_hasSlice = false;
		_keyframe = false;
	}

	private void EnsurePending(int size)
	{
		if (_pending.Length < size)
		{
			int num;
			for (num = _pending.Length; num < size; num *= 2)
			{
			}
			Array.Resize(ref _pending, num);
		}
	}

	private void EnsureAccessUnit(int size)
	{
		if (_accessUnit.Length < size)
		{
			int num;
			for (num = _accessUnit.Length; num < size; num *= 2)
			{
			}
			Array.Resize(ref _accessUnit, num);
		}
	}

	private static int FindStartCode(byte[] buffer, int from, int end)
	{
		for (int i = from; i + 2 < end; i++)
		{
			if (buffer[i] == 0 && buffer[i + 1] == 0 && buffer[i + 2] == 1)
			{
				return i;
			}
		}
		return -1;
	}
}
