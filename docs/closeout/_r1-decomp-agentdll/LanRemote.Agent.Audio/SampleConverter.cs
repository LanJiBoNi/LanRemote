using System;

namespace LanRemote.Agent.Audio;

internal static class SampleConverter
{
	public static int To16Bit(ReadOnlySpan<byte> raw, int channels, int bitsPerSample, bool isFloat, Span<short> dst)
	{
		if (channels <= 0)
		{
			channels = 1;
		}
		int num = bitsPerSample / 8;
		if ((num != 2 && num != 4) || 1 == 0)
		{
			return 0;
		}
		int num2 = raw.Length / (channels * num);
		int num3 = 0;
		for (int i = 0; i < num2; i++)
		{
			if (num3 + channels > dst.Length)
			{
				break;
			}
			for (int j = 0; j < channels; j++)
			{
				int start = (i * channels + j) * num;
				int index = num3++;
				short num4 = num switch
				{
					2 => BitConverter.ToInt16(raw.Slice(start, 2)), 
					4 => (!isFloat) ? ((short)(BitConverter.ToInt32(raw.Slice(start, 4)) >> 16)) : FloatToShort(BitConverter.ToSingle(raw.Slice(start, 4))), 
					_ => 0, 
				};
				dst[index] = num4;
			}
		}
		return num3;
	}

	private static short FloatToShort(float f)
	{
		if (f > 1f)
		{
			f = 1f;
		}
		if (f < -1f)
		{
			f = -1f;
		}
		return (short)Math.Round(f * 32767f);
	}
}
