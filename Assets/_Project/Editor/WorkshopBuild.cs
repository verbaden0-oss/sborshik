using System.IO;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace VoxelTear.Editor
{
    /// <summary>Игра содержит только рабочую сцену: тестовые стенды не попадают в поставку.</summary>
    public static class WorkshopBuild
    {
        public const string Output = "Builds/Workshop/Workshop.exe";

        [MenuItem("VoxelTear/Build Workshop (Windows x64)")]
        public static void Windows() => WindowsAt(Output);

        // Keep the previous known-good local player until the trial has passed smoke.
        public static void WindowsSignTrial() => WindowsAt("Builds/WorkshopSign/Workshop.exe");
        public static void WindowsProfileTrial() => WindowsAt("Builds/WorkshopProfile/Workshop.exe");

        static void WindowsAt(string output)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode)
                throw new BuildFailedException("Остановите Play Mode перед сборкой.");
            if (!BuildPipeline.IsBuildTargetSupported(BuildTargetGroup.Standalone, BuildTarget.StandaloneWindows64))
                throw new BuildFailedException("Не установлен Windows Build Support.");
            WorkshopValidation.CheckScene(ProjectBootstrap.WorkshopScenePath);
            WorkshopValidation.CheckRenderResources();
            Directory.CreateDirectory(Path.GetDirectoryName(output));
            var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
            {
                scenes = new[] { ProjectBootstrap.WorkshopScenePath },
                locationPathName = output,
                target = BuildTarget.StandaloneWindows64,
                options = BuildOptions.StrictMode
            });
            var s = report.summary;
            if (s.result != BuildResult.Succeeded || !File.Exists(output))
                throw new BuildFailedException($"Workshop: {s.result}, ошибок {s.totalErrors}. См. Build Report.");
            Debug.Log($"[Workshop] {s.outputPath} | {s.totalSize / 1048576.0:F1} MiB | {s.totalWarnings} warnings");
        }
    }
}
