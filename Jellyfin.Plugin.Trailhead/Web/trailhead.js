// Trailhead's setup page. jellyfin-web loads this as a module from <div data-controller="__plugin/trailhead.js"> and
// calls the default export with `new` and the page element (viewManager.js). The logic is in named exports so Node can
// run it without a browser (tests/web/).
//
// This file is served without a login (DashboardController.GetDashboardConfigurationPage has no [Authorize]), so it
// holds no state and no secrets. Everything comes from the /Trailhead routes, which are admin only.
//
// It uses ApiClient directly and not window.Campground: Trailhead injects no script, so that runtime can be missing.
// Text is set with textContent only. The key goes from the field to one request, and the field is cleared after.

// Dynu's pages, checked live. The first three open in the popup.
export const DYNU = Object.freeze({
    signUp: 'https://www.dynu.com/en-US/ControlPanel/CreateAccount',
    apiCredentials: 'https://www.dynu.com/en-US/ControlPanel/APICredentials',
    addName: 'https://www.dynu.com/en-US/ControlPanel/AddDDNS',
    names: 'https://www.dynu.com/en-US/ControlPanel/DDNS'
});

export const POPUP_NAME = 'trailhead-dynu';
export const CHECK_DELAY_MS = 600;
export const POPUP_POLL_MS = 1000;
export const MAX_ALTERNATIVES = 3;

// How often the page asks again while setup runs, while Jellyfin restarts, and while the phone test waits.
export const POLL_MS = 2000;
export const RESTART_POLL_MS = 3000;
export const PHONE_POLL_MS = 3000;
// A button's action that takes longer than this gets a "Working on it" line.
export const WORKING_AFTER_MS = 800;
// "Use port 8443" runs in the background: asked every few seconds, for up to five minutes.
export const MOVE_POLL_MS = 3000;
export const MOVE_GIVE_UP_POLLS = 100;
// After this many restart polls (about three minutes) the page says Jellyfin is slow to come back, and keeps asking.
export const RESTART_SLOW_POLLS = 60;
// Once Jellyfin answers again, the run it continues by itself starts a moment later. Until it has had this many
// answers to do so, an idle, unfinished setup is still "restarting" and not "interrupted".
export const RESUME_GRACE_POLLS = 5;

// The runner's steps in order (Settings/SetupProgress.cs SetupStep, after Key and Name).
export const STEP_ORDER = Object.freeze(['Check', 'AdminWarning', 'Certificate', 'JellyfinSettings', 'Restart', 'Gate', 'Router', 'OutsideCheck']);

// Edge/PhoneTest.cs PhoneTestStatus, for a server that sends the enum as a number.
export const PHONE_STATUSES = Object.freeze(['None', 'Waiting', 'FromHome', 'Passed', 'Expired']);

// Every element the script looks up by id. tests/web/page.test.js checks that each is in the HTML.
export const IDS = Object.freeze([
    'th-loading', 'th-status', 'th-done-key', 'th-change-key', 'th-done-name', 'th-done-name-text', 'th-change-name',
    'th-notice', 'th-error', 'th-intro',
    'th-step-dynu', 'th-heading-dynu', 'th-reenter', 'th-dynu-create', 'th-dynu-have', 'th-dynu-blocked', 'th-dynu-link',
    'th-dynu-wait', 'th-key-form', 'th-key', 'th-key-save', 'th-key-cancel',
    'th-step-name', 'th-heading-name', 'th-rename-note', 'th-name-form', 'th-label', 'th-parent', 'th-check',
    'th-continue', 'th-name-cancel', 'th-result', 'th-result-text', 'th-alts', 'th-alt-buttons', 'th-full',
    'th-full-name', 'th-copy', 'th-add-open', 'th-recheck', 'th-panel', 'th-panel-open', 'th-panel-blocked', 'th-panel-link',
    'th-interrupted', 'th-heading-interrupted', 'th-interrupted-text', 'th-continue-setup', 'th-remove-instead',
    'th-step-start', 'th-heading-start', 'th-router-later', 'th-start',
    'th-count-dynu', 'th-count-name', 'th-count-start', 'th-count-run', 'th-name-intro',
    'th-step-run', 'th-heading-run', 'th-run-list', 'th-run-now', 'th-run-hint', 'th-cert-progress',
    'th-findings', 'th-findings-list',
    'th-public', 'th-allow-public', 'th-public-result', 'th-public-manual', 'th-public-steps', 'th-public-retry',
    'th-q-proxy', 'th-heading-proxy', 'th-proxy-signs', 'th-proxy-trust-hint', 'th-proxy-keep', 'th-proxy-trust', 'th-proxy-full',
    'th-q-admin', 'th-heading-admin', 'th-admin-ok',
    'th-q-docker', 'th-heading-docker', 'th-docker-form', 'th-docker-subnet', 'th-docker-save', 'th-docker-skip',
    'th-restart', 'th-heading-restart', 'th-restart-live', 'th-restart-list', 'th-restart-wait',
    'th-stopped', 'th-heading-stopped', 'th-stopped-text', 'th-stopped-detail', 'th-stopped-retry', 'th-stopped-remove',
    'th-status-page', 'th-heading-status', 'th-end', 'th-end-reason', 'th-address-box', 'th-address', 'th-address-copy',
    'th-address-open', 'th-address-note', 'th-address-qr-show', 'th-address-qr', 'th-checked', 'th-run-checks', 'th-cert',
    'th-end-fix', 'th-end-fix-button', 'th-end-fix-text', 'th-status-details', 'th-router-line', 'th-problems-list', 'th-test-certs',
    'th-phone', 'th-heading-phone', 'th-phone-start', 'th-phone-box', 'th-phone-qr', 'th-phone-url', 'th-phone-copy',
    'th-phone-state', 'th-phone-new', 'th-phone-failed',
    'th-attention', 'th-heading-attention', 'th-attention-list', 'th-public-note', 'th-public-note-ok',
    'th-drift', 'th-drift-list', 'th-restart-box', 'th-restart-line', 'th-restart-now', 'th-journal', 'th-journal-ack',
    'th-router', 'th-router-text', 'th-router-values', 'th-router-reservation', 'th-router-copy',
    'th-guide', 'th-guide-matched', 'th-guide-pick', 'th-guide-steps','th-guide-note', 'th-guide-source-box', 'th-guide-source',
    'th-ports', 'th-ports-list', 'th-ports-none', 'th-ports-auto', 'th-check-outside', 'th-check-update',
    'th-diagnostics', 'th-diagnostics-addresses', 'th-diagnostics-download',
    'th-docker', 'th-docker-ports', 'th-docker-copy', 'th-firewall', 'th-firewall-text', 'th-firewall-steps', 'th-firewall-admin',
    'th-firewall-command', 'th-firewall-copy', 'th-firewall-retry',
    'th-remove-open',
    'th-remove', 'th-heading-remove', 'th-remove-list', 'th-remove-settings-box', 'th-remove-settings', 'th-remove-cert-box',
    'th-remove-cert', 'th-remove-name', 'th-remove-restart', 'th-remove-go', 'th-remove-cancel', 'th-remove-result'
]);

// The section each phase shows, and the heading that takes focus when the phase starts.
const PHASE_SECTIONS = Object.freeze({
    dynu: ['th-step-dynu', 'th-heading-dynu'],
    name: ['th-step-name', 'th-heading-name'],
    start: ['th-step-start', 'th-heading-start'],
    run: ['th-step-run', 'th-heading-run'],
    restart: ['th-restart', 'th-heading-restart'],
    interrupted: ['th-interrupted', 'th-heading-interrupted'],
    stopped: ['th-stopped', 'th-heading-stopped'],
    status: ['th-status-page', 'th-heading-status'],
    remove: ['th-remove', 'th-heading-remove']
});

const QUESTION_SECTIONS = Object.freeze({
    proxy: ['th-q-proxy', 'th-heading-proxy'],
    admin_warning: ['th-q-admin', 'th-heading-admin'],
    docker_subnet: ['th-q-docker', 'th-heading-docker']
});

// Used only when the strings couldn't be loaded: the page's own markup already holds English for the fixed text, and
// this covers the sentences the script writes. One sentence for every key, so a raw key never reaches the screen.
// tests/web/page.test.js checks each of these is the same text as en.json.
export const FALLBACK = Object.freeze({
    'page.generic': 'Couldn\'t finish that. Try again, or download the diagnostics from the status page if it keeps failing.'
});

const ERROR_CODES = ['dynu_key_invalid', 'dynu_key_rejected', 'dynu_key_missing', 'dynu_unavailable', 'rate_limited',
    'bad_request', 'request_too_large', 'save_failed', 'not_set_up', 'setup_running', 'remove_running', 'prompt_open', 'answer_too_late', 'proxy_changed', 'not_found', 'no_test_link', 'no_listener', 'internal', 'page'];

// ---------------------------------------------------------------- pure helpers

function lowerFirst(s) {
    return s.charAt(0).toLowerCase() + s.slice(1);
}

/** The string key for a name answer's Kind (Taken to name.kind.taken). */
export function kindKey(kind) {
    return 'name.kind.' + lowerFirst(String(kind || ''));
}

/** The string key for an invalid name's Problem (TooShort to label.tooShort). */
export function problemKey(problem) {
    return 'label.' + lowerFirst(String(problem || ''));
}

/**
 * The string key for a failed call. The code in X-Campground-Error says what happened; a code this page doesn't know
 * is read by its status, as docs/api.md asks.
 */
export function errorKey(code, status) {
    if (ERROR_CODES.indexOf(code) !== -1) {
        return 'error.' + code;
    }
    if (status === 429) { return 'error.rate_limited'; }
    if (status === 503) { return 'error.dynu_unavailable'; }
    if (status === 400) { return 'error.bad_request'; }
    if (!status) { return 'error.network'; }
    return 'error.internal';
}

/** True when a failed name call means the saved key is no good, so the page goes back to the key step. */
export function isKeyProblem(err) {
    return !!err && err.status === 409 && (err.code === 'dynu_key_rejected' || err.code === 'dynu_key_missing');
}

/** A failed key save that leaves the key worth keeping in the field: Dynu or Jellyfin was out of reach, or busy. */
export function isRetryable(err) {
    return !err || !err.status || err.status === 429 || err.status === 503 || err.status >= 500;
}

/** Wraps whatever a failed ApiClient call rejects with (a Response, or an Error) as { status, code }. */
export function toApiError(err) {
    let code = '';
    try {
        code = (err && err.headers && typeof err.headers.get === 'function' && err.headers.get('X-Campground-Error')) || '';
    } catch (e) {
        code = '';
    }
    return { status: (err && typeof err.status === 'number') ? err.status : 0, code: String(code) };
}

/** Replaces {name} placeholders. One it has no value for is left as it is. */
export function format(template, args) {
    return String(template).replace(/\{([A-Za-z0-9_]+)\}/g, function (all, name) {
        return args && Object.prototype.hasOwnProperty.call(args, name) ? String(args[name]) : all;
    });
}

/**
 * The language Jellyfin shows this administrator, read the way jellyfin-web reads it: the per-user setting, then
 * <html lang>, then data-culture, then the browser's. All of it is read from what's passed in, so a test can feed it.
 */
export function adminLanguage(env) {
    const read = function (fn) {
        try { return fn() || ''; } catch (e) { return ''; }
    };
    let lang = '';
    const userId = read(function () { return env.userId; });
    if (userId) {
        lang = read(function () { return env.storage.getItem(userId + '-language'); });
    } else {
        lang = read(function () { return env.htmlLang; });
    }
    if (!lang) {
        lang = read(function () { return env.dataCulture; }) || read(function () { return env.navigatorLanguage; });
    }
    return String(lang).replace('_', '-').toLowerCase();
}

/**
 * The language tag to ask the strings route for, or 'en'. The tag goes into a URL, so only a tag of the shape the
 * route accepts is passed on; the server cuts pt-br back to pt, then English.
 */
export function languageToAsk(lang) {
    const tag = String(lang || '').trim().toLowerCase();
    return tag.length <= 35 && /^[a-z]{2,3}(-[a-z0-9]{2,8})*$/.test(tag) ? tag : 'en';
}

/**
 * The popup's window features: 520 x 720, smaller on a small screen, centred on the Jellyfin window. window.open
 * needs popup=yes to open a window and not a tab.
 */
export function popupFeatures(win) {
    const screenObj = win.screen || {};
    const availW = screenObj.availWidth || win.innerWidth || 1024;
    const availH = screenObj.availHeight || win.innerHeight || 768;
    const width = Math.max(320, Math.min(520, availW - 40));
    const height = Math.max(400, Math.min(720, availH - 40));
    const outerW = win.outerWidth || availW;
    const outerH = win.outerHeight || availH;
    const left = Math.max(0, Math.round((win.screenX || 0) + (outerW - width) / 2));
    const top = Math.max(0, Math.round((win.screenY || 0) + (outerH - height) / 2));
    return 'popup=yes,width=' + width + ',height=' + height + ',left=' + left + ',top=' + top;
}

/**
 * Opens Dynu in the popup. It has to run inside the click that asked for it, or the browser blocks it. noopener
 * isn't used, because then window.open returns null and a blocked popup looks the same as an allowed one; the
 * opener is cleared on the new window instead, so Dynu's page can't move this one. Returns null when blocked.
 */
export function openPopup(win, url) {
    let popup = null;
    try {
        popup = win.open(url, POPUP_NAME, popupFeatures(win));
    } catch (e) {
        popup = null;
    }
    if (!popup) {
        return null;
    }
    try {
        popup.opener = null;
    } catch (e) {
        // A window that won't take it is still ours to watch.
    }
    return popup;
}

/**
 * Which step shows, and what sits above it. state is the answer of GET /Trailhead/setup. ui is what the admin
 * pressed: Change key or Change name.
 */
export function viewFor(state, ui) {
    const s = state || {};
    const flags = ui || {};
    const keySaved = s.DynuKey === 'Saved';
    const hostname = s.Hostname || '';
    let step = 'done';
    if (!keySaved || flags.changingKey) {
        step = 'dynu';
    } else if (!hostname || flags.changingName) {
        step = 'name';
    }
    return {
        step: step,
        keyLine: keySaved && step !== 'dynu',
        nameLine: step === 'done' ? hostname : '',
        reenter: s.DynuKey === 'Reenter',
        renameNote: step === 'name' && !!hostname,
        canCancelKey: step === 'dynu' && keySaved,
        canCancelName: step === 'name' && !!hostname
    };
}

/** The status line: a string key and its arguments. when is already formatted for the reader. */
export function statusFor(state, formatTime) {
    const s = state || {};
    if (!s.Hostname) {
        return { key: 'status.notSetUp', args: {}, tone: 'warn' };
    }
    const r = s.Renewal || {};
    const when = r.At ? (formatTime ? formatTime(r.At) : String(r.At)) : '';
    if (r.State === 'BuildFailed') { return { key: 'status.buildFailed', args: {}, tone: 'bad' }; }
    if (r.State === 'Ran') {
        if (r.Outcome === 'Issued') { return { key: 'status.issued', args: { when: when }, tone: 'good' }; }
        if (r.Outcome === 'UpToDate') { return { key: 'status.upToDate', args: { when: when }, tone: 'good' }; }
        if (r.Outcome === 'Blocked') { return { key: 'status.blocked', args: {}, tone: 'warn' }; }
        if (r.Outcome === 'Failed') { return { key: 'status.failed', args: { when: when }, tone: 'bad' }; }
    }
    return { key: 'status.nameReady', args: { name: s.Hostname }, tone: 'good' };
}

/** The parent in a full name: alex.freeddns.org gives freeddns.org. */
export function parentOf(fullName) {
    const s = String(fullName || '');
    const dot = s.indexOf('.');
    return dot > 0 ? s.slice(dot + 1) : '';
}

/**
 * Which part of the wizard shows once the key and the name are saved, from GET setup and what the page is doing
 * (ui.removing: the Remove panel is open; ui.restartWait: Jellyfin is restarting and the page waits for it). Before
 * that it is viewFor's 'dynu' or 'name'.
 */
export function phaseFor(state, ui) {
    const s = state || {};
    const flags = ui || {};
    const v = viewFor(s, flags);
    if (v.step !== 'done') { return v.step; }
    if (flags.removing) { return 'remove'; }
    if (flags.restartWait) { return 'restart'; }
    const r = s.Runner || {};
    if (r.State === 'restarting') { return 'restart'; }
    if (r.State === 'running') { return 'run'; }
    if (r.State === 'waiting') { return 'question'; }
    if (s.Interrupted) { return 'interrupted'; }
    const o = r.Outcome;
    if (o && o.State === 'stopped') { return 'stopped'; }
    if (o && o.State) { return 'status'; }
    return 'start';
}

/** A runner reason ("gate_closed:not_trusted") as its code and its detail. */
export function reasonParts(reason) {
    const s = String(reason || '');
    const colon = s.indexOf(':');
    return colon < 0 ? { code: s, detail: '' } : { code: s.slice(0, colon), detail: s.slice(colon + 1) };
}

/**
 * The certificate step's progress as [key, values] pairs: which check is in use and how far it has got, then the time.
 * Public DNS only stands in when no name server can be asked from this network, so that line replaces the count.
 */
export function certificateLines(c) {
    const lines = [];
    const n = c && c.Nameservers;
    if (n && n.Mode === 'public') {
        lines.push(['setup.certificate.public', {}]);
    } else if (n && n.Mode === 'public_seen') {
        lines.push(['setup.certificate.publicSeen', {}]);
    } else if (n && n.Total) {
        lines.push(['setup.certificate.waiting', { seen: n.Seen, total: n.Total }]);
    }
    lines.push(['setup.certificate.elapsed', { seconds: (c && c.ElapsedSeconds) || 0 }]);
    return lines;
}

/** The string keys for a stop: the reason, and the detail's own words when it has any (never the raw detail). */
export function stopKeys(reason) {
    const p = reasonParts(reason);
    let detail = '';
    if (p.detail && p.code === 'gate_closed') { detail = 'gate.reason.' + p.detail; }
    if (p.detail && p.code === 'settings_failed') { detail = 'settingProblem.' + p.detail; }
    if (p.detail && p.code === 'certificate_failed') { detail = 'setup.certificate.why.' + p.detail; }
    return { key: 'stop.' + (p.code || 'failed'), detail: detail, cgnat: p.code === 'cgnat' };
}

// The health checks the status line looks at first, in this order. The first four decide whether outside access works.
const PROBLEM_ORDER = ['outside', 'certificate', 'listener', 'router', 'address', 'settings'];
const BREAKS_OUTSIDE = ['outside', 'certificate', 'listener', 'router'];

// Problems Trailhead's own page can fix with one button. Settings changed has its own Put back below.
const RESTART_FIXES = ['certificate.wrong_name', 'certificate.not_the_stored_one', 'certificate.listener_down', 'certificate.no_handshake', 'settings.saved_not_in_effect'];

/** A health check's state by name. The API sends names; the numbers are HealthReport.cs's CheckState (Problem is 1). */
export function isProblem(check) {
    return !!check && (check.State === 'Problem' || check.State === 1);
}

/**
 * The status section in one state (T60): a line (works from outside / works at home only), the reason in one
 * sentence, at most one fix, whether the address shows, and the other problems for the folded details. A health
 * report from before setup ended is left out: it described a server that wasn't set up yet.
 * Keys only; reason and problems are { key, args, check } with the page's own problem.* words, never alert.* text.
 */
export function statusState(status, health) {
    const s = status || {};
    const before = health && s.EndAt && health.CheckedAt && Date.parse(health.CheckedAt) < Date.parse(s.EndAt);
    const checks = (!health || before) ? [] : (health.Checks || []);
    const problems = checks.filter(isProblem).sort(function (a, b) {
        const ia = PROBLEM_ORDER.indexOf(a.Id);
        const ib = PROBLEM_ORDER.indexOf(b.Id);
        return (ia < 0 ? 99 : ia) - (ib < 0 ? 99 : ib);
    });
    const kept = s.EndState === 'proxy_kept';
    const works = (s.EndState === 'working' || kept) && !problems.some(function (c) { return BREAKS_OUTSIDE.indexOf(c.Id) !== -1; });
    const first = problems[0] || null;
    const edge = (s.Router && s.Router.InternalPort) || 0;
    let reason = null;
    if (first) {
        reason = { key: 'problem.' + first.Id + '.' + first.Code, args: Object.assign({}, first.Facts || {}), check: first };
    } else if (!works && s.EndReason) {
        reason = { key: 'home.' + s.EndReason, args: {} };
    }
    let fix = null;
    const code = first ? first.Id + '.' + first.Code : '';
    if (code === 'outside.other_server' || (!first && s.EndReason === 'port_taken')) {
        fix = edge ? { kind: 'move_port', key: 'fix.movePort', args: { port: edge } } : null;
    } else if (RESTART_FIXES.indexOf(code) !== -1) {
        fix = { kind: 'restart', key: 'restart.button', args: {} };
    } else if (!first && s.EndState === 'works_at_home' && s.EndReason === 'router_later') {
        fix = { kind: 'finish_router', key: 'statusPage.finishRouter', args: {} };
    } else if (!first && s.EndState === 'works_at_home' && s.EndReason === 'router_waiting') {
        // A check from outside now: once the router has opened the port, it finishes the move.
        fix = { kind: 'check_now', key: 'statusPage.runChecks', args: {} };
    }
    return {
        key: kept ? 'end.proxy_kept' : (works ? 'end.working' : 'end.works_at_home'),
        tone: works ? (first ? 'warn' : 'good') : (first ? 'bad' : 'warn'),
        reason: reason,
        fix: fix,
        address: works && !!s.Address,
        others: problems.slice(1)
    };
}

/**
 * Whether the page adds the VPN line: nothing outside could connect, and the network check saw websites use another
 * address than the router's (usually a VPN on the server sending replies out through itself).
 */
export function vpnHintFor(status, check) {
    const s = status || {};
    // A router that never opens the port may be a VPN instead: the replies leave through the VPN (owner's test).
    return s.EndState === 'works_at_home' && (s.EndReason === 'not_reachable' || s.EndReason === 'router_waiting') && !!check && check.Nat === 'Mismatch';
}

/** What the network check found, in plain words: a list of { key, args }. */
export function findingsFor(check) {
    const c = check || {};
    const list = [];
    if (c.Nat === 'DoubleNat') { list.push({ key: 'check.double_nat', args: {} }); }
    const held = (c.Ports || []).filter(function (p) { return p.Port === 8443 && !p.Free; })[0];
    if (held) {
        list.push(held.Holder ? { key: 'check.port_held', args: { holder: held.Holder } } : { key: 'check.port_held_unknown', args: {} });
    }
    // With no router answering, the forward is added by hand. The page never asks anyone to change UPnP.
    if (c.Router && c.Router !== 'Found' && c.Container !== 'Bridge') { list.push({ key: 'check.no_router', args: {} }); }
    return list;
}

/** How long ago the last health run was, as a key and its count. */
export function ageFor(seconds) {
    if (seconds === null || seconds === undefined || seconds < 0) { return { key: 'statusPage.never', args: {} }; }
    if (seconds < 60) { return { key: 'statusPage.checkedJustNow', args: {} }; }
    // One of each has its own sentence: "1 days ago" read as broken.
    const unit = seconds < 3600 ? [60, 'statusPage.checkedMinute', 'statusPage.checkedMinutes']
        : (seconds < 86400 ? [3600, 'statusPage.checkedHour', 'statusPage.checkedHours'] : [86400, 'statusPage.checkedDay', 'statusPage.checkedDays']);
    const count = Math.floor(seconds / unit[0]);
    return { key: count === 1 ? unit[1] : unit[2], args: { count: count } };
}

/**
 * The click-by-click steps for a firewall rule the admin prompt couldn't add: a list of [key, args]. Windows gets
 * steps only; nobody is asked to paste a command there.
 */
export function firewallSteps(steps) {
    if (!steps || !steps.Kind) { return []; }
    const kind = steps.Kind === 'windows' && steps.Add === false ? 'windowsDelete' : steps.Kind;
    const counts = { windows: 8, windowsDelete: 2, 'windows-blocks': 3, 'windows-blocks-restore': 1, ufw: 2, firewalld: 2 };
    const n = counts[kind] || 0;
    const args = { name: steps.Name || '', ports: steps.Ports || '', protocol: steps.Protocol || '', program: steps.Program || '', profiles: steps.Profiles || '' };
    const lines = [];
    for (let i = 1; i <= n; i++) { lines.push(['firewall.steps.' + kind + '.' + i, args]); }
    return lines;
}

/** The phone test's status by name, whether the server sent the enum as a name or a number. */
export function phoneStatus(value) {
    if (typeof value === 'number') { return PHONE_STATUSES[value] || 'None'; }
    return PHONE_STATUSES.indexOf(value) !== -1 ? value : 'None';
}

/** The key for what "it didn't work from my phone" did (already_tried to phone.alreadyTried). */
export function phoneRetryKey(outcome) {
    return 'phone.' + String(outcome || 'not_now').replace(/_([a-z])/g, function (all, c) { return c.toUpperCase(); });
}

/** The key for the router step's outcome. A manual one ("manual_NoRouter") gives its reason's words. */
export function routerKey(outcome) {
    const s = String(outcome || '');
    if (!s) { return ''; }
    return 'router.' + (s.indexOf('manual_') === 0 ? s.slice('manual_'.length) : s);
}

/** The words a Jellyfin setting goes by (network.KnownProxies to setting.network.KnownProxies). */
export function settingKey(key) {
    return 'setting.' + String(key || '');
}

/** A line about something playing or running before the restart. */
export function liveLine(item) {
    const i = item || {};
    if (i.Kind === 'playback') {
        return { key: 'setup.restart.playing', args: { who: i.Who || '', what: i.What || '' }, safe: !!i.SafeToRestart };
    }
    return { key: 'setup.restart.activity', args: { what: i.What || i.Kind || '', source: i.Source || '' }, safe: !!i.SafeToRestart };
}

/** The run's steps for the progress list: each with done, now or next. */
export function runSteps(state) {
    const s = state || {};
    const done = s.Done || [];
    const now = (s.Runner || {}).Step || '';
    return STEP_ORDER.map(function (step) {
        return { step: step, mark: done.indexOf(step) !== -1 ? 'done' : (step === now ? 'now' : 'next') };
    });
}

/** The router values as lines to copy. */
export function routerLines(router) {
    const r = router || {};
    const lines = [];
    if (r.ExternalPort) { lines.push({ key: 'router.external', args: { port: r.ExternalPort } }); }
    if (r.InternalPort) { lines.push({ key: 'router.internal', args: { port: r.InternalPort } }); }
    if (r.ServerAddress) { lines.push({ key: 'router.server', args: { address: r.ServerAddress } }); }
    if (r.Protocol) { lines.push({ key: 'router.protocol', args: { protocol: r.Protocol } }); }
    return lines;
}

/** An image URL for an SVG the server drew. A data: URL, so there is nothing to revoke and no script runs in an img. */
// One "Needs attention" item's words. The Docker form of the update names the image to pull.
export function attentionLine(item) {
    const values = (item && item.Values) || {};
    const id = (item && item.Id) || '';
    if (id === 'jellyfin_update' && values.image) {
        return { key: 'attention.jellyfin_update_docker', args: values };
    }
    return { key: 'attention.' + id, args: values };
}

// Only GitHub's release page is linked; the server checks it too.
export function safeReleaseUrl(url) {
    return typeof url === 'string' && url.indexOf('https://github.com/') === 0 ? url : '';
}

// A plugin's port request on the status page: its words and which button it gets.
export function grantLine(g) {
    const range = g.FirstPort === g.LastPort ? String(g.FirstPort) : g.FirstPort + '-' + g.LastPort;
    let stateKey = 'ports.state.pending';
    if (g.State === 'approved') {
        if (g.Outcome === 'open' && g.Open) { stateKey = 'ports.state.open'; }
        else if (g.Outcome === 'manual') { stateKey = 'ports.state.manual'; }
        else if (g.Outcome === 'closed' || g.Outcome === 'waiting') { stateKey = 'ports.state.closed'; }
        else { stateKey = 'ports.state.failed'; }
    }
    if (g.Closing) { stateKey = 'ports.state.closing'; }
    // Whether it reaches the internet is part of what the admin approves (a firewall-only range stays on this computer).
    const reachKey = g.NeedsRouterForward ? 'ports.reach.internet' : 'ports.reach.local';
    return {
        key: 'ports.line',
        args: { plugin: g.PluginId, protocol: String(g.Protocol || '').toUpperCase(), range: range, purpose: g.Purpose },
        reachKey: reachKey,
        stateKey: stateKey,
        action: g.State === 'approved' ? 'revoke' : 'approve'
    };
}

export function svgDataUrl(svg) {
    return 'data:image/svg+xml;charset=utf-8,' + encodeURIComponent(String(svg || ''));
}

// ---------------------------------------------------------------- the controller

/**
 * env: { win, doc, apiClient, storage, formatTime }. Everything the page touches comes through it, so a test can
 * stand in for the browser. Returns an object with load() and the table, for the tests.
 */
export function createController(view, env) {
    const win = env.win;
    const doc = env.doc;
    const apiClient = env.apiClient;
    const formatTime = env.formatTime || function (iso) { return new Date(iso).toLocaleString(undefined, { dateStyle: 'medium', timeStyle: 'short' }); };

    const ui = {
        changingKey: false,
        changingName: false,
        popup: null,
        popupTimer: null,
        popupWasOpen: false,
        autoRetry: false,
        busy: false,
        checkSeq: 0,
        checkTimer: null,
        lastStep: '',
        lastFocus: '',
        acting: false,
        busyLine: false,
        moving: false,
        checking: false,
        prompting: false,
        pollTimer: null,
        phoneTimer: null,
        restartWait: null,
        removing: false,
        removePlan: null,
        phoneLink: false,
        phoneRetry: '',
        phoneTryPort: null,
        addressQr: false
    };
    let state = null;
    let status = null;
    let health = null;
    let table = {};
    let language = 'en';
    let shown = false;

    // The two message lines and the public-network box are moved next to the button that caused them. A list that is
    // rebuilt takes them with it, and then a lookup by id finds nothing: every later action threw, and a success
    // showed "Couldn't reach Jellyfin". So they are held here, and homeMessages() puts them back before a rebuild.
    const kept = {};
    ['th-notice', 'th-error', 'th-public'].forEach(function (id) { kept[id] = view.querySelector('#' + id); });
    const keptHome = { 'th-notice': 'th-done-name', 'th-error': 'th-notice', 'th-public': 'th-findings' };

    const $ = function (id) { return kept[id] || view.querySelector('#' + id); };

    function homeMessages() {
        ['th-notice', 'th-error', 'th-public'].forEach(function (id) {
            const node = kept[id];
            const home = $(keptHome[id]);
            if (node && home && home.insertAdjacentElement && node.previousElementSibling !== home) { home.insertAdjacentElement('afterend', node); }
        });
    }

    // ------------------------------------------------------------ text

    function has(key) { return Object.prototype.hasOwnProperty.call(table, key); }

    function t(key, args) {
        if (has(key)) { return format(table[key], args); }
        if (Object.prototype.hasOwnProperty.call(FALLBACK, key)) { return format(FALLBACK[key], args); }
        return FALLBACK['page.generic'];
    }

    function setText(id, text) {
        const el = $(id);
        el.textContent = text;
        return el;
    }

    function show(id, visible) {
        $(id).hidden = !visible;
    }

    // The fixed text is already English in the markup. This only swaps in the loaded language, and leaves an element
    // alone when the table has no sentence for it.
    function applyStatic() {
        const nodes = view.querySelectorAll('[data-i18n]');
        for (let i = 0; i < nodes.length; i++) {
            const key = nodes[i].getAttribute('data-i18n');
            if (has(key)) {
                nodes[i].textContent = table[key];
            }
        }
    }

    // ------------------------------------------------------------ calls

    function call(method, path, body) {
        const req = { type: method, url: apiClient.getUrl('Trailhead/' + path), dataType: 'json', headers: { 'Accept-Language': language } };
        if (body !== undefined) {
            req.data = JSON.stringify(body);
            req.contentType = 'application/json';
        }
        return apiClient.ajax(req).catch(function (err) { return Promise.reject(toApiError(err)); });
    }

    // The QR codes come back as SVG text, drawn by the server.
    function callText(path) {
        const req = { type: 'GET', url: apiClient.getUrl('Trailhead/' + path), dataType: 'text', headers: { 'Accept-Language': language } };
        return apiClient.ajax(req).catch(function (err) { return Promise.reject(toApiError(err)); });
    }

    function fail(err) {
        const key = errorKey(err && err.code, err && err.status);
        const el = setText('th-error', t(key));
        el.hidden = false;
        place(el);
    }

    // A button that is still on screen. offsetParent is null for one inside a hidden box.
    function onScreen(node) {
        return !!node && node.isConnected !== false && !node.hidden && node.offsetParent !== null;
    }

    function within(node, ancestor) {
        for (let n = node; n; n = n.parentNode) {
            if (n === ancestor) { return true; }
        }
        return false;
    }

    // A message goes under the row of the button that caused it, not at the top of the page out of sight. When that
    // button was rebuilt away (Trust, Close these), it goes where the item was: at the top of "Needs attention".
    function place(node) {
        const anchor = ui.anchor;
        if (within(anchor, node)) {
            // The button is inside the box being placed (Try again in the public-network box): it is already there.
        } else if (onScreen(anchor) && anchor.parentNode) {
            const row = anchor.parentNode.className && String(anchor.parentNode.className).indexOf('th-row') !== -1 ? anchor.parentNode : anchor;
            if (row.insertAdjacentElement) { row.insertAdjacentElement('afterend', node); }
        } else if (ui.fromAttention && onScreen($('th-attention')) && $('th-heading-attention').insertAdjacentElement) {
            $('th-heading-attention').insertAdjacentElement('afterend', node);
        }
        if (node.scrollIntoView) { node.scrollIntoView({ block: 'nearest' }); }
    }

    function clearMessages() {
        show('th-error', false);
        show('th-notice', false);
    }

    // The steps, when there are any, go under the sentence as a numbered list.
    function notice(text, steps) {
        const node = setText('th-notice', text);
        node.hidden = !text;
        if (text && steps && steps.length) {
            const ol = el('ol', undefined, 'th-steps');
            steps.forEach(function (line) { ol.appendChild(el('li', line)); });
            node.appendChild(ol);
        }
        if (text) { place(node); }
    }

    // ------------------------------------------------------------ drawing

    function fillParents() {
        const select = $('th-parent');
        const parents = (state && state.Parents) || [];
        const wanted = parents.map(function (p) { return p.Name; }).join('|');
        if (select.getAttribute('data-parents') === wanted) {
            return;
        }
        select.textContent = '';
        let chosen = '';
        parents.forEach(function (p) {
            const option = doc.createElement('option');
            option.value = p.Name;
            option.textContent = p.Name;
            select.appendChild(option);
            if (p.IsDefault && !chosen) { chosen = p.Name; }
        });
        select.setAttribute('data-parents', wanted);
        select.value = chosen || (parents[0] && parents[0].Name) || '';
    }

    function render() {
        if (!state) { return; }
        const vm = viewFor(state, ui);
        show('th-loading', false);

        const status = statusFor(state, formatTime);
        const statusEl = setText('th-status', t(status.key, status.args));
        statusEl.className = 'th-status th-' + status.tone;
        // After setup the status page has its own lines; a green "Certificate issued" above a red problem misled.
        statusEl.hidden = ['dynu', 'name', 'start'].indexOf(currentPhase()) === -1;

        show('th-done-key', vm.keyLine);
        show('th-done-name', !!vm.nameLine);
        if (vm.nameLine) { setText('th-done-name-text', t('name.current', { name: vm.nameLine })); }

        // "Step N of 4" belongs to the first setup only. Changing the key or the name later isn't step 1 or 2 of anything.
        const firstSetup = !state.Hostname;
        ['dynu', 'name', 'start', 'run'].forEach(function (id, i) {
            setText('th-count-' + id, t('setup.stepCount', { n: i + 1, total: 4 }));
        });
        show('th-count-dynu', firstSetup);
        show('th-count-name', firstSetup);

        show('th-step-dynu', vm.step === 'dynu');
        show('th-reenter', vm.reenter);
        show('th-key-cancel', vm.canCancelKey);
        show('th-step-name', vm.step === 'name');
        show('th-rename-note', vm.renameNote);
        show('th-name-cancel', vm.canCancelName);
        if (vm.step === 'name') { fillParents(); }
        updateWait();
        renderWizard();
    }

    // ------------------------------------------------------------ the wizard after the name

    function el(tag, text, className) {
        const node = doc.createElement(tag);
        if (text !== undefined) { node.textContent = text; }
        if (className) { node.className = className; }
        return node;
    }

    function fillList(id, lines) {
        const list = $(id);
        homeMessages();
        list.textContent = '';
        lines.forEach(function (line) { list.appendChild(typeof line === 'string' ? el('li', line) : line); });
        return lines.length;
    }

    // A key the table has, or the fallback key's words: a code never reaches the screen.
    function tOr(key, fallbackKey, args) {
        return has(key) ? t(key, args) : t(fallbackKey, args);
    }

    function currentPhase() {
        return phaseFor(state, ui);
    }

    function renderWizard() {
        const phase = currentPhase();
        const question = phase === 'question' ? ((state.Runner || {}).Question || '') : '';
        Object.keys(PHASE_SECTIONS).forEach(function (p) {
            if (p !== 'dynu' && p !== 'name') { show(PHASE_SECTIONS[p][0], p === phase); }
        });
        Object.keys(QUESTION_SECTIONS).forEach(function (q) { show(QUESTION_SECTIONS[q][0], q === question); });
        show('th-intro', phase === 'dynu' || phase === 'name' || phase === 'start');

        // Answers the page doesn't know get the generic words, not a blank page.
        if (phase === 'question' && !QUESTION_SECTIONS[question]) { notice(t('page.generic')); }

        const findings = (phase === 'run' || phase === 'question' || phase === 'stopped') && state.Check ? findingsFor(state.Check) : [];
        show('th-findings', findings.length > 0);
        fillList('th-findings-list', findings.map(function (f) { return t(f.key, f.args); }));

        if (phase === 'run') { renderRun(); }
        if (phase === 'question') { renderQuestion(question); }
        if (phase === 'restart') { renderRestart(); }
        if (phase === 'interrupted') { renderInterrupted(); }
        if (phase === 'stopped') { renderStopped(); }
        if (phase === 'status') { renderStatus(); }
        renderPublic(phase);

        // After Remove the result stays on screen while Jellyfin restarts.
        if (phase === 'remove' && ui.restartWait) {
            show('th-restart', true);
            renderRestart();
        }

        const focusKey = phase + ':' + question;
        if (focusKey !== ui.lastFocus) {
            ui.lastFocus = focusKey;
            const pair = question ? QUESTION_SECTIONS[question] : PHASE_SECTIONS[phase];
            const heading = pair ? $(pair[1]) : null;
            if (heading && heading.focus && phase !== 'run') { heading.focus(); }
        }
    }

    function renderRun() {
        const r = state.Runner || {};
        fillList('th-run-list', runSteps(state).map(function (s) {
            const name = tOr('setup.step.' + s.step, 'page.generic');
            const key = s.mark === 'done' ? 'setup.stepDone' : (s.mark === 'now' ? 'setup.stepNow' : 'setup.stepNext');
            return el('li', t(key, { step: name }), s.mark === 'now' ? 'th-status' : (s.mark === 'next' ? 'th-muted' : ''));
        }));
        setText('th-run-now', r.Step ? tOr('setup.step.' + r.Step, 'page.generic') : '');
        // The router step also adds the firewall rule, which may need the admin prompt on the server. Only a Windows
        // server reports a network profile, so only there does the sentence name Windows.
        const hint = $('th-run-hint');
        const windows = !!state.Check && String(state.Check.WindowsProfile || 'Unknown') !== 'Unknown';
        hint.textContent = r.Step === 'Router' ? t(windows ? 'setup.routerPrompt' : 'setup.routerPromptOther') : '';
        hint.hidden = !hint.textContent;
        const c = r.Certificate;
        const progress = $('th-cert-progress');
        if (c && r.Step === 'Certificate') {
            progress.textContent = certificateLines(c).map(function (l) { return t(l[0], l[1]); }).join(' ');
            progress.hidden = false;
        } else {
            progress.hidden = true;
        }
    }

    function renderQuestion(question) {
        if (question === 'proxy') {
            const signs = (state.Check && state.Check.ProxySigns) || [];
            fillList('th-proxy-signs', signs.filter(function (s) { return has('proxySign.' + s); }).map(function (s) { return t('proxySign.' + s); }));
            // The button names the one address it trusts, and sends it back: the server refuses any other.
            const address = (state.Check && state.Check.UntrustedProxy) || '';
            const untrusted = signs.indexOf('untrusted_proxy') !== -1 && !!address;
            if (untrusted) {
                const btn = $('th-proxy-trust');
                const label = (btn.querySelector && btn.querySelector('span')) || btn;
                label.textContent = t('question.proxy.trust', { address: address });
                setText('th-proxy-trust-hint', t('question.proxy.trustHint', { address: address }));
            }
            show('th-proxy-trust', untrusted);
            show('th-proxy-trust-hint', untrusted);
        }
        if (question === 'docker_subnet') {
            const field = $('th-docker-subnet');
            if (!field.value && state.SuggestedSubnet) { field.value = state.SuggestedSubnet; }
        }
    }

    function renderRestart() {
        const wait = ui.restartWait;
        const live = (state.Runner && state.Runner.Live) || (wait && wait.live) || [];
        if (wait && !wait.live && live.length) { wait.live = live; }
        fillList('th-restart-list', live.map(function (item) {
            const line = liveLine(item);
            return t(line.key, line.args) + (line.safe ? ' (' + t('setup.restart.safe') + ')' : '');
        }));
        show('th-restart-live', live.length > 0);
        let text = '';
        if (wait && wait.polls >= RESTART_SLOW_POLLS) {
            text = t('setup.restart.slow');
        } else if (wait && wait.sawDown) {
            text = t(wait.back ? 'setup.restart.back' : 'setup.restart.waiting');
        }
        setText('th-restart-wait', text);
    }

    function renderInterrupted() {
        const r = state.Runner || {};
        const step = r.Next || r.LastSafe || '';
        setText('th-interrupted-text', t('setup.interrupted', { step: tOr('setup.step.' + step, 'setup.step.Check') }));
    }

    function renderStopped() {
        const keys = stopKeys(((state.Runner || {}).Outcome || {}).Reason);
        setText('th-stopped-text', tOr(keys.key, 'stop.failed'));
        const detail = $('th-stopped-detail');
        if (keys.detail && has(keys.detail)) {
            detail.textContent = t('stop.why', { why: t(keys.detail) });
            detail.hidden = false;
        } else {
            detail.hidden = true;
        }
        // CGNAT: nothing further to set up, so the button only checks again.
        setText('th-stopped-retry', t(keys.cgnat ? 'stop.checkAgain' : 'setup.continue'));
    }

    // One button on a Windows network marked Public. Not during the run: the rule needs the listener's port.
    // On the status page the button is the attention item's; this box only carries a command to run by hand.
    function renderPublic(phase) {
        const wanted = phase === 'stopped' && !!state.Check && !!state.Check.CanAllowOnPublic && (state.Done || []).indexOf('Certificate') !== -1;
        show('th-public', wanted || !$('th-public-manual').hidden && phase === 'status');
        show('th-allow-public', phase !== 'status');
        show('th-public-retry', !ui.prompting);
    }

    function renderStatus() {
        if (!status) {
            loadStatus();
            return;
        }

        const view = statusState(status, health);
        const endEl = setText('th-end', t(view.key));
        endEl.className = 'th-status th-' + view.tone;
        // One sentence for why, with the VPN line added only where nothing outside could connect.
        let why = view.reason ? reasonText(view.reason) : '';
        const vpnFact = view.reason && view.reason.check && view.reason.check.Id === 'outside' && view.reason.check.Facts && view.reason.check.Facts.vpn === '1';
        if (why && (vpnFact || (!view.reason.check && vpnHintFor(status, state && state.Check)))) { why += ' ' + t('home.vpn'); }
        const reason = $('th-end-reason');
        reason.hidden = !why;
        reason.textContent = why;
        // While a move runs (this page's, a reload's, another tab's or the health run's) its button isn't offered again.
        const fixShown = !!view.fix && !(ui.moving && view.fix.kind === 'move_port') && !promptBlocks(view.fix.kind);
        show('th-end-fix', fixShown);
        // The fix is Run checks now itself: the one in the details would be the same button twice (owner's test).
        show('th-run-checks', !(fixShown && view.fix.kind === 'check_now'));
        if (fixShown) {
            setText('th-end-fix-text', t(view.fix.key, view.fix.args));
            $('th-end-fix-button').setAttribute('data-fix', view.fix.kind);
        }

        // The address is shown even before it works, marked as not yet, or people used the domain name above, which
        // has no port (owner's test). Not while another server answers it: that address reaches the other server.
        // Nor before the router is set up: the outside port isn't decided yet.
        const noAddressYet = (!!view.fix && view.fix.kind === 'move_port') || status.EndReason === 'port_taken' || status.EndReason === 'router_later';
        const addressShown = view.address || (!!status.Address && !noAddressYet);
        show('th-address-box', addressShown);
        show('th-address-note', addressShown && !view.address);
        show('th-address-open', view.address);
        show('th-address-qr-show', view.address);
        if (!view.address && ui.addressQr) {
            // A QR code of an address that stopped working is taken away, and its button starts over.
            ui.addressQr = false;
            show('th-address-qr', false);
            setText('th-address-qr-show', t('statusPage.showQr'));
        }
        if (addressShown) {
            setText('th-address', status.Address);
            $('th-address-open').setAttribute('href', status.Address);
        }

        const age = ageFor(status.LastHealthAgeSeconds);
        // A check going on (this page's, a reload's, the ten-minute task's) says so, and isn't offered again.
        const checked = ui.checking
            ? setText('th-checked', t('statusPage.checking'))
            : setText('th-checked', t(age.key, age.args) + (status.HealthStale && status.LastHealth ? ' ' + t('statusPage.stale') : ''));
        checked.className = !ui.checking && status.HealthStale && status.LastHealth ? 'th-warn' : '';
        if (ui.checking) {
            show('th-run-checks', false);
            if (fixShown && view.fix.kind === 'check_now') { show('th-end-fix', false); }
        }
        setText('th-cert', status.CertificateExpires ? t('statusPage.certificate', { date: formatTime(status.CertificateExpires) }) : t('statusPage.noCertificate'));
        show('th-test-certs', status.TestCertificates === true);
        const r = status.Router;
        show('th-router-line', !!(r && r.ExternalPort && r.InternalPort));
        if (r && r.ExternalPort && r.InternalPort) {
            setText('th-router-line', r.ServerAddress
                ? t('statusPage.router', { external: r.ExternalPort, address: r.ServerAddress, internal: r.InternalPort })
                : t('statusPage.routerNoAddress', { external: r.ExternalPort, internal: r.InternalPort }));
        }
        fillList('th-problems-list', view.others.map(function (c) { return reasonText({ key: 'problem.' + c.Id + '.' + c.Code, args: Object.assign({}, c.Facts || {}), check: c }); }));

        // Not while another server has the port: the phone would reach that server, and the fix above is the way on.
        const phoneWanted = status.EndState === 'works_at_home' && status.EndReason !== 'router_later' && status.EndReason !== 'port_taken';
        show('th-phone', phoneWanted || ui.phoneLink);

        renderAttention();
        show('th-public-note', !!status.ShowPublicNote);

        renderDrift();
        show('th-journal', !!status.JournalDamaged);

        const docker = !!status.DockerPorts;
        show('th-router', !!status.Router && !docker);
        if (status.Router && !docker) {
            const key = routerKey(status.RouterOutcome);
            setText('th-router-text', key && has(key) ? t(key, { port: status.Router.ExternalPort }) : t('router.manual'));
            drawRouterValues();
            // Folded when the router took the forward; open when the admin has to add it.
            if (!ui.routerFoldSet) {
                $('th-router').open = !(status.RouterOutcome === 'Mapped' || status.RouterOutcome === 'MappedWithLease' || status.RouterOutcome === 'AlreadyForwarded');
                ui.routerFoldSet = true;
            }
            renderGuide();
        }
        show('th-docker', docker);
        if (docker) { setText('th-docker-ports', status.DockerPorts); }
        renderFirewall(status.FirewallOutcome, status.FirewallSteps, status.FirewallCommand);

        $('th-check-outside').checked = status.OutsideCheckAllowed !== false;
        $('th-check-update').checked = status.UpdateCheckAllowed !== false;
        renderPorts();
    }

    // Setup's firewall rule when neither Trailhead nor the admin prompt could add it: why, the steps, Try again, and
    // on Linux the exact command folded away for server admins.
    function renderFirewall(outcome, steps, command) {
        const wanted = (outcome === 'Manual' || outcome === 'Declined' || outcome === 'Failed') && !!(steps || command);
        show('th-firewall', wanted);
        if (!wanted) { return; }
        setText('th-firewall-text', t('firewall.' + outcome));
        const list = $('th-firewall-steps');
        homeMessages();
        list.textContent = '';
        firewallSteps(steps).forEach(function (s) { list.appendChild(el('li', stepLine(s))); });
        show('th-firewall-admin', !!command);
        if (command) { setText('th-firewall-command', command); }
        show('th-firewall-retry', !ui.prompting);
    }

    // Fixes that open the admin prompt on the server. While one is open (a reload, another tab) they aren't offered:
    // a second press would stack a second prompt behind the first.
    const PROMPT_FIXES = ['allow_public', 'remove_blocks', 'follow_edge'];
    function promptBlocks(kind) {
        return ui.prompting && PROMPT_FIXES.indexOf(kind) !== -1;
    }

    // A silent rule answers at once; a prompt waits for someone at the server. Only then is it worth saying.
    function promptHint() {
        const timer = win.setTimeout(function () { notice(t('firewall.prompt')); }, 800);
        return function () { win.clearTimeout(timer); show('th-notice', false); };
    }

    function retryFirewall() {
        return act(function () {
            const done = promptHint();
            return call('POST', 'firewall/retry').then(function (res) {
                done();
                const outcome = (res && res.Outcome) || '';
                if (status) {
                    status.FirewallOutcome = outcome;
                    status.FirewallSteps = res && res.Steps;
                    status.FirewallCommand = res && res.Command;
                }
                renderFirewall(outcome, res && res.Steps, res && res.Command);
                notice(outcome === 'Added' || outcome === 'AlreadyOpen' ? t('firewall.Added') : '');
            }, function (err) { done(); return Promise.reject(err); });
        });
    }

    // A Jellyfin custom element (emby-button, emby-checkbox), created with is: so Jellyfin upgrades it; setting the
    // attribute afterwards never does. Jellyfin's custom-elements polyfill replaces createElement with the old form,
    // (name, 'is-name'), and lower-cases the second argument: the options object threw "toLowerCase is not a
    // function", so every list with a button (the attention box, Remove, alternatives) failed to draw. The owner's
    // console showed it; the page had been saying "Couldn't reach Jellyfin" for it. A browser without the polyfill
    // takes the options object.
    function custom(tag, is) {
        let node;
        try {
            node = doc.createElement(tag, { is: is });
        } catch (e) {
            node = doc.createElement(tag, is);
        }
        node.setAttribute('is', is);
        return node;
    }

    function button(text, onClick, primary) {
        const b = custom('button', 'emby-button');
        b.className = 'raised emby-button' + (primary ? ' button-submit' : '');
        b.setAttribute('type', 'button');
        b.appendChild(el('span', text));
        b.addEventListener('click', function (e) {
            ui.clicked = b;
            return onClick(e);
        });
        return b;
    }

    // One box. A fix button where the page can fix it; Dismiss for the rest, until the fact behind it changes.
    function renderAttention() {
        const items = ((status && status.Attention) || []).filter(function (i) { return has(attentionLine(i).key) || has('attention.' + i.Id); });
        const list = $('th-attention-list');
        homeMessages();
        list.textContent = '';
        items.forEach(function (item) {
            const line = attentionLine(item);
            const li = el('li');
            li.appendChild(el('p', tOr(line.key, 'attention.' + item.Id, line.args)));
            const url = item.Id === 'jellyfin_update' ? safeReleaseUrl(line.args.url) : '';
            if (url) {
                const a = el('a', t('attention.jellyfin_update_link'));
                a.setAttribute('href', url);
                a.setAttribute('target', '_blank');
                a.setAttribute('rel', 'noopener noreferrer');
                li.appendChild(a);
            }
            const row = el('div', undefined, 'th-row');
            if (item.Fix && has('attention.fix.' + item.Fix) && !promptBlocks(item.Fix)) {
                row.appendChild(button(t('attention.fix.' + item.Fix, item.Values || {}), function () { fix(item.Fix, item); }, true));
            }
            row.appendChild(button(t('attention.dismiss'), function () { dismiss(item); }));
            li.appendChild(row);
            list.appendChild(li);
        });
        show('th-attention', items.length > 0);
    }

    function renderPorts() {
        const ports = ui.ports;
        show('th-ports', !!ports);
        if (!ports) { return; }
        $('th-ports-auto').checked = !!ports.AutoApprove;
        const grants = ports.Grants || [];
        const list = $('th-ports-list');
        homeMessages();
        list.textContent = '';
        grants.forEach(function (g) {
            const line = grantLine(g);
            const li = el('li');
            li.appendChild(el('p', t(line.key, Object.assign({ reach: t(line.reachKey) }, line.args)) + ' ' + t(line.stateKey)));
            if (g.Steps) {
                const ol = el('ol', undefined, 'th-steps');
                firewallSteps(g.Steps).forEach(function (s) { ol.appendChild(el('li', t(s[0], s[1]))); });
                li.appendChild(ol);
            }
            // Only Linux sends the command, and only for server admins.
            if (g.Command) { li.appendChild(el('pre', g.Command, 'th-code')); }
            const row = el('div', undefined, 'th-row');
            row.appendChild(button(t('ports.' + line.action), function () { portAction(line.action, g.Key); }, line.action === 'approve'));
            li.appendChild(row);
            list.appendChild(li);
        });
        show('th-ports-none', grants.length === 0);
    }

    // The router guide: matched from the router's own answer, or picked. Loaded once per pick.
    function renderGuide() {
        const pick = ui.guidePick || '';
        if (ui.guideFor !== pick && !ui.guideLoading) {
            ui.guideLoading = true;
            call('GET', 'router/guide' + (pick ? '?key=' + encodeURIComponent(pick) : '')).then(function (res) {
                ui.guide = res || null;
                ui.guideFor = pick;
                ui.guideLoading = false;
                drawGuide();
            }, function () {
                ui.guideLoading = false;
                ui.guideFor = pick;
                ui.guide = null;
                drawGuide();
            });
            return;
        }
        drawGuide();
    }

    // The one list of the forward's values. The guide's own field list repeated all of it but the service name, so
    // that name is added here and the guide refers to this list.
    function routerValueLines() {
        const lines = routerLines(status && status.Router).map(function (l) { return t(l.key, l.args); });
        const guide = ui.guide && ui.guide.Guide;
        ((guide && guide.Fields) || []).filter(function (f) { return f.Key === 'guide.field.service' && has(f.Key); }).forEach(function (f) {
            lines.push(t('guide.field.service') + ': ' + f.Value);
        });
        return lines;
    }

    function drawRouterValues() {
        fillList('th-router-values', routerValueLines());
    }

    function drawGuide() {
        const res = ui.guide;
        const guide = res && res.Guide;
        show('th-guide', !!guide);
        drawRouterValues();
        // The guide's steps already say to reserve the address. Said twice, it read as two jobs.
        const reserved = !!guide && (guide.Steps || []).some(function (s) { return (s.Key === 'guide.step.reserve' || s.Key === 'guide.step.reserveGeneric') && has(s.Key); });
        show('th-router-reservation', !reserved);
        if (!guide) { return; }
        const select = $('th-guide-pick');
        const choices = res.Choices || [];
        const wanted = choices.map(function (c) { return c.Key; }).join('|');
        if (select.getAttribute('data-choices') !== wanted) {
            select.textContent = '';
            const other = doc.createElement('option');
            other.value = '_default';
            other.textContent = t('guide.other');
            select.appendChild(other);
            choices.forEach(function (c) {
                const option = doc.createElement('option');
                option.value = c.Key;
                option.textContent = c.Name;
                select.appendChild(option);
            });
            select.setAttribute('data-choices', wanted);
        }
        select.value = guide.IsGeneric ? '_default' : guide.Key;
        const matched = $('th-guide-matched');
        matched.hidden = !(res.Matched && !guide.IsGeneric && !ui.guidePick);
        matched.textContent = matched.hidden ? '' : t('guide.matched', { name: guide.Name });
        // The server sends each step's whole text key (RouterGuides.StepKeys, "guide.step.path"). The page used to add
        // "guide.step." again, found no such text and drew no steps at all: the owner saw only the router's note.
        fillList('th-guide-steps', (guide.Steps || []).filter(function (s) { return /^guide\.step\./.test(s.Key) && has(s.Key); }).map(function (s) { return t(s.Key, s.Values || {}); }));
        const note = $('th-guide-note');
        note.hidden = !guide.Note;
        note.textContent = guide.Note || '';
        const source = typeof guide.Source === 'string' && guide.Source.indexOf('https://') === 0 ? guide.Source : '';
        show('th-guide-source-box', !!source);
        if (source) { $('th-guide-source').setAttribute('href', source); }
    }

    // The page's own words for a reason: problem.* for a health check (never the dashboard's alert.* text, which sends
    // the reader to this very page), home.* for how setup ended.
    function reasonText(r) {
        const args = Object.assign({}, r.args || {});
        if (args.reason !== undefined && r.check && r.check.Id === 'listener') {
            args.reason = tOr('gate.reason.' + args.reason, 'gate.reason.other');
        }
        if (args.expires) { args.expires = formatTime(args.expires); }
        if (r.check) { return tOr(r.key, 'problem.other', args); }
        return has(r.key) ? t(r.key, args) : '';
    }

    function renderDrift() {
        const items = ((status && status.Drift) || []).filter(function (d) { return d.State === 'Changed' || d.State === 'SavedNotInEffect'; });
        const changed = items.filter(function (d) { return d.State === 'Changed'; });
        const waiting = items.filter(function (d) { return d.State === 'SavedNotInEffect'; });
        const list = $('th-drift-list');
        homeMessages();
        list.textContent = '';
        changed.forEach(function (d) {
            const li = el('li');
            const setting = tOr(settingKey(d.Key), 'setting.other');
            li.appendChild(el('p', t('drift.Changed', { setting: setting })));
            const row = el('div', undefined, 'th-row');
            row.appendChild(button(t('drift.putBack'), function () { putBack(d.Key, setting); }));
            li.appendChild(row);
            list.appendChild(li);
        });
        // Settings waiting for a restart get one line and one button, never a restart on its own. A per-setting line
        // above the general one said the same thing twice.
        const line = waiting.length === 1
            ? t('drift.SavedNotInEffect', { setting: tOr(settingKey(waiting[0].Key), 'setting.other') })
            : t('restart.needed');
        setText('th-restart-line', line);
        // When the status line's one fix is already Restart, a second Restart button here is the same button twice; the line stays.
        const restartFix = !!(statusState(status, health).fix && statusState(status, health).fix.kind === 'restart');
        show('th-restart-box', waiting.length > 0);
        show('th-restart-now', !restartFix);
        show('th-drift', items.length > 0);
    }

    // ------------------------------------------------------------ the wizard's calls

    function act(work, onRefused) {
        if (ui.acting) {
            if (onRefused) { onRefused(); }
            return Promise.resolve();
        }
        ui.acting = true;
        const btn = ui.clicked || null;
        ui.clicked = null;
        ui.anchor = btn;
        ui.fromAttention = within(btn, $('th-attention-list'));
        clearMessages();
        if (btn) {
            btn.disabled = true;
            btn.setAttribute('aria-busy', 'true');
        }
        // A disabled button alone looked like nothing happened (owner's test: "Use port 8443" just sat there). After a
        // moment a line says it's working, unless the work has already said something itself.
        const working = win.setTimeout(function () {
            if ($('th-notice').hidden && $('th-error').hidden) { notice(t('page.working')); }
        }, WORKING_AFTER_MS);
        return Promise.resolve().then(work).catch(function (err) {
            // A line that says it's working is wrong once it failed (owner's test: "Moving to port 8443" stayed above
            // the error).
            if (ui.busyLine || (!$('th-notice').hidden && $('th-notice').textContent === t('page.working'))) { show('th-notice', false); }
            ui.busyLine = false;
            if (err instanceof Error) {
                // Calls reject with { status, code }; an Error is a fault in this page. It used to show as "Couldn't
                // reach Jellyfin", which sent the owner looking at the network. The browser reports it as it would an
                // uncaught error, with its stack (the script itself never writes to the console).
                if (typeof win.reportError === 'function') { win.reportError(err); }
                err = { status: -1, code: 'page' };
            }
            fail(err);
            if (onRefused) { onRefused(); }
        }).then(function () {
            win.clearTimeout(working);
            if (!$('th-notice').hidden && $('th-notice').textContent === t('page.working')) { show('th-notice', false); }
            ui.acting = false;
            if (btn) {
                btn.disabled = false;
                if (btn.removeAttribute) { btn.removeAttribute('aria-busy'); }
            }
            keepFocus(btn);
        });
    }

    // Disabling the button for the call dropped keyboard focus on the page body, and a rebuilt list or a button that
    // hid itself leaves it there. The button gets it back when it is still on screen. Otherwise it goes to the
    // message, or else to the heading of the box the button was in. Focus the person moved elsewhere is left alone.
    function keepFocus(btn) {
        const active = doc.activeElement;
        if (!btn || (active && active !== doc.body && active !== btn)) { return; }
        if (onScreen(btn)) {
            if (btn.focus) { btn.focus(); }
            return;
        }
        const message = !$('th-error').hidden ? $('th-error') : (!$('th-notice').hidden ? $('th-notice') : null);
        const target = message || (!$('th-attention').hidden ? $('th-heading-attention') : $('th-heading-status'));
        if (target && target.focus) { target.focus(); }
    }

    function answer(body) {
        return act(function () {
            return call('POST', 'setup/answer', body).then(function () {
                return call('POST', 'setup/run');
            }).then(refresh);
        });
    }

    function runSetup() {
        return act(function () {
            return call('POST', 'setup/run').then(refresh);
        });
    }

    function start() {
        return act(function () {
            return call('POST', 'setup/answer', { FinishRouterLater: !!$('th-router-later').checked }).then(function () {
                return call('POST', 'setup/run');
            }).then(refresh);
        });
    }

    function stopPolling() {
        if (ui.pollTimer !== null) { win.clearTimeout(ui.pollTimer); ui.pollTimer = null; }
    }

    function stopPhone() {
        if (ui.phoneTimer !== null) { win.clearTimeout(ui.phoneTimer); ui.phoneTimer = null; }
    }

    function schedule(ms) {
        stopPolling();
        if (!shown) { return; }
        ui.pollTimer = win.setTimeout(function () {
            ui.pollTimer = null;
            refresh();
        }, ms);
    }

    // One look at GET setup, then whatever the phase asks for next: another look while setup runs or Jellyfin
    // restarts, the status page's data once it has ended.
    function refresh() {
        return call('GET', 'setup').then(function (res) {
            const before = currentPhase();
            state = res;
            const wait = ui.restartWait;
            if (wait) {
                wait.polls++;
                if (wait.sawDown) { wait.back = true; }
                if (!stillRestarting(res, wait)) {
                    ui.restartWait = null;
                    if (wait.removed) {
                        ui.removing = false;
                        ui.removePlan = null;
                        status = null;
                        health = null;
                    }
                }
            } else if (res && res.Runner && res.Runner.State === 'restarting') {
                ui.restartWait = { polls: 0, sawDown: false, back: false, live: res.Runner.Live || null, removed: false };
            }
            if (currentPhase() === 'status' && before !== 'status') { status = null; }
            render();
            const phase = currentPhase();
            if (phase === 'run') { schedule(POLL_MS); }
            if (phase === 'restart') { schedule(RESTART_POLL_MS); }
        }, function (err) {
            if (ui.restartWait) {
                // Jellyfin is down for its restart: expected. Keep asking.
                ui.restartWait.sawDown = true;
                ui.restartWait.polls++;
                render();
                schedule(RESTART_POLL_MS);
                return;
            }
            fail(err);
        });
    }

    // While Jellyfin restarts the page keeps waiting until the run that continues by itself has picked up, so an idle
    // moment between Jellyfin's start and the run isn't shown as "interrupted".
    function stillRestarting(res, wait) {
        const r = (res && res.Runner) || {};
        if (r.State === 'restarting') { return true; }
        if (wait.removed) { return !wait.sawDown && wait.polls < RESUME_GRACE_POLLS; }
        if (r.State === 'running' || r.State === 'waiting' || (r.Outcome && r.Outcome.State)) { return false; }
        if (!res || !res.Interrupted) { return false; }
        return wait.polls < RESUME_GRACE_POLLS + (wait.sawDown ? 0 : RESUME_GRACE_POLLS);
    }

    function loadStatus() {
        if (ui.statusLoading) { return Promise.resolve(); }
        ui.statusLoading = true;
        const healthCall = call('GET', 'health').then(function (res) { return res || null; }, function () { return null; });
        const portsCall = call('GET', 'ports').then(function (res) { return res || null; }, function () { return null; });
        // A move or a check still going after a reload is shown and followed, not offered again (owner's test).
        const moveCall = ui.moving ? Promise.resolve(null) : call('GET', 'setup/move-port').then(function (res) { return res || null; }, function () { return null; });
        return Promise.all([call('GET', 'status'), healthCall, portsCall, moveCall]).then(function (both) {
            status = both[0] || {};
            health = both[1] && both[1].Report;
            ui.ports = both[2];
            ui.statusLoading = false;
            const onStatus = currentPhase() === 'status';
            const moving = onStatus && !!(both[3] && both[3].Running);
            const checking = onStatus && !!(both[1] && both[1].Running);
            if (moving) { ui.moving = true; }
            ui.checking = checking;
            ui.prompting = onStatus && status.FirewallPrompting === true;
            render();
            if (moving) {
                followMove();
            } else if (checking) {
                followChecks();
            } else if (ui.prompting) {
                followPrompt();
            }
            if (currentPhase() === 'status' && status.EndState === 'works_at_home' && !ui.phoneLink) { peekPhone(); }
        }, function (err) {
            ui.statusLoading = false;
            fail(err);
        });
    }

    function reloadStatus() {
        status = null;
        health = null;
        return loadStatus();
    }

    function runChecks() {
        return act(function () {
            const before = $('th-checked').textContent;
            setText('th-checked', t('statusPage.checking'));
            // On a failure "Checking" would stay beside the error.
            // The status reload reports its own failure and leaves no status, so that case is caught here too.
            return call('POST', 'health/run').then(reloadStatus).then(function () {
                if (!status) { setText('th-checked', before); }
            }, function (err) {
                setText('th-checked', before);
                return Promise.reject(err);
            });
        });
    }

    // A check found running when the page loads: say so and wait for it, rather than offer a second one.
    function followChecks() {
        return act(function () {
            ui.checking = true;
            render();
            return waitForChecks(1).then(function () {
                ui.checking = false;
                return reloadStatus();
            }, function (err) {
                ui.checking = false;
                render();
                return Promise.reject(err);
            });
        });
    }

    function waitForChecks(poll) {
        return waitWhile('health', function (res) { return !!(res && res.Running); }, poll);
    }

    // An admin prompt open on the server when the page loads: say so, and offer its buttons again once it's answered.
    function followPrompt() {
        return act(function () {
            notice(t('firewall.prompt'));
            return waitWhile('status', function (res) { return !!(res && res.FirewallPrompting === true); }, 1).then(function () {
                ui.prompting = false;
                show('th-notice', false);
                return reloadStatus();
            }, function (err) {
                ui.prompting = false;
                render();
                return Promise.reject(err);
            });
        });
    }

    // Polls a GET until it no longer says the work is going on, or until the page gives up on it.
    function waitWhile(path, going, poll) {
        return new Promise(function (resolve) { win.setTimeout(resolve, MOVE_POLL_MS); }).then(function () {
            return call('GET', path).then(function (res) {
                if (!going(res) || poll >= MOVE_GIVE_UP_POLLS) { return undefined; }
                return waitWhile(path, going, poll + 1);
            }, function () {
                if (poll >= MOVE_GIVE_UP_POLLS) { return undefined; }
                return waitWhile(path, going, poll + 1);
            });
        });
    }

    function putBack(key, setting) {
        return act(function () {
            return call('POST', 'drift/' + encodeURIComponent(key) + '/restore').then(function () {
                return reloadStatus().then(function () { notice(t('drift.done', { setting: setting })); });
            });
        });
    }

    function stepLine(s) {
        const args = Object.assign({}, s[1]);
        if (args.profiles !== undefined) { args.profiles = tOr('firewall.profiles.' + args.profiles, 'page.generic'); }
        return t(s[0], args);
    }

    // The prompt on the server was declined or couldn't be shown: say what the steps do, then list them. The steps
    // delete rules when Add is false, so "add the firewall rule" would send the admin the wrong way.
    function manualNotice(outcome, steps) {
        const declined = outcome === 'Declined';
        const removing = !!steps && steps.Add === false;
        const key = removing ? (declined ? 'attention.blocksDeclined' : 'attention.blocksManual') : 'firewall.' + (declined ? 'Declined' : 'Manual');
        notice(t(key), firewallSteps(steps).map(stepLine));
    }

    function fix(kind, item) {
        if (kind === 'allow_public') { return allowPublic(); }
        return act(function () {
            if (kind === 'remove_blocks') {
                const done = promptHint();
                return call('POST', 'firewall/remove-blocks').then(function (res) {
                    done();
                    const outcome = (res && res.Outcome) || '';
                    if (outcome === 'Removed') {
                        return reloadStatus().then(function () { notice(t('attention.blocksRemoved')); });
                    }
                    manualNotice(outcome, res && res.Steps);
                    return undefined;
                }, function (err) { done(); return Promise.reject(err); });
            }
            if (kind === 'trust_proxy') {
                const address = (item && item.Values && item.Values.address) || '';
                return call('POST', 'proxy/trust', { Address: address }).then(function () {
                    return reloadStatus().then(function () { notice(t('attention.trusted')); });
                });
            }
            if (kind === 'close_old_forwards') {
                return call('POST', 'router/close-old').then(function (res) {
                    const results = (res && res.Results) || [];
                    const failed = results.some(function (r) { return r.Outcome === 'failed' || r.Outcome === 'no_router' || r.Outcome === 'other_router'; });
                    const path = (ui.guide && ui.guide.Guide && ui.guide.Guide.Path) || t('guide.other');
                    return reloadStatus().then(function () { notice(failed ? t('attention.closeFailed', { path: path }) : t('attention.closed')); });
                });
            }
            if (kind === 'follow_edge') {
                const waited = promptHint();
                return call('POST', 'router/follow-edge').then(function (res) {
                    waited();
                    const fw = res && res.Firewall;
                    if (fw) {
                        return reloadStatus().then(function () { manualNotice(fw.Outcome, fw.Steps); });
                    }
                    return reloadStatus().then(function () { notice(t(res && res.MovedTo ? 'attention.edgeNotFollowed' : 'attention.edgeFollowed')); });
                }, function (err) { waited(); return Promise.reject(err); });
            }
            if (kind === 'close_left_forwards') {
                return call('POST', 'router/close-left').then(function (res) {
                    const left = (res && res.Left) || 0;
                    const path = (ui.guide && ui.guide.Guide && ui.guide.Guide.Path) || t('guide.other');
                    return reloadStatus().then(function () { notice(left > 0 ? t('attention.closeFailed', { path: path }) : t('attention.closed')); });
                });
            }
            return undefined;
        });
    }

    function dismiss(item) {
        return act(function () {
            return call('POST', 'attention/dismiss', { Id: item.Id, Fingerprint: item.Fingerprint }).then(reloadStatus);
        });
    }

    function portAction(action, key) {
        return act(function () {
            return call('POST', 'ports/' + action, { Key: key }).then(function (res) {
                ui.ports = action === 'approve' ? (res && res.Ports) || ui.ports : res || ui.ports;
                renderPorts();
                if (action === 'approve' && res && res.Refused) {
                    notice(t('ports.refused', { reason: tOr('ports.status.' + res.Refused, 'page.generic') }));
                }
            });
        });
    }

    function setAutoApprove() {
        const on = !!$('th-ports-auto').checked;
        // Not saved (another call was running, or this one failed): the box goes back to what the server has.
        const undo = function () { $('th-ports-auto').checked = !on; };
        return act(function () {
            return call('POST', 'ports/auto', { Enabled: on }).then(function (res) {
                ui.ports = res || ui.ports;
                renderPorts();
            });
        }, undo);
    }

    function setChecks() {
        const undo = function () {
            $('th-check-outside').checked = !status || status.OutsideCheckAllowed !== false;
            $('th-check-update').checked = !status || status.UpdateCheckAllowed !== false;
        };
        return act(function () {
            return call('POST', 'settings/checks', { OutsideCheckAllowed: !!$('th-check-outside').checked, UpdateCheckAllowed: !!$('th-check-update').checked }).then(reloadStatus);
        }, undo);
    }

    function publicNoteSeen() {
        return act(function () {
            return call('POST', 'status/public-note-seen').then(function () { show('th-public-note', false); });
        });
    }

    // Another server answers on Trailhead's outside port: move to Trailhead's own. The server checks again first.
    // The move runs in the background and the page asks how it is going: it checks from outside up to four times,
    // a few minutes at worst, too long to hold one request with nothing on screen.
    function movePort() {
        const port = (status && status.Router && status.Router.InternalPort) || '';
        return act(function () {
            return call('POST', 'setup/move-port').then(function (res) {
                if (!res || res.Outcome !== 'started') {
                    return finishMove((res && res.Outcome) || 'failed', port);
                }
                return waitAndFinish(port);
            });
        });
    }

    // A move found running when the page loads (a reload, another tab, the health run): say so and follow it.
    function followMove() {
        const port = (status && status.Router && status.Router.InternalPort) || '';
        return act(function () { return waitAndFinish(port); });
    }

    function waitAndFinish(port) {
        ui.moving = true;
        render();
        notice(t('movePort.working', { port: port }));
        ui.busyLine = true;
        return waitForMove(1).then(function (outcome) {
            // Given up asking, the move still runs: its button stays away, and the page doesn't start following again.
            ui.moving = outcome === 'still_running';
            return finishMove(outcome, port);
        }, function (err) {
            ui.moving = false;
            render();
            return Promise.reject(err);
        });
    }

    function waitForMove(poll) {
        return new Promise(function (resolve) { win.setTimeout(resolve, MOVE_POLL_MS); }).then(function () {
            return call('GET', 'setup/move-port').then(function (state) {
                if (state && !state.Running) { return state.Outcome || 'failed'; }
                if (poll >= MOVE_GIVE_UP_POLLS) { return 'still_running'; }
                return waitForMove(poll + 1);
            }, function (err) {
                // One lost poll (Jellyfin busy, a proxy hiccup) isn't the move failing: ask again until the limit.
                if (poll >= MOVE_GIVE_UP_POLLS) { return Promise.reject(err); }
                return waitForMove(poll + 1);
            });
        });
    }

    // How the move ended is said even when redrawing the status fails: the owner saw only an error, never the outcome.
    function finishMove(outcome, port) {
        const say = function () {
            ui.busyLine = false;
            notice(tOr('movePort.' + outcome, 'movePort.failed', { port: port }));
        };
        return reloadStatus().then(say, function (err) {
            say();
            return Promise.reject(err);
        });
    }

    function restartNow() {
        return act(function () {
            return call('POST', 'restart').then(function (res) {
                if (res && res.Restarting) { notice(t('restart.started')); }
            });
        });
    }

    // The zip comes through Jellyfin's own client, so its sign-in goes with the request.
    function downloadDiagnostics() {
        return act(function () {
            const url = apiClient.getUrl('Trailhead/diagnostics') + '?addresses=' + ($('th-diagnostics-addresses').checked ? 'true' : 'false');
            return apiClient.ajax({ type: 'GET', url: url, dataType: 'blob' }).then(function (res) {
                return res && typeof res.blob === 'function' ? res.blob() : res;
            }).then(function (blob) {
                const href = win.URL.createObjectURL(blob);
                const a = doc.createElement('a');
                a.setAttribute('href', href);
                a.setAttribute('download', 'trailhead-diagnostics.zip');
                doc.body.appendChild(a);
                a.click();
                doc.body.removeChild(a);
                win.setTimeout(function () { win.URL.revokeObjectURL(href); }, 60000);
            }, function (err) { return Promise.reject(toApiError(err)); });
        });
    }

    function acknowledgeJournal() {
        return act(function () {
            return call('POST', 'journal/acknowledge').then(reloadStatus);
        });
    }

    function allowPublic() {
        return act(function () {
            const done = promptHint();
            return call('POST', 'firewall/allow-public').then(function (res) {
                done();
                const outcome = (res && res.Outcome) || '';
                const result = $('th-public-result');
                const manual = (outcome === 'Manual' || outcome === 'Declined' || outcome === 'Failed') && !!res.Steps;
                show('th-public-manual', manual);
                const list = $('th-public-steps');
                list.textContent = '';
                if (manual) {
                    firewallSteps(res.Steps).forEach(function (s) { list.appendChild(el('li', stepLine(s))); });
                }
                result.textContent = outcome === 'Added' ? t('public.added') : (outcome === 'NothingNeeded' ? t('public.nothing') : (manual ? t('firewall.' + outcome) : ''));
                result.hidden = !result.textContent;
                // On the status page the box is only there for steps; any other answer goes in the notice line.
                if (currentPhase() === 'status' && !manual && outcome !== 'Added' && result.textContent) { notice(result.textContent); }
                if (currentPhase() === 'status') {
                    renderPublic('status');
                    // The steps go inside the attention item whose button asked for them, not above "Remote access".
                    if (manual) { place($('th-public')); }
                }
                if (outcome === 'Added' && currentPhase() === 'status') {
                    return reloadStatus().then(function () { notice(t('public.added')); });
                }
                return undefined;
            }, function (err) { done(); return Promise.reject(err); });
        });
    }

    function showAddressQr() {
        if (ui.addressQr) {
            ui.addressQr = false;
            show('th-address-qr', false);
            setText('th-address-qr-show', t('statusPage.showQr'));
            return Promise.resolve();
        }
        return callText('address/qr').then(function (svg) {
            ui.addressQr = true;
            const img = $('th-address-qr');
            img.setAttribute('src', svgDataUrl(svg));
            img.setAttribute('alt', status && status.Address ? status.Address : '');
            img.hidden = false;
            setText('th-address-qr-show', t('statusPage.hideQr'));
        }, fail);
    }

    // ------------------------------------------------------------ the phone test

    function phoneLine(key, args) {
        const line = setText('th-phone-state', key ? t(key, args) : '');
        line.hidden = !key;
    }

    // A link made earlier (before a reload) is picked up again rather than replaced.
    function peekPhone() {
        return call('GET', 'phone-test').then(function (res) {
            const s = phoneStatus(res && res.Status);
            if (s === 'Waiting' || s === 'FromHome') {
                return showPhoneLink(res.Url || null).then(function () { phoneState(res); });
            }
            return undefined;
        }, function () { return undefined; });
    }

    function makePhoneLink() {
        return call('POST', 'phone-test').then(function (res) {
            return showPhoneLink(res && res.Url);
        });
    }

    function showPhoneLink(url) {
        ui.phoneLink = true;
        show('th-phone', true);
        show('th-phone-new', false);
        show('th-phone-start', false);
        if (url) { $('th-phone-url').value = url; }
        return callText('phone-test/qr').then(function (svg) {
            const img = $('th-phone-qr');
            img.setAttribute('src', svgDataUrl(svg));
            img.setAttribute('alt', $('th-phone-url').value || '');
            show('th-phone-box', true);
            show('th-phone-failed', true);
            phoneLine('phone.waiting');
            pollPhone();
        }, function (err) {
            // No live link any more (used up or expired): offer a new one.
            show('th-phone-box', !!url);
            show('th-phone-new', true);
            if (err && err.status !== 404) { fail(err); }
        });
    }

    function pollPhone() {
        stopPhone();
        if (!shown) { return; }
        ui.phoneTimer = win.setTimeout(function () {
            ui.phoneTimer = null;
            call('GET', 'phone-test').then(phoneState, function () { pollPhone(); });
        }, PHONE_POLL_MS);
    }

    function phoneState(res) {
        const s = phoneStatus(res && res.Status);
        if (s === 'Passed') {
            stopPhone();
            phoneLine('phone.passed');
            show('th-phone-failed', false);
            show('th-phone-box', false);
            ui.phoneLink = false;
            // The pass is the proof the runner waits for: continuing records "working".
            return runSetup();
        }
        if (s === 'Expired' || s === 'None') {
            stopPhone();
            phoneLine('phone.expired');
            show('th-phone-box', false);
            show('th-phone-new', true);
            return undefined;
        }
        if (s === 'FromHome') {
            phoneLine('phone.fromHome');
        } else if (ui.phoneRetry === 'trying') {
            // Plain "Waiting" here would hide why the link changed to another port.
            phoneLine('phone.trying', { port: ui.phoneTryPort });
        } else {
            phoneLine('phone.waiting');
        }
        pollPhone();
        return undefined;
    }

    function phoneStart() {
        return act(makePhoneLink);
    }

    function phoneFailed() {
        return act(function () {
            stopPhone();
            return call('POST', 'setup/phone-failed').then(function (res) {
                const outcome = (res && res.Outcome) || 'not_now';
                ui.phoneRetry = outcome;
                ui.phoneTryPort = (res && res.Port) || ui.phoneTryPort;
                if (outcome === 'trying') {
                    return makePhoneLink().then(function () {
                        phoneLine('phone.trying', { port: res.Port });
                    });
                }
                show('th-phone-box', false);
                show('th-phone-failed', false);
                show('th-phone-new', true);
                phoneLine(has(phoneRetryKey(outcome)) ? phoneRetryKey(outcome) : 'phone.notNow', { port: ui.phoneTryPort });
                return call('GET', 'setup').then(function (s) { state = s; return reloadStatus(); });
            });
        });
    }

    // ------------------------------------------------------------ Remove

    function openRemove() {
        return act(function () {
            return call('GET', 'remove').then(function (plan) {
                ui.removePlan = plan || {};
                ui.removing = true;
                drawRemove();
                render();
            });
        });
    }

    function drawRemove() {
        const plan = ui.removePlan || {};
        const lines = [];
        (plan.Forwards || []).forEach(function (f) { lines.push(t('remove.forward', { port: f.ExternalPort })); });
        (plan.FirewallRules || []).forEach(function (r) { lines.push(t('remove.rule', { name: r.Name })); });
        lines.push(t('remove.listener'));
        fillList('th-remove-list', lines);

        const holder = $('th-remove-settings');
        holder.textContent = '';
        (plan.Settings || []).forEach(function (s) {
            const label = el('label');
            const box = custom('input', 'emby-checkbox');
            box.setAttribute('type', 'checkbox');
            box.setAttribute('data-id', s.Id);
            box.checked = false;
            label.appendChild(box);
            label.appendChild(el('span', t('remove.keep', { setting: tOr(settingKey(s.Key), 'setting.other') })));
            const row = el('div', undefined, 'checkboxContainer');
            row.appendChild(label);
            holder.appendChild(row);
        });
        show('th-remove-settings-box', (plan.Settings || []).length > 0);

        show('th-remove-cert-box', !!plan.HasCertificate);
        $('th-remove-cert').checked = true;
        const name = $('th-remove-name');
        name.hidden = !plan.Name;
        name.textContent = plan.Name ? t(plan.DeletesName ? 'remove.name' : 'remove.nameNotOurs', { name: plan.Name }) : '';
        show('th-remove-restart', plan.RestartNeeded !== false);
        show('th-remove-result', false);
        show('th-remove-go', true);
        show('th-remove-cancel', true);
    }

    function keptSettings() {
        const kept = [];
        // children is an HTMLCollection in a browser, which has no forEach.
        const walk = function (node) {
            if (node.getAttribute && node.getAttribute('data-id') !== null && node.checked) { kept.push(node.getAttribute('data-id')); }
            Array.prototype.slice.call(node.children || []).forEach(walk);
        };
        walk($('th-remove-settings'));
        return kept;
    }

    function runRemove() {
        return act(function () {
            const body = { Keep: keptSettings(), DeleteCertificate: !!$('th-remove-cert').checked };
            $('th-remove-go').disabled = true;
            return call('POST', 'remove', body).then(function (res) {
                const parts = (res && res.Parts) || [];
                fillList('th-remove-result', parts.map(function (p) {
                    return t('remove.partLine', {
                        part: tOr('remove.part.' + p.Part, 'page.generic'),
                        outcome: tOr('remove.outcome.' + p.Outcome, 'remove.outcome.failed')
                    });
                }));
                show('th-remove-result', true);
                show('th-remove-go', false);
                show('th-remove-cancel', false);
                // Remove restarts Jellyfin straight away, so the page waits for it as setup does.
                ui.restartWait = { polls: 0, sawDown: false, back: false, live: null, removed: true };
                render();
                schedule(RESTART_POLL_MS);
            }).then(function () { $('th-remove-go').disabled = false; }, function (err) {
                $('th-remove-go').disabled = false;
                throw err;
            });
        });
    }

    function cancelRemove() {
        ui.removing = false;
        ui.removePlan = null;
        clearMessages();
        render();
    }

    function updateWait() {
        const wait = $('th-dynu-wait');
        if (ui.popup) {
            wait.textContent = t('dynuKey.waiting');
            wait.hidden = false;
        } else if (ui.popupWasOpen) {
            wait.textContent = t('dynuKey.closed');
            wait.hidden = false;
        } else {
            wait.hidden = true;
        }
    }

    function clearResult() {
        setText('th-result-text', '');
        show('th-alts', false);
        $('th-alt-buttons').textContent = '';
        show('th-full', false);
        show('th-panel', false);
        show('th-panel-blocked', false);
    }

    // ------------------------------------------------------------ the popup

    function stopWatching() {
        if (ui.popupTimer !== null) {
            win.clearInterval(ui.popupTimer);
            ui.popupTimer = null;
        }
    }

    function popupClosed() {
        stopWatching();
        ui.popup = null;
        ui.popupWasOpen = true;
        updateWait();
        retryAfterPopup();
    }

    // The add-name page was opened to make the name by hand. When the admin comes back, the claim is asked once more:
    // it is safe to repeat, finds the name the panel made and answers Ours.
    function retryAfterPopup() {
        if (ui.autoRetry && !ui.busy) {
            ui.autoRetry = false;
            claim();
        }
    }

    // Has to run straight from the click: the browser allows the popup only then.
    function openDynu(url, blockedId, linkId) {
        const popup = openPopup(win, url);
        if (!popup) {
            const link = $(linkId);
            link.setAttribute('href', url);
            show(blockedId, true);
            return;
        }
        show(blockedId, false);
        stopWatching();
        ui.popup = popup;
        ui.popupWasOpen = true;
        ui.popupTimer = win.setInterval(function () {
            if (!ui.popup || ui.popup.closed) { popupClosed(); }
        }, POPUP_POLL_MS);
        updateWait();
    }

    function onWindowFocus() {
        if (!shown) { return; }
        if (state && viewFor(state, ui).step === 'dynu') {
            const key = $('th-key');
            if (key && key.focus) { key.focus(); }
        }
        retryAfterPopup();
    }

    // ------------------------------------------------------------ the key

    function saveKey() {
        if (ui.busy) { return Promise.resolve(); }
        const field = $('th-key');
        const key = String(field.value || '').trim();
        clearMessages();
        if (!key) {
            fail({ status: 400, code: 'dynu_key_invalid' });
            return Promise.resolve();
        }
        ui.busy = true;
        $('th-key-save').disabled = true;
        return call('POST', 'dynu-key', { Key: key }).then(function (res) {
            field.value = '';
            state = res.Setup;
            ui.changingKey = false;
            ui.changingName = false;
            ui.popupWasOpen = false;
            stopWatching();
            if (ui.popup) { ui.popup = null; }
            render();
            if (res.NameCleared) { notice(t('dynuKey.nameCleared')); }
        }, function (err) {
            // A key Dynu or Trailhead refused is no use to keep. One that never got an answer stays, so Save works again.
            if (!isRetryable(err)) { field.value = ''; }
            fail(err);
        }).then(function () {
            ui.busy = false;
            $('th-key-save').disabled = false;
        });
    }

    // ------------------------------------------------------------ the name

    function nameBody() {
        return { Label: String($('th-label').value || '').trim(), Parent: String($('th-parent').value || '') };
    }

    function scheduleCheck() {
        if (ui.checkTimer !== null) { win.clearTimeout(ui.checkTimer); }
        ui.checkSeq++;
        clearResult();
        ui.checkTimer = win.setTimeout(function () {
            ui.checkTimer = null;
            checkName();
        }, CHECK_DELAY_MS);
    }

    function checkName() {
        const body = nameBody();
        const seq = ++ui.checkSeq;
        if (!body.Label) {
            setText('th-check', '');
            return Promise.resolve();
        }
        return call('POST', 'name/check', body).then(function (res) {
            if (seq !== ui.checkSeq) { return; }
            setText('th-check', res.Kind === 'Invalid' && res.Message ? res.Message : t(res.Kind === 'Invalid' && res.Problem ? problemKey(res.Problem) : kindKey(res.Kind)));
        }, function (err) {
            if (seq !== ui.checkSeq) { return; }
            setText('th-check', t(errorKey(err.code, err.status)));
        });
    }

    function pickAlternative(fullName) {
        const parent = parentOf(fullName);
        const select = $('th-parent');
        select.value = parent;
        clearResult();
        scheduleCheck();
        const cont = $('th-continue');
        if (cont && cont.focus) { cont.focus(); }
    }

    function showTaken(res) {
        setText('th-result-text', t(kindKey('Taken')));
        const holder = $('th-alt-buttons');
        holder.textContent = '';
        (res.Alternatives || []).slice(0, MAX_ALTERNATIVES).forEach(function (full) {
            const b = custom('button', 'emby-button');
            b.setAttribute('type', 'button');
            b.className = 'raised emby-button';
            b.textContent = full;
            b.addEventListener('click', function () { pickAlternative(full); });
            holder.appendChild(b);
        });
        show('th-alts', (res.Alternatives || []).length > 0);
    }

    function claim() {
        if (ui.busy) { return Promise.resolve(); }
        const body = nameBody();
        clearMessages();
        if (!body.Label) {
            setText('th-check', t(problemKey('Empty')));
            return Promise.resolve();
        }
        if (ui.checkTimer !== null) { win.clearTimeout(ui.checkTimer); ui.checkTimer = null; }
        ui.checkSeq++;
        clearResult();
        setText('th-check', '');
        ui.busy = true;
        $('th-continue').disabled = true;
        return call('POST', 'name/claim', body).then(function (res) {
            switch (res.Kind) {
                case 'Claimed':
                case 'Ours':
                    state = res.Setup || state;
                    ui.changingName = false;
                    ui.autoRetry = false;
                    render();
                    notice(t(kindKey(res.Kind)));
                    break;
                case 'Taken':
                    showTaken(res);
                    break;
                case 'AccountFull':
                    setText('th-result-text', t(kindKey('AccountFull')));
                    show('th-panel', true);
                    break;
                case 'DynuRefused':
                    setText('th-result-text', t(kindKey('DynuRefused')));
                    $('th-full-name').value = res.Name || '';
                    show('th-full', true);
                    break;
                case 'Invalid':
                    setText('th-result-text', res.Message || t(res.Problem ? problemKey(res.Problem) : kindKey('Invalid')));
                    break;
                default:
                    setText('th-result-text', t('page.generic'));
            }
        }, function (err) {
            if (isKeyProblem(err)) {
                state = Object.assign({}, state, { DynuKey: 'Reenter' });
                ui.changingKey = false;
                render();
            } else {
                fail(err);
            }
        }).then(function () {
            ui.busy = false;
            $('th-continue').disabled = false;
        });
    }

    function copyName() {
        const field = $('th-full-name');
        const done = function () { setText('th-copy', t('page.copied')); };
        const selectIt = function () {
            if (field.select) { field.select(); }
        };
        try {
            if (win.navigator && win.navigator.clipboard && win.navigator.clipboard.writeText) {
                return win.navigator.clipboard.writeText(field.value).then(done, selectIt);
            }
        } catch (e) {
            // Fall through to selecting the name.
        }
        selectIt();
        return Promise.resolve();
    }

    // ------------------------------------------------------------ wiring

    // The button pressed is remembered for act(): it is disabled while its call runs, and its message goes under it.
    function on(id, name, fn) {
        const node = $(id);
        node.addEventListener(name, function (e) {
            ui.clicked = name === 'click' ? node : null;
            return fn(e);
        });
    }

    on('th-dynu-create', 'click', function () { openDynu(DYNU.signUp, 'th-dynu-blocked', 'th-dynu-link'); });
    on('th-dynu-have', 'click', function () { openDynu(DYNU.apiCredentials, 'th-dynu-blocked', 'th-dynu-link'); });
    on('th-add-open', 'click', function () {
        ui.autoRetry = true;
        openDynu(DYNU.addName, 'th-panel-blocked', 'th-panel-link');
    });
    on('th-panel-open', 'click', function () { openDynu(DYNU.names, 'th-panel-blocked', 'th-panel-link'); });
    on('th-recheck', 'click', function () { ui.autoRetry = false; claim(); });
    on('th-copy', 'click', copyName);

    on('th-key-form', 'submit', function (e) {
        if (e && e.preventDefault) { e.preventDefault(); }
        saveKey();
    });
    // Pasting saves straight away. The text lands after the event, so the save waits one tick. Typing doesn't save.
    on('th-key', 'paste', function () { win.setTimeout(saveKey, 0); });
    on('th-name-form', 'submit', function (e) {
        if (e && e.preventDefault) { e.preventDefault(); }
        claim();
    });
    on('th-label', 'input', scheduleCheck);
    on('th-parent', 'change', scheduleCheck);

    // Copy for the status page's values. A browser that won't let the page write the clipboard leaves the text on
    // screen to copy by hand.
    function copyText(text, buttonId) {
        const done = function () {
            setText(buttonId, t('page.copied'));
            win.setTimeout(function () { setText(buttonId, t('page.copy')); }, 2000);
        };
        try {
            if (win.navigator && win.navigator.clipboard && win.navigator.clipboard.writeText) {
                return win.navigator.clipboard.writeText(text).then(done, function () { return undefined; });
            }
        } catch (e) {
            // Nothing more to do: the text is on screen.
        }
        return Promise.resolve();
    }

    function routerCopyText() {
        const lines = [t('router.values')].concat(routerValueLines());
        lines.push(t('router.reservation'));
        return lines.join('\n');
    }

    on('th-start', 'click', start);
    on('th-continue-setup', 'click', runSetup);
    on('th-stopped-retry', 'click', runSetup);
    on('th-remove-instead', 'click', openRemove);
    on('th-stopped-remove', 'click', openRemove);
    on('th-remove-open', 'click', openRemove);
    on('th-remove-go', 'click', runRemove);
    on('th-remove-cancel', 'click', cancelRemove);
    on('th-proxy-keep', 'click', function () { answer({ Proxy: 'keep' }); });
    on('th-proxy-trust', 'click', function () { answer({ Proxy: 'trust', ProxyAddress: (state.Check && state.Check.UntrustedProxy) || '' }); });
    on('th-proxy-full', 'click', function () { answer({ Proxy: 'full' }); });
    on('th-admin-ok', 'click', function () { answer({ AdminWarningSeen: true }); });
    on('th-docker-form', 'submit', function (e) {
        if (e && e.preventDefault) { e.preventDefault(); }
        const subnet = String($('th-docker-subnet').value || '').trim();
        if (!subnet) {
            fail({ status: 400, code: 'bad_request' });
            return;
        }
        answer({ DockerSubnet: subnet });
    });
    on('th-docker-skip', 'click', function () { answer({ DockerSubnet: '' }); });
    // The status line's one fix. Which one is on the button (data-fix), set by renderStatus from statusState.
    on('th-end-fix-button', 'click', function () {
        const kind = $('th-end-fix-button').getAttribute('data-fix');
        if (kind === 'restart') { return restartNow(); }
        if (kind === 'move_port') { return movePort(); }
        if (kind === 'check_now') { return runChecks(); }
        if (kind !== 'finish_router') { return undefined; }
        return act(function () {
            return call('POST', 'setup/answer', { FinishRouterLater: false }).then(function () {
                return call('POST', 'setup/run');
            }).then(refresh);
        });
    });
    on('th-run-checks', 'click', runChecks);
    on('th-journal-ack', 'click', acknowledgeJournal);
    on('th-allow-public', 'click', allowPublic);
    on('th-public-retry', 'click', allowPublic);
    on('th-firewall-retry', 'click', retryFirewall);
    on('th-address-copy', 'click', function () { copyText((status && status.Address) || '', 'th-address-copy'); });
    on('th-address-qr-show', 'click', showAddressQr);
    on('th-router-copy', 'click', function () { copyText(routerCopyText(), 'th-router-copy'); });
    on('th-docker-copy', 'click', function () { copyText((status && status.DockerPorts) || '', 'th-docker-copy'); });
    on('th-firewall-copy', 'click', function () { copyText((status && status.FirewallCommand) || '', 'th-firewall-copy'); });
    on('th-public-note-ok', 'click', publicNoteSeen);
    on('th-restart-now', 'click', restartNow);
    on('th-ports-auto', 'change', setAutoApprove);
    on('th-check-outside', 'change', setChecks);
    on('th-check-update', 'change', setChecks);
    on('th-diagnostics-download', 'click', downloadDiagnostics);
    on('th-guide-pick', 'change', function () {
        ui.guidePick = String($('th-guide-pick').value || '');
        renderGuide();
    });
    on('th-phone-start', 'click', phoneStart);
    on('th-phone-new', 'click', phoneStart);
    on('th-phone-failed', 'click', phoneFailed);
    on('th-phone-copy', 'click', function () { copyText($('th-phone-url').value || '', 'th-phone-copy'); });

    on('th-change-key', 'click', function () { ui.changingKey = true; clearMessages(); render(); });
    on('th-change-name', 'click', function () { ui.changingName = true; clearMessages(); clearResult(); render(); });
    on('th-key-cancel', 'click', function () { ui.changingKey = false; clearMessages(); render(); });
    on('th-name-cancel', 'click', function () { ui.changingName = false; clearMessages(); render(); });

    // ------------------------------------------------------------ loading

    function loadStrings() {
        const asked = languageToAsk(adminLanguage(env.language || {}));
        language = asked;
        return apiClient.ajax({ type: 'GET', url: apiClient.getUrl('Trailhead/strings/' + asked), dataType: 'json' }).then(function (res) {
            if (res && typeof res === 'object') {
                table = res;
                applyStatic();
            }
        }, function () {
            // The markup is already English, and t() has its fallback.
        });
    }

    function load() {
        clearMessages();
        status = null;
        health = null;
        return loadStrings().then(function () {
            return call('GET', 'setup');
        }).then(function (res) {
            state = res;
            if (res && res.Runner && res.Runner.State === 'restarting') {
                ui.restartWait = { polls: 0, sawDown: false, back: false, live: res.Runner.Live || null, removed: false };
            }
            render();
            const phase = currentPhase();
            if (phase === 'run') { schedule(POLL_MS); }
            if (phase === 'restart') { schedule(RESTART_POLL_MS); }
        }, function (err) {
            show('th-loading', true);
            setText('th-loading', t('page.loadFailed'));
            if (err && err.status) { fail(err); }
        });
    }

    view.addEventListener('viewshow', function () {
        shown = true;
        win.addEventListener('focus', onWindowFocus);
        load();
    });
    view.addEventListener('viewhide', function () {
        shown = false;
        win.removeEventListener('focus', onWindowFocus);
        stopWatching();
        stopPolling();
        stopPhone();
        if (ui.checkTimer !== null) { win.clearTimeout(ui.checkTimer); ui.checkTimer = null; }
    });

    return {
        load: load,
        t: t,
        get table() { return table; },
        get state() { return state; },
        get status() { return status; },
        get ui() { return ui; },
        get phase() { return currentPhase(); },
        onWindowFocus: onWindowFocus
    };
}

// ---------------------------------------------------------------- the entry point

function browserEnv() {
    const root = document.documentElement;
    const apiClient = window.ApiClient;
    let userId = '';
    try { userId = apiClient.getCurrentUserId() || ''; } catch (e) { userId = ''; }
    let storage = null;
    try { storage = window.localStorage; } catch (e) { storage = null; }
    return {
        win: window,
        doc: document,
        apiClient: apiClient,
        language: {
            userId: userId,
            storage: storage,
            htmlLang: root.getAttribute('lang') || '',
            dataCulture: root.getAttribute('data-culture') || '',
            navigatorLanguage: window.navigator.language || ''
        }
    };
}

export default function TrailheadPage(view) {
    return createController(view, browserEnv());
}
