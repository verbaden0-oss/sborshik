using System;
using System.Collections;
using System.IO;
using System.Linq;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Physics;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using VoxelTear.Core;
using VoxelTear.Destruction;
using VoxelTear.ECS;
using VoxelTear.ECS.Components;
using VoxelTear.Gameplay;
using ScreenState = VoxelTear.Sandbox.WorkshopSession.ScreenState;

namespace VoxelTear.Sandbox
{
    /// <summary>Explicit two-process QA probe, never the player's real profile or legacy preferences.</summary>
    internal sealed class ProfilePersistenceSmoke : MonoBehaviour
    {
        static readonly WorkshopSettings ProbeSettings = new WorkshopSettings(.183f, 81, true, .37f);
        WorkshopSession m_Game;
        FpsPlayerController Player => m_Game.Range.Controller;
        SignWorkshop Order => m_Game.Sign;
        EntityManager EM => Player.Simulation.EntityManager;
        double m_End;
        bool m_Error;

        void Awake()
        {
            Application.runInBackground = true;
            m_End = Time.realtimeSinceStartupAsDouble + 120;
            Application.logMessageReceived += OnLog;
        }

        void OnDestroy() => Application.logMessageReceived -= OnLog;
        void OnLog(string message, string trace, LogType type)
        {
            if (type == LogType.Error || type == LogType.Exception || type == LogType.Assert) m_Error = true;
        }

        void Update()
        {
            if (!m_Error && Time.realtimeSinceStartupAsDouble < m_End) return;
            Debug.LogError("[ProfileSmoke] Failed in " + m_Game?.State);
            Application.Quit(1);
            enabled = false;
        }

        IEnumerator Start()
        {
            m_Game = GetComponent<WorkshopSession>();
            yield return Wait(() => m_Game.State == ScreenState.Menu, "menu");
            var store = new WorkshopProfileStore(m_Game.ProfileProbePath);
            string path = Path.Combine(m_Game.ProfileProbePath, WorkshopProfileStore.ProfileFileName);
            if (m_Game.ProfileProbeWrites)
            {
                Check(m_Game.BestSign == null && !File.Exists(path), "fresh isolated profile");
                Check(m_Game.ActiveSettings.Equals(WorkshopSettings.Default), "new profile defaults");
                yield return OpenFromMenu();
                yield return Arrange(0);
                Check(m_Game.OpenSignPreview() && m_Game.CancelSignPreview() && !File.Exists(path), "preview cancellation has no commit");
                Check(m_Game.OpenSignPreview() && m_Game.ConfirmSign() && !m_Game.ConfirmSign(), "confirm once");
                var best = m_Game.BestSign;
                Check(BestShape(best) && m_Game.BestIsPersistent, "best written by confirm");
                m_Game.ApplySettings(ProbeSettings);
                Check(m_Game.SaveLocalSettings() && store.LoadSettings().Value.Equals(ProbeSettings), "settings in independent record");
                Check(BestShape(store.LoadBest().Value) && store.LoadBest().ReceiptCount == 1, "verified profile");
                Debug.Log($"[ProfileSmoke] WRITE PASS best={best.AttemptKey:N} {best.Original}/{best.Total}; receipts=1; canceled preview not stored");
            }
            else
            {
                var best = m_Game.BestSign;
                Check(BestShape(best) && m_Game.BestIsPersistent && m_Game.CurrentSign == null, "loaded immutable best, not an in-progress scene");
                var expected = store.LoadBest();
                Check(expected.Status == StoreStatus.Loaded && expected.ReceiptCount == 1 &&
                    expected.Value.AttemptKey == best.AttemptKey, "original commit loaded");
                Check(m_Game.ActiveSettings.Equals(ProbeSettings), "settings loaded before user input");
                Debug.Log($"[ProfileSmoke] REOPEN best={best.AttemptKey:N} {best.Original}/{best.Total}, visible hatch restored; settings restored");

                yield return OpenFromMenu();
                yield return Arrange(0, 1);
                Check(m_Game.OpenSignPreview() && m_Game.PreviewSign.Original == best.Original - 1 && m_Game.ConfirmSign(),
                    "worse attempt confirmed");
                Check(best.AttemptKey == m_Game.BestSign.AttemptKey, "worse print does not replace best");
                Check(m_Game.RetrySign(), "retry");
                yield return Wait(() => m_Game.State == ScreenState.SignPlaying, "fresh attempt after retry");
                yield return Arrange(1);
                Check(m_Game.OpenSignPreview() && m_Game.PreviewSign.Original == best.Original && m_Game.ConfirmSign(),
                    "equal attempt with different shape");
                Check(best.AttemptKey == m_Game.BestSign.AttemptKey && BestShape(m_Game.BestSign), "tie retains old paper");
                var saved = store.LoadBest();
                Check(saved.ReceiptCount == 3 && saved.Value.AttemptKey == best.AttemptKey && BestShape(saved.Value), "durable receipts");
                byte[] before = File.ReadAllBytes(path);
                m_Game.ApplySettings(WorkshopSettings.Default);
                Check(m_Game.SaveLocalSettings() && store.LoadSettings().Value.Equals(WorkshopSettings.Default) &&
                    before.SequenceEqual(File.ReadAllBytes(path)), "settings reset leaves profile bytes alone");
                Debug.Log($"[ProfileSmoke] READ PASS best={best.AttemptKey:N}; receipts=3; worse and tie retained best; independent settings reset");
            }
            if (!m_Error) Application.Quit(0);
        }

        static bool BestShape(SignPrint p) => p != null && p.Complete && p.Original == p.Total - 1 &&
            !p.Authentic(1, 0, 0) && p.Authentic(1, 1, 0) && !p.IsReplacement(1);

        IEnumerator OpenFromMenu()
        {
            float scale = Mathf.Clamp(Mathf.Min(Screen.width / 960f, Screen.height / 600f), .25f, 1.8f);
            var point = new Vector2(Screen.width * .07f + 190f * scale, Screen.height * .5f - 49f * scale);
            var mouse = InputSystem.AddDevice<Mouse>();
            InputSystem.QueueStateEvent(mouse, new MouseState { position = point }.WithButton(MouseButton.Left));
            yield return null;
            InputSystem.QueueStateEvent(mouse, new MouseState { position = point });
            yield return null;
            InputSystem.RemoveDevice(mouse);
            yield return Wait(() => m_Game.State == ScreenState.SignPlaying, "order entry");
        }

        IEnumerator Arrange(params int[] lost)
        {
            var cover = Order.Cover;
            var pose = EM.GetComponentData<LocalTransform>(cover);
            var h = EM.GetComponentData<VoxelVolumeHeader>(cover);
            using var damage = EM.CreateEntityQuery(ComponentType.ReadWrite<VoxelDamageCommand>());
            damage.GetSingletonBuffer<VoxelDamageCommand>().Add(
                VoxelDamageCommand.Obb(cover, pose.Position, (float3)h.VoxelDims * (h.VoxelSize * .5f + .001f), pose.Rotation, 50000, 0));
            yield return Wait(() => Order.Unlocked && EM.HasComponent<PhysicsMass>(Order.Tray), "unlocked cover");
            Check(Order.TryReleaseTray(), "tray split");
            yield return Wait(() => Order.Ready, "parts ready");

            const int slot = 1;
            Entity target = Order.SectionEntity(slot);
            var grid = EM.GetComponentData<VoxelLocalBounds>(target).GridOriginOffset;
            h = EM.GetComponentData<VoxelVolumeHeader>(target);
            pose = EM.GetComponentData<LocalTransform>(target);
            foreach (int x in lost)
            {
                float3 center = pose.TransformPoint(grid + (new float3(x, 0, 0) + .5f) * h.VoxelSize);
                damage.GetSingletonBuffer<VoxelDamageCommand>().Add(
                    VoxelDamageCommand.Obb(target, center, new float3(h.VoxelSize * .46f), pose.Rotation, 50000, 0));
            }
            yield return Wait(() => lost.All(x => Missing(target, new int3(x, 0, 0))), "specific authentic cells lost");
            yield return Wait(() => Order.Ready, "geometry after damage");

            Player.Recenter(Order.TablePoint + new float3(0, -.26f, -1.9f));
            for (int i = 0; i < SignPattern.Count; i++)
            {
                Entity e = Order.SectionEntity(i);
                EM.SetComponentData(e, LocalTransform.FromPosition(Order.DockPoint(i)));
                EM.SetComponentData(Player.Player, new HeldObject { Target = e });
                Check(Order.TryPlace(e), "seat section");
            }
            yield return Wait(() => Order.Ready, "press ready");
        }

        bool Missing(Entity e, int3 cell)
        {
            var h = EM.GetComponentData<VoxelVolumeHeader>(e);
            var arena = VoxelVolumeFactory.GetArena(EM);
            return arena.GetMaterial(h.ArenaMacroOffset, h.BrickDims, cell) == VoxelMaterialIds.Air;
        }

        static IEnumerator Wait(Func<bool> condition, string step)
        {
            double until = Time.realtimeSinceStartupAsDouble + 12;
            while (!condition() && Time.realtimeSinceStartupAsDouble < until) yield return null;
            Check(condition(), step);
        }

        static void Check(bool ok, string step)
        {
            if (!ok) throw new InvalidOperationException("[ProfileSmoke] " + step);
        }
    }
}
