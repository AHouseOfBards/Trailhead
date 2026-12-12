// The release workflow's checks (.github/release/release.mjs), run the way the workflow runs them: as a process,
// against copies of manifest.json and the csproj.
import { test } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { markerOf, csprojVersion, PLACEHOLDER } from '../../.github/release/release.mjs';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..');
const script = path.join(root, '.github', 'release', 'release.mjs');
const realManifest = JSON.parse(fs.readFileSync(path.join(root, 'manifest.json'), 'utf8'));
const realCsproj = fs.readFileSync(path.join(root, 'Jellyfin.Plugin.Trailhead', 'Jellyfin.Plugin.Trailhead.csproj'), 'utf8');
const version = csprojVersion(realCsproj);

function rig(t, edit) {
    const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'trailhead-release-'));
    t.after(() => fs.rmSync(dir, { recursive: true, force: true }));
    const manifest = structuredClone(realManifest);
    let csproj = realCsproj;
    if (edit) {
        const changed = edit(manifest, csproj);
        if (typeof changed === 'string') csproj = changed;
    }
    fs.writeFileSync(path.join(dir, 'manifest.json'), JSON.stringify(manifest, null, 2));
    fs.writeFileSync(path.join(dir, 'p.csproj'), csproj);
    return {
        dir,
        run: (...args) => spawnSync(process.execPath, [script, ...args], {
            env: { ...process.env, MANIFEST: path.join(dir, 'manifest.json'), CSPROJ: path.join(dir, 'p.csproj') },
            encoding: 'utf8',
        }),
        manifest: () => JSON.parse(fs.readFileSync(path.join(dir, 'manifest.json'), 'utf8')),
    };
}

const entry = (m) => m[0].versions.find((v) => v.version === version + '.0');

test('the committed entry for the csproj version holds the placeholder or a real checksum', () => {
    const own = realManifest[0].versions.filter((v) => v.version === version + '.0');
    assert.strictEqual(own.length, 1, 'manifest.json needs one entry for ' + version + '.0');
    assert.match(own[0].checksum, /^[0-9a-f]{32}$/);
});

// Once released, main's entry is stamped and check refuses it (a version is never rebuilt), so the check runs on the
// entry as it was committed before the release.
test('the repository as committed passes the check for its own tag, on its channel', (t) => {
    const r = rig(t, (m) => { entry(m).checksum = PLACEHOLDER; }).run('check', 'v' + version);
    assert.strictEqual(r.status, 0, r.stderr);
    assert.match(r.stdout, new RegExp('^version=' + version.replace(/\./g, '\\.') + '\\.0$', 'm'));
    const beta = version.startsWith('0.');
    assert.match(r.stdout, new RegExp('^prerelease=' + beta + '$', 'm'));
    assert.match(r.stdout, new RegExp('^channel=' + (beta ? 'beta' : 'stable') + '$', 'm'));
});

test('a tag that is not the csproj version is refused', (t) => {
    for (const tag of ['v9.9.9', version, 'v' + version + '.0', '']) {
        const r = rig(t).run('check', tag);
        assert.notStrictEqual(r.status, 0, tag);
        assert.match(r.stderr, /does not match/);
    }
});

test('an entry already stamped, missing, doubled, or pointing at another download is refused', (t) => {
    const cases = {
        stamped: (m) => { entry(m).checksum = 'a'.repeat(32); },
        missing: (m) => { m[0].versions = []; },
        doubled: (m) => { m[0].versions.push(structuredClone(entry(m))); },
        url: (m) => { entry(m).sourceUrl = entry(m).sourceUrl.replace('trailhead_', 'other_'); },
        // The wrong label for the channel: a beta without "Beta.", or a stable release with it.
        label: (m) => { entry(m).changelog = version.startsWith('0.') ? 'The first release.' : 'Beta. The first release.'; },
        noAbi: (m) => { delete entry(m).targetAbi; },
        twoVersions: (m, c) => c.replace('<Version>', '<Version>1.0.0</Version><Version>'),
    };
    for (const [name, edit] of Object.entries(cases)) {
        const r = rig(t, edit).run('check', 'v' + version);
        assert.notStrictEqual(r.status, 0, name + ' passed');
    }
});

test('an empty manifest is refused, not passed', (t) => {
    const r = rig(t);
    fs.writeFileSync(path.join(r.dir, 'manifest.json'), '[]');
    assert.notStrictEqual(r.run('check', 'v' + version).status, 0);
    assert.notStrictEqual(r.run('stamp', 'b'.repeat(32), '2026-12-11T00:00:00Z').status, 0);
});

// The stamp tests start from the entry as committed before a release: main's own entry is stamped once released.
const unstamped = (m) => { entry(m).checksum = PLACEHOLDER; };

test('stamp puts the real checksum and time in, once', (t) => {
    const r = rig(t, unstamped);
    const md5 = '0123456789abcdef0123456789abcdef';
    const first = r.run('stamp', md5, '2026-12-11T12:00:00Z');
    assert.strictEqual(first.status, 0, first.stderr);
    assert.strictEqual(entry(r.manifest()).checksum, md5);
    assert.strictEqual(entry(r.manifest()).timestamp, '2026-12-11T12:00:00Z');
    assert.strictEqual(r.manifest()[0].versions.length, realManifest[0].versions.length);

    const again = r.run('stamp', 'f'.repeat(32), '2026-12-11T13:00:00Z');
    assert.notStrictEqual(again.status, 0);
    assert.strictEqual(entry(r.manifest()).checksum, md5);
});

test('stamp refuses the placeholder, a short checksum and a bad time', (t) => {
    for (const [md5, time] of [[PLACEHOLDER, '2026-12-11T12:00:00Z'], ['abc', '2026-12-11T12:00:00Z'], ['a'.repeat(32), 'yesterday']]) {
        const r = rig(t, unstamped);
        assert.notStrictEqual(r.run('stamp', md5, time).status, 0, md5 + ' ' + time);
        assert.strictEqual(entry(r.manifest()).checksum, PLACEHOLDER);
    }
});

test('meta.json carries the entry and the release time', (t) => {
    const r = rig(t);
    const out = r.run('meta', r.dir, '2026-12-11T12:00:00Z');
    assert.strictEqual(out.status, 0, out.stderr);
    const meta = JSON.parse(fs.readFileSync(path.join(r.dir, 'meta.json'), 'utf8'));
    assert.strictEqual(meta.guid, 'e88e0913-0a07-4904-bcdc-80f925458cac');
    assert.strictEqual(meta.version, version + '.0');
    assert.strictEqual(meta.targetAbi, entry(realManifest).targetAbi);
    assert.strictEqual(meta.timestamp, '2026-12-11T12:00:00Z');
    assert.strictEqual(meta.changelog, entry(realManifest).changelog);
});

test('the marker reader finds the switch in an attribute blob, and nothing in nothing', () => {
    const blob = (value) => Buffer.concat([Buffer.from([1, 0, 20]), Buffer.from('TrailheadLetsEncrypt'), Buffer.from([value.length]), Buffer.from(value), Buffer.from([0, 0])]);
    assert.deepStrictEqual(markerOf(blob('production')), ['production']);
    assert.deepStrictEqual(markerOf(blob('staging')), ['staging']);
    assert.deepStrictEqual(markerOf(Buffer.alloc(0)), []);
    assert.deepStrictEqual(markerOf(Buffer.from('no TrailheadLetsEncrypt here')), []);
});

test('the marker command refuses a DLL without the production marker', (t) => {
    const r = rig(t);
    const dll = path.join(r.dir, 'x.dll');
    fs.writeFileSync(dll, Buffer.concat([Buffer.from([20]), Buffer.from('TrailheadLetsEncrypt'), Buffer.from([7]), Buffer.from('staging')]));
    assert.notStrictEqual(r.run('marker', dll).status, 0);
    fs.writeFileSync(dll, '');
    assert.notStrictEqual(r.run('marker', dll).status, 0);
    fs.writeFileSync(dll, Buffer.concat([Buffer.from([20]), Buffer.from('TrailheadLetsEncrypt'), Buffer.from([10]), Buffer.from('production')]));
    assert.strictEqual(r.run('marker', dll).status, 0);
});
