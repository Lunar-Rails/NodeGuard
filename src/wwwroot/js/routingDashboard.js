// Browser side of the routing dashboard (src/Pages/RoutingDashboard.razor):
// - loads Apache ECharts on first use and draws the chart options built in C#,
// - formats axis/tooltip values like NodeGuard.Services.Dashboards.ValueFormatter (Grafana's value formats),
// - reports which panels are on screen (and their width) so only those query the database,
// - reports tab visibility so auto-refresh does not run in a hidden tab.

const ECHARTS_URL = new URL('../lib/echarts/echarts.min.js', import.meta.url).href;
const BITCOIN = '\u20BF';
let echartsLoading;

function loadECharts() {
    if (window.echarts) return Promise.resolve(window.echarts);
    if (!echartsLoading) {
        echartsLoading = new Promise((resolve, reject) => {
            const script = document.createElement('script');
            script.src = ECHARTS_URL;
            script.async = true;
            script.onload = () => resolve(window.echarts);
            script.onerror = () => {
                echartsLoading = undefined;
                reject(new Error('Could not load ECharts'));
            };
            document.head.appendChild(script);
        });
    }
    return echartsLoading;
}

// ---------------------------------------------------------------- value formats (Grafana valueFormats.ts)

function decimalsForValue(value) {
    const absValue = Math.abs(value);
    const log10 = Math.floor(Math.log(absValue) / Math.LN10);
    let dec = -log10 + 1;
    const magn = Math.pow(10, -dec);
    const norm = absValue / magn;
    if (norm > 2.25) ++dec;
    if (value % 1 === 0) dec = 0;
    return Math.max(0, dec);
}

function toFixed(value, decimals) {
    if (value === null || value === undefined) return '';
    if (value === Number.NEGATIVE_INFINITY || value === Number.POSITIVE_INFINITY) return value.toLocaleString();
    if (decimals === null || decimals === undefined) decimals = decimalsForValue(value);
    if (value === 0) return value.toFixed(decimals);
    const factor = decimals ? Math.pow(10, Math.max(0, decimals)) : 1;
    const formatted = String(Math.round(value * factor) / factor);
    if (formatted.indexOf('e') !== -1 || value === 0) return formatted;
    const decimalPos = formatted.indexOf('.');
    const precision = decimalPos === -1 ? 0 : formatted.length - decimalPos - 1;
    if (precision < decimals) {
        return (precision ? formatted : formatted + '.') + String(factor).slice(1, decimals - precision + 1);
    }
    return formatted;
}

function scaledUnits(factor, units, size, decimals) {
    if (size === null || size === undefined) return { text: '' };
    if (!isFinite(size)) return { text: size.toLocaleString() };
    const siIndex = size === 0 ? 0 : Math.floor(Math.log10(Math.abs(size)) / Math.log10(factor));
    const clamp = (v, lo, hi) => Math.min(Math.max(v, lo), hi);
    return {
        text: toFixed(size / Math.pow(factor, clamp(siIndex, 0, units.length - 1)), decimals),
        suffix: units[clamp(siIndex, 0, units.length - 1)],
    };
}

export function formatValue(unit, value, decimals) {
    if (value === null || value === undefined || Number.isNaN(value)) return '-';
    switch (unit) {
        case undefined:
        case null:
        case '':
        case 'none':
            return toFixed(value, decimals);
        case 'short': {
            const v = scaledUnits(1000, ['', ' K', ' Mil', ' Bil', ' Tri', ' Quadr', ' Quint', ' Sext', ' Sept'], value, decimals);
            return v.text + (v.suffix ?? '');
        }
        case 'percent':
            return toFixed(value, decimals) + '%';
        case 'percentunit':
            return toFixed(100 * value, decimals) + '%';
        case 'locale':
            return value.toLocaleString(undefined, { maximumFractionDigits: decimals ?? undefined });
        case 'currencyBTC': {
            const negative = value < 0;
            const v = scaledUnits(1000, ['', 'K', 'M', 'B', 'T'], Math.abs(value), decimals);
            return (negative ? '-' : '') + BITCOIN + v.text + (v.suffix ?? '');
        }
        case 'string':
            return String(value);
        default:
            return toFixed(value, decimals) + ' ' + unit;
    }
}

// ---------------------------------------------------------------- option hydration

const escapeHtml = (s) => String(s ?? '').replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));

function hydrate(node) {
    if (Array.isArray(node)) {
        node.forEach(hydrate);
        return;
    }
    if (!node || typeof node !== 'object') return;
    const ng = node.__ng;
    if (ng) {
        delete node.__ng;
        applyDirectives(node, ng);
    }
    for (const key of Object.keys(node)) {
        if (key !== 'data') hydrate(node[key]);
    }
}

function applyDirectives(node, ng) {
    const isAxis = node.type === 'value' || node.type === 'log';
    if (ng.fmt) {
        const fmt = (v) => formatValue(ng.fmt.unit, v, ng.fmt.decimals);
        if (isAxis) {
            node.axisLabel = { ...(node.axisLabel ?? {}), formatter: (v) => formatValue(ng.fmt.unit, v, ng.fmt.decimals) };
        } else {
            node.tooltip = { ...(node.tooltip ?? {}), valueFormatter: (v) => (Array.isArray(v) ? fmt(v[1]) : fmt(v)) };
            if (ng.labelFmt && node.label) {
                node.label.formatter = (p) => fmt(Array.isArray(p.value) ? p.value[1] : p.value);
            }
        }
    }
    if (isAxis) {
        if (ng.centeredZero) {
            // Only around the data's own range: a configured min/max wins, as in Grafana. Without data, ±1.
            const bound = (e) => {
                const m = Math.max(Math.abs(e.min), Math.abs(e.max));
                return Number.isFinite(m) && m > 0 ? m : 1;
            };
            if (node.min === undefined) node.min = (e) => -bound(e);
            if (node.max === undefined) node.max = (e) => bound(e);
        }
        // A soft bound only widens the axis to include it; otherwise the axis keeps its rounded automatic end
        // (returning null leaves ECharts' nice extent in place).
        if (ng.softMin !== null && ng.softMin !== undefined && node.min === undefined) {
            node.min = (e) => (e.min > ng.softMin ? ng.softMin : null);
        }
        if (ng.softMax !== null && ng.softMax !== undefined && node.max === undefined) {
            node.max = (e) => (e.max < ng.softMax ? ng.softMax : null);
        }
    }
    if (ng.autoPoints) node.__autoPoints = true;
    if (ng.pieTip) {
        node.formatter = (p) => `${escapeHtml(p.name)}<br/><b>${escapeHtml(p.data.tip)}</b> (${escapeHtml(p.data.pct)})`;
    }
    if (ng.tipField) {
        node.formatter = (p) => p.data?.tip ?? '';
    }
    if (ng.pieLabels) {
        const labels = ng.pieLabels;
        node.formatter = (p) => labels.map((l) => (l === 'name' ? p.name : l === 'value' ? p.data.tip : p.data.pct)).join(' ');
    }
}

// Grafana's "auto" points: draw points only when they have room (uPlot shows them when spacing allows).
function applyAutoPoints(option, width) {
    for (const series of option.series ?? []) {
        if (!series.__autoPoints) continue;
        delete series.__autoPoints;
        const count = series.data?.length ?? 0;
        const size = series.symbolSize ?? 5;
        series.showSymbol = count > 0 && width / count >= size * 2;
    }
}

// ---------------------------------------------------------------- charts

const resizeObservers = new WeakMap();

export async function renderChart(element, optionJson, group) {
    const started = performance.now();
    const echarts = await loadECharts();
    if (!element.isConnected) return 0;
    const option = JSON.parse(optionJson);
    hydrate(option);
    applyAutoPoints(option, element.clientWidth);
    let chart = echarts.getInstanceByDom(element);
    if (!chart) {
        chart = echarts.init(element, null, { renderer: 'canvas' });
        const observer = new ResizeObserver(() => chart.resize());
        observer.observe(element);
        resizeObservers.set(element, observer);
    }
    chart.setOption(option, { notMerge: true });
    if (group) {
        chart.group = group;
        echarts.connect(group);
    }
    return Math.round(performance.now() - started);
}

export function toggleSeries(element, name) {
    const chart = window.echarts?.getInstanceByDom(element);
    if (!chart) return true;
    chart.dispatchAction({ type: 'legendToggleSelect', name });
    const selected = chart.getOption().legend?.[0]?.selected ?? {};
    return selected[name] !== false;
}

export function disposeChart(element) {
    resizeObservers.get(element)?.disconnect();
    resizeObservers.delete(element);
    window.echarts?.getInstanceByDom(element)?.dispose();
}

// ---------------------------------------------------------------- panels, tab, browser

let panelObserver;
let visibilityHandler;
const dwellTimers = new Map();

// A panel counts as on screen once it has stayed within 200 px of the viewport for this long, so scrolling
// past panels runs no queries for them. Leaving is reported at once (the page cancels a query still running).
const DWELL_MS = 250;

function clearDwellTimers() {
    dwellTimers.forEach((timer) => clearTimeout(timer));
    dwellTimers.clear();
}

export function observePanels(dotnetRef, container) {
    panelObserver?.disconnect();
    clearDwellTimers();
    panelObserver = new IntersectionObserver(
        (entries) => {
            for (const entry of entries) {
                const id = Number(entry.target.dataset.panelId);
                const width = Math.round(entry.boundingClientRect.width);
                clearTimeout(dwellTimers.get(id));
                dwellTimers.delete(id);
                if (entry.isIntersecting) {
                    dwellTimers.set(id, setTimeout(() => {
                        dwellTimers.delete(id);
                        dotnetRef.invokeMethodAsync('OnPanelVisibility', id, true, width);
                    }, DWELL_MS));
                } else {
                    dotnetRef.invokeMethodAsync('OnPanelVisibility', id, false, width);
                }
            }
        },
        { rootMargin: '200px 0px' },
    );
    container.querySelectorAll('[data-panel-id]').forEach((el) => panelObserver.observe(el));
}

let escapeHandler;
let tip;

// Descriptions (panel "i" icons, variable labels) in one floating tooltip on hover or keyboard focus. It lives on
// <body>, so a panel's overflow does not clip it, and shows at once instead of the browser's delayed title tooltip.
export function enableTips(root) {
    disableTips();
    const el = document.createElement('div');
    Object.assign(el.style, {
        position: 'fixed', zIndex: '2000', display: 'none', maxWidth: '420px', padding: '8px 10px', borderRadius: '6px',
        background: '#24222f', color: '#fff', font: '12px/1.45 system-ui, sans-serif', whiteSpace: 'pre-line',
        pointerEvents: 'none', boxShadow: '0 4px 14px rgba(0, 0, 0, .18)',
    });
    document.body.appendChild(el);
    const show = (e) => {
        const target = e.target.closest?.('[data-tip]');
        if (!target || !root.contains(target)) return;
        el.textContent = target.dataset.tip;
        el.style.display = 'block';
        const r = target.getBoundingClientRect();
        const left = Math.min(Math.max(8, r.left + r.width / 2 - el.offsetWidth / 2), window.innerWidth - el.offsetWidth - 8);
        const below = r.bottom + 8;
        const top = below + el.offsetHeight > window.innerHeight - 8 ? r.top - el.offsetHeight - 8 : below;
        el.style.left = `${left}px`;
        el.style.top = `${top}px`;
    };
    const hide = (e) => {
        if (e.target.closest?.('[data-tip]')) el.style.display = 'none';
    };
    root.addEventListener('mouseover', show);
    root.addEventListener('mouseout', hide);
    root.addEventListener('focusin', show);
    root.addEventListener('focusout', hide);
    tip = { root, el, show, hide };
}

function disableTips() {
    if (!tip) return;
    tip.root.removeEventListener('mouseover', tip.show);
    tip.root.removeEventListener('mouseout', tip.hide);
    tip.root.removeEventListener('focusin', tip.show);
    tip.root.removeEventListener('focusout', tip.hide);
    tip.el.remove();
    tip = undefined;
}

export function watchEscape(dotnetRef) {
    if (escapeHandler) document.removeEventListener('keydown', escapeHandler);
    escapeHandler = (e) => {
        if (e.key === 'Escape') dotnetRef.invokeMethodAsync('OnEscape');
    };
    document.addEventListener('keydown', escapeHandler);
}

export function scrollToPanel(container, id) {
    container.querySelector(`[data-panel-id="${id}"]`)?.scrollIntoView({ block: 'nearest' });
}

export function watchTabVisibility(dotnetRef) {
    if (visibilityHandler) document.removeEventListener('visibilitychange', visibilityHandler);
    visibilityHandler = () => dotnetRef.invokeMethodAsync('OnTabVisibilityChanged', !document.hidden);
    document.addEventListener('visibilitychange', visibilityHandler);
    return !document.hidden;
}

export function browserInfo() {
    return {
        timeZone: Intl.DateTimeFormat().resolvedOptions().timeZone || 'UTC',
        locale: navigator.language || 'en-US',
    };
}

export function dispose() {
    panelObserver?.disconnect();
    panelObserver = undefined;
    clearDwellTimers();
    if (visibilityHandler) document.removeEventListener('visibilitychange', visibilityHandler);
    visibilityHandler = undefined;
    if (escapeHandler) document.removeEventListener('keydown', escapeHandler);
    escapeHandler = undefined;
    disableTips();
}
