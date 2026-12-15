namespace LanRemote.Shared;

public enum HelloStatus : byte
{
	Ok,
	BadToken,
	Busy,
	VersionMismatch,
	NoMonitor
}
