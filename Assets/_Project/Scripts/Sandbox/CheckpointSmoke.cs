using System;
using System.Collections;
using System.Collections.Generic;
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
    /// <summary>Artificial input in a nonce directory. These modes never open a player's real save.</summary>
    internal sealed class CheckpointSmoke : MonoBehaviour
    {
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
            Application.logMessageReceived += Watch;
        }
        void OnDestroy() => Application.logMessageReceived -= Watch;
        void Watch(string message, string trace, LogType type)
        {
            if (type == LogType.Error || type == LogType.Exception || type == LogType.Assert) m_Error = true;
        }
        void Update()
        {
            if (!m_Error && Time.realtimeSinceStartupAsDouble < m_End) return;
            Debug.LogError("[CheckpointSmoke] Failed in " + m_Game?.State);
            Application.Quit(1);
            enabled = false;
        }

        IEnumerator Start()
        {
            m_Game = GetComponent<WorkshopSession>();
            yield return Wait(() => m_Game.State == ScreenState.Menu, "menu");
            var store = new WorkshopCheckpointStore(m_Game.ProfileProbePath);
            var profiles = new WorkshopProfileStore(m_Game.ProfileProbePath);
            var raw = store.Load();
            string stage = m_Game.CheckpointProbeStage;
            if (stage == "write")
            {
                Check(raw.Status == StoreStatus.Missing && m_Game.PendingCheckpoint == null, "fresh checkpoint");
                var best = profiles.LoadBest();
                yield return ClickMenu(305);
                yield return Wait(() => m_Game.State == ScreenState.SignPlaying, "order menu entry");
                yield return Arrange();
                Guid attempt = Order.AttemptKey;
                m_Game.Pause();
                Check(m_Game.SaveSignCheckpoint(), "save and leave");
                yield return Wait(() => m_Game.State == ScreenState.Menu, "saved and returned to menu");
                var point = store.Resumable().Value;
                Check(point != null && point.AttemptKey == attempt && SavedShape(point), "verified snapshot");
                Check(profiles.LoadBest().ReceiptCount == best.ReceiptCount &&
                    profiles.LoadBest().Value?.AttemptKey == best.Value?.AttemptKey, "checkpoint did not complete order");
                Debug.Log($"[CheckpointSmoke] WRITE PASS attempt={attempt:N}; seats=5; replacements=4; wear={point.Wear(SignCheckpointPart.Section2, new int3(1, 0, 0))}; receipts={best.ReceiptCount}");
            }
            else if (stage == "stale" || stage == "incompatible")
            {
                if (stage == "stale")
                {
                    Check(raw.Value != null && !raw.Value.Terminal && profiles.CheckAttempt(raw.Value.AttemptKey) == AttemptReceipt.Recorded,
                        "fixture has old active snapshot and durable receipt");
                    Check(m_Game.PendingCheckpoint == null && !m_Game.ContinueSignCheckpoint(), "completed checkpoint cannot replay");
                    Debug.Log($"[CheckpointSmoke] STALE PASS attempt={raw.Value.AttemptKey:N}; durable receipt blocked active snapshot");
                }
                else
                {
                    Check(raw.Status == StoreStatus.Future && m_Game.PendingCheckpoint == null && !m_Game.ContinueSignCheckpoint(),
                        "future level unavailable without mutation");
                    Debug.Log("[CheckpointSmoke] INCOMPATIBLE PASS; protected checkpoint; confirmed profile unaffected");
                }
            }
            else
            {
                var point = m_Game.PendingCheckpoint;
                Check(point != null && SavedShape(point), "checkpoint from disk");
                var best = profiles.LoadBest();
                yield return ClickMenu(343);
                yield return Wait(() => m_Game.State == ScreenState.SignPlaying, "continue from menu");
                Check(Order.AttemptKey == point.AttemptKey && Order.AttemptId == point.AttemptId, "same attempt");
                Check(Order.Unlocked && Order.GateOpen && Order.Tray == Entity.Null && Order.Cover == Entity.Null &&
                    Order.WideGate == Entity.Null && Order.SeatedCount == 2 && Order.IsReplacement(2), "physical stage reassembled");
                Check(new HashSet<Entity> { Order.SectionEntity(0), Order.SectionEntity(1), Order.SectionEntity(2) }.Count == 3,
                    "three distinct bodies");
                var loose = EM.GetComponentData<LocalTransform>(Order.SectionEntity(1)).Position;
                Check(math.distance(loose.xz, new float2(SignWorkshop.StartPosition.x + 2.69f, 6.72f)) < .10f,
                    "loose piece returned to safe shelf");
                var p = EM.GetComponentData<LocalTransform>(Player.Player).Position;
                Check(math.distance(p.xz, SignWorkshop.StartPosition.xz) < .08f &&
                    EM.GetComponentData<HeldObject>(Player.Player).Target == Entity.Null, "player safe spawn with empty hands");
                Check(SavedShape(Order.CreateCheckpoint()), "live ECS geometry and wear agree with disk");
                Check(profiles.CheckAttempt(point.AttemptKey) == AttemptReceipt.Missing, "resume creates no receipt");

#if WORKSHOP_CHECKPOINT_INTERRUPT_QA
                if (stage == "resave" || stage == "interrupt")
                {
                    // On interruption, propose a genuinely different snapshot with all three positions occupied.
                    if (stage == "interrupt")
                    {
                        Seat(1);
                        yield return Wait(() => Order.Ready && Order.SeatedCount == 3, "next snapshot mutation");
                    }
                    m_Game.Pause();
                    bool saved = m_Game.SaveSignCheckpoint();
                    if (stage == "interrupt")
                        throw new InvalidOperationException(saved
                            ? "[CheckpointSmoke] Fault injection unexpectedly committed."
                            : "[CheckpointSmoke] Fault window ended without an observed harness stop.");
                    Check(saved, "resave active checkpoint");
                    yield return Wait(() => m_Game.State == ScreenState.Menu, "menu after checked resave");
                    var newPoint = store.Resumable().Value;
                    Check(newPoint != null && newPoint.Revision != point.Revision && newPoint.AttemptKey == point.AttemptKey &&
                        SavedShape(newPoint), "new revision of the same safe snapshot");
                    Debug.Log($"[CheckpointSmoke] RESAVE PASS attempt={point.AttemptKey:N}; new revision; active backup");
                }
                else
#endif
                if (stage == "peek")
                {
                    Check(m_Game.LeaveSign(), "leave without updating checkpoint");
                    yield return Wait(() => m_Game.State == ScreenState.Menu, "menu after peek");
                    Check(store.Resumable().Value?.Revision == point.Revision, "checkpoint unchanged");
                    Debug.Log($"[CheckpointSmoke] PEEK PASS attempt={point.AttemptKey:N}; same revision and no new receipt");
                }
                else
                {
                    Seat(1);
                    yield return Wait(() => Order.Ready, "press ready");
                    Check(m_Game.OpenSignPreview() && m_Game.CancelSignPreview(), "cancel preview after resume");
                    Check(profiles.CheckAttempt(point.AttemptKey) == AttemptReceipt.Missing && store.Resumable().Value != null,
                        "cancellation leaves checkpoint");
                    Check(m_Game.OpenSignPreview() && m_Game.ConfirmSign() && !m_Game.ConfirmSign(), "complete same attempt once");
                    var result = profiles.LoadBest();
                    Check(result.ReceiptCount == best.ReceiptCount + 1 && profiles.CheckAttempt(point.AttemptKey) == AttemptReceipt.Recorded,
                        "one durable receipt");
                    Check(store.Resumable().Value == null && store.Load().Value?.Terminal == true, "completed point tombstoned");
                    Check(best.Value == null || result.Value.AttemptKey == best.Value.AttemptKey, "previous higher record retained");
                    Debug.Log($"[CheckpointSmoke] READ PASS attempt={point.AttemptKey:N}; print={m_Game.CurrentSign.Original}/{m_Game.CurrentSign.Total}; receipts={result.ReceiptCount}; terminal");
                }
            }
            if (!m_Error) Application.Quit(0);
        }

        static bool SavedShape(SignCheckpoint p) => p != null && p.Valid && !p.Terminal && p.Separated && p.Unlocked &&
            p.GateOpen && p.SeatedMask == 5 && p.ReplacementMask == 4 && p.Has(SignCheckpointPart.Section1) &&
            !p.Has(SignCheckpointPart.Tray) && !p.Has(SignCheckpointPart.GateBody) &&
            p.Material(SignCheckpointPart.Section2, int3.zero) == VoxelMaterialIds.Air &&
            p.Material(SignCheckpointPart.Section2, new int3(1, 0, 0)) == VoxelMaterialIds.HardWood &&
            p.Wear(SignCheckpointPart.Section2, new int3(1, 0, 0)) > 0 &&
            p.Material(SignCheckpointPart.Section3, new int3(0, 0, 1)) == VoxelMaterialIds.Concrete;

        IEnumerator Arrange()
        {
            Erase(Order.Cover);
            Erase(Order.WideGate);
            yield return Wait(() => Order.Unlocked && Order.GateOpen && EM.HasComponent<PhysicsMass>(Order.Tray), "open staging locks");
            Check(Order.TryReleaseTray(), "unclip originals");
            yield return Wait(() => Order.Ready, "detached");
            var panel = Order.SectionEntity(1);
            CarveCell(panel, int3.zero, 50000);
            CarveCell(panel, new int3(1, 0, 0), 1);
            var lost = Order.SectionEntity(2);
            Erase(lost);
            yield return Wait(() => !HasCells(lost) && !HasRelief(panel, int3.zero) && Order.Ready, "damage settled");
            Check(Order.Replace(2) && !Order.Replace(2), "single marked replacement");
            yield return Wait(() => Order.Ready, "replacement ready");
            Seat(0);
            Seat(2);
            EM.SetComponentData(panel, LocalTransform.FromPosition(new float3(120, -15, 120)));
            yield return Wait(() => Order.Ready, "safe capture boundary");
        }

        void Seat(int slot)
        {
            var e = Order.SectionEntity(slot);
            Player.Recenter(Order.TablePoint + new float3(0, -.26f, -1.9f));
            EM.SetComponentData(e, LocalTransform.FromPosition(Order.DockPoint(slot)));
            EM.SetComponentData(Player.Player, new HeldObject { Target = e });
            Check(Order.TryPlace(e), "seat " + slot);
        }

        void Erase(Entity e)
        {
            var h = EM.GetComponentData<VoxelVolumeHeader>(e);
            var b = EM.GetComponentData<VoxelLocalBounds>(e);
            var t = EM.GetComponentData<LocalTransform>(e);
            float3 half = (float3)h.VoxelDims * h.VoxelSize * .5f;
            Send(VoxelDamageCommand.Obb(e, t.TransformPoint(b.GridOriginOffset + half), half + .003f, t.Rotation, 50000, 0));
        }

        void CarveCell(Entity e, int3 c, float energy)
        {
            var h = EM.GetComponentData<VoxelVolumeHeader>(e);
            var b = EM.GetComponentData<VoxelLocalBounds>(e);
            var t = EM.GetComponentData<LocalTransform>(e);
            float3 center = t.TransformPoint(b.GridOriginOffset + ((float3)c + .5f) * h.VoxelSize);
            Send(VoxelDamageCommand.Obb(e, center, new float3(.46f * h.VoxelSize), t.Rotation, energy, 0));
        }

        void Send(VoxelDamageCommand hit)
        {
            using var commands = EM.CreateEntityQuery(ComponentType.ReadWrite<VoxelDamageCommand>());
            commands.GetSingletonBuffer<VoxelDamageCommand>().Add(hit);
        }

        bool HasRelief(Entity e, int3 c)
        {
            var h = EM.GetComponentData<VoxelVolumeHeader>(e);
            return VoxelVolumeFactory.GetArena(EM).GetMaterial(h.ArenaMacroOffset, h.BrickDims, c) != 0;
        }

        bool HasCells(Entity e) => EM.HasComponent<VoxelVolumeHeader>(e) &&
            EM.GetComponentData<VoxelVolumeHeader>(e).ActiveVoxelCount > 0;

        static IEnumerator ClickMenu(float guiY)
        {
            float scale = Mathf.Clamp(Mathf.Min(Screen.width / 960f, Screen.height / 600f), .25f, 1.8f);
            var point = new Vector2(Screen.width * .07f + 190f * scale, Screen.height * .5f - (guiY - 255f) * scale);
            var mouse = InputSystem.AddDevice<Mouse>();
            InputSystem.QueueStateEvent(mouse, new MouseState { position = point }.WithButton(MouseButton.Left));
            yield return null;
            InputSystem.QueueStateEvent(mouse, new MouseState { position = point });
            yield return null;
            InputSystem.RemoveDevice(mouse);
        }

        static IEnumerator Wait(Func<bool> condition, string step)
        {
            double until = Time.realtimeSinceStartupAsDouble + 15;
            while (!condition() && Time.realtimeSinceStartupAsDouble < until) yield return null;
            Check(condition(), step);
        }

        static void Check(bool ok, string step)
        {
            if (!ok) throw new InvalidOperationException("[CheckpointSmoke] " + step);
        }
    }
}
