using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LanRemote.Shared;

namespace LanRemote.Agent.Net;

public sealed class FileServe
{
	private sealed class Incoming
	{
		public required FileStream Stream;

		public required string Path;

		public required long Expected;

		public long Received;
	}

	private readonly Func<FramedConnection?> _connection;

	private readonly string _receiveDir;

	private readonly Dictionary<ushort, Incoming> _incoming = new Dictionary<ushort, Incoming>();

	private readonly HashSet<ushort> _sending = new HashSet<ushort>();

	private readonly object _gate = new object();

	private long _bytesIn;

	private long _bytesOut;

	public long BytesReceived => Interlocked.Read(ref _bytesIn);

	public FileServe(Func<FramedConnection?> connection, string receiveDir)
	{
		_connection = connection;
		_receiveDir = receiveDir;
	}

	public void Handle(ReadOnlySpan<byte> payload)
	{
		if (payload.Length == 0)
		{
			return;
		}
		try
		{
			switch (FileXfer.PeekOp(payload))
			{
			case FileOp.ListRequest:
				ReplyList(FileXfer.ParseListRequest(payload));
				break;
			case FileOp.Offer:
				HandleOffer(FileXfer.ParseOffer(payload));
				break;
			case FileOp.Chunk:
				HandleChunk(payload);
				break;
			case FileOp.Done:
				HandleDone(payload);
				break;
			case FileOp.Cancel:
				HandleCancel(FileXfer.ParseId(payload));
				break;
			case FileOp.ListResult:
			case FileOp.Accept:
			case FileOp.Reject:
				break;
			}
		}
		catch (Exception ex)
		{
			Log.Warn("文件传输处理失败：" + ex.Message);
		}
	}

	private void ReplyList(string path)
	{
		List<FileEntry> list = new List<FileEntry>();
		if (string.IsNullOrWhiteSpace(path))
		{
			DriveInfo[] drives = DriveInfo.GetDrives();
			foreach (DriveInfo driveInfo in drives)
			{
				if (driveInfo.IsReady)
				{
					list.Add(new FileEntry
					{
						Name = driveInfo.Name,
						Size = 0L,
						IsDirectory = true
					});
				}
			}
			list.Add(new FileEntry
			{
				Name = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
				Size = 0L,
				IsDirectory = true
			});
			_connection()?.TryWrite(MessageType.FileXfer, FileXfer.ListResult(string.Empty, list));
			return;
		}
		if (!Directory.Exists(path))
		{
			_connection()?.TryWrite(MessageType.FileXfer, FileXfer.ListResult(path, Array.Empty<FileEntry>()));
			return;
		}
		DirectoryInfo directoryInfo = new DirectoryInfo(path);
		foreach (DirectoryInfo item in from d in directoryInfo.EnumerateDirectories()
			orderby d.Name
			select d)
		{
			list.Add(new FileEntry
			{
				Name = item.Name,
				Size = 0L,
				IsDirectory = true
			});
		}
		foreach (FileInfo item2 in from f in directoryInfo.EnumerateFiles()
			orderby f.Name
			select f)
		{
			long size;
			try
			{
				size = item2.Length;
			}
			catch
			{
				size = 0L;
			}
			list.Add(new FileEntry
			{
				Name = item2.Name,
				Size = size,
				IsDirectory = false
			});
		}
		_connection()?.TryWrite(MessageType.FileXfer, FileXfer.ListResult(path, list));
	}

	private void HandleOffer(FileOfferMessage offer)
	{
		FileOfferMessage offer2 = offer;
		FramedConnection framedConnection = _connection();
		if (framedConnection == null)
		{
			return;
		}
		if (offer2.Direction == FileDirection.Download)
		{
			string full = offer2.Name;
			if (!File.Exists(full))
			{
				framedConnection.TryWrite(MessageType.FileXfer, FileXfer.Reject(offer2.Id, "文件不存在：" + full));
				return;
			}
			FileInfo info = new FileInfo(full);
			lock (_gate)
			{
				_sending.Add(offer2.Id);
			}
			framedConnection.TryWrite(MessageType.FileXfer, FileXfer.Offer(offer2.Id, FileDirection.Download, info.Name, info.Length));
			Task.Run(delegate
			{
				SendFile(offer2.Id, full, info.Length);
			});
			return;
		}
		try
		{
			Directory.CreateDirectory(_receiveDir);
			string text = FileXfer.SafeFileName(offer2.Name);
			string text2 = Path.Combine(_receiveDir, text);
			if (File.Exists(text2))
			{
				string fileNameWithoutExtension = Path.GetFileNameWithoutExtension(text);
				string extension = Path.GetExtension(text);
				for (int i = 1; i < 1000; i++)
				{
					if (!File.Exists(text2))
					{
						break;
					}
					text2 = Path.Combine(_receiveDir, $"{fileNameWithoutExtension} ({i}){extension}");
				}
			}
			FileStream stream = new FileStream(text2, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 65536);
			lock (_gate)
			{
				_incoming[offer2.Id] = new Incoming
				{
					Stream = stream,
					Path = text2,
					Expected = offer2.Size
				};
			}
			Log.Info($"开始接收文件：{text}（{FileXfer.FormatSize(offer2.Size)}）→ {text2}");
			framedConnection.TryWrite(MessageType.FileXfer, FileXfer.Accept(offer2.Id));
		}
		catch (Exception ex)
		{
			framedConnection.TryWrite(MessageType.FileXfer, FileXfer.Reject(offer2.Id, ex.Message));
		}
	}

	private void HandleChunk(ReadOnlySpan<byte> payload)
	{
		ushort key = FileXfer.ParseId(payload);
		Incoming value;
		lock (_gate)
		{
			_incoming.TryGetValue(key, out value);
		}
		if (value != null)
		{
			ReadOnlySpan<byte> buffer = FileXfer.ParseChunkData(payload);
			value.Stream.Write(buffer);
			value.Received += buffer.Length;
			Interlocked.Add(ref _bytesIn, buffer.Length);
		}
	}

	private void HandleDone(ReadOnlySpan<byte> payload)
	{
		ushort num = FileXfer.ParseId(payload);
		Incoming value;
		lock (_gate)
		{
			_incoming.Remove(num, out value);
		}
		if (value == null)
		{
			return;
		}
		bool flag;
		string text;
		try
		{
			value.Stream.Flush(flushToDisk: true);
			long length = value.Stream.Length;
			value.Stream.Dispose();
			flag = length == value.Expected || value.Expected <= 0;
			text = (flag ? $"已保存到 {value.Path}（{FileXfer.FormatSize(length)}）" : $"长度不符：期望 {value.Expected}，实际 {length}");
		}
		catch (Exception ex)
		{
			flag = false;
			text = ex.Message;
			try
			{
				value.Stream.Dispose();
			}
			catch
			{
			}
		}
		if (flag)
		{
			Log.Ok(text + " → " + value.Path);
		}
		else
		{
			Log.Warn(text);
		}
		_connection()?.TryWrite(MessageType.FileXfer, FileXfer.Done(num, flag, text));
	}

	private void HandleCancel(ushort id)
	{
		Incoming value = null;
		lock (_gate)
		{
			_incoming.Remove(id, out value);
			_sending.Remove(id);
		}
		if (value != null)
		{
			try
			{
				value.Stream.Dispose();
			}
			catch
			{
			}
			try
			{
				File.Delete(value.Path);
			}
			catch
			{
			}
			Log.Info("上传已取消：" + value.Path);
		}
	}

	private void SendFile(ushort id, string path, long length)
	{
		FramedConnection framedConnection = _connection();
		if (framedConnection == null)
		{
			return;
		}
		byte[] array = new byte[262144];
		long num = 0L;
		try
		{
			using FileStream fileStream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
			while (num < length)
			{
				lock (_gate)
				{
					if (!_sending.Contains(id))
					{
						return;
					}
				}
				int num2 = fileStream.Read(array, 0, array.Length);
				if (num2 <= 0)
				{
					break;
				}
				if (!framedConnection.TryWrite(MessageType.FileXfer, FileXfer.Chunk(id, array.AsSpan(0, num2))))
				{
					return;
				}
				num += num2;
				Interlocked.Add(ref _bytesOut, num2);
			}
			framedConnection.TryWrite(MessageType.FileXfer, FileXfer.Done(id, num == length, Path.GetFileName(path) + " 已发送（" + FileXfer.FormatSize(num) + "）"));
			Log.Ok($"已发送文件：{Path.GetFileName(path)}（{FileXfer.FormatSize(num)}）");
		}
		catch (Exception ex)
		{
			framedConnection.TryWrite(MessageType.FileXfer, FileXfer.Done(id, ok: false, ex.Message));
			Log.Warn("发送文件失败：" + ex.Message);
		}
		finally
		{
			lock (_gate)
			{
				_sending.Remove(id);
			}
		}
	}

	public void CloseAll()
	{
		lock (_gate)
		{
			foreach (Incoming value in _incoming.Values)
			{
				try
				{
					value.Stream.Dispose();
				}
				catch
				{
				}
				try
				{
					File.Delete(value.Path);
				}
				catch
				{
				}
			}
			_incoming.Clear();
			_sending.Clear();
		}
	}

	public static string ToWirePath(string path)
	{
		return System.Text.Encoding.UTF8.GetString(System.Text.Encoding.UTF8.GetBytes(path));
	}
}
