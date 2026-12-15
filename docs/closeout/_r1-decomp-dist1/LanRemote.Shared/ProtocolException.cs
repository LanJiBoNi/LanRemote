using System;

namespace LanRemote.Shared;

public sealed class ProtocolException : Exception
{
	public ProtocolException(string message)
		: base(message)
	{
	}
}
