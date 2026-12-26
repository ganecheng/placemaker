// Placemaker — City mode (V2/V3): map preview of a reviewed plan on the existing overlay (GPL-3.0).
//
// Blocks are drawn as a faint fill coloured by their land-use family (V3: green homes, blue shops,
// purple offices, teal mixed, yellow industry, grey reserved), rebuilt only when the plan changes;
// each planned road is one line coloured by class and width: highway orange, arterial blue,
// collector green, local grey; (V9) the tunnel ramp / tunnel sections of a highway underpass are
// drawn as violet dashes. Drawn only while the city page shows a reviewed plan.

using System.Collections.Generic;
using Colossal.Mathematics;
using Game.Rendering;
using Placemaker.Core.City;
using Unity.Mathematics;
using UnityEngine;

namespace Placemaker.Game.Overlay
{
    public sealed partial class PlacemakerOverlaySystem
    {
        private int _cityVersion = int.MinValue;
        private CityLayout _cityLayout;
        private List<float3[]>[] _cityRings = new List<float3[]>[0];
        private long[] _citySigs = new long[0];

        private static readonly Color[] CityFamilyColors =
        {
            new Color(0.55f, 0.78f, 1f, 0.14f),    // None
            new Color(0.42f, 0.86f, 0.45f, 0.26f), // Residential
            new Color(0.38f, 0.62f, 1.00f, 0.26f), // Commercial
            new Color(0.68f, 0.52f, 1.00f, 0.26f), // Office
            new Color(0.30f, 0.86f, 0.82f, 0.26f), // Mixed
            new Color(0.96f, 0.80f, 0.34f, 0.26f), // Industrial
            new Color(0.85f, 0.87f, 0.90f, 0.14f), // Reserved
        };

        private void DrawCityPreview(OverlayRenderSystem.Buffer buffer, float w)
        {
            var city = Services.City;
            var layout = city?.PreviewLayout;
            if (layout == null) return;
            int ver = city.PreviewVersion;
            if (ver != _cityVersion || !ReferenceEquals(layout, _cityLayout))
            {
                _cityVersion = ver;
                _cityLayout = layout;
                _cityRings = new List<float3[]>[CityFamilyColors.Length];
                for (int k = 0; k < _cityRings.Length; k++) _cityRings[k] = new List<float3[]>();
                _citySigs = new long[_cityRings.Length];
                var site = layout.Site;
                var fam = layout.LandUse?.BlockFamily;
                foreach (var b in layout.Blocks)
                {
                    var r = b.Ring;
                    float y = site.HeightAt(b.Center) + 0.35f;
                    int f = fam != null && b.Index >= 0 && b.Index < fam.Length ? (int)fam[b.Index] : 0;
                    if (f < 0 || f >= _cityRings.Length) f = 0;
                    _cityRings[f].Add(new[]
                    {
                        new float3(r[0].x, y, r[0].y),
                        new float3(r[1].x, y, r[1].y),
                        new float3(r[2].x, y, r[2].y),
                        new float3(r[3].x, y, r[3].y),
                    });
                }
                for (int k = 0; k < _cityRings.Length; k++) _citySigs[k] = FilledPreviewSystem.Signature(_cityRings[k]);
            }
            for (int k = 0; k < _cityRings.Length; k++)
                if (_cityRings[k].Count > 0)
                    _fill.SetLayer("cityBlocks" + k, _cityRings[k], CityFamilyColors[k], -92.5f, _citySigs[k]);

            foreach (var e in layout.Roads)
            {
                Color c;
                float width;
                switch (e.Class)
                {
                    case CityRoadClass.Highway:
                        c = new Color(1f, 0.65f, 0.36f, 0.95f); width = w * 2.2f; break;
                    case CityRoadClass.Arterial:
                        c = new Color(0.56f, 0.89f, 1f, 0.95f); width = w * 1.7f; break;
                    case CityRoadClass.Collector:
                        c = new Color(0.53f, 0.9f, 0.64f, 0.9f); width = w * 1.25f; break;
                    default:
                        c = new Color(0.74f, 0.8f, 0.86f, 0.75f); width = w * 0.8f; break;
                }
                // (V9) underpass pieces: ground pieces keep the road colour; the tunnel ramp / tunnel / ramp pieces
                // are drawn as violet dashes so a preview shows where the road dives under the highway.
                var prof = e.TunnelProfile;
                if (prof != null && prof.Length > 0)
                {
                    Color tc = new Color(0.76f, 0.56f, 1f, 0.95f);
                    foreach (var pc in prof)
                    {
                        float3 a = math.lerp(e.A, e.D, pc.T0), d = math.lerp(e.A, e.D, pc.T1);
                        if (!pc.Tunnel) { buffer.DrawLine(c, new Line3.Segment(a, d), width); continue; }
                        for (int k = 0; k < 3; k++)
                        {
                            float f0 = (k + 0.15f) / 3f, f1 = (k + 0.70f) / 3f;
                            buffer.DrawLine(tc, new Line3.Segment(math.lerp(a, d, f0), math.lerp(a, d, f1)), width * 0.9f);
                        }
                    }
                    continue;
                }
                buffer.DrawLine(c, new Line3.Segment(e.A, e.D), width);
            }
        }
    }
}
