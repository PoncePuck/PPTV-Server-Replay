using System.Collections.Generic;

namespace PuckReplayMod
{
    // Bridges Competitive Adjustments' rink/goal geometry into replays. CA exposes the values
    // as a raw float[] (see CompetitiveAdjustments.ReplayDims.CurrentDims, read by reflection
    // in CompAdjustDimsSource); FromValues maps that array into a CompAdjustDimsPayload. The
    // query helper then lets playback and analytics ask "what was the rink at tick T?".
    //
    // Array layout (append-only contract with CA):
    //   [0] schema version   [1..3] arena scale X/Y/Z   [4..6] arena offset X/Y/Z
    //   [7..9] goal size X/Y/Z   [10] goal thickness   [11] goal back offset
    // Every slot is read defensively, so a shorter (older) or longer (future) array never
    // throws: a missing slot keeps its vanilla default.
    public static class CompAdjustDimsCodec
    {
        public static CompAdjustDimsPayload FromValues(float[] v)
        {
            var p = new CompAdjustDimsPayload();
            if (v == null)
            {
                return p;
            }

            p.ArenaScaleX = At(v, 1, 1f);
            p.ArenaScaleY = At(v, 2, 1f);
            p.ArenaScaleZ = At(v, 3, 1f);
            p.ArenaOffsetX = At(v, 4, 0f);
            p.ArenaOffsetY = At(v, 5, 0f);
            p.ArenaOffsetZ = At(v, 6, 0f);
            p.GoalSizeX = At(v, 7, 1f);
            p.GoalSizeY = At(v, 8, 1f);
            p.GoalSizeZ = At(v, 9, 1f);
            p.GoalThickness = At(v, 10, 1f);
            p.GoalBackOffset = At(v, 11, 0f);
            return p;
        }

        // The geometry in effect at a tick: the most recent CompAdjustDims event at or before
        // it. Returns false when the match carries none (a vanilla rink), which the caller
        // reads as "assume defaults".
        public static bool TryGetDimsAtTick(IReadOnlyList<ReplayEventDto> events, int tick, out CompAdjustDimsPayload dims)
        {
            dims = null;
            if (events == null)
            {
                return false;
            }

            for (int i = 0; i < events.Count; i++)
            {
                ReplayEventDto e = events[i];
                if (e == null || e.Tick > tick || e.Type != "CompAdjustDims")
                {
                    continue;
                }

                if (e.Payload is CompAdjustDimsPayload payload)
                {
                    dims = payload; // events are in ascending tick order, so the last match wins
                }
            }

            return dims != null;
        }

        private static float At(float[] v, int index, float fallback)
        {
            return index >= 0 && index < v.Length ? v[index] : fallback;
        }
    }
}
