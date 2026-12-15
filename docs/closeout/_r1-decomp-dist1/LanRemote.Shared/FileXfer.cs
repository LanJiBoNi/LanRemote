using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace LanRemote.Shared;

public static class FileXfer
{
	public const int ChunkSize = 262144;

	public static FileOp PeekOp(ReadOnlySpan<byte> payload)
	{
		if (payload.Length != 0)
		{
			return (FileOp)payload[0];
		}
		return (FileOp)0;
	}

	public static byte[] ListRequest(string path)
	{
		SpanWriter spanWriter = new SpanWriter(64);
		spanWriter.U8(1);
		spanWriter.Str(path ?? string.Empty);
		return spanWriter.ToArray();
	}

	public static (string Path, List<FileEntry> Entries) ParseListResult(ReadOnlySpan<byte> payload)
	{
		SpanReader spanReader = new SpanReader(payload);
		spanReader.U8();
		string item = spanReader.Str();
		int num = spanReader.U16();
		List<FileEntry> list = new List<FileEntry>(num);
		for (int i = 0; i < num; i++)
		{
			string name = spanReader.Str();
			long size = spanReader.I64();
			bool isDirectory = spanReader.U8() != 0;
			list.Add(new FileEntry
			{
				Name = name,
				Size = size,
				IsDirectory = isDirectory
			});
		}
		return (Path: item, Entries: list);
	}

	public static byte[] ListResult(string path, IEnumerable<FileEntry> entries)
	{
		SpanWriter spanWriter = new SpanWriter();
		spanWriter.U8(2);
		spanWriter.Str(path ?? string.Empty);
		List<FileEntry> list = entries.ToList();
		spanWriter.U16((ushort)Math.Min(list.Count, 65535));
		foreach (FileEntry item in list.Take(65535))
		{
			spanWriter.Str(item.Name);
			spanWriter.I64(item.Size);
			spanWriter.U8(item.IsDirectory ? ((byte)1) : ((byte)0));
		}
		return spanWriter.ToArray();
	}

	public static string ParseListRequest(ReadOnlySpan<byte> payload)
	{
		SpanReader spanReader = new SpanReader(payload);
		spanReader.U8();
		return spanReader.Str();
	}

	public static byte[] Offer(ushort id, FileDirection direction, string name, long size)
	{
		return new FileOfferMessage
		{
			Id = id,
			Direction = direction,
			Name = name,
			Size = size
		}.Serialize();
	}

	public static FileOfferMessage ParseOffer(ReadOnlySpan<byte> payload)
	{
		SpanReader spanReader = new SpanReader(payload);
		spanReader.U8();
		return new FileOfferMessage
		{
			Id = spanReader.U16(),
			Direction = (FileDirection)spanReader.U8(),
			Name = spanReader.Str(),
			Size = spanReader.I64()
		};
	}

	public static byte[] Accept(ushort id)
	{
		SpanWriter spanWriter = new SpanWriter(4);
		spanWriter.U8(4);
		spanWriter.U16(id);
		return spanWriter.ToArray();
	}

	public static byte[] Reject(ushort id, string reason)
	{
		SpanWriter spanWriter = new SpanWriter(64);
		spanWriter.U8(5);
		spanWriter.U16(id);
		spanWriter.Str(reason);
		return spanWriter.ToArray();
	}

	public static byte[] Chunk(ushort id, ReadOnlySpan<byte> data)
	{
		SpanWriter spanWriter = new SpanWriter(data.Length + 8);
		spanWriter.U8(6);
		spanWriter.U16(id);
		spanWriter.Blob(data);
		return spanWriter.ToArray();
	}

	public static ushort ParseId(ReadOnlySpan<byte> payload)
	{
		SpanReader spanReader = new SpanReader(payload);
		spanReader.U8();
		return spanReader.U16();
	}

	public static ReadOnlySpan<byte> ParseChunkData(ReadOnlySpan<byte> payload)
	{
		SpanReader spanReader = new SpanReader(payload);
		spanReader.U8();
		spanReader.U16();
		return spanReader.Blob();
	}

	public static string ParseRejectReason(ReadOnlySpan<byte> payload)
	{
		SpanReader spanReader = new SpanReader(payload);
		spanReader.U8();
		spanReader.U16();
		return spanReader.Str();
	}

	public static byte[] Done(ushort id, bool ok, string message)
	{
		SpanWriter spanWriter = new SpanWriter(64);
		spanWriter.U8(7);
		spanWriter.U16(id);
		spanWriter.U8(ok ? ((byte)1) : ((byte)0));
		spanWriter.Str(message ?? string.Empty);
		return spanWriter.ToArray();
	}

	public static (bool Ok, string Message) ParseDone(ReadOnlySpan<byte> payload)
	{
		SpanReader spanReader = new SpanReader(payload);
		spanReader.U8();
		spanReader.U16();
		return (Ok: spanReader.U8() != 0, Message: spanReader.Str());
	}

	public static byte[] Cancel(ushort id)
	{
		SpanWriter spanWriter = new SpanWriter(4);
		spanWriter.U8(8);
		spanWriter.U16(id);
		return spanWriter.ToArray();
	}

	public static string SafeFileName(string name)
	{
		string text = Path.GetFileName(name.Replace('\\', '/'));
		char[] invalidFileNameChars = Path.GetInvalidFileNameChars();
		foreach (char oldChar in invalidFileNameChars)
		{
			text = text.Replace(oldChar, '_');
		}
		if (((text != null && text.Length == 0) || text == "." || text == "..") ? true : false)
		{
			text = "unnamed";
		}
		return text;
	}

	public static string FormatSize(long bytes)
	{
		string[] array = new string[5] { "B", "KB", "MB", "GB", "TB" };
		double num = bytes;
		int num2 = 0;
		while (num >= 1024.0 && num2 < array.Length - 1)
		{
			num /= 1024.0;
			num2++;
		}
		if (num2 == 0)
		{
			return $"{bytes} {array[0]}";
		}
		return $"{num:0.##} {array[num2]}";
	}

	public static int Utf8Length(string text)
	{
		return Encoding.UTF8.GetByteCount(text);
	}
}
