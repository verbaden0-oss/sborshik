using System;
using Unity.Mathematics;

namespace VoxelTear.Sandbox
{
    /// <summary>Канонический знак мастерской: координаты от нижнего левого угла секции.</summary>
    public static class SignPattern
    {
        public const int Width = 7, Height = 9, Count = 3;
        static readonly string[][] Glyphs =
        {
            new[] { "#######", "##...##", "##...##", "##...##", "##...##", "##...##", "##...##", "##...##", "##...##" },
            new[] { "#######", "##.....", "##.....", "##.....", "######.", "##.....", "##.....", "##.....", "#######" },
            new[] { "##...##", "##...##", "##...##", "##...##", ".######", ".....##", ".....##", ".....##", ".....##" }
        };
        static readonly ulong[] Masks = BuildMasks();
        public static int Total { get; } = math.countbits(Masks[0]) + math.countbits(Masks[1]) + math.countbits(Masks[2]);

        public static bool IsMarked(int slot, int x, int y) =>
            (uint)slot < Count && (uint)x < Width && (uint)y < Height && (Masks[slot] & Bit(x, y)) != 0;

        internal static ulong Mask(int slot) => Masks[slot];
        internal static ulong Bit(int x, int y) => 1ul << (x + y * Width);

        static ulong[] BuildMasks()
        {
            var masks = new ulong[Count];
            if (Glyphs.Length != Count) throw new InvalidOperationException("Вывеска: неверное число секций.");
            for (int slot = 0; slot < Count; slot++)
            {
                var glyph = Glyphs[slot];
                if (glyph.Length != Height) throw new InvalidOperationException("Вывеска: неверная высота секции.");
                for (int y = 0; y < Height; y++)
                {
                    string row = glyph[Height - 1 - y];
                    if (row.Length != Width) throw new InvalidOperationException("Вывеска: неверная ширина секции.");
                    for (int x = 0; x < Width; x++)
                        if (row[x] == '#') masks[slot] |= Bit(x, y);
                }
                if (masks[slot] == 0) throw new InvalidOperationException("Вывеска: пустая секция.");
            }
            return masks;
        }
    }

    /// <summary>Неизменяемый отпечаток: одна маска на авторскую секцию, без ссылок на ECS тела.</summary>
    public sealed class SignPrint
    {
        readonly ulong m_First, m_Second, m_Third;
        readonly byte m_Seated, m_Replacements;
        public int AttemptId { get; }
        public Guid AttemptKey { get; }
        internal byte SeatedMask => m_Seated;
        internal byte ReplacementMask => m_Replacements;
        internal ulong Cells(int slot) => slot == 0 ? m_First : slot == 1 ? m_Second : m_Third;
        public int Original { get; }
        public int Total => SignPattern.Total;
        public bool Complete => m_Seated == 0b111;
        public bool WithoutLoss => Complete && Original == Total;
        public bool Excellent => Complete && Original * 100L >= Total * 95L;

        internal SignPrint(int attempt, byte seated, byte replacements, ulong first, ulong second, ulong third, Guid attemptKey = default)
        {
            AttemptId = attempt;
            AttemptKey = attemptKey;
            m_Seated = (byte)(seated & 0b111);
            m_Replacements = (byte)(m_Seated & replacements);
            m_First = Accept(0, first);
            m_Second = Accept(1, second);
            m_Third = Accept(2, third);
            Original = math.countbits(m_First) + math.countbits(m_Second) + math.countbits(m_Third);
        }

        public bool IsSeated(int slot) => (uint)slot < SignPattern.Count && (m_Seated & (1 << slot)) != 0;
        public bool IsReplacement(int slot) => (uint)slot < SignPattern.Count && (m_Replacements & (1 << slot)) != 0;
        ulong Accept(int slot, ulong cells) =>
            IsSeated(slot) && !IsReplacement(slot) ? cells & SignPattern.Mask(slot) : 0;

        public bool Authentic(int slot, int x, int y) => SignPattern.IsMarked(slot, x, y) &&
            ((slot == 0 ? m_First : slot == 1 ? m_Second : m_Third) & SignPattern.Bit(x, y)) != 0;
    }
}
