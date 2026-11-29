using UnityEngine;

namespace Pathologic2WorldTuner
{
    /// <summary>Tab "Screen Effects": what the player's states, hits and events do to the picture.</summary>
    internal static partial class Menu
    {
        private static void DrawScreenFx()
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label("Kinds of effect (all sources)", headerStyle);
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("All to game values", GUILayout.Width(170)))
            {
                pending.Clear();
                ScreenFx.ResetAll();
                Plugin.RequestSave();
            }
            GUILayout.EndHorizontal();
            foreach (ScreenFx.Channel c in ScreenFx.Channels)
            {
                FloatRow(c.Label, c.Scale, 0f, 3f, 0.05f, Mode.Scale, 1f, v => v <= 0f ? "off" : $"x{v:0.00}");
            }
            GUILayout.Label("Each kind of change, whatever causes it. Colour shifts are saturation, contrast, brightness and warmth; the " +
                            "landing kick after a jump has its own setting on the Time & Player tab.", hintStyle);

            GUILayout.Space(10);
            GUILayout.Label("Sources", headerStyle);
            float now = Time.unscaledTime;
            foreach (ScreenFx.Source s in ScreenFx.Sources)
            {
                bool active = now - s.LastSeen < 1f;
                FloatRow(active ? s.Label + "  (active)" : s.Label, s.Scale, 0f, 3f, 0.05f, Mode.Scale, 1f, v => v <= 0f ? "off" : $"x{v:0.00}");
            }
            GUILayout.Label("A source is marked active while its effect is on the screen (only while this tab is open). Low health stays " +
                            "until you heal, the infected district one while you are in such a district. The final strength is the " +
                            "source's value times the kind's.", hintStyle);
        }
    }
}
