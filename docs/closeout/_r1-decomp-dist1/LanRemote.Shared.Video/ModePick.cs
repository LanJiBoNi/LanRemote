namespace LanRemote.Shared.Video;

public readonly record struct ModePick(int Width, int Height, int Hz, bool Degraded, string Chain, string Reason);
