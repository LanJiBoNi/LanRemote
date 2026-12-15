using System;
using System.Collections.Generic;
using System.Threading;

namespace LanRemote.Shared.Audio;

public sealed class JitterBuffer
{
	private readonly Queue<AudioFrame> _queue = new Queue<AudioFrame>();

	private readonly object _lock = new object();

	private readonly int _maxFrames;

	private long _droppedOldest;

	public int Count
	{
		get
		{
			lock (_lock)
			{
				return _queue.Count;
			}
		}
	}

	public int BufferedMs => Count * 20;

	public JitterBuffer(int maxFrames = 8)
	{
		_maxFrames = Math.Max(1, maxFrames);
	}

	public long TakeDroppedOldest()
	{
		return Interlocked.Exchange(ref _droppedOldest, 0L);
	}

	public void Enqueue(AudioFrame frame)
	{
		lock (_lock)
		{
			while (_queue.Count >= _maxFrames)
			{
				_queue.Dequeue();
				Interlocked.Increment(ref _droppedOldest);
			}
			_queue.Enqueue(frame);
		}
	}

	public bool TryDequeue(out AudioFrame frame)
	{
		lock (_lock)
		{
			if (_queue.Count == 0)
			{
				frame = null;
				return false;
			}
			frame = _queue.Dequeue();
			return true;
		}
	}

	public void Clear()
	{
		lock (_lock)
		{
			_queue.Clear();
		}
	}
}
