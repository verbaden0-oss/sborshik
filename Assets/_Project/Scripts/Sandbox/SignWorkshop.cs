using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Physics;
using Unity.Transforms;
using VoxelTear.Core;
using VoxelTear.ECS;
using VoxelTear.ECS.Components;
using VoxelTear.Gameplay;
using VoxelTear.Rendering;
using static VoxelTear.Core.VoxelMaterialIds;

namespace VoxelTear.Sandbox
{
    /// <summary>
    /// Изолированная площадка. Разбор лотка переносит клетки и сколы один к одному.
    /// Свободное дробление секций отключено: у каждой до конца попытки один носитель.
    /// </summary>
    public sealed class SignWorkshop : IDisposable
    {
        const float Unit = 0.082f;
        const VoxelVolumeFlags Fixed = VoxelVolumeFlags.IsAnchored | VoxelVolumeFlags.PreciseCollider;
        const VoxelVolumeFlags Mobile = VoxelVolumeFlags.PreciseCollider;
        const byte Relief = HardWood;
        static readonly int3 TileSize = new int3(SignPattern.Width, SignPattern.Height, 2);
        static readonly int3 TraySize = new int3((SignPattern.Width + 1) * SignPattern.Count - 1, SignPattern.Height + 1, 3);
        static readonly float3 Origin = new float3(74, 0, 0);

        public static float3 StartPosition => Origin + new float3(0, 1.05f, 2.13f);
        public float3 StoragePoint => Origin + new float3(0, 0.905f + TraySize.y * Unit * 0.5f, 4.45f);
        public float3 TrayDockPoint => Origin + new float3(0, 0.905f + TraySize.y * Unit * 0.5f, -4.45f);
        public float3 TablePoint => TrayDockPoint;
        public float3 WidePoint => Origin + new float3(-6.05f, 1.50f, 0.47f);
        public float3 ShortPoint => Origin + new float3(0, 1.68f, 0.3f);
        public Entity Tray { get; private set; }
        public Entity Cover { get; private set; }
        public Entity WideGate { get; private set; }
        Entity m_GateBody;
        public bool Unlocked { get; private set; }
        public bool GateOpen { get; private set; }
        public int AttemptId { get; }
        public Guid AttemptKey { get; }

        readonly FpsPlayerController m_Player;
        readonly World m_World;
        readonly Entity m_PlayerEntity;
        readonly List<Entity> m_Owned = new List<Entity>(24);
        readonly Entity[] m_Sections = new Entity[SignPattern.Count];
        byte m_Seated, m_Replacements;
        bool m_Separated, m_Disposed;
        EntityManager EM => m_World.EntityManager;

        public int SeatedCount => (Seated(0) ? 1 : 0) + (Seated(1) ? 1 : 0) + (Seated(2) ? 1 : 0);
        public Entity SectionEntity(int slot) => ValidSlot(slot) ? (m_Separated ? m_Sections[slot] : Tray) : Entity.Null;
        public int3 SectionOrigin(int slot) => m_Separated ? int3.zero : Offset(slot);
        static int3 Offset(int slot) => new int3(slot * (SignPattern.Width + 1), 1, 0);
        static float3 OffsetMeters(int slot) => ((float3)Offset(slot) + ((float3)TileSize - TraySize) * 0.5f) * Unit;
        public float3 DockPoint(int slot) => TrayDockPoint + OffsetMeters(slot);

        internal SignWorkshop(FpsPlayerController player, int attemptId)
        {
            m_Player = player;
            m_World = player.Simulation;
            m_PlayerEntity = player.Player;
            AttemptId = attemptId;
            AttemptKey = Guid.NewGuid();
            try { Spawn(); }
            catch { Dispose(); throw; }
        }

        void Spawn()
        {
            BuildRoom();
            Tray = New(TraySize, Unit, Fixed, StoragePoint, quaternion.identity, true);
            EM.AddComponent<UprightCarry>(Tray);
            var writer = VoxelVolumeFactory.BeginWrite(EM, Tray);
            writer.FillBox(int3.zero, new int3(TraySize.x, 1, TraySize.z), SoftWood);
            for (int slot = 0; slot < SignPattern.Count; slot++) FillTile(ref writer, slot, Offset(slot), false);
            writer.End();
            Cover = New(new int3(TraySize.x, 3, 2), Unit, Fixed | VoxelVolumeFlags.NoCollider,
                StoragePoint + new float3(0, 0.31f, -0.185f), quaternion.identity, true);
            writer = VoxelVolumeFactory.BeginWrite(EM, Cover);
            for (int i = 0; i < SignPattern.Count; i++)
            {
                int x = Offset(i).x + 2;
                writer.FillBox(new int3(x, 0, 0), new int3(x + 3, 3, 2), SoftWood);
            }
            writer.End();
        }

        void BuildRoom()
        {
            var floor = New(new int3(180, 2, 180), 0.10f, Fixed | VoxelVolumeFlags.IsStaticTerrain,
                Origin + new float3(-9, -0.2f, -9), quaternion.identity, false);
            var grid = VoxelVolumeFactory.BeginWrite(EM, floor);
            grid.FillBox(int3.zero, grid.VoxelDims, BedrockAnchor);
            // Дорожки без выступов: светлая к створке, кирпичная к галерее.
            grid.FillBox(new int3(20, 1, 30), new int3(38, 2, 145), Concrete);
            grid.FillBox(new int3(87, 1, 35), new int3(93, 2, 143), Brick);
            grid.FillBox(new int3(35, 1, 48), new int3(108, 2, 55), Concrete);
            grid.End();

            Box(-9, 0, -9, 3, 31, 180, BedrockAnchor);
            Box(8.7f, 0, -9, 3, 31, 180, BedrockAnchor);
            Box(-8.7f, 0, 8.7f, 174, 31, 3, BedrockAnchor);
            Box(-8.7f, 0, -9, 174, 31, 3, BedrockAnchor);
            Box(-8.7f, 0, -0.2f, 10, 29, 5, Concrete);
            Box(-4.4f, 0, -0.2f, 38, 29, 5, Concrete);
            Box(0.6f, 0, -0.2f, 81, 29, 5, Concrete);
            Box(-0.6f, 2.2f, -0.2f, 12, 7, 5, HardWood);
            Box(-1.8f, 0, -4.95f, 36, 9, 10, HardWood);
            Box(-1.3f, 0, 4.05f, 26, 9, 8, HardWood);
            Box(-1.3f, 0.9f, 4.76f, 26, 2, 2, BedrockAnchor);
            Box(1.6f, 0, 6.4f, 24, 9, 8, HardWood);
            m_GateBody = Box(-7.7f, 0, 0.02f, 33, 18, 3, HardWood);
            WideGate = New(new int3(3, 4, 2), 0.1f, Fixed | VoxelVolumeFlags.NoCollider, WidePoint, quaternion.identity, true);
            var latch = VoxelVolumeFactory.BeginWrite(EM, WideGate);
            latch.FillBox(int3.zero, latch.VoxelDims, SoftWood);
            latch.End();
        }

        Entity Box(float x, float y, float z, int sx, int sy, int sz, byte material)
        {
            var e = New(new int3(sx, sy, sz), 0.10f, Fixed | VoxelVolumeFlags.IsStaticTerrain,
                Origin + new float3(x, y, z), quaternion.identity, false);
            var writer = VoxelVolumeFactory.BeginWrite(EM, e);
            writer.FillBox(int3.zero, writer.VoxelDims, material);
            writer.End();
            return e;
        }

        Entity New(int3 size, float unit, VoxelVolumeFlags flags, float3 p, quaternion q, bool centered)
        {
            var em = EM;
            Entity e = centered ? VoxelVolumeFactory.CreateCenteredVolume(em, size, unit, flags, p, q) :
                VoxelVolumeFactory.CreateVolume(em, size, unit, flags, p, q, float3.zero);
            m_Owned.Add(e);
            VoxelRenderResources.AddRenderComponents(em, e);
            return e;
        }

        static void FillTile(ref VoxelVolumeWriter writer, int slot, int3 at, bool replacement)
        {
            writer.FillBox(at + new int3(0, 0, 1), at + TileSize, replacement ? Concrete : SoftWood);
            for (int y = 0; y < SignPattern.Height; y++)
            for (int x = 0; x < SignPattern.Width; x++)
                if (SignPattern.IsMarked(slot, x, y) && (!replacement || (x + y) % 3 == 0))
                    writer.Set(at + new int3(x, y, 0), replacement ? Brick : Relief);
        }

        bool Active(Entity e) => Cells(e) > 0;
        int Cells(Entity e) => EM.HasComponent<VoxelVolumeHeader>(e) ? EM.GetComponentData<VoxelVolumeHeader>(e).ActiveVoxelCount : 0;
        static bool ValidSlot(int i) => (uint)i < SignPattern.Count;
        public bool Ready
        {
            get
            {
                if (m_Disposed || m_Player.Simulation == null || !m_Player.Simulation.IsCreated) return false;
                var em = EM;
                foreach (var e in m_Owned)
                    if (em.HasComponent<VoxelVolumeHeader>(e) &&
                        (em.IsComponentEnabled<VoxelColliderDirty>(e) || em.IsComponentEnabled<VoxelGpuDirty>(e))) return false;
                return true;
            }
        }

        internal void Tick()
        {
            if (m_Disposed) return;
            if (!Unlocked && Cells(Cover) <= 5)
            {
                Unlocked = true;
                Destroy(Cover);
                Cover = Entity.Null;
                SetAnchored(Tray, false);
            }
            if (!GateOpen && Cells(WideGate) <= 6)
            {
                GateOpen = true;
                Destroy(WideGate);
                Destroy(m_GateBody);
                WideGate = Entity.Null;
            }
            for (int i = 0; i < SignPattern.Count; i++)
            {
                if ((m_Seated & (1 << i)) == 0 || Seated(i)) continue;
                if (!m_Separated)
                {
                    m_Seated = 0;
                    SetAnchored(Tray, false);
                    break;
                }
                m_Seated &= (byte)~(1 << i);
                SetAnchored(m_Sections[i], false);
            }
        }

        public bool IsReplacement(int slot) => ValidSlot(slot) && (m_Replacements & (1 << slot)) != 0;
        public bool Seated(int slot) => ValidSlot(slot) && (m_Seated & (1 << slot)) != 0 &&
            (IsReplacement(slot) ? Active(SectionEntity(slot)) : OriginalCells(slot) != 0);

        public bool CanReplace(int slot) => !m_Disposed && ValidSlot(slot) && !Seated(slot) &&
            (m_Separated || !Active(Tray)) && (!IsReplacement(slot) ? OriginalCells(slot) == 0 : !Active(m_Sections[slot]));

        ulong OriginalCells(int slot)
        {
            Entity e = SectionEntity(slot);
            if (!Active(e) || IsReplacement(slot)) return 0;
            var em = EM;
            em.CompleteAllTrackedJobs();
            var h = em.GetComponentData<VoxelVolumeHeader>(e);
            var arena = VoxelVolumeFactory.GetArena(em);
            int3 start = SectionOrigin(slot);
            ulong present = 0;
            for (int y = 0; y < SignPattern.Height; y++)
            for (int x = 0; x < SignPattern.Width; x++)
                if (SignPattern.IsMarked(slot, x, y) &&
                    arena.GetMaterial(h.ArenaMacroOffset, h.BrickDims, start + new int3(x, y, 0)) == Relief)
                    present |= SignPattern.Bit(x, y);
            return present;
        }

        public SignPrint Snapshot()
        {
            byte seated = 0;
            for (int slot = 0; slot < SignPattern.Count; slot++) if (Seated(slot)) seated |= (byte)(1 << slot);
            return new SignPrint(AttemptId, seated, m_Replacements, OriginalCells(0), OriginalCells(1), OriginalCells(2), AttemptKey);
        }

        public bool TryReleaseTray()
        {
            if (m_Disposed || !Unlocked || m_Separated || m_Seated != 0 || !Active(Tray) ||
                !EM.HasComponent<PhysicsVelocity>(Tray) || Held() == Tray || !Near(Pose(Tray).Position, 3f)) return false;
            var em = EM;
            em.CompleteAllTrackedJobs();
            var oldPose = Pose(Tray);
            var oldHeader = em.GetComponentData<VoxelVolumeHeader>(Tray);
            var arena = VoxelVolumeFactory.GetArena(em);
            for (int slot = 0; slot < SignPattern.Count; slot++)
            {
                var body = New(TileSize, Unit, Mobile, oldPose.TransformPoint(OffsetMeters(slot)), oldPose.Rotation, true);
                em.AddComponent<UprightCarry>(body);
                var writer = VoxelVolumeFactory.BeginWrite(em, body);
                var dest = em.GetComponentData<VoxelVolumeHeader>(body);
                int3 oldOrigin = Offset(slot);
                for (int z = 0; z < TileSize.z; z++)
                for (int y = 0; y < TileSize.y; y++)
                for (int x = 0; x < TileSize.x; x++)
                {
                    var local = new int3(x, y, z);
                    var src = oldOrigin + local;
                    byte material = arena.GetMaterial(oldHeader.ArenaMacroOffset, oldHeader.BrickDims, src);
                    if (material == Air) continue;
                    writer.Set(local, material);
                    CopyWear(arena, oldHeader, dest, src, local);
                }
                writer.End();
                m_Sections[slot] = body;
            }
            DropHands(Tray);
            Destroy(Tray);
            Tray = Entity.Null;
            m_Separated = true;
            return true;
        }

        static void CopyWear(VoxelArena arena, VoxelVolumeHeader source, VoxelVolumeHeader target, int3 src, int3 dst)
        {
            uint from = arena.GetMacroSlot(VoxelBitMath.MacroIndex(source.ArenaMacroOffset, source.BrickDims, src >> 3));
            if (from == VoxelArena.EmptyHandle || !arena.HasDamage((int)from)) return;
            byte wear = arena.GetOrCreateDamage((int)from).Get(VoxelBitMath.BitIndex(src.x & 7, src.y & 7, src.z & 7));
            if (wear == 0) return;
            uint to = arena.GetMacroSlot(VoxelBitMath.MacroIndex(target.ArenaMacroOffset, target.BrickDims, dst >> 3));
            arena.GetOrCreateDamage((int)to).Set(VoxelBitMath.BitIndex(dst.x & 7, dst.y & 7, dst.z & 7), wear);
        }

        public bool AtTable => !m_Disposed && Near(TablePoint, 3.65f);

        public bool TryPlace(Entity entity)
        {
            if (m_Disposed || !Unlocked || !AtTable || entity == Entity.Null || !Active(entity) || Held() != entity) return false;
            var t = Pose(entity);
            float3 face = math.rotate(t.Rotation, math.forward());
            float2 flat = math.normalizesafe(face.xz, new float2(0, 1));
            if (flat.y < 0.65f || math.rotate(t.Rotation, math.up()).y < 0.70f) return false;
            if (!m_Separated)
            {
                if (entity != Tray || !GateOpen || m_Seated != 0 || math.distance(t.Position, TrayDockPoint) > 0.95f) return false;
                for (int slot = 0; slot < SignPattern.Count; slot++) if (OriginalCells(slot) == 0) return false;
                m_Seated = 0b111;
                Dock(entity, TrayDockPoint);
                return true;
            }
            for (int slot = 0; slot < SignPattern.Count; slot++)
            {
                if (entity != m_Sections[slot] || Seated(slot) || (!IsReplacement(slot) && OriginalCells(slot) == 0) ||
                    math.distance(t.Position, DockPoint(slot)) > 0.58f) continue;
                m_Seated |= (byte)(1 << slot);
                Dock(entity, DockPoint(slot));
                return true;
            }
            return false;
        }

        void Dock(Entity e, float3 position)
        {
            DropHands(e);
            Move(e, position);
            SetAnchored(e, true);
        }

        public bool TryUnseat(Entity e)
        {
            if (m_Disposed || !AtTable || e == Entity.Null || !Active(e)) return false;
            if (!m_Separated && e == Tray && m_Seated != 0)
            {
                m_Seated = 0;
                SetAnchored(e, false);
                return true;
            }
            for (int i = 0; i < SignPattern.Count; i++)
                if (m_Separated && e == m_Sections[i] && Seated(i))
                {
                    m_Seated &= (byte)~(1 << i);
                    SetAnchored(e, false);
                    return true;
                }
            return false;
        }

        public bool Recall(int slot)
        {
            if (m_Disposed || !ValidSlot(slot) || Seated(slot)) return false;
            Entity e = SectionEntity(slot);
            if (!Active(e) || (!m_Separated && !Unlocked) ||
                (m_Separated && !IsReplacement(slot) && OriginalCells(slot) == 0)) return false;
            if (!TryReturnPoint(slot, e, out float3 point)) return false;
            DropHands(e);
            if (!m_Separated) m_Seated = 0;
            SetAnchored(e, false);
            Move(e, point);
            return true;
        }

        public bool Replace(int slot)
        {
            if (!CanReplace(slot) || !TryReturnPoint(slot, m_Sections[slot], out float3 point, true)) return false;
            if (!m_Separated) { Destroy(Tray); Tray = Entity.Null; }
            m_Separated = true;
            Entity old = m_Sections[slot];
            if (old != Entity.Null) { DropHands(old); Destroy(old); }
            var body = New(TileSize, Unit, Mobile, point, quaternion.identity, true);
            EM.AddComponent<UprightCarry>(body);
            var writer = VoxelVolumeFactory.BeginWrite(EM, body);
            FillTile(ref writer, slot, int3.zero, true);
            writer.End();
            m_Sections[slot] = body;
            m_Replacements |= (byte)(1 << slot);
            m_Seated &= (byte)~(1 << slot);
            return true;
        }

        bool TryReturnPoint(int slot, Entity moving, out float3 p, bool forceLoose = false)
        {
            bool loose = m_Separated || forceLoose;
            p = loose ? Origin + new float3(1.97f + 0.72f * slot, 0.905f + TileSize.y * Unit * 0.5f, 6.72f) : StoragePoint;
            if (!Occupied(p, moving, loose ? 0.57f : 1.33f)) return true;
            p = Origin + new float3(2.2f + 0.72f * slot, 0.006f + (loose ? TileSize.y : TraySize.y) * Unit * 0.5f, 3.8f);
            return !Occupied(p, moving, loose ? 0.57f : 1.33f);
        }

        bool Occupied(float3 p, Entity moving, float clearance)
        {
            if (Near(p, clearance)) return true;
            for (int i = 0; i < SignPattern.Count; i++)
            {
                var e = SectionEntity(i);
                if (e != moving && Active(e) && math.distancesq(Pose(e).Position, p) < clearance * clearance) return true;
            }
            return false;
        }

        internal void ReturnPlayer()
        {
            float3 p = StartPosition;
            for (int j = 0; j <= SignPattern.Count; j++)
            {
                p = StartPosition + new float3(j * 1.35f, 0, 0);
                bool blocked = false;
                for (int i = 0; i < SignPattern.Count; i++)
                {
                    Entity e = SectionEntity(i);
                    if (Active(e) && math.distancesq(Pose(e).Position.xz, p.xz) < 1.30f * 1.30f) blocked = true;
                }
                if (!blocked) break;
            }
            m_Player.SetHome(p);
            m_Player.Recenter(p);
        }

        Entity Held() => EM.GetComponentData<HeldObject>(m_Player.Player).Target;
        bool Near(float3 p, float radius) => math.distancesq(Pose(m_Player.Player).Position, p) < radius * radius;
        LocalTransform Pose(Entity e) => EM.GetComponentData<LocalTransform>(e);

        void DropHands(Entity e)
        {
            var em = EM;
            if (!em.HasComponent<HeldObject>(m_Player.Player)) return;
            if (Held() == e) em.SetComponentData(m_Player.Player, new HeldObject { Released = true });
            if (!em.HasBuffer<PlacedCharge>(m_Player.Player)) return;
            var placed = em.GetBuffer<PlacedCharge>(m_Player.Player);
            for (int i = placed.Length - 1; i >= 0; i--) if (placed[i].Parent == e) placed.RemoveAt(i);
        }

        void Move(Entity e, float3 p)
        {
            var em = EM;
            em.SetComponentData(e, LocalTransform.FromPosition(p));
            if (em.HasComponent<PhysicsVelocity>(e)) em.SetComponentData(e, default(PhysicsVelocity));
        }

        void SetAnchored(Entity e, bool anchored)
        {
            var em = EM;
            if (!em.HasComponent<VoxelVolumeHeader>(e)) return;
            var h = em.GetComponentData<VoxelVolumeHeader>(e);
            var flags = anchored ? (h.Flags | VoxelVolumeFlags.IsAnchored) : (h.Flags & ~VoxelVolumeFlags.IsAnchored);
            if (flags == h.Flags) return;
            h.Flags = flags;
            em.SetComponentData(e, h);
            em.SetComponentEnabled<VoxelColliderDirty>(e, true);
        }

        void Destroy(Entity e)
        {
            if (EM.HasComponent<VoxelVolumeHeader>(e)) EM.DestroyEntity(e);
            m_Owned.Remove(e);
        }

        public void Dispose()
        {
            if (m_Disposed) return;
            m_Disposed = true;
            if (m_World == null || !m_World.IsCreated) return;
            var em = EM;
            if (em.HasBuffer<PlacedCharge>(m_PlayerEntity)) em.GetBuffer<PlacedCharge>(m_PlayerEntity).Clear();
            foreach (var e in m_Owned) if (em.HasComponent<VoxelVolumeHeader>(e)) em.DestroyEntity(e);
            m_Owned.Clear();
            m_World.GetExistingSystemManaged<MicroDebrisGpuSystem>()?.ClearEffects();
        }
    }
}
