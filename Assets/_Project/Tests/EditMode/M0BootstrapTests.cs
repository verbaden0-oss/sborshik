using NUnit.Framework;
using Unity.Burst;
using Unity.Entities;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using VoxelTear.Editor;

namespace VoxelTear.Tests.EditMode
{
    public struct M0TestData : IComponentData
    {
        public int Value;
    }

    /// <summary>Критерии перехода M0 -> M1 (см. Docs/00_MASTER_ROADMAP.md, этап M0).</summary>
    public class M0BootstrapTests
    {
        [Test]
        public void TestRunner_Works()
        {
            Assert.Pass();
        }

        [Test]
        public void Burst_IsEnabled()
        {
            Assert.IsTrue(BurstCompiler.IsEnabled, "Burst отключён: Jobs > Burst > Enable Compilation.");
        }

        [Test]
        public void Entities_WorldCreatesAndReadsEntity()
        {
            using var world = new World("M0 Test World");
            var em = world.EntityManager;

            var e = em.CreateEntity(typeof(M0TestData));
            em.SetComponentData(e, new M0TestData { Value = 42 });

            Assert.AreEqual(42, em.GetComponentData<M0TestData>(e).Value);
        }

        [Test]
        public void Urp_VoxelAssetIsActivePipeline()
        {
            var active = GraphicsSettings.defaultRenderPipeline as UniversalRenderPipelineAsset;
            Assert.IsNotNull(active, "Активный пайплайн не URP. Запустите VoxelTear/Bootstrap Project (M0).");
            Assert.AreEqual(ProjectBootstrap.PipelineAssetPath, AssetDatabase.GetAssetPath(active));
        }

        [Test]
        public void Urp_PipelineAssetSettings()
        {
            var asset = AssetDatabase.LoadAssetAtPath<UniversalRenderPipelineAsset>(ProjectBootstrap.PipelineAssetPath);
            Assert.IsNotNull(asset);
            var so = new SerializedObject(asset);

            Assert.IsTrue(Prop(so, "m_UseSRPBatcher").boolValue, "SRP Batcher выключен");
            Assert.IsTrue(Prop(so, "m_SoftShadowsSupported").boolValue, "Soft Shadows выключены");
            Assert.AreEqual(ProjectBootstrap.ShadowCascades, Prop(so, "m_ShadowCascadeCount").intValue);
            Assert.GreaterOrEqual(Prop(so, "m_MainLightShadowmapResolution").intValue, ProjectBootstrap.MainLightShadowmapRes);
        }

        [Test]
        public void Urp_RendererHasDepthPrimingDisabled()
        {
            var data = AssetDatabase.LoadAssetAtPath<UniversalRendererData>(ProjectBootstrap.RendererDataPath);
            Assert.IsNotNull(data);
            var so = new SerializedObject(data);

            Assert.AreEqual(ProjectBootstrap.DepthPrimingDisabled, Prop(so, "m_DepthPrimingMode").intValue,
                "Depth Priming должен быть Disabled: Raymarching пишет SV_Depth.");
        }

        [Test]
        public void Scene_DemolitionSandboxExistsAndIsInBuild()
        {
            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<SceneAsset>(ProjectBootstrap.MainScenePath));
            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<SceneAsset>(ProjectBootstrap.SubScenePath));

            bool inBuild = false;
            foreach (var s in EditorBuildSettings.scenes)
                inBuild |= s.path == ProjectBootstrap.MainScenePath && s.enabled;
            Assert.IsTrue(inBuild, "DemolitionSandbox не добавлена в Build Settings");
        }

        [TestCase(ProjectBootstrap.WorkshopScenePath)]
        [TestCase(ProjectBootstrap.MainScenePath)]
        [TestCase(ProjectBootstrap.BenchmarkScenePath)]
        public void AllSerializedScriptsResolveAndEntriesAreUnique(string path) =>
            WorkshopValidation.CheckScene(path);

        [Test]
        public void RenderSettingsResolveToRealTypeAndUsableShader() => WorkshopValidation.CheckRenderResources();

        static SerializedProperty Prop(SerializedObject so, string name)
        {
            var p = so.FindProperty(name);
            Assert.IsNotNull(p, $"Свойство {name} не найдено на {so.targetObject.GetType().Name}");
            return p;
        }
    }
}
