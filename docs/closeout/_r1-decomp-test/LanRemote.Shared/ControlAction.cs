using System;

namespace LanRemote.Shared;

public enum ControlAction : byte
{
	MonitorOff = 1,
	MonitorOn = 2,
	MuteOn = 3,
	MuteOff = 4,
	LockSession = 5,
	QuitAgent = 6,
	DisplayMode = 9,
	RestartVideo = 7,
	InstallUpdate = 8,
	[Obsolete("隐私屏已下线，保留编号占位，禁止复用", false)]
	PrivacyMaskOn = 10,
	[Obsolete("隐私屏已下线，保留编号占位，禁止复用", false)]
	PrivacyMaskOff = 11,
	ClickDiag = 12,
	[Obsolete("隐私屏保已下线，保留编号占位，禁止复用", false)]
	PrivacyImage = 13,
	[Obsolete("隐私屏保已下线，保留编号占位，禁止复用", false)]
	PrivacyImageClear = 14,
	DisplayScale = 15
}
