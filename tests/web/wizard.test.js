// node --test tests/web/*.test.js: the wizard after the name and the status page, against the real markup, a fake
// window with a clock, and a fake ApiClient that answers each route from a list, in order.
'use strict';

const test = require('node:test');
const assert = require('node:assert');
const s = require('./support.js');

const en = s.loadEnglish();

// What the server sends when the admin prompt couldn't add setup's rule on Windows.
const WINDOWS_STEPS = { Kind: 'windows', Add: true, Name: 'Trailhead edge', Ports: '8443', Protocol: 'TCP', Program: 'C:\\jf\\jellyfin.exe', Profiles: 'private,domain' };
const HOST = 'alex.freeddns.org';

// Answers in order; the last one repeats.
function seq(list) {
    let i = 0;
    return function () {
        const answer = list[Math.min(i, list.length - 1)];
        i++;
        return typeof answer === 'function' ? answer() : answer;
    };
}

const down = () => ({ reject: { status: 0, headers: { get() { return null; } } } });

function named(extra) {
    return s.setupState(Object.assign({ DynuKey: 'Saved', Hostname: HOST, Renewal: { State: 'Ran', Outcome: 'Issued', At: '2026-12-01T10:00:00Z' } }, extra || {}));
}

function runner(extra) {
    return Object.assign({ State: 'idle', Step: null, Question: null, Next: 'Check', LastSafe: null, Outcome: null, Certificate: null, Live: null }, extra || {});
}

function ended(state, reason, extra) {
    return named(Object.assign({ Runner: runner({ State: 'finished', Next: 'OutsideCheck', Outcome: { State: state, Reason: reason || null, At: '2026-12-11T10:00:00Z' } }) }, extra || {}));
}

function statusView(extra) {
    return Object.assign({
        Address: 'https://' + HOST,
        EndState: 'working',
        EndReason: null,
        CertificateExpires: '2027-03-01T00:00:00Z',
        CertificateSource: 'served',
        LastHealth: '2026-12-11T10:00:00Z',
        LastHealthAgeSeconds: 300,
        HealthStale: false,
        Overall: 'ok',
        Router: { ExternalPort: 443, InternalPort: 8443, ServerAddress: '192.168.1.50', Protocol: 'TCP' },
        DockerPorts: null,
        FirewallCommand: null,
        Drift: [],
        Attention: [],
        ShowPublicNote: false,
        TestCertificates: false,
        OutsideCheckAllowed: true,
        UpdateCheckAllowed: true,
        JournalDamaged: false,
        RouterOutcome: 'Mapped',
        FirewallOutcome: 'Added'
    }, extra || {});
}

function routes(extra) {
    return Object.assign({
        'GET strings': s.ok(en),
        'GET setup': s.ok(named({ Runner: runner() })),
        'GET status': s.ok(statusView()),
        'GET health': s.ok({ Report: null, Stale: true }),
        'GET phone-test': s.ok({ Status: 'None' }),
        'POST setup/run': s.ok(runner({ State: 'running', Step: 'Check' })),
        'POST setup/answer': s.ok(runner())
    }, extra || {});
}

async function open(t, routeTable, options) {
    const page = await s.startPage(routeTable, options);
    t.after(() => page.restoreConsole());
    await page.show();
    return page;
}

const shown = (page, id) => !page.el(id).hidden;
const text = (page, id) => page.el(id).textContent;
const calls = (page, method, url) => page.api.requests.filter((r) => r.method === method && r.url === '/Trailhead/' + url);
const items = (page, id) => page.el(id).children.map((c) => c.textContent);
// Each attention item is its words, then a row of buttons.
const attentionTexts = (page) => page.el('th-attention-list').children.map((li) => li.children[0].textContent);
const attentionButton = (page, index, which) => page.el('th-attention-list').children[index].children.slice(-1)[0].children[which];

// Nothing a person reads may be a code, a key or an empty placeholder.
function assertNoRawText(page) {
    const all = page.dom.all.filter((e) => !e.hidden).map((e) => e.everything()[0]).concat(
        ...page.dom.all.filter((e) => !e.hidden).map((e) => e.children.map((c) => c.everything().join(' '))));
    assert.ok(all.filter((line) => line.trim()).length > 0, 'nothing on screen to check');
    all.forEach((line) => {
        assert.ok(!/\b[a-z]+(_[a-z0-9]+)+\b/.test(line), 'a code on screen: ' + line);
        assert.ok(!/\{[A-Za-z]+\}/.test(line), 'an unfilled placeholder: ' + line);
        assert.ok(!/^(setup|stop|end|home|warning|router|phone|gate|setting|remove|statusPage)\.[A-Za-z_.]+$/.test(line.trim()), 'a raw key: ' + line);
    });
}

// ---------------------------------------------------------------- before the run

test('after the name: the intro and the start step; Start sends the router choice, then runs', async (t) => {
    const page = await open(t, routes());
    assert.strictEqual(page.controller.phase, 'start');
    assert.ok(shown(page, 'th-intro') && shown(page, 'th-step-start'));
    assert.ok(!shown(page, 'th-status-page') && !shown(page, 'th-step-run'));
    assert.ok(page.el('th-heading-start').focused > 0);

    page.el('th-router-later').checked = true;
    await page.click('th-start');

    const answers = calls(page, 'POST', 'setup/answer');
    assert.deepStrictEqual(answers.map((r) => r.body), [{ FinishRouterLater: true }]);
    assert.strictEqual(calls(page, 'POST', 'setup/run').length, 1);
    assert.ok(page.api.requests.indexOf(answers[0]) < page.api.requests.indexOf(calls(page, 'POST', 'setup/run')[0]), 'the answer goes first');
});

test('the intro says what Trailhead does, and goes once setup has ended', async (t) => {
    const intro = s.readText(s.HTML_FILE).match(/<section id="th-intro"[\s\S]*?<\/section>/)[0];
    ['domain name', 'certificate', 'one port', 'network settings', 'Remove undoes all of it'].forEach((w) => assert.ok(intro.indexOf(w) !== -1, w));
    const page = await open(t, routes({ 'GET setup': s.ok(ended('working')) }));
    assert.ok(!shown(page, 'th-intro'));
});

// ---------------------------------------------------------------- the run

test('while it runs: the steps with done and now, certificate progress, and another look every two seconds', async (t) => {
    const running = named({
        Done: ['Key', 'Name', 'Check', 'AdminWarning'],
        Runner: runner({ State: 'running', Step: 'Certificate', Certificate: { StartedAt: 'x', ElapsedSeconds: 42, Nameservers: { Round: 2, Seen: 2, Total: 3, At: 'x' } } })
    });
    const page = await open(t, routes({ 'GET setup': s.ok(running) }));
    assert.strictEqual(page.controller.phase, 'run');
    const list = items(page, 'th-run-list');
    assert.strictEqual(list.length, 8);
    assert.strictEqual(list[0], en['setup.stepDone'].replace('{step}', en['setup.step.Check']));
    assert.strictEqual(list[2], en['setup.stepNow'].replace('{step}', en['setup.step.Certificate']));
    assert.ok(text(page, 'th-cert-progress').indexOf('2 of 3') !== -1);
    assert.ok(text(page, 'th-cert-progress').indexOf('42 seconds') !== -1);

    const before = calls(page, 'GET', 'setup').length;
    await page.win.tick(1999);
    assert.strictEqual(calls(page, 'GET', 'setup').length, before);
    await page.win.tick(1);
    assert.strictEqual(calls(page, 'GET', 'setup').length, before + 1);
    assertNoRawText(page);
});

test('what the check found, in words: double NAT with two fixes, the port holder, Public, and no router never says turn UPnP on', async (t) => {
    const check = { Nat: 'DoubleNat', Router: 'NoReply', Container: 'None', WindowsProfile: 'Public', CanAllowOnPublic: true, Ports: [{ Port: 8443, Free: false, Holder: 'UniFi Network' }], ProxySigns: [] };
    const page = await open(t, routes({ 'GET setup': s.ok(named({ Check: check, Runner: runner({ State: 'running', Step: 'Certificate' }) })) }));
    const found = items(page, 'th-findings-list');
    assert.ok(found.indexOf(en['check.double_nat']) !== -1);
    assert.ok(/bridge mode/.test(en['check.double_nat']) && /forward port 443/.test(en['check.double_nat']));
    assert.ok(found.indexOf(en['check.port_held'].replace('{holder}', 'UniFi Network')) !== -1);
    assert.ok(found.indexOf("Windows treats this network as public.") === -1, 'the Public network is the firewall box, not a finding');
    assert.ok(found.indexOf(en['check.no_router']) !== -1);
    found.forEach((f) => assert.ok(!/upnp/i.test(f), f));
});

// ---------------------------------------------------------------- questions

test('an existing proxy: Keep my proxy is the default, Trust only for an untrusted one, and each answer is sent then run', async (t) => {
    const waiting = (signs) => named({ Check: { ProxySigns: signs, Ports: [] }, Runner: runner({ State: 'waiting', Question: 'proxy' }) });
    const trusted = await open(t, routes({ 'GET setup': s.ok(waiting(['known_proxies', 'router_443'])) }));
    assert.ok(shown(trusted, 'th-q-proxy') && !shown(trusted, 'th-proxy-trust'));
    assert.deepStrictEqual(items(trusted, 'th-proxy-signs'), [en['proxySign.known_proxies'], en['proxySign.router_443']]);
    assert.ok(/button-submit/.test(trusted.el('th-proxy-keep').className), 'Keep my proxy is the default button');
    assert.ok(trusted.el('th-heading-proxy').focused > 0);

    // The button names the one address it trusts and sends it back, so the admin confirms that address.
    const offered = named({ Check: { ProxySigns: ['untrusted_proxy'], UntrustedProxy: '192.168.1.2', Ports: [] }, Runner: runner({ State: 'waiting', Question: 'proxy' }) });
    const page = await open(t, routes({ 'GET setup': s.ok(offered) }));
    assert.ok(shown(page, 'th-proxy-trust') && shown(page, 'th-proxy-trust-hint'));
    assert.ok(page.el('th-proxy-trust').textContent.includes('192.168.1.2'), 'the button names the address');
    assert.ok(page.el('th-proxy-trust-hint').textContent.includes('192.168.1.2'));
    await page.click('th-proxy-trust');
    assert.deepStrictEqual(calls(page, 'POST', 'setup/answer').map((r) => r.body), [{ Proxy: 'trust', ProxyAddress: '192.168.1.2' }]);

    // An untrusted sign with no address offers no Trust button at all.
    const bare = await open(t, routes({ 'GET setup': s.ok(waiting(['untrusted_proxy'])) }));
    assert.ok(!shown(bare, 'th-proxy-trust'));
    assert.strictEqual(calls(page, 'POST', 'setup/run').length, 1);

    await trusted.click('th-proxy-keep');
    await trusted.click('th-proxy-full');
    assert.deepStrictEqual(calls(trusted, 'POST', 'setup/answer').map((r) => r.body), [{ Proxy: 'keep' }, { Proxy: 'full' }]);
});

test('the admin warning shows, blocks nothing but its own question, and I have seen this goes on', async (t) => {
    const page = await open(t, routes({ 'GET setup': s.ok(named({ Runner: runner({ State: 'waiting', Question: 'admin_warning' }) })) }));
    assert.ok(shown(page, 'th-q-admin'));
    await page.click('th-admin-ok');
    assert.deepStrictEqual(calls(page, 'POST', 'setup/answer').map((r) => r.body), [{ AdminWarningSeen: true }]);
    assert.strictEqual(calls(page, 'POST', 'setup/run').length, 1);
});

test('Docker: the suggested subnet is filled in to confirm, a typed one is sent, Skip sends none, an empty one is refused', async (t) => {
    const page = await open(t, routes({ 'GET setup': s.ok(named({ SuggestedSubnet: '192.168.1.0/24', Runner: runner({ State: 'waiting', Question: 'docker_subnet' }) })) }));
    assert.ok(shown(page, 'th-q-docker'));
    assert.strictEqual(page.el('th-docker-subnet').value, '192.168.1.0/24');
    await page.submit('th-docker-form');
    page.el('th-docker-subnet').value = '  ';
    await page.submit('th-docker-form');
    assert.ok(shown(page, 'th-error'));
    await page.click('th-docker-skip');
    assert.deepStrictEqual(calls(page, 'POST', 'setup/answer').map((r) => r.body), [{ DockerSubnet: '192.168.1.0/24' }, { DockerSubnet: '' }]);
});

test('an answer the server refuses says so in words and does not run', async (t) => {
    const page = await open(t, routes({
        'GET setup': s.ok(named({ Runner: runner({ State: 'waiting', Question: 'admin_warning' }) })),
        'POST setup/answer': s.fail(409, 'answer_too_late')
    }));
    await page.click('th-admin-ok');
    assert.strictEqual(text(page, 'th-error'), en['error.answer_too_late']);
    assert.strictEqual(calls(page, 'POST', 'setup/run').length, 0);
});

// ---------------------------------------------------------------- the restart

test('restart survival: the notice and what is playing, the page waits through the restart, then resumes the run', async (t) => {
    const live = [
        { Kind: 'playback', Who: 'Sam', What: 'Heat', Source: null, SafeToRestart: false },
        { Kind: 'background', Who: null, What: 'Nightly rebuild', Source: 'FieldGuide', SafeToRestart: true }
    ];
    const restarting = named({ Runner: runner({ State: 'restarting', Step: 'Restart', Live: live }) });
    const idleAfter = named({ Interrupted: true, Done: ['Key', 'Name', 'Check', 'AdminWarning', 'Certificate', 'JellyfinSettings'], Runner: runner({ Next: 'Restart' }) });
    const resumed = named({ Runner: runner({ State: 'running', Step: 'Gate' }) });
    const page = await open(t, routes({ 'GET setup': seq([s.ok(restarting), s.ok(restarting), down(), down(), s.ok(idleAfter), s.ok(resumed), s.ok(ended('working'))]) }));

    assert.strictEqual(page.controller.phase, 'restart');
    assert.strictEqual(text(page, 'th-heading-restart'), en['setup.restart.now']);
    assert.ok(page.el('th-heading-restart').focused > 0);
    const list = items(page, 'th-restart-list');
    assert.strictEqual(list[0], 'Sam is watching Heat');
    assert.strictEqual(list[1], 'Nightly rebuild (FieldGuide) (' + en['setup.restart.safe'] + ')');
    assert.ok(shown(page, 'th-restart') && text(page, 'th-heading-restart'));

    await page.win.tick(3000);          // still restarting (the notice)
    await page.win.tick(3000);          // down
    assert.strictEqual(page.controller.phase, 'restart');
    assert.strictEqual(text(page, 'th-restart-wait'), en['setup.restart.waiting']);
    assert.ok(!shown(page, 'th-error'), 'a restart is not an error');
    await page.win.tick(3000);          // down
    await page.win.tick(3000);          // back, idle for a moment: still not "interrupted"
    assert.strictEqual(page.controller.phase, 'restart');
    assert.ok(!shown(page, 'th-interrupted'));
    await page.win.tick(3000);          // the run has picked up
    assert.strictEqual(page.controller.phase, 'run');
    await page.win.tick(2000);          // and finishes
    assert.strictEqual(page.controller.phase, 'status');
    assert.strictEqual(calls(page, 'GET', 'status').length, 1);
    assert.strictEqual(text(page, 'th-end'), en['end.working']);
});

test('restart: if the run never picks up again, the page offers Continue rather than waiting for ever', async (t) => {
    const restarting = named({ Runner: runner({ State: 'restarting', Step: 'Restart' }) });
    const idle = named({ Interrupted: true, Runner: runner({ Next: 'Restart' }) });
    const page = await open(t, routes({ 'GET setup': seq([s.ok(restarting), down(), s.ok(idle)]) }));
    for (let i = 0; i < 12 && page.controller.phase === 'restart'; i++) { await page.win.tick(3000); }
    assert.strictEqual(page.controller.phase, 'interrupted');
    assert.strictEqual(page.win.activeTimers(), 0, 'nothing keeps polling');
});

test('restart: Jellyfin slow to come back says so and keeps asking', async (t) => {
    const restarting = named({ Runner: runner({ State: 'restarting', Step: 'Restart' }) });
    const page = await open(t, routes({ 'GET setup': seq([s.ok(restarting), down()]) }));
    for (let i = 0; i < 62; i++) { await page.win.tick(3000); }
    assert.strictEqual(text(page, 'th-restart-wait'), en['setup.restart.slow']);
    assert.strictEqual(page.win.activeTimers(), 1);
});

// ---------------------------------------------------------------- interrupted and stopped

test('interrupted: the step it stopped at, Continue (the default) runs, Remove opens the plan', async (t) => {
    const page = await open(t, routes({
        'GET setup': s.ok(named({ Interrupted: true, Runner: runner({ Next: 'Router', LastSafe: 'Gate' }) })),
        'GET remove': s.ok({ Settings: [], Forwards: [], FirewallRules: [], Name: HOST, DeletesName: true, HasCertificate: true, RestartNeeded: true })
    }));
    assert.strictEqual(text(page, 'th-interrupted-text'), en['setup.interrupted'].replace('{step}', en['setup.step.Router']));
    assert.ok(/button-submit/.test(page.el('th-continue-setup').className));
    await page.click('th-continue-setup');
    assert.strictEqual(calls(page, 'POST', 'setup/run').length, 1);
    await page.click('th-remove-instead');
    assert.strictEqual(page.controller.phase, 'remove');
});

test('stopped: each reason in words, a detail only through its own words, CGNAT offers only Check again', async (t) => {
    const cases = [
        ['cgnat', en['stop.cgnat'], '', en['stop.checkAgain']],
        ['gate_closed:not_trusted', en['stop.gate_closed'], en['stop.why'].replace('{why}', en['gate.reason.not_trusted']), en['setup.continue']],
        ['settings_failed:read_back_differs', en['stop.settings_failed'], en['stop.why'].replace('{why}', en['settingProblem.read_back_differs']), en['setup.continue']],
        ['gate_closed:a_code_nobody_knows', en['stop.gate_closed'], '', en['setup.continue']],
        ['something_new', en['stop.failed'], '', en['setup.continue']]
    ];
    for (const [reason, words, detail, retry] of cases) {
        const page = await open(t, routes({ 'GET setup': s.ok(ended('stopped', reason)) }));
        assert.strictEqual(page.controller.phase, 'stopped', reason);
        assert.strictEqual(text(page, 'th-stopped-text'), words, reason);
        assert.strictEqual(shown(page, 'th-stopped-detail') ? text(page, 'th-stopped-detail') : '', detail, reason);
        assert.strictEqual(text(page, 'th-stopped-retry'), retry, reason);
        assertNoRawText(page);
    }
});

// ---------------------------------------------------------------- the status page

test('status: the address with Copy, Open and a QR from the server, the end state, last checked, the certificate', async (t) => {
    const page = await open(t, routes({
        'GET setup': s.ok(ended('working')),
        'GET address/qr': s.ok('<svg xmlns="http://www.w3.org/2000/svg"></svg>')
    }), { window: { navigator: { language: 'en', clipboard: { writeText: (v) => { page.copied = v; return Promise.resolve(); } } } } });
    assert.strictEqual(page.controller.phase, 'status');
    assert.strictEqual(text(page, 'th-end'), en['end.working']);
    assert.ok(/th-good/.test(page.el('th-end').className));
    assert.strictEqual(text(page, 'th-address'), 'https://' + HOST);
    assert.strictEqual(page.el('th-address-open').getAttribute('href'), 'https://' + HOST);
    assert.strictEqual(text(page, 'th-checked'), en['statusPage.checkedMinutes'].replace('{count}', '5'));
    assert.strictEqual(text(page, 'th-cert'), en['statusPage.certificate'].replace('{date}', 'at 2027-03-01T00:00:00Z'));

    await page.click('th-address-qr-show');
    assert.ok(shown(page, 'th-address-qr'));
    assert.ok(page.el('th-address-qr').getAttribute('src').indexOf('data:image/svg+xml') === 0);
    assert.strictEqual(calls(page, 'GET', 'address/qr')[0].raw.dataType, 'text');

    await page.click('th-address-copy');
    assert.strictEqual(page.copied, 'https://' + HOST);
    assert.strictEqual(text(page, 'th-address-copy'), en['page.copied']);
    assertNoRawText(page);
});

test('status: a health run over an hour old is flagged, and Run checks now runs one and redraws', async (t) => {
    const page = await open(t, routes({
        'GET setup': s.ok(ended('working')),
        'GET status': seq([s.ok(statusView({ LastHealthAgeSeconds: 7300, HealthStale: true })), s.ok(statusView({ LastHealthAgeSeconds: 0 }))]),
        'POST health/run': s.ok({ Report: null, Stale: false })
    }));
    assert.ok(text(page, 'th-checked').indexOf(en['statusPage.checkedHours'].replace('{count}', '2')) === 0);
    assert.ok(text(page, 'th-checked').indexOf(en['statusPage.stale']) !== -1);
    assert.strictEqual(page.el('th-checked').className, 'th-warn');
    await page.click('th-run-checks');
    assert.strictEqual(calls(page, 'POST', 'health/run').length, 1);
    assert.strictEqual(text(page, 'th-checked'), en['statusPage.checkedJustNow']);
});

test('status: a QR code shown while the address worked goes away when it stops working, and its button starts over', async (t) => {
    const page = await open(t, routes({
        'GET setup': s.ok(ended('working')),
        'GET status': seq([s.ok(statusView()), s.ok(statusView({ EndState: 'works_at_home', EndReason: 'router_waiting' }))]),
        'GET address/qr': s.ok('<svg xmlns="http://www.w3.org/2000/svg"></svg>'),
        'POST health/run': s.ok({})
    }));
    await page.click('th-address-qr-show');
    assert.ok(shown(page, 'th-address-qr'));
    assert.strictEqual(text(page, 'th-address-qr-show'), en['statusPage.hideQr']);

    await page.click('th-run-checks');
    assert.ok(shown(page, 'th-address-box') && shown(page, 'th-address-note'));
    assert.ok(!shown(page, 'th-address-qr'), 'a QR code of an address that no longer works');
    assert.strictEqual(text(page, 'th-address-qr-show'), en['statusPage.showQr']);
});

test('status: works at home says why; finish the router later offers to do it now', async (t) => {
    const page = await open(t, routes({
        'GET setup': s.ok(ended('works_at_home', 'router_later')),
        'GET status': s.ok(statusView({ EndState: 'works_at_home', EndReason: 'router_later' }))
    }));
    assert.strictEqual(text(page, 'th-end'), en['end.works_at_home']);
    assert.strictEqual(text(page, 'th-end-reason'), en['home.router_later']);
    assert.ok(shown(page, 'th-end-fix') && !shown(page, 'th-phone'));
    // The outside port isn't decided until the router is set up, so there's no address to show yet.
    assert.ok(!shown(page, 'th-address-box'), 'an address shown before its port is known');
    assert.strictEqual(text(page, 'th-end-fix-text'), en['statusPage.finishRouter']);
    await page.click('th-end-fix-button');
    assert.deepStrictEqual(calls(page, 'POST', 'setup/answer').map((r) => r.body), [{ FinishRouterLater: false }]);
    assert.strictEqual(calls(page, 'POST', 'setup/run').length, 1);
});

test('status: nothing outside connected and the check saw another address than the router\'s: the VPN line, once', async (t) => {
    const home = (nat, reason) => routes({
        'GET setup': s.ok(ended('works_at_home', reason, { Check: { Nat: nat, Router: 'Found', Ports: [] } })),
        'GET status': s.ok(statusView({ EndState: 'works_at_home', EndReason: reason }))
    });

    const vpn = await open(t, home('Mismatch', 'not_reachable'));
    assert.strictEqual(text(vpn, 'th-end-reason'), en['home.not_reachable'] + ' ' + en['home.vpn']);
    assertNoRawText(vpn);

    // No VPN line when the addresses matched, or when the outside couldn't be asked at all.
    assert.strictEqual(text(await open(t, home('Direct', 'not_reachable')), 'th-end-reason'), en['home.not_reachable']);
    assert.strictEqual(text(await open(t, home('Mismatch', 'not_proven')), 'th-end-reason'), en['home.not_proven']);

    // A failed health check from the address sync's difference (a VPN turned on after setup) carries the line in the
    // one reason sentence, said once.
    const later = await open(t, routes({
        'GET setup': s.ok(ended('works_at_home', 'not_reachable', { Check: { Nat: 'Mismatch', Router: 'Found', Ports: [] } })),
        'GET status': s.ok(statusView({ EndState: 'works_at_home', EndReason: 'not_reachable', Overall: 'problem' })),
        'GET health': s.ok({ Report: { Overall: 'problem', Checks: [{ Id: 'outside', State: 'Problem', Code: 'not_reachable', Facts: { reason: 'timeout', vpn: '1' } }] } })
    }));
    assert.strictEqual(text(later, 'th-end-reason'), en['problem.outside.not_reachable'] + ' ' + en['home.vpn']);
    assert.deepStrictEqual(items(later, 'th-problems-list'), []);
});

// The owner's home test: another server on 443, the setup moved nothing (0.9.1), and the page mixed a health run
// from before setup with the dashboard's alert text.
test('status: another server on the port says so in one line, hides the address, and offers Use port 8443', async (t) => {
    const page = await open(t, routes({
        'GET setup': s.ok(ended('works_at_home', 'port_taken')),
        'GET status': s.ok(statusView({ EndState: 'works_at_home', EndReason: 'port_taken', EndAt: '2026-12-12T06:02:00Z' })),
        'GET health': s.ok({ Report: { CheckedAt: '2026-12-12T06:02:30Z', Overall: 'problem', Checks: [{ Id: 'outside', State: 'Problem', Code: 'other_server', Facts: { port: '443' } }] } }),
        'POST setup/move-port': s.ok({ Outcome: 'moved' })
    }));
    assert.strictEqual(text(page, 'th-end'), en['end.works_at_home']);
    assert.strictEqual(text(page, 'th-end-reason'), en['problem.outside.other_server'].replace('{port}', '443'));
    assert.ok(!shown(page, 'th-address-box'), 'no address that reaches another server');
    assert.ok(!shown(page, 'th-phone'), 'a phone would reach the other server');
    assert.strictEqual(text(page, 'th-end-fix-text'), en['fix.movePort'].replace('{port}', '8443'));
    assertNoRawText(page);

    await page.click('th-end-fix-button');
    assert.strictEqual(calls(page, 'POST', 'setup/move-port').length, 1);
    assert.strictEqual(text(page, 'th-notice'), en['movePort.moved'].replace('{port}', '8443'));
});

// The owner's 0.9.2 test: the move takes a minute or two (two outside checks, a map, a health run), the POST was
// held all that time with nothing on screen, and a proxy in front of Jellyfin cut it, so the page said it couldn't
// reach Jellyfin although the move had worked. Now the POST only starts it and the page asks how it went.
const portTaken = (extra) => routes(Object.assign({
    'GET setup': s.ok(ended('works_at_home', 'port_taken')),
    'GET status': s.ok(statusView({ EndState: 'works_at_home', EndReason: 'port_taken', EndAt: '2026-12-12T06:02:00Z' })),
    'GET health': s.ok({ Report: { CheckedAt: '2026-12-12T06:02:30Z', Overall: 'problem', Checks: [{ Id: 'outside', State: 'Problem', Code: 'other_server', Facts: { port: '443' } }] } })
}, extra));

test('status: Use port 8443 says it is working, asks until the move ends, then says how it ended', async (t) => {
    // Before the press (the page's own look at load) and after the move: none running.
    let pressed = false;
    let polls = 0;
    const answers = [s.ok({ Running: true, Outcome: null }), s.fail(502, 'bad_gateway'), s.ok({ Running: false, Outcome: 'moved' })];
    const page = await open(t, portTaken({
        'POST setup/move-port': () => { pressed = true; return s.ok({ Outcome: 'started' }); },
        'GET setup/move-port': () => {
            if (!pressed || answers.length === 0) { return s.ok({ Running: false, Outcome: pressed ? 'moved' : null }); }
            polls++;
            return answers.shift();
        }
    }));
    await page.click('th-end-fix-button');
    assert.strictEqual(text(page, 'th-notice'), en['movePort.working'].replace('{port}', '8443'));
    assert.ok(!shown(page, 'th-error'), 'no error while it runs');
    assert.ok(!shown(page, 'th-end-fix'), 'the button is not offered while it runs');

    await page.win.tick(page.mod.MOVE_POLL_MS);
    assert.strictEqual(polls, 1);
    assert.strictEqual(text(page, 'th-notice'), en['movePort.working'].replace('{port}', '8443'));

    await page.win.tick(page.mod.MOVE_POLL_MS);
    assert.strictEqual(polls, 2, 'a lost answer is asked again');
    assert.ok(!shown(page, 'th-error'), 'one lost answer is not an error');

    await page.win.tick(page.mod.MOVE_POLL_MS);
    assert.strictEqual(polls, 3);
    assert.strictEqual(text(page, 'th-notice'), en['movePort.moved'].replace('{port}', '8443'));
    const after = calls(page, 'GET', 'setup/move-port').length;
    await page.win.tick(page.mod.MOVE_POLL_MS * 3);
    assert.strictEqual(calls(page, 'GET', 'setup/move-port').length, after, 'it stops asking once the move ended');
});

// The owner's 0.9.3 test, with the status and health from the diagnostics (address redacted): the move ended
// "failed" within seconds, and the page said "Couldn't reach Jellyfin" over the still-showing "Moving" line.
test('status: a move that fails says so, on the status the owner had', async (t) => {
    const owners = statusView({
        EndState: 'works_at_home', EndReason: 'port_taken', EndAt: '2026-12-12T08:09:15.5763654+00:00',
        LastHealth: '2026-12-12T08:09:15.6037455+00:00', LastHealthAgeSeconds: 67, Overall: 'problem',
        Router: { ExternalPort: 443, InternalPort: 8443, ServerAddress: '192.168.1.165', Protocol: 'TCP' },
        Drift: [{ Key: 'network.KnownProxies', State: 'InEffect' }, { Key: 'network.PublishedServerUriBySubnet', State: 'InEffect' }],
        Attention: [{ Id: 'router_lease', Fingerprint: '1', Fix: null, Values: null }],
        RouterOutcome: 'MappedWithLease', ShowPublicNote: true,
        Update: { Enabled: true, Running: '12.4.0', Latest: '12.4.0', Newer: false, CheckedAt: '2026-12-12T05:33:14.8038475+00:00', ReleaseUrl: null, DockerImage: null },
        FirewallSteps: null, FirewallPrompting: false
    });
    const report = {
        CheckedAt: '2026-12-12T08:09:15.6037455+00:00', Overall: 'problem', Checks: [
            { Id: 'certificate', State: 'Ok', Code: 'ok', Facts: { expires: '2027-03-12' } },
            { Id: 'listener', State: 'Ok', Code: 'open', Facts: null },
            { Id: 'settings', State: 'Ok', Code: 'in_effect', Facts: null },
            { Id: 'router', State: 'Off', Code: 'no_forward', Facts: null },
            { Id: 'address', State: 'Ok', Code: 'up_to_date', Facts: null },
            { Id: 'outside', State: 'Problem', Code: 'other_server', Facts: { ran: '2026-12-12T08:09:15.6037455+00:00', via: 'http', port: '443' } }
        ],
        PhoneTest: { Status: 'None', ExpiresAt: null, HitAt: null, Family: null, Port: null }, Hairpin: null
    };
    const page = await open(t, routes({
        'GET setup': s.ok(ended('works_at_home', 'port_taken')),
        'GET status': s.ok(owners),
        'GET health': s.ok({ Report: report, Stale: false }),
        'GET ports': s.ok([]),
        'POST setup/move-port': s.ok({ Outcome: 'started' }),
        'GET setup/move-port': s.ok({ Running: false, Outcome: 'failed' })
    }));
    await page.click('th-end-fix-button');
    await page.win.tick(page.mod.MOVE_POLL_MS);
    assert.ok(!shown(page, 'th-error'), 'an error: ' + text(page, 'th-error') + ' ' + JSON.stringify(page.consoleCalls));
    assert.strictEqual(text(page, 'th-notice'), en['movePort.failed']);
});

test('status: when every poll is lost, the Moving line goes and the error stands alone', async (t) => {
    const page = await open(t, portTaken({
        'POST setup/move-port': s.ok({ Outcome: 'started' }),
        'GET setup/move-port': s.fail(502, '')
    }));
    await page.click('th-end-fix-button');
    await page.win.tick(page.mod.MOVE_POLL_MS * (page.mod.MOVE_GIVE_UP_POLLS + 5));
    assert.ok(shown(page, 'th-error'));
    assert.ok(!shown(page, 'th-notice'), 'still says: ' + text(page, 'th-notice'));
});

// The page said "Couldn't reach Jellyfin" for what may have been a fault in the page itself, so nobody could tell.
test('a fault in the page says so, not that Jellyfin could not be reached, and the browser reports it', async (t) => {
    const page = await open(t, portTaken({
        'POST setup/move-port': () => { throw new TypeError('boom in the page'); }
    }));
    const reported = [];
    page.win.reportError = (e) => reported.push(e);
    await page.click('th-end-fix-button');
    assert.strictEqual(text(page, 'th-error'), en['error.page']);
    assert.deepStrictEqual(reported.map((e) => e.message), ['boom in the page']);
});

test('status: waiting for the router says so, offers Run checks now, and shows the address with its port, marked as not working yet', async (t) => {
    const page = await open(t, routes({
        'GET setup': s.ok(ended('works_at_home', 'router_waiting')),
        'GET status': s.ok(statusView({ EndState: 'works_at_home', EndReason: 'router_waiting', EndAt: '2026-12-12T06:02:00Z', Address: 'https://' + HOST + ':8443', Router: { ExternalPort: 8443, InternalPort: 8443, ServerAddress: '192.168.1.50', Protocol: 'TCP' } })),
        'GET health': s.ok({ Report: { CheckedAt: '2026-12-12T06:02:30Z', Overall: 'ok', Checks: [{ Id: 'outside', State: 'CouldNotTell', Code: 'router_waiting', Facts: { reason: 'timeout' } }] } }),
        'POST health/run': s.ok({})
    }));
    assert.strictEqual(text(page, 'th-end'), en['end.works_at_home']);
    assert.strictEqual(text(page, 'th-end-reason'), en['home.router_waiting']);
    assert.strictEqual(text(page, 'th-end-fix-text'), en['statusPage.runChecks']);
    // Owner's test: with no address shown, people used the domain name above, which has no port.
    assert.ok(shown(page, 'th-address-box'));
    assert.strictEqual(text(page, 'th-address'), 'https://' + HOST + ':8443');
    assert.ok(shown(page, 'th-address-note'));
    assert.strictEqual(text(page, 'th-address-note'), en['statusPage.addressNotYet']);
    assert.ok(!shown(page, 'th-address-open') && !shown(page, 'th-address-qr-show'), 'Open offered for an address that does not work yet');
    assertNoRawText(page);

    await page.click('th-end-fix-button');
    assert.strictEqual(calls(page, 'POST', 'health/run').length, 1);
});

test('status: a move that ends waiting for the router says so', async (t) => {
    const page = await open(t, portTaken({
        'POST setup/move-port': s.ok({ Outcome: 'started' }),
        'GET setup/move-port': s.ok({ Running: false, Outcome: 'waiting' })
    }));
    await page.click('th-end-fix-button');
    await page.win.tick(page.mod.MOVE_POLL_MS);
    assert.strictEqual(text(page, 'th-notice'), en['movePort.waiting'].replace('{port}', '8443'));
});

// The owner's console on 0.9.4: "t.toLowerCase is not a function at createElement ... at button ... at
// renderAttention". Jellyfin's polyfill takes (name, 'is-name'); a browser without it takes { is }.
test('Jellyfin buttons are made the way the page finds createElement, with the polyfill and without', async (t) => {
    for (const nativeElements of [false, true]) {
        const page = await s.startPage(routes({
            'GET setup': s.ok(ended('works_at_home', 'port_taken')),
            'GET status': s.ok(statusView({ EndState: 'works_at_home', EndReason: 'port_taken', Attention: [{ Id: 'router_lease', Fingerprint: '1', Fix: null, Values: null }] }))
        }), { nativeElements });
        t.after(() => page.restoreConsole());
        await page.show();
        assert.ok(!shown(page, 'th-error'), 'an error: ' + text(page, 'th-error'));
        assert.strictEqual(attentionTexts(page).length, 1);
        assert.strictEqual(attentionButton(page, 0, 0).getAttribute('is'), 'emby-button');
        const buttons = page.doc.created.filter((c) => c.tag === 'button');
        assert.ok(buttons.length > 0);
        assert.deepStrictEqual(buttons.map((c) => c.ext).slice(-1), nativeElements ? [{ is: 'emby-button' }] : ['emby-button']);
    }
});

// The owner's test on 0.9.5: the router guide showed its note and no steps. The server sends whole text keys
// ("guide.step.path"); the page and these tests' fake guides used short ones, so the tests passed and the page drew
// nothing. The keys here come from RouterGuides.cs itself.
test('the router guide draws every step the server can send, with the keys the server sends', async (t) => {
    const cs = s.readText(require('node:path').join(s.WEB, '..', 'Router', 'Guide', 'RouterGuides.cs'));
    const keys = (prefix) => Array.from(cs.matchAll(/internal const string \w+ = "([A-Za-z.]+)";/g)).map((m) => m[1]).filter((k) => k.startsWith(prefix));
    const steps = keys('guide.step.');
    const fields = keys('guide.field.');
    assert.ok(steps.length >= 6 && fields.length >= 4, 'the keys were not read: ' + steps.concat(fields).join(', '));
    steps.concat(fields).forEach((k) => assert.ok(en[k], 'no text for ' + k));

    const values = { url: 'http://192.168.1.1', path: 'Advanced > Port forwarding', where: 'LAN settings' };
    const page = await open(t, routes({
        'GET setup': s.ok(ended('works_at_home', 'not_reachable')),
        'GET status': s.ok(statusView({ EndState: 'works_at_home', EndReason: 'not_reachable', RouterOutcome: 'manual_NoRouter' })),
        'GET router/guide': s.ok({
            Guide: { Key: 'verizon', Name: 'Verizon (Fios)', IsGeneric: false, NoInbound: false, Path: values.path, Note: 'A note.', Source: null,
                Fields: fields.map((k) => ({ Key: k, Value: 'x' })), Steps: steps.map((k) => ({ Key: k, Values: values })) },
            Matched: true, Choices: []
        })
    }));
    assert.strictEqual(items(page, 'th-guide-steps').length, steps.length);
    assert.ok(items(page, 'th-router-values').some((v) => v === en['guide.field.service'] + ': x'), 'the service name line');
});

// The owner's test on 0.9.5: after a reload mid-move the page offered "Use port 8443" again.
test('status: a move still going when the page loads is shown and followed, and its button is not offered', async (t) => {
    const answers = [s.ok({ Running: true, Outcome: null }), s.ok({ Running: true, Outcome: null }), s.ok({ Running: false, Outcome: 'moved' })];
    const page = await open(t, portTaken({
        'GET setup/move-port': () => answers.shift() || s.ok({ Running: false, Outcome: 'moved' })
    }));
    assert.ok(!shown(page, 'th-end-fix'), 'Use port 8443 offered while the move runs');
    assert.strictEqual(text(page, 'th-notice'), en['movePort.working'].replace('{port}', '8443'));
    assert.strictEqual(calls(page, 'POST', 'setup/move-port').length, 0);

    await page.win.tick(page.mod.MOVE_POLL_MS);
    assert.ok(!shown(page, 'th-end-fix'));
    await page.win.tick(page.mod.MOVE_POLL_MS);
    assert.strictEqual(text(page, 'th-notice'), en['movePort.moved'].replace('{port}', '8443'));
});

test('status: with no move going, the page loads as before and offers the button', async (t) => {
    const page = await open(t, portTaken({ 'GET setup/move-port': s.ok({ Running: false, Outcome: null }) }));
    assert.ok(shown(page, 'th-end-fix'));
    assert.ok(!shown(page, 'th-notice'));
});

test('status: a check still going when the page loads says so, offers no Run checks, and redraws when it ends', async (t) => {
    const page = await open(t, routes({
        'GET setup': s.ok(ended('working')),
        'GET health': seq([s.ok({ Report: null, Stale: true, Running: true }), s.ok({ Report: null, Stale: true, Running: true }), s.ok({ Report: null, Stale: false, Running: false })])
    }));
    assert.strictEqual(text(page, 'th-checked'), en['statusPage.checking']);
    assert.ok(!shown(page, 'th-run-checks'), 'Run checks now offered while a check runs');

    await page.win.tick(page.mod.MOVE_POLL_MS);
    assert.ok(!shown(page, 'th-run-checks'));
    await page.win.tick(page.mod.MOVE_POLL_MS);
    assert.ok(shown(page, 'th-run-checks'));
    assert.notStrictEqual(text(page, 'th-checked'), en['statusPage.checking']);
    assert.strictEqual(calls(page, 'POST', 'health/run').length, 0);
});

test('status: when the fix is Run checks now, the details do not offer the same button again', async (t) => {
    const page = await open(t, routes({
        'GET setup': s.ok(ended('works_at_home', 'router_waiting')),
        'GET status': s.ok(statusView({ EndState: 'works_at_home', EndReason: 'router_waiting' }))
    }));
    assert.ok(shown(page, 'th-end-fix'));
    assert.strictEqual(page.el('th-end-fix-button').getAttribute('data-fix'), 'check_now');
    assert.ok(!shown(page, 'th-run-checks'), 'two Run checks now buttons');
});

test('status: when the fix is Restart, the waiting settings keep their line but not a second Restart', async (t) => {
    const page = await open(t, routes({
        'GET setup': s.ok(ended('working')),
        'GET status': s.ok(statusView({ Drift: [{ Key: 'network.KnownProxies', State: 'SavedNotInEffect' }] })),
        'GET health': s.ok({ Report: { CheckedAt: '2026-12-11T10:00:00Z', Overall: 'problem', Checks: [
            { Id: 'settings', State: 'Problem', Code: 'saved_not_in_effect', Facts: {} }
        ] }, Stale: false })
    }));
    assert.ok(shown(page, 'th-end-fix'));
    assert.strictEqual(page.el('th-end-fix-button').getAttribute('data-fix'), 'restart');
    assert.ok(shown(page, 'th-restart-box'), 'the line stays');
    assert.ok(!shown(page, 'th-restart-now'), 'two Restart buttons');
});

test('status: an admin prompt already open when the page loads says so and offers no second prompt until it is answered', async (t) => {
    const declined = { FirewallOutcome: 'Declined', FirewallSteps: WINDOWS_STEPS };
    const page = await open(t, routes({
        'GET setup': s.ok(ended('working')),
        'GET status': seq([
            s.ok(statusView(Object.assign({ Attention: [PUBLIC_ITEM], FirewallPrompting: true }, declined))),
            s.ok(statusView(Object.assign({ Attention: [PUBLIC_ITEM], FirewallPrompting: true }, declined))),
            s.ok(statusView(Object.assign({ Attention: [PUBLIC_ITEM], FirewallPrompting: false }, declined)))
        ])
    }));
    assert.strictEqual(text(page, 'th-notice'), en['firewall.prompt']);
    assert.strictEqual(page.el('th-attention-list').children[0].children.slice(-1)[0].children.length, 1, 'only Dismiss while the prompt is open');
    assert.ok(shown(page, 'th-firewall') && !shown(page, 'th-firewall-retry'), 'Try again offered while the prompt is open');

    await page.win.tick(page.mod.MOVE_POLL_MS);
    assert.ok(!shown(page, 'th-firewall-retry'));
    await page.win.tick(page.mod.MOVE_POLL_MS);
    assert.ok(shown(page, 'th-firewall-retry'));
    assert.strictEqual(attentionButton(page, 0, 0).children[0].textContent, en['attention.fix.allow_public']);
    assert.ok(!shown(page, 'th-notice'));
    assert.strictEqual(calls(page, 'POST', 'firewall/allow-public').length + calls(page, 'POST', 'firewall/retry').length, 0);
});

test('status: a move that never ends stops asking and says to reload later', async (t) => {
    let pressed = false;
    let polls = 0;
    const page = await open(t, portTaken({
        'POST setup/move-port': () => { pressed = true; return s.ok({ Outcome: 'started' }); },
        'GET setup/move-port': () => {
            if (!pressed) { return s.ok({ Running: false, Outcome: null }); }
            polls++;
            return s.ok({ Running: true, Outcome: null });
        }
    }));
    await page.click('th-end-fix-button');
    await page.win.tick(page.mod.MOVE_POLL_MS * (page.mod.MOVE_GIVE_UP_POLLS + 5));
    assert.strictEqual(polls, page.mod.MOVE_GIVE_UP_POLLS);
    assert.strictEqual(text(page, 'th-notice'), en['movePort.still_running']);
});

test('status: an action that takes a while says it is working, and the words go when it ends', async (t) => {
    let finish;
    const page = await open(t, portTaken({
        'POST setup/move-port': () => ({ status: 200, body: new Promise((resolve) => { finish = resolve; }) })
    }));
    await page.click('th-end-fix-button');
    assert.ok(!shown(page, 'th-notice') || text(page, 'th-notice') !== en['page.working'], 'not at once');
    await page.win.tick(page.mod.WORKING_AFTER_MS);
    assert.ok(shown(page, 'th-notice'));
    assert.strictEqual(text(page, 'th-notice'), en['page.working']);

    finish({ Outcome: 'moved' });
    await s.flush();
    assert.strictEqual(text(page, 'th-notice'), en['movePort.moved'].replace('{port}', '8443'));
});

test('status: a health run from before setup ended is not shown, and the details are always out, never folded', async (t) => {
    const page = await open(t, routes({
        'GET setup': s.ok(ended('working')),
        'GET status': s.ok(statusView({ EndAt: '2026-12-12T06:02:00Z', LastHealth: '2026-12-12T05:33:00Z' })),
        'GET health': s.ok({ Report: { CheckedAt: '2026-12-12T05:33:00Z', Overall: 'problem', Checks: [
            { Id: 'outside', State: 'Problem', Code: 'not_reachable', Facts: {} },
            { Id: 'router', State: 'Off', Code: 'no_forward', Facts: {} }
        ] } })
    }));
    assert.strictEqual(text(page, 'th-end'), en['end.working']);
    assert.ok(!shown(page, 'th-end-reason') && !shown(page, 'th-end-fix'));
    assert.ok(shown(page, 'th-address-box'));
    assert.ok(shown(page, 'th-status-details'));
    // Owner's rule: the details are too important and too often wanted to sit in a fold.
    assert.ok(/<div id="th-status-details"/.test(s.readText(s.HTML_FILE)), 'the details are in a fold');
    assert.strictEqual(text(page, 'th-router-line'), en['statusPage.router'].replace('{external}', '443').replace('{address}', '192.168.1.50').replace('{internal}', '8443'));
    assert.deepStrictEqual(items(page, 'th-problems-list'), []);
});

test('the status page never shows the dashboard\'s alert text, for any check and code', async (t) => {
    const codes = Object.keys(en).filter((k) => /^alert\.[a-z]+\.[a-z_]+$/.test(k)).map((k) => k.split('.'));
    assert.ok(codes.length > 10, 'no alert codes to try');
    const checks = codes.map(([, id, code]) => ({ Id: id, State: 'Problem', Code: code, Facts: { port: '443', expires: '2027-01-01T00:00:00Z', reason: 'not_trusted', settings: 'KnownProxies' } }));
    checks.push({ Id: 'listener', State: 'Problem', Code: 'a_code_from_later', Facts: {} });
    const page = await open(t, routes({
        'GET setup': s.ok(ended('working')),
        'GET status': s.ok(statusView({ Overall: 'problem' })),
        'GET health': s.ok({ Report: { Overall: 'problem', Checks: checks } })
    }));
    const seen = [text(page, 'th-end'), text(page, 'th-end-reason')].concat(items(page, 'th-problems-list'));
    assert.strictEqual(seen.length, checks.length + 1, "the state, then one line per problem");
    seen.forEach((line) => assert.ok(line.indexOf('Trailhead\'s page') === -1, line));
    // Every check's own words: none falls back to the general line, and none is a dashboard alert sentence.
    assert.deepStrictEqual(seen.filter((line) => line === en['problem.other']), [en['problem.other']], 'only the unknown code gets the general line');
    const alerts = Object.keys(en).filter((k) => k.indexOf('alert.') === 0 && en[k].indexOf('{') === -1 && en[k].indexOf('Trailhead\'s page') !== -1).map((k) => en[k]);
    alerts.forEach((a) => assert.ok(seen.indexOf(a) === -1, a));
    assertNoRawText(page);
});

test('stopped: the name could not get its address, in words', async (t) => {
    const page = await open(t, routes({ 'GET setup': s.ok(ended('stopped', 'address_failed')) }));
    assert.strictEqual(page.controller.phase, 'stopped');
    assert.strictEqual(text(page, 'th-stopped-text'), en['stop.address_failed']);
    assertNoRawText(page);
});

test('status: warnings, problems and router values in words, never a code; manual router values with the reservation', async (t) => {
    const page = await open(t, routes({
        'GET setup': s.ok(ended('works_at_home', 'not_reachable')),
        'GET status': s.ok(statusView({
            EndState: 'works_at_home', EndReason: 'not_reachable', Overall: 'problem', RouterOutcome: 'manual_NoRouter',
            Attention: [{ Id: 'admin_without_password', Fingerprint: '1' }, { Id: 'isp_blocks_443', Fingerprint: '8443', Values: { port: '8443' } }, { Id: 'a_warning_from_later', Fingerprint: 'x' }],
            FirewallOutcome: 'Manual', FirewallSteps: WINDOWS_STEPS
        })),
        'GET health': s.ok({ Report: { Overall: 'problem', Checks: [
            { Id: 'listener', State: 'Problem', Code: 'closed', Facts: { reason: 'not_trusted' } },
            { Id: 'certificate', State: 'Ok', Code: 'ok', Facts: {} },
            { Id: 'router', State: 'Problem', Code: 'something_new', Facts: {} }
        ] } })
    }));
    assert.strictEqual(text(page, 'th-end'), en['end.works_at_home']);
    assert.strictEqual(text(page, 'th-end-reason'), en['problem.listener.closed'].replace('{reason}', en['gate.reason.not_trusted']));
    assert.deepStrictEqual(items(page, 'th-problems-list'), [en['problem.other']]);
    assert.deepStrictEqual(attentionTexts(page), [en['attention.admin_without_password'], en['attention.isp_blocks_443'].replace('{port}', '8443')]);
    assert.strictEqual(text(page, 'th-router-text'), en['router.NoRouter']);
    assert.deepStrictEqual(items(page, 'th-router-values'), ['Outside port: 443', 'Inside port: 8443', "This server's address: 192.168.1.50", 'Protocol: TCP']);
    assert.ok(shown(page, 'th-firewall'));
    assert.strictEqual(text(page, 'th-firewall-text'), en['firewall.Manual']);
    const steps = items(page, 'th-firewall-steps');
    assert.strictEqual(steps.length, 8);
    assert.ok(steps[3].indexOf('C:\\jf\\jellyfin.exe') !== -1 && steps[4].indexOf('8443') !== -1 && steps[6].indexOf('Domain and Private') !== -1 && steps[7].indexOf('Trailhead edge') !== -1);
    assert.ok(!shown(page, 'th-firewall-admin'), 'Windows gets no command to paste');
    assert.ok(s.readText(s.HTML_FILE).indexOf('DHCP reservation') !== -1);
    assertNoRawText(page);
});

test('status: Docker gets the ports line first, host networking only as the way to reach the router, with its cost', async (t) => {
    const page = await open(t, routes({
        'GET setup': s.ok(ended('works_at_home', 'not_proven')),
        'GET status': s.ok(statusView({ EndState: 'works_at_home', EndReason: 'not_proven', DockerPorts: 'ports:\n  - "8443:8443"\n', RouterOutcome: 'docker' }))
    }));
    assert.ok(shown(page, 'th-docker') && !shown(page, 'th-router'));
    assert.strictEqual(text(page, 'th-docker-ports'), 'ports:\n  - "8443:8443"\n');
    const html = s.readText(s.HTML_FILE);
    assert.ok(html.indexOf('id="th-docker-ports"') < html.indexOf('Host networking'), 'the ports line comes first');
    assert.ok(/Host networking lets Trailhead do it, but gives the container the host's whole network\./.test(en['router.docker.hostNetwork']));
});

test('status: drift lists what changed with Put it back, which restores that one setting', async (t) => {
    const page = await open(t, routes({
        'GET setup': s.ok(ended('working')),
        'GET status': s.ok(statusView({ Drift: [{ Key: 'network.KnownProxies', State: 'Changed' }, { Key: 'network.EnableRemoteAccess', State: 'InEffect' }] })),
        'POST drift/network.KnownProxies/restore': s.ok({ Key: 'network.KnownProxies', Outcome: 'Restored' })
    }));
    assert.ok(shown(page, 'th-drift'));
    const li = page.el('th-drift-list').children;
    assert.strictEqual(li.length, 1);
    assert.strictEqual(li[0].children[0].textContent.trim(), en['drift.Changed'].replace('{setting}', en['setting.network.KnownProxies']));
    li[0].children[1].children[0].dispatch('click');
    await s.flush();
    assert.strictEqual(calls(page, 'POST', 'drift/network.KnownProxies/restore').length, 1);
    assert.strictEqual(text(page, 'th-notice'), en['drift.done'].replace('{setting}', en['setting.network.KnownProxies']));
});

test('status: a damaged journal is shown with its acknowledge button', async (t) => {
    const page = await open(t, routes({
        'GET setup': s.ok(ended('working')),
        'GET status': seq([s.ok(statusView({ JournalDamaged: true })), s.ok(statusView())]),
        'POST journal/acknowledge': s.ok({ Damaged: false })
    }));
    assert.ok(shown(page, 'th-journal'));
    await page.click('th-journal-ack');
    assert.strictEqual(calls(page, 'POST', 'journal/acknowledge').length, 1);
    assert.ok(!shown(page, 'th-journal'));
});

// ---------------------------------------------------------------- Public network

const PUBLIC_ITEM = { Id: 'windows_public_network', Fingerprint: '1', Fix: 'allow_public' };

async function clickNode(node) {
    node.focus();
    node.dispatch('click');
    await s.flush();
}

test('on a Public network the attention item carries the one button; done drops the item', async (t) => {
    const page = await open(t, routes({
        'GET setup': s.ok(ended('working')),
        'GET status': seq([s.ok(statusView({ Attention: [PUBLIC_ITEM] })), s.ok(statusView())]),
        'POST firewall/allow-public': s.ok({ Outcome: 'Added', Command: null })
    }));
    assert.deepStrictEqual(attentionTexts(page), [en['attention.windows_public_network']]);
    assert.ok(!shown(page, 'th-public'), 'one place for it, not a second box');
    const fix = attentionButton(page, 0, 0);
    assert.strictEqual(fix.children[0].textContent, en['attention.fix.allow_public']);
    await clickNode(fix);
    assert.strictEqual(calls(page, 'POST', 'firewall/allow-public').length, 1);
    assert.strictEqual(text(page, 'th-notice'), en['public.added']);
    assert.ok(!shown(page, 'th-attention'));
});

test('Trust my proxy on the status page names the address and sends that one back', async (t) => {
    const item = { Id: 'untrusted_proxy', Fingerprint: 'h', Fix: 'trust_proxy', Values: { address: '192.168.1.2' } };
    const page = await open(t, routes({
        'GET setup': s.ok(ended('proxy_kept')),
        'GET status': seq([s.ok(statusView({ Attention: [item] })), s.ok(statusView())]),
        'POST proxy/trust': s.ok({ Outcome: 'Applied' })
    }));
    assert.ok(attentionTexts(page)[0].includes('192.168.1.2'));
    const fix = attentionButton(page, 0, 0);
    assert.ok(fix.children[0].textContent.includes('192.168.1.2'), 'the button names the address');
    await clickNode(fix);
    assert.deepStrictEqual(calls(page, 'POST', 'proxy/trust').map((r) => r.body), [{ Address: '192.168.1.2' }]);
});

test('a declined admin prompt gives click-by-click steps and Try again, never a command; it never says switch to Private', async (t) => {
    const page = await open(t, routes({
        'GET setup': s.ok(ended('working')),
        'GET status': s.ok(statusView({ Attention: [PUBLIC_ITEM] })),
        'POST firewall/allow-public': seq([s.ok({ Outcome: 'Declined', Command: null, Steps: Object.assign({}, WINDOWS_STEPS, { Name: 'Trailhead edge-public', Profiles: 'public' }) }), s.ok({ Outcome: 'Added' })])
    }));
    await clickNode(attentionButton(page, 0, 0));
    assert.ok(shown(page, 'th-public') && shown(page, 'th-public-manual'));
    assert.strictEqual(text(page, 'th-public-result'), en['firewall.Declined']);
    const steps = items(page, 'th-public-steps');
    assert.strictEqual(steps.length, 8);
    assert.ok(steps[6].indexOf('Public') !== -1 && steps[7].indexOf('Trailhead edge-public') !== -1);
    await page.click('th-public-retry');
    assert.strictEqual(calls(page, 'POST', 'firewall/allow-public').length, 2);
    const all = JSON.stringify(en) + s.readText(s.HTML_FILE);
    assert.ok(!/(switch|change|set)[^."]{0,40}\bprivate\b/i.test(all), 'advice to switch the network to Private');
});

// ---------------------------------------------------------------- Attention box

test('Dismiss sends the item and its fingerprint, and the item goes', async (t) => {
    const item = { Id: 'double_nat', Fingerprint: '1' };
    const page = await open(t, routes({
        'GET setup': s.ok(ended('working')),
        'GET status': seq([s.ok(statusView({ Attention: [item] })), s.ok(statusView())]),
        'POST attention/dismiss': s.ok({ Dismissed: true })
    }));
    const dismiss = attentionButton(page, 0, 0);
    assert.strictEqual(dismiss.children[0].textContent, en['attention.dismiss']);
    await clickNode(dismiss);
    assert.deepStrictEqual(calls(page, 'POST', 'attention/dismiss').map((r) => r.body), [{ Id: 'double_nat', Fingerprint: '1' }]);
    assert.ok(!shown(page, 'th-attention'));
});

test('Close these sends nothing but the press, and says what happened', async (t) => {
    const item = { Id: 'old_forwards', Fingerprint: 'abc', Fix: 'close_old_forwards', Values: { ports: '8096/TCP, 7359/UDP' } };
    const page = await open(t, routes({
        'GET setup': s.ok(ended('working')),
        'GET status': seq([s.ok(statusView({ Attention: [item] })), s.ok(statusView())]),
        'POST router/close-old': s.ok({ Results: [{ Forward: { ExternalPort: 8096, Protocol: 'TCP', InternalPort: 8096 }, Outcome: 'closed' }] })
    }));
    assert.deepStrictEqual(attentionTexts(page), [en['attention.old_forwards'].replace('{ports}', '8096/TCP, 7359/UDP')]);
    await clickNode(attentionButton(page, 0, 0));
    const sent = calls(page, 'POST', 'router/close-old');
    assert.strictEqual(sent.length, 1);
    assert.strictEqual(sent[0].body, undefined, 'the page never names what to delete');
    assert.strictEqual(text(page, 'th-notice'), en['attention.closed']);
});

test('a newer Jellyfin is in the box near the top, with the image to pull in Docker and only a GitHub link', async (t) => {
    const item = { Id: 'jellyfin_update', Fingerprint: '12.5.0', Values: { latest: '12.5.0', running: '12.4.0', image: 'jellyfin/jellyfin:12.5.0', url: 'https://github.com/jellyfin/jellyfin/releases/tag/v12.5.0' } };
    const page = await open(t, routes({
        'GET setup': s.ok(ended('working')),
        'GET status': s.ok(statusView({ Attention: [item] }))
    }));
    assert.deepStrictEqual(attentionTexts(page), [en['attention.jellyfin_update_docker'].replace('{latest}', '12.5.0').replace('{running}', '12.4.0').replace('{image}', 'jellyfin/jellyfin:12.5.0')]);
    const link = page.el('th-attention-list').children[0].children[1];
    assert.strictEqual(link.getAttribute('href'), item.Values.url);
    const html = s.readText(s.HTML_FILE);
    assert.ok(html.indexOf('id="th-attention"') < html.indexOf('id="th-phone"'), 'the box sits near the top');
    assert.ok(html.indexOf('id="th-attention"') < html.indexOf('id="th-router"'));
    assertNoRawText(page);
});

test('the public note shows until seen, once', async (t) => {
    const page = await open(t, routes({
        'GET setup': s.ok(ended('working')),
        'GET status': s.ok(statusView({ ShowPublicNote: true })),
        'POST status/public-note-seen': s.ok({ Seen: true })
    }));
    assert.ok(shown(page, 'th-public-note'));
    await page.click('th-public-note-ok');
    assert.strictEqual(calls(page, 'POST', 'status/public-note-seen').length, 1);
    assert.ok(!shown(page, 'th-public-note'));
});

test('a staging build shows the small test-certificates note, a release build does not', async (t) => {
    const staging = await open(t, routes({
        'GET setup': s.ok(ended('working')),
        'GET status': s.ok(statusView({ TestCertificates: true }))
    }));
    assert.ok(shown(staging, 'th-test-certs'));
    const release = await open(t, routes({
        'GET setup': s.ok(ended('working')),
        'GET status': s.ok(statusView({ TestCertificates: false }))
    }));
    assert.ok(!shown(release, 'th-test-certs'));
});

test('the router settings start folded when the router took the forward, open when it has to be added by hand', async (t) => {
    const done = await open(t, routes({ 'GET setup': s.ok(ended('working')) }));
    assert.ok(shown(done, 'th-router'));
    assert.ok(!done.el('th-router').open);
    const manual = await open(t, routes({
        'GET setup': s.ok(ended('works_at_home', 'not_reachable')),
        'GET status': s.ok(statusView({ EndState: 'works_at_home', EndReason: 'not_reachable', RouterOutcome: 'manual_NoRouter' }))
    }));
    assert.ok(manual.el('th-router').open);
});

test('a saved setting waiting for a restart gets a Restart button, and only the press restarts', async (t) => {
    const page = await open(t, routes({
        'GET setup': s.ok(ended('working')),
        'GET status': s.ok(statusView({ Drift: [{ Key: 'network.KnownProxies', State: 'SavedNotInEffect' }] })),
        'POST restart': s.ok({ Restarting: true })
    }));
    assert.ok(shown(page, 'th-restart-box'));
    assert.strictEqual(calls(page, 'POST', 'restart').length, 0);
    await page.click('th-restart-now');
    assert.strictEqual(calls(page, 'POST', 'restart').length, 1);
    assert.strictEqual(text(page, 'th-notice'), en['restart.started']);
});

test('the outside check opt-out says what it does and saves on change', async (t) => {
    const page = await open(t, routes({
        'GET setup': s.ok(ended('working')),
        'POST settings/checks': s.ok({ OutsideCheckAllowed: false, UpdateCheckAllowed: true })
    }));
    assert.ok(page.el('th-check-outside').checked, 'on by default');
    assert.strictEqual(en['checks.outsideHint'], 'This asks check-host.net to connect to your domain name. They keep a public record of each check.');
    page.el('th-check-outside').checked = false;
    page.el('th-check-outside').dispatch('change');
    await s.flush();
    assert.deepStrictEqual(calls(page, 'POST', 'settings/checks').map((r) => r.body), [{ OutsideCheckAllowed: false, UpdateCheckAllowed: true }]);
});

test('ports: a waiting request has Approve; a refusal is said in words', async (t) => {
    const grant = { Key: 'gametent/udp/50000-50002', PluginId: 'gametent', Purpose: 'Game streaming', Protocol: 'UDP', FirstPort: 50000, LastPort: 50002, State: 'pending', Open: false, Outcome: 'waiting', Command: null, NeedsRouterForward: true };
    const local = { Key: 'gametent/udp/50010-50010', PluginId: 'gametent', Purpose: 'LAN discovery', Protocol: 'UDP', FirstPort: 50010, LastPort: 50010, State: 'pending', Open: false, Outcome: 'waiting', Command: null, NeedsRouterForward: false, NeedsHostFirewall: true };
    const closing = { Key: 'gametent/tcp/50020-50020', PluginId: 'gametent', Purpose: 'x', Protocol: 'TCP', FirstPort: 50020, LastPort: 50020, State: 'approved', Open: true, Outcome: 'closed', Command: null, NeedsRouterForward: true, Closing: true };
    const page = await open(t, routes({
        'GET setup': s.ok(ended('working')),
        'GET ports': s.ok({ AutoApprove: false, Grants: [grant, local, closing] }),
        'POST ports/approve': s.ok({ Refused: 'port_in_use', Ports: { AutoApprove: false, Grants: [grant] } })
    }));
    assert.ok(shown(page, 'th-ports') && !shown(page, 'th-ports-none'));
    // Whether a range reaches the internet is part of what the admin approves.
    assert.strictEqual(page.el('th-ports-list').children[1].children[0].textContent.indexOf('gametent: UDP 50010, ' + en['ports.reach.local'] + ' (LAN discovery)'), 0);
    assert.ok(page.el('th-ports-list').children[2].children[0].textContent.indexOf(en['ports.state.closing']) > 0);
    const li = page.el('th-ports-list').children[0];
    assert.strictEqual(li.children[0].textContent.indexOf('gametent: UDP 50000-50002, ' + en['ports.reach.internet'] + ' (Game streaming)'), 0);
    await clickNode(li.children[1].children[0]);
    assert.deepStrictEqual(calls(page, 'POST', 'ports/approve').map((r) => r.body), [{ Key: grant.Key }]);
    assert.strictEqual(text(page, 'th-notice'), en['ports.refused'].replace('{reason}', en['ports.status.port_in_use']));
});

test('the router guide: matched by the router, the picker changes it, every step in words', async (t) => {
    const guide = (key, name, generic) => ({
        Key: key, Name: name, IsGeneric: generic, NoInbound: false, Path: 'Advanced > Port forwarding', Note: null, Source: 'https://example.com/help',
        Fields: [{ Key: 'guide.field.externalPort', Value: '443' }, { Key: 'guide.field.protocol', Value: 'TCP' }],
        Steps: [{ Key: 'guide.step.open', Values: { url: 'http://192.168.1.1' } }, { Key: 'guide.step.path', Values: { path: 'Advanced > Port forwarding' } }, { Key: 'guide.step.add', Values: {} }]
    });
    const page = await open(t, routes({
        'GET setup': s.ok(ended('works_at_home', 'not_reachable')),
        'GET status': s.ok(statusView({ EndState: 'works_at_home', EndReason: 'not_reachable', RouterOutcome: 'manual_NoRouter' })),
        'GET router/guide': s.ok({ Guide: guide('asus', 'ASUS', false), Matched: true, Choices: [{ Key: 'asus', Name: 'ASUS' }, { Key: 'netgear', Name: 'NETGEAR' }] }),
        'GET router/guide?key=netgear': s.ok({ Guide: guide('netgear', 'NETGEAR', false), Matched: true, Choices: [{ Key: 'asus', Name: 'ASUS' }, { Key: 'netgear', Name: 'NETGEAR' }] })
    }));
    assert.ok(shown(page, 'th-guide'));
    assert.strictEqual(text(page, 'th-guide-matched'), en['guide.matched'].replace('{name}', 'ASUS'));
    assert.deepStrictEqual(items(page, 'th-guide-steps'), [
        en['guide.step.open'].replace('{url}', 'http://192.168.1.1'), en['guide.step.path'].replace('{path}', 'Advanced > Port forwarding'), en['guide.step.add']]);
    page.el('th-guide-pick').value = 'netgear';
    page.el('th-guide-pick').dispatch('change');
    await s.flush();
    assert.strictEqual(calls(page, 'GET', 'router/guide?key=netgear').length, 1);
    assert.ok(!shown(page, 'th-guide-matched'), 'picked, not matched');
    assertNoRawText(page);
});

// ---------------------------------------------------------------- the phone test

function phoneRoutes(extra) {
    return routes(Object.assign({
        'GET setup': s.ok(ended('works_at_home', 'not_proven')),
        'GET status': s.ok(statusView({ EndState: 'works_at_home', EndReason: 'not_proven' })),
        'POST phone-test': s.ok({ Url: 'https://' + HOST + '/.trailhead/phone/0123456789abcdef0123456789abcdef', ExpiresAt: 'x' }),
        'GET phone-test/qr': s.ok('<svg xmlns="http://www.w3.org/2000/svg"></svg>')
    }, extra || {}));
}

test('phone test: a link and its QR, Wi-Fi off, the page polls; a hit from home says so; a pass records working', async (t) => {
    const page = await open(t, phoneRoutes({
        'GET phone-test': seq([s.ok({ Status: 'None' }), s.ok({ Status: 'Waiting' }), s.ok({ Status: 'FromHome' }), s.ok({ Status: 'Passed' })]),
        'POST setup/run': s.ok(runner({ State: 'running', Step: 'OutsideCheck' }))
    }));
    assert.ok(shown(page, 'th-phone'));
    assert.strictEqual(text(page, 'th-end-reason'), en['home.not_proven']);
    await page.click('th-phone-start');
    assert.ok(shown(page, 'th-phone-box'));
    assert.ok(page.el('th-phone-qr').getAttribute('src').indexOf('data:image/svg+xml') === 0);
    assert.strictEqual(page.el('th-phone-url').value.indexOf('https://' + HOST + '/.trailhead/phone/'), 0);
    assert.strictEqual(text(page, 'th-phone-state'), en['phone.waiting']);
    assert.ok(shown(page, 'th-phone-failed'));

    await page.win.tick(3000);
    assert.strictEqual(text(page, 'th-phone-state'), en['phone.waiting']);
    await page.win.tick(3000);
    assert.strictEqual(text(page, 'th-phone-state'), en['phone.fromHome']);
    await page.win.tick(3000);
    assert.strictEqual(text(page, 'th-phone-state'), en['phone.passed']);
    assert.strictEqual(calls(page, 'POST', 'setup/run').length, 1, 'the pass is handed to the runner as proof');
    assert.ok(!shown(page, 'th-phone-failed'));
});

test('phone test: the status as a number works too, and an expired link offers a new one', async (t) => {
    const page = await open(t, phoneRoutes({ 'GET phone-test': seq([s.ok({ Status: 0 }), s.ok({ Status: 4 })]) }));
    await page.click('th-phone-start');
    await page.win.tick(3000);
    assert.strictEqual(text(page, 'th-phone-state'), en['phone.expired']);
    assert.ok(shown(page, 'th-phone-new'));
    await page.click('th-phone-new');
    assert.strictEqual(calls(page, 'POST', 'phone-test').length, 2);
});

test('phone test: it did not work, Trailhead tries 10443 once with a new link; failing again closes it and says why', async (t) => {
    const page = await open(t, phoneRoutes({
        'GET phone-test': s.ok({ Status: 'Waiting' }),
        'POST setup/phone-failed': seq([s.ok({ Outcome: 'trying', Port: 10443 }), s.ok({ Outcome: 'released', Port: null })]),
        'POST phone-test': seq([
            s.ok({ Url: 'https://' + HOST + '/.trailhead/phone/' + 'a'.repeat(32), ExpiresAt: 'x' }),
            s.ok({ Url: 'https://' + HOST + ':10443/.trailhead/phone/' + 'b'.repeat(32), ExpiresAt: 'x' })
        ])
    }));
    await page.click('th-phone-start');
    await page.click('th-phone-failed');
    assert.strictEqual(calls(page, 'POST', 'setup/phone-failed').length, 1);
    assert.strictEqual(calls(page, 'POST', 'phone-test').length, 2, 'a new link for the new port');
    assert.ok(page.el('th-phone-url').value.indexOf(':10443/') !== -1);
    assert.strictEqual(text(page, 'th-phone-state'), en['phone.trying'].replace('{port}', '10443'));
    // The next poll still says Waiting; the line that says why there's a new link has to stay.
    await page.win.tick(3000);
    await page.win.tick(3000);
    assert.strictEqual(text(page, 'th-phone-state'), en['phone.trying'].replace('{port}', '10443'));

    await page.click('th-phone-failed');
    assert.strictEqual(text(page, 'th-phone-state'), en['phone.released'].replace('{port}', '10443'));
    assert.ok(!shown(page, 'th-phone-failed'));
    assertNoRawText(page);
});

test('phone test: a link still live when the page opens comes back with its address, QR and polling', async (t) => {
    const live = 'https://' + HOST + '/.trailhead/phone/' + 'c'.repeat(32);
    const page = await open(t, phoneRoutes({ 'GET phone-test': s.ok({ Status: 'Waiting', Url: live }) }));
    assert.strictEqual(calls(page, 'POST', 'phone-test').length, 0, 'no new link while one is live');
    assert.ok(shown(page, 'th-phone-box'));
    assert.strictEqual(page.el('th-phone-url').value, live);
    assert.ok(page.el('th-phone-qr').getAttribute('src').indexOf('data:image/svg+xml') === 0);
    assert.strictEqual(text(page, 'th-phone-state'), en['phone.waiting']);
    assert.ok(page.win.activeTimers() > 0);
});

test('phone test: leaving the page stops its polling', async (t) => {
    const page = await open(t, phoneRoutes({ 'GET phone-test': s.ok({ Status: 'Waiting' }) }));
    await page.click('th-phone-start');
    assert.ok(page.win.activeTimers() > 0);
    page.dom.view.dispatch('viewhide');
    assert.strictEqual(page.win.activeTimers(), 0);
});

// ---------------------------------------------------------------- Remove

test('Remove: the list, keep-checkboxes and the restart note; the choices are sent and the page waits for the restart', async (t) => {
    const plan = {
        Settings: [{ Id: 's1', Key: 'network.KnownProxies' }, { Id: 's2', Key: 'network.PublishedServerUriBySubnet' }],
        Forwards: [{ ExternalPort: 443 }],
        FirewallRules: [{ Name: 'Trailhead edge' }],
        Name: HOST, DeletesName: true, HasCertificate: true, RestartNeeded: true
    };
    const page = await open(t, routes({
        'GET setup': seq([s.ok(ended('working')), down(), s.ok(s.setupState({ DynuKey: 'Saved' }))]),
        'GET remove': s.ok(plan),
        'POST remove': s.ok({ Parts: [{ Part: 'router', Outcome: 'done', Items: [] }, { Part: 'settings', Outcome: 'kept', Items: [] }, { Part: 'restart', Outcome: 'done', Items: [] }] })
    }));
    await page.click('th-remove-open');
    assert.strictEqual(page.controller.phase, 'remove');
    assert.deepStrictEqual(items(page, 'th-remove-list'), ['The router forward from outside port 443', 'The firewall rule Trailhead edge', en['remove.listener']]);
    assert.strictEqual(text(page, 'th-remove-name'), en['remove.name'].replace('{name}', HOST));
    assert.ok(shown(page, 'th-remove-restart') && shown(page, 'th-remove-cert-box'));

    // Keep the first setting, and keep the certificate.
    const firstBox = page.el('th-remove-settings').children[0].children[0].children[0];
    firstBox.checked = true;
    page.el('th-remove-cert').checked = false;
    await page.click('th-remove-go');
    assert.deepStrictEqual(calls(page, 'POST', 'remove')[0].body, { Keep: ['s1'], DeleteCertificate: false });
    assert.deepStrictEqual(items(page, 'th-remove-result'), ['Router forwards: Done', 'Jellyfin settings: Kept', 'Restart: Done']);
    assert.ok(shown(page, 'th-restart'));

    await page.win.tick(3000);          // down
    await page.win.tick(3000);          // back, not set up any more
    assert.strictEqual(page.controller.phase, 'name');
});

test('Remove: a name the admin made is kept and the page says so; Cancel goes back', async (t) => {
    const page = await open(t, routes({
        'GET setup': s.ok(ended('working')),
        'GET remove': s.ok({ Settings: [], Forwards: [], FirewallRules: [], Name: HOST, DeletesName: false, HasCertificate: false, RestartNeeded: true })
    }));
    await page.click('th-remove-open');
    assert.strictEqual(text(page, 'th-remove-name'), en['remove.nameNotOurs'].replace('{name}', HOST));
    assert.ok(!shown(page, 'th-remove-settings-box') && !shown(page, 'th-remove-cert-box'));
    await page.click('th-remove-cancel');
    assert.strictEqual(page.controller.phase, 'status');
    assert.strictEqual(calls(page, 'POST', 'remove').length, 0);
});

// ---------------------------------------------------------------- the harness itself

test('a harness given nothing fails: no setup answer leaves no wizard on screen', async (t) => {
    const page = await open(t, { 'GET strings': s.ok(en) });
    assert.strictEqual(page.controller.state, null);
    ['th-step-start', 'th-step-run', 'th-status-page', 'th-interrupted', 'th-stopped'].forEach((id) => assert.ok(!shown(page, id), id));
    assert.throws(() => assertNoRawText({ dom: { all: [] } }), /nothing on screen/);
    assert.throws(() => assertNoRawText({ dom: { all: [new s.FakeElement('p')] } }), /nothing on screen/);
});

// ---------------------------------------------------------------- firewall prompt, block rules, busy buttons

test('setup rule declined: the steps, Try again asks again, and Added hides the box', async (t) => {
    const page = await open(t, routes({
        'GET setup': s.ok(ended('working')),
        'GET status': s.ok(statusView({ FirewallOutcome: 'Declined', FirewallSteps: WINDOWS_STEPS })),
        'POST firewall/retry': s.ok({ Outcome: 'Added', Command: null, Steps: null })
    }));
    assert.ok(shown(page, 'th-firewall'));
    assert.strictEqual(text(page, 'th-firewall-text'), en['firewall.Declined']);
    await page.click('th-firewall-retry');
    assert.strictEqual(calls(page, 'POST', 'firewall/retry').length, 1);
    assert.ok(!shown(page, 'th-firewall'));
    assert.strictEqual(text(page, 'th-notice'), en['firewall.Added']);
});

test('Linux: the exact command is folded under For server admins, next to the plain steps', async (t) => {
    const steps = { Kind: 'ufw', Add: true, Name: 'Trailhead edge', Ports: '8443', Protocol: 'TCP', Program: '/usr/lib/jellyfin/bin/jellyfin', Profiles: 'private,domain' };
    const page = await open(t, routes({
        'GET setup': s.ok(ended('working')),
        'GET status': s.ok(statusView({ FirewallOutcome: 'Manual', FirewallSteps: steps, FirewallCommand: "sudo ufw allow 8443/tcp comment 'Trailhead edge'" }))
    }));
    assert.strictEqual(items(page, 'th-firewall-steps').length, 2);
    assert.ok(shown(page, 'th-firewall-admin'));
    assert.strictEqual(text(page, 'th-firewall-command'), "sudo ufw allow 8443/tcp comment 'Trailhead edge'");
});

test('a prompt that takes a while says to approve it on the server; a quick answer never does', async (t) => {
    let answer;
    const page = await open(t, routes({
        'GET setup': s.ok(ended('working')),
        'GET status': s.ok(statusView({ FirewallOutcome: 'Declined', FirewallSteps: WINDOWS_STEPS })),
        'POST firewall/retry': () => ({ body: new Promise((resolve) => { answer = resolve; }) })
    }));
    const click = page.click('th-firewall-retry');
    await s.flush();
    assert.ok(page.el('th-firewall-retry').disabled, 'busy while the call runs');
    assert.strictEqual(page.el('th-firewall-retry').getAttribute('aria-busy'), 'true');
    await page.win.tick(1000);
    assert.strictEqual(text(page, 'th-notice'), en['firewall.prompt']);
    answer({ Outcome: 'Declined', Steps: WINDOWS_STEPS });
    await click;
    await s.flush();
    assert.ok(!page.el('th-firewall-retry').disabled);
    assert.ok(text(page, 'th-notice') !== en['firewall.prompt']);
});

test('Windows blocking Jellyfin: one item first, its button removes the block rules, and says so', async (t) => {
    const item = { Id: 'windows_blocking', Fingerprint: 'h', Fix: 'remove_blocks', Values: { names: 'jellyfin.exe' } };
    const page = await open(t, routes({
        'GET setup': s.ok(ended('working')),
        'GET status': seq([s.ok(statusView({ Attention: [item, PUBLIC_ITEM] })), s.ok(statusView())]),
        'POST firewall/remove-blocks': s.ok({ Outcome: 'Removed' })
    }));
    const texts = attentionTexts(page);
    assert.strictEqual(texts[0].indexOf('Windows Firewall blocks Jellyfin, so nothing outside this PC can reach it.'), 0);
    assert.ok(texts[0].indexOf('jellyfin.exe') !== -1);
    await clickNode(attentionButton(page, 0, 0));
    assert.strictEqual(calls(page, 'POST', 'firewall/remove-blocks').length, 1);
    assert.strictEqual(text(page, 'th-notice'), en['attention.blocksRemoved']);
});

test('Windows blocking Jellyfin, prompt declined: the steps name the rules, no command', async (t) => {
    const item = { Id: 'windows_blocking', Fingerprint: 'h', Fix: 'remove_blocks', Values: { names: 'jellyfin.exe' } };
    const page = await open(t, routes({
        'GET setup': s.ok(ended('working')),
        'GET status': s.ok(statusView({ Attention: [item] })),
        'POST firewall/remove-blocks': s.ok({ Outcome: 'Declined', Steps: { Kind: 'windows-blocks', Add: false, Name: 'jellyfin.exe', Ports: '', Protocol: '', Program: 'C:\\jf\\jellyfin.exe', Profiles: '' } })
    }));
    await clickNode(attentionButton(page, 0, 0));
    const notice = page.el('th-notice');
    // The steps delete rules, so the sentence says remove, never "add the firewall rule".
    assert.strictEqual(notice.textContent, en['attention.blocksDeclined']);
    assert.ok(!/add/i.test(notice.textContent));
    const steps = notice.children[0];
    assert.strictEqual(steps.tag, 'ol', 'the steps are a numbered list under the sentence');
    assert.strictEqual(steps.children.length, 3);
    assert.ok(steps.children[1].textContent.indexOf('Find the rules named jellyfin.exe') !== -1);
    assert.ok(!/netsh|sudo/.test(JSON.stringify(notice.everything())));
});

const BLOCK_STEPS = { Kind: 'windows-blocks', Add: false, Name: 'jellyfin.exe', Ports: '', Protocol: '', Program: 'C:\\jf\\jellyfin.exe', Profiles: '' };
const BLOCK_ITEM = { Id: 'windows_blocking', Fingerprint: 'h', Fix: 'remove_blocks', Values: { names: 'jellyfin.exe' } };
const TRUST_ITEM = { Id: 'untrusted_proxy', Fingerprint: 'h', Fix: 'trust_proxy', Values: { address: '192.168.1.2' } };
const OLD_ITEM = { Id: 'old_forwards', Fingerprint: 'abc', Fix: 'close_old_forwards', Values: { ports: '8096/TCP' } };
const EDGE_ITEM = { Id: 'edge_moved', Fingerprint: 'e', Fix: 'follow_edge', Values: { port: 8444 } };
const slow = () => { const gate = {}; gate.promise = new Promise((resolve) => { gate.answer = resolve; }); return gate; };

// ---------------------------------------------------------------- messages next to their buttons

test('a prompt notice inside the list that is then rebuilt: the success shows, no error, and the next action works', async (t) => {
    const gate = slow();
    const page = await open(t, routes({
        'GET setup': s.ok(ended('working')),
        'GET status': seq([s.ok(statusView({ Attention: [BLOCK_ITEM, PUBLIC_ITEM] })), s.ok(statusView({ Attention: [PUBLIC_ITEM] }))]),
        'POST firewall/remove-blocks': () => ({ body: gate.promise }),
        'POST health/run': s.ok({})
    }));
    const click = clickNode(attentionButton(page, 0, 0));
    await s.flush();
    await page.win.tick(1000);
    assert.strictEqual(text(page, 'th-notice'), en['firewall.prompt']);
    gate.answer({ Outcome: 'Removed' });
    await click;
    await s.flush();
    assert.ok(page.el('th-error').hidden, 'no "Couldn\'t reach Jellyfin" for a success');
    assert.strictEqual(text(page, 'th-notice'), en['attention.blocksRemoved']);
    assert.ok(!page.el('th-notice').hidden && page.el('th-notice').isConnected);
    await page.click('th-run-checks');
    assert.strictEqual(calls(page, 'POST', 'health/run').length, 1, 'later actions still run');
    assert.ok(page.el('th-error').hidden);
});

test('after Trust and Close these the result is at the top of the Needs attention box, not the top of the page', async (t) => {
    const trust = await open(t, routes({
        'GET setup': s.ok(ended('proxy_kept')),
        'GET status': seq([s.ok(statusView({ Attention: [TRUST_ITEM, PUBLIC_ITEM] })), s.ok(statusView({ Attention: [PUBLIC_ITEM] }))]),
        'POST proxy/trust': s.ok({ Outcome: 'Applied' })
    }));
    await clickNode(attentionButton(trust, 0, 0));
    assert.strictEqual(text(trust, 'th-notice'), en['attention.trusted']);
    assert.strictEqual(trust.el('th-notice').placedAfter, trust.el('th-heading-attention'));

    const close = await open(t, routes({
        'GET setup': s.ok(ended('working')),
        'GET status': seq([s.ok(statusView({ Attention: [OLD_ITEM, PUBLIC_ITEM] })), s.ok(statusView({ Attention: [PUBLIC_ITEM] }))]),
        'POST router/close-old': s.ok({ Results: [] })
    }));
    await clickNode(attentionButton(close, 0, 0));
    assert.strictEqual(text(close, 'th-notice'), en['attention.closed']);
    assert.strictEqual(close.el('th-notice').placedAfter, close.el('th-heading-attention'));
});

test('the Windows firewall steps on the status page sit inside their attention item, with one primary Try again', async (t) => {
    const page = await open(t, routes({
        'GET setup': s.ok(ended('working')),
        'GET status': s.ok(statusView({ Attention: [PUBLIC_ITEM] })),
        'POST firewall/allow-public': s.ok({ Outcome: 'Declined', Command: null, Steps: Object.assign({}, WINDOWS_STEPS, { Name: 'Trailhead edge-public', Profiles: 'public' }) })
    }));
    await clickNode(attentionButton(page, 0, 0));
    assert.ok(shown(page, 'th-public-manual'));
    assert.strictEqual(page.el('th-public').parentNode, page.el('th-attention-list').children[0], 'inside the item, not above Remote access');
    assert.ok(/\bbutton-submit\b/.test(page.el('th-public-retry').attrs.class), 'Try again looks like the firewall box\'s');
    assert.ok(/id="th-public-retry"[^>]*button-submit/.test(s.readText(s.HTML_FILE)));
});

test('a list rebuilt after the steps were shown takes the box home, and the box still works', async (t) => {
    const page = await open(t, routes({
        'GET setup': s.ok(ended('working')),
        'GET status': seq([s.ok(statusView({ Attention: [PUBLIC_ITEM] })), s.ok(statusView())]),
        'POST firewall/allow-public': seq([s.ok({ Outcome: 'Declined', Steps: Object.assign({}, WINDOWS_STEPS, { Profiles: 'public' }) }), s.ok({ Outcome: 'Added' })])
    }));
    await clickNode(attentionButton(page, 0, 0));
    await page.click('th-public-retry');
    assert.strictEqual(calls(page, 'POST', 'firewall/allow-public').length, 2);
    assert.strictEqual(text(page, 'th-notice'), en['public.added']);
    assert.ok(page.el('th-error').hidden);
    assert.ok(page.el('th-public').isConnected);
});

test('the follow_edge Retry: fixed, not followed, a declined prompt with steps, and a failed call', async (t) => {
    const run = async (answer) => {
        const page = await open(t, routes({
            'GET setup': s.ok(ended('working')),
            'GET status': seq([s.ok(statusView({ Attention: [EDGE_ITEM, PUBLIC_ITEM] })), s.ok(statusView({ Attention: [PUBLIC_ITEM] }))]),
            'POST router/follow-edge': answer
        }));
        assert.ok(attentionTexts(page)[0].indexOf('port 8444') !== -1);
        assert.strictEqual(attentionButton(page, 0, 0).children[0].textContent, en['attention.fix.follow_edge']);
        await clickNode(attentionButton(page, 0, 0));
        assert.strictEqual(calls(page, 'POST', 'router/follow-edge').length, 1);
        return page;
    };
    const fixed = await run(s.ok({ Router: [], Firewall: null, MovedTo: null }));
    assert.strictEqual(text(fixed, 'th-notice'), en['attention.edgeFollowed']);
    assert.strictEqual(fixed.el('th-notice').placedAfter, fixed.el('th-heading-attention'));

    const stuck = await run(s.ok({ Router: [], Firewall: null, MovedTo: 8444 }));
    assert.strictEqual(text(stuck, 'th-notice'), en['attention.edgeNotFollowed']);

    const declined = await run(s.ok({ Router: [], MovedTo: null, Firewall: { Outcome: 'Declined', Steps: WINDOWS_STEPS, Command: null } }));
    assert.strictEqual(text(declined, 'th-notice'), en['firewall.Declined']);
    assert.strictEqual(declined.el('th-notice').children[0].children.length, 8, 'the add-rule steps under it');

    const broken = await run(s.fail(500, 'internal'));
    assert.ok(!broken.el('th-error').hidden);
    assert.strictEqual(text(broken, 'th-error'), en['error.internal']);
    assert.ok(!shown(broken, 'th-notice'));
});

// ---------------------------------------------------------------- keyboard focus after an action

test('focus goes back to the button that survives the call: Run checks, Try again, Allow, the by-hand block rules', async (t) => {
    const checks = await open(t, routes({ 'GET setup': s.ok(ended('working')), 'POST health/run': s.ok({}) }));
    await checks.click('th-run-checks');
    assert.strictEqual(checks.active(), checks.el('th-run-checks'));

    const retry = await open(t, routes({
        'GET setup': s.ok(ended('working')),
        'GET status': s.ok(statusView({ FirewallOutcome: 'Declined', FirewallSteps: WINDOWS_STEPS })),
        'POST firewall/retry': s.ok({ Outcome: 'Declined', Steps: WINDOWS_STEPS })
    }));
    await retry.click('th-firewall-retry');
    assert.strictEqual(retry.active(), retry.el('th-firewall-retry'));

    const allow = await open(t, routes({
        'GET setup': s.ok(ended('working')),
        'GET status': s.ok(statusView({ Attention: [PUBLIC_ITEM] })),
        'POST firewall/allow-public': s.ok({ Outcome: 'Declined', Steps: Object.assign({}, WINDOWS_STEPS, { Profiles: 'public' }) })
    }));
    const allowButton = attentionButton(allow, 0, 0);
    await clickNode(allowButton);
    assert.strictEqual(allow.active(), allowButton);

    const blocks = await open(t, routes({
        'GET setup': s.ok(ended('working')),
        'GET status': s.ok(statusView({ Attention: [BLOCK_ITEM] })),
        'POST firewall/remove-blocks': s.ok({ Outcome: 'Manual', Steps: BLOCK_STEPS })
    }));
    const blocksButton = attentionButton(blocks, 0, 0);
    await clickNode(blocksButton);
    assert.strictEqual(blocks.active(), blocksButton);
    assert.strictEqual(text(blocks, 'th-notice'), en['attention.blocksManual']);
});

test('focus goes to the notice when the button was rebuilt away, and is left alone if the person moved it', async (t) => {
    const page = await open(t, routes({
        'GET setup': s.ok(ended('proxy_kept')),
        'GET status': seq([s.ok(statusView({ Attention: [TRUST_ITEM, PUBLIC_ITEM] })), s.ok(statusView({ Attention: [PUBLIC_ITEM] }))]),
        'POST proxy/trust': s.ok({ Outcome: 'Applied' })
    }));
    await clickNode(attentionButton(page, 0, 0));
    assert.strictEqual(page.active(), page.el('th-notice'));

    const gate = slow();
    const moved = await open(t, routes({
        'GET setup': s.ok(ended('working')),
        'POST health/run': () => ({ body: gate.promise })
    }));
    const run = moved.click('th-run-checks');
    await s.flush();
    moved.el('th-key').focus();
    gate.answer({});
    await run;
    assert.strictEqual(moved.active(), moved.el('th-key'));
});

// ---------------------------------------------------------------- the other fixes

test('a failed Run checks puts the last-checked line back, not "Checking" beside the error', async (t) => {
    const page = await open(t, routes({ 'GET setup': s.ok(ended('working')), 'POST health/run': s.fail(500, 'internal') }));
    const before = text(page, 'th-checked');
    assert.ok(before && before !== en['statusPage.checking']);
    await page.click('th-run-checks');
    assert.strictEqual(text(page, 'th-checked'), before);
    assert.strictEqual(text(page, 'th-error'), en['error.internal']);
});

test('the Router step names the step, then a separate sentence: Windows only where the server reported a Windows network', async (t) => {
    const running = (profile) => named({
        Done: ['Key', 'Name', 'Check', 'AdminWarning', 'Certificate', 'JellyfinSettings', 'Restart', 'Gate'],
        Check: { WindowsProfile: profile },
        Runner: runner({ State: 'running', Step: 'Router' })
    });
    const win = await open(t, routes({ 'GET setup': s.ok(running('Private')) }));
    assert.strictEqual(text(win, 'th-run-now'), en['setup.step.Router']);
    assert.strictEqual(text(win, 'th-run-hint'), en['setup.routerPrompt']);
    assert.ok(shown(win, 'th-run-hint'));
    const linux = await open(t, routes({ 'GET setup': s.ok(running('Unknown')) }));
    assert.strictEqual(text(linux, 'th-run-hint'), en['setup.routerPromptOther']);
    assert.ok(!/windows/i.test(text(linux, 'th-run-hint')));
    const other = await open(t, routes({ 'GET setup': s.ok(named({ Done: [], Runner: runner({ State: 'running', Step: 'Certificate' }) })) }));
    assert.ok(!shown(other, 'th-run-hint'));
});

test('an old last check says once what happened and what to do', async (t) => {
    const page = await open(t, routes({
        'GET setup': s.ok(ended('working')),
        'GET status': s.ok(statusView({ LastHealthAgeSeconds: 86400, HealthStale: true }))
    }));
    assert.strictEqual(text(page, 'th-checked'), en['statusPage.checkedDay'] + ' ' + en['statusPage.stale']);
    assert.ok(!/over an hour/.test(text(page, 'th-checked')));
    assert.ok(/Scheduled Tasks/.test(text(page, 'th-checked')));
});

test('the status page says domain name, not name, for the address', async (t) => {
    ['name.current', 'name.change', 'status.nameReady', 'attention.name_taken', 'alert.address.name_gone'].forEach((k) => assert.ok(/domain name/i.test(en[k]), k));
    assert.ok(!/^Name:/.test(en['name.current']));
    const html = s.readText(s.HTML_FILE);
    assert.ok(html.indexOf('>Change domain name<') !== -1 && html.indexOf('>Change name<') === -1);
});

test('the router panel lists the forward once, and gives the fixed-address advice once', async (t) => {
    const guide = (steps) => ({
        Guide: { Key: 'asus', Name: 'ASUS', IsGeneric: false, NoInbound: false, Path: 'Advanced', Note: null, Source: null,
            Fields: [{ Key: 'guide.field.service', Value: 'Trailhead' }, { Key: 'guide.field.externalPort', Value: '443' }, { Key: 'guide.field.internalPort', Value: '8443' }, { Key: 'guide.field.protocol', Value: 'TCP' }, { Key: 'guide.field.device', Value: '192.168.1.50' }],
            Steps: steps },
        Matched: true, Choices: []
    });
    const statusRoutes = { 'GET setup': s.ok(ended('works_at_home', 'not_reachable')), 'GET status': s.ok(statusView({ EndState: 'works_at_home', EndReason: 'not_reachable', RouterOutcome: 'manual_NoRouter' })) };
    const page = await open(t, routes(Object.assign({ 'GET router/guide': s.ok(guide([{ Key: 'guide.step.open', Values: {} }, { Key: 'guide.step.add', Values: {} }, { Key: 'guide.step.reserve', Values: { where: 'LAN settings' } }])) }, statusRoutes)));
    const values = items(page, 'th-router-values');
    assert.strictEqual(values.length, 5, 'ports, address and protocol once, plus the service name');
    assert.ok(values.indexOf(en['guide.field.service'] + ': Trailhead') !== -1);
    assert.ok(s.readText(s.HTML_FILE).indexOf('th-guide-fields') === -1, 'no second list under the router steps');
    assert.ok(!shown(page, 'th-router-reservation'), 'the guide already says to reserve the address');
    assert.strictEqual(items(page, 'th-guide-steps').filter((x) => /reserve|fixed address/i.test(x)).length, 1);

    const noGuide = await open(t, routes(Object.assign({ 'GET router/guide': s.fail(404, 'not_found') }, statusRoutes)));
    assert.ok(shown(noGuide, 'th-router-reservation'), 'without a guide the panel keeps its own line');
    assert.strictEqual(items(noGuide, 'th-router-values').length, 4);
});

test('Changed since setup: one line above Restart, not a per-setting line and a general one', async (t) => {
    const one = await open(t, routes({
        'GET setup': s.ok(ended('working')),
        'GET status': s.ok(statusView({ Drift: [{ Key: 'network.KnownProxies', State: 'SavedNotInEffect' }] }))
    }));
    assert.deepStrictEqual(items(one, 'th-drift-list'), []);
    assert.ok(shown(one, 'th-restart-box'));
    assert.ok(/needs a restart/.test(text(one, 'th-restart-line')) && /restart/i.test(text(one, 'th-restart-line')));
    const two = await open(t, routes({
        'GET setup': s.ok(ended('working')),
        'GET status': s.ok(statusView({ Drift: [{ Key: 'network.KnownProxies', State: 'SavedNotInEffect' }, { Key: 'network.EnableHttps', State: 'SavedNotInEffect' }, { Key: 'network.PublicHttpsPort', State: 'Changed' }] }))
    }));
    assert.strictEqual(items(two, 'th-drift-list').length, 1, 'only the changed setting has a line of its own');
    assert.strictEqual(text(two, 'th-restart-line'), en['restart.needed']);
});

// Pasting the Dynu key is fine; pasting a command is what the admin prompt replaced.
const PASTE = /\b((paste|run|type)\b[^.]{0,40}\bcommand|run this|command prompt|as administrator)\b/i;

test('no text asks anyone to paste or run a command, except the Linux fold for server admins', () => {
    assert.ok(PASTE.test('Run this once in a command prompt opened as administrator:'), 'the pattern finds the old sentence');
    const allowed = new Set(['firewall.command', 'firewall.forAdmins']);
    Object.keys(en).filter((k) => !allowed.has(k)).forEach((k) => {
        assert.ok(!PASTE.test(en[k]), 'asks for a command: ' + k);
    });
    const html = s.readText(s.HTML_FILE).replace(/<details id="th-firewall-admin"[\s\S]*?<\/details>/, '');
    assert.ok(!PASTE.test(html), 'the markup asks for a command');
});

test('a checkbox flipped while another call runs goes back, since nothing was saved', async (t) => {
    let answer;
    const page = await open(t, routes({
        'GET setup': s.ok(ended('working')),
        'GET status': s.ok(statusView()),
        'POST health/run': () => ({ body: new Promise((resolve) => { answer = resolve; }) })
    }));
    const run = page.click('th-run-checks');
    await s.flush();
    page.el('th-check-outside').checked = false;
    await page.el('th-check-outside').dispatch('change');
    await s.flush();
    assert.strictEqual(calls(page, 'POST', 'settings/checks').length, 0);
    assert.strictEqual(page.el('th-check-outside').checked, true);
    answer({});
    await run;
});

test('Copied goes back to Copy after a moment', async (t) => {
    const page = await open(t, routes({ 'GET setup': s.ok(ended('working')) }), { window: { navigator: { language: 'en-US', clipboard: { writeText: () => Promise.resolve() } } } });
    await page.click('th-address-copy');
    await s.flush();
    assert.strictEqual(text(page, 'th-address-copy'), en['page.copied']);
    await page.win.tick(2500);
    assert.strictEqual(text(page, 'th-address-copy'), en['page.copy']);
});

test('the status line above the steps goes once setup has ended', async (t) => {
    const page = await open(t, routes({ 'GET setup': s.ok(ended('working')) }));
    assert.ok(!shown(page, 'th-status'));
});
