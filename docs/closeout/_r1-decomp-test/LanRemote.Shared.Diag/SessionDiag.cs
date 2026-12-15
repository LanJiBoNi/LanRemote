using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace LanRemote.Shared.Diag;

public sealed class SessionDiag : IDisposable
{
	public const int KeepFiles = 10;

	private readonly object _gate = new object();

	private readonly List<string> _failTiers = new List<string>();

	private StreamWriter? _writer;

	private bool _disposed;

	private static readonly object StaticGate = new object();

	private static SessionDiag? _current;

	public static SessionDiag? Current
	{
		get
		{
			lock (StaticGate)
			{
				return _current;
			}
		}
		set
		{
			lock (StaticGate)
			{
				if (_current != value)
				{
					SessionDiag current = _current;
					_current = value;
					if (current != null && current != value)
					{
						current.Dispose();
					}
				}
			}
		}
	}

	public string? Path { get; private set; }

	public int TearRebuilds { get; private set; }

	private SessionDiag(string path)
	{
		Path = path;
	}

	public static SessionDiag? Open(string role, string? root = null)
	{
		try
		{
			string obj = (string.IsNullOrWhiteSpace(root) ? System.IO.Path.Combine(AppContext.BaseDirectory, "diag") : root);
			Directory.CreateDirectory(obj);
			Rotate(obj);
			string path = $"{DateTime.Now:yyyyMMdd-HHmmss}-session.log";
			string path2 = System.IO.Path.Combine(obj, path);
			StreamWriter writer = new StreamWriter(new FileStream(path2, FileMode.Create, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
			{
				AutoFlush = true
			};
			SessionDiag sessionDiag = new SessionDiag(path2);
			sessionDiag._writer = writer;
			sessionDiag.Cut($"会话诊断开始：role={role} pid={Environment.ProcessId} 起始={DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} 机器={Environment.MachineName} 系统={Environment.OSVersion}");
			return sessionDiag;
		}
		catch
		{
			return null;
		}
	}

	public void Cut(string text)
	{
		Write("●", text);
	}

	public void Note(string text)
	{
		Write("·", text);
	}

	public void Sample(string text)
	{
		Write("  ", text);
	}

	public void FailTier(string what)
	{
		lock (_gate)
		{
			if (!_failTiers.Contains(what))
			{
				_failTiers.Add(what);
			}
		}
		Write("✗", what);
	}

	public void Tear(string why)
	{
		lock (_gate)
		{
			TearRebuilds++;
		}
		Write("!", "撕裂/重建：" + why);
	}

	public void Summarize(double avgFps, string extra = "")
	{
		string value = "无";
		lock (_gate)
		{
			if (_failTiers.Count > 0)
			{
				value = string.Join(" / ", _failTiers);
			}
		}
		Cut($"本次会话结论：撕裂/重建={TearRebuilds} 次；失败档位={value}；平均有效 fps={avgFps:F1}" + (string.IsNullOrWhiteSpace(extra) ? string.Empty : ("；" + extra)));
	}

	public static string? CopyFileShared(string src, string dest)
	{
		try
		{
			using (FileStream fileStream = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
			{
				using FileStream destination = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None);
				fileStream.CopyTo(destination);
			}
			return dest;
		}
		catch (Exception ex)
		{
			LogDiag($"[诊断] 拷贝 {System.IO.Path.GetFileName(src)} 失败：{ex.GetType().Name} {ex.Message}");
			return null;
		}
	}

	public static string? ReadTextShared(string src)
	{
		try
		{
			using FileStream stream = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
			using StreamReader streamReader = new StreamReader(stream, Encoding.UTF8);
			return streamReader.ReadToEnd();
		}
		catch (Exception ex)
		{
			LogDiag($"[诊断] 读取 {System.IO.Path.GetFileName(src)} 失败：{ex.GetType().Name} {ex.Message}");
			return null;
		}
	}

	private static void LogDiag(string text)
	{
		try
		{
			Console.WriteLine(text);
		}
		catch
		{
		}
	}

	public void Dispose()
	{
		lock (_gate)
		{
			if (!_disposed)
			{
				_disposed = true;
				try
				{
					_writer?.Flush();
					_writer?.Dispose();
				}
				catch
				{
				}
				_writer = null;
			}
		}
	}

	private void Write(string mark, string text)
	{
		lock (_gate)
		{
			if (_disposed || _writer == null)
			{
				return;
			}
			try
			{
				_writer.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {mark} {text}");
			}
			catch
			{
			}
		}
	}

	private static void Rotate(string dir)
	{
		try
		{
			FileInfo[] files = new DirectoryInfo(dir).GetFiles("*-session.log");
			if (files.Length < 10)
			{
				return;
			}
			Array.Sort(files, (FileInfo a, FileInfo b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
			int num = files.Length - 10 + 1;
			for (int i = 0; i < num && i < files.Length; i++)
			{
				try
				{
					files[i].Delete();
				}
				catch
				{
				}
			}
		}
		catch
		{
		}
	}
}
