// City mode (V1) panel — setup -> building progress -> summary (PROTOCOL 24, contract: CityState).
// Shown inside the Placemaker panel frame when the player opens the city page or a job is running.
import React from "react";
import classNames from "classnames";
import { CityBlockView, CityCategoryView, CityState } from "../contract";
import { act, useCatalog } from "../lib/bindings";
import { useT } from "../lib/l10n";
import { Btn } from "../components/common";
import s from "./city.module.scss";

/** Seconds -> "m:ss" (the panel's elapsed / ETA clock). */
function clock(seconds: number): string {
    const total = Math.max(0, Math.floor((seconds || 0) + 0.0001));
    const m = Math.floor(total / 60);
    const ss = total % 60;
    return `${m}:${ss < 10 ? "0" : ""}${ss}`;
}

export const CityStage = ({ city }: { city: CityState }) => {
    const { t, tl } = useT();
    const catalog = useCatalog();
    const plan = city.plan;
    const recipe = catalog.recipes.find((r) => r.id === plan.recipeId);
    const recipeName = recipe ? t(recipe.name, plan.recipeId === "roads" ? "Roads" : plan.recipeId) : t("Placemaker.Recipe.Roads", "Roads");
    const busy = city.stage === "preparing" || city.stage === "building";
    const done = city.stage === "done" || city.stage === "cancelled" || city.stage === "failed";

    const phaseLabel = (p: CityBlockView["phase"]): string => {
        switch (p) {
            case "planning":
                return t("Placemaker.UI.City.BlockPhase.planning", "Planning…");
            case "ready":
                return t("Placemaker.UI.City.BlockPhase.ready", "Ready");
            case "building":
                return t("Placemaker.UI.City.BlockPhase.building", "Building…");
            case "done":
                return t("Placemaker.UI.City.BlockPhase.done", "Built");
            case "failed":
                return t("Placemaker.UI.City.BlockPhase.failed", "Failed");
            case "cancelled":
                return t("Placemaker.UI.City.BlockPhase.cancelled", "Cancelled");
            default:
                return t("Placemaker.UI.City.BlockPhase.waiting", "Waiting");
        }
    };

    const catLabel = (id: string): string => {
        if (id === "roads") return t("Placemaker.UI.City.Category.roads", "Roads");
        return t("Placemaker.UI.City.Category." + id, id);
    };

    const countRow = (
        <div className={s.counts}>
            <div className={s.count}>
                <span className={s.countLabel}>{t("Placemaker.UI.City.Total", "Total")}</span>
                <span className={s.countValue} data-testid="city-total">{city.total}</span>
            </div>
            <div className={s.count}>
                <span className={s.countLabel}>{t("Placemaker.UI.City.Done", "Built")}</span>
                <span className={s.countValue} data-testid="city-done">{city.done}</span>
            </div>
            <div className={s.count}>
                <span className={s.countLabel}>{t("Placemaker.UI.City.Remaining", "Left")}</span>
                <span className={s.countValue} data-testid="city-remaining">{city.remaining}</span>
            </div>
            <div className={classNames(s.count, city.failed > 0 ? s.countBad : "")}>
                <span className={s.countLabel}>{t("Placemaker.UI.City.Failed", "Failed")}</span>
                <span className={s.countValue} data-testid="city-failed">{city.failed}</span>
            </div>
        </div>
    );

    const categoryRow = (c: CityCategoryView) => (
        <div className={s.row} key={c.id} data-testid={`city-cat-${c.id}`}>
            <span className={s.rowLabel}>{catLabel(c.id)}</span>
            <span className={s.rowValue}>
                {t("Placemaker.UI.City.CatCount", "{0} / {1} built", [c.built, c.planned])}
                {c.skipped > 0 ? " · " + t("Placemaker.UI.City.CatSkipped", "{0} skipped", [c.skipped]) : ""}
            </span>
        </div>
    );

    const blockRow = (b: CityBlockView) => (
        <div className={classNames(s.blockRow, b.phase === "failed" ? s.blockBad : b.phase === "done" ? s.blockDone : "")} key={b.index} data-testid={`city-block-${b.id}`}>
            <span className={s.blockId}>{b.id}</span>
            <span className={s.blockPhase}>{phaseLabel(b.phase)}</span>
            <span className={s.blockInfo}>
                {b.itemsPlanned > 0
                    ? t("Placemaker.UI.City.BlockItems", "{0} / {1}", [b.itemsBuilt, b.itemsPlanned])
                    : b.phase === "failed" && b.error
                      ? tl(b.error)
                      : ""}
            </span>
            <span className={s.blockTime}>{b.seconds ? clock(b.seconds) : ""}</span>
        </div>
    );

    // ───────────── setup page (no job yet) ─────────────
    if (city.stage === "idle") {
        return (
            <div className={s.stage} data-testid="city-stage" data-city-stage="idle">
                <div className={s.title}>{t("Placemaker.UI.City.SetupTitle", "Build a city — V1 demo")}</div>
                <div className={s.text}>
                    {t(
                        "Placemaker.UI.City.SetupIntro",
                        "One 600 m tile is split into 4 blocks; each block is planned and built with the existing roads recipe.",
                    )}
                </div>
                <div className={s.card}>
                    <div className={s.row}>
                        <span className={s.rowLabel}>{t("Placemaker.UI.City.Tile", "Tile")}</span>
                        <span className={s.rowValue}>
                            {plan.sizeM} × {plan.sizeM} m
                        </span>
                    </div>
                    <div className={s.row}>
                        <span className={s.rowLabel}>{t("Placemaker.UI.City.Blocks", "Blocks")}</span>
                        <span className={s.rowValue}>
                            {plan.blocks} × {plan.blockSizeM} m
                        </span>
                    </div>
                    <div className={s.row}>
                        <span className={s.rowLabel}>{t("Placemaker.UI.City.Recipe", "Recipe")}</span>
                        <span className={s.rowValue}>{recipeName}</span>
                    </div>
                </div>
                <div className={s.note}>
                    {t("Placemaker.UI.City.CenterNote", "The tile is centred on the current view. Move the camera first if you want it elsewhere.")}
                </div>
                <div className={s.note}>
                    {t(
                        "Placemaker.UI.City.SandboxNote",
                        "Sandbox is switched on for you: everything unlocked, unlimited money, all map tiles. The game pauses while it builds and returns to its previous speed afterwards.",
                    )}
                </div>
                <div className={s.actions}>
                    <Btn className={s.actionBtn} variant="solid" icon="building" iconSize={14} label={t("Placemaker.UI.City.Start", "Start building")} onClick={act.cityStart} testId="city-start" />
                    <Btn className={s.actionBtn} label={t("Placemaker.UI.City.Back", "Back to the area tool")} onClick={() => act.setCityView(false)} testId="city-back" />
                </div>
            </div>
        );
    }

    // ───────────── building progress / summary ─────────────
    const stageText =
        city.stage === "preparing"
            ? t("Placemaker.UI.City.PhasePreparing", "Planning…")
            : city.stage === "building"
              ? t("Placemaker.UI.City.PhaseBuilding", "Building…")
              : city.stage === "done"
                ? t("Placemaker.UI.City.ResultDone", "City built")
                : city.stage === "cancelled"
                  ? t("Placemaker.UI.City.ResultCancelled", "Cancelled")
                  : t("Placemaker.UI.City.ResultFailed", "Failed");

    let currentText = "";
    if (city.stage === "preparing") {
        currentText = city.current
            ? t("Placemaker.UI.City.PreparingBlock", "Planning block {0} ({1} of {2}) · {3}%", [
                  city.current.id,
                  city.current.index + 1,
                  city.total,
                  Math.round(city.current.progress * 100),
              ])
            : t("Placemaker.UI.City.PlannedCount", "{0} of {1} blocks planned", [city.planned, city.total]);
    } else if (city.stage === "building" && city.current) {
        currentText = t("Placemaker.UI.City.BuildingBlock", "Building block {0} ({1} of {2}) · {3}%", [
            city.current.id,
            city.current.index + 1,
            city.total,
            Math.round(city.current.progress * 100),
        ]);
    } else if (busy) {
        currentText = t("Placemaker.UI.City.PlannedCount", "{0} of {1} blocks planned", [city.planned, city.total]);
    }

    const etaText =
        city.etaSeconds != null
            ? t("Placemaker.UI.City.Eta", "about {0} left", [clock(city.etaSeconds)])
            : busy
              ? t("Placemaker.UI.City.EtaEstimating", "estimating…")
              : "";

    return (
        <div className={s.stage} data-testid="city-stage" data-city-stage={city.stage}>
            {busy ? (
                <>
                    <div className={s.headRow}>
                        <div className={s.percent} data-testid="city-percent">
                            {Math.round(city.percent)}%
                        </div>
                        <div className={s.phase} data-testid="city-phase">
                            {stageText}
                        </div>
                    </div>
                    <div className={s.bar}>
                        <div className={s.barFill} style={{ width: `${Math.max(0, Math.min(100, city.percent))}%` }} />
                    </div>
                    {countRow}
                    <div className={s.current} data-testid="city-current">
                        {currentText}
                    </div>
                </>
            ) : (
                <>
                    <div className={s.title} data-testid="city-result">
                        {stageText}
                    </div>
                    {city.message ? (
                        <div className={s.error} data-testid="city-message">
                            {tl(city.message)}
                        </div>
                    ) : null}
                    {countRow}
                </>
            )}

            {city.categories.map(categoryRow)}

            <div className={s.times}>
                <span data-testid="city-elapsed">{t("Placemaker.UI.City.Elapsed", "Elapsed {0}", [clock(city.elapsedSeconds)])}</span>
                {busy ? <span data-testid="city-eta">{etaText}</span> : null}
            </div>

            {city.blocks.length > 0 ? (
                <div className={s.card}>
                    {city.blocks.map(blockRow)}
                    {city.blocks
                        .filter((b) => b.phase === "failed" && b.error)
                        .map((b) => (
                            <div className={s.blockError} key={`e${b.index}`}>
                                {b.id}: {tl(b.error)}
                            </div>
                        ))}
                </div>
            ) : null}

            {busy ? (
                <>
                    <div className={s.note} data-testid="city-sandbox">
                        {t("Placemaker.UI.City.SandboxOn", "Sandbox on · game paused")}
                        {city.sandbox.unlockAll ? " · " + t("Placemaker.UI.City.SandboxUnlocked", "all unlocked") : ""}
                        {city.sandbox.unlimitedMoney ? " · " + t("Placemaker.UI.City.SandboxMoney", "unlimited money") : ""}
                    </div>
                    <div className={s.actions}>
                        <Btn className={s.actionBtn} variant="solid" label={t("Placemaker.UI.City.Cancel", "Cancel")} onClick={act.cityCancel} testId="city-cancel" />
                    </div>
                </>
            ) : null}

            {done ? (
                <div className={s.actions}>
                    <Btn className={s.actionBtn} variant="solid" icon="building" iconSize={14} label={t("Placemaker.UI.City.Again", "Build again")} onClick={act.cityStart} testId="city-start" />
                    <Btn className={s.actionBtn} label={t("Placemaker.UI.City.Back", "Back to the area tool")} onClick={() => act.setCityView(false)} testId="city-back" />
                </div>
            ) : null}
        </div>
    );
};
