using System;
using System.Collections.Generic;
using Unity.Scenes;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Rendering.Universal;
using UnityEngine.SceneManagement;
using VoxelTear.Rendering;
using VoxelTear.Sandbox;

namespace VoxelTear.Editor
{
    /// <summary>Read-only preflight of the actual scene entry and the same recipes that the player instantiates.</summary>
    public static partial class WorkshopValidation
    {
        static readonly string[] VectorActions = { "Move", "Look" };
        static readonly string[] ButtonActions = { "Jump", "Sprint", "Fire", "AltFire", "Grab", "Weapon1", "Weapon2", "Weapon3", "Weapon4" };

        [MenuItem("VoxelTear/Validate Workshop (X07)")]
        public static void ValidateWorkshopBuild()
        {
            CheckRenderResources();
            CheckWorkshop(ProjectBootstrap.WorkshopScenePath);
            CheckAuthoredRooms();
        }

        internal static bool WorkshopIsConfiguredForBuild()
        {
            foreach (var scene in EditorBuildSettings.scenes)
                if (scene.enabled && scene.path == ProjectBootstrap.WorkshopScenePath) return true;
            return false;
        }

        public static void CheckScene(string path) => CheckPreview(path, path == ProjectBootstrap.WorkshopScenePath);
        public static void CheckWorkshop(string path) => CheckPreview(path, true);

        static void CheckPreview(string path, bool workshop)
        {
            if (!AssetDatabase.LoadAssetAtPath<SceneAsset>(path))
                throw Fail("Scene", path, "asset", "Назначьте существующую сцену Unity.");
            var scene = EditorSceneManager.OpenPreviewScene(path);
            try
            {
                CheckHierarchy(scene, path, workshop);
                if (workshop) Debug.Log(ValidateContent(WorkshopContent.Free, WorkshopContent.Sign, path));
            }
            finally { EditorSceneManager.ClosePreviewScene(scene); }
        }

        internal static void CheckBuiltWorkshop(Scene scene)
        {
            // Validate the scene that actually got into a Player build, including ordinary Build Settings callers.
            CheckHierarchy(scene, scene.path, true);
            CheckRenderResources();
            Debug.Log(ValidateContent(WorkshopContent.Free, WorkshopContent.Sign, scene.path));
            CheckAuthoredRooms();
        }

        static void CheckHierarchy(Scene scene, string path, bool workshop)
        {
            var active = new Dictionary<Type, int>();
            var entries = new List<WorkshopSession>();
            int cameras = 0, listeners = 0, sun = 0;
            foreach (var root in scene.GetRootGameObjects())
            foreach (var transform in root.GetComponentsInChildren<Transform>(true))
            {
                var go = transform.gameObject;
                if (GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(go) != 0)
                    throw Fail("Component", path, ObjectPath(go), "Восстановите отсутствующий MonoBehaviour или удалите потерянный компонент.");
                foreach (var b in go.GetComponents<MonoBehaviour>())
                {
                    CheckType(MonoScript.FromMonoBehaviour(b), b.GetType(), path + " / " + ObjectPath(go));
                    if (b.enabled && go.activeInHierarchy)
                    {
                        active.TryGetValue(b.GetType(), out int n);
                        active[b.GetType()] = n + 1;
                        if (b is WorkshopSession entry) entries.Add(entry);
                    }
                }
                if (!workshop) continue;
                string obj = ObjectPath(go);
                if (go.GetComponent<SubScene>() != null)
                    throw Fail("SubScene", path, obj, "Уберите SubScene из этой поставочной сцены; полигон создаёт один игровой каталог.");
                if (go.GetComponent<UnityEngine.Collider>() != null || go.GetComponent<Collider2D>() != null ||
                    go.GetComponent<Rigidbody>() != null || go.GetComponent<Rigidbody2D>() != null)
                    throw Fail("Collider", path, obj, "Уберите классический физический компонент; здесь используются воксельные DOTS-коллайдеры.");
                if (!Finite(transform.position) || !Finite(transform.lossyScale) ||
                    !Finite(transform.rotation.x) || !Finite(transform.rotation.y) || !Finite(transform.rotation.z) || !Finite(transform.rotation.w))
                    throw Fail("Transform", path, obj, "Укажите конечные позицию, масштаб и поворот.");
                if (!go.activeInHierarchy) continue;
                if (go.TryGetComponent<Camera>(out var camera) && camera.enabled) cameras++;
                if (go.TryGetComponent<AudioListener>(out var listener) && listener.enabled) listeners++;
                if (go.TryGetComponent<Light>(out var light) && light.enabled && light.type == LightType.Directional && light.intensity > 0)
                    sun++;
            }

            if (workshop)
            {
                if (entries.Count != 1)
                    throw Fail("Entry", path, entries.Count == 0 ? "Main Camera / WorkshopSession" :
                        string.Join(", ", entries.ConvertAll(e => ObjectPath(e.gameObject))),
                        $"Нужен ровно один активный WorkshopSession; найдено {entries.Count}.");
                var entry = entries[0];
                string obj = ObjectPath(entry.gameObject);
                if (!entry.CompareTag("MainCamera") || !entry.TryGetComponent<Camera>(out var cam) || !cam.enabled || cameras != 1)
                    throw Fail("Entry", path, obj, "Оставьте одну активную камеру с WorkshopSession и тегом MainCamera.");
                for (Transform t = entry.transform; t != null; t = t.parent)
                    if ((t.localScale - Vector3.one).sqrMagnitude > .000001f)
                        throw Fail("Transform", path, ObjectPath(t.gameObject), "Верните единичный масштаб камеры и её родителей.");
                if (cam.orthographic || !Finite(cam.nearClipPlane) || !Finite(cam.farClipPlane) ||
                    !Finite(cam.fieldOfView) || cam.fieldOfView < 30 || cam.fieldOfView > 120 ||
                    cam.nearClipPlane <= 0 || cam.nearClipPlane > .5f || cam.farClipPlane < 90 ||
                    (cam.cullingMask & 1) == 0 || cam.targetTexture != null ||
                    !entry.TryGetComponent<UniversalAdditionalCameraData>(out var urp) || urp.renderType != CameraRenderType.Base)
                    throw Fail("Camera", path, obj, "Нужна основная перспективная URP-камера, слой Default, корректные плоскости и вывод в окно.");
                if (listeners != 1 || !entry.TryGetComponent<AudioListener>(out var listener) || !listener.enabled)
                    throw Fail("Audio", path, obj, "Оставьте один активный AudioListener на игровой камере.");
                if (sun == 0)
                    throw Fail("Light", path, "lighting", "Добавьте активный направленный свет с ненулевой яркостью.");
                CheckInput(entry, path, obj);
            }
            else if (path == ProjectBootstrap.BenchmarkScenePath)
            {
                RequireOne(active, typeof(BenchmarkFlyCamera), path);
                RequireOne(active, typeof(VoxelRenderBenchmark), path);
            }
        }

        static void CheckInput(WorkshopSession session, string path, string obj)
        {
            var serialized = new SerializedObject(session);
            var inputs = serialized.FindProperty("controls")?.objectReferenceValue as InputActionAsset;
            var map = inputs == null ? null : inputs.FindActionMap("Player", false);
            if (map == null)
                throw Fail("Input", path, obj, "Назначьте InputActions_Player с набором действий Player.");
            foreach (string action in VectorActions) RequireAction(map, action, InputActionType.Value, path, obj);
            foreach (string action in ButtonActions) RequireAction(map, action, InputActionType.Button, path, obj);
        }

        static void RequireAction(InputActionMap map, string name, InputActionType type, string path, string obj)
        {
            var action = map.FindAction(name, false);
            if (action != null && action.type == type &&
                (type != InputActionType.Value || action.expectedControlType == "Vector2"))
                foreach (var binding in action.bindings)
                    if (!binding.isComposite && !string.IsNullOrWhiteSpace(binding.path)) return;
            throw Fail("Input", path, obj, $"Восстановите действие Player/{name} типа {type} и хотя бы одну привязку.");
        }

        public static void CheckRenderResources()
        {
            var path = ProjectBootstrap.RenderSettingsPath;
            var settings = AssetDatabase.LoadAssetAtPath<VoxelRenderSettings>(path);
            if (!settings || !settings.VoxelMaterial || !settings.ScatterCompute || !settings.VoxelMaterial.shader ||
                settings.VoxelMaterial.shader.name != ProjectBootstrap.VoxelShaderName ||
                ShaderUtil.ShaderHasError(settings.VoxelMaterial.shader))
                throw Fail("Resource", path, "VoxelRenderSettings", "Восстановите ссылки на материал, его шейдер и ScatterDirtyBricks.");
            CheckType(MonoScript.FromScriptableObject(settings), typeof(VoxelRenderSettings), path);
        }

        static void CheckType(MonoScript script, Type expected, string context)
        {
            if (script == null || script.GetClass() != expected)
                throw Fail("Component", context, expected.FullName, $"Назначьте действительный MonoScript; найдено «{AssetDatabase.GetAssetPath(script)}».");
        }

        static void RequireOne(Dictionary<Type, int> active, Type type, string path)
        {
            active.TryGetValue(type, out int count);
            if (count != 1) throw Fail("Entry", path, type.FullName, $"Нужен ровно один активный компонент; найдено {count}.");
        }

        static string ObjectPath(GameObject go)
        {
            string path = go.name;
            for (Transform t = go.transform.parent; t != null; t = t.parent) path = t.name + "/" + path;
            return path;
        }

        static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
        static bool Finite(Vector3 v) => Finite(v.x) && Finite(v.y) && Finite(v.z);
    }

    public sealed class WorkshopConfiguredBuildGate : IPreprocessBuildWithReport
    {
        public int callbackOrder => -1000;

        public void OnPreprocessBuild(BuildReport report)
        {
            if (report == null || BuildPipeline.GetBuildTargetGroup(report.summary.platform) != BuildTargetGroup.Standalone ||
                !WorkshopValidation.WorkshopIsConfiguredForBuild()) return;
            // The preprocess callback runs even when Unity reuses an already serialized scene.
            Debug.Log("[X07.PreBuild] Проверка настроенной поставочной сцены до упаковки Player.");
            WorkshopValidation.ValidateWorkshopBuild();
        }
    }

    public sealed class WorkshopBuiltSceneGate : IProcessSceneWithReport
    {
        public int callbackOrder => -1000;

        public void OnProcessScene(Scene scene, BuildReport report)
        {
            if (report != null && scene.path == ProjectBootstrap.WorkshopScenePath)
                WorkshopValidation.CheckBuiltWorkshop(scene);
        }
    }
}
