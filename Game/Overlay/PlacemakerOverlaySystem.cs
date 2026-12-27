// Placemaker — whole-city preview overlay (GPL-3.0).
//
// Draws the planned skeleton while the preview or build page shows a plan: blocks tinted by their
// land-use element (or by service coverage in heat-map mode), roads as class-coloured lines
// (underground pieces dashed violet), facility lots as filled footprints with 3D height columns,
// unserved / undeveloped blocks marked in red. Filled block layers are rebuilt only when the plan
// or the heat-map mode changes.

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

        // (V11) service coverage heat-map buckets (0 of 5 → 5 of 5 kinds covered)
        private static readonly Color[] HeatColors =
        {
            new Color(0.95f, 0.22f, 0.18f, 0.46f),
            new Color(0.98f, 0.48f, 0.20f, 0.42f),
            new Color(0.98f, 0.80f, 0.22f, 0.38f),
            new Color(0.62f, 0.88f, 0.30f, 0.36f),
            new Color(0.22f, 0.82f, 0.36f, 0.40f),
        };

        private OverlayRenderSystem _overlay;
        private FilledPreviewSystem _fill;
        private int _version = int.MinValue;
        private bool _heat;
        private CityLayout _layout;
        private List<float3[]>[] _familyRings = Array.Empty<List<float3[]>>();
        private long[] _familySigs = Array.Empty<long>();
        private List<float3[]>[] _heatRings = new List<float3[]>[0];
        private long[] _heatSigs = Array.Empty<long>();
        private List<float3[]> _undevelopedRings = new List<float3[]>();
        private long _undevelopedSig;
        private List<float3[]> _waterRings = new List<float3[]>();
        private List<float3[]> _sewageRings = new List<float3[]>();
        private List<float3[]> _powerRings = new List<float3[]>();
        private List<float3[]> _serviceRings = new List<float3[]>();
        private long _waterSig, _sewageSig, _powerSig, _serviceSig;
        private readonly List<float2> _gapPoints = new List<float2>();
        private readonly List<(float3 Pos, float Height, float Width, Color Color)> _columns = new List<(float3, float, float, Color)>();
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
                var heat = city?.OverlayHeat == true;
                var buffer = _overlay.GetBuffer(out JobHandle deps);
                deps.Complete();
                _fill.BeginFrame();
                if (layout != null) DrawCity(buffer, layout, city.PreviewVersion, heat);
                _fill.EndFrame();
            }
            catch (Exception e)
            {
                if (_errors++ < 10) Mod.Log.Error(e, "Placemaker: overlay failed");
            }
        }

        private void DrawCity(OverlayRenderSystem.Buffer buffer, CityLayout layout, int version, bool heat)
        {
            if (version != _version || !ReferenceEquals(layout, _layout) || heat != _heat)
            {
                _version = version;
                _layout = layout;
                _heat = heat;
                RebuildLayers(layout, heat);
            }

            if (heat)
            {
                for (int k = 0; k < _heatRings.Length; k++)
                    if (_heatRings[k].Count > 0)
                        _fill.SetLayer("cityHeat" + k, _heatRings[k], HeatColors[k], -92.0f, _heatSigs[k]);
            }
            else
            {
                for (int k = 0; k < _familyRings.Length; k++)
                    if (_familyRings[k].Count > 0)
                        _fill.SetLayer("cityFamily" + k, _familyRings[k], FamilyColors[k], -92.5f, _familySigs[k]);
            }
            if (_undevelopedRings.Count > 0)
                _fill.SetLayer("cityUndeveloped", _undevelopedRings, new Color(0.92f, 0.18f, 0.16f, 0.42f), -92.8f, _undevelopedSig);
            SetMarkerLayer("cityWater", _waterRings, new Color(0.30f, 0.72f, 1f, 0.80f), _waterSig);
            SetMarkerLayer("citySewage", _sewageRings, new Color(0.72f, 0.50f, 0.28f, 0.80f), _sewageSig);
            SetMarkerLayer("cityPower", _powerRings, new Color(1f, 0.85f, 0.20f, 0.80f), _powerSig);
            SetMarkerLayer("cityService", _serviceRings, new Color(1f, 0.42f, 0.62f, 0.80f), _serviceSig);

            // (V11) 3D columns sized by the real prefab height mark each planned building on top of its lot
            foreach (var c in _columns)
                buffer.DrawCustomMesh(c.Color, c.Pos, c.Height, c.Width, OverlayRenderSystem.CustomMeshType.Cylinder);

            // (V11) red rings on blocks no active service covers at all
            if (_gapPoints.Count > 0)
            {
                var red = new Color(1f, 0.18f, 0.18f, 0.95f);
                float y = _layout?.Site != null ? 0f : 0f;
                foreach (var p in _gapPoints)
                {
                    float py = _layout.Site.HeightAt(p) + 2f;
                    buffer.DrawCircle(red, new float3(p.x, py, p.y), 26f);
                }
            }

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

        private static Color KindColor(CityServiceKind kind)
        {
            switch (kind)
            {
                case CityServiceKind.Education: return new Color(0.49f, 0.82f, 1f, 0.62f);
                case CityServiceKind.Health: return new Color(1f, 0.56f, 0.56f, 0.62f);
                case CityServiceKind.Fire: return new Color(1f, 0.50f, 0.36f, 0.62f);
                case CityServiceKind.Police: return new Color(0.50f, 0.64f, 1f, 0.62f);
                case CityServiceKind.Garbage: return new Color(0.75f, 0.66f, 0.47f, 0.62f);
                case CityServiceKind.Deathcare: return new Color(0.79f, 0.65f, 0.85f, 0.62f);
                case CityServiceKind.Park: return new Color(0.48f, 0.86f, 0.55f, 0.62f);
                case CityServiceKind.Transit: return new Color(1f, 0.66f, 0.30f, 0.62f);
                case CityServiceKind.Telecom: return new Color(0.61f, 0.91f, 1f, 0.62f);
                default: return new Color(1f, 0.62f, 0.80f, 0.62f);
            }
        }

        private void RebuildLayers(CityLayout layout, bool heat)
        {
            _familyRings = new List<float3[]>[FamilyColors.Length];
            _familySigs = new long[FamilyColors.Length];
            for (int k = 0; k < _familyRings.Length; k++) _familyRings[k] = new List<float3[]>();
            _heatRings = new List<float3[]>[HeatColors.Length];
            _heatSigs = new long[HeatColors.Length];
            for (int k = 0; k < _heatRings.Length; k++) _heatRings[k] = new List<float3[]>();
            _undevelopedRings = new List<float3[]>();
            _gapPoints.Clear();
            _columns.Clear();
            var site = layout.Site;
            var lu = layout.LandUse;
            var fam = lu?.BlockFamily;
            var design = layout.Settings?.Design ?? new CityDesign();
            var activeKinds = new List<CityServiceKind>();
            void AddIf(bool on, CityServiceKind k) { if (on) activeKinds.Add(k); }
            AddIf(design.Education > 0, CityServiceKind.Education);
            AddIf(design.Healthcare > 0, CityServiceKind.Health);
            AddIf(design.Fire > 0, CityServiceKind.Fire);
            AddIf(design.Police > 0, CityServiceKind.Police);
            AddIf(design.Garbage > 0, CityServiceKind.Garbage);
            AddIf(design.Deathcare > 0, CityServiceKind.Deathcare);
            AddIf(design.Parks > 0, CityServiceKind.Park);
            AddIf(design.Transit > 0, CityServiceKind.Transit);
            AddIf(design.Telecom > 0, CityServiceKind.Telecom);
            AddIf(design.Landmarks > 0, CityServiceKind.Landmark);
            var sbList = layout.Services?.Buildings;

            foreach (var b in layout.Blocks)
            {
                var r = b.Ring;
                float y = site.HeightAt(b.Center) + 0.35f;
                var ring = new[]
                {
                    new float3(r[0].x, y, r[0].y),
                    new float3(r[1].x, y, r[1].y),
                    new float3(r[2].x, y, r[2].y),
                    new float3(r[3].x, y, r[3].y),
                };
                bool reserved = lu != null && lu.IsReserved(b.Index);
                bool zoned = lu?.BlockElement != null && b.Index >= 0 && b.Index < lu.BlockElement.Length && !string.IsNullOrEmpty(lu.BlockElement[b.Index]);
                if (lu?.BlockElement != null && b.Index >= 0 && b.Index < lu.BlockElement.Length && string.IsNullOrEmpty(lu.BlockElement[b.Index]) && !reserved)
                {
                    _undevelopedRings.Add(ring);      // undeveloped (no water / isolated) block
                }
                if (heat)
                {
                    if (zoned && activeKinds.Count > 0)
                    {
                        int covered = 0;
                        foreach (var k in activeKinds)
                            if (KindCovers(sbList, k, b.Center)) covered++;
                        int bucket = math.clamp((int)math.floor(covered / (float)activeKinds.Count * HeatColors.Length), 0, HeatColors.Length - 1);
                        _heatRings[bucket].Add(ring);
                        if (covered == 0 && _gapPoints.Count < 400) _gapPoints.Add(b.Center);
                    }
                    else if (reserved) _heatRings[HeatColors.Length - 1].Add(ring);
                }
                else
                {
                    int f = fam != null && b.Index >= 0 && b.Index < fam.Length ? (int)fam[b.Index] : 0;
                    if (f < 0 || f >= _familyRings.Length) f = 0;
                    _familyRings[f].Add(ring);
                }
            }
            for (int k = 0; k < _familyRings.Length; k++) _familySigs[k] = FilledPreviewSystem.Signature(_familyRings[k]);
            for (int k = 0; k < _heatRings.Length; k++) _heatSigs[k] = FilledPreviewSystem.Signature(_heatRings[k]);
            _undevelopedSig = FilledPreviewSystem.Signature(_undevelopedRings);

            _waterRings = new List<float3[]>();
            _sewageRings = new List<float3[]>();
            _powerRings = new List<float3[]>();
            _serviceRings = new List<float3[]>();
            if (layout.Utilities?.Buildings != null)
                foreach (var ub in layout.Utilities.Buildings)
                {
                    var ring = LotRing(site, ub.Min, ub.Max, ub.Position);
                    if (ub.Kind == CityUtilityKind.Water) { _waterRings.Add(ring); _columns.Add((ub.Position, 16f, LotWidth(ub.Min, ub.Max), new Color(0.30f, 0.72f, 1f, 0.55f))); }
                    else if (ub.Kind == CityUtilityKind.Sewage) { _sewageRings.Add(ring); _columns.Add((ub.Position, 12f, LotWidth(ub.Min, ub.Max), new Color(0.72f, 0.50f, 0.28f, 0.55f))); }
                    else { _powerRings.Add(ring); _columns.Add((ub.Position, 22f, LotWidth(ub.Min, ub.Max), new Color(1f, 0.85f, 0.20f, 0.50f))); }
                }
            if (sbList != null)
                foreach (var sb in sbList)
                {
                    _serviceRings.Add(LotRing(site, sb.Min, sb.Max, sb.Position));
                    float h = sb.Height > 1f ? math.min(sb.Height, 220f) : 16f;
                    _columns.Add((sb.Position, h, math.max(3f, LotWidth(sb.Min, sb.Max)), KindColor(sb.Kind)));
                }
            _waterSig = FilledPreviewSystem.Signature(_waterRings);
            _sewageSig = FilledPreviewSystem.Signature(_sewageRings);
            _powerSig = FilledPreviewSystem.Signature(_powerRings);
            _serviceSig = FilledPreviewSystem.Signature(_serviceRings);
            if (heat || _familyRings.Length > 0)
                Mod.Log.Info($"Placemaker: overlay layers rebuilt — mode {(heat ? "heat" : "land use")}, family blocks {System.Linq.Enumerable.Sum(_familyRings, l => l.Count)}, heat blocks {System.Linq.Enumerable.Sum(_heatRings, l => l.Count)}, undeveloped {_undevelopedRings.Count}, columns {_columns.Count}, gaps {_gapPoints.Count}");
        }

        private static bool KindCovers(List<CityServiceBuilding> buildings, CityServiceKind kind, float2 p)
        {
            if (buildings == null) return false;
            foreach (var b in buildings)
            {
                if (b.Kind != kind) continue;
                if (b.Range <= 0f || math.distance(b.Position.xz, p) <= b.Range) return true;
            }
            return false;
        }

        private static float3[] LotRing(CitySite site, float2 min, float2 max, float3 fallback)
        {
            if (max.x - min.x < 0.5f || max.y - min.y < 0.5f)
                return Square(fallback, site.HeightAt(fallback.xz) + 0.6f, 5f);
            float y0 = site.HeightAt(min) + 0.6f, y1 = site.HeightAt(new float2(max.x, min.y)) + 0.6f;
            float y2 = site.HeightAt(max) + 0.6f, y3 = site.HeightAt(new float2(min.x, max.y)) + 0.6f;
            return new[]
            {
                new float3(min.x, y0, min.y), new float3(max.x, y1, min.y),
                new float3(max.x, y2, max.y), new float3(min.x, y3, max.y),
            };
        }

        private static float LotWidth(float2 min, float2 max)
        {
            float w = math.max(max.x - min.x, max.y - min.y);
            return w > 0.5f ? math.clamp(w * 0.35f, 4f, 40f) : 5f;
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
