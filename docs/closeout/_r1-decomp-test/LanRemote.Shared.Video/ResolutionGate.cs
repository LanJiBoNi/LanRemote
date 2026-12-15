namespace LanRemote.Shared.Video;

public static class ResolutionGate
{
	public static ResolutionGateResult Classify(int targetW, int targetH, NativeSnapshot? native, bool virtualActive, out string reason)
	{
		if ((object)native == null)
		{
			reason = "no-native-snapshot";
			return ResolutionGateResult.NativeUnknown;
		}
		if (targetW == native.NativeW && targetH == native.NativeH)
		{
			reason = "target==native";
			return ResolutionGateResult.DirectPhysical;
		}
		bool flag = (long)targetW * (long)targetH > (long)native.NativeW * (long)native.NativeH;
		reason = $"target!=native({targetW}x{targetH}≠{native.NativeW}x{native.NativeH}" + (flag ? "，放大档" : "，缩小档") + ")";
		return ResolutionGateResult.VirtualRequired;
	}
}
