// Placemaker — whole-city preview overlay (GPL-3.0).
//
// Draws the planned skeleton while the preview or build page shows a plan: blocks tinted by their
// land-use element, roads as class-coloured lines (underground pieces dashed violet), and small
// markers for planned water / sewage / power facilities and service buildings. Filled block layers
// are rebuilt only when the plan changes.

using System;
using System.Collections.Generic;
using Colossal.Mathematics;
using Game;
using Game.Rendering;
using Placemaker.Core.City;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Scripting;

namespace Placemaker.Game.Overlay
{
    public sealed class PlacemakerOverlaySystem : GameSystemBase
    {
        private static readonly Color[] FamilyColors =
        {
            new Color(0.55f, 0.78f, 1.00f, 0.12f), // None
            new Color(0.55f, 0.90f, 0.52f, 0.24f), // ResidentialLow
            new Color(0.36f, 0.84f, 0.46f, 0.26f), // ResidentialMedium
            new Color(0.20f, 0.76f, 0.42f, 0.30f), // ResidentialHigh
            new Color(0.38f, 0.62f, 1.00f, 0.28f), // Commercial
            new Color(0.68f, 0.52f, 1.00f, 0.28f), // Office
            new Color(0.96f, 0.80f, 0.34f, 0.28f), // Industrial
            new Color(0.86f, 0.92f, 0.45f, 0.26f), // Agriculture
            new Color(0.20f, 0.62f, 0.30f, 0.28f), // Forestry
            new Color(0.72f, 0.62f, 0.54f, 0.28f), // Ore
            new Color(0.52f, 0.40f, 0.58f, 0.28f), // Oil
            new Color(0.85f, 0.87f, 0.90f, 0.12f), // Reserved
        };

        private OverlayRenderSystem _overlay;
        private FilledPreviewSystem _fill;
        private int _version = int.MinValue;
        private CityLayout _layout;
        private List<float3[]>[] _familyRings = Array.Empty<List<float3[]>>();
        private long[] _familySigs = Array.Empty<long>();
        private List<float3[]> _waterRings = new List<float3[]>();
        private List<float3[]> _sewageRings = new List<float3[]>();
        private List<float3[]> _powerRings = new List<float3[]>();
        private List<float3[]> _serviceRings = new List<float3[]>();
        private long _waterSig, _sewageSig, _powerSig, _serviceSig;
        private int _errors;

        [Preserve]
        protected override void OnCreate()
        {
            base.OnCreate();
            _overlay = World.GetOrCreateSystemManaged<OverlayRenderSystem>();
            _fill = World.GetOrCreateSystemManaged<FilledPreviewSystem>();
        }

        [Preserve]
        protected override void OnUpdate()
        {
            try
            {
                var city = Placemaker.Game.Services.City;
                var layout = city?.PreviewLayout;
                var buffer = _overlay.GetBuffer(out JobHandle deps);
                deps.Complete();
                _fill.BeginFrame();
                if (layout != null) DrawCity(buffer, layout, city.PreviewVersion);
                _fill.EndFrame();
            }
            catch (Exception e)
            {
                if (_errors++ < 10) Mod.Log.Error(e, "Placemaker: overlay failed");
            }
        }

        private void DrawCity(OverlayRenderSystem.Buffer buffer, CityLayout layout, int version)
        {
            if (version != _version || !ReferenceEquals(layout, _layout))
            {
                _version = version;
                _layout = layout;
                RebuildLayers(layout);
            }

            for (int k = 0; k < _familyRings.Length; k++)
                if (_familyRings[k].Count > 0)
                    _fill.SetLayer("cityFamily" + k, _familyRings[k], FamilyColors[k], -92.5f, _familySigs[k]);
            SetMarkerLayer("cityWater", _waterRings, new Color(0.30f, 0.72f, 1f, 0.85f), _waterSig);
            SetMarkerLayer("citySewage", _sewageRings, new Color(0.72f, 0.50f, 0.28f, 0.85f), _sewageSig);
            SetMarkerLayer("cityPower", _powerRings, new Color(1f, 0.85f, 0.20f, 0.85f), _powerSig);
            SetMarkerLayer("cityService", _serviceRings, new Color(1f, 0.42f, 0.62f, 0.85f), _serviceSig);

            float w = LineWidth();
            foreach (var e in layout.Roads)
            {
                Color c;
                float width;
                switch (e.Class)
                {
                    case CityRoadClass.Highway: c = new Color(1f, 0.65f, 0.36f, 0.95f); width = w * 2.2f; break;
                    case CityRoadClass.Arterial: c = new Color(0.56f, 0.89f, 1f, 0.95f); width = w * 1.7f; break;
                    case CityRoadClass.Collector: c = new Color(0.53f, 0.9f, 0.64f, 0.9f); width = w * 1.25f; break;
                    default: c = new Color(0.74f, 0.8f, 0.86f, 0.75f); width = w * 0.8f; break;
                }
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

        private void SetMarkerLayer(string key, List<float3[]> rings, Color color, long sig)
        {
            if (rings.Count > 0) _fill.SetLayer(key, rings, color, -93.0f, sig);
        }

        private void RebuildLayers(CityLayout layout)
        {
            _familyRings = new List<float3[]>[FamilyColors.Length];
            _familySigs = new long[FamilyColors.Length];
            for (int k = 0; k < _familyRings.Length; k++) _familyRings[k] = new List<float3[]>();
            var site = layout.Site;
            var fam = layout.LandUse?.BlockFamily;
            foreach (var b in layout.Blocks)
            {
                var r = b.Ring;
                float y = site.HeightAt(b.Center) + 0.35f;
                int f = fam != null && b.Index >= 0 && b.Index < fam.Length ? (int)fam[b.Index] : 0;
                if (f < 0 || f >= _familyRings.Length) f = 0;
                _familyRings[f].Add(new[]
                {
                    new float3(r[0].x, y, r[0].y),
                    new float3(r[1].x, y, r[1].y),
                    new float3(r[2].x, y, r[2].y),
                    new float3(r[3].x, y, r[3].y),
                });
            }
            for (int k = 0; k < _familyRings.Length; k++) _familySigs[k] = FilledPreviewSystem.Signature(_familyRings[k]);

            _waterRings = new List<float3[]>();
            _sewageRings = new List<float3[]>();
            _powerRings = new List<float3[]>();
            _serviceRings = new List<float3[]>();
            if (layout.Utilities?.Buildings != null)
                foreach (var ub in layout.Utilities.Buildings)
                {
                    float y = site.HeightAt(ub.Position.xz) + 0.6f;
                    var ring = Square(ub.Position, y, 10f);
                    if (ub.Kind == CityUtilityKind.Water) _waterRings.Add(ring);
                    else if (ub.Kind == CityUtilityKind.Sewage) _sewageRings.Add(ring);
                    else _powerRings.Add(ring);
                }
            if (layout.Services?.Buildings != null)
                foreach (var sb in layout.Services.Buildings)
                {
                    float y = site.HeightAt(sb.Position.xz) + 0.6f;
                    _serviceRings.Add(Square(sb.Position, y, 10f));
                }
            _waterSig = FilledPreviewSystem.Signature(_waterRings);
            _sewageSig = FilledPreviewSystem.Signature(_sewageRings);
            _powerSig = FilledPreviewSystem.Signature(_powerRings);
            _serviceSig = FilledPreviewSystem.Signature(_serviceRings);
        }

        private static float3[] Square(float3 at, float y, float half)
        {
            return new[]
            {
                new float3(at.x - half, y, at.z - half),
                new float3(at.x + half, y, at.z - half),
                new float3(at.x + half, y, at.z + half),
                new float3(at.x - half, y, at.z + half),
            };
        }

        private static float LineWidth()
        {
            var cam = Camera.main;
            if (cam == null) return 1f;
            float h = cam.transform.position.y;
            return math.clamp(math.max(10f, h) * 0.0022f, 0.25f, 6f);
        }
    }
}
