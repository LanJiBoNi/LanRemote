namespace LanRemote.Shared.Video;

public sealed record NativeSnapshot(int NativeW, int NativeH, int NativeRefreshHz, string DeviceName, string Source, long CapturedAtTicks);
