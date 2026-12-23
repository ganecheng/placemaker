// Placemaker — City mode (V2): map preview of a reviewed plan on the existing overlay (GPL-3.0).
//
// Blocks are drawn as a faint blue tint (FilledPreviewSystem, rebuilt only when the plan changes);
// each planned road is one line coloured by class and width: highway orange, arterial blue,
// collector green, local grey. Drawn only while the city page shows a reviewed plan.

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
        private List<float3[]> _cityBlockRings = new List<float3[]>();
        private long _cityBlockSig;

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
                _cityBlockRings = new List<float3[]>(layout.Blocks.Count);
                var site = layout.Site;
                foreach (var b in layout.Blocks)
                {
                    var r = b.Ring;
                    float y = site.HeightAt(b.Center) + 0.35f;
                    _cityBlockRings.Add(new[]
                    {
                        new float3(r[0].x, y, r[0].y),
                        new float3(r[1].x, y, r[1].y),
                        new float3(r[2].x, y, r[2].y),
                        new float3(r[3].x, y, r[3].y),
                    });
                }
                _cityBlockSig = FilledPreviewSystem.Signature(_cityBlockRings);
            }
            if (_cityBlockRings.Count > 0)
                _fill.SetLayer("cityBlocks", _cityBlockRings, new Color(0.55f, 0.78f, 1f, 0.14f), -92.5f, _cityBlockSig);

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
                buffer.DrawLine(c, new Line3.Segment(e.A, e.D), width);
            }
        }
    }
}
