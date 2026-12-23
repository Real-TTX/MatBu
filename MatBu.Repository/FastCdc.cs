using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace MatBu.Services.Repository;

/// <summary>
/// Cuts a stream into blocks where its content says so ("fastcdc-1"), not at fixed positions: bytes inserted at the start of a file move the
/// cuts with them, so everything after the change is still made of known blocks. The rule is part of the repository format and must never change:
/// other cuts would mean other blocks, and nothing would be found again (docs/REPOSITORY-FORMAT.md, test vectors in FastCdcTests).
/// </summary>
public static class FastCdc
{
    public const string Name = "fastcdc-1";
    public const int Minimum = 256 * 1024;
    public const int Normal = 1024 * 1024;
    public const int Maximum = 4 * 1024 * 1024;

    // Before 1 MiB a cut needs 22 zero bits at the top, after it only 18: most blocks end soon after 1 MiB.
    private const ulong EarlyMask = 0xFFFF_FC00_0000_0000;
    private const ulong LateMask = 0xFFFF_C000_0000_0000;
    private static readonly ulong[] Gear = CreateGear();

    private static ulong[] CreateGear()
    {
        var gear = new ulong[256];
        Span<byte> seed = stackalloc byte[13];
        Encoding.ASCII.GetBytes("matbu-gear-1", seed);
        for (var value = 0; value < gear.Length; value++)
        {
            seed[12] = (byte)value;
            gear[value] = BinaryPrimitives.ReadUInt64LittleEndian(SHA256.HashData(seed));
        }
        return gear;
    }

    /// <summary>
    /// The length of the first block of <paramref name="data"/>. With less than <see cref="Maximum"/> bytes and no cut in them the answer is 0:
    /// more data is needed, unless <paramref name="isEnd"/> says that there is none.
    /// </summary>
    public static int FindCut(ReadOnlySpan<byte> data, bool isEnd)
    {
        if (data.Length > Minimum)
        {
            ref var gear = ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(Gear);
            var hash = 0UL;
            var position = Minimum;
            var normal = Math.Min(Normal, data.Length);
            for (; position < normal; position++)
            {
                hash = (hash << 1) + System.Runtime.CompilerServices.Unsafe.Add(ref gear, data[position]);
                if ((hash & EarlyMask) == 0) return position + 1;
            }
            var end = Math.Min(Maximum, data.Length);
            for (; position < end; position++)
            {
                hash = (hash << 1) + System.Runtime.CompilerServices.Unsafe.Add(ref gear, data[position]);
                if ((hash & LateMask) == 0) return position + 1;
            }
            if (end == Maximum) return Maximum;
        }
        return isEnd ? data.Length : 0;
    }
}
