using System.Runtime.InteropServices;
using Unity.Mathematics;

namespace VoxelTear.Core
{
    /// <summary>
    /// 64-байтная битовая маска занятости брика 8x8x8 (одна кэш-линия CPU).
    /// Words[z] — Z-срез; внутри слова bit = y + (x &lt;&lt; 3). На GPU читается как 8 x uint2.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct BrickOccupancy64
    {
        public fixed ulong Words[8];

        public bool GetBit(int x, int y, int z) => ((Words[z] >> (y + (x << 3))) & 1UL) != 0;

        public bool GetBit(int3 v) => GetBit(v.x, v.y, v.z);

        public void SetBit(int x, int y, int z, bool solid)
        {
            ulong mask = 1UL << (y + (x << 3));
            if (solid) Words[z] |= mask;
            else       Words[z] &= ~mask;
        }

        public void SetBit(int3 v, bool solid) => SetBit(v.x, v.y, v.z, solid);

        public bool IsEmpty()
        {
            ulong any = Words[0] | Words[1] | Words[2] | Words[3] |
                        Words[4] | Words[5] | Words[6] | Words[7];
            return any == 0UL;
        }

        public bool IsFull()
        {
            ulong all = Words[0] & Words[1] & Words[2] & Words[3] &
                        Words[4] & Words[5] & Words[6] & Words[7];
            return all == ulong.MaxValue;
        }

        public int PopCount()
        {
            return math.countbits(Words[0]) + math.countbits(Words[1]) +
                   math.countbits(Words[2]) + math.countbits(Words[3]) +
                   math.countbits(Words[4]) + math.countbits(Words[5]) +
                   math.countbits(Words[6]) + math.countbits(Words[7]);
        }

        public void Clear()
        {
            for (int i = 0; i < 8; i++) Words[i] = 0UL;
        }

        public void Fill()
        {
            for (int i = 0; i < 8; i++) Words[i] = ulong.MaxValue;
        }

        /// <summary>Вертикальное замыкание связности внутри колонок Z-среза (см. VoxelBitMath.ExpandColumnY).</summary>
        public static ulong ExpandColumnYInZSlice(ulong visitedSlice, ulong solidSlice) =>
            VoxelBitMath.ExpandColumnY(visitedSlice, solidSlice);
    }

    /// <summary>512 байт: ID материала на воксель, 4 вокселя упакованы в uint (формат GPU SSBO).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct BrickMaterials512
    {
        public fixed uint PackedMat[128];

        public byte GetMaterial(int x, int y, int z) => Get(VoxelBitMath.BitIndex(x, y, z));

        public void SetMaterial(int x, int y, int z, byte matId) => Set(VoxelBitMath.BitIndex(x, y, z), matId);

        public byte Get(int index)
        {
            uint word = PackedMat[index >> 2];
            return (byte)((word >> ((index & 3) << 3)) & 0xFFu);
        }

        public void Set(int index, byte value)
        {
            int wIdx = index >> 2;
            int shift = (index & 3) << 3;
            PackedMat[wIdx] = (PackedMat[wIdx] & ~(0xFFu << shift)) | ((uint)value << shift);
        }

        public void Clear()
        {
            for (int i = 0; i < 128; i++) PackedMat[i] = 0u;
        }
    }

    /// <summary>
    /// Накопленный урон (0 = целый, 255 = разрушен), 1 байт на воксель.
    /// Выделяется лениво: у неповреждённых бриков индекс урона равен VoxelArena.EmptyHandle.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct BrickDamage512
    {
        public fixed uint PackedDmg[128];

        public byte GetDamage(int x, int y, int z) => Get(VoxelBitMath.BitIndex(x, y, z));

        public void SetDamage(int x, int y, int z, byte value) => Set(VoxelBitMath.BitIndex(x, y, z), value);

        public byte Get(int index)
        {
            uint word = PackedDmg[index >> 2];
            return (byte)((word >> ((index & 3) << 3)) & 0xFFu);
        }

        public void Set(int index, byte value)
        {
            int wIdx = index >> 2;
            int shift = (index & 3) << 3;
            PackedDmg[wIdx] = (PackedDmg[wIdx] & ~(0xFFu << shift)) | ((uint)value << shift);
        }

        public void Clear()
        {
            for (int i = 0; i < 128; i++) PackedDmg[i] = 0u;
        }
    }
}
