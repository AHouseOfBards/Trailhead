// node --test tests/web/*.test.js: the markup, the strings and the script have to agree. Nothing here runs a browser.
'use strict';

const test = require('node:test');
const assert = require('node:assert');
const path = require('node:path');
const s = require('./support.js');

const ROOT = path.join(__dirname, '..', '..', 'Jellyfin.Plugin.Trailhead');

function enumMembers(file, name) {
    const text = s.readText(path.join(ROOT, file));
    const m = new RegExp('enum\\s+' + name + '\\s*\\{([^}]*)\\}').exec(text);
    assert.ok(m, 'enum ' + name + ' not found in ' + file);
    const members = m[1].replace(/\/\/.*$/gm, '').replace(/\/\*[\s\S]*?\*\//g, '').replace(/<[^>]*>/g, '')
        .split(',').map((x) => x.trim().replace(/\s*=.*$/, '')).filter((x) => /^[A-Za-z]\w*$/.test(x));
    return members;
}

function apiCodes() {
    const text = s.readText(path.join(ROOT, 'Api', 'ErrorReply.cs'));
    const codes = [];
    const re = /internal const string \w+ = "([a-z_]+)";/g;
    let m;
    while ((m = re.exec(text)) !== null) { codes.push(m[1]); }
    return codes;
}

function i18nInMarkup() {
    const html = s.readText(s.HTML_FILE);
    const found = [];
    const re = /<\w+[^>]*\bdata-i18n="([^"]+)"[^>]*>([^<]*)/g;
    let m;
    while ((m = re.exec(html)) !== null) {
        found.push({ key: m[1], text: m[2].replace(/\s+/g, ' ').trim() });
    }
    return found;
}

test('en.json is not empty, and its values are all text', () => {
    const en = s.loadEnglish();
    assert.ok(Object.keys(en).length > 50);
    Object.keys(en).forEach((k) => assert.ok(typeof en[k] === 'string' && en[k].length > 0, k));
});

test('the page names no VPN product: not in en.json, the markup or the script', () => {
    // A CGNAT stop must not send people to a third-party tool.
    const texts = [s.readText(s.EN_FILE), s.readText(s.HTML_FILE), s.readText(s.JS_FILE)];
    texts.forEach((text) => assert.ok(text.length > 1000));
    texts.forEach((text) => assert.doesNotMatch(text, /tailscale|zerotier|wireguard|openvpn|nordvpn|mullvad|protonvpn|expressvpn|surfshark/i));

    // The word itself is said once, about a VPN already on the server that may be breaking remote access (a failed
    // outside check). Every other line, the CGNAT stop above all, still never mentions one.
    const en = s.loadEnglish();
    const saying = Object.keys(en).filter((k) => /\bvpn\b/i.test(en[k]));
    assert.deepStrictEqual(saying, ['home.vpn']);
    assert.match(en['home.vpn'], /on this server/);
});

test('the markup has data-i18n keys, and each is in en.json with the same English', () => {
    const en = s.loadEnglish();
    const found = i18nInMarkup();
    assert.ok(found.length >= 20, 'only ' + found.length + ' data-i18n elements');
    found.forEach((f) => {
        assert.ok(Object.prototype.hasOwnProperty.call(en, f.key), 'en.json has no ' + f.key);
        assert.strictEqual(f.text, en[f.key], f.key);
    });
});

test('every id the script looks up is in the markup, and no id is there twice', () => {
    return s.loadModule().then((mod) => {
        assert.ok(mod.IDS.length > 20);
        const html = s.readText(s.HTML_FILE);
        const ids = [];
        const re = /\bid="([^"]+)"/g;
        let m;
        while ((m = re.exec(html)) !== null) { ids.push(m[1]); }
        assert.strictEqual(new Set(ids).size, ids.length, 'a duplicate id');
        mod.IDS.forEach((id) => assert.ok(ids.indexOf(id) !== -1, 'the markup has no #' + id));
    });
});

test('every string key the script writes is in en.json', () => {
    const en = s.loadEnglish();
    const src = s.readText(s.JS_FILE);
    const used = new Set();
    const re = /'((?:page|status|dynuKey|name|label|error|setup|question|proxySign|end|home|stop|router|firewall|warning|remove|intro|phone|statusPage|check|public|drift|journal|gate|setting|alert)\.[A-Za-z_.]+[A-Za-z_])'/g;
    let m;
    while ((m = re.exec(src)) !== null) { used.add(m[1]); }
    assert.ok(used.size > 60, 'found only ' + used.size + ' keys in the script');
    used.forEach((k) => assert.ok(Object.prototype.hasOwnProperty.call(en, k), 'en.json has no ' + k));
});

test('every ClaimKind, LabelProblem and error code in the C# maps to a key that is in en.json', async () => {
    const en = s.loadEnglish();
    const mod = await s.loadModule();
    const kinds = enumMembers('Dns/NameClaimer.cs', 'ClaimKind');
    const problems = enumMembers('Dns/HostLabel.cs', 'LabelProblem').filter((p) => p !== 'None');
    const codes = apiCodes();
    assert.ok(kinds.length >= 6 && problems.length >= 6 && codes.length >= 8, 'the enums were not read');
    kinds.forEach((k) => assert.ok(en[mod.kindKey(k)], 'no text for kind ' + k + ' (' + mod.kindKey(k) + ')'));
    problems.forEach((p) => assert.ok(en[mod.problemKey(p)], 'no text for problem ' + p));
    codes.forEach((c) => {
        assert.strictEqual(mod.errorKey(c, 400), 'error.' + c, 'the script does not know the code ' + c);
        assert.ok(en[mod.errorKey(c, 400)], 'no text for code ' + c);
    });
});

// The string constants of one C# class, e.g. StopReasons in SetupRunner.cs.
function constants(file, className) {
    const text = s.readText(path.join(ROOT, file));
    const m = new RegExp('class\\s+' + className + '\\s*\\{([\\s\\S]*?)\\n\\}').exec(text);
    assert.ok(m, 'class ' + className + ' not found in ' + file);
    const found = [];
    const re = /internal const string \w+ = "([A-Za-z_.]+)";/g;
    let c;
    while ((c = re.exec(m[1])) !== null) { found.push(c[1]); }
    assert.ok(found.length > 0, 'no constants in ' + className);
    return found;
}

test('every code the runner, the check, the status page and Remove send has words in en.json', async () => {
    const en = s.loadEnglish();
    const mod = await s.loadModule();
    const need = [];
    constants('Wizard/SetupRunner.cs', 'StopReasons').forEach((c) => need.push('stop.' + c));
    constants('Wizard/SetupRunner.cs', 'HomeReasons').forEach((c) => need.push('home.' + c));
    constants('Settings/SetupProgress.cs', 'EndStates').forEach((c) => need.push('end.' + c));
    constants('Wizard/CheckFacts.cs', 'ProxySigns').forEach((c) => need.push('proxySign.' + c));
    constants('Edge/EdgeGate.cs', 'GateReasons').filter((c) => c !== 'open').forEach((c) => need.push('gate.reason.' + c));
    constants('Wizard/SetupRunner.cs', 'PhoneRetryOutcomes').filter((c) => c !== 'running').forEach((c) => need.push(mod.phoneRetryKey(c)));
    constants('Wizard/Remover.cs', 'RemoveParts').forEach((c) => need.push('remove.part.' + c));
    constants('Settings/JellyfinNetwork.cs', 'NetworkKeys').forEach((c) => need.push(mod.settingKey(c)));
    mod.STEP_ORDER.forEach((step) => need.push('setup.step.' + step));
    enumMembers('Settings/SetupProgress.cs', 'SetupStep').filter((st) => st !== 'Key' && st !== 'Name').forEach((st) => need.push('setup.step.' + st));
    enumMembers('Router/RouterMapper.cs', 'MapOutcome').forEach((o) => need.push(mod.routerKey(o)));

    // The attention items are literals in Attention.Build: new AttentionItem("id", ...).
    const attention = s.readText(path.join(ROOT, 'Wizard', 'Attention.cs'));
    const ids = [];
    const re = /new AttentionItem\("([a-z0-9_]+)"/g;
    let m;
    while ((m = re.exec(attention)) !== null) { ids.push(m[1]); }
    // isp_blocks_443 and unusual_port are picked by a ternary, not a literal in the call.
    ids.push('isp_blocks_443', 'unusual_port');
    assert.ok(ids.length >= 14, 'attention items not read');
    ids.forEach((c) => need.push('attention.' + c));
    constants('Wizard/Attention.cs', 'AttentionFixes').forEach((c) => need.push('attention.fix.' + c));
    constants('Ports/PortBroker.cs', 'PortCodes').forEach((c) => need.push('ports.status.' + c));

    assert.ok(need.length > 60);
    need.forEach((k) => assert.ok(Object.prototype.hasOwnProperty.call(en, k), 'en.json has no ' + k));
});

test('the steps the page lists are the runner\'s steps, in its order', async () => {
    const mod = await s.loadModule();
    const steps = enumMembers('Settings/SetupProgress.cs', 'SetupStep').filter((st) => st !== 'Key' && st !== 'Name' && st !== 'Done');
    assert.deepStrictEqual(mod.STEP_ORDER.slice(), steps);
    assert.deepStrictEqual(mod.PHONE_STATUSES.slice(), enumMembers('Edge/PhoneTest.cs', 'PhoneTestStatus'));
});

test('nothing anywhere tells anyone to turn UPnP on', () => {
    const all = s.readText(s.EN_FILE) + s.readText(s.HTML_FILE) + s.readText(s.JS_FILE);
    assert.ok(all.length > 10000);
    assert.ok(!/(turn|switch|enable|activate)[^."\n]{0,40}upnp/i.test(all), 'advice to turn UPnP on');
    assert.ok(!/upnp[^."\n]{0,30}\b(on|enabled?)\b/i.test(all), 'advice to turn UPnP on');
});

test('no sentence in en.json carries a code-like word or an unknown placeholder name', () => {
    const en = s.loadEnglish();
    const keys = Object.keys(en);
    assert.ok(keys.length > 200);
    keys.forEach((k) => {
        assert.ok(!/\b[a-z]+_[a-z_]+\b/.test(en[k]), k + ' has a code in it: ' + en[k]);
        (en[k].match(/\{[^}]*\}/g) || []).forEach((p) => assert.ok(/^\{[a-z]+\}$/.test(p), k + ': ' + p));
    });
});

test('the fallback sentences are the same text as en.json', async () => {
    const en = s.loadEnglish();
    const mod = await s.loadModule();
    const keys = Object.keys(mod.FALLBACK);
    assert.ok(keys.length >= 1);
    keys.forEach((k) => assert.strictEqual(mod.FALLBACK[k], en[k], k));
});

test('the script writes text only through textContent, and never logs', () => {
    const src = s.readText(s.JS_FILE);
    assert.ok(src.length > 1000);
    ['innerHTML', 'outerHTML', 'insertAdjacentHTML', 'document.write', 'eval(', 'new Function'].forEach((bad) => {
        assert.ok(src.indexOf(bad) === -1, 'the script uses ' + bad);
    });
    assert.ok(!/\bconsole\./.test(src), 'the script writes to the console');
    assert.ok(!/localStorage\.setItem|sessionStorage\.setItem|document\.cookie/.test(src), 'the script stores something');
    assert.ok(!/readText\(/.test(src), 'the script reads the clipboard');
});

test('the key field is a password field that no browser saves, and every field has a label', () => {
    const html = s.readText(s.HTML_FILE);
    const key = /<input[^>]*id="th-key"[^>]*>/.exec(html);
    assert.ok(key, 'no #th-key');
    assert.ok(/type="password"/.test(key[0]));
    assert.ok(/autocomplete="off"/.test(key[0]));
    assert.ok(/spellcheck="false"/.test(key[0]));
    const fields = html.match(/<(?:input|select)[^>]*id="[^"]+"/g) || [];
    assert.ok(fields.length >= 4);
    fields.forEach((f) => {
        const id = /id="([^"]+)"/.exec(f)[1];
        assert.ok(new RegExp('<label[^>]*for="' + id + '"').test(html), 'no <label for="' + id + '">');
    });
});

test('links that open Dynu are plain anchors with noopener, results are live regions, headings take focus', () => {
    const html = s.readText(s.HTML_FILE);
    const anchors = html.match(/<a [^>]*>/g) || [];
    assert.ok(anchors.length >= 2);
    anchors.forEach((a) => {
        assert.ok(/target="_blank"/.test(a) && /rel="noopener noreferrer"/.test(a), a);
    });
    assert.ok(/role="alert"/.test(html) && /role="status"/.test(html));
    assert.ok(/<h3 id="th-heading-dynu"[^>]*tabindex="-1"/.test(html));
    assert.ok(/<h3 id="th-heading-name"[^>]*tabindex="-1"/.test(html));
    assert.ok(!/<script/i.test(html), 'the markup has an inline script');
    assert.ok(!/\son\w+="/i.test(html), 'the markup has an inline handler');
    assert.ok(/data-controller="__plugin\/trailhead\.js"/.test(html));
});

// ---- colour: each of the page's own colours is at least 4.5:1 on the backgrounds of its themes.

function lum(hex) {
    const n = parseInt(hex.slice(1), 16);
    const c = [(n >> 16) & 255, (n >> 8) & 255, n & 255].map((v) => {
        const x = v / 255;
        return x <= 0.03928 ? x / 12.92 : Math.pow((x + 0.055) / 1.055, 2.4);
    });
    return 0.2126 * c[0] + 0.7152 * c[1] + 0.0722 * c[2];
}

function ratio(a, b) {
    const x = lum(a); const y = lum(b);
    return (Math.max(x, y) + 0.05) / (Math.min(x, y) + 0.05);
}

function vars(block) {
    const out = {};
    const re = /--(th-[a-z]+):\s*(#[0-9a-fA-F]{6})/g;
    let m;
    while ((m = re.exec(block)) !== null) { out[m[1]] = m[2]; }
    return out;
}

test('the good, bad, warn and accent colours meet 4.5:1 on each theme background, and white on the button fill does too', () => {
    const html = s.readText(s.HTML_FILE);
    const dark = vars(/#trailheadPage\s*\{([^}]*)\}/.exec(html)[1]);
    const light = vars(/html\[data-theme="light"\][^{]*\{([^}]*)\}/.exec(html)[1]);
    assert.deepStrictEqual(Object.keys(dark).sort(), ['th-accent', 'th-bad', 'th-good', 'th-warn']);
    assert.deepStrictEqual(Object.keys(light).sort(), ['th-accent', 'th-bad', 'th-good', 'th-warn']);
    // The main buttons are white text on Trailhead's gradient: every stop of it must hold 4.5:1 with white.
    const fill = /--th-fill:\s*linear-gradient\(([^)]*)\)/.exec(html);
    assert.ok(fill, 'no --th-fill gradient');
    const stops = fill[1].match(/#[0-9a-fA-F]{6}/g) || [];
    assert.ok(stops.length >= 2, 'the gradient has no colour stops');
    stops.forEach((stop) => assert.ok(ratio('#ffffff', stop) >= 4.5, 'white on ' + stop + ' is ' + ratio('#ffffff', stop).toFixed(2)));
    // jellyfin-web v12.0 src/themes: dark #101010 (paper #202020), light #f2f2f2 (paper #e8e8e8), appletv #d5e9f2.
    const sets = [
        [dark, ['#101010', '#202020']],
        [light, ['#f2f2f2', '#e8e8e8', '#d5e9f2']]
    ];
    sets.forEach(([colours, backgrounds]) => {
        Object.keys(colours).forEach((name) => backgrounds.forEach((bg) => {
            assert.ok(ratio(colours[name], bg) >= 4.5, name + ' ' + colours[name] + ' on ' + bg + ' is ' + ratio(colours[name], bg).toFixed(2));
        }));
    });
    assert.ok(/html\[data-theme="appletv"\]/.test(html), 'appletv has no override');
});

test('a harness given nothing fails: no routes, no page, no ids', async () => {
    const dom = s.buildView();
    assert.ok(Object.keys(dom.byId).length > 20, 'the fake view found no ids in the markup');
    await assert.rejects(s.fakeApiClient({}).ajax({ type: 'GET', url: '/Trailhead/setup' }));
    const mod = await s.loadModule();
    const empty = { querySelector: () => null, querySelectorAll: () => [], addEventListener() {} };
    assert.throws(() => mod.createController(empty, { win: s.fakeWindow(), doc: {}, apiClient: null }));
});
