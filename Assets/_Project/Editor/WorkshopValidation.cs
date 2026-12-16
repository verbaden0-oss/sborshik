using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.SceneManagement;
using UnityEngine;
using VoxelTear.Rendering;
using VoxelTear.Sandbox;

namespace VoxelTear.Editor
{
    /// <summary>Проверка ClassID и разрешения MonoScript, в том числе у неактивных объектов.</summary>
    public static class WorkshopValidation
    {
        public static void CheckScene(string path)
        {
            if (!AssetDatabase.LoadAssetAtPath<SceneAsset>(path))
                throw new BuildFailedException($"Нет сцены: {path}");
            var scene = EditorSceneManager.OpenPreviewScene(path);
            try
            {
                var active = new Dictionary<Type, int>();
                foreach (var root in scene.GetRootGameObjects())
                foreach (var transform in root.GetComponentsInChildren<Transform>(true))
                {
                    var go = transform.gameObject;
                    string context = path + " / " + go.name;
                    if (GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(go) != 0)
                        throw new BuildFailedException(context + ": отсутствует компонент MonoBehaviour.");
                    foreach (var b in go.GetComponents<MonoBehaviour>())
                    {
                        CheckType(MonoScript.FromMonoBehaviour(b), b.GetType(), context);
                        if (b.enabled && go.activeInHierarchy)
                        {
                            active.TryGetValue(b.GetType(), out int n);
                            active[b.GetType()] = n + 1;
                        }
                        if (b is WorkshopSession session)
                        {
                            if (!session.CompareTag("MainCamera") || !session.TryGetComponent<Camera>(out var cam) || !cam.enabled)
                                throw new BuildFailedException(context + ": для WorkshopSession нужна активная MainCamera.");
                            var input = new SerializedObject(session).FindProperty("controls");
                            if (input == null || input.objectReferenceValue == null)
                                throw new BuildFailedException(context + ": не назначен InputActions_Player.");
                        }
                    }
                }
                if (path == ProjectBootstrap.WorkshopScenePath)
                    RequireOne(active, typeof(WorkshopSession), path);
                if (path == ProjectBootstrap.BenchmarkScenePath)
                {
                    RequireOne(active, typeof(BenchmarkFlyCamera), path);
                    RequireOne(active, typeof(VoxelRenderBenchmark), path);
                }
            }
            finally
            {
                EditorSceneManager.ClosePreviewScene(scene);
            }
        }

        public static void CheckRenderResources()
        {
            var path = ProjectBootstrap.RenderSettingsPath;
            var settings = AssetDatabase.LoadAssetAtPath<VoxelRenderSettings>(path);
            if (!settings || !settings.VoxelMaterial || !settings.ScatterCompute || !settings.VoxelMaterial.shader ||
                settings.VoxelMaterial.shader.name != ProjectBootstrap.VoxelShaderName ||
                ShaderUtil.ShaderHasError(settings.VoxelMaterial.shader))
                throw new BuildFailedException(path + ": проверьте ссылки на материал, его шейдер и ScatterDirtyBricks.");
            CheckType(MonoScript.FromScriptableObject(settings), typeof(VoxelRenderSettings), path);
        }

        static void CheckType(MonoScript script, Type expected, string context)
        {
            if (script == null || script.GetClass() != expected)
                throw new BuildFailedException($"{context}: нужен {expected.AssemblyQualifiedName}, файл {AssetDatabase.GetAssetPath(script)}.");
        }

        static void RequireOne(Dictionary<Type, int> active, Type type, string path)
        {
            active.TryGetValue(type, out int count);
            if (count != 1) throw new BuildFailedException($"{path}: нужен ровно один активный {type.FullName}, найдено {count}.");
        }
    }
}
