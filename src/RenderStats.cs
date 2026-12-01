using System;
using System.IO;
using System.Text;
using Unity.Profiling;
using UnityEngine;

namespace Pathologic2WorldTuner
{
    /// <summary>
    /// Load recorder: the engine's render counters per frame (also available in a release build) into render.csv next to
    /// frames.csv: set-pass calls, batches, draw calls, visible skinned meshes, shadow casters, triangles, vertices, used
    /// textures. Read in Update, so each row is the rendering of the previous frame (its number is written).
    /// </summary>
    internal static class RenderStats
    {
        private static readonly string[] names =
        {
            "SetPass Calls Count", "Batches Count", "Draw Calls Count", "Visible Skinned Meshes Count",
            "Shadow Casters Count", "Triangles Count", "Vertices Count", "Used Textures Count", "Used Textures Bytes"
        };
        private static readonly string[] columns =
        {
            "setpass", "batches", "draw_calls", "skinned_visible", "shadow_casters", "triangles", "vertices", "textures", "textures_mb"
        };
        // plus: mip levels waiting to load, desired minus current texture memory (MB), upload time slice (ms)
        private static ProfilerRecorder[] recorders;
        private static StreamWriter output;
        private static readonly StringBuilder line = new StringBuilder(160);

        internal static void Start(string folder)
        {
            Stop();
            try
            {
                recorders = new ProfilerRecorder[names.Length];
                for (int i = 0; i < names.Length; i++) recorders[i] = ProfilerRecorder.StartNew(ProfilerCategory.Render, names[i]);
                output = new StreamWriter(Path.Combine(folder, "render.csv"), false, new UTF8Encoding(false), 1 << 16);
                output.WriteLine("frame," + string.Join(",", columns) + ",mips_pending,tex_missing_mb,upload_slice_ms");
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("Recorder: render counters not available: " + e.Message);
                Stop();
            }
        }

        internal static void Sample()
        {
            if (output == null) return;
            line.Clear();
            line.Append(Time.frameCount - 1);
            for (int i = 0; i < recorders.Length; i++)
            {
                long v = recorders[i].Valid ? recorders[i].LastValue : -1;
                if (i == recorders.Length - 1 && v > 0) v /= 1048576;
                line.Append(',').Append(v);
            }
            line.Append(',').Append((long)Texture.streamingTextureLoadingCount + (long)Texture.streamingTexturePendingLoadCount);
            line.Append(',').Append(((long)Texture.desiredTextureMemory - (long)Texture.currentTextureMemory) / 1048576);
            line.Append(',').Append(QualitySettings.asyncUploadTimeSlice);
            output.WriteLine(line.ToString());
        }

        internal static void Stop()
        {
            try { output?.Dispose(); } catch { }
            output = null;
            if (recorders != null)
            {
                foreach (ProfilerRecorder r in recorders) r.Dispose();
                recorders = null;
            }
        }
    }
}
