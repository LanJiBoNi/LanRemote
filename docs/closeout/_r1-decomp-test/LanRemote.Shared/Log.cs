using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Threading;

namespace LanRemote.Shared;

public static class Log
{
	private static readonly object Gate = new object();

	private static StreamWriter? _file;

	private static string _prefix = "LanRemote";

	private static readonly BlockingCollection<string> Queue = new BlockingCollection<string>(new ConcurrentQueue<string>(), 20000);

	private static Thread? _writer;

	private static long _dropped;

	public static bool Verbose { get; set; }

	public static void Init(string? filePath, string prefix)
	{
		_prefix = prefix ?? "LanRemote";
		if (string.IsNullOrWhiteSpace(filePath))
		{
			return;
		}
		try
		{
			string directoryName = Path.GetDirectoryName(filePath);
			if (!string.IsNullOrEmpty(directoryName))
			{
				Directory.CreateDirectory(directoryName);
			}
			_file = new StreamWriter(new FileStream(filePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite), Encoding.UTF8)
			{
				AutoFlush = true
			};
		}
		catch
		{
			_file = null;
		}
		if (_file != null && _writer == null)
		{
			_writer = new Thread(WriterLoop)
			{
				IsBackground = true,
				Name = "log-writer"
			};
			_writer.Start();
		}
	}

	private static void WriterLoop()
	{
		foreach (string item in Queue.GetConsumingEnumerable())
		{
			try
			{
				_file?.WriteLine(item);
				long num = Interlocked.Exchange(ref _dropped, 0L);
				if (num > 0 && _file != null)
				{
					_file.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [WRN] 日志队列曾满，丢弃 {num} 行");
				}
			}
			catch
			{
			}
		}
	}

	public static void Debug(string message)
	{
		if (Verbose)
		{
			Write("DBG", message, ConsoleColor.DarkGray);
		}
	}

	public static void Info(string message)
	{
		Write("INF", message, ConsoleColor.Gray);
	}

	public static void Ok(string message)
	{
		Write("OK ", message, ConsoleColor.Green);
	}

	public static void Warn(string message)
	{
		Write("WRN", message, ConsoleColor.Yellow);
	}

	public static void Error(string message)
	{
		Write("ERR", message, ConsoleColor.Red);
	}

	private static void Write(string level, string message, ConsoleColor color)
	{
		string value = $"{DateTime.Now:HH:mm:ss.fff} [{level}] {message}";
		if (Monitor.TryEnter(Gate, 500))
		{
			try
			{
				ConsoleColor foregroundColor = Console.ForegroundColor;
				Console.ForegroundColor = color;
				Console.WriteLine(value);
				Console.ForegroundColor = foregroundColor;
			}
			catch
			{
			}
			finally
			{
				Monitor.Exit(Gate);
			}
		}
		try
		{
			string item = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}";
			if (!Queue.TryAdd(item))
			{
				Interlocked.Increment(ref _dropped);
			}
		}
		catch
		{
		}
	}
}
