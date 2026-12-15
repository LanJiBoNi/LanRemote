using System.Collections.Generic;

namespace LanRemote.Agent.Input.Hid;

public static class HidKeyMap
{
	public const byte UsageLeftControl = 224;

	public const byte UsageLeftShift = 225;

	public const byte UsageLeftAlt = 226;

	public const byte UsageLeftGui = 227;

	public const byte UsageRightControl = 228;

	public const byte UsageRightShift = 229;

	public const byte UsageRightAlt = 230;

	public const byte UsageRightGui = 231;

	private static readonly Dictionary<ushort, byte> Table = Build();

	public static bool TryMap(int scanCode, bool extended, out byte usage)
	{
		int num = (extended ? 256 : 0) | (scanCode & 0xFF);
		return Table.TryGetValue((ushort)num, out usage);
	}

	public static bool IsModifier(byte usage)
	{
		if (usage >= 224)
		{
			return usage <= 231;
		}
		return false;
	}

	public static byte ModifierBit(byte usage)
	{
		return (byte)(1 << usage - 224);
	}

	private static Dictionary<ushort, byte> Build()
	{
		(ushort, byte)[] obj = new(ushort, byte)[104]
		{
			(1, 41),
			(2, 30),
			(3, 31),
			(4, 32),
			(5, 33),
			(6, 34),
			(7, 35),
			(8, 36),
			(9, 37),
			(10, 38),
			(11, 39),
			(12, 45),
			(13, 46),
			(14, 42),
			(15, 43),
			(16, 20),
			(17, 26),
			(18, 8),
			(19, 21),
			(20, 23),
			(21, 28),
			(22, 24),
			(23, 12),
			(24, 18),
			(25, 19),
			(26, 47),
			(27, 48),
			(28, 40),
			(29, 224),
			(30, 4),
			(31, 22),
			(32, 7),
			(33, 9),
			(34, 10),
			(35, 11),
			(36, 13),
			(37, 14),
			(38, 15),
			(39, 51),
			(40, 52),
			(41, 53),
			(42, 225),
			(43, 49),
			(44, 29),
			(45, 27),
			(46, 6),
			(47, 25),
			(48, 5),
			(49, 17),
			(50, 16),
			(51, 54),
			(52, 55),
			(53, 56),
			(54, 229),
			(55, 85),
			(56, 226),
			(57, 44),
			(58, 57),
			(59, 58),
			(60, 59),
			(61, 60),
			(62, 61),
			(63, 62),
			(64, 63),
			(65, 64),
			(66, 65),
			(67, 66),
			(68, 67),
			(69, 83),
			(70, 71),
			(71, 95),
			(72, 96),
			(73, 97),
			(74, 86),
			(75, 92),
			(76, 93),
			(77, 94),
			(78, 87),
			(79, 89),
			(80, 90),
			(81, 91),
			(82, 98),
			(83, 99),
			(86, 100),
			(87, 68),
			(88, 69),
			(284, 88),
			(285, 228),
			(309, 84),
			(311, 70),
			(312, 230),
			(327, 74),
			(328, 82),
			(329, 75),
			(331, 80),
			(333, 79),
			(335, 77),
			(336, 81),
			(337, 78),
			(338, 73),
			(339, 76),
			(347, 227),
			(348, 231),
			(349, 101)
		};
		Dictionary<ushort, byte> dictionary = new Dictionary<ushort, byte>(obj.Length);
		(ushort, byte)[] array = obj;
		for (int i = 0; i < array.Length; i++)
		{
			(ushort, byte) tuple = array[i];
			ushort item = tuple.Item1;
			byte item2 = tuple.Item2;
			dictionary[item] = item2;
		}
		return dictionary;
	}
}
