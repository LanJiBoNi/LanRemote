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
                        if (_done.TryGetValue(id, out var tcs)) tcs.TrySetResult((false, reason));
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

        if (!acceptTcs.Task.Wait(5000))
        {
            Cleanup(id);
            return (false, "被控端未接受上传");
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

        if (!offerTcs.Task.Wait(6000))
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