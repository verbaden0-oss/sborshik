using System.Collections;
using NUnit.Framework;
using Unity.Entities;
using Unity.Scenes;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

namespace VoxelTear.Tests.PlayMode
{
    /// <summary>M0: сцена DemolitionSandbox запускается, DOTS SubScene загружается в Play Mode.</summary>
    public class M0SandboxPlayModeTests
    {
        const string SceneName = "DemolitionSandbox";
        const int MaxFramesToLoad = 600;

        [UnityTest]
        public IEnumerator Sandbox_SubSceneLoadsInPlayMode()
        {
            SceneManager.LoadScene(SceneName, LoadSceneMode.Single);
            yield return null;

            var subScene = Object.FindFirstObjectByType<SubScene>();
            Assert.IsNotNull(subScene, "В сцене нет SubScene");

            var world = World.DefaultGameObjectInjectionWorld;
            Assert.IsNotNull(world, "Default DOTS World не создан");

            var unmanaged = world.Unmanaged;
            for (int frame = 0; frame < MaxFramesToLoad; frame++)
            {
                var sceneEntity = SceneSystem.GetSceneEntity(unmanaged, subScene.SceneGUID);
                if (sceneEntity != Entity.Null && SceneSystem.IsSceneLoaded(unmanaged, sceneEntity))
                {
                    Debug.Log($"[VoxelTear] SubScene загружена за {frame} кадров");
                    yield break;
                }
                yield return null;
            }

            Assert.Fail($"SubScene не загрузилась за {MaxFramesToLoad} кадров");
        }
    }
}
