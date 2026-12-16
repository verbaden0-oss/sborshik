#if WORKSHOP_CHECKPOINT_INTERRUPT_QA
using System;
using System.IO;
using System.Text;
using System.Threading;
using UnityEngine;

namespace VoxelTear.Sandbox
{
    /// <summary>Available only in the separately built fault-probe player with an isolated QA token.</summary>
    internal static class CheckpointInterruptProbe
    {
        internal static Action<SaveStage> Hook(string directory, string nonce) => stage =>
        {
            if (stage != SaveStage.TempFlushed) return;
            if (!Guid.TryParseExact(nonce, "N", out var key) || key == Guid.Empty ||
                Path.GetFileName(directory) != "ProfileQA-" + key.ToString("N"))
                throw new IOException("Refusing fault injection outside the QA nonce directory.");
            int pid;
            using (var self = System.Diagnostics.Process.GetCurrentProcess()) pid = self.Id;
            var markerPath = Path.Combine(directory, "interrupt.ready");
            using (var marker = new FileStream(markerPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read,
                       1024, FileOptions.WriteThrough))
            {
                byte[] payload = Encoding.UTF8.GetBytes(
                    $"VT-CHECKPOINT-INTERRUPT 1\nnonce={key:N}\npid={pid}\nphase=TempFlushed\n");
                marker.Write(payload, 0, payload.Length);
                marker.Flush(true);
            }
            Debug.Log($"[CheckpointSmoke] INTERRUPT READY token={key:N}; pid={pid}; TempFlushed");
            // Harness may stop precisely this child only after validating its process handle and marker.
            // Without the harness, time out as an unsuccessful save without touching either canonical file.
            Thread.Sleep(TimeSpan.FromSeconds(35));
            throw new IOException("QA interrupt timeout. Transaction deliberately not committed.");
        };
    }
}
#endif
