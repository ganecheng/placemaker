// Placemaker — recognising our temporaries, game validation, adoption after Apply (GPL-3.0).
// Error capture adapted from ParkManager's ParkBuildValidation (tomkpunkt, GPL-3.0). (s59) The error-to-piece
// exclusion/retry loop is gone: BuildService.Verdicts decides once.
//
// (V12 cleanup) The whole-city build is a loose build: every part it creates becomes ordinary city
// content (no group owner, no member tags, no receipts). The build only claims its temporaries for
// counting and verification.

using System;
using System.Collections.Generic;
using Colossal.Mathematics;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.Tools;
using Placemaker.Core;
using Placemaker.Core.Build;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace Placemaker.Game.Build
{
    public sealed partial class BuildService
    {
        private const float NetMatchTolerance = 1.0f;
        private const float ObjectMatchTolerance = 0.75f;
        private const float AreaMatchTolerance = 2.0f;
        private const int MaxErrorMarkers = 64;

        private readonly List<Entity> _tagged = new List<Entity>();
        private string _errorKey = BuildErrorKeys.Other;
        private object[] _errorArgs = Array.Empty<object>();
        private string _errorTypeName = "";

        private struct CensusResult { public int Expected, Matched; }

        private bool IsOwnCandidate(Entity e, out Temp temp)
        {
            temp = EntityManager.GetComponentData<Temp>(e);
            if (temp.m_Original != Entity.Null || (temp.m_Flags & (TempFlags.Delete | TempFlags.Cancel)) != 0) return false;
            return true;
        }

        private bool TryMatch(Entity e, out long key, out WorkKind kind)
        {
            key = 0; kind = WorkKind.Net;
            var prefab = EntityManager.GetComponentData<PrefabRef>(e).m_Prefab;
            long pid = PrefabId(prefab);
            if (EntityManager.HasComponent<Edge>(e))
            {
                if (_netIndex == null || !EntityManager.HasComponent<Curve>(e)) return false;
                var mid = MathUtils.Position(EntityManager.GetComponentData<Curve>(e).m_Bezier, 0.5f);
                kind = WorkKind.Net;
                return _netIndex.TryMatch(mid.xz, pid, NetMatchTolerance, out key, out _);
            }
            if (EntityManager.HasComponent<global::Game.Net.Node>(e)) return false;
            if (EntityManager.HasComponent<Owner>(e)) return false;   // sub-elements go with their owner
            if (EntityManager.HasComponent<global::Game.Objects.Object>(e) && EntityManager.HasComponent<global::Game.Objects.Transform>(e))
            {
                if (_objectIndex == null) return false;
                var p = EntityManager.GetComponentData<global::Game.Objects.Transform>(e).m_Position;
                kind = WorkKind.Object;
                return _objectIndex.TryMatch(p.xz, pid, ObjectMatchTolerance, out key, out _);
            }
            if (EntityManager.HasComponent<global::Game.Areas.Area>(e) && EntityManager.HasBuffer<global::Game.Areas.Node>(e))
            {
                if (_areaIndex == null) return false;
                kind = WorkKind.Area;
                return _areaIndex.TryMatch(AreaCentroid(e), pid, AreaMatchTolerance, out key, out _);
            }
            return false;
        }

        private float2 AreaCentroid(Entity e)
        {
            var nodes = EntityManager.GetBuffer<global::Game.Areas.Node>(e, true);
            int n = nodes.Length;
            // Ignore a closing duplicate of the first node (it would bias the centroid of small rings).
            if (n > 1 && math.distancesq(nodes[0].m_Position.xz, nodes[n - 1].m_Position.xz) < 1e-4f) n--;
            float2 c = 0;
            for (int i = 0; i < n; i++) c += nodes[i].m_Position.xz;
            return n > 0 ? c / n : c;
        }

        private CensusResult Census()
        {
            var matched = new HashSet<long>();
            using (var temps = _tempQuery.ToEntityArray(Allocator.Temp))
                for (int i = 0; i < temps.Length; i++)
                {
                    if (!IsOwnCandidate(temps[i], out _)) continue;
                    if (TryMatch(temps[i], out long key, out _)) matched.Add(key);
                }
            return new CensusResult { Expected = _itemByKey.Count, Matched = matched.Count };
        }

        // ───────────────────────── errors ─────────────────────────

        private void CollectErrors()
        {
            var positions = _status.ErrorPositions ?? (_status.ErrorPositions = new List<float3>());
            int count = 0;
            if (!_errorQuery.IsEmptyIgnoreFilter)
            {
                using var errors = _errorQuery.ToEntityArray(Allocator.Temp);
                count = errors.Length;
                for (int i = 0; i < errors.Length && positions.Count < MaxErrorMarkers; i++)
                    if (TryGetPosition(errors[i], out var p) && !ContainsNear(positions, p)) positions.Add(p);
            }
            // The error TYPE lives on the notification icon whose prefab carries ToolErrorData.
            if (string.IsNullOrEmpty(_errorTypeName) && !_iconQuery.IsEmptyIgnoreFilter)
            {
                using var icons = _iconQuery.ToEntityArray(Allocator.Temp);
                for (int i = 0; i < icons.Length; i++)
                {
                    var prefab = EntityManager.GetComponentData<PrefabRef>(icons[i]).m_Prefab;
                    if (!EntityManager.HasComponent<ToolErrorData>(prefab) || !BelongsToTemporary(icons[i])) continue;
                    _errorTypeName = EntityManager.GetComponentData<ToolErrorData>(prefab).m_Error.ToString();
                    var at = EntityManager.GetComponentData<global::Game.Notifications.Icon>(icons[i]).m_Location;
                    if (positions.Count < MaxErrorMarkers && !ContainsNear(positions, at)) positions.Add(at);
                    break;
                }
            }
            if (count > 0 || !string.IsNullOrEmpty(_errorTypeName))
            {
                _errorKey = BuildErrorKeys.For(_errorTypeName);
                _errorArgs = new object[] { math.max(count, 1), _errorTypeName };
            }
        }

        private static bool ContainsNear(List<float3> list, float3 p)
        {
            foreach (var q in list) if (math.distancesq(q, p) < 1f) return true;
            return false;
        }

        private bool BelongsToTemporary(Entity icon)
        {
            if (EntityManager.HasComponent<Temp>(icon)) return true;
            if (!EntityManager.HasComponent<Owner>(icon)) return false;
            var owner = EntityManager.GetComponentData<Owner>(icon).m_Owner;
            return owner != Entity.Null && EntityManager.Exists(owner) && EntityManager.HasComponent<Temp>(owner);
        }

        private bool TryGetPosition(Entity e, out float3 p)
        {
            p = default;
            if (EntityManager.HasComponent<global::Game.Objects.Transform>(e)) { p = EntityManager.GetComponentData<global::Game.Objects.Transform>(e).m_Position; return true; }
            if (EntityManager.HasComponent<Curve>(e)) { p = MathUtils.Position(EntityManager.GetComponentData<Curve>(e).m_Bezier, 0.5f); return true; }
            if (EntityManager.HasComponent<global::Game.Net.Node>(e)) { p = EntityManager.GetComponentData<global::Game.Net.Node>(e).m_Position; return true; }
            if (EntityManager.HasBuffer<global::Game.Areas.Node>(e))
            {
                var nodes = EntityManager.GetBuffer<global::Game.Areas.Node>(e, true);
                if (nodes.Length == 0) return false;
                var c = AreaCentroid(e);
                p = new float3(c.x, nodes[0].m_Position.y, c.y);
                return true;
            }
            return false;
        }

        // ───────────────────────── adoption ─────────────────────────

        /// <summary>
        /// Claims our temporaries right before Apply so the member count check knows what this build
        /// created. Apply converts a Temp with no original into the permanent entity in place, so the
        /// claimed entities stay valid. Edges are match-only: pieces of an existing road split by our
        /// junctions are the city's.
        /// </summary>
        private int TagTemporaries()
        {
            _claimed.Clear();
            _tagged.Clear();
            int unmatched = 0, unmatchedEdges = 0;
            _taggedCounts = default;
            using var temps = _tempQuery.ToEntityArray(Allocator.Temp);
            for (int i = 0; i < temps.Length; i++)
            {
                var e = temps[i];
                bool isEdge = EntityManager.HasComponent<Edge>(e);
                bool own = IsOwnCandidate(e, out _);
                long key = 0; WorkKind kind = WorkKind.Net;
                bool matched = own && TryMatch(e, out key, out kind);
                if (!matched || !_itemByKey.TryGetValue(key, out var w))
                {
                    // Playtest 4b: an object/area of ours the plan index could not place (random variant
                    // prefab, moved by the game, matched elsewhere) would be applied unclaimed.
                    if (own && !isEdge && IsAdoptable(e, out var adoptKind)) { Tag(e, adoptKind); unmatched++; }
                    else if (own && isEdge) unmatchedEdges++;
                    continue;
                }
                var memberKind = kind == WorkKind.Net ? MemberKind.Edge : kind == WorkKind.Area ? MemberKind.Area : MemberKind.Object;
                Tag(e, memberKind);
                // FEEDBACK-4: an overridable object (prop, plant, decal) that still overlaps something gets
                // Override instead of Error; after Apply the game's OverrideSystem hides it ("Overridden").
                // Never silent: count it (docs/RESEARCH-NOTES-ADDENDUM.md, object collisions).
                if (memberKind == MemberKind.Object && EntityManager.HasComponent<global::Game.Tools.Override>(e))
                {
                    var at = EntityManager.HasComponent<global::Game.Objects.Transform>(e)
                        ? EntityManager.GetComponentData<global::Game.Objects.Transform>(e).m_Position : (float3?)null;
                    NoteSkip("Placemaker.Build.Hidden.Object", at);
                }
            }
            Mod.Log.Info($"Placemaker claimed {_tagged.Count} temporary parts"
                + (unmatched > 0 ? $" ({unmatched} objects/areas adopted without a plan match)" : "")
                + (unmatchedEdges > 0 ? $"; {unmatchedEdges} unmatched new edges left to the city" : "") + ".");
            return _tagged.Count;
        }

        /// <summary>Top-level object or area (sub-elements go with their owner; nodes are decided by their edges).</summary>
        private bool IsAdoptable(Entity e, out MemberKind kind)
        {
            kind = MemberKind.Object;
            if (!EntityManager.HasComponent<PrefabRef>(e) || EntityManager.HasComponent<Owner>(e)) return false;
            if (EntityManager.HasComponent<Edge>(e) || EntityManager.HasComponent<global::Game.Net.Node>(e)) return false;
            if (EntityManager.HasComponent<global::Game.Objects.Object>(e) && EntityManager.HasComponent<global::Game.Objects.Transform>(e)) return true;
            if (EntityManager.HasComponent<global::Game.Areas.Area>(e)) { kind = MemberKind.Area; return true; }
            return false;
        }

        /// <summary>
        /// Apply frame: claims temporaries that appeared or changed after validation (an optional
        /// object whose collision cleared, a late CourseSplit piece) so the count check sees them.
        /// </summary>
        private int TagLateTemporaries()
        {
            int late = 0;
            using var temps = _tempQuery.ToEntityArray(Allocator.Temp);
            for (int i = 0; i < temps.Length; i++)
            {
                var e = temps[i];
                if (!IsOwnCandidate(e, out _)) continue;
                if (EntityManager.HasComponent<Edge>(e))
                {
                    if (TryMatch(e, out long key, out _) && _itemByKey.ContainsKey(key)) { Tag(e, MemberKind.Edge); late++; }
                    continue;
                }
                if (IsAdoptable(e, out var kind)) { Tag(e, kind); late++; }
            }
            if (late > 0) Mod.Log.Info($"Placemaker claimed {late} late temporary parts on the Apply frame.");
            return late;
        }

        // ───────────────────────── verification ─────────────────────────

        private readonly HashSet<Entity> _claimed = new HashSet<Entity>();
        private MemberCounts _taggedCounts;
        private bool _dupRetried;

        private PlannedCounts PlannedNow() => new PlannedCounts
        {
            Objects = _emittedObjects,
            OptionalDropped = _dropped,
            Areas = _emittedAreas,
            NetPieces = _work?.Nets.Count ?? 0,
        };

        /// <summary>Pre-Apply invariant: true when the temporaries are a duplicate set (the caller retries once, then fails).</summary>
        private bool TemporariesDuplicated()
        {
            if (!BuildVerification.Duplicated(PlannedNow(), _taggedCounts, out var why)) return false;
            Mod.Log.Warn($"Placemaker: temporaries look duplicated before Apply ({why}; {_taggedCounts}).");
            return true;
        }

        /// <summary>Post-Apply check: compares what Apply kept against what the plan emitted.</summary>
        private bool VerifyMembers()
        {
            try
            {
                var counts = new MemberCounts();
                foreach (var e in _tagged)
                {
                    if (!EntityManager.Exists(e) || EntityManager.HasComponent<Deleted>(e) || EntityManager.HasComponent<Temp>(e)) continue;
                    MemberKind kind;
                    if (EntityManager.HasComponent<Edge>(e)) kind = MemberKind.Edge;
                    else if (EntityManager.HasComponent<global::Game.Net.Node>(e)) kind = MemberKind.Node;
                    else if (EntityManager.HasComponent<global::Game.Areas.Area>(e)) kind = MemberKind.Area;
                    else if (EntityManager.HasComponent<global::Game.Objects.Object>(e)) kind = MemberKind.Object;
                    else kind = MemberKind.Auxiliary;
                    counts.Add(kind);
                }
                var planned = PlannedNow();
                var issues = BuildVerification.Compare(planned, counts, looseNets: true);
                if (issues.Count == 0) Mod.Log.Info($"Placemaker verified build parts: {counts}.");
                else Mod.Log.Warn($"Placemaker part check ({counts}): {string.Join("; ", issues)}.");
                if (BuildVerification.Duplicated(planned, counts, out var why))
                {
                    Mod.Log.Warn($"Placemaker loose build came out doubled ({why}); parts are ordinary city roads now.");
                }
            }
            catch (Exception e) { Mod.Log.Warn("Placemaker part verification failed: " + e.Message); }
            return false;
        }

        /// <summary>Claims a temporary for this build: counted (exactly-once/duplicate checks).</summary>
        private void Tag(Entity e, MemberKind kind)
        {
            if (!_claimed.Add(e)) return;   // exactly once per entity (late passes revisit the same parts)
            _tagged.Add(e);
            _taggedCounts.Add(kind);
        }

        /// <summary>Claimed parts that Apply turned into permanent entities.</summary>
        private int CountAppliedClaimed()
        {
            int n = 0;
            foreach (var e in _tagged)
                if (EntityManager.Exists(e) && !EntityManager.HasComponent<Temp>(e) && !EntityManager.HasComponent<Deleted>(e)) n++;
            return n;
        }

        private int CountTaggedTemporaries()
        {
            int n = 0;
            foreach (var e in _tagged)
                if (EntityManager.Exists(e) && EntityManager.HasComponent<Temp>(e) && !EntityManager.HasComponent<Deleted>(e)) n++;
            return n;
        }
    }
}
