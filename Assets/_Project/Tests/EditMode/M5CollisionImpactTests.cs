using NUnit.Framework;
using Unity.Mathematics;
using VoxelTear.Physics;

namespace VoxelTear.Tests.EditMode
{
    public class M5CollisionImpactTests
    {
        [Test]
        public void Impact_UsesReducedMassAndRejectsStationaryAndNonfiniteInputs()
        {
            Assert.AreEqual(100f, VoxelCollisionImpactSystem.ImpactEnergy(20f, 0.4f, 0.1f));
            Assert.AreEqual(80f, VoxelCollisionImpactSystem.ImpactEnergy(20f, 0.4f, 0f));
            Assert.AreEqual(0f, VoxelCollisionImpactSystem.ImpactEnergy(20f, 0f, 0f));
            Assert.AreEqual(0f, VoxelCollisionImpactSystem.ImpactEnergy(float.PositiveInfinity, 1f, 1f));
        }

        [Test]
        public void Impact_ConcreteAgainstGlassSendsMostEnergyToGlass()
        {
            float2 split = VoxelCollisionImpactSystem.SplitEnergy(100f, 420f, 15f);
            Assert.That(split.x, Is.EqualTo(100f * 15f / 435f).Within(1e-5f));
            Assert.That(split.x + split.y, Is.EqualTo(100f).Within(1e-5f));
            Assert.That(split.y, Is.GreaterThan(95f));
            Assert.AreEqual(new float2(100f, 0f), VoxelCollisionImpactSystem.SplitEnergy(100f, 15f, float.PositiveInfinity));
            Assert.AreEqual(float2.zero, VoxelCollisionImpactSystem.SplitEnergy(100f, float.PositiveInfinity, float.PositiveInfinity));
        }

        [Test]
        public void FollowThrough_LimitsRecoveryAndPreservesAnAlreadyFasterMotion()
        {
            float3 before = new float3(0f, -10f, 0f);
            float3 bounced = new float3(0f, 2f, 0f);
            float3 continued = VoxelImpactFollowThroughSystem.Restore(bounced, before, 1f);
            Assert.That(continued.y, Is.EqualTo(-8.2f).Within(1e-5f));
            float3 accelerated = new float3(0f, -12f, 0f);
            Assert.AreEqual(accelerated, VoxelImpactFollowThroughSystem.Restore(accelerated, before, 1f));
        }
    }
}
