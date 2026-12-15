using System;

namespace LanRemote.Shared.Audio;

public sealed class PcmResampler
{
	private readonly int _inRate;

	private readonly int _inChannels;

	private readonly int _outRate;

	private readonly double _ratio;

	private double _pos;

	public int InRate => _inRate;

	public int OutRate => _outRate;

	public PcmResampler(int inRate, int inChannels, int outRate = 48000)
	{
		_inRate = Math.Max(1, inRate);
		_inChannels = ((inChannels < 1) ? 1 : inChannels);
		_outRate = Math.Max(1, outRate);
		_ratio = (double)_inRate / (double)_outRate;
	}

	public int Process(ReadOnlySpan<short> input, Span<short> output)
	{
		int num = input.Length / _inChannels;
		int num2 = 0;
		while (num2 + 1 < output.Length)
		{
			int num3 = (int)Math.Floor(_pos);
			if (num3 >= num)
			{
				break;
			}
			double num4 = _pos - (double)num3;
			GetFrame(input, num3, out var l, out var r);
			float l2;
			float r2;
			if (num3 + 1 < num)
			{
				GetFrame(input, num3 + 1, out l2, out r2);
			}
			else
			{
				l2 = l;
				r2 = r;
			}
			float v = (float)((double)l + num4 * (double)(l2 - l));
			float v2 = (float)((double)r + num4 * (double)(r2 - r));
			output[num2++] = ClampShort(v);
			output[num2++] = ClampShort(v2);
			_pos += _ratio;
		}
		if (num > 0)
		{
			_pos -= num;
			if (_pos < 0.0)
			{
				_pos = 0.0;
			}
		}
		return num2;
	}

	private void GetFrame(ReadOnlySpan<short> input, int index, out float l, out float r)
	{
		if (_inChannels == 1)
		{
			short num = input[index];
			l = num;
			r = num;
		}
		else
		{
			l = input[index * 2];
			r = ((_inChannels == 2) ? input[index * 2 + 1] : input[index * 2]);
		}
	}

	private static short ClampShort(float v)
	{
		if (v > 32767f)
		{
			return short.MaxValue;
		}
		if (v < -32768f)
		{
			return short.MinValue;
		}
		return (short)Math.Round(v);
	}
}
