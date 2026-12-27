// Toolbar launcher (GameTopLeft): one click opens / closes the whole-city designer panel.
import React from "react";
import { act, useCity } from "../lib/bindings";
import { useT } from "../lib/l10n";
import { icon } from "../lib/icons";
import { ErrorBoundary } from "../lib/errorBoundary";
import { SafeFloatingButton } from "../lib/safeButton";
import { Tip } from "../lib/tips";
import s from "./launcher.module.scss";

const LauncherInner = () => {
    const { t } = useT();
    const city = useCity();
    const keys = (
        <div>
            <span>Ctrl</span> + <span>Shift</span> + <span>A</span>
        </div>
    );
    return (
        <Tip
            direction="down"
            title={t("Placemaker.Name", "Placemaker")}
            description={t("Placemaker.UI.LauncherTip", "Design a whole city from game elements, preview its skeleton, then build it all.")}
            footer={keys}
        >
            <div className={s.wrap} data-testid="launcher" data-open={city.view ? "true" : "false"}>
                <SafeFloatingButton src={icon("logo")} selected={city.view} onSelect={act.toggleTool} className={s.button} />
            </div>
        </Tip>
    );
};

export const Launcher = () => (
    <ErrorBoundary name="launcher" fallback={null}>
        <LauncherInner />
    </ErrorBoundary>
);
