using System;

namespace LanRemote.Shared;

public sealed class PerfRing
{
	public readonly record struct Stat(int Count, long P50, long P95, long P99, long Max)
	{
		public string Text
		{
			get
			{
				if (Count != 0)
				{
					return $"{P50}/{P95}/{P99}/{Max}";
				}
				return "N/A";
			}
		}

		public string TextMs
		{
			get
			{
				if (Count != 0)
				{
					return $"{(double)P50 / 1000.0:F1}/{(double)P95 / 1000.0:F1}/{(double)P99 / 1000.0:F1}/{(double)Max / 1000.0:F1}";
				}
				return "N/A";
			}
		}
	}

	private readonly long[] _buf;

	private readonly object _lock = new object();

	private int _count;

	private int _next;

	private long _max;

	public int Count
	{
		get
		{
			lock (_lock)
			{
				return _count;
			}
		}
	}

	public PerfRing(int capacity = 256)
	{
		_buf = new long[Math.Max(2, capacity)];
	}

	public void Add(long value)
	{
		lock (_lock)
		{
			_buf[_next] = value;
			_next = (_next + 1) % _buf.Length;
			if (_count < _buf.Length)
			{
				_count++;
			}
			if (value > _max)
			{
				_max = value;
			}
		}
	}

	public void Clear()
	{
		lock (_lock)
		{
			_count = 0;
			_next = 0;
			_max = 0L;
		}
	}

	public Stat TakeWindow()
	{
		int count;
		long max;
		long[] array;
		lock (_lock)
		{
			count = _count;
			max = _max;
			if (count == 0)
			{
				array = Array.Empty<long>();
			}
			else
			{
				array = new long[count];
				for (int i = 0; i < count; i++)
				{
					int num = (_next - count + i) % _buf.Length;
					if (num < 0)
					{
						num += _buf.Length;
					}
					array[i] = _buf[num];
				}
			}
			_count = 0;
			_next = 0;
			_max = 0L;
		}
		if (count == 0)
		{
			return new Stat(0, 0L, 0L, 0L, 0L);
		}
		Array.Sort(array);
		return new Stat(count, Percentile(array, 50), Percentile(array, 95), Percentile(array, 99), max);
	}

	private static long Percentile(long[] sorted, int percent)
	{
		if (sorted.Length == 0)
		{
			return 0L;
		}
		int num = (int)Math.Ceiling((double)sorted.Length * ((double)percent / 100.0)) - 1;
		if (num < 0)
		{
			num = 0;
		}
		if (num >= sorted.Length)
		{
			num = sorted.Length - 1;
		}
		return sorted[num];
	}
}
