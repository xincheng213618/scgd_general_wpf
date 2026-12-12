using System.Numerics;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Views.About;

/// <summary>Polar fibre field shared by the two palettes of the ColorVision artwork.</summary>
internal static class VisionIris
{
    private const int Size = 960;
    private static readonly Vector3[] Pigments =
    [
        new(1f, .31f, .07f), new(1f, .14f, .29f), new(.77f, .16f, .74f), new(.39f, .18f, 1f),
        new(.19f, .33f, 1f), new(.05f, .57f, 1f), new(.01f, .84f, 1f), new(.04f, .94f, .82f),
        new(.09f, .64f, 1f), new(.21f, .35f, 1f), new(.37f, .23f, 1f), new(.96f, .19f, .56f),
        new(1f, .46f, .15f), new(1f, .73f, .18f), new(1f, .51f, .05f), new(1f, .38f, .04f)
    ];

    public static BitmapSource Create()
    {
        int[] pixels = new int[Size * Size];
        Parallel.For(0, Size, y =>
        {
            float dy = (2 * y + 1 - Size) / (float)Size;
            for (int x = 0; x < Size; x++)
            {
                float dx = (2 * x + 1 - Size) / (float)Size;
                float radius = MathF.Sqrt(dx * dx + dy * dy);
                if (radius > 1) continue;
                float turns = MathF.Atan2(dy, dx) / MathF.Tau + 1;
                pixels[y * Size + x] = Sample(radius, turns);
            }
        });
        BitmapSource image = BitmapSource.Create(Size, Size, 96, 96, PixelFormats.Pbgra32, null, pixels, Size * 4);
        image.Freeze();
        return image;
    }

    private static int Sample(float r, float a)
    {
        if (r < .21f) return unchecked((int)0xff030816);

        // Bend the bundles together first, then split them into successively finer strands.
        float cloud = Noise(a, 17, r * 3);
        float bundle = Noise(a, 53, r * 6.7f);
        float u = a + .011f * cloud + .004f * bundle + .045f * (r - .28f) * (r - .28f);
        float tissue = Noise(u, 93, r * 7);
        float v = u + .0035f * tissue + .0014f * Noise(u, 187, r * 13.5f);
        float grain = Noise(v, 340, r * 10);
        float thread = Noise(v + .0005f * grain, 820, r * 8);
        float fibre = Noise(v, 1583, r * 12);
        float dust = Noise(a, 2480, r * 300);

        // A folded inner ridge breaks the radial symmetry of the pupil and limbal ring.
        float ridge = r - .49f - .066f * cloud - .055f * bundle - .038f * tissue - .014f * grain;
        float crest = Bell(ridge * 22);
        float recess = Bell((ridge - .062f) * 12);
        float lace = Noise(a + .004f * grain, 93, (r + .04f * cloud + .017f * tissue) * 36);
        float strand = Noise(a + .003f * bundle + .008f * cloud, 643, r * 6);
        float energy = .48f + cloud * .15f + bundle * .21f + tissue * .26f + grain * .26f
            + thread * .22f + fibre * .19f + dust * .1f + crest * .29f - recess * .14f
            + lace * .145f + MathF.Pow(.5f + .5f * strand, 6) * .7f;
        float pupil = Smooth((r - .236f + .024f * tissue) * 9);
        float rim = Smooth((.996f - r + .026f * tissue + .028f * grain) * 5.3f);
        float strength = MathF.Max(.04f, energy) * pupil * rim;

        Vector3 tint = Pigment(a + .044f * cloud + .045f * bundle + .1f * (r - .5f) + .013f * grain);
        Vector3 gold = new(1f, .54f, .14f);
        tint = Vector3.Lerp(tint, gold, Math.Clamp(crest * (.62f + .64f * grain), 0, 1));
        Vector3 color = new Vector3(3, 8, 22) + tint * (300 * strength)
            + new Vector3(64, 68, 72) * (strength * strength * strength);
        static int Channel(float c) => (int)MathF.Min(c, 255);
        return (255 << 24) | (Channel(color.X) << 16) | (Channel(color.Y) << 8) | Channel(color.Z);
    }

    private static Vector3 Pigment(float turns)
    {
        float index = (turns - MathF.Floor(turns)) * Pigments.Length;
        int i = (int)index;
        return Vector3.Lerp(Pigments[i], Pigments[(i + 1) % Pigments.Length], index - i);
    }

    private static float Smooth(float t)
    {
        t = Math.Clamp(t, 0, 1);
        return t * t * (3 - 2 * t);
    }

    private static float Bell(float x) => 1 / (1 + x * x);

    // Angular lattice wraps at one turn, so even very fine fibres have no seam.
    private static float Noise(float angle, int count, float depth)
    {
        float x = angle * count;
        int i = (int)x, j = (int)depth;
        float dx = Smooth(x - i), dy = Smooth(depth - j);
        int left = i % count, right = (i + 1) % count;
        return float.Lerp(float.Lerp(Hash(left, j), Hash(right, j), dx),
            float.Lerp(Hash(left, j + 1), Hash(right, j + 1), dx), dy);
    }

    private static float Hash(int x, int y)
    {
        uint h = (uint)x * 0x9e3779b9u + (uint)y * 0x85ebca6bu;
        h = (h ^ (h >> 16)) * 0x7feb352du;
        return (h ^ (h >> 15)) * (2f / uint.MaxValue) - 1;
    }
}
