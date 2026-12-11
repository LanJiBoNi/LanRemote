using System.Collections.Concurrent;
using System.IO;
using LanRemote.Shared;

namespace LanRemote.Client;

/// <summary>一次传输的进度。</summary>
public sealed class TransferProgress
{
    public ushort Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public FileDirection Direction { get; init; }
    public long Total { get; init; }
    public long Done { get; init; }
    public bool Finished { get; init; }
    public bool Failed { get; init; }
    public string Message { get; init; } = string.Empty;

    public double Percent => Total <= 0 ? 0 : Math.Clamp(Done * 100.0 / Total, 0, 100);
}

/// <summary>
/// 控制端文件传输：目录浏览、上传、下载。
/// 上传在独立线程里按 256KB 分块写，下载把收到的块直接落盘，互不阻塞 UI。
/// </summary>
public sealed class FileClient
{
    private sealed class UploadTask
    {
        public required FileStream Stream;
        public required string Name;
        public required long Total;
        public long Sent;
        public bool Cancelled;
    }

    private sealed class DownloadTask
    {
        public required FileStream Stream;
        public required string Name;
        public required long Total;
        public long Received;
    }

    private readonly Func<byte[], bool> _send;
    private readonly ConcurrentDictionary<ushort, UploadTask> _uploads = new();
    private readonly ConcurrentDictionary<ushort, DownloadTask> _downloads = new();
    private readonly object _idLock = new();
    private ushort _nextId = 1;
    private string _downloadDir;

    public FileClient(Func<byte[], bool> send, string downloadDir)
    {
        _send = send;
        _downloadDir = downloadDir;
    }

    public event Action<string, List<FileEntry>>? Listed;
    public event Action<TransferProgress>? Progress;

    public string DownloadDir
    {
        get => _downloadDir;
        set => _downloadDir = value;
    }

    private ushort AllocateId()
    {
        lock (_idLock)
        {
            // 控制端固定使用 1..32767，避免与被控端自增 id 冲突
            if (_nextId >= 32000) _nextId = 1;
            while (_uploads.ContainsKey(_nextId) || _downloads.ContainsKey(_nextId)) _nextId++;
            return _nextId++;
        }
    }

    public void RequestList(string path) => _send(FileXfer.ListRequest(path));

    public void Upload(string localPath)
    {
        _ = Task.Run(() =>
        {
            try
            {
                var info = new FileInfo(localPath);
                if (!info.Exists)
                {
                    Progress?.Invoke(new TransferProgress
                    {
                        Name = Path.GetFileName(localPath),
                        Failed = true,
                        Finished = true,
                        Message = "文件不存在",
                    });
                    return;
                }

                ushort id = AllocateId();
                var stream = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.Read,
                    1 << 16, FileOptions.SequentialScan);

                _uploads[id] = new UploadTask
                {
                    Stream = stream,
                    Name = info.Name,
                    Total = info.Length,
                };

                _send(FileXfer.Offer(id, FileDirection.Upload, info.Name, info.Length));
                // 等被控端 Accept 后由 Handle 里的 pump 开始发块
            }
            catch (Exception ex)
            {
                Progress?.Invoke(new TransferProgress
                {
                    Name = Path.GetFileName(localPath),
                    Failed = true,
                    Finished = true,
                    Message = ex.Message,
                });
            }
        });
    }

    public void Download(string remotePath)
    {
        ushort id = AllocateId();
        _send(FileXfer.Offer(id, FileDirection.Download, remotePath, 0));
    }

    public void Cancel(ushort id)
    {
        _send(FileXfer.Cancel(id));

        if (_uploads.TryRemove(id, out var upload))
        {
            upload.Cancelled = true;
            try { upload.Stream.Dispose(); } catch { /* 忽略 */ }
        }

        if (_downloads.TryRemove(id, out var download))
        {
            try { download.Stream.Dispose(); } catch { /* 忽略 */ }
            try { File.Delete(download.Stream.Name); } catch { /* 忽略 */ }
        }
    }

    /// <summary>处理来自被控端的 FileXfer 消息（在接收线程上调用）。</summary>
    public void Handle(byte[] payload)
    {
        if (payload.Length == 0) return;

        try
        {
            switch (FileXfer.PeekOp(payload))
            {
                case FileOp.ListResult:
                    {
                        var (path, entries) = FileXfer.ParseListResult(payload);
                        Listed?.Invoke(path, entries);
                        break;
                    }

                case FileOp.Accept:
                    {
                        ushort id = FileXfer.ParseId(payload);
                        if (_uploads.TryGetValue(id, out var upload))
                        {
                            _ = Task.Run(() => PumpUpload(id, upload));
                        }
                        else if (_downloads.TryGetValue(id, out var download))
                        {
                            // 下载已由 Offer 建好文件，Accept 只是确认
                            Report(download, id, false, false, string.Empty);
                        }
                        break;
                    }

                case FileOp.Offer:
                    {
                        var offer = FileXfer.ParseOffer(payload);
                        if (offer.Direction != FileDirection.Download) break;

                        Directory.CreateDirectory(_downloadDir);
                        string target = UniquePath(Path.Combine(_downloadDir, FileXfer.SafeFileName(offer.Name)));

                        var stream = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1 << 16);
                        _downloads[offer.Id] = new DownloadTask
                        {
                            Stream = stream,
                            Name = offer.Name,
                            Total = offer.Size,
                        };

                        _send(FileXfer.Accept(offer.Id));
                        Progress?.Invoke(new TransferProgress
                        {
                            Id = offer.Id,
                            Name = offer.Name,
                            Direction = FileDirection.Download,
                            Total = offer.Size,
                            Done = 0,
                        });
                        break;
                    }

                case FileOp.Chunk:
                    {
                        ushort id = FileXfer.ParseId(payload);
                        if (!_downloads.TryGetValue(id, out var download)) break;

                        var data = FileXfer.ParseChunkData(payload);
                        download.Stream.Write(data);
                        download.Received += data.Length;
                        Report(download, id, false, false, string.Empty);
                        break;
                    }

                case FileOp.Done:
                    {
                        ushort id = FileXfer.ParseId(payload);
                        var (ok, message) = FileXfer.ParseDone(payload);

                        if (_uploads.TryRemove(id, out var upload))
                        {
                            try { upload.Stream.Dispose(); } catch { /* 忽略 */ }
                            Progress?.Invoke(new TransferProgress
                            {
                                Id = id,
                                Name = upload.Name,
                                Direction = FileDirection.Upload,
                                Total = upload.Total,
                                Done = ok ? upload.Total : upload.Sent,
                                Finished = true,
                                Failed = !ok,
                                Message = message,
                            });
                            break;
                        }

                        if (_downloads.TryRemove(id, out var download))
                        {
                            try
                            {
                                download.Stream.Flush(true);
                                long length = download.Stream.Length;
                                download.Stream.Dispose();

                                bool good = ok && (download.Total <= 0 || length == download.Total);
                                Progress?.Invoke(new TransferProgress
                                {
                                    Id = id,
                                    Name = download.Name,
                                    Direction = FileDirection.Download,
                                    Total = download.Total,
                                    Done = length,
                                    Finished = true,
                                    Failed = !good,
                                    Message = good
                                        ? $"已保存到 {_downloadDir}"
                                        : (ok ? $"长度不符（{length}/{download.Total}）" : message),
                                });
                            }
                            catch (Exception ex)
                            {
                                Progress?.Invoke(new TransferProgress
                                {
                                    Id = id,
                                    Name = download.Name,
                                    Direction = FileDirection.Download,
                                    Finished = true,
                                    Failed = true,
                                    Message = ex.Message,
                                });
                            }
                        }
                        break;
                    }

                case FileOp.Reject:
                    {
                        ushort id = FileXfer.ParseId(payload);
                        string reason = FileXfer.ParseRejectReason(payload);

                        if (_uploads.TryRemove(id, out var upload))
                        {
                            try { upload.Stream.Dispose(); } catch { /* 忽略 */ }
                            Progress?.Invoke(new TransferProgress
                            {
                                Id = id,
                                Name = upload.Name,
                                Direction = FileDirection.Upload,
                                Finished = true,
                                Failed = true,
                                Message = reason,
                            });
                        }
                        break;
                    }
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"文件传输消息处理失败：{ex.Message}");
        }
    }

    private void PumpUpload(ushort id, UploadTask upload)
    {
        byte[] buffer = new byte[FileXfer.ChunkSize];
        try
        {
            while (upload.Sent < upload.Total)
            {
                if (upload.Cancelled) return;

                int read = upload.Stream.Read(buffer, 0, buffer.Length);
                if (read <= 0) break;

                if (!_send(FileXfer.Chunk(id, buffer.AsSpan(0, read))))
                {
                    return;
                }

                upload.Sent += read;
                // 每 4MB 报一次进度，UI 不做无谓刷新
                if (upload.Sent % (4 * 1024 * 1024) < FileXfer.ChunkSize)
                {
                    Report(upload, id, false, false, string.Empty);
                }
            }

            Report(upload, id, false, false, string.Empty);
            _send(FileXfer.Done(id, true, string.Empty));
        }
        catch (Exception ex)
        {
            _send(FileXfer.Cancel(id));
            if (_uploads.TryRemove(id, out _))
            {
                try { upload.Stream.Dispose(); } catch { /* 忽略 */ }
            }
            Progress?.Invoke(new TransferProgress
            {
                Id = id,
                Name = upload.Name,
                Direction = FileDirection.Upload,
                Total = upload.Total,
                Done = upload.Sent,
                Finished = true,
                Failed = true,
                Message = ex.Message,
            });
        }
    }

    private void Report(UploadTask upload, ushort id, bool finished, bool failed, string message)
    {
        Progress?.Invoke(new TransferProgress
        {
            Id = id,
            Name = upload.Name,
            Direction = FileDirection.Upload,
            Total = upload.Total,
            Done = upload.Sent,
            Finished = finished,
            Failed = failed,
            Message = message,
        });
    }

    private void Report(DownloadTask download, ushort id, bool finished, bool failed, string message)
    {
        Progress?.Invoke(new TransferProgress
        {
            Id = id,
            Name = download.Name,
            Direction = FileDirection.Download,
            Total = download.Total,
            Done = download.Received,
            Finished = finished,
            Failed = failed,
            Message = message,
        });
    }

    private static string UniquePath(string path)
    {
        if (!File.Exists(path)) return path;

        string dir = Path.GetDirectoryName(path) ?? ".";
        string stem = Path.GetFileNameWithoutExtension(path);
        string ext = Path.GetExtension(path);
        for (int i = 1; i < 1000; i++)
        {
            string candidate = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }
        return path;
    }

    public void Dispose()
    {
        foreach (var upload in _uploads.Values)
        {
            upload.Cancelled = true;
            try { upload.Stream.Dispose(); } catch { /* 忽略 */ }
        }
        _uploads.Clear();

        foreach (var download in _downloads.Values)
        {
            try { download.Stream.Dispose(); } catch { /* 忽略 */ }
        }
        _downloads.Clear();
    }
}