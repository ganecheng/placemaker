// Placemaker — City mode, V9: underpasses where a city road crosses the highway corridor (GPL-3.0).
//
// An underpass is a vertical profile along one straight grid road edge (A -> B):
//   ground (normal road) -> ramp down (tunnel) -> deep tunnel under the highway -> ramp up (tunnel) -> ground
// The tunnel pieces are emitted with the game's Tunnel composition flag (PlannedNet.Tunnel) so they pass
// under the highway at grade without touching it; the ground and deep depths are planned here.
//
// All dimensions are settings constants (CityLayoutSettings) and asserted by unit tests.

using System;
using System.Collections.Generic;
using Unity.Mathematics;

namespace Placemaker.Core.City
{
    /// <summary>(V9) One piece of a road's vertical underpass profile along its straight edge.</summary>
    public sealed class CityTunnelPiece
    {
        /// <summary>Stations along the edge A -> B as fractions 0..1.</summary>
        public float T0, T1;
        /// <summary>True = tunnel composition (ramp or deep section, given PlannedNet.Tunnel); false = normal ground road.</summary>
        public bool Tunnel;
        /// <summary>True on the covered section under the highway corridor (full TunnelCover depth).</summary>
        public bool Deep;
        /// <summary>(V10) Ground cover this tunnel section needs (0 = the highway corridor cover, CityLayoutSettings.TunnelCover).</summary>
        public float MinCover;
        /// <summary>World heights of the piece ends (used when Tunnel; ground pieces follow the terrain).</summary>
        public float Y0, Y1;
    }

    /// <summary>(V9) Ground heights along one straight road edge, sampled every metre.</summary>
    public sealed class CityEdgeTerrain
    {
        public float Length;
        public float[] H;

        public static CityEdgeTerrain Build(float2 a, float2 b, Func<float2, float> height)
        {
            float len = math.distance(a, b);
            int n = math.max(2, (int)math.ceil(len) + 1);
            var t = new CityEdgeTerrain { Length = len, H = new float[n] };
            for (int i = 0; i < n; i++)
            {
                float s = len * i / (n - 1);
                t.H[i] = height(math.lerp(a, b, len > 0.01f ? s / len : 0f));
            }
            return t;
        }

        public float At(float s)
        {
            if (H == null || H.Length == 0) return 0f;
            s = math.clamp(s, 0f, Length);
            float f = Length > 0.01f ? s / Length * (H.Length - 1) : 0f;
            int i = (int)f;
            if (i >= H.Length - 1) return H[H.Length - 1];
            return math.lerp(H[i], H[i + 1], f - i);
        }
    }

    public static class CityUnderpass
    {
        public const float Eps = 0.01f;

        /// <summary>(V9/V10) Required corridor along an edge, in stations from A and the sine of the crossing angle.</summary>
        public struct Crossing
        {
            public float S, Sin;
            /// <summary>(V10) Half-width of the crossed corridor in metres; 0 = the highway corridor (HighwayPrefabWidth/2 + clearance).</summary>
            public float Half;
            /// <summary>(V10) Ground cover required under this crossing; 0 = the highway cover (CityLayoutSettings.TunnelCover).</summary>
            public float Cover;
            public Crossing(float s, float sin, float half = 0f, float cover = 0f) { S = s; Sin = sin; Half = half; Cover = cover; }
        }

        /// <summary>
        /// (V9) Build the underpass profile of a road edge for the given highway crossings (carriageway crossings,
        /// stations in metres from A). Returns false (with a reason) when no compliant profile fits:
        /// the edge is too short, the terrain is too steep or the tunnel would be too long.
        /// </summary>
        public static bool TryBuild(float roadWidth, CityEdgeTerrain terrain, IReadOnlyList<Crossing> crossings, CityLayoutSettings st,
            out CityTunnelPiece[] pieces, out string why, out float coverMin)
        {
            pieces = null;
            why = "";
            coverMin = 0f;
            if (terrain == null || crossings == null || crossings.Count == 0 || terrain.Length < 2f) { why = "no edge"; return false; }
            float len = terrain.Length;
            float grade = math.max(0.01f, st.TunnelMaxGrade);
            float cover = math.max(0f, st.TunnelCover);
            float lead = math.max(0f, st.TunnelJunctionLead);
            float stripHalf = math.max(0.5f, st.HighwayPrefabWidth * 0.5f + st.Clearance);

            // corridor intervals: each crossing covers its own width (+ clearance) along the edge
            var raw = new List<(double2 Iv, float Cover)>(crossings.Count);
            foreach (var c in crossings)
            {
                if (c.Sin < 0.05f) { why = "crossing too shallow"; return false; }
                float sin = math.clamp(c.Sin, 0.08f, 1f);
                float half = (c.Half > 0f ? c.Half : stripHalf) / sin;
                float a0 = c.S - half, a1 = c.S + half;
                if (a1 <= 0f || a0 >= len) continue;
                raw.Add((new double2(math.max(0f, a0), math.min(len, a1)), c.Cover > 0f ? c.Cover : cover));
            }
            if (raw.Count == 0) { why = "crossing outside edge"; return false; }
            raw.Sort((x, y) => x.Iv.x.CompareTo(y.Iv.x));
            var merged = new List<(float A, float B, float Cover)>();
            foreach (var iv in raw)
            {
                if (merged.Count > 0 && iv.Iv.x <= merged[merged.Count - 1].B + 1f)
                {
                    var last = merged[merged.Count - 1];
                    merged[merged.Count - 1] = (last.A, math.max(last.B, (float)iv.Iv.y), math.max(last.Cover, iv.Cover));
                }
                else merged.Add(((float)iv.Iv.x, (float)iv.Iv.y, iv.Cover));
            }

            var list = new List<CityTunnelPiece>();
            float cursor = 0f;
            float totalTunnel = 0f;
            float totalCover = float.MaxValue;
            bool anyTunnel = false;
            int corridors = 0;
            foreach (var iv in merged)
            {
                float a0 = iv.A, a1 = iv.B, coverUse = iv.Cover;
                if (a1 - a0 < 1f) { why = "corridor too narrow"; return false; }
                float minT = float.MaxValue;
                for (float s = a0; s <= a1 + 0.25f; s += 2f) minT = math.min(minT, terrain.At(math.min(s, a1)));
                minT = math.min(minT, math.min(terrain.At(a0), terrain.At(a1)));
                float yDeep = minT - coverUse;

                float sL = FindRamp(terrain, a0, yDeep, grade, lead, roadWidth, forward: false);
                if (float.IsNaN(sL)) { why = $"no left ramp at {a0:F0} m"; return false; }
                float sR = FindRamp(terrain, a1, yDeep, grade, lead, roadWidth, forward: true);
                if (float.IsNaN(sR)) { why = $"no right ramp at {a1:F0} m"; return false; }
                if (sL < cursor + 0.5f) { why = "profiles overlap"; return false; }
                float tunnelLen = sR - sL;
                if (tunnelLen < st.TunnelPortalSpacing) { why = $"portals too close ({tunnelLen:F0} m)"; return false; }
                totalTunnel += tunnelLen;

                if (sL - cursor > 0.5f) list.Add(new CityTunnelPiece { T0 = cursor / len, T1 = sL / len, Tunnel = false });
                AddRamp(list, terrain, sL, a0, yDeep, len);
                list.Add(new CityTunnelPiece { T0 = a0 / len, T1 = a1 / len, Tunnel = true, Deep = true, MinCover = coverUse, Y0 = yDeep, Y1 = yDeep });
                AddRamp(list, terrain, sR, a1, yDeep, len);
                // minimum cover over the covered highway corridor
                for (float s = a0; s <= a1 + 0.25f; s += 2f) totalCover = math.min(totalCover, terrain.At(math.min(s, a1)) - yDeep);
                cursor = sR;
                corridors++;
                anyTunnel = true;
            }
            if (!anyTunnel) { why = "no corridor"; return false; }
            if (totalTunnel > st.TunnelMaxLength + Eps) { why = $"tunnel too long ({totalTunnel:F0} m > {st.TunnelMaxLength:F0} m)"; return false; }
            if (len - cursor > 0.5f) list.Add(new CityTunnelPiece { T0 = cursor / len, T1 = 1f, Tunnel = false });
            if (list.Count < 2) { why = "empty profile"; return false; }
            pieces = list.ToArray();
            coverMin = totalCover;
            return true;
        }

        /// <summary>
        /// (V13) Road depth below the local ground (m) where the ramp splits into the open lowered approach and the
        /// tunnel-composition section. CS2 classifies a road edge as Tunnel only when both ends are ≥ 8 m below the
        /// ground and a sample is ≥ 12 m below; splitting at 10 m lets the game pick its own LowTransition portal
        /// mouth between a true lowered ramp and a true tunnel piece (forcing the Tunnel upgrade on the whole ramp
        /// put the portal rings at ground level and broke them).
        /// </summary>
        private const float PortalRelief = 10f;

        /// <summary>Adds the ramp from the ground station sGround down to the deep station sDeep (station order free).</summary>
        private static void AddRamp(List<CityTunnelPiece> list, CityEdgeTerrain terrain, float sGround, float sDeep, float yDeep, float len)
        {
            float yGround = terrain.At(sGround);
            float span = sDeep - sGround;
            if (Math.Abs(span) < 1f)
            {
                list.Add(new CityTunnelPiece { T0 = Math.Min(sGround, sDeep) / len, T1 = Math.Max(sGround, sDeep) / len, Tunnel = true, Y0 = yGround, Y1 = yDeep });
                return;
            }
            float yAt(float s) => yGround + (yDeep - yGround) * ((s - sGround) / span);
            float sPortal = float.NaN;
            int steps = Math.Max(2, (int)(Math.Abs(span) / 2f));
            for (int i = 1; i < steps; i++)
            {
                float s = sGround + span * (i / (float)steps);
                if (terrain.At(s) - yAt(s) >= PortalRelief) { sPortal = s; break; }
            }
            if (!float.IsNaN(sPortal) && Math.Abs(sPortal - sGround) > 4f && Math.Abs(sDeep - sPortal) > 4f)
            {
                float yP = yAt(sPortal);
                if (span > 0)
                {
                    list.Add(new CityTunnelPiece { T0 = sGround / len, T1 = sPortal / len, Tunnel = true, Y0 = yGround, Y1 = yP });
                    list.Add(new CityTunnelPiece { T0 = sPortal / len, T1 = sDeep / len, Tunnel = true, Y0 = yP, Y1 = yDeep });
                }
                else
                {
                    // up-ramp: stations increase from the deep end (sDeep) to the ground end (sGround)
                    list.Add(new CityTunnelPiece { T0 = sDeep / len, T1 = sPortal / len, Tunnel = true, Y0 = yDeep, Y1 = yP });
                    list.Add(new CityTunnelPiece { T0 = sPortal / len, T1 = sGround / len, Tunnel = true, Y0 = yP, Y1 = yGround });
                }
                return;
            }
            if (span > 0)
                list.Add(new CityTunnelPiece { T0 = sGround / len, T1 = sDeep / len, Tunnel = true, Y0 = yGround, Y1 = yDeep });
            else
                list.Add(new CityTunnelPiece { T0 = sDeep / len, T1 = sGround / len, Tunnel = true, Y0 = yDeep, Y1 = yGround });
        }

        /// <summary>
        /// Largest possible ramp end station on one side of a covered corridor (aAnchor) down to the deep height.
        /// Scans away from the corridor until the ramp grade, the ground clearance along the ramp and the
        /// junction lead all hold. NaN when no ramp fits before the lead limit.
        /// </summary>
        private static float FindRamp(CityEdgeTerrain t, float aAnchor, float yDeep, float grade, float lead, float roadWidth, bool forward)
        {
            float len = t.Length;
            float allow = math.max(6f, roadWidth * 0.6f);   // the portal structure covers the first metres
            float maxRun = forward ? (len - lead) - aAnchor : aAnchor - lead;
            if (maxRun < 1f) return float.NaN;
            // Jump straight to the ramp length the slope needs at the terrain under the candidate end; the
            // fixed point usually settles in 2-3 steps (terrain slope changes the ground height along the ramp).
            float run = 1f;
            for (int iter = 0; iter < 200 && run <= maxRun + 0.001f; iter++)
            {
                float s = forward ? aAnchor + run : aAnchor - run;
                float h = t.At(s);
                if (h >= yDeep)
                {
                    float need = (h - yDeep) / grade;
                    if (need > run + 0.05f)
                    {
                        run = math.ceil(need);
                        continue;
                    }
                }
                if (RampOk(t, s, aAnchor, yDeep, grade, allow, out _)) return s;
                run += 2f;
            }
            return float.NaN;
        }

        private static bool RampOk(CityEdgeTerrain t, float groundS, float anchorS, float yDeep, float grade, float allow, out float slope)
        {
            slope = 0f;
            float run = math.abs(anchorS - groundS);
            if (run < 0.5f) return false;
            float h = t.At(groundS);
            if (h < yDeep) return false;
            slope = (h - yDeep) / run;
            if (slope > grade + 0.002f) return false;
            float dir = anchorS > groundS ? 1f : -1f;
            float start = groundS + dir * math.min(allow, run * 0.5f);
            float end = anchorS - dir * 0.5f;
            float span = end - start;
            if (span * dir > 0.5f)
            {
                int steps = math.max(2, (int)(math.abs(span) / 2f));
                for (int i = 0; i <= steps; i++)
                {
                    float u = math.lerp(start, end, i / (float)steps);
                    float y = math.lerp(h, yDeep, (u - groundS) / (anchorS - groundS));
                    if (y > t.At(u) - 0.1f) return false;   // the tunnel would come out of the ground
                }
            }
            return true;
        }
    }
}
