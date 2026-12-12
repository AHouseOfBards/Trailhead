// node --test tests/web/*.test.js: the page's pure functions.
'use strict';

const test = require('node:test');
const assert = require('node:assert');
const s = require('./support.js');

test('popupFeatures: 520 x 720 centred on the Jellyfin window, popup=yes', async () => {
    const mod = await s.loadModule();
    const f = mod.popupFeatures(s.fakeWindow({ screen: { availWidth: 1920, availHeight: 1080 }, outerWidth: 1400, outerHeight: 900, screenX: 100, screenY: 50 }));
    assert.strictEqual(f, 'popup=yes,width=520,height=720,left=540,top=140');
});

test('popupFeatures: smaller on a small screen, never negative, never below a usable size', async () => {
    const mod = await s.loadModule();
    const small = mod.popupFeatures(s.fakeWindow({ screen: { availWidth: 400, availHeight: 500 }, outerWidth: 400, outerHeight: 500, screenX: 0, screenY: 0 }));
    assert.match(small, /width=360,height=460/);
    const tiny = mod.popupFeatures(s.fakeWindow({ screen: { availWidth: 200, availHeight: 200 }, outerWidth: 200, outerHeight: 200, screenX: 0, screenY: 0 }));
    assert.match(tiny, /width=320,height=400/);
    assert.match(tiny, /left=0,top=0/);
    // A window dragged off to the left: the popup still opens on screen.
    const off = mod.popupFeatures(s.fakeWindow({ screenX: -1500 }));
    assert.match(off, /left=0,/);
});

test('openPopup: opens with the popup features, clears the opener, and gives null when blocked', async () => {
    const mod = await s.loadModule();
    const win = s.fakeWindow();
    const popup = mod.openPopup(win, 'https://example.test/x');
    assert.ok(popup);
    assert.strictEqual(popup.opener, null);
    assert.strictEqual(win.calls.open[0].name, 'trailhead-dynu');
    assert.match(win.calls.open[0].features, /popup=yes/);
    assert.ok(win.calls.open[0].features.indexOf('noopener') === -1, 'noopener makes a blocked popup look like an open one');

    assert.strictEqual(mod.openPopup(s.fakeWindow({ blockPopups: true }), 'https://example.test/x'), null);
    const throwing = { screen: {}, open() { throw new Error('no'); } };
    assert.strictEqual(mod.openPopup(throwing, 'https://example.test/x'), null);
});

test('languageToAsk: only a tag the route accepts is passed on', async () => {
    const mod = await s.loadModule();
    assert.strictEqual(mod.languageToAsk('pt-br'), 'pt-br');
    assert.strictEqual(mod.languageToAsk('DE'), 'de');
    assert.strictEqual(mod.languageToAsk('en-us'), 'en-us');
    ['', null, undefined, '../x', 'a', 'pt_br', 'x'.repeat(40), 'de/../../x', 'de?x=1'].forEach((bad) => {
        assert.strictEqual(mod.languageToAsk(bad), 'en', String(bad));
    });
});

test('adminLanguage: the user setting, then html lang, then data-culture, then the browser', async () => {
    const mod = await s.loadModule();
    const store = (v) => ({ getItem: (k) => (k === 'u1-language' ? v : null) });
    assert.strictEqual(mod.adminLanguage({ userId: 'u1', storage: store('pt_BR'), htmlLang: 'en', navigatorLanguage: 'fr' }), 'pt-br');
    assert.strictEqual(mod.adminLanguage({ userId: 'u1', storage: store(''), htmlLang: 'en', dataCulture: 'de', navigatorLanguage: 'fr' }), 'de');
    assert.strictEqual(mod.adminLanguage({ userId: '', htmlLang: 'es', navigatorLanguage: 'fr' }), 'es');
    assert.strictEqual(mod.adminLanguage({ userId: 'u1', storage: { getItem() { throw new Error('blocked'); } }, navigatorLanguage: 'FR-ca' }), 'fr-ca');
    assert.strictEqual(mod.adminLanguage({}), '');
});

test('errorKey: a known code by its code, an unknown one by its status', async () => {
    const mod = await s.loadModule();
    assert.strictEqual(mod.errorKey('dynu_key_rejected', 400), 'error.dynu_key_rejected');
    assert.strictEqual(mod.errorKey('a_new_code', 429), 'error.rate_limited');
    assert.strictEqual(mod.errorKey('', 503), 'error.dynu_unavailable');
    assert.strictEqual(mod.errorKey('', 400), 'error.bad_request');
    assert.strictEqual(mod.errorKey('', 0), 'error.network');
    assert.strictEqual(mod.errorKey('', 500), 'error.internal');
    assert.strictEqual(mod.errorKey('constructor', 500), 'error.internal');
});

test('toApiError reads the code from X-Campground-Error, and copes with anything', async () => {
    const mod = await s.loadModule();
    assert.deepStrictEqual(mod.toApiError({ status: 409, headers: { get: (h) => (h === 'X-Campground-Error' ? 'dynu_key_missing' : null) } }), { status: 409, code: 'dynu_key_missing' });
    assert.deepStrictEqual(mod.toApiError(new Error('network')), { status: 0, code: '' });
    assert.deepStrictEqual(mod.toApiError(undefined), { status: 0, code: '' });
    assert.deepStrictEqual(mod.toApiError({ status: 500, headers: { get() { throw new Error('x'); } } }), { status: 500, code: '' });
});

test('viewFor: one step at a time, the finished step as a line above', async () => {
    const mod = await s.loadModule();
    const none = mod.viewFor(s.setupState(), {});
    assert.strictEqual(none.step, 'dynu');
    assert.strictEqual(none.keyLine, false);
    assert.strictEqual(none.reenter, false);

    const reenter = mod.viewFor(s.setupState({ DynuKey: 'Reenter' }), {});
    assert.strictEqual(reenter.step, 'dynu');
    assert.strictEqual(reenter.reenter, true);

    const saved = mod.viewFor(s.setupState({ DynuKey: 'Saved' }), {});
    assert.strictEqual(saved.step, 'name');
    assert.strictEqual(saved.keyLine, true);
    assert.strictEqual(saved.renameNote, false);
    assert.strictEqual(saved.canCancelName, false);

    const done = mod.viewFor(s.setupState({ DynuKey: 'Saved', Hostname: 'a.freeddns.org' }), {});
    assert.strictEqual(done.step, 'done');
    assert.strictEqual(done.nameLine, 'a.freeddns.org');
    assert.strictEqual(done.keyLine, true);

    const rename = mod.viewFor(s.setupState({ DynuKey: 'Saved', Hostname: 'a.freeddns.org' }), { changingName: true });
    assert.strictEqual(rename.step, 'name');
    assert.strictEqual(rename.renameNote, true);
    assert.strictEqual(rename.canCancelName, true);

    const change = mod.viewFor(s.setupState({ DynuKey: 'Saved', Hostname: 'a.freeddns.org' }), { changingKey: true });
    assert.strictEqual(change.step, 'dynu');
    assert.strictEqual(change.canCancelKey, true);
    assert.strictEqual(change.keyLine, false);
});

test('statusFor: not set up, name ready, and each renewal outcome', async () => {
    const mod = await s.loadModule();
    const named = (Renewal) => s.setupState({ DynuKey: 'Saved', Hostname: 'a.freeddns.org', Renewal });
    const at = (iso) => 'T' + iso;
    assert.strictEqual(mod.statusFor(s.setupState(), at).key, 'status.notSetUp');
    assert.strictEqual(mod.statusFor(named({ State: 'NotRunYet' }), at).key, 'status.nameReady');
    assert.strictEqual(mod.statusFor(named({ State: 'NotRunYet' }), at).args.name, 'a.freeddns.org');
    assert.strictEqual(mod.statusFor(named({ State: 'NotSetUp' }), at).key, 'status.nameReady');
    assert.strictEqual(mod.statusFor(named({ State: 'BuildFailed' }), at).key, 'status.buildFailed');
    assert.deepStrictEqual(['Issued', 'UpToDate', 'Blocked', 'Failed'].map((o) => mod.statusFor(named({ State: 'Ran', Outcome: o, At: '1' }), at).key),
        ['status.issued', 'status.upToDate', 'status.blocked', 'status.failed']);
    assert.strictEqual(mod.statusFor(named({ State: 'Ran', Outcome: 'Issued', At: '1' }), at).args.when, 'T1');
    // Tone never stands alone: every status has words too (checked in the controller test), and a failure is not "good".
    assert.strictEqual(mod.statusFor(named({ State: 'Ran', Outcome: 'Failed', At: '1' }), at).tone, 'bad');
});

test('format and parentOf', async () => {
    const mod = await s.loadModule();
    assert.strictEqual(mod.format('Use at least {min} characters.', { min: 3 }), 'Use at least 3 characters.');
    assert.strictEqual(mod.format('keep {unknown}', {}), 'keep {unknown}');
    assert.strictEqual(mod.format('keep {toString}', {}), 'keep {toString}');
    assert.strictEqual(mod.parentOf('alex.mywire.org'), 'mywire.org');
    assert.strictEqual(mod.parentOf('nodots'), '');
});

test('the Dynu URLs are https on dynu.com and nothing else', async () => {
    const mod = await s.loadModule();
    const urls = Object.values(mod.DYNU);
    assert.strictEqual(urls.length, 4);
    urls.forEach((u) => assert.ok(/^https:\/\/www\.dynu\.com\/en-US\/ControlPanel\/[A-Za-z]+$/.test(u), u));
});

test('phaseFor: the key and name first, then the runner decides; Remove and the restart wait come before it', async () => {
    const mod = await s.loadModule();
    const named = (runner, extra) => Object.assign({ DynuKey: 'Saved', Hostname: 'a.freeddns.org', Runner: runner }, extra || {});
    assert.strictEqual(mod.phaseFor({ DynuKey: 'None' }, {}), 'dynu');
    assert.strictEqual(mod.phaseFor({ DynuKey: 'Saved' }, {}), 'name');
    assert.strictEqual(mod.phaseFor(named(null), {}), 'start');
    assert.strictEqual(mod.phaseFor(named({ State: 'idle' }), {}), 'start');
    assert.strictEqual(mod.phaseFor(named({ State: 'running' }), {}), 'run');
    assert.strictEqual(mod.phaseFor(named({ State: 'waiting', Question: 'proxy' }), {}), 'question');
    assert.strictEqual(mod.phaseFor(named({ State: 'restarting' }), {}), 'restart');
    assert.strictEqual(mod.phaseFor(named({ State: 'idle' }, { Interrupted: true }), {}), 'interrupted');
    assert.strictEqual(mod.phaseFor(named({ State: 'finished', Outcome: { State: 'stopped' } }), {}), 'stopped');
    assert.strictEqual(mod.phaseFor(named({ State: 'finished', Outcome: { State: 'works_at_home' } }), {}), 'status');
    assert.strictEqual(mod.phaseFor(named({ State: 'running' }), { restartWait: {} }), 'restart');
    assert.strictEqual(mod.phaseFor(named({ State: 'running' }), { removing: true }), 'remove');
    assert.strictEqual(mod.phaseFor(named({ State: 'running' }), { changingName: true }), 'name');
});

test('stopKeys and reasonParts: a detail only ever as a key, never as text', async () => {
    const mod = await s.loadModule();
    assert.deepStrictEqual(mod.reasonParts('gate_closed:not_trusted'), { code: 'gate_closed', detail: 'not_trusted' });
    assert.deepStrictEqual(mod.reasonParts(null), { code: '', detail: '' });
    assert.deepStrictEqual(mod.stopKeys('gate_closed:not_trusted'), { key: 'stop.gate_closed', detail: 'gate.reason.not_trusted', cgnat: false });
    assert.deepStrictEqual(mod.stopKeys('settings_failed:save_failed'), { key: 'stop.settings_failed', detail: 'settingProblem.save_failed', cgnat: false });
    assert.deepStrictEqual(mod.stopKeys('failed:whatever'), { key: 'stop.failed', detail: '', cgnat: false });
    assert.deepStrictEqual(mod.stopKeys('cgnat'), { key: 'stop.cgnat', detail: '', cgnat: true });
    assert.strictEqual(mod.stopKeys('').key, 'stop.failed');
});

test('stopKeys: a certificate stop says whether the name servers did not answer or did not have the record', async () => {
    const mod = await s.loadModule();
    const en = s.loadEnglish();
    for (const why of ['dns_unreachable', 'dns_missing']) {
        const keys = mod.stopKeys('certificate_failed:' + why);
        assert.deepStrictEqual(keys, { key: 'stop.certificate_failed', detail: 'setup.certificate.why.' + why, cgnat: false });
        assert.ok(en[keys.detail], keys.detail + ' has words');
    }
    assert.strictEqual(mod.stopKeys('certificate_failed').detail, '');
});

test('certificateLines: the count while the name servers answer, the public DNS line when they cannot be asked', async () => {
    const mod = await s.loadModule();
    const en = s.loadEnglish();
    const keys = (c) => mod.certificateLines(c).map((l) => l[0]);
    assert.deepStrictEqual(mod.certificateLines({ ElapsedSeconds: 12, Nameservers: { Seen: 2, Total: 6, Mode: 'direct' } }),
        [['setup.certificate.waiting', { seen: 2, total: 6 }], ['setup.certificate.elapsed', { seconds: 12 }]]);
    assert.deepStrictEqual(keys({ ElapsedSeconds: 1, Nameservers: { Seen: 0, Total: 6 } }), ['setup.certificate.waiting', 'setup.certificate.elapsed']);
    assert.deepStrictEqual(keys({ ElapsedSeconds: 9, Nameservers: { Seen: 0, Total: 6, Mode: 'public' } }), ['setup.certificate.public', 'setup.certificate.elapsed']);
    assert.deepStrictEqual(keys({ ElapsedSeconds: 9, Nameservers: { Seen: 0, Total: 6, Mode: 'public_seen' } }), ['setup.certificate.publicSeen', 'setup.certificate.elapsed']);
    assert.deepStrictEqual(keys({ ElapsedSeconds: 0 }), ['setup.certificate.elapsed']);
    for (const k of ['setup.certificate.public', 'setup.certificate.publicSeen']) {
        assert.ok(en[k], k + ' has words');
    }
});

test('statusState: one state, its reason, at most one fix, and the address only when it works from outside', async () => {
    const mod = await s.loadModule();
    const router = { ExternalPort: 443, InternalPort: 8443 };
    const after = { CheckedAt: '2026-12-12T06:03:00Z' };
    const base = { Address: 'https://x.example.com', EndAt: '2026-12-12T06:02:00Z', Router: router };
    const st = (status, checks, at) => mod.statusState(Object.assign({}, base, status), checks ? Object.assign({}, after, at || {}, { Checks: checks }) : null);

    const ok = st({ EndState: 'working' });
    assert.deepStrictEqual([ok.key, ok.tone, ok.reason, ok.fix, ok.address], ['end.working', 'good', null, null, true]);

    const home = st({ EndState: 'works_at_home', EndReason: 'not_proven' });
    assert.deepStrictEqual([home.key, home.reason.key, home.address], ['end.works_at_home', 'home.not_proven', false]);

    // Another server on the port: works at home only, its reason, and Use port 8443.
    const taken = st({ EndState: 'working' }, [{ Id: 'outside', State: 'Problem', Code: 'other_server', Facts: { port: '443' } }]);
    assert.deepStrictEqual([taken.key, taken.reason.key, taken.reason.args.port, taken.fix.kind, taken.fix.args.port, taken.address],
        ['end.works_at_home', 'problem.outside.other_server', '443', 'move_port', 8443, false]);
    assert.strictEqual(st({ EndState: 'works_at_home', EndReason: 'port_taken' }).fix.kind, 'move_port');

    // A health report from before setup ended says nothing about the server as it is now.
    const old = st({ EndState: 'working' }, [{ Id: 'outside', State: 'Problem', Code: 'not_reachable' }], { CheckedAt: '2026-12-12T05:33:00Z' });
    assert.deepStrictEqual([old.key, old.reason, old.address], ['end.working', null, true]);

    // CheckState is Ok=0, Problem=1, CouldNotTell=2, Off=3: only Problem counts, by name or by number.
    assert.strictEqual(st({ EndState: 'working' }, [{ Id: 'outside', State: 1, Code: 'not_reachable' }]).key, 'end.works_at_home');
    assert.strictEqual(st({ EndState: 'working' }, [{ Id: 'outside', State: 2, Code: 'not_checked' }]).key, 'end.working');

    // A problem that doesn't stop outside access keeps the state, says why, and orders before the rest.
    const drift = st({ EndState: 'working' }, [{ Id: 'settings', State: 'Problem', Code: 'saved_not_in_effect' }, { Id: 'address', State: 'Problem', Code: 'dynu_failed' }]);
    assert.deepStrictEqual([drift.key, drift.tone, drift.reason.key, drift.fix, drift.others.length], ['end.working', 'warn', 'problem.address.dynu_failed', null, 1]);
    assert.strictEqual(st({ EndState: 'working' }, [{ Id: 'certificate', State: 'Problem', Code: 'listener_down' }]).fix.kind, 'restart');
    assert.strictEqual(st({ EndState: 'works_at_home', EndReason: 'router_later' }).fix.kind, 'finish_router');
    assert.strictEqual(mod.statusState({ EndState: 'proxy_kept' }, null).key, 'end.proxy_kept');
});

test('statusState given nothing claims nothing: works at home, no address, no fix', async () => {
    const mod = await s.loadModule();
    const none = mod.statusState(undefined, undefined);
    assert.deepStrictEqual([none.key, none.address, none.fix, none.reason], ['end.works_at_home', false, null, null]);
});

test('findingsFor, ageFor, phoneStatus, phoneRetryKey, routerKey, runSteps, liveLine, svgDataUrl', async () => {
    const mod = await s.loadModule();
    assert.deepStrictEqual(mod.findingsFor({ Nat: 'Direct', Router: 'Found', Ports: [{ Port: 8443, Free: true }] }), []);
    assert.deepStrictEqual(mod.findingsFor({ Router: 'NoReply', Container: 'Bridge' }), [], 'Docker never hears the router; that is no finding');
    assert.deepStrictEqual(mod.findingsFor({ Ports: [{ Port: 8443, Free: false, Holder: null }] }), [{ key: 'check.port_held_unknown', args: {} }]);
    assert.deepStrictEqual(mod.findingsFor(null), []);

    assert.strictEqual(mod.ageFor(null).key, 'statusPage.never');
    assert.strictEqual(mod.ageFor(59).key, 'statusPage.checkedJustNow');
    assert.deepStrictEqual(mod.ageFor(3599), { key: 'statusPage.checkedMinutes', args: { count: 59 } });
    assert.deepStrictEqual(mod.ageFor(3600), { key: 'statusPage.checkedHour', args: { count: 1 } });
    assert.deepStrictEqual(mod.ageFor(7200), { key: 'statusPage.checkedHours', args: { count: 2 } });
    assert.deepStrictEqual(mod.ageFor(60), { key: 'statusPage.checkedMinute', args: { count: 1 } });
    assert.deepStrictEqual(mod.ageFor(86400), { key: 'statusPage.checkedDay', args: { count: 1 } });
    assert.deepStrictEqual(mod.ageFor(200000), { key: 'statusPage.checkedDays', args: { count: 2 } });

    assert.strictEqual(mod.phoneStatus(3), 'Passed');
    assert.strictEqual(mod.phoneStatus('FromHome'), 'FromHome');
    assert.strictEqual(mod.phoneStatus('Bogus'), 'None');
    assert.strictEqual(mod.phoneStatus(99), 'None');
    assert.strictEqual(mod.phoneRetryKey('already_tried'), 'phone.alreadyTried');
    assert.strictEqual(mod.phoneRetryKey(null), 'phone.notNow');

    assert.strictEqual(mod.routerKey('manual_NoRouter'), 'router.NoRouter');
    assert.strictEqual(mod.routerKey('Mapped'), 'router.Mapped');
    assert.strictEqual(mod.routerKey(null), '');

    const steps = mod.runSteps({ Done: ['Check'], Runner: { Step: 'AdminWarning' } });
    assert.deepStrictEqual(steps.slice(0, 3).map((x) => x.mark), ['done', 'now', 'next']);
    assert.strictEqual(steps.length, 8);

    assert.deepStrictEqual(mod.liveLine({ Kind: 'background', What: 'Rebuild', Source: 'FieldGuide', SafeToRestart: true }),
        { key: 'setup.restart.activity', args: { what: 'Rebuild', source: 'FieldGuide' }, safe: true });
    assert.strictEqual(mod.svgDataUrl('<svg/>'), 'data:image/svg+xml;charset=utf-8,%3Csvg%2F%3E');
});
