// Placemaker — City mode: the city-scale road skeleton and blocks (GPL-3.0).
//
// Plan(site, scope) builds, deterministically and without touching the game:
//   1. a hierarchical street grid over the scope (locals every S, collectors every N lines,
//      arterials every M collectors; whole map: 72 cells/side, 14.3 km);
//   2. a highway corridor for the whole map: two one-way carriageways routed by A* around
//      water / steep ground / existing things from the east road connections to the west ones
//      (highways join the grid at every arterial they cross; locals/collectors stop short of it);
//   3. clipping by terrain: a road sample on water, above MaxGrade or on an existing net /
//      building / obstacle is dropped (counted as skipped);
//   4. connectivity: keep the component with the most outside gates (else the largest), drop
//      disconnected pieces as skipped ("isolated");
//   5. blocks: grid cells of land with at least one kept frontage road; other cells are counted
//      as skipped (water / steep / obstacle / highway corridor / isolated);
//   6. chunks: superblocks of ChunkCells² cells — the units the build job builds one at a time.

using System;
using System.Collections.Generic;
using System.Threading;
using Unity.Mathematics;

namespace Placemaker.Core.City
{
    public enum CityRoadClass
    {
        Highway = 0,
        Arterial = 1,
        Collector = 2,
        Local = 3,
    }

    public enum CitySkipKind
    {
        Water = 0,
        Steep = 1,
        Obstacle = 2,
        Isolated = 3,
        Highway = 4,
    }

    /// <summary>One planned road piece (straight cubic A→D). Attach ids address existing nets (gates).</summary>
    public sealed class CityRoadEdge
    {
        public int Index;
        public CityRoadClass Class;
        public float3 A, B, C, D;
        public string Asset = "";
        public float Width;
        public long StartAttach = -1, EndAttach = -1;
        /// <summary>(V8) Dedicated outside access link (highway, gate access or access to an existing road):
        /// the only roads allowed to cross the edge margin, always ending at the connection.</summary>
        public bool MarginLink;
        /// <summary>Graph junction this end connects to (same id on both sides of a junction); -1 = free end.</summary>
        public int StartNode = -1, EndNode = -1;
        public int Chunk = -1;
        public float2 Mid;
        public float LengthM;
        /// <summary>Grid side this edge was cut from: 0 = vertical line GridI over cell row GridJ; 1 = horizontal line GridJ over cell col GridI; -1 = highway chain.</summary>
        public int GridKind = -1, GridI = -1, GridJ = -1;
        /// <summary>(V12) Number of grid cell segments covered (1 = normal cell edge; &gt;1 = a gap edge bridging rejected nodes).</summary>
        public int GridSpan = 1;
        /// <summary>(V12) True when this edge bridges one or more rejected grid nodes (water / rail / steep / obstacle).</summary>
        public bool GapEdge;
        /// <summary>(V9) Underpass vertical profile when the road crosses the highway corridor: ground / ramp / deep tunnel / ramp / ground pieces (null = ordinary ground road).</summary>
        public CityTunnelPiece[] TunnelProfile;
        /// <summary>(V9) Crossing could not get an underpass profile (fell back to the V8 corridor cut); TunnelWhy says why.</summary>
        public bool TunnelUnmet;
        public string TunnelWhy;
        public float2 StartXZ => A.xz;
        public float2 EndXZ => D.xz;
        /// <summary>(V11) Shore access road role: 1 = upstream intake road, 2 = downstream sewage road, 0 = neutral.</summary>
        public int ShoreRole;
        /// <summary>(V11) Shore access road built by the planner (waterfront lots can face the water from it).</summary>
        public bool ShoreAccess;
    }

    public sealed class CityBlock
    {
        public int Index;
        public int Row, Col;
        public float2 Center;
        public float2 Size;
        public float2[] Ring = Array.Empty<float2>();
        public int Chunk;
        /// <summary>Connected road component this block belongs to (utilities and services are planned per component).</summary>
        public int Component = -1;
    }

    public sealed class CityChunkInfo
    {
        public int Index;
        public int Col, Row;
        public float2 Min, Max;
        public float2 Center;
        public int EdgeCount;
        public float RoadM;
    }

    /// <summary>(V6) One town of the whole-map multi-centre plan: a (2·Radius+1)² square of cells around (Row, Col).</summary>
    public sealed class CityTown
    {
        public int Index;
        public int Row, Col, Radius;
        /// <summary>The main town (core / inner / outer grading); the others are satellite towns (inner / outer).</summary>
        public bool Main;
        public int Chunk;
        public float2 Center;
        public int Cells;
        /// <summary>Passable cells found in the town square when it was chosen.</summary>
        public int LandCells;
    }

    /// <summary>(V11) Large building parcel (university campus 2×1, airport 4×2): adjacent grid cells merged
    /// by leaving out their internal non-arterial streets (Row, Col = the top-left cell).</summary>
    public sealed class CityCampus
    {
        public int Row, Col, W = 2, H = 1;
        public int BlockA = -1, BlockB = -1;
        public int[] Blocks = Array.Empty<int>();
    }

    public sealed class CityLayoutStats
    {
        public double AreaM2;
        /// <summary>Planning section timings, e.g. "layout 6200 / landuse 900 / utilities 700 / services 1400 / validate 150".</summary>
        public string PhaseMs = "";
        public double RoadM;
        public double RoadMHighway, RoadMArterial, RoadMCollector, RoadMLocal;
        public int EdgesHighway, EdgesArterial, EdgesCollector, EdgesLocal;
        public int Blocks;
        public int Chunks;
        public int Junctions;
        public int Gates;
        public int GatesAttached;
        /// <summary>(V11) Highway access ramps joining arterial / collector grid nodes to the highway chain.</summary>
        public int HighwayRamps;
        /// <summary>(V11) Upstream intake / downstream sewage 4-lane shore roads built by step 4d.</summary>
        public int ShoreUpRoads, ShoreDownRoads;
        /// <summary>(V11) Large merged parcels (university / airport campuses) kept reserved in the blocks.</summary>
        public int Campuses;
        public bool Connected;
        public int ComponentsDropped;
        public int IsolatedEdgesDropped;
        public int SkippedWater, SkippedSteep, SkippedObstacle, SkippedIsolated, SkippedHighway;
        /// <summary>(V11) Real simulation demand snapshot 0..100 used to bias the land-use mix (DemandFromSim = false when not read).</summary>
        public bool DemandFromSim;
        public int DemandRes, DemandCom, DemandInd, DemandOff;
        /// <summary>(V8) edge margin (m) reserved from the map / scope border; grid cells skipped by that margin.</summary>
        public float EdgeMarginM;
        public int SkippedMargin;
        public double SkippedAreaM2;
        public double CellSizeM;
        // V3 land use: planned zone cells per design element id, zoning quads (marquee strips), blocks kept unzoned for services.
        public Dictionary<string, int> ZoneKindCells = new Dictionary<string, int>(StringComparer.Ordinal);
        public int ZoningCells;
        public int ZoningQuads;
        public int ReservedBlocks;
        /// <summary>Blocks left unzoned because their street region has no reachable water source (no groundwater, no shoreline).</summary>
        public int UndevelopedBlocks;
        // V4 utilities: placed building counts / effective capacities / estimated demand (same units) / shortfall.
        public int UtilityWater, UtilitySewage, UtilityPower;
        public int UtilityWaterCapacity, UtilitySewageCapacity, UtilityPowerCapacity;
        public int UtilityWaterDemand, UtilityPowerDemand;
        public int UtilityUnmet;
        /// <summary>Service regions (connected street-grid parts without highways) that carry demand; each needs its own utilities.</summary>
        public int UtilityRegions;
        /// <summary>(V7) shoreline access ("outfall") local roads built from town components to nearby water.</summary>
        public int UtilityOutfalls;
        public string UtilityNote = "";
        public int ServiceFire, ServicePolice, ServiceHealth, ServiceEducation, ServiceGarbage, ServiceDeathcare, ServicePark;
        public int ServiceTransit, ServiceTelecom, ServiceLandmark;
        public int ServiceUnmet;
        /// <summary>Planned population / jobs the service demand is sized for.</summary>
        public int ServiceResidents, ServiceJobs;
        public int AmenityBlocks;
        public string ServiceNote = "";
        // V6: multi-centre town squares, stitching roads between road-network components, cells outside every town.
        public int Towns, Connectors, ComponentsKept, SkippedRural, ComponentCount;
        public int ValidationOverlaps, ValidationInvalidShapes;
        public string ValidationNote = "";
        // V9: underpasses (tunnel profiles) where roads cross the highway corridor.
        public int Tunnels, TunnelUnmet;
        /// <summary>(V11) Tunnel profiles that only fitted by extending through a neighbouring edge (cross street cleared).</summary>
        public int TunnelExtended;
        /// <summary>(V10) Grid edges dropped whole because a crossing of an existing road / rail track could not fit a tunnel.</summary>
        public int TunnelSkipped;
        public float TunnelLengthM;
        /// <summary>(V9) Connector roads routed by A* to join grid components the highway no longer links.</summary>
        public int ConnectorAstar;

        public int SkippedCells => SkippedWater + SkippedSteep + SkippedObstacle + SkippedIsolated + SkippedHighway + SkippedMargin;
        public double HighwayKm => RoadMHighway / 1000.0;
        public double ArterialKm => RoadMArterial / 1000.0;
        public double CollectorKm => RoadMCollector / 1000.0;
        public double LocalKm => RoadMLocal / 1000.0;
        public double TotalKm => RoadM / 1000.0;
    }

    public sealed class CityLayoutSettings
    {
        public int LocalCells = 6;
        public int CollectorEvery = 3;
        /// <summary>Arterial every (CollectorEvery × ArterialEvery) grid lines; 0 = no arterials.</summary>
        public int ArterialEvery = 0;
        public float Inset = 0f;
        /// <summary>(V8) Minimum distance from the scope / map border that normal city content keeps
        /// (all roads except dedicated outside links, blocks, zoning, services, utilities and external buildings).
        /// Combined with <see cref="Inset"/> (the larger wins); 0 = no extra margin beyond Inset.</summary>
        public float EdgeMarginM = 0f;
        // V4 utilities (prefab lots / capacities are the game defaults; the game replaces them with the real prefab values before planning)
        public CityUtilitySpec UtilityWater = new CityUtilitySpec { Kind = CityUtilityKind.Water, Prefab = "GroundwaterPumpingStation01", LotX = 6, LotY = 6, Capacity = 75000 };
        public CityUtilitySpec UtilityWaterSurface = new CityUtilitySpec { Kind = CityUtilityKind.Water, Prefab = "WaterPumpingStation01", LotX = 4, LotY = 6, Capacity = 100000, Shoreline = true };
        public CityUtilitySpec UtilitySewage = new CityUtilitySpec { Kind = CityUtilityKind.Sewage, Prefab = "SewageOutlet01", LotX = 2, LotY = 2, Capacity = 100000, Shoreline = true };
        public CityUtilitySpec UtilityPower = new CityUtilitySpec { Kind = CityUtilityKind.Power, Prefab = "SmallCoalPowerPlant01", LotX = 14, LotY = 16, Capacity = 200000 };
        /// <summary>Water level 3 surface source: desalination plant (used first, standard surface pumps remain the fallback).</summary>
        public CityUtilitySpec UtilityWaterSurfacePremium = new CityUtilitySpec { Kind = CityUtilityKind.Water, Prefab = "DesalinationPlant01", LotX = 11, LotY = 21, Capacity = 1000000, Shoreline = true };
        /// <summary>Water level 3 sewage treatment: wastewater treatment plant (standard outlets remain the fallback).</summary>
        public CityUtilitySpec UtilitySewagePremium = new CityUtilitySpec { Kind = CityUtilityKind.Sewage, Prefab = "WastewaterTreatmentPlant01", LotX = 12, LotY = 10, Capacity = 500000, Shoreline = true };
        /// <summary>Preferred distance (m) between a sewage outlet and any surface water intake of the same network.</summary>
        public float SewageWaterSpacing = 600f;
        public float UtilityGroundwaterMin = 500f;
        /// <summary>Groundwater amount (GroundWater.m_Amount) at which a groundwater pump gives its full capacity (game: 4000).</summary>
        public float UtilityGroundwaterFull = 4000f;
        /// <summary>Surface water depth (m) at which a surface water pump gives its full capacity (game effective depth: 4 m).</summary>
        public float UtilitySurfaceDepthFull = 4f;
        /// <summary>Minimum water depth along a shoreline lot's water edge (game shoreline validation: 0.2 m).</summary>
        public float UtilityShoreDepthMin = 0.25f;
        /// <summary>Furthest a shoreline lot's front may sit from the road edge and still find the road (game: 8.4 m).</summary>
        public float UtilityShoreOffsetMax = 7f;
        public float UtilityMaxGrade = 0.06f;
        public float UtilityMargin = 0.5f;
        // V9 underpasses (docs/CITY.md V9/V12): constants for tunnel profiles where roads cross barriers.
        /// <summary>(V9/V12) Steepest planned tunnel ramp (rise / run); the game's road prefab clamps slopes at 0.20.
        /// V12 uses a gentle 11 % grade so portals stand far from the crossing and the ride is smooth.</summary>
        public float TunnelMaxGrade = 0.11f;
        /// <summary>(V13) Uniform tunnel depth (m) below the ground: every underpass goes down to a flat deep section
        /// 20 m under the lowest terrain along the crossing corridor (the user asked for one clean -20 m depth).</summary>
        public float TunnelCover = 20f;
        /// <summary>(V9) Shortest distance (m) allowed between the two portal points of one underpass.</summary>
        public float TunnelPortalSpacing = 40f;
        /// <summary>(V12) Longest portal-to-portal underpass length (m) allowed; ramps may span several grid edges.</summary>
        public float TunnelMaxLength = 3000f;
        /// <summary>(V9/V12) Minimum ground road (m) between a junction node and a tunnel portal point.</summary>
        public float TunnelJunctionLead = 12f;
        /// <summary>(V10) Side clearance (m) next to an existing road / rail track in the tunnel corridor.</summary>
        public float TunnelNetClearance = 0.5f;
        /// <summary>(V13) Same 20 m tunnel depth under an existing rail track (see TunnelCover).</summary>
        public float TunnelRailCover = 20f;
        /// <summary>(V13) Same 20 m tunnel depth under an existing road (see TunnelCover).</summary>
        public float TunnelRoadCover = 20f;
        /// <summary>(V13) Same 20 m tunnel depth under a river / lake surface (below the bed; see TunnelCover).</summary>
        public float TunnelWaterCover = 20f;
        /// <summary>(V11/V12) When a tunnel does not fit one grid edge, extend the profile across collinear neighbour
        /// edges (up to TunnelExtendMax each side) and clear the cross streets at the absorbed nodes. 0 = never extend.</summary>
        public int TunnelExtendMax = 4;
        /// <summary>(V11) kept for compatibility with older code; extension is enabled when TunnelExtendMax > 0.</summary>
        public bool TunnelExtendAcrossNodes = true;
        /// <summary>(V12) A gap edge (across a rejected grid node: river / rail / steep / obstacle) needs its ramps on
        /// the dry land edges on both sides; this is the maximum gap edge length (m) still bridged as a tunnel.</summary>
        public float TunnelGapMaxM = 2600f;
        /// <summary>(V9) Real half width source: the highway carriageway prefab width (m); the game replaces it with the prefab's width before planning.</summary>
        public float HighwayPrefabWidth = 20f;
        /// <summary>(V9) Cell size (m) of the crossing-safe highway route search.</summary>
        public float TunnelRouteCell = 16f;
        // Demand per planning unit (residents / jobs): water & sewage share one figure, electricity another.
        public float UtilityWaterPerResident = 2f, UtilityWaterPerJob = 1f;
        public float UtilityPowerPerResident = 2f, UtilityPowerPerJob = 2f;
        /// <summary>Steepest grade (rise/run) a road or block sample may sit on at grade; steeper spans are tunneled.</summary>
        public float MaxGrade = 0.10f;
        public float WaterDepth = 0.25f;
        public float Clearance = 2.5f;
        public float SampleStep = 10f;
        public float MinPieceMeters = 6f;
        public int ChunkCells = 6;
        public int HighwayCells = 96;
        public float HighwayOffset = 10f;
        public HighwaySettings Highway = new HighwaySettings();

        public sealed class HighwaySettings
        {
            public string Asset = "Highway Twoway - 4 lanes";
            public string[] Fallbacks = { "Highway Twoway - 2 lanes", "Large Road Divided", "Large Road" };
            public float Width = 30f;
            public float StepMeters = 60f;
            public float SimplifyTolerance = 45f;
            public float OccupiedPenalty = 25f;
        }

        public int ArtStep => ArterialEvery > 0 ? CollectorEvery * ArterialEvery : 0;

        /// <summary>City service buildings (capacities / ranges / lot sizes come from the real prefabs before planning).</summary>
        public CityServiceSpec[] Services = CityServiceSpec.Defaults();
        // V6 (whole map): multi-centre / satellite towns. Only town squares (Chebyshev radius around a centre cell)
        // carry local streets, blocks, zoning, services and amenities; the arterial / collector backbone connects
        // the towns (and the gates) across the countryside. Density: the main town grades core/inner/outer; the
        // satellite towns only grade inner (a small centre) / outer (low rise).
        public int TownGrid = 3;              // towns per axis (0 or 1 = old one-grid whole map)
        public int TownMainRadius = 5;        // town square radius in cells (city block ~ 11 x 11 cells)
        public int TownSatelliteRadius = 4;   // satellite town square radius (9 x 9 cells)
        public float TownMinLand = 0.16f;     // minimum passable fraction of the satellite square to found a town
        /// <summary>Stitch straight collector roads between non-highway road components up to this distance (0 = never).</summary>
        public float ConnectorMaxM = 1600f;
        public int ConnectorMax = 48;
        /// <summary>Non-highway road components shorter than this are treated as tiny fragments and dropped.
        /// (V12) The whole city is tied into one connected network by tunnel gap edges; only the main network is
        /// kept (isolated pockets are no longer developed separately).</summary>
        public float MinComponentLengthM = 60f;
        /// <summary>(V9) After the straight connectors: route up to this many longer collector connectors (A* on dry land
        /// around water / existing structures) joining the remaining significant grid components, since the highway
        /// no longer links the grid at grade (0 = never).</summary>
        public int ConnectorAstarMax = 8;
        /// <summary>(V9) Only components at least this long (m) get an A* connector; small fragments stay dropped.</summary>
        public float ConnectorAstarMinM = 1200f;
        /// <summary>Distance used as the service range of facilities whose prefab has no coverage radius (garbage, deathcare).</summary>
        public float ServiceFallbackRange = 2500f;
        public uint Seed = 0;
        public float CoreThreshold = 0.75f;
        public float InnerThreshold = 0.45f;
        public float SatelliteInnerThreshold = 0.80f;
        /// <summary>Reserved blocks: every ReserveMod-th block (default 4 = 1/4).</summary>
        public int ReserveMod = 4;
        /// <summary>The whole-city design this plan is generated from.</summary>
        public CityDesign Design = new CityDesign();
        /// <summary>(V11) Real simulation demand snapshot 0..100 (residential / commercial / industrial / office). -1 = not provided: pure design weights.</summary>
        public float DemandResidential = -1f, DemandCommercial = -1f, DemandIndustrial = -1f, DemandOffice = -1f;

        /// <summary>Whole-map layout settings for a city design (road density, seed, border margin, town density).</summary>
        public static CityLayoutSettings ForDesign(CityDesign design)
        {
            design = (design?.Clone() ?? new CityDesign()).Sanitize();
            int roads = design.Roads;
            var s = new CityLayoutSettings
            {
                LocalCells = roads <= 1 ? 60 : roads >= 3 ? 84 : 72,
                CollectorEvery = roads <= 1 ? 3 : 2,
                ArterialEvery = roads <= 1 ? 4 : roads >= 3 ? 2 : 3,
                Inset = 60f,
                EdgeMarginM = design.EdgeMarginM,
                ChunkCells = 12,
                HighwayCells = 96,
                // A 4×4 town grid: real maps are cut by water / steep land, so several town squares merge into
                // disconnected islands and only the gate-connected mainland survives; 4×4 leaves enough towns
                // and service frontage on that mainland for every template (a sparse 3×3 grid kept only 3 towns).
                TownGrid = 4,
                Seed = (uint)design.Seed,
                Design = design,
            };
            if (design.Density <= 1)
            {
                s.CoreThreshold = 0.85f;
                s.InnerThreshold = 0.55f;
                s.SatelliteInnerThreshold = 0.88f;
            }
            else if (design.Density >= 3)
            {
                s.CoreThreshold = 0.68f;
                s.InnerThreshold = 0.36f;
                s.SatelliteInnerThreshold = 0.72f;
                s.TownMainRadius = Math.Min(s.ChunkCells / 2, s.TownMainRadius + 1);
                s.TownSatelliteRadius = Math.Min(s.ChunkCells / 2, s.TownSatelliteRadius + 1);
            }
            return s;
        }

        public string AssetOf(CityRoadClass c) =>
            c == CityRoadClass.Highway ? Highway.Asset : c == CityRoadClass.Arterial ? "Large Road" : c == CityRoadClass.Collector ? "Medium Road" : "Small Road";

        /// <summary>Road class of a grid line (0..LocalCells): arterials first, then collectors, then local.</summary>
        public CityRoadClass LineClass(int k)
        {
            int art = ArtStep;
            if (art > 0 && k % art == 0) return CityRoadClass.Arterial;
            if (CollectorEvery > 0 && k % CollectorEvery == 0) return CityRoadClass.Collector;
            return CityRoadClass.Local;
        }

        public CityUtilitySpec ActiveWaterSurface(CityDesign design) =>
            design != null && design.Water >= 3 && UtilityWaterSurfacePremium != null && UtilityWaterSurfacePremium.Capacity > 0
                ? UtilityWaterSurfacePremium : UtilityWaterSurface;

        public CityUtilitySpec ActiveSewage(CityDesign design) =>
            design != null && design.Water >= 3 && UtilitySewagePremium != null && UtilitySewagePremium.Capacity > 0
                ? UtilitySewagePremium : UtilitySewage;

        public string[] FallbacksOf(CityRoadClass c)
        {
            switch (c)
            {
                case CityRoadClass.Highway: return Highway.Fallbacks;
                case CityRoadClass.Arterial: return new[] { "Medium Road", "Small Road" };
                case CityRoadClass.Collector: return new[] { "Small Road" };
                default: return new[] { "Alley" };
            }
        }

        public float WidthOf(CityRoadClass c) =>
            c == CityRoadClass.Highway ? Highway.Width : c == CityRoadClass.Arterial ? 32f : c == CityRoadClass.Collector ? 24f : 16f;
    }

    public sealed class CityLayout
    {
        public const string GeneratorId = "city";

        public CityScope Scope;
        public CityLayoutSettings Settings;
        public CitySite Site;
        public List<CityRoadEdge> Roads = new List<CityRoadEdge>();
        public List<CityBlock> Blocks = new List<CityBlock>();
        public List<CityChunkInfo> Chunks = new List<CityChunkInfo>();
        /// <summary>(V6) Multi-centre towns of a whole-map plan (empty on single tiles / regions and when TownGrid &lt; 2).</summary>
        public List<CityTown> Towns = new List<CityTown>();
        /// <summary>(V11) University campus parcels (two merged blocks each; empty unless a university is planned).</summary>
        public List<CityCampus> Campuses = new List<CityCampus>();
        /// <summary>Block indices that belong to a campus parcel (reserved, never zoned or used by other facilities).</summary>
        public HashSet<int> CampusBlocks = new HashSet<int>();
        public CityLayoutStats Stats = new CityLayoutStats();
        /// <summary>Land use of the blocks and the zoning strips; filled by <see cref="LandUse.Apply"/>.</summary>
        public CityLandUse LandUse = new CityLandUse();
        /// <summary>Water, sewage and power buildings; filled by <see cref="Utilities.Apply"/>.</summary>
        public CityUtilities Utilities = new CityUtilities();
        /// <summary>City service buildings; filled by <see cref="Services.Apply"/>.</summary>
        public CityServices Services = new CityServices();
        /// <summary>Grid origin (cell 0,0 corner) and cell size; cells are indexed Row (z) / Col (x).</summary>
        public float2 GridMin, GridStep;
        public int GridN;
        /// <summary>(V8) Inner buildable rectangle after the edge margin; normal city content stays inside it.</summary>
        public float2 BuildMin, BuildMax;
        /// <summary>What the highway router did on the whole map (empty when not a whole-map plan); logged by the game.</summary>
        public string HighwayNote = "";

        // ───────────────────────── working types ─────────────────────────

        private sealed class BaseEdge
        {
            public float2 P0, P1;
            public CityRoadClass Class;
            public int NodeA, NodeB;
            public int BaseKind, BaseI, BaseJ;         // 0 vertical line i over cell row j, 1 horizontal line j over cell col i; -1 = not a grid edge
            public int GridSpan = 1;                   // (V12) cell segments covered; >1 = gap edge across rejected nodes
            public bool GapEdge;                       // (V12) bridges a barrier gap (water / rail / steep / obstacle)
            public int GridRoot = -1;                  // component of the plain grid before highway cuts (connector choice)
            public List<KeyValuePair<double, int>> Splits;
            public List<double2> Cuts;
            public float Length;
            public CityTunnelPiece[] TunnelProfile;
            public bool TunnelUnmet;
            public string TunnelWhy;
        }

        private sealed class FinalEdge
        {
            public float2 A, B;
            public CityRoadClass Class;
            public int NodeA, NodeB;
            public long AttachA = -1, AttachB = -1;
            public int BaseKind = -1, BaseI, BaseJ;
            public int GridSpan = 1;
            public bool GapEdge;
            public float Length;
            public bool MarginLink;
            /// <summary>(V11) highway access ramp from a main-road grid node onto the highway chain.</summary>
            public bool Ramp;
            /// <summary>(V8) gate connection ids covered via an existing road network component.</summary>
            public List<long> GateIds;
            public CityTunnelPiece[] TunnelProfile;
            public bool TunnelUnmet;
            public string TunnelWhy;
            /// <summary>Shoreline access road / leg: this component can host a surface pump or sewage outlet.</summary>
            public bool ShoreAccess;
            /// <summary>(V11) 1 = upstream intake road, 2 = downstream sewage road, 0 = neutral.</summary>
            public int ShoreRole;
        }

        private sealed class ChainSeg
        {
            public float2 A, B;
            public int NodeA, NodeB;
            public List<KeyValuePair<double, int>> Splits;
            public float Length;
        }

        private sealed class Chain
        {
            public List<float2> Points = new List<float2>();
            public List<ChainSeg> Segs = new List<ChainSeg>();
            public long StartAttach = -1, EndAttach = -1;
        }

        private sealed class UnionFind
        {
            private int[] _p;
            private byte[] _r;
            public UnionFind(int n) { _p = new int[n]; _r = new byte[n]; for (int i = 0; i < n; i++) _p[i] = i; }
            public int Size => _p.Length;
            public int Find(int x)
            {
                while (_p[x] != x) { _p[x] = _p[_p[x]]; x = _p[x]; }
                return x;
            }
            public void Union(int a, int b)
            {
                a = Find(a); b = Find(b);
                if (a == b) return;
                if (_r[a] < _r[b]) { _p[a] = b; }
                else if (_r[a] > _r[b]) { _p[b] = a; }
                else { _p[b] = a; _r[a]++; }
            }
        }

        private sealed class CompInfo { public double Length; public double NonHighwayLen; public double HighwayLen; public int GateEnds; public int Anchors; public int Links; public bool Shore; public HashSet<long> Gates = new HashSet<long>(); }

        // ───────────────────────── plan ─────────────────────────

        public static CityLayout Plan(CitySite site, CityScope scope, CityLayoutSettings settings = null, CancellationToken cancel = default, Action<double> progress = null)
        {
            if (site == null) throw new ArgumentNullException(nameof(site));
            if (scope == null) throw new ArgumentNullException(nameof(scope));
            settings = settings ?? CityLayoutSettings.ForDesign(new CityDesign());
            var layout = new CityLayout { Site = site, Scope = scope, Settings = settings };
            var stats = layout.Stats;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var rect = scope.Bounds;
            double side = scope.SizeMeters;
            stats.AreaM2 = side * side;

            int n = math.max(1, settings.LocalCells);
            int chunkCells = math.clamp(settings.ChunkCells, 1, n);
            while (n % chunkCells != 0) chunkCells--;
            int chunkCols = n / chunkCells;

            float margin = math.max(0f, math.max(settings.Inset, settings.EdgeMarginM));
            float maxMargin = 0.4f * math.min(rect.Max.x - rect.Min.x, rect.Max.y - rect.Min.y);
            margin = math.min(margin, math.max(0f, maxMargin));
            float2 gMin = rect.Min + new float2(margin);
            float2 gMax = rect.Max - new float2(margin);
            float S = (gMax.x - gMin.x) / n;
            float2 S2 = (gMax - gMin) / n;
            if (S <= 1f) return layout;
            stats.CellSizeM = S;
            stats.EdgeMarginM = margin;
            stats.SkippedMargin = (int)Math.Round(math.max(0f, (float)(side * side - (double)(gMax.x - gMin.x) * (gMax.y - gMin.y))) / math.max(1f, S * S));
            layout.GridMin = gMin;
            layout.GridStep = S2;
            layout.GridN = n;
            layout.BuildMin = gMin;
            layout.BuildMax = gMax;

            int n1 = n + 1;
            var nodes = new List<float2>(n1 * n1 + 64);
            for (int j = 0; j < n1; j++)
                for (int i = 0; i < n1; i++)
                    nodes.Add(gMin + new float2(i * S2.x, j * S2.y));

            int AddNode(float2 p) { nodes.Add(p); return nodes.Count - 1; }

            // line classes: 0..n; wider classes win at a node
            CityRoadClass ClassOf(int k) => settings.LineClass(k);
            bool EdgePassable(float2 a, float2 b, CityRoadClass cl)
            {
                float half = settings.WidthOf(cl) * 0.5f + settings.Clearance;
                float len = math.distance(a, b);
                int steps = math.max(2, (int)math.ceil(len / math.max(2f, settings.SampleStep)));
                for (int k = 1; k < steps; k++)
                {
                    float2 p = math.lerp(a, b, k / (float)steps);
                    float depth = site.WaterAt(p);
                    // (V11) interior water (river / lake) is crossed by an underwater tunnel profile in step 3 and
                    // its banks may be steeper than a surface road allows, so neither check applies over water.
                    if (depth > settings.WaterDepth) continue;
                    if (depth <= 0.05f && site.SlopeAt(p) > settings.MaxGrade) return false;
                    // (V10) existing roads / rail tracks are crossed with a tunnel profile in step 3;
                    // overhead lines and pipes are passed under at grade.
                    if (site.HardOccupied(p, half)) return false;
                }
                return true;
            }
            bool NodePassable(float2 p, CityRoadClass cl)
            {
                if (site.WaterAt(p) > settings.WaterDepth) return false;
                if (site.SlopeAt(p) > settings.MaxGrade) return false;
                return !site.NodeOccupied(p, settings.WidthOf(cl) * 0.5f + settings.Clearance);
            }

            cancel.ThrowIfCancellationRequested();
            progress?.Invoke(0.02);

            // ── 1. grid nodes and base edges ──
            var nodeOk = new bool[n1 * n1];
            for (int j = 0; j < n1; j++)
                for (int i = 0; i < n1; i++)
                {
                    var cv = ClassOf(i); var ch = ClassOf(j);
                    var widest = (int)cv <= (int)ch ? cv : ch;   // enum order: Highway < Arterial < Collector < Local
                    nodeOk[j * n1 + i] = NodePassable(gMin + new float2(i * S2.x, j * S2.y), widest);
                }

            // ── 1b. (V6) whole-map district centres: a grid of core centres that bias land use
            //        (offices/commercial/reserved blocks cluster around them). They no longer limit roads,
            //        blocks or zoning: the whole connected buildable map is city. ──
            bool townsActive = scope.Kind == CityScopeKind.WholeMap && settings.TownGrid >= 2 && chunkCols >= 2;
            if (townsActive)
            {
                int rs = math.clamp(settings.TownSatelliteRadius, 1, chunkCells / 2);
                int rm = math.clamp(settings.TownMainRadius, rs, chunkCells / 2);
                // prefix sum of passable cell centres (water / steep / occupied)
                var land = new int[(n + 1) * (n + 1)];
                float clrT = math.max(1f, settings.Clearance);
                for (int j = 0; j < n; j++)
                    for (int i = 0; i < n; i++)
                    {
                        float2 c = gMin + new float2((i + 0.5f) * S2.x, (j + 0.5f) * S2.y);
                        bool ok = site.WaterAt(c) <= settings.WaterDepth && site.SlopeAt(c) <= settings.MaxGrade && !site.Occupied(c, clrT);
                        int row = (j + 1) * (n + 1) + (i + 1);
                        land[row] = land[row - 1] + land[row - (n + 1)] - land[row - (n + 1) - 1] + (ok ? 1 : 0);
                    }
                int LandRect(int r0, int c0, int r1, int c1)
                {
                    r0 = math.clamp(r0, 0, n); c0 = math.clamp(c0, 0, n); r1 = math.clamp(r1, 0, n); c1 = math.clamp(c1, 0, n);
                    if (r1 <= r0 || c1 <= c0) return 0;
                    return land[r1 * (n + 1) + c1] - land[r0 * (n + 1) + c1] - land[r1 * (n + 1) + c0] + land[r0 * (n + 1) + c0];
                }
                int tg = settings.TownGrid;
                var slots = new List<int>(tg);
                for (int t = 0; t < tg; t++) slots.Add(math.clamp((int)math.floor((t + 0.5f) * chunkCols / tg), 0, chunkCols - 1));
                var picked = new List<(int Row, int Col, int Radius, int Land, int SlotRow, int SlotCol)>();
                float minFrac = math.clamp(settings.TownMinLand, 0f, 0.95f);
                foreach (int sc in slots)
                    foreach (int sr in slots)
                    {
                        // best centre for a satellite square inside this superblock (tie: nearest the block's centre)
                        int r0 = sr * chunkCells + rs, r1 = sr * chunkCells + chunkCells - 1 - rs;
                        int c0 = sc * chunkCells + rs, c1 = sc * chunkCells + chunkCells - 1 - rs;
                        if (r1 < r0 || c1 < c0) continue;
                        float mr = (sr + 0.5f) * chunkCells - 0.5f, mc = (sc + 0.5f) * chunkCells - 0.5f;
                        int bestR = -1, bestC = -1, bestLand = -1;
                        for (int cr = r0; cr <= r1; cr++)
                            for (int cc = c0; cc <= c1; cc++)
                            {
                                int cnt = LandRect(cr - rs, cc - rs, cr + rs + 1, cc + rs + 1);
                                if (cnt > bestLand
                                    || (cnt == bestLand && bestR >= 0
                                        && math.distancesq(new float2(cc, cr), new float2(mc, mr)) < math.distancesq(new float2(bestC, bestR), new float2(mc, mr))))
                                { bestLand = cnt; bestR = cr; bestC = cc; }
                            }
                        int sq = (2 * rs + 1) * (2 * rs + 1);
                        if (bestR < 0 || bestLand < (int)Math.Ceiling(minFrac * sq)) continue;
                        picked.Add((bestR, bestC, rs, bestLand, sr, sc));
                    }
                if (picked.Count > 0)
                {
                    // the main town is the largest one (tie: nearest the map centre)
                    int mainI = 0;
                    for (int k = 1; k < picked.Count; k++)
                    {
                        var a = picked[k]; var b = picked[mainI];
                        if (a.Land > b.Land
                            || (a.Land == b.Land && math.distancesq(new float2(a.Col, a.Row), new float2(n * 0.5f - 0.5f, n * 0.5f - 0.5f))
                                < math.distancesq(new float2(b.Col, b.Row), new float2(n * 0.5f - 0.5f, n * 0.5f - 0.5f))))
                            mainI = k;
                    }
                    {
                        var m = picked[mainI];
                        int sr = m.SlotRow, sc = m.SlotCol;
                        int r0 = sr * chunkCells + rm, r1 = sr * chunkCells + chunkCells - 1 - rm;
                        int c0 = sc * chunkCells + rm, c1 = sc * chunkCells + chunkCells - 1 - rm;
                        if (r1 >= r0 && c1 >= c0)
                        {
                            float mr = (sr + 0.5f) * chunkCells - 0.5f, mc = (sc + 0.5f) * chunkCells - 0.5f;
                            int bestR = -1, bestC = -1, bestLand = -1;
                            for (int cr = r0; cr <= r1; cr++)
                                for (int cc = c0; cc <= c1; cc++)
                                {
                                    int cnt = LandRect(cr - rm, cc - rm, cr + rm + 1, cc + rm + 1);
                                    if (cnt > bestLand
                                        || (cnt == bestLand && bestR >= 0
                                            && math.distancesq(new float2(cc, cr), new float2(mc, mr)) < math.distancesq(new float2(bestC, bestR), new float2(mc, mr))))
                                    { bestLand = cnt; bestR = cr; bestC = cc; }
                                }
                            int sqm = (2 * rm + 1) * (2 * rm + 1);
                            if (bestR >= 0 && bestLand >= (int)Math.Ceiling(minFrac * sqm))
                                picked[mainI] = (bestR, bestC, rm, bestLand, sr, sc);
                        }
                    }
                    int mainSlotRow = picked[mainI].SlotRow, mainSlotCol = picked[mainI].SlotCol;
                    picked.Sort((a, b) => a.SlotRow != b.SlotRow ? a.SlotRow.CompareTo(b.SlotRow) : a.SlotCol.CompareTo(b.SlotCol));
                    // district centres with a main flag; used for land-use centrality and reserved-block clustering only
                    for (int k = 0; k < picked.Count; k++)
                    {
                        var p = picked[k];
                        int col = p.Col, row = p.Row;
                        var town = new CityTown
                        {
                            Index = layout.Towns.Count, Row = row, Col = col, Radius = p.Radius,
                            Main = p.SlotRow == mainSlotRow && p.SlotCol == mainSlotCol,
                            Center = gMin + new float2((col + 0.5f) * S2.x, (row + 0.5f) * S2.y),
                            LandCells = p.Land,
                            Chunk = math.clamp(row / chunkCells, 0, chunkCols - 1) * chunkCols + math.clamp(col / chunkCells, 0, chunkCols - 1),
                        };
                        layout.Towns.Add(town);
                    }
                }
                stats.Towns = layout.Towns.Count;
            }

            var bases = new List<BaseEdge>();
            // vertical edges: line i, cell row j (j -> j+1). (V12) every pair of passable nodes is joined: a
            // sample that is too steep, occupied or wet is crossed by a tunnel piece in step 3 instead of
            // leaving the road missing (dead end) on this side of the barrier.
            for (int i = 0; i < n1; i++)
                for (int j = 0; j < n; j++)
                {
                    if (!nodeOk[j * n1 + i] || !nodeOk[(j + 1) * n1 + i]) continue;
                    var cl = ClassOf(i);
                    float2 a = gMin + new float2(i * S2.x, j * S2.y), b = gMin + new float2(i * S2.x, (j + 1) * S2.y);
                    bases.Add(new BaseEdge { P0 = a, P1 = b, Class = cl, NodeA = j * n1 + i, NodeB = (j + 1) * n1 + i, BaseKind = 0, BaseI = i, BaseJ = j, Length = math.distance(a, b) });
                }
            // horizontal edges: line j, cell col i (i -> i+1)
            for (int j = 0; j < n1; j++)
                for (int i = 0; i < n; i++)
                {
                    if (!nodeOk[j * n1 + i] || !nodeOk[j * n1 + i + 1]) continue;
                    var cl = ClassOf(j);
                    float2 a = gMin + new float2(i * S2.x, j * S2.y), b = gMin + new float2((i + 1) * S2.x, j * S2.y);
                    bases.Add(new BaseEdge { P0 = a, P1 = b, Class = cl, NodeA = j * n1 + i, NodeB = j * n1 + i + 1, BaseKind = 1, BaseI = i, BaseJ = j, Length = math.distance(a, b) });
                }
            // (V12) gap edges: a grid line whose nodes are rejected inside a barrier (river / lake, rail corridor,
            // steep mountain, existing obstacle) is bridged between the last passable node on one side and the
            // first passable node on the other side by one long tunnel edge. Every grid line thus reaches the
            // opposite bank; the road network stays one connected grid and no isolated pocket remains.
            for (int i = 0; i < n1; i++)
            {
                int prev = -1;
                for (int j = 0; j < n1; j++)
                {
                    if (!nodeOk[j * n1 + i]) continue;
                    if (prev >= 0 && j - prev >= 2)
                    {
                        float len = (j - prev) * S2.y;
                        if (len <= settings.TunnelGapMaxM)
                        {
                            float2 a = gMin + new float2(i * S2.x, prev * S2.y), b = gMin + new float2(i * S2.x, j * S2.y);
                            bases.Add(new BaseEdge { P0 = a, P1 = b, Class = ClassOf(i), NodeA = prev * n1 + i, NodeB = j * n1 + i, BaseKind = 0, BaseI = i, BaseJ = prev, GridSpan = j - prev, GapEdge = true, Length = len });
                        }
                    }
                    prev = j;
                }
            }
            for (int j = 0; j < n1; j++)
            {
                int prev = -1;
                for (int i = 0; i < n1; i++)
                {
                    if (!nodeOk[j * n1 + i]) continue;
                    if (prev >= 0 && i - prev >= 2)
                    {
                        float len = (i - prev) * S2.x;
                        if (len <= settings.TunnelGapMaxM)
                        {
                            float2 a = gMin + new float2(prev * S2.x, j * S2.y), b = gMin + new float2(i * S2.x, j * S2.y);
                            bases.Add(new BaseEdge { P0 = a, P1 = b, Class = ClassOf(j), NodeA = j * n1 + prev, NodeB = j * n1 + i, BaseKind = 1, BaseI = prev, BaseJ = j, GridSpan = i - prev, GapEdge = true, Length = len });
                        }
                    }
                    prev = i;
                }
            }
            cancel.ThrowIfCancellationRequested();
            progress?.Invoke(0.35);

            // ── 2. highway corridor (whole map, road gates on east and west) ──
            var chains = new List<Chain>();
            var gateAccess = new List<FinalEdge>();
            // (V13) grid nodes where a tunnel piece is already below ground: no surface street, ramp, connector
            // or shore road may meet the network there (a surface edge joined to an underground node produces
            // the warped concrete "dead knot" patch at that junction).
            var undergroundNodes = new HashSet<int>();
            var highwaySegments = new List<(float2 A, float2 B)>();   // for corridor cell skipping
            var gateList = new List<CityGate>();
            foreach (var g in site.Gates)
                if (g != null && math.all(g.Point >= rect.Min - 50f) && math.all(g.Point <= rect.Max + 50f)) gateList.Add(g);
            stats.Gates = gateList.Count;

            if (scope.Kind == CityScopeKind.WholeMap && gateList.Count >= 2)
                BuildHighway(site, scope, settings, cancel, gateList, nodes, AddNode, bases, chains, gateAccess, highwaySegments, out layout.HighwayNote);

            progress?.Invoke(0.55);
            cancel.ThrowIfCancellationRequested();

            // ── 2c. (V11) large building parcels: a university campus (2×1 cells) and an airport (4×2 cells)
            //        are merged out of adjacent grid cells by leaving out their internal streets (never
            //        arterial), so the large lots of University01 / Airport01 fit; parcel blocks stay reserved. ──
            var campusCells = new List<(int Row, int Col, int W, int H)>();
            {
                var cd = settings.Design;
                bool wantsUni = false, wantsAirport = false;
                if (cd != null && settings.Services != null)
                {
                    if (cd.Education >= 3)
                        foreach (var sp in settings.Services)
                            if (sp != null && sp.Kind == CityServiceKind.Education && sp.Role == "university" && sp.Capacity > 0) { wantsUni = true; break; }
                    if (cd.Transit >= 3)
                        foreach (var sp in settings.Services)
                            if (sp != null && sp.Kind == CityServiceKind.Transit && sp.Role == "air" && sp.Capacity > 0) { wantsAirport = true; break; }
                }
                if ((wantsUni || wantsAirport) && n >= 4 && S2.x > 60f)
                {
                    long BKey(int kind, int i, int j) => ((long)kind << 40) | ((long)i << 20) | (uint)j;
                    var baseMap = new Dictionary<long, BaseEdge>();
                    foreach (var b in bases)
                        if (b.BaseKind == 0 || b.BaseKind == 1) baseMap[BKey(b.BaseKind, b.BaseI, b.BaseJ)] = b;
                    float clr = settings.Clearance;
                    var cellOk = new bool[n * n];
                    var cellFlat = new float[n * n];
                    for (int j = 0; j < n; j++)
                        for (int i = 0; i < n; i++)
                        {
                            float2 c0 = gMin + new float2(i * S2.x, j * S2.y);
                            float2 center = c0 + S2 * 0.5f;
                            bool ok = true;
                            if (highwaySegments.Count > 0)
                            {
                                float lim = 0.6f * math.min(S2.x, S2.y);
                                foreach (var seg in highwaySegments)
                                {
                                    float2 ab = seg.B - seg.A;
                                    float t = math.clamp(math.dot(center - seg.A, ab) / math.max(1e-6f, math.dot(ab, ab)), 0f, 1f);
                                    if (math.distance(center, seg.A + ab * t) < lim) { ok = false; break; }
                                }
                            }
                            if (ok && (site.WaterAt(center) > settings.WaterDepth || site.SlopeAt(center) > settings.MaxGrade || site.Occupied(center, clr))) ok = false;
                            for (int k = 0; k < 4 && ok; k++)
                            {
                                float2 p = center + new float2(((k & 1) == 0 ? -0.28f : 0.28f) * S2.x, ((k & 2) == 0 ? -0.28f : 0.28f) * S2.y);
                                if (site.WaterAt(p) > settings.WaterDepth || site.SlopeAt(p) > settings.MaxGrade || site.Occupied(p, clr)) ok = false;
                            }
                            float hmin = float.MaxValue, hmax = float.MinValue;
                            if (ok)
                                for (int sz = 0; sz <= 2; sz++)
                                    for (int sx = 0; sx <= 2; sx++)
                                    {
                                        float h = site.HeightAt(new float2(c0.x + sx * 0.5f * S2.x, c0.y + sz * 0.5f * S2.y));
                                        hmin = Math.Min(hmin, h); hmax = Math.Max(hmax, h);
                                    }
                            cellOk[j * n + i] = ok;
                            cellFlat[j * n + i] = ok ? hmax - hmin : float.MaxValue;
                        }
                    var townC = layout.Towns.Count > 0 ? layout.Towns[0].Center : (layout.BuildMin + layout.BuildMax) * 0.5f;
                    float mapSpan = math.min(layout.BuildMax.x - layout.BuildMin.x, layout.BuildMax.y - layout.BuildMin.y);
                    void TryReserve(int pw, int ph, int want, bool airport)
                    {
                        var picks = new List<(float Score, int Row, int Col, List<BaseEdge> Inner)>();
                        for (int row = 0; row + ph <= n; row++)
                            for (int col = 0; col + pw <= n; col++)
                            {
                                float flat = 0f;
                                bool ok = true;
                                for (int r = row; r < row + ph && ok; r++)
                                    for (int c = col; c < col + pw; c++)
                                    {
                                        if (!cellOk[r * n + c]) { ok = false; break; }
                                        flat = math.max(flat, cellFlat[r * n + c]);
                                    }
                                if (!ok) continue;
                                foreach (var cc in campusCells)
                                    if (col < cc.Col + cc.W && col + pw > cc.Col && row < cc.Row + cc.H && row + ph > cc.Row) { ok = false; break; }
                                if (!ok) continue;
                                for (int r = row; r < row + ph && ok; r++)
                                    if (!baseMap.ContainsKey(BKey(0, col, r)) || !baseMap.ContainsKey(BKey(0, col + pw, r))) ok = false;
                                for (int c = col; c < col + pw && ok; c++)
                                    if (!baseMap.ContainsKey(BKey(1, c, row)) || !baseMap.ContainsKey(BKey(1, c, row + ph))) ok = false;
                                if (!ok) continue;
                                // (V11) the parcel interior must stay clear of the highway corridor (its chain is not a
                                // block road, so check the segment distance to the parcel interior explicitly)
                                {
                                    float2 iMin = gMin + new float2(col * S2.x + settings.WidthOf(settings.LineClass(col)) * 0.5f,
                                        row * S2.y + settings.WidthOf(settings.LineClass(row)) * 0.5f);
                                    float2 iMax = gMin + new float2((col + pw) * S2.x - settings.WidthOf(settings.LineClass(col + pw)) * 0.5f,
                                        (row + ph) * S2.y - settings.WidthOf(settings.LineClass(row + ph)) * 0.5f);
                                    foreach (var seg in highwaySegments)
                                        if (Out.SegmentRectDistance(seg.A, seg.B, iMin, iMax) < settings.WidthOf(CityRoadClass.Highway) * 0.5f + 6f) { ok = false; break; }
                                }
                                if (!ok) continue;
                                var inner = new List<BaseEdge>();
                                for (int r = row; r < row + ph && ok; r++)
                                    for (int c = col + 1; c < col + pw && ok; c++)
                                    {
                                        if (!baseMap.TryGetValue(BKey(0, c, r), out var be)) { ok = false; break; }
                                        if (!airport && be.Class != CityRoadClass.Local) { ok = false; break; }
                                        inner.Add(be);
                                    }
                                for (int r = row + 1; r < row + ph && ok; r++)
                                    for (int c = col; c < col + pw && ok; c++)
                                    {
                                        if (!baseMap.TryGetValue(BKey(1, c, r), out var be)) { ok = false; break; }
                                        if (!airport && be.Class != CityRoadClass.Local) { ok = false; break; }
                                        inner.Add(be);
                                    }
                                if (!ok) continue;
                                float2 bc = gMin + new float2((col + pw * 0.5f) * S2.x, (row + ph * 0.5f) * S2.y);
                                float dist = math.distance(bc, townC);
                                float score = airport ? flat * 30f + math.abs(dist - 0.42f * mapSpan) : dist + flat * 30f;
                                picks.Add((score, row, col, inner));
                            }
                        picks.Sort((a, b) =>
                        {
                            int sc = a.Score.CompareTo(b.Score);
                            return sc != 0 ? sc : (a.Row * n + a.Col).CompareTo(b.Row * n + b.Col);
                        });
                        int taken = 0;
                        foreach (var p in picks)
                        {
                            bool near = false;
                            foreach (var cc in campusCells)
                                if (p.Col < cc.Col + cc.W + 1 && p.Col + pw + 1 > cc.Col && p.Row < cc.Row + cc.H + 1 && p.Row + ph + 1 > cc.Row) { near = true; break; }
                            if (near) continue;
                            foreach (var be in p.Inner)
                            {
                                bases.Remove(be);
                                baseMap.Remove(BKey(be.BaseKind, be.BaseI, be.BaseJ));
                            }
                            campusCells.Add((p.Row, p.Col, pw, ph));
                            if (++taken >= want) break;
                        }
                    }
                    if (wantsUni) TryReserve(2, 1, 2, false);
                    if (wantsAirport) TryReserve(4, 2, 2, true);
                }
            }

            // ── 3. (V9/V10/V11/V12) underpasses: a grid road keeps its line across our highway corridor,
            //      across existing roads / rail tracks, under interior river / lake spans and across steep or
            //      occupied spans; it dives under them with one continuous profile (ground / ramp / deep
            //      tunnel / ramp / ground). V13: every tunnel is 20 m deep, the ramps split at 10 m depth into a
            //      lowered approach and a tunnel section the game's own elevation classifier turns into a portal
            //      (no forced Tunnel upgrade), and surface streets never meet an underground node. When a
            //      profile does not fit one grid edge the crossing is solved over a
            //      run of collinear grid edges (up to TunnelExtendMax each side): the shared nodes are cleared
            //      of crossing streets and the profile is sliced back onto every edge, so the tunnel connects
            //      the roads on both sides instead of dropping one. Gap edges (bridging rejected nodes across
            //      a river / rail corridor / steep mountain) use the same solver and keep the whole grid in one
            //      connected network. ──
            {
                var byEdge = new Dictionary<BaseEdge, (List<(float S, float Sin, float Half, float Cover)> Cross, bool Highway, bool Water)>();
                float hwyHalf = settings.WidthOf(CityRoadClass.Highway) * 0.5f + settings.Clearance;
                var netCross = new List<CitySite.NetCrossing>();
                foreach (var baseEdge in bases)
                {
                    float len = baseEdge.Length;
                    if (len < 1e-3f) continue;
                    List<(float S, float Sin, float Half, float Cover)> list = null;
                    bool highwayCross = false;
                    bool waterCross = false;
                    float edgeHalf = settings.WidthOf(baseEdge.Class) * 0.5f;
                    bool wetAny = false;
                    if (baseEdge.GapEdge)
                    {
                        // The whole gap edge lies inside the barrier (the rejected nodes between the two
                        // passable end nodes): one corridor covers it completely; ramps run on the land edges
                        // that the extension solver absorbs on both sides.
                        int ws = math.max(2, (int)math.ceil(len / 4f));
                        for (int k = 0; k <= ws; k++)
                            if (site.WaterAt(math.lerp(baseEdge.P0, baseEdge.P1, k / (float)ws)) > settings.WaterDepth) { wetAny = true; break; }
                        list = new List<(float, float, float, float)>
                        {
                            (len * 0.5f, 1f, len * 0.5f, wetAny ? settings.TunnelWaterCover : settings.TunnelCover),
                        };
                        waterCross = wetAny;
                    }
                    else
                    {
                        if (chains.Count > 0)
                        {
                            for (int ci = 0; ci < chains.Count; ci++)
                                foreach (var seg in chains[ci].Segs)
                                {
                                    if (!SegmentIntersect(baseEdge.P0, baseEdge.P1, seg.A, seg.B, out float t, out float u)) continue;
                                    if (t <= 0.015f || t >= 0.985f) continue;
                                    float2 d = baseEdge.P1 - baseEdge.P0;
                                    float segLen = math.max(1e-4f, math.distance(seg.A, seg.B));
                                    float sin = math.abs(d.x * (seg.B - seg.A).y - d.y * (seg.B - seg.A).x) / math.max(1e-4f, len * segLen);
                                    if (list == null) list = new List<(float, float, float, float)>();
                                    list.Add((t * len, math.max(0.2f, sin), hwyHalf, settings.TunnelCover));
                                    highwayCross = true;
                                }
                        }
                        netCross.Clear();
                        site.CollectTunnelCrossings(baseEdge.P0, baseEdge.P1, settings.WidthOf(baseEdge.Class) * 0.5f, settings.TunnelNetClearance, netCross);
                        if (netCross.Count > 0)
                        {
                            if (list == null) list = new List<(float, float, float, float)>();
                            foreach (var nc in netCross)
                                list.Add((nc.S, math.max(0.08f, nc.Sin), nc.Half, nc.Rail ? settings.TunnelRailCover : settings.TunnelRoadCover));
                        }
                        // interior water span (river / lake): an underwater tunnel corridor below the bed
                        {
                            int ws = math.max(2, (int)math.ceil(len / 2f));
                            int wetStart = -1;
                            for (int k = 0; k <= ws; k++)
                            {
                                float t = k / (float)ws;
                                bool wet = site.WaterAt(math.lerp(baseEdge.P0, baseEdge.P1, t)) > settings.WaterDepth;
                                if (wet && wetStart < 0) wetStart = k;
                                else if (!wet && wetStart >= 0)
                                {
                                    if (wetStart > 0 && k < ws)
                                    {
                                        float s0 = len * wetStart / ws, s1 = len * k / ws;
                                        if (s1 - s0 >= 2f)
                                        {
                                            if (list == null) list = new List<(float, float, float, float)>();
                                            list.Add(((s0 + s1) * 0.5f, 1f, (s1 - s0) * 0.5f + 1.5f, settings.TunnelWaterCover));
                                            waterCross = true;
                                        }
                                    }
                                    wetStart = -1;
                                }
                            }
                        }
                        // (V12) steep or hard-occupied spans between passable nodes: tunnel under them instead
                        // of leaving the edge missing (mountain slopes, existing obstacles, power pylons, ...).
                        {
                            float hardHalf = edgeHalf + settings.Clearance;
                            int us = math.max(2, (int)math.ceil(len / 3f));
                            int badStart = -1;
                            for (int k = 0; k <= us; k++)
                            {
                                float t = k / (float)us;
                                float2 p = math.lerp(baseEdge.P0, baseEdge.P1, t);
                                bool bad = site.WaterAt(p) <= settings.WaterDepth
                                    && (site.SlopeAt(p) > settings.MaxGrade || site.HardOccupied(p, hardHalf));
                                if (bad && badStart < 0) badStart = k;
                                else if (!bad && badStart >= 0)
                                {
                                    float s0 = len * badStart / us, s1 = len * k / us;
                                    if (s1 - s0 >= 2f)
                                    {
                                        if (list == null) list = new List<(float, float, float, float)>();
                                        list.Add(((s0 + s1) * 0.5f, 1f, (s1 - s0) * 0.5f + settings.Clearance, settings.TunnelCover));
                                    }
                                    badStart = -1;
                                }
                            }
                            // an unsafe span running to the edge end is grown through the run like a gap: cover
                            // the whole remaining end of the edge so the ramp is placed on the neighbouring land.
                            if (badStart >= 0)
                            {
                                float s0 = len * badStart / us;
                                if (len - s0 >= 2f)
                                {
                                    if (list == null) list = new List<(float, float, float, float)>();
                                    list.Add(((s0 + len) * 0.5f, 1f, (len - s0) * 0.5f + settings.Clearance, settings.TunnelCover));
                                }
                            }
                        }
                    }
                    if (list != null) byEdge[baseEdge] = (list, highwayCross, waterCross);
                }

                // neighbours / incident edges for the multi-edge tunnel profile solver
                Dictionary<int, List<BaseEdge>> nodeBase = null;
                var baseByLine = new Dictionary<long, BaseEdge>();
                long LineKey(int kind, int i, int j) => ((long)kind << 40) | ((long)i << 20) | (uint)j;
                if (byEdge.Count > 0)
                {
                    nodeBase = new Dictionary<int, List<BaseEdge>>();
                    foreach (var b in bases)
                    {
                        if (b.BaseKind == 0 || b.BaseKind == 1) baseByLine[LineKey(b.BaseKind, b.BaseI, b.BaseJ)] = b;
                        if (b.NodeA >= 0)
                        {
                            if (!nodeBase.TryGetValue(b.NodeA, out var la)) nodeBase[b.NodeA] = la = new List<BaseEdge>();
                            la.Add(b);
                        }
                        if (b.NodeB >= 0)
                        {
                            if (!nodeBase.TryGetValue(b.NodeB, out var lb)) nodeBase[b.NodeB] = lb = new List<BaseEdge>();
                            lb.Add(b);
                        }
                    }
                }

                CityTunnelPiece[] SliceProfile(CityTunnelPiece[] prof, float tA, float tB)
                {
                    if (prof == null || tB - tA < 1e-5f) return null;
                    var res = new List<CityTunnelPiece>(prof.Length);
                    foreach (var pc in prof)
                    {
                        float a = math.max(pc.T0, tA), b = math.min(pc.T1, tB);
                        if (b - a < 1e-4f) continue;
                        float u0 = (a - tA) / (tB - tA), u1 = (b - tA) / (tB - tA);
                        float y0 = 0f, y1 = 0f;
                        if (pc.Tunnel)
                        {
                            float span = math.max(1e-5f, pc.T1 - pc.T0);
                            y0 = math.lerp(pc.Y0, pc.Y1, (a - pc.T0) / span);
                            y1 = math.lerp(pc.Y0, pc.Y1, (b - pc.T0) / span);
                        }
                        res.Add(new CityTunnelPiece { T0 = u0, T1 = u1, Tunnel = pc.Tunnel, Deep = pc.Deep, MinCover = pc.MinCover, Y0 = y0, Y1 = y1 });
                    }
                    return res.Count > 0 ? res.ToArray() : null;
                }

                // (V12) Fit a crossing on the edge itself or on a collinear run of up to TunnelExtendMax
                // neighbour edges per side. The profile is solved on the whole run (long, gentle ramps deep
                // under the barrier) and sliced back onto each edge; absorbed nodes get their crossing streets
                // cleared so the ramp passes underneath smoothly.
                bool TryFitRun(BaseEdge edge, List<(float S, float Sin, float Half, float Cover)> crossingList, bool shallow,
                    out CityTunnelPiece[] edgeProfile, out string why)
                {
                    edgeProfile = null;
                    why = shallow ? "crossing too shallow" : "";
                    if (shallow) return false;
                    int maxExt = math.max(0, settings.TunnelExtendMax);
                    if (!settings.TunnelExtendAcrossNodes) maxExt = 0;

                    var left = new List<BaseEdge>();
                    var right = new List<BaseEdge>();
                    var leftPerp = new List<List<BaseEdge>>();
                    var rightPerp = new List<List<BaseEdge>>();
                    if (nodeBase != null && maxExt > 0)
                    {
                        void BuildSide(int dir, List<BaseEdge> chain, List<List<BaseEdge>> perps)
                        {
                            BaseEdge cur = edge;
                            for (int step = 0; step < maxExt; step++)
                            {
                                int ni, nj;
                                if (cur.BaseKind == 0) { ni = cur.BaseI; nj = dir < 0 ? cur.BaseJ - 1 : cur.BaseJ + cur.GridSpan; }
                                else { nj = cur.BaseJ; ni = dir < 0 ? cur.BaseI - 1 : cur.BaseI + cur.GridSpan; }
                                if (!baseByLine.TryGetValue(LineKey(cur.BaseKind, ni, nj), out var next)) break;
                                int shared = dir < 0 ? cur.NodeA : cur.NodeB;
                                int otherShared = dir < 0 ? next.NodeB : next.NodeA;
                                if (shared != otherShared) break;
                                if (next.Class != edge.Class) break;
                                if (next.TunnelProfile != null || next.Cuts != null || next.Splits != null || byEdge.ContainsKey(next)) break;
                                var localPerp = new List<BaseEdge>();
                                bool ok = true;
                                if (nodeBase.TryGetValue(shared, out var incident))
                                {
                                    foreach (var b in incident)
                                    {
                                        if (ReferenceEquals(b, cur) || ReferenceEquals(b, next) || ReferenceEquals(b, edge)) continue;
                                        if (b.TunnelProfile != null || b.Cuts != null || b.Splits != null || byEdge.ContainsKey(b)) { ok = false; break; }
                                        localPerp.Add(b);
                                    }
                                }
                                if (!ok) break;
                                chain.Add(next);
                                perps.Add(localPerp);
                                cur = next;
                            }
                        }
                        BuildSide(-1, left, leftPerp);
                        BuildSide(1, right, rightPerp);
                    }

                    // try shorter extensions first; within one total length prefer the fewest cleared cross edges
                    var combos = new List<(int Total, int Perp, int L, int R)>();
                    for (int total = 0; total <= left.Count + right.Count; total++)
                    {
                        for (int L = 0; L <= left.Count; L++)
                        {
                            int R = total - L;
                            if (R < 0 || R > right.Count) continue;
                            var seenPerp = new HashSet<BaseEdge>();
                            for (int k = 0; k < L; k++) foreach (var b in leftPerp[k]) seenPerp.Add(b);
                            for (int k = 0; k < R; k++) foreach (var b in rightPerp[k]) seenPerp.Add(b);
                            combos.Add((total, seenPerp.Count, L, R));
                        }
                    }
                    combos.Sort((a, b) =>
                    {
                        int c = a.Total.CompareTo(b.Total);
                        if (c != 0) return c;
                        c = a.Perp.CompareTo(b.Perp);
                        if (c != 0) return c;
                        c = a.L.CompareTo(b.L);
                        return c != 0 ? c : a.R.CompareTo(b.R);
                    });

                    string lastWhy = "";
                    foreach (var combo in combos)
                    {
                        int L = combo.L, R = combo.R;
                        var segs = new List<BaseEdge>(L + R + 1);
                        for (int k = L - 1; k >= 0; k--) segs.Add(left[k]);
                        segs.Add(edge);
                        for (int k = 0; k < R; k++) segs.Add(right[k]);
                        float offsetCenter = 0f, totalLen = 0f;
                        for (int k = 0; k < L; k++) offsetCenter += left[k].Length;
                        foreach (var s in segs) totalLen += s.Length;
                        if (totalLen < 2f) continue;
                        var runStart = segs[0].P0;
                        var runEnd = segs[segs.Count - 1].P1;
                        var terrain = CityEdgeTerrain.Build(runStart, runEnd, site.HeightAt);
                        var listC = new List<CityUnderpass.Crossing>(crossingList.Count);
                        bool anyShallow = false;
                        foreach (var c in crossingList)
                        {
                            if (c.Sin < 0.05f) { anyShallow = true; break; }
                            listC.Add(new CityUnderpass.Crossing(c.S + offsetCenter, c.Sin, c.Half, c.Cover));
                        }
                        if (anyShallow) { lastWhy = "crossing too shallow"; continue; }
                        if (!CityUnderpass.TryBuild(settings.WidthOf(edge.Class), terrain, listC, settings, out var cprof, out string runWhy, out _))
                        {
                            lastWhy = runWhy;
                            continue;
                        }
                        var assigned = new List<(BaseEdge Edge, CityTunnelPiece[] Profile)>(segs.Count);
                        float acc = 0f;
                        bool sliceOk = true;
                        foreach (var s in segs)
                        {
                            float tA = acc / totalLen;
                            acc += s.Length;
                            float tB = acc / totalLen;
                            var part = SliceProfile(cprof, tA, tB);
                            if (part == null) { sliceOk = false; break; }
                            assigned.Add((s, part));
                        }
                        if (!sliceOk) { lastWhy = "profile slice failed"; continue; }
                        foreach (var a in assigned) a.Edge.TunnelProfile = a.Profile;
                        edgeProfile = edge.TunnelProfile;
                        if (L + R > 0)
                        {
                            var seenPerp = new HashSet<BaseEdge>();
                            for (int k = 0; k < L; k++) foreach (var b in leftPerp[k]) seenPerp.Add(b);
                            for (int k = 0; k < R; k++) foreach (var b in rightPerp[k]) seenPerp.Add(b);
                            foreach (var b in seenPerp)
                            {
                                bases.Remove(b);
                                baseByLine.Remove(LineKey(b.BaseKind, b.BaseI, b.BaseJ));
                            }
                            stats.TunnelExtended += L + R;
                        }
                        return true;
                    }
                    why = lastWhy.Length > 0 ? lastWhy : why;
                    return false;
                }

                var ordered = new List<KeyValuePair<BaseEdge, (List<(float S, float Sin, float Half, float Cover)> Cross, bool Highway, bool Water)>>(byEdge);
                ordered.Sort((a, b) =>
                {
                    int c = a.Key.BaseKind.CompareTo(b.Key.BaseKind);
                    if (c != 0) return c;
                    c = a.Key.BaseI.CompareTo(b.Key.BaseI);
                    return c != 0 ? c : a.Key.BaseJ.CompareTo(b.Key.BaseJ);
                });
                foreach (var kv in ordered)
                {
                    var edge = kv.Key;
                    if (edge.TunnelProfile != null) continue;   // already got a profile as an absorbed neighbour
                    var crossingList = kv.Value.Cross;
                    bool highwayCross = kv.Value.Highway;
                    bool waterCross = kv.Value.Water;
                    bool shallow = false;
                    foreach (var c in crossingList) if (c.Sin < 0.05f) { shallow = true; break; }
                    if (TryFitRun(edge, crossingList, shallow, out _, out string why))
                        continue;
                    // No fit even on the longest allowed run: drop the whole edge (no stub sticking into the
                    // barrier; the remaining network keeps the opposite side reachable through other lines).
                    (edge.Cuts ?? (edge.Cuts = new List<double2>())).Add(new double2(0.0, 1.0));
                    if (highwayCross)
                    {
                        edge.TunnelUnmet = true;
                        edge.TunnelWhy = why;
                    }
                    stats.TunnelSkipped++;
                    if (stats.TunnelSkipped <= 4)
                    {
                        float sMin = float.MaxValue, sMax = float.MinValue;
                        foreach (var c in crossingList) { sMin = math.min(sMin, c.S); sMax = math.max(sMax, c.S); }
                        layout.HighwayNote += (layout.HighwayNote.Length > 0 ? "; " : "") + $"skip {(waterCross ? "Water " : "")}{edge.Class} L {edge.Length:F0} x{crossingList.Count} S {sMin:F0}..{sMax:F0} half {crossingList[0].Half:F1} ({why})";
                    }
                }

                // (V12/V13) prune dangling dead-end stubs left behind by cleared crossing streets / tunnel runs:
                // no road (not even an avenue or a tunnel piece) may end in mid-air at a barrier or cleared node.
                for (int pass = 0; pass < 32; pass++)
                {
                    var deg = new Dictionary<int, int>();
                    foreach (var b in bases)
                    {
                        // edges dropped whole by a failed tunnel fit are not built, so they must not count as
                        // connections that hide a dead-end stub next to them
                        if (b.Cuts != null && b.Cuts.Count > 0) continue;
                        if (b.NodeA >= 0) { deg.TryGetValue(b.NodeA, out int da); deg[b.NodeA] = da + 1; }
                        if (b.NodeB >= 0) { deg.TryGetValue(b.NodeB, out int db); deg[b.NodeB] = db + 1; }
                    }
                    var prune = new List<BaseEdge>();
                    foreach (var b in bases)
                    {
                        if (b.Cuts != null && b.Cuts.Count > 0) continue;
                        int da = b.NodeA >= 0 && deg.TryGetValue(b.NodeA, out int xa) ? xa : 9;
                        int db = b.NodeB >= 0 && deg.TryGetValue(b.NodeB, out int xb) ? xb : 9;
                        if (da <= 1 || db <= 1) prune.Add(b);
                    }
                    if (prune.Count == 0) break;
                    foreach (var b in prune) bases.Remove(b);
                }

                // (V13) remove surface streets that would meet a tunnel piece below ground: at every grid node
                // where a profiled edge ends below the surface, drop non-collinear base edges there, then prune
                // any dead-end stubs that removal exposed.
                var deepKind = new Dictionary<int, int>();   // node -> line kind of the tunnel (0/1, -1 = unknown/crossing)
                void NoteDeepNode(int node, BaseEdge b, float y, float2 at)
                {
                    if (node < 0) return;
                    if (site.HeightAt(at) - y <= 1.5f) return;
                    if (!deepKind.TryGetValue(node, out int k)) deepKind[node] = b.BaseKind >= 0 ? b.BaseKind : -1;
                    else if (k != (b.BaseKind >= 0 ? b.BaseKind : -1)) deepKind[node] = -1;
                    undergroundNodes.Add(node);
                }
                foreach (var b in bases)
                {
                    var prof = b.TunnelProfile;
                    if (prof == null || prof.Length == 0) continue;
                    if (prof[0].Tunnel) NoteDeepNode(b.NodeA, b, prof[0].Y0, b.P0);
                    if (prof[prof.Length - 1].Tunnel) NoteDeepNode(b.NodeB, b, prof[prof.Length - 1].Y1, b.P1);
                }
                if (deepKind.Count > 0)
                {
                    var crossRemove = new List<BaseEdge>();
                    foreach (var b in bases)
                    {
                        if (b.TunnelProfile != null) continue;
                        bool badA = b.NodeA >= 0 && deepKind.TryGetValue(b.NodeA, out int ka) && ka >= 0 && b.BaseKind >= 0 && ka != b.BaseKind;
                        bool badB = b.NodeB >= 0 && deepKind.TryGetValue(b.NodeB, out int kb) && kb >= 0 && b.BaseKind >= 0 && kb != b.BaseKind;
                        if (badA || badB) crossRemove.Add(b);
                    }
                    foreach (var b in crossRemove) bases.Remove(b);
                    if (crossRemove.Count > 0)
                    {
                        for (int pass = 0; pass < 32; pass++)
                        {
                            var deg = new Dictionary<int, int>();
                            foreach (var b in bases)
                            {
                                if (b.Cuts != null && b.Cuts.Count > 0) continue;
                                if (b.NodeA >= 0) { deg.TryGetValue(b.NodeA, out int da); deg[b.NodeA] = da + 1; }
                                if (b.NodeB >= 0) { deg.TryGetValue(b.NodeB, out int db); deg[b.NodeB] = db + 1; }
                            }
                            var prune = new List<BaseEdge>();
                            foreach (var b in bases)
                            {
                                if (b.Cuts != null && b.Cuts.Count > 0) continue;
                                int da = b.NodeA >= 0 && deg.TryGetValue(b.NodeA, out int xa) ? xa : 9;
                                int db = b.NodeB >= 0 && deg.TryGetValue(b.NodeB, out int xb) ? xb : 9;
                                if (da <= 1 || db <= 1) prune.Add(b);
                            }
                            if (prune.Count == 0) break;
                            foreach (var b in prune) bases.Remove(b);
                        }
                    }
                }
            }
            progress?.Invoke(0.68);

            cancel.ThrowIfCancellationRequested();

            // ── 4. final straight edges from base edges (splits + cuts) and highway chains ──
            var final = new List<FinalEdge>(bases.Count + 256);
            foreach (var b in bases)
            {
                if (b.Splits == null && b.Cuts == null)
                {
                    final.Add(new FinalEdge { A = b.P0, B = b.P1, Class = b.Class, NodeA = b.NodeA, NodeB = b.NodeB, BaseKind = b.BaseKind, BaseI = b.BaseI, BaseJ = b.BaseJ, GridSpan = b.GridSpan, GapEdge = b.GapEdge, Length = b.Length, TunnelProfile = b.TunnelProfile, TunnelUnmet = b.TunnelUnmet, TunnelWhy = b.TunnelWhy });
                    continue;
                }
                var cuts = MergeCuts(b.Cuts);
                var splits = b.Splits ?? new List<KeyValuePair<double, int>>();
                splits.Sort((x, y) => x.Key.CompareTo(y.Key));
                // walk intervals between consecutive split points (0 and 1 included)
                double lastT = 0.0; int lastNode = b.NodeA;
                for (int si = 0; si <= splits.Count; si++)
                {
                    double t = si < splits.Count ? math.clamp(splits[si].Key, 0.0, 1.0) : 1.0;
                    int node = si < splits.Count ? splits[si].Value : b.NodeB;
                    if (t > lastT + 1e-6)
                        EmitPieces(b, lastT, lastNode, t, node, cuts, final, settings);
                    if (si < splits.Count) { lastT = t; lastNode = node; }
                }
            }
            foreach (var chain in chains)
                foreach (var seg in chain.Segs)
                {
                    if (seg.Splits == null)
                    {
                        final.Add(new FinalEdge { A = seg.A, B = seg.B, Class = CityRoadClass.Highway, NodeA = seg.NodeA, NodeB = seg.NodeB, AttachA = -1, AttachB = -1, Length = seg.Length, MarginLink = true });
                        continue;
                    }
                    var splits = seg.Splits;
                    splits.Sort((x, y) => x.Key.CompareTo(y.Key));
                    double lastT = 0.0; int lastNode = seg.NodeA;
                    for (int si = 0; si <= splits.Count; si++)
                    {
                        double t = si < splits.Count ? math.clamp(splits[si].Key, 0.0, 1.0) : 1.0;
                        int node = si < splits.Count ? splits[si].Value : seg.NodeB;
                        if (t > lastT + 1e-6)
                        {
                            float2 a = math.lerp(seg.A, seg.B, (float)lastT), b = math.lerp(seg.A, seg.B, (float)t);
                            float len = math.distance(a, b);
                            if (len >= math.min(2f, settings.MinPieceMeters))
                                final.Add(new FinalEdge { A = a, B = b, Class = CityRoadClass.Highway, NodeA = lastNode, NodeB = node, Length = len, MarginLink = true });
                        }
                        if (si < splits.Count) { lastT = t; lastNode = node; }
                    }
                }
            // gate attaches on the first / last highway edges of each chain
            foreach (var chain in chains)
            {
                if (chain.Segs.Count == 0) continue;
                int firstNode = chain.Segs[0].NodeA;
                foreach (var e in final)
                    if (e.Class == CityRoadClass.Highway && e.NodeA == firstNode && e.AttachA < 0 && chain.StartAttach >= 0)
                    {
                        // the first emitted piece starting at NodeA with no predecessor is the chain start
                        e.AttachA = chain.StartAttach;
                        firstNode = int.MinValue;
                        break;
                    }
                int lastNode = chain.Segs[chain.Segs.Count - 1].NodeB;
                for (int k = final.Count - 1; k >= 0; k--)
                {
                    var e = final[k];
                    if (e.Class == CityRoadClass.Highway && e.NodeB == lastNode && e.AttachB < 0 && chain.EndAttach >= 0)
                    {
                        e.AttachB = chain.EndAttach;
                        break;
                    }
                }
            }
            // (V7) normal-road gate access links (built last, no highway corridor cuts)
            final.AddRange(gateAccess);

            // ── 4b2. (V13) highway access ramps: connect grid nodes near the highway to the nearest highway
            //         vertex with a Collector ramp, at intervals along the whole highway. Only nodes that are
            //         already T/corner nodes in the final street network (degree 2 or 3) are used, so a ramp
            //         turns a T into a clean 4-way junction instead of adding a fifth leg to a 4-way grid
            //         intersection (those produced warped pavement knots in the junction mesh). Interior nodes
            //         are preferred over border nodes so ramps appear along the middle of the map. ──
            if (chains.Count > 0 && final.Count > 0)
            {
                var chainVerts = new Dictionary<int, float2>();
                var chainSegsAll = new List<(float2 A, float2 B)>();
                foreach (var ch in chains)
                    foreach (var sg in ch.Segs)
                    {
                        if (sg.NodeA >= 0) chainVerts[sg.NodeA] = sg.A;
                        if (sg.NodeB >= 0) chainVerts[sg.NodeB] = sg.B;
                        chainSegsAll.Add((sg.A, sg.B));
                    }
                var verts = new List<(float2 P, int Node)>(chainVerts.Count);
                foreach (var kvp in chainVerts) verts.Add((kvp.Value, kvp.Key));
                verts.Sort((a, b) => a.Node.CompareTo(b.Node));
                if (verts.Count > 0)
                {
                    var deg = new Dictionary<int, int>();
                    var dirs = new Dictionary<int, List<float2>>();
                    var major = new HashSet<int>();
                    var nodePos = new Dictionary<int, float2>();
                    foreach (var e in final)
                    {
                        if (e.Class == CityRoadClass.Highway || e.NodeA < 0 || e.NodeB < 0) continue;
                        if (e.NodeA < nodes.Count) nodePos[e.NodeA] = nodes[e.NodeA];
                        if (e.NodeB < nodes.Count) nodePos[e.NodeB] = nodes[e.NodeB];
                        deg.TryGetValue(e.NodeA, out int da); deg[e.NodeA] = da + 1;
                        deg.TryGetValue(e.NodeB, out int db); deg[e.NodeB] = db + 1;
                        if (e.Class == CityRoadClass.Arterial || e.Class == CityRoadClass.Collector)
                        {
                            major.Add(e.NodeA);
                            major.Add(e.NodeB);
                        }
                        float2 ed;
                        if (e.BaseKind == 0 || e.BaseKind == 1)
                            ed = math.normalize(e.B - e.A);
                        else
                            ed = math.lengthsq(e.B - e.A) > 1e-4f ? math.normalize(e.B - e.A) : default;
                        if (math.lengthsq(ed) > 0.5f)
                        {
                            if (!dirs.TryGetValue(e.NodeA, out var la)) dirs[e.NodeA] = la = new List<float2>(2);
                            if (la.Count < 4) la.Add(ed);
                            if (!dirs.TryGetValue(e.NodeB, out var lb)) dirs[e.NodeB] = lb = new List<float2>(2);
                            if (lb.Count < 4) lb.Add(-ed);
                        }
                    }
                    // candidate grid nodes: final degree 2 or 3, not a highway node
                    var near = new List<(float Dist, int Node)>();
                    float border = math.min(S2.x, S2.y) * 0.6f;
                    foreach (var kvp in nodePos)
                    {
                        int nodeId = kvp.Key;
                        if (chainVerts.ContainsKey(nodeId) || undergroundNodes.Contains(nodeId)) continue;
                        if (!deg.TryGetValue(nodeId, out int d) || d < 2 || d > 3) continue;
                        float2 p0 = kvp.Value;
                        if (p0.x < gMin.x || p0.x > gMin.x + n * S2.x || p0.y < gMin.y || p0.y > gMin.y + n * S2.y) continue;
                        float nearestD = float.MaxValue;
                        foreach (var v in verts)
                        {
                            float d2 = math.distance(p0, v.P);
                            if (d2 < nearestD) nearestD = d2;
                        }
                        if (nearestD > 420f) continue;
                        bool nearBorder = p0.x < gMin.x + border || p0.x > gMin.x + n * S2.x - border
                            || p0.y < gMin.y + border || p0.y > gMin.y + n * S2.y - border;
                        float score = nearestD + (nearBorder ? 140f : 0f) + (major.Contains(nodeId) ? 0f : 60f);
                        near.Add((score, nodeId));
                    }
                    near.Sort((a, b) => a.Dist != b.Dist ? a.Dist.CompareTo(b.Dist) : a.Node.CompareTo(b.Node));
                    var rampNodes = new HashSet<int>();
                    var rampSegs = new List<(float2 A, float2 B)>();
                    var rampStarts = new List<float2>();
                    float rampHalf = settings.WidthOf(CityRoadClass.Collector) * 0.5f;
                    int ramps = 0, tries = 0;
                    const int MaxRamps = 220;
                    var cand = new List<(float D, float2 P, int Node)>();
                    foreach (var mn in near)
                    {
                        if (ramps >= MaxRamps || tries >= 4000) break;
                        int nodeId = mn.Node;
                        if (rampNodes.Contains(nodeId)) continue;
                        tries++;
                        float2 p0 = nodePos[nodeId];
                        if (!dirs.TryGetValue(nodeId, out var ndirs) || ndirs == null) continue;
                        cand.Clear();
                        foreach (var v in verts)
                        {
                            float dv = math.distance(p0, v.P);
                            if (dv < 20f || dv > 420f) continue;
                            float2 u = (v.P - p0) / math.max(1e-3f, dv);
                            bool along = false;
                            foreach (var dd in ndirs) if (math.abs(math.dot(u, dd)) > 0.93f) { along = true; break; }
                            if (along) continue;   // leave the road at a real angle
                            cand.Add((dv, v.P, v.Node));
                        }
                        cand.Sort((a, b) => a.D != b.D ? a.D.CompareTo(b.D) : a.Node.CompareTo(b.Node));
                        int chosen = -1;
                        float2 chosenP = default;
                        float chosenD = 0f;
                        for (int ci = 0; ci < cand.Count && ci < 14; ci++)
                        {
                            var c = cand[ci];
                            bool bad = false;
                            int steps = math.max(2, (int)math.ceil(c.D / 6f));
                            for (int k = 1; k < steps && !bad; k++)
                            {
                                float s = k / (float)steps;
                                float2 p = math.lerp(p0, c.P, s);
                                if (site.WaterAt(p) > settings.WaterDepth) { bad = true; break; }
                                if (s > 0.10f && s < 0.90f)
                                {
                                    if (site.Occupied(p, rampHalf + 1.5f) || site.HardOccupied(p, rampHalf + 0.5f)) { bad = true; break; }
                                    foreach (var rs in rampSegs)
                                        if (Out.SegmentSegmentDistance(p0, c.P, rs.A, rs.B) < rampHalf * 1.6f) { bad = true; break; }
                                    if (bad) break;
                                }
                            }
                            if (bad) continue;
                            foreach (var sg in chainSegsAll)
                                if (SegmentIntersect(p0, c.P, sg.A, sg.B, out _, out float cu)
                                    && math.distance(math.lerp(sg.A, sg.B, cu), c.P) > 6f) { bad = true; break; }
                            if (bad) continue;
                            foreach (var e in final)
                            {
                                if (e.Class == CityRoadClass.Highway) continue;
                                if (e.NodeA == nodeId || e.NodeB == nodeId) continue;
                                if (SegmentIntersect(p0, c.P, e.A, e.B, out _, out _)) { bad = true; break; }
                            }
                            if (bad) continue;
                            chosen = c.Node; chosenP = c.P; chosenD = c.D;
                            break;
                        }
                        if (chosen < 0) continue;
                        rampNodes.Add(nodeId);
                        rampStarts.Add(p0);
                        final.Add(new FinalEdge
                        {
                            A = p0, B = chosenP, Class = CityRoadClass.Collector, NodeA = nodeId, NodeB = chosen,
                            AttachA = -1, AttachB = -1, BaseKind = -1, BaseI = -1, BaseJ = -1,
                            Length = chosenD, Ramp = true, MarginLink = true,
                        });
                        rampSegs.Add((p0, chosenP));
                        ramps++;
                    }
                    if (ramps > 0)
                    {
                        stats.HighwayRamps = ramps;
                        layout.HighwayNote += (layout.HighwayNote.Length > 0 ? "; " : "") + $"{ramps} highway ramp(s)";
                    }
                }
            }

            // ── 4c. (V6) whole-map: stitch the non-highway road components (pipes / power follow roads) with straight
            //        collector connectors where two components come close on passable land. Keeps satellites on one
            //        utility network without joining locals/collectors to the highway corridors.
            if (townsActive && settings.ConnectorMaxM > 0f && settings.ConnectorMax > 0 && final.Count > 0)
            {
                var ufC = new UnionFind(nodes.Count);
                var nodeUsed = new bool[nodes.Count];
                foreach (var e in final)
                {
                    if (e.Class == CityRoadClass.Highway) continue;
                    if (e.NodeA >= 0 && e.NodeA < nodeUsed.Length) nodeUsed[e.NodeA] = true;
                    if (e.NodeB >= 0 && e.NodeB < nodeUsed.Length) nodeUsed[e.NodeB] = true;
                    if (e.NodeA >= 0 && e.NodeB >= 0) ufC.Union(e.NodeA, e.NodeB);
                }
                float bucket = Math.Max(50f, settings.ConnectorMaxM);
                float2 bmin = gMin - new float2(1f);
                var buckets = new Dictionary<long, List<int>>();
                var used = new List<int>();
                for (int k = 0; k < nodes.Count && k < nodeUsed.Length; k++)
                {
                    if (!nodeUsed[k] || undergroundNodes.Contains(k)) continue;
                    if (nodes[k].x < gMin.x || nodes[k].y < gMin.y || nodes[k].x > gMax.x || nodes[k].y > gMax.y) continue;
                    long key = NodeBucketKey(nodes[k], bmin, bucket);
                    if (!buckets.TryGetValue(key, out var list)) buckets[key] = list = new List<int>();
                    list.Add(k);
                    used.Add(k);
                }
                var cand = new List<(float Dist, int A, int B)>();
                foreach (int a in used)
                {
                    var pa = nodes[a];
                    int bx = (int)math.floor((pa.x - bmin.x) / bucket), by = (int)math.floor((pa.y - bmin.y) / bucket);
                    int ra = ufC.Find(a);
                    for (int dy = -1; dy <= 1; dy++)
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            long key = ((long)(bx + dx) << 32) | (uint)(by + dy);
                            if (!buckets.TryGetValue(key, out var list)) continue;
                            for (int li = 0; li < list.Count; li++)
                            {
                                int b = list[li];
                                if (b <= a) continue;
                                if (ufC.Find(b) == ra) continue;
                                float d = math.distance(pa, nodes[b]);
                                if (d < 12f || d > settings.ConnectorMaxM) continue;
                                cand.Add((d, a, b));
                            }
                        }
                }
                cand.Sort((x, y) => x.Dist.CompareTo(y.Dist));
                int connectors = 0, attempts = 0;
                float halfC = settings.WidthOf(CityRoadClass.Collector) * 0.5f + settings.Clearance;
                foreach (var c in cand)
                {
                    if (connectors >= settings.ConnectorMax) break;
                    if (attempts++ > 4000) break;
                    if (ufC.Find(c.A) == ufC.Find(c.B)) continue;
                    float2 pa = nodes[c.A], pb = nodes[c.B];
                    bool ok = true;
                    int steps = math.max(2, (int)math.ceil(c.Dist / math.max(2f, settings.SampleStep)));
                    for (int k = 1; k < steps && ok; k++)
                    {
                        float2 p = math.lerp(pa, pb, k / (float)steps);
                        if (site.WaterAt(p) > settings.WaterDepth || site.SlopeAt(p) > settings.MaxGrade || site.Occupied(p, halfC)) ok = false;
                    }
                    if (!ok) continue;
                    final.Add(new FinalEdge { A = pa, B = pb, Class = CityRoadClass.Collector, NodeA = c.A, NodeB = c.B, AttachA = -1, AttachB = -1, BaseKind = -1, BaseI = -1, BaseJ = -1, Length = c.Dist });
                    ufC.Union(c.A, c.B);
                    connectors++;
                }
                // second pass: components still apart (hills / cliffs between their grid roads) get a connector
                // on steep ground too — the build pipeline uses anarchy and keeps the road, so water & sewage
                // pipes reach the satellite towns that the highway alone cannot carry water to. Water and
                // existing structures are still never crossed.
                if (connectors < settings.ConnectorMax)
                {
                    int steepAttempts = 0;
                    foreach (var c in cand)
                    {
                        if (connectors >= settings.ConnectorMax || steepAttempts++ > 4000) break;
                        if (ufC.Find(c.A) == ufC.Find(c.B)) continue;
                        float2 pa = nodes[c.A], pb = nodes[c.B];
                        bool ok = true;
                        int steps = math.max(2, (int)math.ceil(c.Dist / Math.Max(2f, settings.SampleStep)));
                        for (int k = 1; k < steps && ok; k++)
                        {
                            float2 p = math.lerp(pa, pb, k / (float)steps);
                            if (site.WaterAt(p) > settings.WaterDepth || site.Occupied(p, halfC)) ok = false;
                        }
                        if (!ok) continue;
                        final.Add(new FinalEdge { A = pa, B = pb, Class = CityRoadClass.Collector, NodeA = c.A, NodeB = c.B, AttachA = -1, AttachB = -1, BaseKind = -1, BaseI = -1, BaseJ = -1, Length = c.Dist });
                        ufC.Union(c.A, c.B);
                        connectors++;
                    }
                }
                // (V9) third pass: significant components still apart (too far or too winding for a straight
                // connector) get a collector road routed on dry land by A*. The highway no longer joins the
                // grid at grade, so satellite towns and far grid parts must be stitched by the grid itself.
                // Water, existing structures and the highway corridor are never crossed at grade.
                if (settings.ConnectorAstarMax > 0)
                {
                    int maxNewNodes = settings.ConnectorAstarMax * 600 + 256;
                    var ufD = new UnionFind(nodes.Count + maxNewNodes);
                    foreach (var e in final)
                    {
                        if (e.Class == CityRoadClass.Highway) continue;
                        if (e.NodeA >= 0 && e.NodeB >= 0) ufD.Union(e.NodeA, e.NodeB);
                    }
                    float collHalf = settings.WidthOf(CityRoadClass.Collector) * 0.5f + settings.Clearance;
                    int made = 0, tried = 0;
                    string lastAstar = "";
                    var skipRoots = new HashSet<int>();
                    // coarse clear-land components (64 m cells, 5 samples each with water + existing structures):
                    // only components that share one reachable land area can get a connector, so fragments in a
                    // water- or obstacle-bound pocket are skipped before any A* route is attempted
                    int dnx = math.max(2, (int)math.ceil((gMax.x - gMin.x) / 64f)), dnz = math.max(2, (int)math.ceil((gMax.y - gMin.y) / 64f));
                    float dcx = (gMax.x - gMin.x) / dnx, dcz = (gMax.y - gMin.y) / dnz;
                    var dryC = new int[dnx * dnz];
                    var dryQ = new int[dnx * dnz];
                    int dryNext = 0;
                    float dOff = 0.3f * math.max(dcx, dcz);
                    for (int z0 = 0; z0 < dnz; z0++)
                        for (int x0 = 0; x0 < dnx; x0++)
                        {
                            float2 p = new float2(gMin.x + (x0 + 0.5f) * dcx, gMin.y + (z0 + 0.5f) * dcz);
                            bool ok = true;
                            for (int k = 0; k < 5 && ok; k++)
                            {
                                float2 q = p;
                                if (k == 1) q.x -= dOff; else if (k == 2) q.x += dOff; else if (k == 3) q.y -= dOff; else if (k == 4) q.y += dOff;
                                q = math.clamp(q, gMin, gMax);
                                if (site.WaterAt(q) > settings.WaterDepth || site.Occupied(q, collHalf)) ok = false;
                            }
                            if (!ok) dryC[z0 * dnx + x0] = -1;
                        }
                    for (int k0 = 0; k0 < dryC.Length; k0++)
                    {
                        if (dryC[k0] != 0) continue;
                        dryNext++;
                        int qh = 0, qt = 0; dryQ[qt++] = k0; dryC[k0] = dryNext;
                        while (qh < qt)
                        {
                            int cur = dryQ[qh++]; int cx = cur % dnx, cz = cur / dnx;
                            if (cx > 0 && dryC[cur - 1] == 0) { dryC[cur - 1] = dryNext; dryQ[qt++] = cur - 1; }
                            if (cx < dnx - 1 && dryC[cur + 1] == 0) { dryC[cur + 1] = dryNext; dryQ[qt++] = cur + 1; }
                            if (cz > 0 && dryC[cur - dnx] == 0) { dryC[cur - dnx] = dryNext; dryQ[qt++] = cur - dnx; }
                            if (cz < dnz - 1 && dryC[cur + dnx] == 0) { dryC[cur + dnx] = dryNext; dryQ[qt++] = cur + dnx; }
                        }
                    }
                    int DryOf(int node)
                    {
                        float2 p = nodes[node];
                        int x = math.clamp((int)math.floor((p.x - gMin.x) / dcx), 0, dnx - 1);
                        int z = math.clamp((int)math.floor((p.y - gMin.y) / dcz), 0, dnz - 1);
                        return dryC[z * dnx + x];
                    }
                    for (int pass = 0; pass < settings.ConnectorAstarMax * 3 && made < settings.ConnectorAstarMax && tried < settings.ConnectorAstarMax; pass++)
                    {
                        var compLen = new Dictionary<int, double>();
                        foreach (var e in final)
                        {
                            if (e.Class == CityRoadClass.Highway) continue;
                            int r = e.NodeA >= 0 ? ufD.Find(e.NodeA) : e.NodeB >= 0 ? ufD.Find(e.NodeB) : -1;
                            if (r < 0) continue;
                            compLen.TryGetValue(r, out double l);
                            compLen[r] = l + e.Length;
                        }
                        int mainRoot = -1; double bestLen = -1.0;
                        foreach (var kv in compLen)
                            if (kv.Value > bestLen + 0.01 || (Math.Abs(kv.Value - bestLen) <= 0.01 && kv.Key < mainRoot)) { bestLen = kv.Value; mainRoot = kv.Key; }
                        if (mainRoot < 0) break;
                        int targetRoot = -1; double targetLen = -1.0;
                        foreach (var kv in compLen)
                        {
                            if (kv.Key == mainRoot || skipRoots.Contains(kv.Key)) continue;
                            if (kv.Value < settings.ConnectorAstarMinM) continue;
                            if (kv.Value > targetLen) { targetLen = kv.Value; targetRoot = kv.Key; }
                        }
                        if (targetRoot < 0) break;
                        var mainList = new List<int>();
                        var targetList = new List<int>();
                        for (int k = 0; k < nodes.Count && k < ufD.Size; k++)
                        {
                            // connectors never start or end on margin access links (nodes outside the edge margin)
                            float2 pn = nodes[k];
                            if (pn.x < gMin.x || pn.y < gMin.y || pn.x > gMax.x || pn.y > gMax.y) continue;
                            int r = ufD.Find(k);
                            if (r == mainRoot) mainList.Add(k);
                            else if (r == targetRoot) targetList.Add(k);
                        }
                        if (mainList.Count == 0 || targetList.Count == 0) { skipRoots.Add(targetRoot); continue; }
                        var mainDry = new HashSet<int>();
                        foreach (int m in mainList) { int dc = DryOf(m); if (dc > 0) mainDry.Add(dc); }
                        var sameLand = new List<int>();
                        foreach (int t in targetList) if (mainDry.Contains(DryOf(t))) sameLand.Add(t);
                        if (sameLand.Count == 0) { skipRoots.Add(targetRoot); continue; }
                        var pairs = new List<(float Dist, int T, int M)>();
                        foreach (int t in sameLand)
                        {
                            float2 pt = nodes[t];
                            int bestN = -1; float bestD2 = float.MaxValue;
                            for (int mi = 0; mi < mainList.Count; mi++)
                            {
                                int m = mainList[mi];
                                float d2 = math.lengthsq(pt - nodes[m]);
                                if (d2 < bestD2) { bestD2 = d2; bestN = m; }
                            }
                            if (bestN >= 0) pairs.Add((math.sqrt(bestD2), t, bestN));
                        }
                        if (pairs.Count == 0) { skipRoots.Add(targetRoot); continue; }
                        pairs.Sort((x, y) => x.Dist.CompareTo(y.Dist));
                        bool linked = false;
                        for (int attempt = 0; attempt < 3 && attempt < pairs.Count && !linked; attempt++)
                        {
                            var pr = pairs[attempt];
                            tried++;
                            // stay inside the buildable grid area (never in the edge margin) and avoid existing world objects
                            var gridRect = new CityRect { Min = gMin, Max = gMax };
                            var path = RouteHighway(site, settings, gridRect, nodes[pr.T], nodes[pr.M], cancel, out string cnote,
                                224, collHalf, true, 45f, 0f);
                            lastAstar = cnote;
                            if (path == null || path.Count < 2) continue;
                            var pts = new List<float2>(path.Count + 8) { nodes[pr.T] };
                            for (int a = 1; a < path.Count; a++)
                            {
                                float2 a0 = pts[pts.Count - 1], b0 = path[a];
                                if (a == path.Count - 1) b0 = nodes[pr.M];
                                int div = math.max(1, (int)math.ceil(math.distance(a0, b0) / 60f));
                                for (int d = 1; d <= div; d++) pts.Add(math.lerp(a0, b0, d / (float)div));
                            }
                            pts[pts.Count - 1] = nodes[pr.M];
                            if (pts.Count < 2 || nodes.Count + pts.Count > ufD.Size) continue;
                            bool bad = false;
                            for (int a = 1; a < pts.Count && !bad; a++)
                            {
                                float2 sa = pts[a - 1], sb = pts[a];
                                int ws = math.max(2, (int)math.ceil(math.distance(sa, sb) / 8f));
                                for (int w = 0; w <= ws && !bad; w++)
                                {
                                    float2 p = math.lerp(sa, sb, w / (float)ws);
                                    if (site.WaterAt(p) > settings.WaterDepth) bad = true;
                                    else if (math.distance(p, nodes[pr.T]) > 45f && math.distance(p, nodes[pr.M]) > 45f && site.Occupied(p, collHalf)) bad = true;
                                }
                                for (int ci2 = 0; ci2 < chains.Count && !bad; ci2++)
                                    foreach (var seg in chains[ci2].Segs)
                                        if (SegmentIntersect(sa, sb, seg.A, seg.B, out float tt, out float uu)) { bad = true; break; }
                            }
                            if (bad) { lastAstar = "route rejected (water / highway / occupied)"; continue; }
                            int prevN = pr.T, added = 0;
                            for (int a = 1; a < pts.Count; a++)
                            {
                                float l = math.distance(pts[a - 1], pts[a]);
                                if (l < 0.75f) continue;
                                int curN = a == pts.Count - 1 ? pr.M : AddNode(pts[a]);
                                final.Add(new FinalEdge { A = pts[a - 1], B = pts[a], Class = CityRoadClass.Collector, NodeA = prevN, NodeB = curN, AttachA = -1, AttachB = -1, BaseKind = -1, BaseI = -1, BaseJ = -1, Length = l });
                                prevN = curN;
                                added++;
                            }
                            if (added > 0)
                            {
                                ufD.Union(pr.T, pr.M);
                                connectors++;
                                made++;
                                linked = true;
                            }
                        }
                        if (!linked) skipRoots.Add(targetRoot);
                    }
                    stats.ConnectorAstar = made;
                    if (made > 0 || tried > 0)
                        layout.HighwayNote += $"; grid connectors A* {made} (tried {tried}{(made == 0 ? ", " + lastAstar : "")})";
                }
                stats.Connectors = connectors;
            }

            // ── 4d. (V7) whole map: shoreline access ("outfall") roads. Every street component must reach water
            //        so a surface water pump or a sewage outlet can be sited on one of its roads; on the coarse
            //        grid few grid roads pass within the lot depth of a shoreline. Walk short straight rays from
            //        the component's grid nodes to the nearest water and add a local road from that node to the
            //        shore (dry side, shallow enough, no existing obstacle).
            if (townsActive)
            {
                var ufO = new UnionFind(nodes.Count);
                foreach (var e in final)
                    if (e.Class != CityRoadClass.Highway && e.NodeA >= 0 && e.NodeB >= 0) ufO.Union(e.NodeA, e.NodeB);
                var compNodes = new Dictionary<int, List<int>>();
                var compSeen = new Dictionary<int, HashSet<int>>();
                var townRoots = new HashSet<int>();
                foreach (var e in final)
                {
                    if (e.Class == CityRoadClass.Highway) continue;
                    int root = e.NodeA >= 0 ? ufO.Find(e.NodeA) : e.NodeB >= 0 ? ufO.Find(e.NodeB) : -1;
                    if (root < 0) continue;
                    if (!compNodes.TryGetValue(root, out var list))
                    {
                        compNodes[root] = list = new List<int>();
                        compSeen[root] = new HashSet<int>();
                    }
                    if (e.NodeA >= 0 && compSeen[root].Add(e.NodeA)) list.Add(e.NodeA);
                    if (e.NodeB >= 0 && compSeen[root].Add(e.NodeB)) list.Add(e.NodeB);
                    townRoots.Add(root);
                }
                var dirs = new float2[16];
                for (int d = 0; d < dirs.Length; d++)
                {
                    float a = d * (math.PI * 2f / dirs.Length);
                    dirs[d] = new float2(math.cos(a), math.sin(a));
                }
                bool HitsSiteNet(float2 a, float2 b)
                {
                    foreach (var net in site.Nets)
                    {
                        float r = net.Width * 0.5f + 5f;
                        if (Out.SegmentSegmentDistance(a, b, net.A.xz, net.B.xz) < r
                            || Out.SegmentSegmentDistance(a, b, net.B.xz, net.C.xz) < r
                            || Out.SegmentSegmentDistance(a, b, net.C.xz, net.D.xz) < r) return true;
                    }
                    return false;
                }
                bool ClearOfObstacles(float2 a, float2 b, float radius = 0f)
                {
                    float len = math.distance(a, b);
                    int steps = math.max(1, (int)math.ceil(len / 6f));
                    float r = radius > 0f ? radius : settings.WidthOf(CityRoadClass.Local) * 0.5f + 0.75f;
                    for (int k = 0; k <= steps; k++)
                        if (site.Occupied(math.lerp(a, b, k / (float)steps), r)) return false;
                    return true;
                }
                int outfalls = 0;
                foreach (int root in townRoots)
                {
                    var list = compNodes[root];
                    var usedShore = new List<float2>();
                    var shoreCands = new List<(FinalEdge Access, FinalEdge Leg, float Level, float2 Flow, float2 Shore)>();
                    int made = 0;
                    for (int attempt = 0; attempt < 6; attempt++)
                    {
                        // (V11) shore roads to the water are 4-lane two-way roads (Medium Road, Collector) for the
                        // first four attempts — the first two that fit become the upstream intake road and the
                        // downstream sewage road — with a Local fallback if the wide road cannot fit anywhere.
                        var shoreClass = attempt < 4 ? CityRoadClass.Collector : CityRoadClass.Local;
                        float shoreHalf = settings.WidthOf(shoreClass) * 0.5f + 0.75f;
                        float bestLen = float.MaxValue;
                        int bestNode = -1;
                        float2 bestEnd = float2.zero;
                        float2 bestDir = float2.zero;
                        int stride = math.max(1, list.Count / 200);
                        for (int li = 0; li < list.Count; li += stride)
                        {
                            int node = list[li];
                            if (undergroundNodes.Contains(node)) continue;
                            float2 p0 = nodes[node];
                            if (p0.x < gMin.x || p0.y < gMin.y || p0.x > gMax.x || p0.y > gMax.y) continue;
                            if (attempt > 0)
                            {
                                bool near = false;
                                foreach (var us in usedShore) if (math.distance(p0, us) < 220f) { near = true; break; }
                                if (near) continue;
                            }
                            for (int d = 0; d < dirs.Length; d++)
                            {
                                float2 prev = p0;
                                bool hitWater = false;
                                float2 shore = float2.zero;
                                for (int k = 1; k <= 130; k++)
                                {
                                    float2 p = p0 + dirs[d] * (k * 22f);
                                    if (p.x < gMin.x || p.y < gMin.y || p.x > gMax.x || p.y > gMax.y) break;
                                    float depth = site.WaterAt(p);
                                    if (depth > settings.WaterDepth)
                                    {
                                        float2 a = prev, b = p;
                                        for (int it = 0; it < 5; it++)
                                        {
                                            float2 m = (a + b) * 0.5f;
                                            if (site.WaterAt(m) > 0.08f) b = m; else a = m;
                                        }
                                        shore = a;
                                        hitWater = true;
                                        break;
                                    }
                                    if (site.SlopeAt(p) > settings.MaxGrade * 2.5f || site.Occupied(p, 6f)) break;
                                    prev = p;
                                }
                                if (!hitWater) continue;
                                float len = math.distance(p0, shore);
                                if (len < 8f || len >= bestLen) continue;
                                if (attempt > 0)
                                {
                                    bool dup = false;
                                    foreach (var us in usedShore) if (math.distance(shore, us) < 140f) { dup = true; break; }
                                    if (dup) continue;
                                }
                                bestLen = len;
                                bestNode = node;
                                bestEnd = shore;
                                bestDir = dirs[d];
                                break;
                            }
                            if (bestLen < 320f) break;
                        }
                        // fallback: no water within the short rays — find the nearest water sample on the whole map to
                        // this component's bounding box and walk straight toward it (long access road, still dry-only)
                        if (bestNode < 0 && attempt == 0 && list.Count > 0)
                        {
                            float2 cmn = new float2(float.MaxValue), cmx = new float2(float.MinValue);
                            foreach (int node in list)
                            {
                                if (undergroundNodes.Contains(node)) continue;
                                float2 np = nodes[node];
                                if (np.x < gMin.x || np.y < gMin.y || np.x > gMax.x || np.y > gMax.y) continue;
                                cmn = math.min(cmn, np);
                                cmx = math.max(cmx, np);
                            }
                            float2 wet = float2.zero;
                            float wetD = float.MaxValue;
                            bool haveWet = false;
                            int ws = math.max(1, site.NX / 128);
                            for (int j = 0; j < site.NZ; j += ws)
                                for (int i = 0; i < site.NX; i += ws)
                                {
                                    float2 p = site.Min + new float2(i * site.Cell, j * site.Cell);
                                    if (p.x < gMin.x || p.y < gMin.y || p.x > gMax.x || p.y > gMax.y) continue;
                                    if (site.WaterAt(p) <= settings.WaterDepth) continue;
                                    float2 q = math.clamp(p, cmn, cmx);
                                    float d = math.distance(p, q);
                                    if (d < wetD) { wetD = d; wet = p; haveWet = true; }
                                }
                            if (haveWet)
                            {
                                int stride2 = math.max(1, list.Count / 200);
                                for (int li = 0; li < list.Count; li += stride2)
                                {
                                    int node = list[li];
                                    if (undergroundNodes.Contains(node)) continue;
                                    float2 p0 = nodes[node];
                                    if (p0.x < gMin.x || p0.y < gMin.y || p0.x > gMax.x || p0.y > gMax.y) continue;
                                    float2 to = wet - p0;
                                    float total = math.length(to);
                                    if (total < 8f) continue;
                                    float2 dir = to / total;
                                    float2 prev = p0;
                                    bool hitWater = false;
                                    float2 shore = float2.zero;
                                    int maxSteps = (int)math.ceil(total / 20f) + 4;
                                    for (int k = 1; k <= maxSteps; k++)
                                    {
                                        float2 p = p0 + dir * math.min(total + 40f, k * 20f);
                                        if (p.x < gMin.x || p.y < gMin.y || p.x > gMax.x || p.y > gMax.y) break;
                                        if (site.WaterAt(p) > settings.WaterDepth)
                                        {
                                            float2 a = prev, b = p;
                                            for (int it = 0; it < 5; it++)
                                            {
                                                float2 m = (a + b) * 0.5f;
                                                if (site.WaterAt(m) > 0.08f) b = m; else a = m;
                                            }
                                            shore = a;
                                            hitWater = true;
                                            break;
                                        }
                                        if (site.SlopeAt(p) > settings.MaxGrade * 3.5f || site.Occupied(p, 6f)) break;
                                        prev = p;
                                    }
                                    if (!hitWater) continue;
                                    float len = math.distance(p0, shore);
                                    if (len < 8f || len >= bestLen) continue;
                                    bestLen = len;
                                    bestNode = node;
                                    bestEnd = shore;
                                    bestDir = dir;
                                    if (bestLen < 500f) break;
                                }
                            }
                        }
                        if (bestNode < 0) break;
                        var startPt = nodes[bestNode];
                        // access road to the shore, then a leg along the shoreline: the lot's water side must be
                        // beside the road (a road ending head-on at the water has dry land on both sides).
                        float2 bend = math.clamp(startPt + bestDir * Math.Max(2f, bestLen - 12f), gMin, gMax);
                        float2 tangent = new float2(bestDir.y, -bestDir.x);
                        float bestLeg = 0f;
                        float2 bestLegDir = float2.zero;
                        // (V11) keep the shore road centre far enough from the water line that the lot front
                        // (road edge + 0.5 m, then the water side) starts on dry land for a 4-lane road.
                        float back0 = settings.WidthOf(shoreClass) * 0.5f + 8f;
                        for (int off = 0; off < 4; off++)
                        {
                            float back = back0 + off * 4f;
                            if (bestLen - back < 2f) continue;
                            float2 candBend = math.clamp(startPt + bestDir * (bestLen - back), gMin, gMax);
                            if (site.WaterAt(candBend) > settings.WaterDepth) continue;
                            for (int sgn = -1; sgn <= 1; sgn += 2)
                            {
                                float2 ld = tangent * sgn;
                                float run = 0f;
                                for (int k = 1; k <= 20; k++)
                                {
                                    float2 p = candBend + ld * (k * 20f);
                                    if (p.x < gMin.x || p.y < gMin.y || p.x > gMax.x || p.y > gMax.y) break;
                                    if (site.WaterAt(p) > settings.WaterDepth || site.SlopeAt(p) > settings.MaxGrade * 2.5f || site.Occupied(p, 6f)) break;
                                    run = k * 20f;
                                }
                                if (run > bestLeg)
                                {
                                    bestLeg = run;
                                    bestLegDir = ld;
                                    bend = candBend;
                                }
                            }
                        }
                        if (bestLeg < 20f)
                        {
                            usedShore.Add(bestEnd);
                            continue;
                        }
                        float2 legEnd = math.clamp(bend + bestLegDir * bestLeg, gMin, gMax);
                        if (HitsSiteNet(startPt, bend) || HitsSiteNet(bend, legEnd)
                            || !ClearOfObstacles(startPt, bend, shoreHalf) || !ClearOfObstacles(bend, legEnd, shoreHalf))
                        {
                            usedShore.Add(bestEnd);
                            continue;
                        }
                        int bendNode = AddNode(bend);
                        var accessEdge = new FinalEdge
                        {
                            A = startPt, B = bend, Class = shoreClass, NodeA = bestNode, NodeB = bendNode,
                            AttachA = -1, AttachB = -1, BaseKind = -1, BaseI = -1, BaseJ = -1,
                            Length = math.max(2f, math.distance(startPt, bend)), ShoreAccess = true,
                        };
                        var legEdge = new FinalEdge
                        {
                            A = bend, B = legEnd, Class = shoreClass, NodeA = bendNode, NodeB = -1,
                            AttachA = -1, AttachB = -1, BaseKind = -1, BaseI = -1, BaseJ = -1, Length = bestLeg,
                            ShoreAccess = true,
                        };
                        final.Add(accessEdge);
                        final.Add(legEdge);
                        {
                            float2 wetPt = bestEnd + bestDir * 14f;
                            float level = site.HeightAt(wetPt) + site.WaterAt(wetPt);
                            shoreCands.Add((accessEdge, legEdge, level, site.FlowAt(wetPt), bestEnd));
                        }
                        usedShore.Add(bestEnd);
                        outfalls++;
                        made++;
                        if (made >= 4) break;
                    }
                    // (V11) the shore roads of the component become the upstream intake road (1) and the downstream
                    // sewage road (2): prefer the 4-lane ones, order them by the water flow direction (else by the
                    // water surface height; a flat lake splits its banks in ray order).
                    if (shoreCands.Count >= 2)
                    {
                        var fourLane = new List<(FinalEdge Access, FinalEdge Leg, float Level, float2 Flow, float2 Shore)>();
                        foreach (var c in shoreCands) if (c.Access.Class == CityRoadClass.Collector) fourLane.Add(c);
                        if (fourLane.Count < 2)
                            foreach (var c in shoreCands) if (c.Access.Class != CityRoadClass.Collector) fourLane.Add(c);
                        var a = fourLane[0];
                        var b = fourLane[1];
                        float2 avgFlow = a.Flow + b.Flow;
                        bool firstUp;
                        if (math.length(avgFlow) > 0.03f)
                        {
                            float2 f = math.normalize(avgFlow);
                            firstUp = math.dot(a.Shore, f) < math.dot(b.Shore, f);
                        }
                        else if (math.abs(a.Level - b.Level) > 0.05f) firstUp = a.Level > b.Level;
                        else firstUp = true;
                        var up = firstUp ? a : b;
                        var down = firstUp ? b : a;
                        up.Access.ShoreRole = 1; up.Leg.ShoreRole = 1;
                        down.Access.ShoreRole = 2; down.Leg.ShoreRole = 2;
                        stats.ShoreUpRoads++;
                        stats.ShoreDownRoads++;
                    }
                    else if (shoreCands.Count == 1)
                    {
                        shoreCands[0].Access.ShoreRole = 1;
                        shoreCands[0].Leg.ShoreRole = 1;
                        stats.ShoreUpRoads++;
                    }
                }
                stats.UtilityOutfalls = outfalls;
            }
            progress?.Invoke(0.78);
            cancel.ThrowIfCancellationRequested();

            // ── 5. connectivity: keep the component with gates (else the largest) ──
            // (V9) Edges sharing an outside attach id (a gate / existing road connection) meet there through
            // the existing road network, so the highway chain and the gate access roads belong to one network
            // even though the highway no longer makes at-grade junctions with the grid. Attach ids address
            // existing-net ids that can be large or negative: virtual nodes are keyed per attach id.
            var attachNode = new Dictionary<long, int>();
            int AttachVirtual(long id)
            {
                if (!attachNode.TryGetValue(id, out int v)) attachNode[id] = v = nodes.Count + attachNode.Count;
                return v;
            }
            var uf = new UnionFind(nodes.Count + final.Count * 2 + 16);
            foreach (var e in final)
            {
                if (e.NodeA >= 0 && e.NodeB >= 0) uf.Union(e.NodeA, e.NodeB);
                if (e.AttachA >= 0)
                {
                    int v = AttachVirtual(e.AttachA);
                    if (e.NodeA >= 0) uf.Union(e.NodeA, v);
                    else if (e.NodeB >= 0) uf.Union(e.NodeB, v);
                }
                if (e.AttachB >= 0)
                {
                    int v = AttachVirtual(e.AttachB);
                    if (e.NodeB >= 0) uf.Union(e.NodeB, v);
                    else if (e.NodeA >= 0) uf.Union(e.NodeA, v);
                }
            }
            int KeyOf(int finalIndex)
            {
                var e = final[finalIndex];
                if (e.NodeA >= 0) return uf.Find(e.NodeA);
                if (e.NodeB >= 0) return uf.Find(e.NodeB);
                return -1 - finalIndex;   // free-floating piece (no node): its own component
            }
            var comps = new Dictionary<int, CompInfo>();
            var gateAttachIds = new HashSet<long>();
            foreach (var g in gateList) if (g.AttachId >= 0) gateAttachIds.Add(g.AttachId);
            bool gateMode = gateList.Count > 0;
            void AddAttach(CompInfo ci, long id)
            {
                ci.Anchors++;
                if (gateMode && gateAttachIds.Contains(id)) ci.Gates.Add(id); else ci.Links++;
            }
            for (int fi = 0; fi < final.Count; fi++)
            {
                var e = final[fi];
                int root = KeyOf(fi);
                if (!comps.TryGetValue(root, out var ci)) comps[root] = ci = new CompInfo();
                ci.Length += e.Length;
                if (e.Class == CityRoadClass.Highway) ci.HighwayLen += e.Length; else ci.NonHighwayLen += e.Length;
                if (e.ShoreAccess) ci.Shore = true;
                if (e.AttachA >= 0) AddAttach(ci, e.AttachA);
                if (e.AttachB >= 0) AddAttach(ci, e.AttachB);
                if (e.GateIds != null && gateMode)
                    foreach (long gid in e.GateIds)
                        if (gateAttachIds.Contains(gid)) ci.Gates.Add(gid);
            }
            // A component is a street network that utilities and traffic can actually serve on its own.
            // Small fragments (a single clipped edge or a tiny rock) are left as natural scenery.
            var keptRoots = new HashSet<int>();
                int bestRoot = -1; CompInfo best = null;
                foreach (var kv in comps)
                {
                    var c = kv.Value;
                    if (best == null || c.NonHighwayLen > best.NonHighwayLen + 1.0
                        || (math.abs(c.NonHighwayLen - best.NonHighwayLen) <= 1.0 && c.Length > best.Length)
                        || (math.abs(c.NonHighwayLen - best.NonHighwayLen) <= 1.0 && math.abs(c.Length - best.Length) <= 1.0 && kv.Key < bestRoot))
                    {
                        best = c;
                        bestRoot = kv.Key;
                    }
                }
                // (V12) keep the one main connected street network (the whole grid is tied together by the
                // tunnel gap edges) plus the highway-only gate chains; tiny isolated fragments in a pocket
                // surrounded by water / rail are dropped instead of developed as separate islands.
                foreach (var kv in comps)
                {
                    var c = kv.Value;
                    bool gateHighway = c.HighwayLen > 1.0 && c.NonHighwayLen <= 1.0 && c.Gates.Count > 0;
                    bool bestOk = kv.Key == bestRoot && (c.NonHighwayLen >= settings.MinComponentLengthM || bestRoot >= 0);
                    if (bestOk || gateHighway) keptRoots.Add(kv.Key);
                }
                if (keptRoots.Count == 0 && bestRoot >= 0) keptRoots.Add(bestRoot);
                int highwayRoots = 0;
                foreach (int r in keptRoots)
                    if (comps.TryGetValue(r, out var c) && c.HighwayLen > 1.0 && c.NonHighwayLen <= 1.0) highwayRoots++;
                var kept = new List<FinalEdge>(final.Count);
            int droppedEdges = 0;
            for (int fi = 0; fi < final.Count; fi++)
            {
                if (keptRoots.Contains(KeyOf(fi))) kept.Add(final[fi]); else droppedEdges++;
            }
            stats.ComponentsDropped = Math.Max(0, comps.Count - keptRoots.Count);
            stats.ComponentsKept = keptRoots.Count;
            stats.IsolatedEdgesDropped = droppedEdges;
            // After pruning, every kept block borders the kept roads; Connected means one single street network
            // (the kept grade-separated highway chains are extra infrastructure, not part of the block network).
            stats.Connected = keptRoots.Count - highwayRoots == 1 && kept.Count > 0;
            if (townsActive)
            {
                int keptConn = 0;
                foreach (var e in kept)
                    if (e.Class == CityRoadClass.Collector && e.BaseKind == -1) keptConn++;
                stats.Connectors = keptConn;
            }
            var keptGates = new HashSet<long>();
            int keptLinks = 0;
            foreach (var r in keptRoots)
                if (comps.TryGetValue(r, out var kc))
                {
                    foreach (long gid in kc.Gates) keptGates.Add(gid);
                    keptLinks += kc.Links;
                }
            stats.GatesAttached = keptGates.Count;

            progress?.Invoke(0.86);
            cancel.ThrowIfCancellationRequested();

            // ── 6. frontage bookkeeping, highway corridor cells, blocks and skips ──
            var rootComp = new Dictionary<int, int>();
            foreach (var e in kept)
            {
                if (e.Class == CityRoadClass.Highway) continue;
                int root = e.NodeA >= 0 ? uf.Find(e.NodeA) : e.NodeB >= 0 ? uf.Find(e.NodeB) : -1;
                if (root >= 0 && !rootComp.ContainsKey(root)) rootComp[root] = rootComp.Count;
            }
            int CompOfEdge(FinalEdge e)
            {
                if (e.Class == CityRoadClass.Highway) return -1;
                int root = e.NodeA >= 0 ? uf.Find(e.NodeA) : e.NodeB >= 0 ? uf.Find(e.NodeB) : -1;
                return root >= 0 && rootComp.TryGetValue(root, out int c) ? c : -1;
            }
            var vKept = new bool[n1 * n];
            var hKept = new bool[n1 * n];
            var vRoot = new int[n1 * n];
            var hRoot = new int[n1 * n];
            for (int k = 0; k < vRoot.Length; k++) { vRoot[k] = -1; hRoot[k] = -1; }
            foreach (var e in kept)
            {
                if (e.BaseKind == 0)
                {
                    int comp = CompOfEdge(e);
                    for (int sp = 0; sp < math.max(1, e.GridSpan); sp++)
                    {
                        int cellRow = e.BaseJ + sp;
                        if (cellRow >= 0 && cellRow < n && e.BaseI >= 0 && e.BaseI <= n)
                        {
                            vKept[e.BaseI * n + cellRow] = true;
                            vRoot[e.BaseI * n + cellRow] = comp;
                        }
                    }
                }
                else if (e.BaseKind == 1)
                {
                    int comp = CompOfEdge(e);
                    for (int sp = 0; sp < math.max(1, e.GridSpan); sp++)
                    {
                        int cellCol = e.BaseI + sp;
                        if (cellCol >= 0 && cellCol < n && e.BaseJ >= 0 && e.BaseJ <= n)
                        {
                            hKept[e.BaseJ * n + cellCol] = true;
                            hRoot[e.BaseJ * n + cellCol] = comp;
                        }
                    }
                }
            }
            stats.ComponentCount = rootComp.Count;

            var highwayCell = new bool[n * n];
            if (highwaySegments.Count > 0)
            {
                var corridor = new List<(float2 A, float2 B)>(highwaySegments.Count);
                corridor.AddRange(highwaySegments);
                foreach (var seg in corridor)
                {
                    float2 mn = math.min(seg.A, seg.B), mx = math.max(seg.A, seg.B);
                    int x0 = math.clamp((int)math.floor((mn.x - gMin.x) / S2.x), 0, n - 1);
                    int x1 = math.clamp((int)math.floor((mx.x - gMin.x) / S2.x), 0, n - 1);
                    int y0 = math.clamp((int)math.floor((mn.y - gMin.y) / S2.y), 0, n - 1);
                    int y1 = math.clamp((int)math.floor((mx.y - gMin.y) / S2.y), 0, n - 1);
                    for (int cy = y0; cy <= y1; cy++)
                        for (int cx = x0; cx <= x1; cx++)
                        {
                            if (highwayCell[cy * n + cx]) continue;
                            float2 c0 = gMin + new float2(cx * S2.x, cy * S2.y), c1 = c0 + S2;
                            if (SegmentIntersectsRect(seg.A, seg.B, c0, c1)) highwayCell[cy * n + cx] = true;
                        }
                }
            }

            // chunk lookup
            var chunkMap = new int[chunkCols * chunkCols];
            for (int k = 0; k < chunkMap.Length; k++) chunkMap[k] = -1;
            int ChunkCellAt(float2 p)
            {
                int cx = math.clamp((int)math.floor((p.x - gMin.x) / (S2.x * chunkCells)), 0, chunkCols - 1);
                int cy = math.clamp((int)math.floor((p.y - gMin.y) / (S2.y * chunkCells)), 0, chunkCols - 1);
                return cy * chunkCols + cx;
            }

            // road edges (kept)
            int edgeIndex = 0;
            foreach (var e in kept)
            {
                float2 mid = (e.A + e.B) * 0.5f;
                float ya = site.HeightAt(e.A), yb = site.HeightAt(e.B);
                float3 a = new float3(e.A.x, ya, e.A.y), d = new float3(e.B.x, yb, e.B.y);
                float3 b = math.lerp(a, d, 1f / 3f), c = math.lerp(a, d, 2f / 3f);
                var edge = new CityRoadEdge
                {
                    Index = edgeIndex++,
                    Class = e.Class,
                    A = a, B = b, C = c, D = d,
                    Asset = settings.AssetOf(e.Class),
                    Width = settings.WidthOf(e.Class),
                    StartAttach = e.AttachA, EndAttach = e.AttachB,
                    StartNode = e.NodeA, EndNode = e.NodeB,
                    Mid = mid,
                    LengthM = e.Length,
                    GridKind = e.BaseKind, GridI = e.BaseI, GridJ = e.BaseJ,
                    GridSpan = e.GridSpan, GapEdge = e.GapEdge,
                    MarginLink = e.MarginLink,
                    TunnelProfile = e.TunnelProfile,
                    TunnelUnmet = e.TunnelUnmet,
                    TunnelWhy = e.TunnelWhy,
                    ShoreRole = e.ShoreRole,
                    ShoreAccess = e.ShoreAccess,
                };
                int ck = ChunkCellAt(mid);
                edge.Chunk = ck;
                layout.Roads.Add(edge);
                switch (e.Class)
                {
                    case CityRoadClass.Highway: stats.RoadMHighway += e.Length; stats.EdgesHighway++; break;
                    case CityRoadClass.Arterial: stats.RoadMArterial += e.Length; stats.EdgesArterial++; break;
                    case CityRoadClass.Collector: stats.RoadMCollector += e.Length; stats.EdgesCollector++; break;
                    default: stats.RoadMLocal += e.Length; stats.EdgesLocal++; break;
                }
            }
            stats.RoadM = stats.RoadMHighway + stats.RoadMArterial + stats.RoadMCollector + stats.RoadMLocal;

            // (V9) underpass counts of the kept road network (crossings on dropped edges are not built)
            stats.Tunnels = 0;
            stats.TunnelLengthM = 0f;
            stats.TunnelUnmet = 0;
            {
                var underNote = new List<string>();
                var unmetNote = new List<string>();
                foreach (var e in layout.Roads)
                {
                    if (e.TunnelProfile != null)
                    {
                        stats.Tunnels++;
                        foreach (var pc in e.TunnelProfile) if (pc.Tunnel) stats.TunnelLengthM += (pc.T1 - pc.T0) * e.LengthM;
                        if (underNote.Count < 6) underNote.Add($"{e.Class} ({e.StartXZ.x:F0},{e.StartXZ.y:F0})->({e.EndXZ.x:F0},{e.EndXZ.y:F0})");
                    }
                    if (e.TunnelUnmet)
                    {
                        stats.TunnelUnmet++;
                        if (unmetNote.Count < 8) unmetNote.Add($"{e.Class} ({e.StartXZ.x:F0},{e.StartXZ.y:F0}) {e.TunnelWhy}");
                    }
                }
                if (underNote.Count > 0) layout.HighwayNote += $"; underpasses e.g. {string.Join("; ", underNote)}";
                if (unmetNote.Count > 0) layout.HighwayNote += $"; tunnel unmet {stats.TunnelUnmet} ({string.Join("; ", unmetNote)})";
            }

            // junctions: nodes of degree >= 3 among kept edges
            {
                var degree = new Dictionary<int, int>();
                foreach (var e in kept)
                {
                    if (e.NodeA >= 0) { degree.TryGetValue(e.NodeA, out int da); degree[e.NodeA] = da + 1; }
                    if (e.NodeB >= 0) { degree.TryGetValue(e.NodeB, out int db); degree[e.NodeB] = db + 1; }
                }
                int junction = 0;
                foreach (var kv in degree) if (kv.Value >= 3) junction++;
                stats.Junctions = junction;
            }

            // block classification
            var cellKind = new byte[n * n];      // 0 land/candidate, 1 water, 2 steep, 3 obstacle, 4 highway, 5 countryside
            int waterCells = 0, steepCells = 0, obstacleCells = 0, highwayCells = 0, ruralCells = 0;
            float clearance = settings.Clearance;
            for (int j = 0; j < n; j++)
                for (int i = 0; i < n; i++)
                {
                    int id = j * n + i;
                    if (cellKind[id] != 0) continue;
                    float2 c0 = gMin + new float2(i * S2.x, j * S2.y);
                    float2 center = c0 + S2 * 0.5f;
                    byte kind = 0;
                    if (highwayCell[id]) { kind = 4; highwayCells++; }
                    else
                    {
                        int water = 0, steep = 0, blocked = 0;
                        if (site.WaterAt(center) > settings.WaterDepth) water++;
                        if (site.SlopeAt(center) > settings.MaxGrade) steep++;
                        bool centerBlocked = site.Occupied(center, clearance);
                        if (centerBlocked) blocked++;
                        for (int k = 0; k < 4; k++)
                        {
                            float2 p = center + new float2(((k & 1) == 0 ? -0.28f : 0.28f) * S2.x, ((k & 2) == 0 ? -0.28f : 0.28f) * S2.y);
                            if (site.WaterAt(p) > settings.WaterDepth) water++;
                            if (site.SlopeAt(p) > settings.MaxGrade) steep++;
                            if (site.Occupied(p, clearance)) blocked++;
                        }
                        if (water >= 2) { kind = 1; waterCells++; }
                        else if (steep >= 2) { kind = 2; steepCells++; }
                        else if (centerBlocked || blocked >= 2) { kind = 3; obstacleCells++; }
                    }
                    cellKind[id] = kind;
                }

            int isolatedCells = 0, blockIndex = 0;
            for (int j = 0; j < n; j++)
                for (int i = 0; i < n; i++)
                {
                    int id = j * n + i;
                    if (cellKind[id] != 0) continue;
                    bool front = vKept[i * n + j] || vKept[(i + 1) * n + j] || hKept[j * n + i] || hKept[(j + 1) * n + i];
                    if (!front) { isolatedCells++; continue; }
                    float2 c0 = gMin + new float2(i * S2.x, j * S2.y);
                    float2 c1 = c0 + S2;
                    int comp = -1;
                    if (vKept[i * n + j] && vRoot[i * n + j] >= 0) comp = vRoot[i * n + j];
                    else if (vKept[(i + 1) * n + j] && vRoot[(i + 1) * n + j] >= 0) comp = vRoot[(i + 1) * n + j];
                    else if (hKept[j * n + i] && hRoot[j * n + i] >= 0) comp = hRoot[j * n + i];
                    else if (hKept[(j + 1) * n + i] && hRoot[(j + 1) * n + i] >= 0) comp = hRoot[(j + 1) * n + i];
                    layout.Blocks.Add(new CityBlock
                    {
                        Index = blockIndex++,
                        Row = j, Col = i,
                        Center = (c0 + c1) * 0.5f,
                        Size = S2,
                        Ring = new[] { c0, new float2(c1.x, c0.y), c1, new float2(c0.x, c1.y) },
                        Chunk = ChunkCellAt((c0 + c1) * 0.5f),
                        Component = comp,
                    });
                }
            stats.Blocks = layout.Blocks.Count;
            if (campusCells.Count > 0)
            {
                var cellToBlock = new Dictionary<int, int>(layout.Blocks.Count);
                foreach (var b in layout.Blocks) cellToBlock[b.Row * n + b.Col] = b.Index;
                foreach (var cc in campusCells)
                {
                    var bl = new List<int>(cc.W * cc.H);
                    bool all = true;
                    for (int r = cc.Row; r < cc.Row + cc.H && all; r++)
                        for (int c = cc.Col; c < cc.Col + cc.W; c++)
                            if (cellToBlock.TryGetValue(r * n + c, out int bi)) bl.Add(bi);
                            else { all = false; break; }
                    if (!all || bl.Count == 0) continue;
                    layout.Campuses.Add(new CityCampus
                    {
                        Row = cc.Row, Col = cc.Col, W = cc.W, H = cc.H,
                        Blocks = bl.ToArray(), BlockA = bl[0], BlockB = bl.Count > 1 ? bl[1] : -1,
                    });
                    foreach (int bi in bl) layout.CampusBlocks.Add(bi);
                }
                stats.Campuses = layout.Campuses.Count;
            }
            stats.SkippedWater = waterCells;
            stats.SkippedSteep = steepCells;
            stats.SkippedObstacle = obstacleCells;
            stats.SkippedIsolated = isolatedCells;
            stats.SkippedHighway = highwayCells;
            stats.SkippedRural = ruralCells;
            stats.SkippedAreaM2 = stats.SkippedCells * (double)S * S;

            // chunks (only chunk squares that hold at least one road edge), row-major, sequential indices
            var chunkIndex = new int[chunkCols * chunkCols];
            for (int k = 0; k < chunkIndex.Length; k++) chunkIndex[k] = -1;
            for (int cy = 0; cy < chunkCols; cy++)
                for (int cx = 0; cx < chunkCols; cx++)
                {
                    int cellChunk = cy * chunkCols + cx;
                    int count = 0; float m = 0f;
                    foreach (var e in layout.Roads)
                        if (e.Chunk == cellChunk) { count++; m += e.LengthM; }
                    if (count == 0) continue;
                    float2 mn = gMin + new float2(cx * S2.x * chunkCells, cy * S2.y * chunkCells);
                    float2 mx = mn + new float2(S2.x * chunkCells, S2.y * chunkCells);
                    int idx = layout.Chunks.Count;
                    chunkIndex[cellChunk] = idx;
                    layout.Chunks.Add(new CityChunkInfo { Index = idx, Col = cx, Row = cy, Min = mn, Max = mx, Center = (mn + mx) * 0.5f, EdgeCount = count, RoadM = m });
                }
            foreach (var e in layout.Roads) e.Chunk = chunkIndex[e.Chunk];
            foreach (var bl in layout.Blocks) bl.Chunk = chunkIndex[bl.Chunk];
            stats.Chunks = layout.Chunks.Count;
            // (V7) build the free whole-map edges (connectors, shoreline access roads) in the LAST chunk: every grid
            // road they attach to then already exists, so ResolveChunkJoins can join both ends to the live road
            // nodes (before, connectors in early chunks could end up as dead ends until a later chunk attached).
            if (townsActive && layout.Chunks.Count > 0)
            {
                int lastChunk = layout.Chunks.Count - 1;
                foreach (var e in layout.Roads)
                    if (e.GridKind < 0 && e.Class != CityRoadClass.Highway) e.Chunk = lastChunk;
                // a chunk whose only road was such a free edge is now empty: drop it so no empty build chunk is
                // started (BuildService would report NothingToBuild for it)
                var counts = new int[layout.Chunks.Count];
                foreach (var e in layout.Roads) if (e.Chunk >= 0 && e.Chunk < counts.Length) counts[e.Chunk]++;
                var remap = new int[layout.Chunks.Count];
                var live = new List<CityChunkInfo>();
                for (int i = 0; i < layout.Chunks.Count; i++)
                {
                    if (counts[i] > 0)
                    {
                        remap[i] = live.Count;
                        layout.Chunks[i].Index = live.Count;
                        live.Add(layout.Chunks[i]);
                    }
                    else remap[i] = -1;
                }
                if (live.Count != layout.Chunks.Count)
                {
                    layout.Chunks.Clear();
                    layout.Chunks.AddRange(live);
                    foreach (var e in layout.Roads) if (e.Chunk >= 0) e.Chunk = remap[e.Chunk];
                    int fallback = math.max(0, layout.Chunks.Count - 1);
                    foreach (var bl in layout.Blocks)
                        if (bl.Chunk >= 0) bl.Chunk = remap[bl.Chunk] >= 0 ? remap[bl.Chunk] : fallback;
                }
                stats.Chunks = layout.Chunks.Count;
            }

            progress?.Invoke(0.94);
            cancel.ThrowIfCancellationRequested();

            double tLayout = sw.Elapsed.TotalMilliseconds, tLand, tUtil, tServ, tVal;

            // ── 7. land use: element mixes per block and the zoning strips ──
            Placemaker.Core.City.LandUse.Apply(layout);
            tLand = sw.Elapsed.TotalMilliseconds;
            progress?.Invoke(0.95);

            // ── 8. utilities: water, sewage and power buildings on reserved blocks (V4) ──
            Placemaker.Core.City.Utilities.Apply(layout);
            // A disconnected street pocket with no groundwater and no shoreline cannot be supplied with water
            // (e.g. cut off by a cliff or existing roads). When the rest of the city does have water, leave
            // such pockets unzoned instead of reporting city-wide water/service warnings for them.
            if (layout.Utilities.WaterlessBlocks.Count > 0 && layout.Utilities.WaterCapacity > 0)
            {
                var skip = new HashSet<int>(layout.Utilities.WaterlessBlocks);
                Placemaker.Core.City.LandUse.Apply(layout, skip);
                Placemaker.Core.City.Utilities.Apply(layout);
            }
            tUtil = sw.Elapsed.TotalMilliseconds;
            progress?.Invoke(0.97);

            // ── 9. services on reserved blocks and the amenity blocks handed to recipes (V5) ──
            Placemaker.Core.City.Services.Apply(layout);
            tServ = sw.Elapsed.TotalMilliseconds;
            progress?.Invoke(0.99);

            // ── 10. planning-stage validation baseline: report overlaps / invalid shapes honestly. ──
            Placemaker.Core.City.CityPlanValidator.Run(layout, stats);
            tVal = sw.Elapsed.TotalMilliseconds;

            stats.PhaseMs = $"layout {tLayout:F0} / landuse {tLand - tLayout:F0} / utilities {tUtil - tLand:F0} / services {tServ - tUtil:F0} / validate {tVal - tServ:F0}";
            progress?.Invoke(1.0);
            return layout;
        }

        private static List<double2> MergeCuts(List<double2> cuts)
        {
            var result = new List<double2>();
            if (cuts == null || cuts.Count == 0) return result;
            var sorted = new List<double2>(cuts);
            sorted.Sort((a, b) => a.x.CompareTo(b.x));
            double2 cur = new double2(math.clamp(sorted[0].x, 0.0, 1.0), math.clamp(sorted[0].y, 0.0, 1.0));
            for (int i = 1; i < sorted.Count; i++)
            {
                double2 c = new double2(math.clamp(sorted[i].x, 0.0, 1.0), math.clamp(sorted[i].y, 0.0, 1.0));
                if (c.x <= cur.y) cur.y = math.max(cur.y, c.y);
                else { result.Add(cur); cur = c; }
            }
            result.Add(cur);
            return result;
        }

        private static void EmitPieces(BaseEdge b, double t0, int n0, double t1, int n1, List<double2> cuts, List<FinalEdge> final, CityLayoutSettings settings)
        {
            double cursor = t0;
            int cursorNode = n0;
            foreach (var cut in cuts)
            {
                if (cut.y <= t0 || cut.x >= t1) continue;
                if (cut.x > cursor + 1e-6)
                    AddPiece(b, cursor, cursorNode, cut.x, -1, final, settings);
                cursor = math.max(cursor, cut.y);
                cursorNode = -1;
            }
            if (cursor < t1 - 1e-6)
                AddPiece(b, cursor, cursorNode, t1, n1, final, settings);
        }

        private static void AddPiece(BaseEdge b, double ta, int na, double tb, int nb, List<FinalEdge> final, CityLayoutSettings settings)
        {
            float len = (float)((tb - ta) * b.Length);
            if (len < settings.MinPieceMeters) return;
            float2 a = math.lerp(b.P0, b.P1, (float)ta), bb = math.lerp(b.P0, b.P1, (float)tb);
            final.Add(new FinalEdge { A = a, B = bb, Class = b.Class, NodeA = na, NodeB = nb, BaseKind = b.BaseKind, BaseI = b.BaseI, BaseJ = b.BaseJ, GridSpan = b.GridSpan, GapEdge = b.GapEdge, Length = len, TunnelUnmet = b.TunnelUnmet, TunnelWhy = b.TunnelWhy });
        }

        // ───────────────────────── highway routing ─────────────────────────

        private static void BuildHighway(CitySite site, CityScope scope, CityLayoutSettings settings, CancellationToken cancel,
            List<CityGate> gates, List<float2> nodes, Func<float2, int> addNode, List<BaseEdge> bases,
            List<Chain> chains, List<FinalEdge> gateAccess, List<(float2 A, float2 B)> segs, out string note)
        {
            note = "";
            var rect = scope.Bounds;
            // split gates into the east and west sides
            var east = new List<CityGate>();
            var west = new List<CityGate>();
            // gates are paired across the map, not relative to each other: two gates on the same border must
            // not be paired into a tiny highway while the city grid stays disconnected from them (Sunshine
            // Peninsula has both road gates on its west border).
            float midX = (rect.Min.x + rect.Max.x) * 0.5f;
            foreach (var g in gates) (g.Point.x >= midX ? east : west).Add(g);
            east.Sort((a, b) => a.Point.y.CompareTo(b.Point.y));   // south -> north
            west.Sort((a, b) => a.Point.y.CompareTo(b.Point.y));
            int pairs = math.min(2, math.min(east.Count, west.Count));

            var notes = new List<string>();
            var usedGates = new HashSet<long>();
            if (pairs == 0) notes.Add($"east {east.Count}, west {west.Count} — no east/west highway pair");

            void AddChainFromPoints(List<float2> clean, long startAttach, long endAttach)
            {
                if (clean.Count < 2) return;
                // subdivide long straight segments so every highway piece is short (per-chunk buildable)
                var chainPts = new List<float2>();
                float step = math.max(10f, settings.Highway.StepMeters);
                for (int i = 0; i < clean.Count; i++)
                {
                    if (i == 0) { chainPts.Add(clean[0]); continue; }
                    float2 a = clean[i - 1], b = clean[i];
                    int div = math.max(1, (int)math.ceil(math.distance(a, b) / step));
                    for (int d = 1; d <= div; d++) chainPts.Add(math.lerp(a, b, d / (float)div));
                }
                var chain = new Chain { StartAttach = startAttach, EndAttach = endAttach };
                chain.Points.AddRange(chainPts);
                int prevNode = addNode(chainPts[0]);
                for (int i = 1; i < chainPts.Count; i++)
                {
                    int node = addNode(chainPts[i]);
                    var a = chainPts[i - 1]; var b = chainPts[i];
                    float len = math.distance(a, b);
                    if (len < 1f) { prevNode = node; continue; }
                    chain.Segs.Add(new ChainSeg { A = a, B = b, NodeA = prevNode, NodeB = node, Length = len });
                    segs.Add((a, b));
                    prevNode = node;
                }
                chains.Add(chain);
            }

            List<float2> CleanPolyline(List<float2> pts, bool forceEnds)
            {
                var clean = new List<float2>(pts.Count);
                foreach (var p in pts)
                    if (clean.Count == 0 || math.distance(clean[clean.Count - 1], p) > 0.75f) clean.Add(p);
                return clean;
            }

            float2 eMid = float2.zero, wMid = float2.zero;
            for (int k = 0; k < pairs; k++) { eMid += east[k].Point; wMid += west[k].Point; }
            if (pairs > 0) { eMid /= pairs; wMid /= pairs; }

            if (pairs > 0)
            {
                // (V9) route the shared centreline so it only crosses grid roads where an underpass fits
                int gridN = math.max(1, settings.LocalCells);
                float mgn = math.max(0f, math.max(settings.Inset, settings.EdgeMarginM));
                float mmax = 0.4f * math.min(rect.Max.x - rect.Min.x, rect.Max.y - rect.Min.y);
                mgn = math.min(mgn, math.max(0f, mmax));
                float2 gridMin = rect.Min + new float2(mgn), gridMax = rect.Max - new float2(mgn);
                float2 gridStep = (gridMax - gridMin) / gridN;
                var center = RouteHighwaySafe(site, settings, rect, eMid, wMid, bases, gridN, gridMin, gridStep, cancel, out string routeNote);
                if (center == null)
                {
                    string safeNote = routeNote;
                    center = RouteHighway(site, settings, rect, eMid, wMid, cancel, out routeNote);
                    routeNote = $"safe route failed ({safeNote}); V8 route: {routeNote}";
                }
                if (center != null && center.Count >= 2)
                {
                    notes.Add($"pairs {pairs}; {routeNote}");
                    float offset = math.max(2f, settings.HighwayOffset);
                    // the centreline runs east -> west; perpendicular (+z when heading west) is the north side
                    for (int k = 0; k < pairs; k++)
                    {
                        bool north = east[k].Point.y >= eMid.y;
                        var eg = east[k];
                        var wg = west[k];
                        var pts = OffsetPolyline(center, offset * (north ? 1f : -1f));
                        if (pts.Count < 2) continue;
                        pts[0] = eg.Point;
                        pts[pts.Count - 1] = wg.Point;
                        var clean = CleanPolyline(pts, true);
                        if (clean.Count < 2) continue;
                        AddChainFromPoints(clean, eg.AttachId, wg.AttachId);
                        // (V9) highway gates are NOT marked used: the highway makes no at-grade junction with the grid,
                        // so the grid gets its own gate access roads (the two meet through the outside connection).
                    }
                }
                else
                {
                    notes.Add($"pairs {pairs}; {routeNote}");
                }
            }

            // (V7) island / coastal maps: the paired east-west highway route can be blocked by water while a gate on
            // the city's landmass still leads to the grid. Give every leftover gate with an outside net a normal local
            // access road to the nearest grid node of the main grid component. It is not a highway, so it creates no
            // corridor cuts through the city grid; the build joins its far end to that grid node.
            int accessRoads = 0;
            if (bases.Count > 0 && gates.Exists(g => g.AttachId >= 0 && !usedGates.Contains(g.AttachId)))
            {
                var gridUf = new UnionFind(nodes.Count);
                foreach (var b in bases) gridUf.Union(b.NodeA, b.NodeB);
                var gridLen = new Dictionary<int, float>();
                foreach (var b in bases)
                {
                    int r = gridUf.Find(b.NodeA);
                    gridLen.TryGetValue(r, out float l);
                    gridLen[r] = l + b.Length;
                }
                int mainRoot = -1; float bestLen = -1f;
                foreach (var kv in gridLen)
                    if (kv.Value > bestLen || (kv.Value == bestLen && kv.Key < mainRoot)) { bestLen = kv.Value; mainRoot = kv.Key; }
                var mainNodes = new List<int>();
                var seenMain = new HashSet<int>();
                foreach (var b in bases)
                {
                    if (gridUf.Find(b.NodeA) != mainRoot) continue;
                    if (b.NodeA >= 0 && b.NodeA < nodes.Count && seenMain.Add(b.NodeA)) mainNodes.Add(b.NodeA);
                    if (b.NodeB >= 0 && b.NodeB < nodes.Count && seenMain.Add(b.NodeB)) mainNodes.Add(b.NodeB);
                }

                // (V8) connectivity of the map's existing road network (e.g. vanilla outside-connection
                // ramps / bridges crossing islands): a gate whose land A* is blocked can still be joined
                // by connecting the main grid to any dry point on its existing road component.
                var exParent = new Dictionary<long, long>();
                long ExFind(long x)
                {
                    if (!exParent.TryGetValue(x, out long p)) { exParent[x] = x; return x; }
                    if (p == x) return x;
                    long r = ExFind(p);
                    exParent[x] = r;
                    return r;
                }
                var exRoads = new List<CitySiteNet>();
                if (site.Nets != null)
                    foreach (var n in site.Nets)
                    {
                        if (!n.IsRoad || n.StartNodeId <= 0 || n.EndNodeId <= 0) continue;
                        exRoads.Add(n);
                        long a = ExFind(n.StartNodeId), b = ExFind(n.EndNodeId);
                        if (a != b) exParent[a] = b;
                    }
                CitySiteNet NetAt(CitySiteNet n, float t)
                    => n; // (kept simple: sample below directly)
                float2 NetPoint(CitySiteNet n, float t)
                {
                    float u = 1f - t;
                    float3 p = n.A * (u * u * u) + n.B * (3f * u * u * t) + n.C * (3f * u * t * t) + n.D * (t * t * t);
                    return p.xz;
                }
                float localHalf = settings.WidthOf(CityRoadClass.Local) * 0.5f + settings.Clearance;
                bool ConnectorClear(float2 a, float2 b)
                {
                    float len = math.distance(a, b);
                    int steps = math.max(4, (int)math.ceil(len / 8f));
                    for (int s = 0; s <= steps; s++)
                    {
                        float2 p = math.lerp(a, b, s / (float)steps);
                        if (site.WaterAt(p) > settings.WaterDepth) return false;
                        if (math.distance(p, b) < 22f || math.distance(p, a) < 5f) continue;
                        if (site.Occupied(p, localHalf)) return false;
                    }
                    return true;
                }

                var usedAccessNodes = new HashSet<int>();
                foreach (var g in gates)
                {
                    if (g.AttachId < 0 || usedGates.Contains(g.AttachId)) continue;
                    int targetNode = -1;
                    float bestD = float.MaxValue;
                    for (int pass = 0; pass < 2 && targetNode < 0; pass++)
                        foreach (var b in bases)
                        {
                            if (gridUf.Find(b.NodeA) != mainRoot) continue;
                            if (b.NodeA >= 0 && b.NodeA < nodes.Count && (pass == 1 || !usedAccessNodes.Contains(b.NodeA)))
                            {
                                float dist = math.distance(nodes[b.NodeA], g.Point);
                                if (dist < bestD) { bestD = dist; targetNode = b.NodeA; }
                            }
                            if (b.NodeB >= 0 && b.NodeB < nodes.Count && (pass == 1 || !usedAccessNodes.Contains(b.NodeB)))
                            {
                                float dist = math.distance(nodes[b.NodeB], g.Point);
                                if (dist < bestD) { bestD = dist; targetNode = b.NodeB; }
                            }
                        }
                    if (targetNode < 0) continue;
                    var access = RouteHighway(site, settings, rect, g.Point, nodes[targetNode], cancel, out string accessNote,
                        320, localHalf, true, 45f);
                    if (access != null && access.Count >= 2)
                    {
                        var pts = new List<float2>(access.Count + 16);
                        for (int i = 0; i < access.Count; i++)
                        {
                            if (i == 0) { pts.Add(g.Point); continue; }
                            float2 a = pts[pts.Count - 1], b = access[i];
                            if (i == access.Count - 1) b = nodes[targetNode];
                            int div = math.max(1, (int)math.ceil(math.distance(a, b) / 60f));
                            for (int d = 1; d <= div; d++) pts.Add(math.lerp(a, b, d / (float)div));
                        }
                        if (pts.Count < 2) continue;
                        pts[pts.Count - 1] = nodes[targetNode];
                        int prev = addNode(pts[0]);
                        int added = 0;
                        for (int i = 1; i < pts.Count; i++)
                        {
                            float len = math.distance(pts[i - 1], pts[i]);
                            if (len < 0.75f) continue;
                            int cur = i == pts.Count - 1 ? targetNode : addNode(pts[i]);
                            gateAccess.Add(new FinalEdge
                            {
                                A = pts[i - 1], B = pts[i], Class = CityRoadClass.Local, NodeA = prev, NodeB = cur,
                                AttachA = added == 0 ? g.AttachId : -1, AttachB = -1,
                                BaseKind = -1, BaseI = -1, BaseJ = -1, Length = len, MarginLink = true,
                            });
                            prev = cur;
                            added++;
                        }
                        if (added > 0) { accessRoads++; usedGates.Add(g.AttachId); usedAccessNodes.Add(targetNode); continue; }
                    }

                    if (exRoads.Count > 0 && mainNodes.Count > 0)
                    {
                        CitySiteNet gateEdge = default;
                        bool hasGateEdge = false;
                        foreach (var n in exRoads)
                            if (n.Id == g.AttachId) { gateEdge = n; hasGateEdge = true; break; }
                        if (!hasGateEdge) accessNote += " (gate edge not captured)";
                        else if (gateEdge.StartNodeId <= 0) accessNote += " (gate edge has no nodes)";
                        if (hasGateEdge && gateEdge.StartNodeId > 0)
                        {
                            long root = ExFind(gateEdge.StartNodeId);
                            var compEdges = new List<CitySiteNet>();
                            foreach (var n in exRoads)
                                if (ExFind(n.StartNodeId) == root) compEdges.Add(n);
                            if (compEdges.Count > 0)
                            {
                                var gateIds = new List<long>();
                                foreach (var gg in gates)
                                {
                                    if (gg.AttachId < 0) continue;
                                    foreach (var n in compEdges)
                                        if (n.Id == gg.AttachId) { gateIds.Add(gg.AttachId); break; }
                                }
                                if (gateIds.Count == 0) gateIds.Add(g.AttachId);
                                var connPairs = new List<(float Dist, int Node, float2 Point, long Edge, float2 NodePos)>();
                                foreach (var n in compEdges)
                                {
                                    for (int k = 0; k <= 4; k++)
                                    {
                                        float2 hp = NetPoint(n, k / 4f);
                                        if (site.WaterAt(hp) > settings.WaterDepth) continue;
                                        foreach (int ni in mainNodes)
                                        {
                                            if (usedAccessNodes.Contains(ni)) continue;
                                            float2 np = nodes[ni];
                                            float dist = math.distance(np, hp);
                                            if (dist < 10f || dist > 3200f) continue;
                                            connPairs.Add((dist, ni, hp, n.Id, np));
                                        }
                                    }
                                }
                                connPairs.Sort((a, b) => a.Dist.CompareTo(b.Dist));
                                bool connected = false;
                                float connDist = 0f;
                                bool AddConnector(List<float2> rawLine, float2 nodePos, int node, float2 point, long edge)
                                {
                                    if (rawLine == null || rawLine.Count < 2) return false;
                                    var line = new List<float2>();
                                    for (int i = 0; i < rawLine.Count; i++)
                                    {
                                        if (i == 0) { line.Add(nodePos); continue; }
                                        float2 a0 = line[line.Count - 1], b0 = rawLine[i];
                                        if (i == rawLine.Count - 1) b0 = point;
                                        int div = math.max(1, (int)math.ceil(math.distance(a0, b0) / 60f));
                                        for (int d = 1; d <= div; d++) line.Add(math.lerp(a0, b0, d / (float)div));
                                    }
                                    if (line.Count < 2) return false;
                                    line[0] = nodePos;
                                    line[line.Count - 1] = point;
                                    int prev = node;
                                    int added = 0;
                                    for (int i = 1; i < line.Count; i++)
                                    {
                                        float len = math.distance(line[i - 1], line[i]);
                                        if (len < 0.5f) continue;
                                        bool last = i == line.Count - 1;
                                        int cur = last ? -1 : addNode(line[i]);
                                        gateAccess.Add(new FinalEdge
                                        {
                                            A = line[i - 1], B = line[i], Class = CityRoadClass.Local, NodeA = prev, NodeB = cur,
                                            AttachA = -1, AttachB = last ? edge : -1,
                                            BaseKind = -1, BaseI = -1, BaseJ = -1, Length = len, MarginLink = true,
                                            GateIds = added == 0 ? gateIds : null,
                                        });
                                        prev = cur;
                                        added++;
                                    }
                                    if (added <= 0) return false;
                                    accessRoads++;
                                    foreach (long gid in gateIds) usedGates.Add(gid);
                                    usedAccessNodes.Add(node);
                                    return true;
                                }
                                // Cheap first pass: straight local connectors on open land between the main grid
                                // and the existing road component (no A* grid rebuild per pair).
                                int straightTried = 0;
                                foreach (var pr in connPairs)
                                {
                                    if (++straightTried > 400) break;
                                    if (!ConnectorClear(pr.NodePos, pr.Point)) continue;
                                    if (!AddConnector(new List<float2> { pr.NodePos, pr.Point }, pr.NodePos, pr.Node, pr.Point, pr.Edge)) continue;
                                    connected = true; connDist = pr.Dist;
                                    notes.Add($"gate ({g.Point.x:F0},{g.Point.y:F0}) access via existing road {connDist:F0} m");
                                    break;
                                }
                                if (!connected)
                                {
                                    var sourceNodes = new List<int>();
                                    foreach (int ni in mainNodes)
                                        if (ni >= 0 && ni < nodes.Count && !usedAccessNodes.Contains(ni)) sourceNodes.Add(ni);
                                    var targets = new List<(float2 Point, long Edge)>();
                                    foreach (var n in compEdges)
                                        for (int k = 0; k <= 4; k++)
                                        {
                                            float2 hp = NetPoint(n, k / 4f);
                                            if (site.WaterAt(hp) > settings.WaterDepth) continue;
                                            targets.Add((hp, n.Id));
                                        }
                                    var found = FindAccessRoute(site, settings, rect, localHalf, sourceNodes, nodes, targets,
                                        usedAccessNodes, cancel, out int srcNode, out float2 tgtPoint, out long tgtEdge, out string findNote);
                                    if (found != null && srcNode >= 0 && srcNode < nodes.Count
                                        && AddConnector(found, nodes[srcNode], srcNode, tgtPoint, tgtEdge))
                                    {
                                        connected = true;
                                        notes.Add($"gate ({g.Point.x:F0},{g.Point.y:F0}) access via existing road {math.distance(nodes[srcNode], tgtPoint):F0} m");
                                    }
                                    else if (!string.IsNullOrEmpty(findNote)) accessNote += $" ({findNote})";
                                }
                                if (connected) continue;
                                accessNote += $" (no clear connector; component {compEdges.Count} edges, {connPairs.Count} pairs)";
                            }
                        }
                    }
                    if (notes.Count < 6) notes.Add($"gate ({g.Point.x:F0},{g.Point.y:F0}) access: {accessNote} [existing {exRoads.Count} roads, main nodes {mainNodes.Count}]");
                }
                if (accessRoads > 0) notes.Add($"gate access roads {accessRoads}");
            }
            note = $"gates {gates.Count} (east {east.Count}, west {west.Count}), pairs {pairs}; {string.Join("; ", notes)}";
        }

        private static List<float2> OffsetPolyline(List<float2> pts, float offset)
        {
            var result = new List<float2>(pts.Count);
            for (int i = 0; i < pts.Count; i++)
            {
                float2 dir;
                if (i == 0) dir = math.normalizesafe(pts[1] - pts[0]);
                else if (i == pts.Count - 1) dir = math.normalizesafe(pts[i] - pts[i - 1]);
                else dir = math.normalizesafe(math.normalizesafe(pts[i] - pts[i - 1]) + math.normalizesafe(pts[i + 1] - pts[i]));
                if (math.lengthsq(dir) < 1e-6f) dir = new float2(0f, -1f);
                float2 normal = new float2(dir.y, -dir.x);
                result.Add(pts[i] + normal * offset);
            }
            return result;
        }

        /// <summary>
        /// (V9) Highway route that crosses existing grid roads only where an underpass profile fits:
        /// fine 8-neighbour A* (settings.TunnelRouteCell) whose every step is checked against the feasible crossing
        /// windows of the grid edges it crosses, then a safe greedy simplification (no shortcut may leave a window).
        /// </summary>
        private static List<float2> RouteHighwaySafe(CitySite site, CityLayoutSettings settings, CityRect rect, float2 from, float2 to,
            List<BaseEdge> bases, int gridN, float2 gridMin, float2 gridStep, CancellationToken cancel, out string note)
        {
            note = "";
            var swRoute = System.Diagnostics.Stopwatch.StartNew();
            long tRaster, tAstar, tSimplify;
            float pad = 80f;
            float2 lo = rect.Min - new float2(pad), hi = rect.Max + new float2(pad);
            float cell = math.max(6f, settings.TunnelRouteCell);
            int nx = math.max(2, (int)math.ceil((hi.x - lo.x) / cell));
            int nz = math.max(2, (int)math.ceil((hi.y - lo.y) / cell));
            if ((long)nx * nz > 6000000) { note = $"grid too large ({nx}x{nz})"; return null; }
            float half = settings.WidthOf(CityRoadClass.Highway) * 0.5f + settings.Clearance;
            float sampleR = math.max(cell * 0.5f, half);
            bool[] pass = new bool[nx * nz];
            float[] cost = new float[nx * nz];
            int passCount = 0;
            for (int z = 0; z < nz; z++)
                for (int x = 0; x < nx; x++)
                {
                    float2 c = lo + new float2((x + 0.5f) * cell, (z + 0.5f) * cell);
                    bool ok = true;
                    for (int k = 0; k < 5 && ok; k++)
                    {
                        float2 p = c;
                        if (k == 1) p.x -= sampleR; else if (k == 2) p.x += sampleR; else if (k == 3) p.y -= sampleR; else if (k == 4) p.y += sampleR;
                        p = math.clamp(p, rect.Min, rect.Max);
                        if (site.WaterAt(p) > settings.WaterDepth) { ok = false; break; }
                    }
                    float cst = 1f;
                    if (ok)
                    {
                        passCount++;
                        cst += 16f * math.max(0f, site.SlopeAt(c) - settings.MaxGrade);
                        // (V13) Prefer the highway through the city: detours along the map border / outside the build
                        // grid cost more, so routes enter the grid and run across it (ramps can then join mid-city
                        // arterial / collector roads instead of only the border).
                        float2 gridMax = gridMin + gridN * gridStep;
                        if (c.x < gridMin.x - 40f || c.x > gridMax.x + 40f || c.y < gridMin.y - 40f || c.y > gridMax.y + 40f) cst += 2.5f;
                        if (site.Occupied(c, half) && math.distance(c, from) > 160f && math.distance(c, to) > 160f)
                            cst += settings.Highway.OccupiedPenalty * 60f;
                        // stay clear of the grid roads while not crossing them: a cell within the highway width of a
                        // grid line costs more (crossings are allowed, but must happen in a feasible window)
                        float2 rel = c - gridMin;
                        float fx = rel.x / math.max(1e-3f, gridStep.x), fz = rel.y / math.max(1e-3f, gridStep.y);
                        if (fx > -0.2f && fx < gridN + 0.2f && fz > -0.2f && fz < gridN + 0.2f)
                        {
                            float dx = math.abs(fx - math.floor(fx + 0.5f)) * gridStep.x;
                            float dz = math.abs(fz - math.floor(fz + 0.5f)) * gridStep.y;
                            if (math.min(dx, dz) < half + cell) cst += 1.5f;
                        }
                    }
                    pass[z * nx + x] = ok;
                    cost[z * nx + x] = cst;
                }
            tRaster = swRoute.ElapsedMilliseconds;

            // (V12) every grid edge can be crossed: the underpass solver fits a run of collinear grid edges
            // (up to TunnelExtendMax per side) under the highway, so the route only has to stay clear of the
            // grid nodes (where two perpendicular edges meet and the offset carriageways would cross different
            // lines) and of water / occupied ground.
            bool CrossOk(float2 a, float2 b)
            {
                float dx = b.x - a.x, dz = b.y - a.y;
                float len = math.sqrt(dx * dx + dz * dz);
                if (len < 1e-4f) return true;
                float nodeR = half + settings.HighwayOffset + 6f;
                float2 mn = math.min(a, b) - new float2(nodeR, nodeR), mx = math.max(a, b) + new float2(nodeR, nodeR);
                int ni0 = math.max(0, (int)math.floor((mn.x - gridMin.x) / gridStep.x));
                int ni1 = math.min(gridN, (int)math.floor((mx.x - gridMin.x) / gridStep.x));
                int nj0 = math.max(0, (int)math.floor((mn.y - gridMin.y) / gridStep.y));
                int nj1 = math.min(gridN, (int)math.floor((mx.y - gridMin.y) / gridStep.y));
                float l2 = dx * dx + dz * dz;
                for (int j = nj0; j <= nj1; j++)
                    for (int i = ni0; i <= ni1; i++)
                    {
                        float2 nd = gridMin + new float2(i * gridStep.x, j * gridStep.y);
                        float tt = math.saturate(((nd.x - a.x) * dx + (nd.y - a.y) * dz) / l2);
                        float px = a.x + dx * tt - nd.x, pz = a.y + dz * tt - nd.y;
                        if (px * px + pz * pz < nodeR * nodeR) return false;
                    }
                return true;
            }

            int CellOf(float2 p, out float2 cc)
            {
                int x = math.clamp((int)math.floor((p.x - lo.x) / cell), 0, nx - 1);
                int z = math.clamp((int)math.floor((p.y - lo.y) / cell), 0, nz - 1);
                cc = lo + new float2((x + 0.5f) * cell, (z + 0.5f) * cell);
                return z * nx + x;
            }
            int start = CellOf(from, out _), goal = CellOf(to, out _);
            start = NearestPassable(pass, nx, nz, start, 24);
            goal = NearestPassable(pass, nx, nz, goal, 24);
            if (start < 0 || goal < 0) { note = $"no dry cell near the {(start < 0 ? "east" : "west")} gate (passable {passCount}/{nx * nz})"; return null; }

            var g = new float[nx * nz];
            var parent = new int[nx * nz];
            var closed = new bool[nx * nz];
            for (int i = 0; i < g.Length; i++) { g[i] = float.MaxValue; parent[i] = -1; }
            var heap = new MinHeap();
            int gx = goal % nx, gz = goal / nx;
            float Heur(int id)
            {
                int x = id % nx, z = id / nx;
                int dx = math.abs(x - gx), dz = math.abs(z - gz);
                return math.max(dx, dz) + 0.41421356f * math.min(dx, dz);
            }
            g[start] = 0f;
            heap.Push(start, Heur(start));
            var dxs = new[] { 1, -1, 0, 0, 1, 1, -1, -1 };
            var dzs = new[] { 0, 0, 1, -1, 1, -1, 1, -1 };
            int expanded = 0, visited = 0;
            bool found = false;
            while (heap.Count > 0)
            {
                int cur = heap.Pop();
                if (closed[cur]) continue;
                closed[cur] = true;
                visited++;
                if (cur == goal) { found = true; break; }
                if ((++expanded & 255) == 0) cancel.ThrowIfCancellationRequested();
                int cx = cur % nx, cz = cur / nx;
                float2 a = lo + new float2((cx + 0.5f) * cell, (cz + 0.5f) * cell);
                for (int d = 0; d < 8; d++)
                {
                    int x = cx + dxs[d], z = cz + dzs[d];
                    if (x < 0 || z < 0 || x >= nx || z >= nz) continue;
                    int nid = z * nx + x;
                    if (closed[nid] || !pass[nid]) continue;
                    bool diag = dxs[d] != 0 && dzs[d] != 0;
                    if (diag && (!pass[cz * nx + x] || !pass[z * nx + cx])) continue;
                    float2 b = lo + new float2((x + 0.5f) * cell, (z + 0.5f) * cell);
                    if (!CrossOk(a, b)) continue;
                    float step = diag ? 1.41421356f : 1f;
                    float ng = g[cur] + step * cost[nid];
                    if (ng < g[nid])
                    {
                        g[nid] = ng; parent[nid] = cur;
                        heap.Push(nid, ng + Heur(nid));
                    }
                }
            }
            tAstar = swRoute.ElapsedMilliseconds;
            if (!found) { note = $"no crossing-safe path ({nx}x{nz} cells {cell:F0} m, passable {passCount}/{nx * nz}, visited {visited})"; return null; }

            var pathCells = new List<float2>();
            for (int id = goal; id >= 0; id = parent[id])
                pathCells.Add(lo + new float2((id % nx + 0.5f) * cell, (id / nx + 0.5f) * cell));
            pathCells.Reverse();
            var raw = new List<float2>(pathCells.Count + 2) { from };
            raw.AddRange(pathCells);
            raw.Add(to);

            bool SegmentClose(int i0, int i1, float tol)
            {
                float2 a = raw[i0], d = raw[i1] - a;
                float l2 = math.lengthsq(d);
                if (l2 < 1e-6f) return false;
                for (int m = i0 + 1; m < i1; m++)
                {
                    float t = math.saturate(math.dot(raw[m] - a, d) / l2);
                    if (math.lengthsq(raw[m] - (a + d * t)) > tol * tol) return false;
                }
                return true;
            }
            bool SegmentDry(float2 a, float2 b)
            {
                float len = math.distance(a, b);
                int steps = math.max(1, (int)(len / math.max(8f, cell * 0.5f)));
                float2 dir = len > 1e-3f ? (b - a) / len : new float2(1f, 0f);
                float2 perp = new float2(-dir.y, dir.x);
                for (int s = 0; s <= steps; s++)
                {
                    float2 p = math.lerp(a, b, s / (float)steps);
                    if (site.WaterAt(math.clamp(p, rect.Min, rect.Max)) > settings.WaterDepth) return false;
                    if (s > 0 && s < steps)
                    {
                        if (site.WaterAt(math.clamp(p + perp * half, rect.Min, rect.Max)) > settings.WaterDepth) return false;
                        if (site.WaterAt(math.clamp(p - perp * half, rect.Min, rect.Max)) > settings.WaterDepth) return false;
                    }
                }
                return true;
            }
            var simplified = new List<float2> { raw[0] };
            int anchor = 0;
            while (anchor < raw.Count - 1)
            {
                int best = anchor + 1;
                for (int k = raw.Count - 1; k > anchor + 1; k--)
                {
                    if (math.distance(raw[k], raw[anchor]) < 1f) continue;
                    if (!SegmentClose(anchor, k, 24f)) continue;
                    if (!CrossOk(raw[anchor], raw[k])) continue;
                    if (!SegmentDry(raw[anchor], raw[k])) continue;
                    best = k; break;
                }
                simplified.Add(raw[best]);
                anchor = best;
            }
            tSimplify = swRoute.ElapsedMilliseconds;
            note = $"{nx}x{nz} cells {cell:F0} m (crossing-safe), passable {passCount}/{nx * nz}, path {pathCells.Count} cells, {simplified.Count} vertices [raster {tRaster} ms, astar {tAstar - tRaster} ms, simplify {tSimplify - tAstar} ms]";
            return simplified;
        }

        private static List<float2> RouteHighway(CitySite site, CityLayoutSettings settings, CityRect rect, float2 from, float2 to, CancellationToken cancel, out string note,
            int cellsOverride = 0, float halfOverride = -1f, bool hardAvoidExisting = false, float avoidClearance = 160f,
            float padOverride = -1f)
        {
            note = "";
            float pad = padOverride >= 0f ? padOverride : 80f;
            float2 lo = rect.Min - new float2(pad), hi = rect.Max + new float2(pad);
            int cells = cellsOverride > 0 ? math.clamp(cellsOverride, 16, 384) : math.clamp(settings.HighwayCells, 16, 384);
            float cell = math.cmax(hi - lo) / cells;
            int nx = math.max(2, (int)math.ceil((hi.x - lo.x) / cell));
            int nz = math.max(2, (int)math.ceil((hi.y - lo.y) / cell));
            float half = halfOverride > 0f ? halfOverride : settings.WidthOf(CityRoadClass.Highway) * 0.5f + settings.Clearance;

            bool[] pass = new bool[nx * nz];
            float[] cost = new float[nx * nz];
            int passCount = 0;
            for (int z = 0; z < nz; z++)
                for (int x = 0; x < nx; x++)
                {
                    float2 c = lo + new float2((x + 0.5f) * cell, (z + 0.5f) * cell);
                    bool ok = true;
                    float grade = 0f;
                    for (int k = 0; k < 5 && ok; k++)
                    {
                        float2 p = c + new float2((k == 1 ? -0.3f : k == 2 ? 0.3f : 0f) * cell, (k == 3 ? -0.3f : k == 4 ? 0.3f : 0f) * cell);
                        p = math.clamp(p, rect.Min, rect.Max);
                        if (site.WaterAt(p) > settings.WaterDepth) { ok = false; break; } // no bridges in V2: go around water
                        grade = math.max(grade, site.SlopeAt(p));                    // steep ground is crossed when needed, at a cost
                        if (hardAvoidExisting && site.Occupied(p, half)
                            && math.distance(p, from) > avoidClearance && math.distance(p, to) > avoidClearance) { ok = false; break; }
                    }
                    float cst = 1f;
                    if (ok)
                    {
                        passCount++;
                        cst += 16f * math.max(0f, grade - settings.MaxGrade);
                        // (V8) strongly prefer keeping highways clear of the existing world (rail tracks,
                        // power lines, roads, buildings), but stay able to cross a map-wide barrier when
                        // no other route exists (gate links / connectivity prune keep the city connected).
                        if (site.Occupied(c, half) && math.distance(c, from) > 160f && math.distance(c, to) > 160f)
                            cst += settings.Highway.OccupiedPenalty * 60f;
                    }
                    pass[z * nx + x] = ok;
                    cost[z * nx + x] = cst;
                }

            int CellOf(float2 p, out float2 center)
            {
                int x = math.clamp((int)math.floor((p.x - lo.x) / cell), 0, nx - 1);
                int z = math.clamp((int)math.floor((p.y - lo.y) / cell), 0, nz - 1);
                center = lo + new float2((x + 0.5f) * cell, (z + 0.5f) * cell);
                return z * nx + x;
            }
            int start = CellOf(from, out _), goal = CellOf(to, out _);
            start = NearestPassable(pass, nx, nz, start, 8);
            goal = NearestPassable(pass, nx, nz, goal, 8);
            if (start < 0 || goal < 0)
            {
                note = $"no water-free cell within 8 cells of the {(start < 0 ? "east" : "west")} gate (passable {passCount}/{nx * nz})";
                return null;
            }

            var g = new float[nx * nz];
            var parent = new int[nx * nz];
            var closed = new bool[nx * nz];
            for (int i = 0; i < g.Length; i++) { g[i] = float.MaxValue; parent[i] = -1; }
            var heap = new MinHeap();
            int gx = goal % nx, gz = goal / nx;
            float Heur(int id)
            {
                int x = id % nx, z = id / nx;
                int dx = math.abs(x - gx), dz = math.abs(z - gz);
                return math.max(dx, dz) + 0.41421356f * math.min(dx, dz);
            }
            g[start] = 0f;
            heap.Push(start, Heur(start));
            var dxs = new[] { 1, -1, 0, 0, 1, 1, -1, -1 };
            var dzs = new[] { 0, 0, 1, -1, 1, -1, 1, -1 };
            int expanded = 0, visited = 0;
            bool found = false;
            while (heap.Count > 0)
            {
                int cur = heap.Pop();
                if (closed[cur]) continue;
                closed[cur] = true;
                visited++;
                if (cur == goal) { found = true; break; }
                if ((++expanded & 255) == 0) cancel.ThrowIfCancellationRequested();
                int cx = cur % nx, cz = cur / nx;
                for (int d = 0; d < 8; d++)
                {
                    int x = cx + dxs[d], z = cz + dzs[d];
                    if (x < 0 || z < 0 || x >= nx || z >= nz) continue;
                    int nid = z * nx + x;
                    if (closed[nid] || !pass[nid]) continue;
                    bool diag = dxs[d] != 0 && dzs[d] != 0;
                    if (diag && (!pass[cz * nx + x] || !pass[z * nx + cx])) continue;
                    float step = diag ? 1.41421356f : 1f;
                    float ng = g[cur] + step * cost[nid];
                    if (ng < g[nid])
                    {
                        g[nid] = ng; parent[nid] = cur;
                        heap.Push(nid, ng + Heur(nid));
                    }
                }
            }
            if (!found)
            {
                note = $"no water-free path between the gates (passable {passCount}/{nx * nz}, visited {visited})";
                return null;
            }
            var pathCells = new List<float2>();
            for (int id = goal; id >= 0; id = parent[id])
                pathCells.Add(math.clamp(lo + new float2((id % nx + 0.5f) * cell, (id / nx + 0.5f) * cell), rect.Min, rect.Max));
            pathCells.Reverse();
            var raw = new List<float2>(pathCells.Count + 2) { from };
            raw.AddRange(pathCells);
            raw.Add(to);
            var simplified = Simplify(raw, math.max(8f, settings.Highway.SimplifyTolerance));
            simplified[0] = from;
            simplified[simplified.Count - 1] = to;
            note = $"{nx}x{nz} cells {cell:F0} m, passable {passCount}/{nx * nz}, path {pathCells.Count} cells";
            return simplified;
        }

        /// <summary>(V8) One multi-source A* from every main-grid node to any sampled point of the gate's
        /// existing road component on dry land, avoiding existing objects except near both ends. Used for
        /// gate access when a single pair attempt fails; searches all pairings in one grid instead of
        /// rebuilding the grid per pair.</summary>
        private static List<float2> FindAccessRoute(CitySite site, CityLayoutSettings settings, CityRect rect, float half,
            List<int> sourceNodes, List<float2> nodes, List<(float2 Point, long Edge)> targets, HashSet<int> usedNodes,
            CancellationToken cancel, out int srcNode, out float2 tgtPoint, out long tgtEdge, out string note)
        {
            srcNode = -1; tgtPoint = default; tgtEdge = -1; note = "";
            if (targets.Count == 0 || sourceNodes.Count == 0) { note = "no source/target"; return null; }
            float pad = 80f;
            float2 lo = rect.Min - new float2(pad), hi = rect.Max + new float2(pad);
            const int cells = 320;
            float cell = math.cmax(hi - lo) / cells;
            int nx = math.max(2, (int)math.ceil((hi.x - lo.x) / cell));
            int nz = math.max(2, (int)math.ceil((hi.y - lo.y) / cell));
            int n = nx * nz;
            float2 Center(int id) => lo + new float2((id % nx + 0.5f) * cell, (id / nx + 0.5f) * cell);
            int CellOf(float2 p) => math.clamp((int)math.floor((p.y - lo.y) / cell), 0, nz - 1) * nx
                                  + math.clamp((int)math.floor((p.x - lo.x) / cell), 0, nx - 1);
            bool[] nearEnd = new bool[n];
            float nearR = 45f + cell * 0.75f;
            void MarkNear(float2 p)
            {
                int cx = (int)math.floor((p.x - lo.x) / cell), cz = (int)math.floor((p.y - lo.y) / cell);
                int r = (int)math.ceil(nearR / cell);
                for (int z = math.max(0, cz - r); z <= math.min(nz - 1, cz + r); z++)
                    for (int x = math.max(0, cx - r); x <= math.min(nx - 1, cx + r); x++)
                    {
                        int id = z * nx + x;
                        if (math.distance(Center(id), p) <= nearR) nearEnd[id] = true;
                    }
            }
            foreach (var t in targets) MarkNear(t.Point);
            foreach (int ni in sourceNodes) if (ni >= 0 && ni < nodes.Count && !usedNodes.Contains(ni)) MarkNear(nodes[ni]);

            bool[] pass = new bool[n];
            float[] cost = new float[n];
            int passCount = 0;
            for (int z = 0; z < nz; z++)
                for (int x = 0; x < nx; x++)
                {
                    int id = z * nx + x;
                    float2 c = Center(id);
                    bool ok = true, occ = false;
                    float grade = 0f;
                    for (int k = 0; k < 5 && ok; k++)
                    {
                        float2 p = c + new float2((k == 1 ? -0.3f : k == 2 ? 0.3f : 0f) * cell, (k == 3 ? -0.3f : k == 4 ? 0.3f : 0f) * cell);
                        p = math.clamp(p, rect.Min, rect.Max);
                        if (site.WaterAt(p) > settings.WaterDepth) { ok = false; break; }
                        grade = math.max(grade, site.SlopeAt(p));
                        if (site.Occupied(p, half)) occ = true;
                    }
                    if (!ok || (occ && !nearEnd[id])) continue;
                    pass[id] = true;
                    passCount++;
                    cost[id] = 1f + 16f * math.max(0f, grade - settings.MaxGrade);
                }

            int[] goalTgt = new int[n];
            for (int i = 0; i < n; i++) goalTgt[i] = -1;
            var goalCells = new List<int>();
            for (int ti = 0; ti < targets.Count; ti++)
            {
                int id = CellOf(targets[ti].Point);
                if (!pass[id]) id = NearestPassable(pass, nx, nz, id, 2);
                if (id < 0) continue;
                if (goalTgt[id] < 0) { goalTgt[id] = ti; goalCells.Add(id); }
            }
            if (goalCells.Count == 0) { note = $"no passable gate component cell (passable {passCount}/{n})"; return null; }

            // BFS step distance to the goal set (admissible lower bound for the A* heuristic)
            int[] gd = new int[n];
            for (int i = 0; i < n; i++) gd[i] = -1;
            var bfs = new Queue<int>();
            foreach (int gc in goalCells) { gd[gc] = 0; bfs.Enqueue(gc); }
            int[] bdx = { 1, -1, 0, 0, 1, 1, -1, -1 };
            int[] bdz = { 0, 0, 1, -1, 1, -1, 1, -1 };
            while (bfs.Count > 0)
            {
                int id = bfs.Dequeue();
                int cx = id % nx, cz = id / nx, nd = gd[id] + 1;
                for (int d = 0; d < 8; d++)
                {
                    int x = cx + bdx[d], z = cz + bdz[d];
                    if (x < 0 || z < 0 || x >= nx || z >= nz) continue;
                    int nid = z * nx + x;
                    if (gd[nid] >= 0) continue;
                    gd[nid] = nd;
                    bfs.Enqueue(nid);
                }
            }
            float Heur(int id) => gd[id] >= 0 ? gd[id] * 1.0f : 0f;

            float[] g = new float[n];
            int[] parent = new int[n];
            int[] sourceOf = new int[n];
            bool[] closed = new bool[n];
            for (int i = 0; i < n; i++) { g[i] = float.MaxValue; parent[i] = -1; sourceOf[i] = -1; }
            var heap = new MinHeap();
            foreach (int ni in sourceNodes)
            {
                if (ni < 0 || ni >= nodes.Count || usedNodes.Contains(ni)) continue;
                int id = CellOf(nodes[ni]);
                id = NearestPassable(pass, nx, nz, id, 6);
                if (id < 0) continue;
                if (g[id] > 0f)
                {
                    g[id] = 0f; parent[id] = -1; sourceOf[id] = ni;
                    heap.Push(id, Heur(id));
                }
            }
            int expanded = 0;
            var pathCells = new List<float2>();
            while (heap.Count > 0)
            {
                int cur = heap.Pop();
                if (closed[cur]) continue;
                closed[cur] = true;
                if ((++expanded & 511) == 0) cancel.ThrowIfCancellationRequested();
                if (goalTgt[cur] >= 0)
                {
                    int ti = goalTgt[cur];
                    var tgt = targets[ti];
                    pathCells.Clear();
                    int startId = cur;
                    for (int id = cur; id >= 0; id = parent[id]) { pathCells.Add(Center(id)); startId = id; }
                    pathCells.Reverse();
                    int src = sourceOf[startId];
                    if (src < 0) { goalTgt[cur] = -1; continue; }
                    float2 srcPos = nodes[src];
                    var raw = new List<float2>(pathCells.Count + 2) { srcPos };
                    raw.AddRange(pathCells);
                    raw.Add(tgt.Point);
                    bool clear = true;
                    for (int i = 1; i < raw.Count && clear; i++)
                    {
                        float len = math.distance(raw[i - 1], raw[i]);
                        if (len < 0.01f) continue;
                        int steps = math.max(2, (int)math.ceil(len / 8f));
                        for (int s = 0; s <= steps; s++)
                        {
                            float2 p = math.lerp(raw[i - 1], raw[i], s / (float)steps);
                            if (math.distance(p, tgt.Point) < 30f || math.distance(p, srcPos) < 6f) continue;
                            if (site.WaterAt(p) > settings.WaterDepth || site.Occupied(p, half)) { clear = false; break; }
                        }
                    }
                    if (!clear) { goalTgt[cur] = -1; continue; }
                    srcNode = src; tgtPoint = tgt.Point; tgtEdge = tgt.Edge;
                    note = $"multi-source path {pathCells.Count} cells, passable {passCount}/{n}";
                    return raw;
                }
                int cx = cur % nx, cz = cur / nx;
                for (int d = 0; d < 8; d++)
                {
                    int x = cx + bdx[d], z = cz + bdz[d];
                    if (x < 0 || z < 0 || x >= nx || z >= nz) continue;
                    int nid = z * nx + x;
                    if (closed[nid] || !pass[nid]) continue;
                    bool diag = bdx[d] != 0 && bdz[d] != 0;
                    if (diag && (!pass[cz * nx + x] || !pass[z * nx + cx])) continue;
                    float step = diag ? 1.41421356f : 1f;
                    float ng = g[cur] + step * cost[nid];
                    if (ng < g[nid])
                    {
                        g[nid] = ng; parent[nid] = cur; sourceOf[nid] = sourceOf[cur];
                        heap.Push(nid, ng + Heur(nid));
                    }
                }
            }
            note = $"no dry path from any main node to the gate road component (passable {passCount}/{n})";
            return null;
        }

        private static int NearestPassable(bool[] pass, int nx, int nz, int id, int radius)
        {
            if (pass[id]) return id;
            int x0 = id % nx, z0 = id / nx;
            for (int r = 1; r <= radius; r++)
            {
                int best = -1; float bd = float.MaxValue;
                for (int dz = -r; dz <= r; dz++)
                    for (int dx = -r; dx <= r; dx++)
                    {
                        if (math.max(math.abs(dx), math.abs(dz)) != r) continue;
                        int x = x0 + dx, z = z0 + dz;
                        if (x < 0 || z < 0 || x >= nx || z >= nz) continue;
                        int nid = z * nx + x;
                        if (!pass[nid]) continue;
                        float d = dx * dx + dz * dz;
                        if (d < bd) { bd = d; best = nid; }
                    }
                if (best >= 0) return best;
            }
            return -1;
        }

        private static List<float2> Simplify(List<float2> pts, float tolerance)
        {
            if (pts == null || pts.Count <= 2) return pts != null ? new List<float2>(pts) : new List<float2>();
            var keep = new bool[pts.Count];
            keep[0] = keep[pts.Count - 1] = true;
            var stack = new Stack<(int, int)>();
            stack.Push((0, pts.Count - 1));
            while (stack.Count > 0)
            {
                var (a, b) = stack.Pop();
                float best = -1f; int bi = -1;
                for (int i = a + 1; i < b; i++)
                {
                    float d = PointSegmentDistance(pts[i], pts[a], pts[b]);
                    if (d > best) { best = d; bi = i; }
                }
                if (bi >= 0 && best > tolerance)
                {
                    keep[bi] = true;
                    stack.Push((a, bi));
                    stack.Push((bi, b));
                }
            }
            var result = new List<float2>();
            for (int i = 0; i < pts.Count; i++) if (keep[i]) result.Add(pts[i]);
            return result;
        }

        private static float PointSegmentDistance(float2 p, float2 a, float2 b)
        {
            float2 ab = b - a;
            float l2 = math.lengthsq(ab);
            float t = l2 > 1e-8f ? math.clamp(math.dot(p - a, ab) / l2, 0f, 1f) : 0f;
            return math.distance(p, a + ab * t);
        }

        private static bool SegmentIntersect(float2 p, float2 p2, float2 q, float2 q2, out float t, out float u)
        {
            t = u = 0f;
            float2 r = p2 - p, s = q2 - q;
            float denom = r.x * s.y - r.y * s.x;
            if (math.abs(denom) < 1e-7f) return false;
            float2 qp = q - p;
            t = (qp.x * s.y - qp.y * s.x) / denom;
            u = (qp.x * r.y - qp.y * r.x) / denom;
            return t >= 0f && t <= 1f && u >= 0f && u <= 1f;
        }

        private static bool SegmentIntersectsRect(float2 a, float2 b, float2 mn, float2 mx)
        {
            if (math.all(a >= mn) && math.all(a <= mx)) return true;
            if (math.all(b >= mn) && math.all(b <= mx)) return true;
            float2 c = new float2(mn.x, mn.y), d = new float2(mx.x, mn.y), e = new float2(mx.x, mx.y), f = new float2(mn.x, mx.y);
            return SegmentIntersect(a, b, c, d, out _, out _) || SegmentIntersect(a, b, d, e, out _, out _)
                || SegmentIntersect(a, b, e, f, out _, out _) || SegmentIntersect(a, b, f, c, out _, out _);
        }

        /// <summary>Min-heap keyed by an external f score (net48: no PriorityQueue).</summary>
        private sealed class MinHeap
        {
            private int[] _id = new int[256];
            private float[] _f = new float[256];
            public int Count;
            public void Push(int id, float f)
            {
                if (Count == _id.Length) { Array.Resize(ref _id, Count * 2); Array.Resize(ref _f, Count * 2); }
                int i = Count++;
                _id[i] = id; _f[i] = f;
                while (i > 0)
                {
                    int p = (i - 1) >> 1;
                    if (_f[p] <= _f[i]) break;
                    Swap(p, i); i = p;
                }
            }
            public int Pop()
            {
                int top = _id[0];
                Count--;
                if (Count > 0)
                {
                    _id[0] = _id[Count]; _f[0] = _f[Count];
                    int i = 0;
                    while (true)
                    {
                        int l = i * 2 + 1, r = l + 1, s = i;
                        if (l < Count && _f[l] < _f[s]) s = l;
                        if (r < Count && _f[r] < _f[s]) s = r;
                        if (s == i) break;
                        Swap(s, i); i = s;
                    }
                }
                return top;
            }
            private void Swap(int a, int b) { int ti = _id[a]; _id[a] = _id[b]; _id[b] = ti; float tf = _f[a]; _f[a] = _f[b]; _f[b] = tf; }
        }

        private static long NodeBucketKey(float2 p, float2 origin, float bucket) =>
            ((long)(int)math.floor((p.x - origin.x) / bucket) << 32) | (uint)(int)math.floor((p.y - origin.y) / bucket);

        /// <summary>Nearest point on a cubic Bézier (XZ) to <paramref name="p"/>: sample the curve, project onto each
        /// sampled chord (same approximation the game's attach search uses, finer).</summary>
        private static float2 NearestOnCubic(float3 a, float3 b, float3 c, float3 d, float2 p, out float distance, int samples = 24)
        {
            float best = float.MaxValue;
            float2 bestP = a.xz;
            float2 prev = a.xz;
            for (int k = 1; k <= samples; k++)
            {
                float t = k / (float)samples;
                float u = 1f - t;
                float2 cur = (u * u * u) * a.xz + (3f * u * u * t) * b.xz + (3f * u * t * t) * c.xz + (t * t * t) * d.xz;
                float2 ab = cur - prev;
                float l2 = math.lengthsq(ab);
                float tt = l2 > 1e-8f ? math.clamp(math.dot(p - prev, ab) / l2, 0f, 1f) : 0f;
                float2 hit = prev + ab * tt;
                float dist = math.distance(p, hit);
                if (dist < best) { best = dist; bestP = hit; }
                prev = cur;
            }
            distance = best;
            return bestP;
        }
    }
}
