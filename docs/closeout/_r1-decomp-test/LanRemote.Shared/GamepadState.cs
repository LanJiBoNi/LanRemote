using System;

namespace LanRemote.Shared;

public readonly struct GamepadState
{
	public GamepadButtons Buttons { get; init; }

	public byte LeftTrigger { get; init; }

	public byte RightTrigger { get; init; }

	public short LeftX { get; init; }

	public short LeftY { get; init; }

	public short RightX { get; init; }

	public short RightY { get; init; }

	public byte[] Serialize()
	{
		SpanWriter spanWriter = new SpanWriter(16);
		spanWriter.U16((ushort)Buttons);
		spanWriter.U8(LeftTrigger);
		spanWriter.U8(RightTrigger);
		spanWriter.I16(LeftX);
		spanWriter.I16(LeftY);
		spanWriter.I16(RightX);
		spanWriter.I16(RightY);
		return spanWriter.ToArray();
	}

	public static GamepadState Parse(ReadOnlySpan<byte> payload)
	{
		SpanReader spanReader = new SpanReader(payload);
		GamepadState result = default(GamepadState);
		result.Buttons = (GamepadButtons)spanReader.U16();
		result.LeftTrigger = spanReader.U8();
		result.RightTrigger = spanReader.U8();
		result.LeftX = spanReader.I16();
		result.LeftY = spanReader.I16();
		result.RightX = spanReader.I16();
		result.RightY = spanReader.I16();
		return result;
	}
}
