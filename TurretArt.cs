namespace SE2Drivetrain;

/// <summary>
/// Turret side shapes from the user's own drawing (design\turrets_side.webp, 2026-12-06): the white
/// background removed, nothing redrawn, stored as on/off pixels at 1/8 of the drawing's size. Side
/// view, gun pointing right. The scanner only sees a turret's dome collider, so the dial draws these
/// instead. Rows are hex: each digit = 4 pixels, most significant bit first.
/// </summary>
internal sealed class TurretArt
{
    public readonly int Width, Height;
    /// <summary>Left and right end of the art's base (the part standing on the deck), in art pixels.</summary>
    public readonly double BaseLeft, BaseRight;
    private readonly bool[] _on;

    private TurretArt(int w, int h, double baseL, double baseR, string rows)
    {
        Width = w; Height = h; BaseLeft = baseL; BaseRight = baseR;
        _on = new bool[w * h];
        string[] r = rows.Split('|');
        for (int y = 0; y < h && y < r.Length; y++)
            for (int x = 0; x < w; x++)
            {
                int digit = x / 4;
                if (digit >= r[y].Length)
                    break;
                int v = Convert.ToInt32(r[y][digit].ToString(), 16);
                _on[y * w + x] = (v & (8 >> (x % 4))) != 0;
            }
    }

    public bool On(int x, int y) => x >= 0 && y >= 0 && x < Width && y < Height && _on[y * Width + x];

    public static readonly TurretArt Gatling = new(100, 72, 7.63, 63.63,
        "00000000007c0000000000000|0000000000fc0000000000000|0003fff000fc0000000000000|007ffffc78fc0000000000000|007ffffffffc0000000000000|3ffffffffffc0000000000000|7fffffffffff0000000000000|fffffffffffff000000000000|fffffffffffffc00000000000|ffffffffffffffc000c000000|ffffffffffffffffffffffffe|fffffffffffffffffffffffff|fffffffffffffffffffffffff|fffffffffffffffffffffffff|fffffffffffffffffffffffff|ffffffffffffffffffffffffe|fffffffffffffffffffffffff|fffffffffffffffffffffffff|ffffffffffffffffffffffffe|ffffffffffffffc001c000c88|fffffffffffffe00000000000|7ffffffffffff800000000000|00fffffffffff000000000000|003ffffffffff000000000000|003ffffffffff000000000000|003fffffffffe000000000000|001fffffffffc000000000000|000c187ffffe0000000000000|000000fffffe0000000000000|000000fffffe0000000000000|000000fffffe0000000000000|000000fffffe0000000000000|000000fffffe0000000000000|000000fffffe0000000000000|000000fffffe0000000000000|000003ffffff8000000000000|000007ffffffc000000000000|000007ffffffc000000000000|000007ffffffc000000000000|000007ffffffc000000000000|000007ffffffc000000000000|000007ffffffc000000000000|000007ffffffc000000000000|000003ffffff8000000000000|000001ffffff0000000000000|000003ffffffc000000000000|000007ffffffe000000000000|00000fffffffe000000000000|00001ffffffff800000000000|00003ffffffff800000000000|00007ffffffffc00000000000|0001ffffffffff00000000000|0001ffffffffff00000000000|0003ffffffffff80000000000|0003ffffffffff80000000000|0007ffffffffffc0000000000|0007ffffffffffc0000000000|000fffffffffffe0000000000|000fffffffffffe0000000000|001ffffffffffff0000000000|001ffffffffffff0000000000|003ffffffffffff8000000000|003ffffffffffff8000000000|007ffffffffffffc000000000|007ffffffffffffc000000000|007ffffffffffffc000000000|007ffffffffffffc000000000|007ffffffffffffc000000000|007ffffffffffffc000000000|007ffffffffffffc000000000|00fffffffffffffe000000000|00ffffffffffffff000000000");

    public static readonly TurretArt Missile = new(65, 83, 10.75, 59.25,
        "00000000000006000|0000000000001f000|0000000000003f800|000000000000ffc00|00000000000fffc00|00000000003fffc00|00000000007fffe00|0000000001fffff00|0000000007fffff00|000000001ffffff80|000000007ffffffc0|00000000fffffffc0|00000003fffffffc0|0000000ffffffffe0|0000003fffffffff0|000000ffffffffff0|000001ffffffffff0|000007ffffffffff8|00001fffffffffff8|00007ffffffffffe0|0001fffffffffff80|0007ffffffffffe00|000fffffffffffc00|003fffffffffff800|00ffffffffffff000|03fffffffffffc000|0ffffffffffff0000|1fffffffffffe0000|7fffffffffffc0000|ffffffffffffc0000|ffffffffffffc0000|ffffffffffff80000|7ffffffffffe00000|fffffffffffc00000|7ffffffffff800000|7ffffffffff000000|3ffffffffff000000|3fffffffffe000000|1fffffffffe000000|0fffffffffe000000|0fffffffffc000000|07ffffffff8000000|07ffffffff8000000|03ffffffffc000000|03ffffffffe000000|01fffffffff000000|01fffffffff800000|007cf3fffffc00000|000003fffffe00000|000003ffffff00000|000003ffffff00000|000003ffffff00000|000003ffffff00000|000003ffffff00000|000003ffffff00000|000003ffffff00000|000007ffffff80000|00000fffffffc0000|00001fffffffe0000|00003ffffffff0000|00003ffffffff0000|0000fffffffffc000|0001fffffffffe000|0003ffffffffff000|0003ffffffffff000|0003ffffffffff000|0003ffffffffff000|0003ffffffffff000|0003ffffffffff000|0003ffffffffff000|0003ffffffffff000|0003ffffffffff000|0007ffffffffff800|000fffffffffffc00|000fffffffffffc00|001fffffffffffe00|001fffffffffffe00|001fffffffffffe00|001fffffffffffe00|001fffffffffffe00|001fffffffffffe00|001fffffffffffe00|001fffffffffffe00");
}
