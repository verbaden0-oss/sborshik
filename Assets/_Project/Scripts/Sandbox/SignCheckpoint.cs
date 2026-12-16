using System;
using System.Globalization;
using Unity.Mathematics;
using static VoxelTear.Core.VoxelMaterialIds;

namespace VoxelTear.Sandbox
{
    internal enum SignCheckpointPart : byte { Tray, Section1, Section2, Section3, Cover, GateLatch, GateBody }

    /// <summary>Immutable v1 order record. Only the canonical relief, locks and gate have persistent voxels.</summary>
    internal sealed class SignCheckpoint
    {
        internal const int PartCount = 7;
        internal static readonly string Level = "level=" + WorkshopContent.SignLevelId + ":" +
            WorkshopContent.SignVersion.ToString(CultureInfo.InvariantCulture);
        readonly byte[][] m_Parts = new byte[PartCount][];
        readonly int[] m_Cells = new int[PartCount];
        public Guid Revision { get; }
        public Guid AttemptKey { get; }
        public int AttemptId { get; }
        public bool Separated { get; }
        public bool Unlocked { get; }
        public bool GateOpen { get; }
        public bool Terminal { get; }
        public byte SeatedMask { get; }
        public byte ReplacementMask { get; }
        public bool Valid { get; }

        internal SignCheckpoint(Guid revision, Guid attemptKey, int attemptId, bool separated, bool unlocked, bool gateOpen,
            byte seatedMask, byte replacementMask, byte[][] volumes, bool terminal = false)
        {
            Revision = revision;
            AttemptKey = attemptKey;
            AttemptId = attemptId;
            Separated = separated;
            Unlocked = unlocked;
            GateOpen = gateOpen;
            SeatedMask = seatedMask;
            ReplacementMask = replacementMask;
            Terminal = terminal;
            if (revision == Guid.Empty || attemptKey == Guid.Empty || attemptId <= 0 ||
                seatedMask > 7 || replacementMask > 7 || volumes == null || volumes.Length != PartCount) return;

            for (int i = 0; i < PartCount; i++)
            {
                var source = volumes[i];
                if (source == null) continue;
                var part = (SignCheckpointPart)i;
                var d = Dimensions(part);
                if (terminal || source.Length != 2 * d.x * d.y * d.z) return;
                m_Parts[i] = (byte[])source.Clone();
                var bytes = m_Parts[i];
                for (int z = 0; z < d.z; z++)
                for (int y = 0; y < d.y; y++)
                for (int x = 0; x < d.x; x++)
                {
                    var p = new int3(x, y, z);
                    int index = Index(d, p);
                    byte material = bytes[index], wear = bytes[index + 1];
                    if (material == Air)
                    {
                        if (wear != 0) return;
                        continue;
                    }
                    if (wear == byte.MaxValue || material != AuthoredMaterial(part, p, replacementMask)) return;
                    m_Cells[i]++;
                }
                // All-air grids are represented by absent bodies, never ghosts with empty colliders.
                if (m_Cells[i] == 0) return;
            }

            Valid = terminal
                ? !separated && !unlocked && !gateOpen && seatedMask == 0 && replacementMask == 0
                : ValidTopology();
        }

        public static int3 Dimensions(SignCheckpointPart role) => role switch
        {
            SignCheckpointPart.Tray => new int3(23, 10, 3),
            SignCheckpointPart.Section1 or SignCheckpointPart.Section2 or SignCheckpointPart.Section3 =>
                new int3(SignPattern.Width, SignPattern.Height, 2),
            SignCheckpointPart.Cover => new int3(23, 3, 2),
            SignCheckpointPart.GateLatch => new int3(3, 4, 2),
            SignCheckpointPart.GateBody => new int3(33, 18, 3),
            _ => int3.zero
        };

        public bool Has(SignCheckpointPart part) => (uint)part < PartCount && m_Parts[(int)part] != null;
        public byte Material(SignCheckpointPart part, int3 cell) => Get(part, cell, 0);
        public byte Wear(SignCheckpointPart part, int3 cell) => Get(part, cell, 1);

        byte Get(SignCheckpointPart part, int3 cell, int offset)
        {
            var d = Dimensions(part);
            return Has(part) && math.all(cell >= 0) && math.all(cell < d)
                ? m_Parts[(int)part][Index(d, cell) + offset] : (byte)0;
        }

        internal static int Index(int3 d, int3 p) => 2 * (p.x + d.x * (p.y + d.y * p.z));
        internal static SignCheckpointPart Section(int slot) => (SignCheckpointPart)(slot + 1);
        internal string SerializePart(SignCheckpointPart part) => Has(part) ? Convert.ToBase64String(m_Parts[(int)part]) : "-";
        internal SignCheckpoint AsTerminal() => new SignCheckpoint(Guid.NewGuid(), AttemptKey, AttemptId,
            false, false, false, 0, 0, new byte[PartCount][], terminal: true);

        bool ValidTopology()
        {
            if (Unlocked ? Has(SignCheckpointPart.Cover) : m_Cells[(int)SignCheckpointPart.Cover] <= 5) return false;
            if (GateOpen
                ? Has(SignCheckpointPart.GateLatch) || Has(SignCheckpointPart.GateBody)
                : m_Cells[(int)SignCheckpointPart.GateLatch] <= 6) return false;
            if (SeatedMask != 0 && !Unlocked) return false;
            if (Separated ? Has(SignCheckpointPart.Tray) : ReplacementMask != 0) return false;
            if (!Separated && SeatedMask != 0 && (SeatedMask != 7 || !GateOpen || !Has(SignCheckpointPart.Tray))) return false;
            for (int slot = 0; slot < SignPattern.Count; slot++)
            {
                var part = Section(slot);
                bool replaced = (ReplacementMask & (1 << slot)) != 0;
                if (!Separated && Has(part)) return false;
                if (Separated && !Unlocked && Has(part) && !replaced) return false;
                if ((SeatedMask & (1 << slot)) == 0) continue;
                if (replaced)
                {
                    if (!Has(part)) return false;
                    continue;
                }
                if (!ContainsRelief(slot)) return false;
            }
            return true;
        }

        bool ContainsRelief(int slot)
        {
            var part = Separated ? Section(slot) : SignCheckpointPart.Tray;
            var offset = Separated ? int3.zero : new int3(slot * (SignPattern.Width + 1), 1, 0);
            for (int y = 0; y < SignPattern.Height; y++)
            for (int x = 0; x < SignPattern.Width; x++)
                if (SignPattern.IsMarked(slot, x, y) && Material(part, offset + new int3(x, y, 0)) == HardWood) return true;
            return false;
        }

        static byte AuthoredMaterial(SignCheckpointPart part, int3 cell, byte replacements)
        {
            int slot;
            switch (part)
            {
                case SignCheckpointPart.Tray:
                    if (cell.y == 0) return SoftWood;
                    slot = cell.x / (SignPattern.Width + 1);
                    cell.x %= SignPattern.Width + 1;
                    cell.y--;
                    if (cell.x >= SignPattern.Width || cell.z >= 2) return Air;
                    break;
                case SignCheckpointPart.Section1:
                case SignCheckpointPart.Section2:
                case SignCheckpointPart.Section3: slot = (int)part - 1; break;
                case SignCheckpointPart.Cover:
                    int x = cell.x % (SignPattern.Width + 1);
                    return x >= 2 && x < 5 ? SoftWood : Air;
                case SignCheckpointPart.GateLatch: return SoftWood;
                case SignCheckpointPart.GateBody: return HardWood;
                default: return Air;
            }
            bool replaced = (replacements & (1 << slot)) != 0;
            if (cell.z == 1) return replaced ? Concrete : SoftWood;
            return SignPattern.IsMarked(slot, cell.x, cell.y) && (!replaced || (cell.x + cell.y) % 3 == 0)
                ? replaced ? Brick : HardWood : Air;
        }
    }
}
