using System;

namespace ST.Library.UI.NodeEditor;

public class STNodeConstant
{
	public const byte Version = 1;

	// A node can contain an entire reference image. Bound the complete STND
	// file and its inflated body, using the same budget as the flow package.
	public const int MaximumCanvasBytes = 512 * 1024 * 1024;
	internal const int MaximumNodeCount = 10_000;
	internal const int MaximumConnectionCount = 100_000;

	public static byte[] NodeFlag = new byte[4] { 83, 84, 78, 68 };

	public static int NodeFlagInt = BitConverter.ToInt32(NodeFlag, 0);
}
