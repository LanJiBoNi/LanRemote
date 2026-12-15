namespace LanRemote.Shared;

public enum FileOp : byte
{
	ListRequest = 1,
	ListResult,
	Offer,
	Accept,
	Reject,
	Chunk,
	Done,
	Cancel
}
