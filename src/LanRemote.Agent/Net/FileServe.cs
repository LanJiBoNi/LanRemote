using System.Text;
using LanRemote.Agent.Diag;
using LanRemote.Shared;

namespace LanRemote.Agent.Net;

/// <summary>
/// 被控端文件服务：目录浏览、接收上传、发送下载。
/// 传输在独立的 socket 写入路径上跑（FramedConnection 内部有写锁），不会阻塞视频与控制通道。
///
/// 分片仍在接收线程上直接落盘。2026-12-21 实测过"有界队列 + 独立写线程"版本并做了 3v3 A/B：
/// 上传 48 MB 期间输入回执 P95 旧版 31/31/32 ms、新版 63/31/78 ms，吞吐旧版 48.7–50.5 MB/s、新版 34.7–49.7 MB/s，
/// 视频帧率差异落在噪声内 —— 结论是**同步落盘不是上传期延迟的来源**，异步化没有可复现收益，
/// 故回退到同步写，不保留多一层队列与一次 256 KB 拷贝。原始数据见 artifacts/ab-old-xfer-*.log 与 opt19-xfer-*.log。
/// </summary>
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
    private readonly Dictionary<ushort, Incoming> _incoming = new();
    private readonly HashSet<ushort> _sending = new();
    private readonly object _gate = new();
    private long _bytesIn;
    private long _bytesOut;

    public FileServe(Func<FramedConnection?> connection, string receiveDir)
    {
        _connection = connection;
        _receiveDir = receiveDir;
    }

    public long BytesReceived => Interlocked.Read(ref _bytesIn);

    /// <summary>处理一条 FileXfer 消息（在接收线程上调用）。</summary>
    public void Handle(ReadOnlySpan<byte> payload)
    {
        if (payload.Length == 0) return;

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
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"文件传输处理失败：{ex.Message}");
        }
    }

    private void ReplyList(string path)
    {
        var entries = new List<FileEntry>();

        if (string.IsNullOrWhiteSpace(path))
        {
            // 根：盘符
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (!drive.IsReady) continue;
                entries.Add(new FileEntry
                {
                    Name = drive.Name,
                    Size = 0,
                    IsDirectory = true,
                });
            }

            entries.Add(new FileEntry
            {
                Name = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                Size = 0,
                IsDirectory = true,
            });

            _connection()?.TryWrite(MessageType.FileXfer, FileXfer.ListResult(string.Empty, entries));
            return;
        }

        if (!Directory.Exists(path))
        {
            _connection()?.TryWrite(MessageType.FileXfer, FileXfer.ListResult(path, Array.Empty<FileEntry>()));
            return;
        }

        var dir = new DirectoryInfo(path);
        foreach (var sub in dir.EnumerateDirectories().OrderBy(d => d.Name))
        {
            entries.Add(new FileEntry { Name = sub.Name, Size = 0, IsDirectory = true });
        }

        foreach (var file in dir.EnumerateFiles().OrderBy(f => f.Name))
        {
            long size;
            try { size = file.Length; } catch { size = 0; }
            entries.Add(new FileEntry { Name = file.Name, Size = size, IsDirectory = false });
        }

        _connection()?.TryWrite(MessageType.FileXfer, FileXfer.ListResult(path, entries));
    }

    private void HandleOffer(FileOfferMessage offer)
    {
        var conn = _connection();
        if (conn == null) return;

        if (offer.Direction == FileDirection.Download)
        {
            // 控制端要下载一个文件：绝对路径原样使用；相对名落到接收目录（与上传对称）。
            string full = ResolveDownloadPath(offer.Name, _receiveDir);
            if (!File.Exists(full))
            {
                conn.TryWrite(MessageType.FileXfer, FileXfer.Reject(offer.Id, $"文件不存在：{full}"));
                return;
            }

            var info = new FileInfo(full);
            lock (_gate) _sending.Add(offer.Id);
            conn.TryWrite(MessageType.FileXfer,
                FileXfer.Offer(offer.Id, FileDirection.Download, info.Name, info.Length));

            _ = Task.Run(() => SendFile(offer.Id, full, info.Length));
            return;
        }

        // 上传：落到接收目录
        try
        {
            Directory.CreateDirectory(_receiveDir);
            string name = FileXfer.SafeFileName(offer.Name);
            string target = Path.Combine(_receiveDir, name);

            // 诊断靶子固定名允许覆盖：启动器按白名单固定名拉起，更新版本必须能替换旧靶子；
            // 其余文件维持"重名加序号、绝不覆盖"口径。
            bool overwrite = IsDiagnosticTarget(name);
            if (!overwrite && File.Exists(target))
            {
                string stem = Path.GetFileNameWithoutExtension(name);
                string ext = Path.GetExtension(name);
                for (int i = 1; i < 1000 && File.Exists(target); i++)
                {
                    target = Path.Combine(_receiveDir, $"{stem} ({i}){ext}");
                }
            }

            var stream = new FileStream(target,
                overwrite ? FileMode.Create : FileMode.CreateNew,
                FileAccess.Write, FileShare.Read, 1 << 16);
            lock (_gate)
            {
                _incoming[offer.Id] = new Incoming
                {
                    Stream = stream,
                    Path = target,
                    Expected = offer.Size,
                };
            }

            Log.Info($"开始接收文件：{name}（{FileXfer.FormatSize(offer.Size)}）→ {target}");
            conn.TryWrite(MessageType.FileXfer, FileXfer.Accept(offer.Id));
        }
        catch (Exception ex)
        {
            conn.TryWrite(MessageType.FileXfer, FileXfer.Reject(offer.Id, ex.Message));
        }
    }

    private void HandleChunk(ReadOnlySpan<byte> payload)
    {
        ushort id = FileXfer.ParseId(payload);
        Incoming? incoming;
        lock (_gate) _incoming.TryGetValue(id, out incoming);
        if (incoming == null) return;

        var data = FileXfer.ParseChunkData(payload);
        if (data.Length == 0) return;

        incoming.Stream.Write(data);
        incoming.Received += data.Length;
        Interlocked.Add(ref _bytesIn, data.Length);
    }

    private void HandleDone(ReadOnlySpan<byte> payload)
    {
        ushort id = FileXfer.ParseId(payload);
        Incoming? incoming;
        lock (_gate)
        {
            if (_incoming.Remove(id, out incoming))
            {
                // 已在 lock 内取出
            }
        }

        if (incoming == null) return;

        bool ok;
        string message;
        try
        {
            incoming.Stream.Flush(true);
            long length = incoming.Stream.Length;
            incoming.Stream.Dispose();

            ok = length == incoming.Expected || incoming.Expected <= 0;
            // 回传真实落地路径：控制端要靠它做"更新被控端"这类后续动作，
            // 光给个文件名，改了 --receive-dir 就再也找不到了
            message = ok
                ? $"已保存到 {incoming.Path}（{FileXfer.FormatSize(length)}）"
                : $"长度不符：期望 {incoming.Expected}，实际 {length}";
        }
        catch (Exception ex)
        {
            ok = false;
            message = ex.Message;
            try { incoming.Stream.Dispose(); } catch { /* 忽略 */ }
        }

        if (ok) Log.Ok($"{message} → {incoming.Path}");
        else Log.Warn(message);

        _connection()?.TryWrite(MessageType.FileXfer, FileXfer.Done(id, ok, message));
    }

    private void HandleCancel(ushort id)
    {
        Incoming? incoming = null;
        lock (_gate)
        {
            if (_incoming.Remove(id, out incoming)) { }
            _sending.Remove(id);
        }

        if (incoming != null)
        {
            try { incoming.Stream.Dispose(); } catch { /* 忽略 */ }
            try { File.Delete(incoming.Path); } catch { /* 忽略 */ }
            Log.Info($"上传已取消：{incoming.Path}");
        }
    }

    private void SendFile(ushort id, string path, long length)
    {
        var conn = _connection();
        if (conn == null) return;

        byte[] buffer = new byte[FileXfer.ChunkSize];
        long sent = 0;

        try
        {
            // FileShare.ReadWrite|Delete：要能下载"正在写"的文件（agent.log、*-session.log）。
            // 只给 FileShare.Read 时，被控端自己的日志句柄持有写权限，共享检查会直接抛
            // IOException「被另一个进程占用」——现场"导出诊断包"踩过同一个坑（见 SessionDiag 注释）。
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);

            while (sent < length)
            {
                lock (_gate)
                {
                    if (!_sending.Contains(id)) return;
                }

                int read = stream.Read(buffer, 0, buffer.Length);
                if (read <= 0) break;

                if (!conn.TryWrite(MessageType.FileXfer, FileXfer.Chunk(id, buffer.AsSpan(0, read))))
                {
                    return;
                }

                sent += read;
                Interlocked.Add(ref _bytesOut, read);
            }

            conn.TryWrite(MessageType.FileXfer,
                FileXfer.Done(id, IsDownloadOk(sent, length),
                    $"{Path.GetFileName(path)} 已发送（{FileXfer.FormatSize(sent)}）" +
                    (sent == length ? "" : $"，长度差 {length - sent}")));
            Log.Ok($"已发送文件：{Path.GetFileName(path)}（{FileXfer.FormatSize(sent)}）");
        }
        catch (Exception ex)
        {
            conn.TryWrite(MessageType.FileXfer, FileXfer.Done(id, false, ex.Message));
            Log.Warn($"发送文件失败：{ex.Message}");
        }
        finally
        {
            lock (_gate) _sending.Remove(id);
        }
    }

    /// <summary>会话结束时清理未完成的传输。</summary>
    public void CloseAll()
    {
        lock (_gate)
        {
            foreach (var incoming in _incoming.Values)
            {
                try { incoming.Stream.Dispose(); } catch { /* 忽略 */ }
                try { File.Delete(incoming.Path); } catch { /* 忽略 */ }
            }
            _incoming.Clear();
            _sending.Clear();
        }
    }

    /// <summary>下载路径解析：绝对路径原样；相对名剥离目录/穿越分量后落到接收目录（与上传 SafeFileName 对称）。</summary>
    public static string ResolveDownloadPath(string name, string receiveDir)
    {
        if (string.IsNullOrWhiteSpace(name)) return receiveDir;
        if (Path.IsPathRooted(name)) return name;
        return Path.Combine(receiveDir, Path.GetFileName(name));
    }

    /// <summary>下载是否接受：读到数据即接受（活动增长文件读取期间长度漂移，不要求与提交长度严格相等）；
    /// 空文件按长度一致接受，空读仍判失败。
    /// </summary>
    public static bool IsDownloadOk(long sent, long expected) => sent == expected || sent > 0;

    /// <summary>是否诊断靶子固定文件名（允许覆盖上传的唯一白名单名）。</summary>
    public static bool IsDiagnosticTarget(string name) =>
        string.Equals(Path.GetFileName(name), DiagnosticLauncher.TargetFileName, StringComparison.OrdinalIgnoreCase);

    /// <summary>把 UTF-8 路径转成传输用的字符串（保留原始字符）。</summary>
    public static string ToWirePath(string path) => global::System.Text.Encoding.UTF8.GetString(
        global::System.Text.Encoding.UTF8.GetBytes(path));
}