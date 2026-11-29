using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Pathologic2WorldTuner
{
    /// <summary>Time spent per named item (a hooked method or type) within one frame. Indexed, no strings per call.</summary>
    internal sealed class FrameTimes
    {
        public readonly List<int> Idx = new List<int>();
        public double[] Ms = new double[0];
        public int[] Calls = new int[0];
        public double Total;

        public void Ensure(int n)
        {
            if (Ms.Length != n)
            {
                Ms = new double[n];
                Calls = new int[n];
                Idx.Clear();
                Total = 0;
            }
        }

        public void Reset()
        {
            foreach (int i in Idx) { Ms[i] = 0; Calls[i] = 0; }
            Idx.Clear();
            Total = 0;
        }

        public void Add(int i, double ms)
        {
            if (i < 0 || i >= Ms.Length) return;
            if (Calls[i] == 0) Idx.Add(i);
            Ms[i] += ms;
            Calls[i]++;
            Total += ms;
        }
    }

    /// <summary>Totals over a recording for a set of named items, and the per-frame text for spikes.</summary>
    internal sealed class TimedGroup
    {
        public string[] Names = new string[0];
        private double[] totalMs = new double[0], spikeMs = new double[0], maxFrame = new double[0];
        private long[] calls = new long[0];
        private int[] framesUsed = new int[0];
        private readonly List<int> order = new List<int>();
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        public void Prepare(string[] names)
        {
            int n = names.Length;
            Names = names;
            totalMs = new double[n];
            spikeMs = new double[n];
            maxFrame = new double[n];
            calls = new long[n];
            framesUsed = new int[n];
        }

        /// <summary>Adds the frame to the totals; for a spike, the items that took minMs or more: "Name ms (calls)".</summary>
        public string Frame(FrameTimes f, bool spike, double minMs, int top)
        {
            foreach (int i in f.Idx)
            {
                if (i >= totalMs.Length) continue;
                totalMs[i] += f.Ms[i];
                calls[i] += f.Calls[i];
                framesUsed[i]++;
                if (f.Ms[i] > maxFrame[i]) maxFrame[i] = f.Ms[i];
                if (spike) spikeMs[i] += f.Ms[i];
            }
            if (!spike) return "";
            order.Clear();
            foreach (int i in f.Idx)
            {
                if (f.Ms[i] >= minMs) order.Add(i);
            }
            order.Sort((x, y) => f.Ms[y].CompareTo(f.Ms[x]));
            var sb = new StringBuilder();
            sb.Append(f.Total.ToString("0.0", Inv)).Append(" ms in all");
            for (int k = 0; k < order.Count && k < top; k++)
            {
                int i = order[k];
                sb.Append("; ").Append(Names[i]).Append(' ').Append(f.Ms[i].ToString("0.0", Inv)).Append(" (").Append(f.Calls[i]).Append(')');
            }
            return sb.ToString();
        }

        public void WriteCsv(string path, string firstColumn)
        {
            var idx = new List<int>();
            for (int i = 0; i < Names.Length; i++)
            {
                if (calls[i] > 0) idx.Add(i);
            }
            idx.Sort((a, c) => totalMs[c].CompareTo(totalMs[a]));
            var sb = new StringBuilder(firstColumn + ",calls,frames,total_ms,avg_us_per_call,avg_ms_per_frame_used,max_in_one_frame_ms,ms_in_spikes\n");
            foreach (int i in idx)
            {
                sb.Append(Names[i]).Append(',').Append(calls[i]).Append(',').Append(framesUsed[i]).Append(',')
                    .Append(totalMs[i].ToString("0.0", Inv)).Append(',')
                    .Append((totalMs[i] * 1000.0 / calls[i]).ToString("0.0", Inv)).Append(',')
                    .Append((totalMs[i] / framesUsed[i]).ToString("0.000", Inv)).Append(',')
                    .Append(maxFrame[i].ToString("0.00", Inv)).Append(',')
                    .Append(spikeMs[i].ToString("0.0", Inv)).Append('\n');
            }
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        }
    }
}
