// node --test tests/web/*.test.js: the wizard after the name and the status page, against the real markup, a fake
// window with a clock, and a fake ApiClient that answers each route from a list, in order.
'use strict';

const test = require('node:test');
const assert = require('node:assert');
const s = require('./support.js');

const en = s.loadEnglish();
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
        Warnings: [],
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
    ['web address', 'certificate', 'one port', 'network settings', 'Remove undoes all of it'].forEach((w) => assert.ok(intro.indexOf(w) !== -1, w));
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
    assert.ok(found.indexOf(en['check.windows_public']) !== -1);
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

    const page = await open(t, routes({ 'GET setup': s.ok(waiting(['untrusted_proxy'])) }));
    assert.ok(shown(page, 'th-proxy-trust') && shown(page, 'th-proxy-trust-hint'));
    await page.click('th-proxy-trust');
    assert.deepStrictEqual(calls(page, 'POST', 'setup/answer').map((r) => r.body), [{ Proxy: 'trust' }]);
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

test('status: works at home says why; finish the router later offers to do it now', async (t) => {
    const page = await open(t, routes({
        'GET setup': s.ok(ended('works_at_home', 'router_later')),
        'GET status': s.ok(statusView({ EndState: 'works_at_home', EndReason: 'router_later' }))
    }));
    assert.strictEqual(text(page, 'th-end'), en['end.works_at_home']);
    assert.strictEqual(text(page, 'th-end-reason'), en['home.router_later']);
    assert.ok(shown(page, 'th-finish-router-box') && !shown(page, 'th-phone'));
    await page.click('th-finish-router');
    assert.deepStrictEqual(calls(page, 'POST', 'setup/answer').map((r) => r.body), [{ FinishRouterLater: false }]);
    assert.strictEqual(calls(page, 'POST', 'setup/run').length, 1);
});

test('status: warnings, problems and router values in words, never a code; manual router values with the reservation', async (t) => {
    const page = await open(t, routes({
        'GET setup': s.ok(ended('works_at_home', 'not_reachable')),
        'GET status': s.ok(statusView({
            EndState: 'works_at_home', EndReason: 'not_reachable', Overall: 'problem', RouterOutcome: 'manual_NoRouter',
            Warnings: ['admin_without_password', 'router_manual', 'isp_blocks_443', 'a_warning_from_later'],
            FirewallCommand: 'netsh advfirewall firewall add rule name="Trailhead edge"'
        })),
        'GET health': s.ok({ Report: { Overall: 'problem', Checks: [
            { Id: 'listener', State: 'Problem', Code: 'closed', Facts: { reason: 'not_trusted' } },
            { Id: 'certificate', State: 'Ok', Code: 'ok', Facts: {} },
            { Id: 'router', State: 'Problem', Code: 'something_new', Facts: {} }
        ] } })
    }));
    assert.strictEqual(text(page, 'th-end'), en['end.problem']);
    const problems = items(page, 'th-problems-list');
    assert.deepStrictEqual(problems, [en['alert.listener.closed'].replace('{reason}', en['gate.reason.not_trusted']), en['alert.other']]);
    assert.deepStrictEqual(items(page, 'th-warnings-list'), [en['warning.admin_without_password'], en['warning.router_manual'], en['warning.isp_blocks_443']]);
    assert.strictEqual(text(page, 'th-router-text'), en['router.NoRouter']);
    assert.deepStrictEqual(items(page, 'th-router-values'), ['Outside port: 443', 'Inside port: 8443', "This server's address: 192.168.1.50", 'Protocol: TCP']);
    assert.ok(shown(page, 'th-firewall'));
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
    assert.ok(/Host networking would let Trailhead ask the router itself, but it also gives the container all of the host's network\./.test(en['router.docker.hostNetwork']));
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
    li[0].children[1].dispatch('click');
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

// ---------------------------------------------------------------- T47

test('T47: on a Public network one button allows Trailhead there; done drops the warning', async (t) => {
    const page = await open(t, routes({
        'GET setup': s.ok(ended('working')),
        'GET status': seq([s.ok(statusView({ Warnings: ['windows_public_network'] })), s.ok(statusView())]),
        'POST firewall/allow-public': s.ok({ Outcome: 'Added', Command: null })
    }));
    assert.ok(shown(page, 'th-public'));
    assert.ok(!items(page, 'th-warnings-list').length, 'the Public warning has its own box, not a second line');
    await page.click('th-allow-public');
    assert.strictEqual(calls(page, 'POST', 'firewall/allow-public').length, 1);
    assert.strictEqual(text(page, 'th-public-result'), en['public.added']);
    assert.ok(!shown(page, 'th-public'));
});

test('T47: not elevated, the page shows the one command to run, with Copy; it never says switch to Private', async (t) => {
    const command = 'netsh advfirewall firewall add rule name="Trailhead edge-public" dir=in action=allow protocol=TCP localport=8443 program="C:\\jf\\jellyfin.exe" profile=public enable=yes';
    const page = await open(t, routes({
        'GET setup': s.ok(ended('working')),
        'GET status': s.ok(statusView({ Warnings: ['windows_public_network'] })),
        'POST firewall/allow-public': s.ok({ Outcome: 'Manual', Command: command })
    }));
    await page.click('th-allow-public');
    assert.ok(shown(page, 'th-public-manual'));
    assert.strictEqual(text(page, 'th-public-command'), command);
    const all = JSON.stringify(en) + s.readText(s.HTML_FILE);
    assert.ok(!/(switch|change|set)[^."]{0,40}\bprivate\b/i.test(all), 'advice to switch the network to Private');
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
    assert.strictEqual(text(page, 'th-phone-state'), en['phone.released']);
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
