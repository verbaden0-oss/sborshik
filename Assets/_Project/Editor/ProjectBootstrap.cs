using System;
using System.IO;
using Unity.Scenes;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace VoxelTear.Editor
{
    /// <summary>
    /// M0: воспроизводимая настройка проекта (URP-ассеты, сцена с SubScene, параметры редактора/плеера).
    /// Идемпотентна: существующие ассеты не пересоздаются, а только донастраиваются.
    ///
    /// Запуск:
    ///  - автоматически при первом открытии проекта (если ассетов ещё нет);
    ///  - меню VoxelTear/Bootstrap Project (M0);
    ///  - batchmode: Unity.exe -batchmode -projectPath . -executeMethod VoxelTear.Editor.ProjectBootstrap.Run -quit
    /// </summary>
    [InitializeOnLoad]
    public static class ProjectBootstrap
    {
        public const string SettingsDir       = "Assets/_Project/Settings";
        public const string ScenesDir         = "Assets/_Project/Scenes";
        public const string PipelineAssetPath = SettingsDir + "/URP_VoxelAsset.asset";
        public const string RendererDataPath  = SettingsDir + "/URP_VoxelRenderer.asset";
        public const string MainScenePath     = ScenesDir + "/DemolitionSandbox.unity";
        public const string WorkshopScenePath = ScenesDir + "/Workshop.unity";
        public const string SubScenePath      = ScenesDir + "/DemolitionSandbox_World.unity";
        public const string BenchmarkScenePath = ScenesDir + "/M2_RenderBenchmark.unity";

        public const string MaterialsDir      = "Assets/_Project/Materials";
        public const string ResourcesDir      = "Assets/_Project/Resources";
        public const string VoxelMaterialPath = MaterialsDir + "/VoxelObbRaymarch.mat";
        public const string RenderSettingsPath = ResourcesDir + "/" + VoxelTear.Rendering.VoxelRenderSettings.ResourcePath + ".asset";
        public const string VoxelShaderName   = "VoxelTear/VoxelObbRaymarch";
        public const string ScatterComputePath = "Assets/_Project/Shaders/ScatterDirtyBricks.compute";

        // Значения enum'ов URP, записываемые через SerializedObject
        // (так скрипт не зависит от того, публичны ли сеттеры в конкретной версии URP).
        public const int RenderingModeForwardPlus = 2; // RenderingMode: Forward=0, Deferred=1, ForwardPlus=2
        public const int DepthPrimingDisabled     = 0; // DepthPrimingMode: Disabled=0, Auto=1, Forced=2
        public const int MainLightShadowmapRes    = 2048;
        public const int ShadowCascades           = 4;
        public const float ShadowDistance         = 120f;

        const int ActiveInputHandlerNewSystem = 1; // 0 = старый Input Manager, 1 = Input System, 2 = оба

        static ProjectBootstrap()
        {
            if (Application.isBatchMode)
                return;

            EditorApplication.delayCall += () =>
            {
                if (!File.Exists(PipelineAssetPath) || !File.Exists(MainScenePath) ||
                    !File.Exists(RenderSettingsPath) || !File.Exists(BenchmarkScenePath))
                    Run();
            };
        }

        [MenuItem("VoxelTear/Bootstrap Project (M0)")]
        public static void Run()
        {
            if (!Application.isBatchMode && !EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo())
                return;

            EnsureFolder(SettingsDir);
            EnsureFolder(ScenesDir);
            EnsureFolder(MaterialsDir);
            EnsureFolder(ResourcesDir);

            var pipeline = EnsurePipelineAsset();
            AssignPipeline(pipeline);
            ConfigureEditorAndPlayer();
            EnsureScenes();
            AssetDatabase.SaveAssets();

            // M2: зависит от компиляции шейдеров; при ошибке шаги M0 выше уже сохранены.
            EnsureRenderAssets();
            EnsureBenchmarkScene();
            if (!Application.isBatchMode)
                EditorSceneManager.OpenScene(File.Exists(WorkshopScenePath) ? WorkshopScenePath : MainScenePath, OpenSceneMode.Single);

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();
            Debug.Log("[VoxelTear] M0 bootstrap complete: URP assets, DemolitionSandbox scene and project settings are ready.");
        }

        // ------------------------------------------------------------------ URP

        static UniversalRenderPipelineAsset EnsurePipelineAsset()
        {
            var rendererData = AssetDatabase.LoadAssetAtPath<UniversalRendererData>(RendererDataPath);
            if (rendererData == null)
            {
                rendererData = ScriptableObject.CreateInstance<UniversalRendererData>();
                AssetDatabase.CreateAsset(rendererData, RendererDataPath);
            }

            var rso = new SerializedObject(rendererData);
            SetInt(rso, "m_RenderingMode", RenderingModeForwardPlus);
            // Обязательно: шейдер Raymarching пишет SV_Depth, Depth Priming это ломает.
            SetInt(rso, "m_DepthPrimingMode", DepthPrimingDisabled);
            rso.ApplyModifiedPropertiesWithoutUndo();
            EditorUtility.SetDirty(rendererData);

            var pipeline = AssetDatabase.LoadAssetAtPath<UniversalRenderPipelineAsset>(PipelineAssetPath);
            if (pipeline == null)
            {
                pipeline = UniversalRenderPipelineAsset.Create(rendererData);
                AssetDatabase.CreateAsset(pipeline, PipelineAssetPath);
            }

            var pso = new SerializedObject(pipeline);
            SetBool (pso, "m_UseSRPBatcher", true);
            SetBool (pso, "m_RequireDepthTexture", true);
            SetBool (pso, "m_MainLightShadowsSupported", true);
            SetBool (pso, "m_SoftShadowsSupported", true);
            SetInt  (pso, "m_MainLightShadowmapResolution", MainLightShadowmapRes);
            SetInt  (pso, "m_ShadowCascadeCount", ShadowCascades);
            SetFloat(pso, "m_ShadowDistance", ShadowDistance);
            pso.ApplyModifiedPropertiesWithoutUndo();
            EditorUtility.SetDirty(pipeline);

            return pipeline;
        }

        static void AssignPipeline(RenderPipelineAsset pipeline)
        {
            GraphicsSettings.defaultRenderPipeline = pipeline;

            int current = QualitySettings.GetQualityLevel();
            for (int i = 0; i < QualitySettings.names.Length; i++)
            {
                QualitySettings.SetQualityLevel(i, false);
                QualitySettings.renderPipeline = pipeline;
            }
            QualitySettings.SetQualityLevel(current, false);
        }

        // ------------------------------------------------------- Editor / Player

        static void ConfigureEditorAndPlayer()
        {
            PlayerSettings.colorSpace = ColorSpace.Linear;

            // Рекомендация для DOTS: быстрый вход в Play Mode без перезагрузки домена.
            // Следствие: статические поля в коде нужно сбрасывать явно
            // ([RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]).
            EditorSettings.enterPlayModeOptionsEnabled = true;
            EditorSettings.enterPlayModeOptions =
                EnterPlayModeOptions.DisableDomainReload | EnterPlayModeOptions.DisableSceneReload;

            var playerSettings = AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/ProjectSettings.asset");
            if (playerSettings.Length > 0)
            {
                var so = new SerializedObject(playerSettings[0]);
                var prop = so.FindProperty("activeInputHandler");
                if (prop != null && prop.intValue != ActiveInputHandlerNewSystem)
                {
                    prop.intValue = ActiveInputHandlerNewSystem;
                    so.ApplyModifiedPropertiesWithoutUndo();
                    Debug.LogWarning("[VoxelTear] Active Input Handling switched to Input System. Restart the Editor to apply.");
                }
            }
        }

        // ------------------------------------------------------- Voxel render (M2)

        static void EnsureRenderAssets()
        {
            var material = AssetDatabase.LoadAssetAtPath<Material>(VoxelMaterialPath);
            if (material == null)
            {
                var shader = Shader.Find(VoxelShaderName);
                if (shader == null)
                    throw new InvalidOperationException($"Shader '{VoxelShaderName}' not found (compile errors in VoxelObbRaymarch.shader?)");
                material = new Material(shader) { name = "VoxelObbRaymarch", enableInstancing = true };
                AssetDatabase.CreateAsset(material, VoxelMaterialPath);
            }

            var settings = AssetDatabase.LoadAssetAtPath<VoxelTear.Rendering.VoxelRenderSettings>(RenderSettingsPath);
            if (settings == null)
            {
                settings = ScriptableObject.CreateInstance<VoxelTear.Rendering.VoxelRenderSettings>();
                AssetDatabase.CreateAsset(settings, RenderSettingsPath);
            }

            settings.VoxelMaterial = material;
            if (settings.ScatterCompute == null)
                settings.ScatterCompute = AssetDatabase.LoadAssetAtPath<ComputeShader>(ScatterComputePath);
            if (settings.ScatterCompute == null)
                throw new InvalidOperationException($"Compute shader not found at {ScatterComputePath}");
            EditorUtility.SetDirty(settings);
        }

        static void EnsureBenchmarkScene()
        {
            if (File.Exists(BenchmarkScenePath))
            {
                AddSceneToBuild(BenchmarkScenePath);
                return;
            }

            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

            var lightGo = new GameObject("Directional Light");
            var light = lightGo.AddComponent<Light>();
            light.type = LightType.Directional;
            light.shadows = LightShadows.Soft;
            light.intensity = 1.3f;
            lightGo.transform.rotation = Quaternion.Euler(55f, -35f, 0f);

            var camGo = new GameObject("Main Camera") { tag = "MainCamera" };
            var cam = camGo.AddComponent<Camera>();
            cam.nearClipPlane = 0.05f;
            cam.farClipPlane = 500f;
            camGo.AddComponent<AudioListener>();
            camGo.AddComponent<UniversalAdditionalCameraData>();
            camGo.AddComponent<VoxelTear.Sandbox.BenchmarkFlyCamera>();
            camGo.transform.SetPositionAndRotation(new Vector3(0f, 9f, -30f), Quaternion.Euler(18f, 0f, 0f));

            var benchGo = new GameObject("Voxel Render Benchmark");
            benchGo.AddComponent<VoxelTear.Sandbox.VoxelRenderBenchmark>();

            EditorSceneManager.SaveScene(scene, BenchmarkScenePath);
            AddSceneToBuild(BenchmarkScenePath);
        }

        static void AddSceneToBuild(string path)
        {
            var scenes = EditorBuildSettings.scenes;
            if (Array.FindIndex(scenes, s => s.path == path) >= 0)
                return;
            Array.Resize(ref scenes, scenes.Length + 1);
            scenes[scenes.Length - 1] = new EditorBuildSettingsScene(path, true);
            EditorBuildSettings.scenes = scenes;
        }

        // --------------------------------------------------------------- Scenes

        static void EnsureScenes()
        {
            if (!File.Exists(SubScenePath))
            {
                var world = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

                // Временная земля: запекается Entities Graphics (рендер) и Unity Physics (MeshCollider -> PhysicsCollider).
                var ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
                ground.name = "Ground";
                ground.transform.localScale = new Vector3(20f, 1f, 20f);

                EditorSceneManager.SaveScene(world, SubScenePath);
            }

            if (!File.Exists(MainScenePath))
            {
                var main = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

                var lightGo = new GameObject("Directional Light");
                var light = lightGo.AddComponent<Light>();
                light.type = LightType.Directional;
                light.shadows = LightShadows.Soft;
                light.intensity = 1.2f;
                lightGo.transform.rotation = Quaternion.Euler(50f, -30f, 0f);

                var camGo = new GameObject("Main Camera") { tag = "MainCamera" };
                var cam = camGo.AddComponent<Camera>();
                cam.nearClipPlane = 0.05f;
                cam.farClipPlane = 1000f;
                camGo.AddComponent<AudioListener>();
                camGo.AddComponent<UniversalAdditionalCameraData>();
                camGo.transform.SetPositionAndRotation(new Vector3(0f, 1.7f, -8f), Quaternion.Euler(10f, 0f, 0f));

                var subGo = new GameObject("World (SubScene)");
                var subScene = subGo.AddComponent<SubScene>();
                subScene.SceneAsset = AssetDatabase.LoadAssetAtPath<SceneAsset>(SubScenePath);
                subScene.AutoLoadScene = true;

                EditorSceneManager.SaveScene(main, MainScenePath);
            }

            if (File.Exists(WorkshopScenePath)) AddSceneToBuild(WorkshopScenePath);
            AddSceneToBuild(MainScenePath);
        }

        // -------------------------------------------------------------- Helpers

        static void EnsureFolder(string path)
        {
            if (AssetDatabase.IsValidFolder(path))
                return;
            string parent = Path.GetDirectoryName(path)?.Replace('\\', '/');
            if (!string.IsNullOrEmpty(parent))
                EnsureFolder(parent);
            AssetDatabase.CreateFolder(parent, Path.GetFileName(path));
        }

        static SerializedProperty Find(SerializedObject so, string name)
        {
            var p = so.FindProperty(name);
            if (p == null)
                Debug.LogWarning($"[VoxelTear] Property '{name}' not found on {so.targetObject.GetType().Name}; set it manually in the Inspector.");
            return p;
        }

        static void SetInt(SerializedObject so, string name, int value)
        {
            var p = Find(so, name);
            if (p != null) p.intValue = value;
        }

        static void SetBool(SerializedObject so, string name, bool value)
        {
            var p = Find(so, name);
            if (p != null) p.boolValue = value;
        }

        static void SetFloat(SerializedObject so, string name, float value)
        {
            var p = Find(so, name);
            if (p != null) p.floatValue = value;
        }
    }
}
