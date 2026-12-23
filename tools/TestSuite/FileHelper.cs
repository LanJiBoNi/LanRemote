using LanRemote.Shared;

namespace LanRemote.TestSuite;

/// <summary>测试侧的文件传输实现：上传、下载、列目录，全部独立于控制端代码。</summary>
public sealed class FileHelper
{
    private readonly RawClient _client;
    private readonly object _lock = new();
    private readonly Queue<(string Path, List<FileEntry> Entries)> _listings = new();
    private readonly Dictionary<ushort, TaskCompletionSource<(bool Ok, string Message)>> _done = new();
    private readonly Dictionary<ushort, TaskCompletionSource<bool>> _accept = new();
    private readonly Dictionary<ushort, TaskCompletionSource<FileOfferMessage>> _offer = new();
    private readonly Dictionary<ushort, MemoryStream> _incoming = new();
    private ushort _nextId = 1;

    public FileHelper(RawClient client)
    {
        _client = client;
        _client.FileRaw += Handle;
    }

    private ushort AllocateId()
    {
        lock (_lock)
        {
            if (_nextId >= 32000) _nextId = 1;
            return _nextId++;
        }
    }

    private void Handle(byte[] payload)
    {
        switch (FileXfer.PeekOp(payload))
        {
            case FileOp.ListResult:
                {
                    var (path, entries) = FileXfer.ParseListResult(payload);
                    lock (_lock) _listings.Enqueue((path, entries));
                    break;
                }

            case FileOp.Accept:
                {
                    ushort id = FileXfer.ParseId(payload);
                    lock (_lock)
                    {
                        if (_accept.TryGetValue(id, out var tcs)) tcs.TrySetResult(true);
                    }
                    break;
                }

            case FileOp.Offer:
                {
                    var offer = FileXfer.ParseOffer(payload);
                    lock (_lock)
                    {
                        if (_offer.TryGetValue(offer.Id, out var tcs)) tcs.TrySetResult(offer);
                    }
                    break;
                }

            case FileOp.Chunk:
                {
                    ushort id = FileXfer.ParseId(payload);
                    lock (_lock)
                    {
                        if (_incoming.TryGetValue(id, out var stream))
                        {
                            var data = FileXfer.ParseChunkData(payload);
                            stream.Write(data);
                        }
                    }
                    break;
                }

            case FileOp.Done:
                {
                    ushort id = FileXfer.ParseId(payload);
                    var (ok, message) = FileXfer.ParseDone(payload);
                    lock (_lock)
                    {
                        if (_done.TryGetValue(id, out var tcs)) tcs.TrySetResult((ok, message));
                    }
                    break;
                }

            case FileOp.Reject:
                {
                    ushort id = FileXfer.ParseId(payload);
                    string reason = FileXfer.ParseRejectReason(payload);
                    lock (_lock)
                    {
                        if (_accept.TryGetValue(id, out var acc)) acc.TrySetResult(false);
                        if (_done.TryGetValue(id, out var tcs)) tcs.TrySetResult((false, reason));
                        // 下载拒绝也要唤醒 offerTcs：否则等待方会一直挂到超时，而不是立即拿到拒绝原因。
                        if (_offer.TryGetValue(id, out var offer)) offer.TrySetException(new InvalidOperationException(reason));
                    }
                    break;
                }

            case FileOp.Cancel:
                {
                    ushort id = FileXfer.ParseId(payload);
                    lock (_lock)
                    {
                        if (_done.TryGetValue(id, out var tcs)) tcs.TrySetResult((false, "对端取消"));
                    }
                    break;
                }
        }
    }

    public (string Path, List<FileEntry> Entries)? List(string path, int timeoutMs = 4000)
    {
        lock (_lock) _listings.Clear();
        _client.SendFile(FileXfer.ListRequest(path));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            lock (_lock)
            {
                if (_listings.Count > 0) return _listings.Dequeue();
            }
            Thread.Sleep(50);
        }

        return null;
    }

    public (bool Ok, string Message) Upload(string localPath, string? remoteName = null, int doneTimeoutMs = 30000)
    {
        var bytes = File.ReadAllBytes(localPath);
        string name = remoteName ?? Path.GetFileName(localPath);
        ushort id = AllocateId();

        var acceptTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var doneTcs = new TaskCompletionSource<(bool, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock)
        {
            _accept[id] = acceptTcs;
            _done[id] = doneTcs;
        }

        _client.SendFile(FileXfer.Offer(id, FileDirection.Upload, name, bytes.Length));

        // 被控端接入后要先做自检（点亮物理屏 + 虚拟屏接拓扑 + 起流），这段在主循环里跑，
        // 期间处理不到文件 Offer。2026-12-18 真机：虚拟屏接拓扑四种提交形态全被 rc=87 拒绝、
        // 每轮 ~3 秒还会重试第二轮，冷启动能占到 30 秒以上，25 秒窗口会把"慢但正常"判成未接受。
        if (!acceptTcs.Task.Wait(120000))
        {
            Cleanup(id);
            return (false, "被控端未接受上传");
        }
        if (!acceptTcs.Task.Result)
        {
            doneTcs.Task.Wait(500);
            string why = doneTcs.Task.IsCompleted ? doneTcs.Task.Result.Item2 : "被控端拒绝";
            Cleanup(id);
            return (false, $"被控端拒绝上传：{why}");
        }

        for (int offset = 0; offset < bytes.Length; offset += FileXfer.ChunkSize)
        {
            int count = Math.Min(FileXfer.ChunkSize, bytes.Length - offset);
            _client.SendFile(FileXfer.Chunk(id, bytes.AsSpan(offset, count)));
        }

        _client.SendFile(FileXfer.Done(id, true, string.Empty));

        if (!doneTcs.Task.Wait(doneTimeoutMs))
        {
            Cleanup(id);
            return (false, "上传超时");
        }

        Cleanup(id);
        return (doneTcs.Task.Result.Item1, doneTcs.Task.Result.Item2);
    }

    public (bool Ok, string Message, byte[] Data, string Name) Download(string remotePath, int timeoutMs = 30000)
    {
        ushort id = AllocateId();
        var offerTcs = new TaskCompletionSource<FileOfferMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var doneTcs = new TaskCompletionSource<(bool, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stream = new MemoryStream();

        lock (_lock)
        {
            _offer[id] = offerTcs;
            _done[id] = doneTcs;
            _incoming[id] = stream;
        }

        _client.SendFile(FileXfer.Offer(id, FileDirection.Download, remotePath, 0));

        // 被控端握手后主循环要先跑去自检/起流（真机 30 秒以上），这段里它读不到文件 Offer；
        // 原来写死 6 秒，会把"慢启动"直接判成"没有回应文件信息"。
        bool offerReady;
        try
        {
            offerReady = offerTcs.Task.Wait(Math.Max(6000, timeoutMs));
        }
        catch (AggregateException)
        {
            // Reject 走异常通道唤醒：Wait 会抛聚合异常，落到 IsFaulted 分支取拒绝原因。
            offerReady = false;
        }

        if (offerTcs.Task.IsFaulted)
        {
            Cleanup(id);
            return (false, offerTcs.Task.Exception?.InnerException?.Message ?? "被控端拒绝", Array.Empty<byte>(), string.Empty);
        }

        if (!offerReady)
        {
            Cleanup(id);
            return (false, "被控端没有回应文件信息", Array.Empty<byte>(), string.Empty);
        }

        var offer = offerTcs.Task.Result;
        _client.SendFile(FileXfer.Accept(id));

        if (!doneTcs.Task.Wait(timeoutMs))
        {
            Cleanup(id);
            return (false, "下载超时", stream.ToArray(), offer.Name);
        }

        var (ok, message) = doneTcs.Task.Result;
        byte[] data = stream.ToArray();
        Cleanup(id);
        return (ok, message, data, offer.Name);
    }

    private void Cleanup(ushort id)
    {
        lock (_lock)
        {
            _accept.Remove(id);
            _done.Remove(id);
            _offer.Remove(id);
            _incoming.Remove(id);
        }
    }
}