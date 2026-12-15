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
	PrivacyMaskOn = 10,
	PrivacyMaskOff = 11,
	ClickDiag = 12
}
