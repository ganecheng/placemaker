// Placemaker — whole-city designer panel: Design → Preview → Build (GPL-3.0).
//
// Design: pick a city template (seven built-in city archetypes or saved custom ones), adjust
// land-use shares, service levels, utilities, road / city density, seed and border margin, then
// save the design as your own template. Preview: plan the whole map and read the skeleton's
// element counts. Build: add the planned elements in order while watching total / built / remaining.
import React, { useState } from "react";
import classNames from "classnames";
import { CityState, DesignState, ElementsPatch, PlanService, PlanUtility, PlanWarning, TemplateInfo } from "../contract";
import { act, useCity } from "../lib/bindings";
import { ErrorBoundary } from "../lib/errorBoundary";
import { TFunc, useT } from "../lib/l10n";
import s from "./citypanel.module.scss";

type NumKey = keyof ElementsPatch & string;

interface LandDef {
    id: NumKey;
    label: (t: TFunc) => string;
    color: string;
}

const LAND: LandDef[] = [
    { id: "residentialLow", color: "#8cd97a", label: (t) => t("Placemaker.UI.Element.residentialLow", "Low-density housing") },
    { id: "residentialMedium", color: "#5fd477", label: (t) => t("Placemaker.UI.Element.residentialMedium", "Medium-density housing") },
    { id: "residentialHigh", color: "#35c46c", label: (t) => t("Placemaker.UI.Element.residentialHigh", "High-density housing") },
    { id: "commercial", color: "#6ba6ff", label: (t) => t("Placemaker.UI.Element.commercial", "Commercial") },
    { id: "office", color: "#b185ff", label: (t) => t("Placemaker.UI.Element.office", "Office") },
    { id: "industrial", color: "#f2c95a", label: (t) => t("Placemaker.UI.Element.industrial", "Industrial") },
    { id: "agriculture", color: "#c9e06f", label: (t) => t("Placemaker.UI.Element.agriculture", "Agriculture") },
    { id: "forestry", color: "#4aa35f", label: (t) => t("Placemaker.UI.Element.forestry", "Forestry") },
    { id: "ore", color: "#b89c87", label: (t) => t("Placemaker.UI.Element.ore", "Mining") },
    { id: "oil", color: "#977693", label: (t) => t("Placemaker.UI.Element.oil", "Oil") },
];

const SERVICES: LandDef[] = [
    { id: "education", color: "#7ed0ff", label: (t) => t("Placemaker.UI.Element.education", "Education") },
    { id: "healthcare", color: "#ff8f8f", label: (t) => t("Placemaker.UI.Element.healthcare", "Healthcare") },
    { id: "fire", color: "#ff7f5c", label: (t) => t("Placemaker.UI.Element.fire", "Fire & rescue") },
    { id: "police", color: "#7fa2ff", label: (t) => t("Placemaker.UI.Element.police", "Police") },
    { id: "garbage", color: "#c0a878", label: (t) => t("Placemaker.UI.Element.garbage", "Garbage") },
    { id: "deathcare", color: "#c9a7d8", label: (t) => t("Placemaker.UI.Element.deathcare", "Deathcare") },
    { id: "parks", color: "#7bdc8c", label: (t) => t("Placemaker.UI.Element.parks", "Parks & recreation") },
    { id: "transit", color: "#ffa94d", label: (t) => t("Placemaker.UI.Element.transit", "Public transport") },
    { id: "telecom", color: "#9be7ff", label: (t) => t("Placemaker.UI.Element.telecom", "Telecom") },
    { id: "landmarks", color: "#ff9ecb", label: (t) => t("Placemaker.UI.Element.landmarks", "Landmarks") },
    { id: "policies", color: "#c9d6a3", label: (t) => t("Placemaker.UI.Element.policies", "Policies") },
];

const UTILITIES: LandDef[] = [
    { id: "water", color: "#53b9e8", label: (t) => t("Placemaker.UI.Element.water", "Water & sewage") },
    { id: "power", color: "#ffd65c", label: (t) => t("Placemaker.UI.Element.power", "Electricity") },
];

const TRAIT_BADGE: Record<string, (t: TFunc) => string> = {
    tech: (t) => t("Placemaker.UI.Trait.tech", "Tech"),
    industry: (t) => t("Placemaker.UI.Trait.industry", "Industry"),
    tourism: (t) => t("Placemaker.UI.Trait.tourism", "Tourism"),
    agri: (t) => t("Placemaker.UI.Trait.agri", "Agriculture"),
    transit: (t) => t("Placemaker.UI.Trait.transit", "Transport"),
    water: (t) => t("Placemaker.UI.Trait.water", "Water"),
    port: (t) => t("Placemaker.UI.Trait.port", "Port"),
    custom: (t) => t("Placemaker.UI.Trait.custom", "Custom"),
};

const FACILITY_LABELS: Record<string, [string, string]> = {
    FireHouse02: ["Placemaker.UI.Facility.FireHouse02", "Fire house"],
    FireHouse01: ["Placemaker.UI.Facility.FireHouse01", "Fire hall"],
    FireStation01: ["Placemaker.UI.Facility.FireStation01", "Fire station"],
    PoliceStation02: ["Placemaker.UI.Facility.PoliceStation02", "Police station"],
    PoliceStation01: ["Placemaker.UI.Facility.PoliceStation01", "Police district"],
    PoliceHeadquarters01: ["Placemaker.UI.Facility.PoliceHeadquarters01", "Police headquarters"],
    MedicalClinic02: ["Placemaker.UI.Facility.MedicalClinic02", "Clinic"],
    MedicalClinic01: ["Placemaker.UI.Facility.MedicalClinic01", "Medical centre"],
    Hospital01: ["Placemaker.UI.Facility.Hospital01", "Hospital"],
    ElementarySchool02: ["Placemaker.UI.Facility.ElementarySchool02", "Elementary school"],
    HighSchool02: ["Placemaker.UI.Facility.HighSchool02", "High school"],
    College01: ["Placemaker.UI.Facility.College01", "College"],
    Landfill01: ["Placemaker.UI.Facility.Landfill01", "Landfill"],
    RecyclingCenter01: ["Placemaker.UI.Facility.RecyclingCenter01", "Recycling centre"],
    IncinerationPlant01: ["Placemaker.UI.Facility.IncinerationPlant01", "Incineration plant"],
    Crematorium01: ["Placemaker.UI.Facility.Crematorium01", "Crematorium"],
    Cemetery02: ["Placemaker.UI.Facility.Cemetery02", "Cemetery"],
    Cemetery01: ["Placemaker.UI.Facility.Cemetery01", "Large cemetery"],
    BasketballCourt01: ["Placemaker.UI.Facility.BasketballCourt01", "Basketball court"],
    BicyclePark01: ["Placemaker.UI.Facility.BicyclePark01", "Bicycle park"],
    BotanicalGarden01: ["Placemaker.UI.Facility.BotanicalGarden01", "Botanical garden"],
    CityPark02: ["Placemaker.UI.Facility.CityPark02", "Small plaza"],
    SunkenPlaza01: ["Placemaker.UI.Facility.SunkenPlaza01", "Business plaza"],
    GroundwaterPumpingStation01: ["Placemaker.UI.Facility.GroundwaterPumpingStation01", "Groundwater pumping station"],
    WaterPumpingStation01: ["Placemaker.UI.Facility.WaterPumpingStation01", "Water pumping station"],
    DesalinationPlant01: ["Placemaker.UI.Facility.DesalinationPlant01", "Desalination plant"],
    SewageOutlet01: ["Placemaker.UI.Facility.SewageOutlet01", "Sewage outlet"],
    WastewaterTreatmentPlant01: ["Placemaker.UI.Facility.WastewaterTreatmentPlant01", "Wastewater treatment plant"],
    SmallCoalPowerPlant01: ["Placemaker.UI.Facility.SmallCoalPowerPlant01", "Coal power plant"],
    University01: ["Placemaker.UI.Facility.University01", "University"],
    CityPark07: ["Placemaker.UI.Facility.CityPark07", "Multipurpose park"],
    CityPark11: ["Placemaker.UI.Facility.CityPark11", "Winding park"],
    BusStation01: ["Placemaker.UI.Facility.BusStation01", "Bus terminal"],
    BusStation02: ["Placemaker.UI.Facility.BusStation02", "Bus station"],
    BusStation03: ["Placemaker.UI.Facility.BusStation03", "Bus interchange"],
    SubwayStation01: ["Placemaker.UI.Facility.SubwayStation01", "Subway stop"],
    SubwayStation02: ["Placemaker.UI.Facility.SubwayStation02", "Subway station"],
    TrainStation01: ["Placemaker.UI.Facility.TrainStation01", "Train station"],
    TrainStation03: ["Placemaker.UI.Facility.TrainStation03", "Rail halt"],
    Harbor01: ["Placemaker.UI.Facility.Harbor01", "Harbour"],
    Airport01: ["Placemaker.UI.Facility.Airport01", "Airport"],
    TelecomTower01: ["Placemaker.UI.Facility.TelecomTower01", "Telecom tower"],
    ObservationTower01: ["Placemaker.UI.Facility.ObservationTower01", "Observation tower"],
    NotreDame: ["Placemaker.UI.Facility.NotreDame", "Cathedral"],
    XianBellTower: ["Placemaker.UI.Facility.XianBellTower", "Bell tower"],
};

const POLICY_LABELS: Record<string, [string, string]> = {
    "PreRelease Programs": ["Placemaker.UI.Policy.PreReleasePrograms", "Pre-release programmes"],
    "Urban Cycling Initiative": ["Placemaker.UI.Policy.UrbanCyclingInitiative", "Urban cycling initiative"],
    "Energy Consumption Awareness": ["Placemaker.UI.Policy.EnergyConsumptionAwareness", "Energy awareness"],
    "Recycling": ["Placemaker.UI.Policy.Recycling", "Recycling"],
    "Advanced Pollution Management": ["Placemaker.UI.Policy.AdvancedPollutionManagement", "Advanced pollution management"],
    "City Promotion": ["Placemaker.UI.Policy.CityPromotion", "City promotion"],
    "High-Speed Highways": ["Placemaker.UI.Policy.HighSpeedHighways", "High-speed highways"],
    "Paid Outside Services": ["Placemaker.UI.Policy.PaidOutsideServices", "Paid outside services"],
};

function policyLabel(t: TFunc, name: string): string {
    const entry = POLICY_LABELS[name];
    return entry ? t(entry[0], entry[1]) : name;
}

function facilityLabel(t: TFunc, prefab: string): string {
    const entry = FACILITY_LABELS[prefab];
    return entry ? t(entry[0], entry[1]) : prefab;
}

const STAGES: Record<string, { label: (t: TFunc) => string; short: (t: TFunc) => string }> = {
    roads: { label: (t) => t("Placemaker.UI.StageEl.roads", "Roads"), short: (t) => t("Placemaker.UI.Unit.roads", "road items") },
    water: { label: (t) => t("Placemaker.UI.StageEl.water", "Water supply"), short: (t) => t("Placemaker.UI.Unit.buildings", "buildings") },
    sewage: { label: (t) => t("Placemaker.UI.StageEl.sewage", "Sewage"), short: (t) => t("Placemaker.UI.Unit.buildings", "buildings") },
    power: { label: (t) => t("Placemaker.UI.StageEl.power", "Electricity"), short: (t) => t("Placemaker.UI.Unit.buildings", "buildings") },
    zoning: { label: (t) => t("Placemaker.UI.StageEl.zoning", "Zoning"), short: (t) => t("Placemaker.UI.Unit.zoning", "zone cells") },
    education: { label: (t) => t("Placemaker.UI.StageEl.education", "Education"), short: (t) => t("Placemaker.UI.Unit.buildings", "buildings") },
    healthcare: { label: (t) => t("Placemaker.UI.StageEl.healthcare", "Healthcare"), short: (t) => t("Placemaker.UI.Unit.buildings", "buildings") },
    fire: { label: (t) => t("Placemaker.UI.StageEl.fire", "Fire & rescue"), short: (t) => t("Placemaker.UI.Unit.buildings", "buildings") },
    police: { label: (t) => t("Placemaker.UI.StageEl.police", "Police"), short: (t) => t("Placemaker.UI.Unit.buildings", "buildings") },
    garbage: { label: (t) => t("Placemaker.UI.StageEl.garbage", "Garbage"), short: (t) => t("Placemaker.UI.Unit.buildings", "buildings") },
    deathcare: { label: (t) => t("Placemaker.UI.StageEl.deathcare", "Deathcare"), short: (t) => t("Placemaker.UI.Unit.buildings", "buildings") },
    parks: { label: (t) => t("Placemaker.UI.StageEl.parks", "Parks & recreation"), short: (t) => t("Placemaker.UI.Unit.buildings", "buildings") },
    transit: { label: (t) => t("Placemaker.UI.StageEl.transit", "Public transport"), short: (t) => t("Placemaker.UI.Unit.buildings", "buildings") },
    telecom: { label: (t) => t("Placemaker.UI.StageEl.telecom", "Telecom"), short: (t) => t("Placemaker.UI.Unit.buildings", "buildings") },
    landmarks: { label: (t) => t("Placemaker.UI.StageEl.landmarks", "Landmarks"), short: (t) => t("Placemaker.UI.Unit.buildings", "buildings") },
};

const SERVICE_LEVELS: ((t: TFunc) => string)[] = [
    (t) => t("Placemaker.UI.Level.Service0", "Not planned"),
    (t) => t("Placemaker.UI.Level.Service1", "Basic"),
    (t) => t("Placemaker.UI.Level.Service2", "Standard"),
    (t) => t("Placemaker.UI.Level.Service3", "Premium"),
];

const UTILITY_LEVELS: ((t: TFunc) => string)[] = [
    (t) => t("Placemaker.UI.Level.Utility0", "Lean"),
    (t) => t("Placemaker.UI.Level.Utility1", "Standard"),
    (t) => t("Placemaker.UI.Level.Utility2", "Ample"),
];

const ROAD_LEVELS: ((t: TFunc) => string)[] = [
    (t) => t("Placemaker.UI.Level.Roads0", "Sparse"),
    (t) => t("Placemaker.UI.Level.Roads1", "Standard"),
    (t) => t("Placemaker.UI.Level.Roads2", "Dense"),
];

const DENSITY_LEVELS: ((t: TFunc) => string)[] = [
    (t) => t("Placemaker.UI.Level.Density0", "Low"),
    (t) => t("Placemaker.UI.Level.Density1", "Balanced"),
    (t) => t("Placemaker.UI.Level.Density2", "High"),
];

const TERRAFORM_LEVELS: ((t: TFunc) => string)[] = [
    (t) => t("Placemaker.UI.Level.Terraform0", "Off"),
    (t) => t("Placemaker.UI.Level.Terraform1", "On"),
];

const STAGE_STATUS: Record<string, (t: TFunc) => string> = {
    pending: (t) => t("Placemaker.UI.Status.pending", "Waiting"),
    running: (t) => t("Placemaker.UI.Status.running", "Building"),
    done: (t) => t("Placemaker.UI.Status.done", "Done"),
    failed: (t) => t("Placemaker.UI.Status.failed", "Failed"),
    skipped: (t) => t("Placemaker.UI.Status.skipped", "Skipped"),
    cancelled: (t) => t("Placemaker.UI.Status.cancelled", "Cancelled"),
};

const elementLabel = (t: TFunc, id: string): string => {
    const all = LAND.concat(SERVICES);
    const hit = all.find((x) => x.id === id);
    if (hit) return hit.label(t);
    if (id === "water") return t("Placemaker.UI.Element.water", "Water & sewage");
    if (id === "power") return t("Placemaker.UI.Element.power", "Electricity");
    return id;
};

const fmtInt = (n: number): string => {
    const v = Math.round(n || 0);
    return String(v).replace(/\B(?=(\d{3})+(?!\d))/g, ",");
};
const fmtKm = (n: number): string => (Math.round((n || 0) * 10) / 10).toFixed(1);
const fmtOne = (n: number): string => (Math.round((n || 0) * 10) / 10).toFixed(1);
const fmtCap = (n: number): string => {
    const v = Math.max(0, n || 0);
    if (v >= 1000000) return (v / 1000000).toFixed(1) + "M";
    if (v >= 1000) return (v / 1000).toFixed(v >= 10000 ? 0 : 1) + "k";
    return String(Math.round(v));
};
const fmtSeconds = (sec: number): string => {
    const v = Math.max(0, sec || 0);
    if (v < 60) return fmtOne(v) + " s";
    const m = Math.floor(v / 60);
    const r = Math.round(v - m * 60);
    return m + " m " + r + " s";
};
const pct = (v: number) => Math.round(Math.max(0, Math.min(1, v || 0)) * 100) + "%";
const pctFloor = (v: number) => Math.floor(Math.max(0, Math.min(1, v || 0)) * 100 + 1e-9) + "%";

// ───────────────────────── controls ─────────────────────────

const Slider = ({
    value, min, max, step, onChange, testId, color,
}: { value: number; min: number; max: number; step: number; onChange: (v: number) => void; testId: string; color?: string }) => {
    const f = Math.max(0, Math.min(1, (value - min) / Math.max(1, max - min)));
    const pick = (e: React.MouseEvent<HTMLDivElement>) => {
        const r = e.currentTarget.getBoundingClientRect();
        if (r.width <= 0) return;
        const raw = min + ((e.clientX - r.left) / r.width) * (max - min);
        const v = Math.max(min, Math.min(max, Math.round(raw / step) * step));
        if (v !== value) onChange(v);
    };
    return (
        <div className={s.slider} data-testid={testId} onMouseDown={pick}>
            <div className={s.sliderTrack}>
                <div className={s.sliderFill} style={{ width: pct(f), backgroundColor: color || "var(--accentColorNormal)" }} />
            </div>
            <div className={s.sliderThumb} style={{ left: pct(f), borderColor: color || "var(--accentColorNormal)" }} />
        </div>
    );
};

const Stepper = ({
    value, min, max, step, onChange, testId, wide,
}: { value: number; min: number; max: number; step: number; onChange: (v: number) => void; testId: string; wide?: boolean }) => {
    const set = (v: number) => onChange(Math.max(min, Math.min(max, v)));
    return (
        <div className={classNames(s.stepper, { [s.stepperWide]: wide })}>
            <button type="button" className={s.incBtn} data-testid={testId + "-minus"} onClick={() => set(value - step)}>-</button>
            <div className={s.stepValue} data-testid={testId + "-value"}>{wide ? value : fmtInt(value)}</div>
            <button type="button" className={s.incBtn} data-testid={testId + "-plus"} onClick={() => set(value + step)}>+</button>
        </div>
    );
};

const Segmented = ({
    value, labels, onChange, testId,
}: { value: number; labels: ((t: TFunc) => string)[]; onChange: (v: number) => void; testId: string }) => {
    const { t } = useT();
    return (
        <div className={s.segmented} data-testid={testId}>
            {labels.map((lab, i) => {
                const base = testId.startsWith("util-") || testId === "roads-select" || testId === "density-select" ? 1 : 0;
                const v = i + base;
                const on = v === value;
                return (
                    <button
                        key={v}
                        type="button"
                        className={classNames(s.segBtn, { [s.segOn]: on })}
                        data-testid={`${testId}-${v}`}
                        aria-pressed={on ? "true" : "false"}
                        onClick={() => onChange(v)}
                    >
                        {lab(t)}
                    </button>
                );
            })}
        </div>
    );
};

const LevelBar = ({ value, max = 3, color }: { value: number; max?: number; color?: string }) => (
    <div className={s.levelBar}>
        {Array.from({ length: max }).map((_, i) => (
            <div key={i} className={s.levelDot} style={{ backgroundColor: i < value ? color || "var(--accentColorNormal)" : "rgba(255,255,255,0.12)" }} />
        ))}
    </div>
);

// ───────────────────────── design step ─────────────────────────

const TemplateCard = ({
    tpl, active, t, onDelete,
}: { tpl: TemplateInfo; active: boolean; t: TFunc; onDelete: (() => void) | null }) => {
    const name = t(tpl.nameKey || "", tpl.name);
    const desc = t(tpl.descKey || "", tpl.desc);
    const badge = (TRAIT_BADGE[tpl.trait] ?? TRAIT_BADGE.custom)(t);
    return (
        <div className={classNames(s.tplCard, { [s.tplActive]: active })}>
            <button
                type="button"
                className={s.tplMain}
                data-testid={`city-template-${tpl.id}`}
                data-active={active ? "true" : "false"}
                onClick={() => act.selectTemplate(tpl.id)}
            >
                <div className={s.tplHead}>
                    <div className={s.tplBadge} data-trait={tpl.trait}>{badge}</div>
                    {!tpl.builtin ? (
                        <div className={s.tplSaved}>{t("Placemaker.UI.Template.Saved", "Saved")}</div>
                    ) : null}
                </div>
                <div className={s.tplName}>{name}</div>
                <div className={s.tplDesc}>{desc}</div>
            </button>
            {onDelete ? (
                <button type="button" className={s.tplDelete} title={t("Placemaker.UI.Template.Delete", "Delete template")} onClick={onDelete}>
                    {t("Placemaker.UI.Template.DeleteShort", "×")}
                </button>
            ) : null}
        </div>
    );
};

const DesignStep = ({ state, t }: { state: CityState; t: TFunc }) => {
    const d = state.design;
    const [saveName, setSaveName] = useState("");
    const set = (id: NumKey, v: number) => act.setDesign({ [id]: v } as ElementsPatch);
    const landSum = Math.max(1, LAND.reduce((sum, x) => sum + Math.max(0, Number(d[x.id] as number) || 0), 0));
    const builtIn = state.templates.filter((x) => x.builtin);
    const custom = state.templates.filter((x) => !x.builtin);
    const designName = t(d.nameKey || "", d.name);
    const doSave = () => {
        const name = saveName.trim();
        if (!name) return;
        act.saveTemplate(name);
        setSaveName("");
    };
    return (
        <div className={s.body}>
            <section className={s.section}>
                <div className={s.sectionHead}>
                    <div className={s.sectionTitle}>{t("Placemaker.UI.Design.Templates", "City templates")}</div>
                    <div className={s.sectionNote}>{t("Placemaker.UI.Design.TemplatesNote", "Each template balances the game elements around one kind of city.")}</div>
                </div>
                <div className={s.tplList}>
                    {builtIn.map((tpl) => (
                        <TemplateCard key={tpl.id} tpl={tpl} t={t} active={d.templateId === tpl.id} onDelete={null} />
                    ))}
                    {custom.map((tpl) => (
                        <TemplateCard
                            key={tpl.id}
                            tpl={tpl}
                            t={t}
                            active={d.templateId === tpl.id}
                            onDelete={d.templateId === tpl.id ? null : () => act.deleteTemplate(tpl.id)}
                        />
                    ))}
                </div>
                <div className={s.saveRow}>
                    <input
                        className={s.textInput}
                        data-testid="city-template-name"
                        type="text"
                        value={saveName}
                        maxLength={40}
                        placeholder={t("Placemaker.UI.Design.SavePlaceholder", "Name for my template")}
                        onChange={(e) => setSaveName(e.target.value)}
                        onKeyDown={(e) => {
                            if (e.key === "Enter") doSave();
                        }}
                    />
                    <button type="button" className={s.btn} data-testid="city-save-template" disabled={!saveName.trim()} onClick={doSave}>
                        {t("Placemaker.UI.Design.Save", "Save as my template")}
                    </button>
                </div>
            </section>

            <div className={s.currentBar} data-testid="city-current-design">
                <div className={s.currentTitle}>{t("Placemaker.UI.Design.Current", "Current design")}: {designName}</div>
                {d.modified ? (
                    <div className={s.modified}>{t("Placemaker.UI.Design.Modified", "Modified — save it as your own template to keep it")}</div>
                ) : (
                    <div className={s.savedTag}>{t("Placemaker.UI.Design.Unmodified", "Template settings")}</div>
                )}
            </div>

            <section className={s.section}>
                <div className={s.sectionHead}>
                    <div className={s.sectionTitle}>{t("Placemaker.UI.Design.Land", "Land use")}</div>
                    <div className={s.sectionNote}>{t("Placemaker.UI.Design.LandNote", "Relative shares of the zoned blocks: the planner places each use where it fits the city.")}</div>
                </div>
                {LAND.map((el) => {
                    const w = Math.max(0, Number(d[el.id] as number) || 0);
                    return (
                        <div key={el.id} className={s.elRow} data-testid={`el-${el.id}`}>
                            <div className={s.elTop}>
                                <div className={s.elSwatch} style={{ backgroundColor: el.color }} />
                                <div className={s.elName}>
                                    {el.label(t)}
                                    <span className={s.elShare}>{Math.round((w / landSum) * 100)}%</span>
                                </div>
                                <Stepper value={w} min={0} max={40} step={1} testId={`step-${el.id}`} onChange={(v) => set(el.id, v)} />
                            </div>
                            <div className={s.elSlider}>
                                <Slider value={w} min={0} max={40} step={1} color={el.color} testId={`slider-${el.id}`} onChange={(v) => set(el.id, v)} />
                            </div>
                        </div>
                    );
                })}
            </section>

            <section className={s.section}>
                <div className={s.sectionHead}>
                    <div className={s.sectionTitle}>{t("Placemaker.UI.Design.Services", "City services")}</div>
                    <div className={s.sectionNote}>{t("Placemaker.UI.Design.ServicesNote", "How much of each public service the city plans; higher levels use larger, more advanced facilities (clinics to hospitals, landfill to recycling and incineration, schools to college) and cover more demand.")}</div>
                </div>
                {SERVICES.map((el) => {
                    const v = Number(d[el.id] as number) || 0;
                    return (
                        <div key={el.id} className={s.svcRow} data-testid={`svc-${el.id}`}>
                            <div className={s.elTop}>
                                <div className={s.elSwatch} style={{ backgroundColor: el.color }} />
                                <div className={s.elName}>{el.label(t)}</div>
                                <LevelBar value={v} max={3} color={el.color} />
                            </div>
                            <div className={s.svcSeg}>
                                <Segmented value={v} labels={SERVICE_LEVELS} testId={`svc-select-${el.id}`} onChange={(nv) => set(el.id, nv)} />
                            </div>
                        </div>
                    );
                })}
            </section>

            <section className={s.section}>
                <div className={s.sectionHead}>
                    <div className={s.sectionTitle}>{t("Placemaker.UI.Design.Utilities", "Water, sewage & electricity")}</div>
                    <div className={s.sectionNote}>{t("Placemaker.UI.Design.UtilitiesNote", "Capacity reserved over demand: lean, standard (+25 %) or ample (+50 %); ample water uses desalination and wastewater treatment plants where a shoreline fits, with standard pumps as fallback.")}</div>
                </div>
                {UTILITIES.map((el) => {
                    const v = Number(d[el.id] as number) || 2;
                    return (
                        <div key={el.id} className={s.svcRow} data-testid={`util-${el.id}`}>
                            <div className={s.elTop}>
                                <div className={s.elSwatch} style={{ backgroundColor: el.color }} />
                                <div className={s.elName}>{el.label(t)}</div>
                                <LevelBar value={v} max={3} color={el.color} />
                            </div>
                            <div className={s.svcSeg}>
                                <Segmented value={v} labels={UTILITY_LEVELS} testId={`util-${el.id}-select`} onChange={(nv) => set(el.id, nv)} />
                            </div>
                        </div>
                    );
                })}
            </section>

            <section className={s.section}>
                <div className={s.sectionHead}>
                    <div className={s.sectionTitle}>{t("Placemaker.UI.Design.Form", "Roads, density & map")}</div>
                </div>
                <div className={s.optRow}>
                    <div className={s.elName}>{t("Placemaker.UI.Design.Roads", "Road density")}</div>
                    <div className={s.optControl}>
                        <Segmented value={d.roads} labels={ROAD_LEVELS} testId="roads-select" onChange={(v) => set("roads", v)} />
                    </div>
                </div>
                <div className={s.optRow}>
                    <div className={s.elName}>{t("Placemaker.UI.Design.Density", "City density")}</div>
                    <div className={s.optControl}>
                        <Segmented value={d.density} labels={DENSITY_LEVELS} testId="density-select" onChange={(v) => set("density", v)} />
                    </div>
                </div>
                <div className={s.optRow}>
                    <div className={s.elName}>{t("Placemaker.UI.Design.Seed", "Layout seed")}</div>
                    <div className={s.optControl}>
                        <Stepper value={d.seed} min={0} max={999999} step={1} testId="step-seed" wide onChange={(v) => set("seed", v)} />
                    </div>
                </div>
                <div className={s.optRow}>
                    <div className={s.elName}>{t("Placemaker.UI.Design.Margin", "Border margin (m)")}</div>
                    <div className={s.optControl}>
                        <Stepper value={d.edgeMarginM} min={0} max={2000} step={100} testId="step-margin" wide onChange={(v) => set("edgeMarginM", v)} />
                    </div>
                </div>
                <div className={s.optRow}>
                    <div className={s.elName}>{t("Placemaker.UI.Design.Terraform", "Flatten facility lots")}</div>
                    <div className={s.optControl}>
                        <Segmented value={d.terraform} labels={TERRAFORM_LEVELS} testId="terraform-select" onChange={(v) => set("terraform", v)} />
                    </div>
                </div>
            </section>

            <div className={s.footNote}>
                {t("Placemaker.UI.Design.StepNote", "Next: Preview plans the whole map and shows the skeleton and every element's count. Nothing is built yet.")}
            </div>
        </div>
    );
};

// ───────────────────────── preview step ─────────────────────────

const WarningList = ({ warnings, t }: { warnings: PlanWarning[]; t: TFunc }) => {
    if (!warnings.length) return null;
    return (
        <div className={s.warnBox} data-testid="plan-warnings">
            <div className={s.warnTitle}>{t("Placemaker.UI.Preview.Warnings", "Check before building")}</div>
            {warnings.map((w, i) => {
                let line: string;
                switch (w.id) {
                    case "water":
                        line = t("Placemaker.UI.Warn.water", "Water capacity is short by {0}.", [fmtInt(w.value || 0)]);
                        break;
                    case "sewage":
                        line = t("Placemaker.UI.Warn.sewage", "Sewage capacity is short by {0}.", [fmtInt(w.value || 0)]);
                        break;
                    case "power":
                        line = t("Placemaker.UI.Warn.power", "Electricity capacity is short by {0}.", [fmtInt(w.value || 0)]);
                        break;
                    case "service":
                        line = t("Placemaker.UI.Warn.service", "{0}: {1} planning unit(s) not covered.", [elementLabel(t, w.element || ""), fmtInt(w.value || 0)]);
                        break;
                    case "tunnels":
                        line = t("Placemaker.UI.Warn.tunnels", "{0} underpass(es) could not be routed.", [fmtInt(w.value || 0)]);
                        break;
                    case "overlaps":
                        line = t("Placemaker.UI.Warn.overlaps", "{0} planned piece(s) overlap existing objects.", [fmtInt(w.value || 0)]);
                        break;
                    case "disconnected":
                        line = t("Placemaker.UI.Warn.disconnected", "{0} map road gate(s) are not connected.", [fmtInt(w.value || 0)]);
                        break;
                    default:
                        line = w.id;
                        break;
                }
                return (
                    <div key={w.id + i} className={s.warnLine}>
                        <div className={s.warnDot} />
                        <div className={s.warnText}>{line}</div>
                    </div>
                );
            })}
        </div>
    );
};

const UtilityRow = ({ t, id, u, color }: { t: TFunc; id: string; u: PlanUtility; color: string }) => {
    let label: string;
    switch (id) {
        case "water":
            label = t("Placemaker.UI.Util.water", "Water supply");
            break;
        case "sewage":
            label = t("Placemaker.UI.Util.sewage", "Sewage");
            break;
        default:
            label = t("Placemaker.UI.Util.power", "Electricity");
            break;
    }
    return (
        <div className={s.countRow} data-testid={`plan-util-${id}`}>
            <div className={s.countTop}>
                <div className={s.elSwatch} style={{ backgroundColor: color }} />
                <div className={s.countName}>{label}</div>
                <div className={s.countVal}>{fmtInt(u.count)}</div>
            </div>
            <div className={classNames(s.countSub, { [s.badText]: u.missing > 0 })}>
                {t("Placemaker.UI.Preview.CapDemand", "capacity {0} / demand {1}", [fmtCap(u.capacity), fmtCap(u.demand)])}
                {u.missing > 0 ? " · " + t("Placemaker.UI.Preview.Missing", "short by {0}", [fmtInt(u.missing)]) : ""}
            </div>
        </div>
    );
};

const ServiceRow = ({ t, svc }: { t: TFunc; svc: PlanService }) => {
    const isPolicies = svc.id === "policies";
    return (
        <div className={s.svcBlock}>
            <div className={s.countRow} data-testid={`plan-svc-${svc.id}`}>
                <div className={s.countTop}>
                    <div className={classNames(s.elSwatch, { [s.swatchMuted]: svc.count === 0 })} />
                    <div className={s.countName}>{elementLabel(t, svc.id)}</div>
                    <div className={s.countVal}>{svc.level === 0 ? t("Placemaker.UI.Preview.Off", "off") : fmtInt(svc.count)}</div>
                </div>
                <div className={classNames(s.countSub, { [s.badText]: svc.level > 0 && (svc.unmet > 0 || !svc.inRange) })}>
                    {svc.level === 0
                        ? t("Placemaker.UI.Preview.NotPlanned", "not planned")
                        : isPolicies
                          ? t("Placemaker.UI.Preview.PolicyNote", "Enabled automatically when the build starts")
                          : t("Placemaker.UI.Preview.CapDemand", "capacity {0} / demand {1}", [fmtCap(svc.capacity), fmtCap(svc.demand)]) +
                            (svc.unmet > 0 || !svc.inRange ? " · " + t("Placemaker.UI.Preview.Unmet", "{0} not covered", [fmtInt(Math.max(1, svc.unmet))]) : "")}
                </div>
            </div>
            {svc.level > 0 && svc.parts && svc.parts.length > 0 ? (
                <div className={s.partList} data-testid={`plan-svc-parts-${svc.id}`}>
                    {svc.parts.map((p, i) => (
                        <span
                            key={p.prefab + ":" + p.role + ":" + i}
                            className={classNames(s.partItem, { [s.partBad]: p.unmet > 0 })}
                            title={isPolicies
                                ? policyLabel(t, p.prefab)
                                : t("Placemaker.UI.Preview.PartTip", "capacity {0} · range {1} m", [fmtCap(p.capacity), fmtInt(p.range)])}
                        >
                            {isPolicies ? policyLabel(t, p.prefab) : facilityLabel(t, p.prefab) + " ×" + fmtInt(p.count)}
                            {p.unmet > 0 ? " (" + t("Placemaker.UI.Preview.PartShort", "short {0}", [fmtInt(p.unmet)]) + ")" : ""}
                        </span>
                    ))}
                </div>
            ) : null}
        </div>
    );
};

const PreviewStep = ({ state, t }: { state: CityState; t: TFunc }) => {
    if (state.planning) {
        const progress = pct(state.planning.progress);
        return (
            <div className={s.body}>
                <div className={s.planningBox} data-testid="city-planning">
                    <div className={s.spinner} />
                    <div className={s.planTitle}>{t("Placemaker.UI.Preview.Planning", "Planning the whole city…")}</div>
                    <div className={s.planPct}>{progress}</div>
                    <div className={s.planBar}>
                        <div className={s.planBarFill} style={{ width: progress }} />
                    </div>
                    <div className={s.planSub}>
                        {t("Placemaker.UI.Preview.PlanningTime", "{0} elapsed", [fmtSeconds(state.planning.elapsedSeconds)])}
                    </div>
                </div>
                <div className={s.footNote}>{t("Placemaker.UI.Preview.PlanningNote", "Reading the map, then planning roads, land use, utilities and services. The game is not paused and nothing is built yet.")}</div>
            </div>
        );
    }
    if (!state.plan) {
        const err = state.error;
        return (
            <div className={s.body}>
                <div className={s.errorBox} data-testid="city-plan-error">
                    <div className={s.errorTitle}>{t("Placemaker.UI.Preview.Failed", "The preview could not be planned")}</div>
                    <div className={s.errorText}>{err ? t(err.key, undefined, err.args) : t("Placemaker.City.Error.PlanFailed", "Planning the city failed: {0}", [""])}</div>
                </div>
                <div className={s.rowButtons}>
                    <button type="button" className={s.btn} data-testid="city-to-design" onClick={act.toDesign}>
                        {t("Placemaker.UI.BackToDesign", "Back to design")}
                    </button>
                    <button type="button" className={s.btnAccent} data-testid="city-preview" onClick={act.preview}>
                        {t("Placemaker.UI.Preview.Retry", "Try again")}
                    </button>
                </div>
            </div>
        );
    }
    const plan = state.plan;
    const sm = plan.summary;
    return (
        <div className={s.body}>
            <div className={s.heroRow}>
                <div className={s.heroCard}>
                    <div className={s.heroNum}>{fmtKm(sm.roadKm)} km</div>
                    <div className={s.heroLabel}>{t("Placemaker.UI.Preview.Roads", "Roads")}</div>
                </div>
                <div className={s.heroCard}>
                    <div className={s.heroNum}>{fmtInt(sm.zoneCells)}</div>
                    <div className={s.heroLabel}>{t("Placemaker.UI.Preview.ZoneCells", "Zone cells")}</div>
                </div>
                <div className={s.heroCard}>
                    <div className={s.heroNum}>{fmtInt(sm.blocks)}</div>
                    <div className={s.heroLabel}>{t("Placemaker.UI.Preview.Blocks", "Blocks")}</div>
                </div>
            </div>
            <div className={s.skeletonNote} data-testid="plan-skeleton-note">
                {t("Placemaker.UI.Preview.SkeletonNote", "Skeleton on the map: blocks tinted by land use, roads by class (violet dashed = underpass), facility lots with height columns, red blocks/rings = undeveloped or uncovered. Use the mouse wheel to see the whole map.")}
            </div>
            <div className={s.rowButtons}>
                <button
                    type="button"
                    className={classNames(s.btn, { [s.btnAccent]: state.overlayHeat })}
                    data-testid="city-heat"
                    aria-pressed={state.overlayHeat ? "true" : "false"}
                    onClick={act.toggleHeat}
                >
                    {state.overlayHeat
                        ? t("Placemaker.UI.Preview.HeatBack", "Show land use")
                        : t("Placemaker.UI.Preview.Heat", "Show coverage heat map")}
                </button>
            </div>

            <WarningList warnings={plan.warnings || []} t={t} />

            <section className={s.section}>
                <div className={s.sectionHead}>
                    <div className={s.sectionTitle}>{t("Placemaker.UI.Preview.LandTitle", "Land use planned")}</div>
                    <div className={s.sectionNote}>{t("Placemaker.UI.Preview.LandNote", "Zone cells (8 m) the planner will paint for each element; share is of all planned cells.")}</div>
                </div>
                {LAND.map((el) => {
                    const row = plan.land.find((l) => l.id === el.id);
                    const cells = row ? row.cells : 0;
                    const share = row ? row.share : 0;
                    const weight = row ? row.weight : 0;
                    return (
                        <div key={el.id} className={s.countRow} data-testid={`plan-land-${el.id}`}>
                            <div className={s.countTop}>
                                <div className={classNames(s.elSwatch, { [s.swatchMuted]: cells === 0 })} style={{ backgroundColor: el.color }} />
                                <div className={s.countName}>{el.label(t)}</div>
                                <div className={s.countVal}>{fmtInt(cells)}</div>
                            </div>
                            <div className={s.countSub}>
                                {t("Placemaker.UI.Preview.LandRow", "{0}% of cells · weight {1}", [fmtOne(share * 100), fmtInt(weight)])}
                            </div>
                        </div>
                    );
                })}
            </section>

            <section className={s.section}>
                <div className={s.sectionHead}>
                    <div className={s.sectionTitle}>{t("Placemaker.UI.Preview.RoadTitle", "Roads & map")}</div>
                </div>
                <div className={s.kvGrid}>
                    <div className={s.kv}><div className={s.kvLabel}>{t("Placemaker.UI.Preview.Highway", "Highway")}</div><div className={s.kvVal}>{fmtKm(sm.highwayKm)} km</div></div>
                    <div className={s.kv}><div className={s.kvLabel}>{t("Placemaker.UI.Preview.Arterial", "Arterial")}</div><div className={s.kvVal}>{fmtKm(sm.arterialKm)} km</div></div>
                    <div className={s.kv}><div className={s.kvLabel}>{t("Placemaker.UI.Preview.Collector", "Collector")}</div><div className={s.kvVal}>{fmtKm(sm.collectorKm)} km</div></div>
                    <div className={s.kv}><div className={s.kvLabel}>{t("Placemaker.UI.Preview.Local", "Local")}</div><div className={s.kvVal}>{fmtKm(sm.localKm)} km</div></div>
                </div>
                <div className={s.miniRows}>
                    <div className={s.miniRow}>
                        <div className={s.miniLabel}>{t("Placemaker.UI.Preview.Residents", "Planned residents")}</div>
                        <div className={s.miniVal}>{fmtInt(sm.residents)}</div>
                    </div>
                    <div className={s.miniRow}>
                        <div className={s.miniLabel}>{t("Placemaker.UI.Preview.Jobs", "Planned jobs")}</div>
                        <div className={s.miniVal}>{fmtInt(sm.jobs)}</div>
                    </div>
                    {sm.demandFromSim ? (
                        <div className={s.miniRow} data-testid="plan-demand">
                            <div className={s.miniLabel}>{t("Placemaker.UI.Preview.Demand", "Simulation demand (housing / shops / industry / office)")}</div>
                            <div className={s.miniVal}>{fmtInt(sm.demandRes)} / {fmtInt(sm.demandCom)} / {fmtInt(sm.demandInd)} / {fmtInt(sm.demandOff)}</div>
                        </div>
                    ) : null}
                    <div className={s.miniRow}>
                        <div className={s.miniLabel}>{t("Placemaker.UI.Preview.Components", "Separate street districts")}</div>
                        <div className={s.miniVal}>{fmtInt(sm.components)}</div>
                    </div>
                    <div className={s.miniRow}>
                        <div className={s.miniLabel}>{t("Placemaker.UI.Preview.Margin", "Edge margin")}</div>
                        <div className={s.miniVal}>{fmtInt(sm.marginM)} m</div>
                    </div>
                    {sm.undevelopedBlocks > 0 ? (
                        <div className={s.miniRow} data-testid="plan-undeveloped">
                            <div className={s.miniLabel}>{t("Placemaker.UI.Preview.Undeveloped", "Undeveloped blocks (no water source or isolated)")}</div>
                            <div className={classNames(s.miniVal, s.badText)}>{fmtInt(sm.undevelopedBlocks)}</div>
                        </div>
                    ) : null}
                    <div className={s.miniRow}>
                        <div className={s.miniLabel}>{t("Placemaker.UI.Preview.Gates", "Map gates connected")}</div>
                        <div className={classNames(s.miniVal, { [s.badText]: !sm.connected && sm.gates > 0 })}>{fmtInt(sm.gatesAttached)} / {fmtInt(sm.gates)}</div>
                    </div>
                    <div className={s.miniRow}>
                        <div className={s.miniLabel}>{t("Placemaker.UI.Preview.ServiceRegions", "Utility regions")}</div>
                        <div className={s.miniVal}>{fmtInt(sm.serviceRegions)}</div>
                    </div>
                    <div className={s.miniRow}>
                        <div className={s.miniLabel}>{t("Placemaker.UI.Preview.Underpass", "Underpasses (highway, rail, roads, rivers)")}</div>
                        <div className={classNames(s.miniVal, { [s.badText]: sm.tunnelUnmet > 0 })}>{fmtInt(sm.tunnels)} {t("Placemaker.UI.Preview.Pieces", "pcs")} · {fmtInt(sm.tunnelLengthM)} m{sm.tunnelsExtended > 0 ? " · +" + fmtInt(sm.tunnelsExtended) : ""}{sm.tunnelSkipped > 0 ? " · " + t("Placemaker.UI.Preview.SkippedCrossings", "{0} skipped", [fmtInt(sm.tunnelSkipped)]) : ""}{sm.tunnelUnmet > 0 ? " · " + t("Placemaker.UI.Preview.Missing2", "{0} failed", [fmtInt(sm.tunnelUnmet)]) : ""}</div>
                    </div>
                    {sm.ramps > 0 ? (
                        <div className={s.miniRow} data-testid="plan-ramps">
                            <div className={s.miniLabel}>{t("Placemaker.UI.Preview.Ramps", "Highway access ramps")}</div>
                            <div className={s.miniVal}>{fmtInt(sm.ramps)}</div>
                        </div>
                    ) : null}
                    <div className={s.miniRow}>
                        <div className={s.miniLabel}>{t("Placemaker.UI.Preview.Skipped", "Cells left out")}</div>
                        <div className={s.miniVal}>{fmtInt(sm.skippedCells)} {t("Placemaker.UI.Preview.CellsShort", "cells")}</div>
                    </div>
                    <div className={s.miniRow}>
                        <div className={s.miniLabel}>{t("Placemaker.UI.Preview.SkippedBreakdown", "of which: water / steep / obstacle")}</div>
                        <div className={s.miniVal}>{fmtInt(sm.skippedWater)} / {fmtInt(sm.skippedSteep)} / {fmtInt(sm.skippedObstacle)}</div>
                    </div>
                    <div className={s.miniRow} data-testid="plan-validation">
                        <div className={s.miniLabel}>{t("Placemaker.UI.Preview.Validation", "Planning checks (overlaps / invalid)")}</div>
                        <div className={classNames(s.miniVal, { [s.badText]: sm.validationOverlaps > 0 || sm.validationInvalid > 0 })}>{fmtInt(sm.validationOverlaps)} / {fmtInt(sm.validationInvalid)}</div>
                    </div>
                    <div className={s.miniRow}>
                        <div className={s.miniLabel}>{t("Placemaker.UI.Preview.PlanTime", "Planning time")}</div>
                        <div className={s.miniVal}>{fmtSeconds(plan.seconds)}</div>
                    </div>
                </div>
            </section>

            <section className={s.section}>
                <div className={s.sectionHead}>
                    <div className={s.sectionTitle}>{t("Placemaker.UI.Preview.UtilityTitle", "Water, sewage & electricity")}</div>
                </div>
                <UtilityRow t={t} id="water" u={plan.utilities.water} color="#53b9e8" />
                <UtilityRow t={t} id="sewage" u={plan.utilities.sewage} color="#b08255" />
                <UtilityRow t={t} id="power" u={plan.utilities.power} color="#ffd65c" />
            </section>

            <section className={s.section}>
                <div className={s.sectionHead}>
                    <div className={s.sectionTitle}>{t("Placemaker.UI.Preview.ServiceTitle", "City services")}</div>
                    <div className={s.sectionNote}>{t("Placemaker.UI.Preview.ServiceNote", "Facilities the build will add and the planning demand they cover.")}</div>
                </div>
                {plan.services.map((svc) => (
                    <ServiceRow key={svc.id} t={t} svc={svc} />
                ))}
            </section>

            <div className={s.footNote}>
                {t("Placemaker.UI.Preview.BuildNote", "Build enables sandbox (everything unlocked, unlimited money), pauses the game and adds every element in order.")}
            </div>
        </div>
    );
};

// ───────────────────────── build step ─────────────────────────

const BuildStep = ({ state, t }: { state: CityState; t: TFunc }) => {
    const b = state.build;
    if (!b) {
        return (
            <div className={s.body}>
                <div className={s.footNote}>{t("Placemaker.UI.Build.None", "Plan a preview first, then start the build from the Preview step.")}</div>
                <div className={s.rowButtons}>
                    <button type="button" className={s.btn} data-testid="city-to-design" onClick={act.toDesign}>
                        {t("Placemaker.UI.BackToDesign", "Back to design")}
                    </button>
                    <button type="button" className={s.btnAccent} data-testid="city-preview" onClick={act.preview}>
                        {t("Placemaker.UI.Preview.Go", "Generate preview")}
                    </button>
                </div>
            </div>
        );
    }
    const active = !b.outcome;
    const total = Math.max(1, b.total);
    const wBuilt = (b.done / total) * 100;
    const wFailed = (b.failed / total) * 100;
    const wSkipped = (b.skipped / total) * 100;
    let title: string;
    let sub: string;
    if (active) {
        title = t("Placemaker.UI.Build.Running", "Building the city…");
        const cur = STAGES[b.currentId];
        sub = cur ? t("Placemaker.UI.Build.Current", "Now: {0}", [cur.label(t)]) : t("Placemaker.UI.Build.Starting", "Getting ready…");
    } else if (b.outcome === "done") {
        title = t("Placemaker.UI.Build.Done", "City built");
        sub = b.failed > 0
            ? t("Placemaker.UI.Build.DoneWithFailures", "Finished, but {0} item(s) failed and {1} were skipped.", [fmtInt(b.failed), fmtInt(b.skipped)])
            : b.skipped > 0
              ? t("Placemaker.UI.Build.DoneWithSkips", "Finished; {0} planned item(s) were left out by the game.", [fmtInt(b.skipped)])
              : t("Placemaker.UI.Build.DoneClean", "Every planned element was built.");
    } else if (b.outcome === "cancelled") {
        title = t("Placemaker.UI.Build.Cancelled", "Build cancelled");
        sub = t("Placemaker.UI.Build.CancelledNote", "What was already built stays in the city.");
    } else {
        title = t("Placemaker.UI.Build.Failed", "Build stopped");
        sub = b.message ? t(b.message.key, undefined, b.message.args) : t("Placemaker.City.Error.Internal", "The city job stopped after an internal error (see Placemaker.log).");
    }
    const cur = STAGES[b.currentId];
    return (
        <div className={s.body}>
            <div className={classNames(s.buildHead, { [s.buildDone]: b.outcome === "done", [s.buildFail]: b.outcome === "failed" || b.failed > 0, [s.buildCancel]: b.outcome === "cancelled" })} data-testid="build-head" data-outcome={b.outcome || "running"}>
                <div className={s.buildTitleRow}>
                    {active ? <div className={s.spinnerSmall} /> : null}
                    <div className={s.buildTitle}>
                        {title}
                        <span className={s.buildPercent} data-testid="city-percent">{pctFloor(b.percent)}</span>
                    </div>
                </div>
                <div className={s.buildSub}>{sub}</div>
                {active && cur ? (
                    <div className={s.buildNow}>
                        <div className={s.buildNowLabel}>{cur.label(t)}</div>
                        <div className={s.buildNowTrack}>
                            <div className={s.buildNowFill} style={{ width: pct(b.currentFraction) }} />
                        </div>
                    </div>
                ) : null}
            </div>

            <div className={s.buildBar} data-testid="city-progress">
                <div className={s.buildSegBuilt} style={{ width: wBuilt + "%" }} />
                <div className={s.buildSegFailed} style={{ width: wFailed + "%" }} />
                <div className={s.buildSegSkipped} style={{ width: wSkipped + "%" }} />
            </div>

            <div className={s.statsRow}>
                <div className={s.statCard} data-testid="city-total">
                    <div className={s.statNum}>{fmtInt(b.total)}</div>
                    <div className={s.statLabel}>{t("Placemaker.UI.Build.Total", "Total to build")}</div>
                </div>
                <div className={s.statCard} data-testid="city-done">
                    <div className={classNames(s.statNum, s.statOk)}>{fmtInt(b.done)}</div>
                    <div className={s.statLabel}>{t("Placemaker.UI.Build.Built", "Built")}</div>
                </div>
                <div className={s.statCard} data-testid="city-remaining">
                    <div className={classNames(s.statNum, { [s.statWarn]: b.remaining > 0 })}>{fmtInt(b.remaining)}</div>
                    <div className={s.statLabel}>{t("Placemaker.UI.Build.Remaining", "Remaining")}</div>
                </div>
                <div className={s.statCard} data-testid="city-failed">
                    <div className={classNames(s.statNum, { [s.statBad]: b.failed > 0 })}>{fmtInt(b.failed)}</div>
                    <div className={s.statLabel}>{t("Placemaker.UI.Build.FailedCount", "Failed")}</div>
                </div>
            </div>

            <div className={s.buildMeta}>
                <div className={s.buildMetaL}>{t("Placemaker.UI.Build.Elapsed", "Elapsed {0}", [fmtSeconds(b.elapsedSeconds)])}</div>
                <div className={s.buildMetaR}>
                    {active && b.etaSeconds != null
                        ? t("Placemaker.UI.Build.Eta", "About {0} left", [fmtSeconds(b.etaSeconds)])
                        : b.skipped > 0
                          ? t("Placemaker.UI.Build.SkippedCount", "{0} skipped", [fmtInt(b.skipped)])
                          : ""}
                </div>
            </div>

            <section className={s.section}>
                <div className={s.sectionHead}>
                    <div className={s.sectionTitle}>{t("Placemaker.UI.Build.Elements", "Elements built in order")}</div>
                    <div className={s.sectionNote}>{t("Placemaker.UI.Build.ElementsNote", "Each game element is added in sequence; the game stays paused while building.")}</div>
                </div>
                {b.stages.map((st) => {
                    const meta = STAGES[st.id];
                    const label = meta ? meta.label(t) : st.id;
                    const unit = meta ? meta.short(t) : "";
                    const notPlanned = st.planned === 0;
                    const processed = st.planned > 0 ? Math.min(1, (st.built + st.failed + st.skipped) / st.planned) : 1;
                    const statusLabel = notPlanned ? t("Placemaker.UI.Status.notPlanned", "Not planned") : (STAGE_STATUS[st.status] ?? STAGE_STATUS.pending)(t);
                    return (
                        <div key={st.id} className={classNames(s.stageRow, { [s.stageRunning]: st.status === "running", [s.stageSkipped]: notPlanned || st.status === "skipped" })} data-testid={`build-stage-${st.id}`} data-status={notPlanned ? "notPlanned" : st.status}>
                            <div className={s.stageTop}>
                                <span className={s.stageName}>{label}</span>
                                <span className={s.stageNums}>
                                    {notPlanned ? "—" : t("Placemaker.UI.Build.StageNums", "{0} / {1}", [fmtInt(st.built), fmtInt(st.planned)])}
                                    {" "}{notPlanned ? "" : unit}
                                </span>
                                <span className={s.stageStatus}>{statusLabel}</span>
                            </div>
                            <div className={s.stageTrack}>
                                <div className={s.stageFill} style={{ width: pct(processed) }} />
                                {st.failed > 0 ? <div className={s.stageFailFill} style={{ width: pct(st.failed / Math.max(1, st.planned)) }} /> : null}
                            </div>
                            {st.failed > 0 || st.skipped > 0 ? (
                                <div className={s.stageWarn}>
                                    {st.failed > 0 ? t("Placemaker.UI.Build.RowFailed", "{0} failed", [fmtInt(st.failed)]) : ""}
                                    {st.failed > 0 && st.skipped > 0 ? " · " : ""}
                                    {st.skipped > 0 ? t("Placemaker.UI.Build.RowSkipped", "{0} skipped", [fmtInt(st.skipped)]) : ""}
                                </div>
                            ) : null}
                        </div>
                    );
                })}
            </section>

            {b.outcome === "done" || b.outcome === "cancelled" ? (
                <div className={s.footNote}>
                    {t("Placemaker.UI.Build.DoneNote", "The build leaves ordinary game roads, zones, utility and service buildings in place — save, reload and keep playing as usual.")}
                </div>
            ) : null}
        </div>
    );
};

// ───────────────────────── shell ─────────────────────────

const StepButton = ({
    n, label, current, reachable, testId, onClick, hint,
}: { n: number; label: string; current: boolean; reachable: boolean; testId: string; onClick?: () => void; hint?: string }) => (
    <button
        type="button"
        className={classNames(s.stepBtn, { [s.stepCurrent]: current, [s.stepReach]: reachable && !current, [s.stepLocked]: !reachable && !current })}
        data-testid={testId}
        data-state={current ? "current" : reachable ? "reachable" : "locked"}
        aria-disabled={reachable ? "false" : "true"}
        title={hint}
        onClick={() => {
            if (reachable && onClick) onClick();
        }}
    >
        <div className={s.stepNum}>{n}</div>
        <div className={s.stepText}>{label}</div>
    </button>
);

const PanelInner = () => {
    const state = useCity();
    const { t } = useT();
    if (!state.view) return null;
    const stage = state.stage;
    const planReady = !!state.plan;
    const building = !!state.build && !state.build.outcome;
    const onStepDesign = () => {
        if (stage !== "design") act.toDesign();
    };
    const onStepPreview = () => {
        if (stage === "design") act.preview();
        else if (stage === "build" && !building) act.preview();
    };
    return (
        <div className={s.dock} data-testid="city-dock">
            <div className={s.panel} data-testid="city-panel">
                <div className={s.header} data-testid="panel-header">
                    <div className={s.logo}>
                        <div className={s.logoMark} />
                    </div>
                    <div className={s.headText}>
                        <div className={s.headTitle}>{t("Placemaker.UI.Panel.Title", "Placemaker — whole-city designer")}</div>
                        <div className={s.headSub}>{t("Placemaker.UI.Panel.Sub", "Design the city's game elements, preview the skeleton, then build it all")}</div>
                    </div>
                    <button type="button" className={s.closeBtn} data-testid="city-close" title={t("Placemaker.UI.Panel.Close", "Close panel (Ctrl+Shift+A)")} onClick={act.close}>
                        ×
                    </button>
                </div>

                <div className={s.steps} data-testid="city-steps">
                    <StepButton n={1} label={t("Placemaker.UI.Step.Design", "Design")} current={stage === "design"} reachable={stage !== "design" && !building} testId="city-step-design" onClick={onStepDesign} />
                    <div className={s.stepLine} />
                    <StepButton n={2} label={t("Placemaker.UI.Step.Preview", "Preview")} current={stage === "preview"} reachable={stage !== "preview"} testId="city-step-preview" onClick={onStepPreview} />
                    <div className={s.stepLine} />
                    <StepButton n={3} label={t("Placemaker.UI.Step.Build", "Build")} current={stage === "build"} reachable={false} testId="city-step-build" hint={planReady ? undefined : t("Placemaker.UI.Step.BuildHint", "Plan a preview first")} />
                </div>

                <ErrorBoundary name="city-body" fallback={<div className={s.body}><div className={s.errorBox}>
                    <div className={s.errorTitle}>{t("Placemaker.UI.Panel.Crashed", "This page hit an error.")}</div>
                    <div className={s.errorText}>{t("Placemaker.UI.Panel.CrashedNote", "Close and open the panel again; the details are in the log.")}</div>
                </div></div>}>
                    {stage === "design" ? <DesignStep state={state} t={t} /> : stage === "preview" ? <PreviewStep state={state} t={t} /> : <BuildStep state={state} t={t} />}
                </ErrorBoundary>

                <div className={s.footer}>
                    {stage === "design" ? (
                        <>
                            <div className={s.footerHint}>{t("Placemaker.UI.Footer.DesignHint", "Adjust the city elements, then plan a preview")}</div>
                            <button type="button" className={s.primary} data-testid="city-preview" onClick={act.preview}>
                                {t("Placemaker.UI.Footer.Preview", "Generate preview")}
                            </button>
                        </>
                    ) : stage === "preview" ? (
                        state.planning ? (
                            <>
                                <div className={s.footerHint}>{t("Placemaker.UI.Preview.Planning", "Planning the whole city…")}</div>
                                <button type="button" className={s.btn} data-testid="city-plan-cancel" onClick={act.cancelPlan}>
                                    {t("Placemaker.UI.Cancel", "Cancel")}
                                </button>
                            </>
                        ) : state.plan ? (
                            <>
                                <button type="button" className={s.btn} data-testid="city-to-design" onClick={act.toDesign}>
                                    {t("Placemaker.UI.BackToDesign", "Back to design")}
                                </button>
                                <button type="button" className={s.btn} data-testid="city-preview" onClick={act.preview}>
                                    {t("Placemaker.UI.Preview.Regenerate", "Re-plan")}
                                </button>
                                <div className={s.footerGrow} />
                                <button type="button" className={s.primary} data-testid="city-build" onClick={act.build}>
                                    {t("Placemaker.UI.Footer.Build", "Build this city")}
                                </button>
                            </>
                        ) : (
                            <>
                                <div className={s.footerGrow} />
                                <button type="button" className={s.btn} data-testid="city-to-design" onClick={act.toDesign}>
                                    {t("Placemaker.UI.BackToDesign", "Back to design")}
                                </button>
                                <button type="button" className={s.primary} data-testid="city-preview" onClick={act.preview}>
                                    {t("Placemaker.UI.Preview.Retry", "Try again")}
                                </button>
                            </>
                        )
                    ) : (
                        <>
                            {building ? (
                                <>
                                    <div className={s.footerHint}>{t("Placemaker.UI.Build.FooterHint", "The game is paused in sandbox while building")}</div>
                                    <div className={s.footerGrow} />
                                    <button type="button" className={s.btnDanger} data-testid="city-build-cancel" onClick={act.cancelBuild}>
                                        {t("Placemaker.UI.Build.Cancel", "Cancel build")}
                                    </button>
                                </>
                            ) : (
                                <>
                                    <button type="button" className={s.btn} data-testid="city-to-design" onClick={act.toDesign}>
                                        {t("Placemaker.UI.BackToDesign", "Back to design")}
                                    </button>
                                    <div className={s.footerGrow} />
                                    <button type="button" className={s.btnAccent} data-testid="city-preview" onClick={act.preview}>
                                        {t("Placemaker.UI.Build.Again", "Plan a new preview")}
                                    </button>
                                </>
                            )}
                        </>
                    )}
                </div>
            </div>
        </div>
    );
};

export const PlacemakerRoot = () => (
    <ErrorBoundary name="panel" fallback={null}>
        <PanelInner />
    </ErrorBoundary>
);

export const DesignSummaryForTest = (d: DesignState) => ({ ...d });
