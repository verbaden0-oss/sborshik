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
        public static void WindowsCheckpointTrial() => WindowsAt("Builds/WorkshopCheckpoint/Workshop.exe");
        public static void WindowsValidatedTrial() => WindowsAt("Builds/WorkshopValidated/Workshop.exe");
        public static void WindowsAuthoredTrial() => WindowsAt("Builds/WorkshopAuthored/Workshop.exe", pipelineGateOnly: true);
        public static void WindowsStressTrial() => WindowsAt("Builds/WorkshopStress/Workshop.exe", pipelineGateOnly: true);
        public static void WindowsSeamsTrial() => WindowsAt("Builds/WorkshopSeams/Workshop.exe", pipelineGateOnly: true);
        public static void WindowsScannerTrial() => WindowsAt("Builds/WorkshopScannerVerified/Workshop.exe", pipelineGateOnly: true);
        public static void WindowsBoundaryTrial() => WindowsAt("Builds/WorkshopBoundaryQA/Workshop.exe",
            new[] { "WORKSHOP_BOUNDARY_QA" }, pipelineGateOnly: true);

        // Prove the standard pipeline callback without relying on the Workshop menu's manual preflight.
        public static void WindowsValidatedGateTrial()
        {
            if (!WorkshopValidation.WorkshopIsConfiguredForBuild())
                throw new BuildFailedException("[X07.PreBuild] Для проверки колбэка включите Workshop в Build Settings.");
            WindowsAt("Builds/WorkshopValidatedGate/Workshop.exe", pipelineGateOnly: true);
        }
        public static void WindowsCheckpointFaultTrial() => WindowsAt("Builds/WorkshopCheckpointFault/Workshop.exe",
            new[] { "WORKSHOP_CHECKPOINT_INTERRUPT_QA" });

        static void WindowsAt(string output, string[] extraDefines = null, bool pipelineGateOnly = false)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode)
                throw new BuildFailedException("Остановите Play Mode перед сборкой.");
            if (!BuildPipeline.IsBuildTargetSupported(BuildTargetGroup.Standalone, BuildTarget.StandaloneWindows64))
                throw new BuildFailedException("Не установлен Windows Build Support.");
            if (!pipelineGateOnly) WorkshopValidation.ValidateWorkshopBuild();
            Directory.CreateDirectory(Path.GetDirectoryName(output));
            var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
            {
                scenes = new[] { ProjectBootstrap.WorkshopScenePath },
                locationPathName = output,
                target = BuildTarget.StandaloneWindows64,
                options = BuildOptions.StrictMode,
                extraScriptingDefines = extraDefines ?? System.Array.Empty<string>()
            });
            var s = report.summary;
            if (s.result != BuildResult.Succeeded || !File.Exists(output))
                throw new BuildFailedException($"Workshop: {s.result}, ошибок {s.totalErrors}. См. Build Report.");
            Debug.Log($"[Workshop] {s.outputPath} | {s.totalSize / 1048576.0:F1} MiB | {s.totalWarnings} warnings");
        }
    }
}
