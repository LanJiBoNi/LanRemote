namespace LanRemote.Shared;

public enum MessageType : byte
{
	Challenge = 1,
	Hello = 2,
	HelloAck = 3,
	Video = 16,
	RequestKeyframe = 17,
	SelectMonitor = 18,
	SetQuality = 19,
	SetOutputSize = 20,
	InputMouse = 32,
	InputKey = 33,
	Clipboard = 34,
	Gamepad = 35,
	InputEcho = 36,
	ControlAck = 51,
	Ping = 48,
	Pong = 49,
	Stats = 50,
	Control = 52,
	QueryDisplay = 53,
	DisplayInfo = 54,
	SetDisplayMode = 55,
	FileXfer = 64,
	Bye = 127,
	AudioFrame = 80,
	AudioCtl = 81
}
