using System;

namespace LanRemote.Shared;

[Flags]
public enum AgentCapabilities : ushort
{
	None = 0,
	FileTransfer = 1,
	RemoteQuit = 2,
	MonitorPower = 4,
	AudioMute = 8,
	Gamepad = 0x10,
	OutputScaling = 0x20,
	SelfDrawnCursor = 0x40,
	SelfUpdate = 0x80,
	TrueColor444 = 0x100,
	Hevc = 0x200,
	[Obsolete("隐私屏已下线，保留能力位占位，禁止复用", false)]
	PrivacyMask = 0x400,
	NormalizedMouse = 0x800,
	ClientUpdate = 0x1000,
	Audio = 0x2000
}
