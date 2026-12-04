namespace FlowEngineLib.Algorithm;

public enum AlgorithmType
{
	// Values 7 (FocusPoints), 8 (OLED.GetRIAandPT), and 9 (JND) retired on 2026-10-11.
	// Keep persisted numeric IDs stable; see docs/04-api-reference/algorithms/templates/find-light-area.md.
	MTF = 0,
	SFR = 1,
	FOV = 2,
	鬼影 = 3,
	畸变 = 4,
	// The legacy loop node still reads these names and IDs. AI算法 no longer runs them.
	灯珠检测 = 5,
	灯带检测 = 6,
	// Value 10 (OLED.GetRIAand) retired on 2026-10-22; do not reuse it.
	双目融合 = 11,
	// Value 12 is reserved after retirement.
	AA布点 = 13,
	ImageCompound = 14,
	十字计算 = 15,
}
