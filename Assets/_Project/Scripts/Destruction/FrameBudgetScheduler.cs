using System.Diagnostics;
using Unity.Entities;

namespace VoxelTear.Destruction
{
    /// <summary>
    /// Общий лимит Tier 1 и солвера на один шаг симуляции одного мира.
    /// Очередь хранится без копирования: у отложенных OVV остаётся включён dirty-бит.
    /// Выполняется минимум одна целая задача очереди, даже если она сама дороже лимита.
    /// </summary>
    public struct FrameBudgetScheduler : IComponentData
    {
        public const double Milliseconds = 2.5;
        public double Frame;
        public long Start;

        public static long Begin(EntityManager em, double frame)
        {
            using var q = em.CreateEntityQuery(ComponentType.ReadWrite<FrameBudgetScheduler>());
            if (q.IsEmpty) return Stopwatch.GetTimestamp(); // изолированный World без системы урона
            var budget = q.GetSingleton<FrameBudgetScheduler>();
            if (budget.Start == 0 || budget.Frame != frame)
            {
                budget.Start = Stopwatch.GetTimestamp();
                budget.Frame = frame;
                q.SetSingleton(budget);
            }
            return budget.Start;
        }

        public static bool Exhausted(long start) =>
            (Stopwatch.GetTimestamp() - start) * 1000.0 >= Milliseconds * Stopwatch.Frequency;
    }
}
