#!/usr/bin/env node
// The release workflow's checks and edits on manifest.json and the csproj, kept out of YAML so they run the same at a
// desk (tests/release.test.mjs). Each command exits non-zero with a ::error:: line when it refuses.
//
//   node .github/release/release.mjs check <tag>            tag equals the csproj version; one placeholder entry
//   node .github/release/release.mjs meta <dir> [time]      writes <dir>/meta.json from the manifest entry
//   node .github/release/release.mjs notes <file>           writes the entry's changelog, for the release body
//   node .github/release/release.mjs stamp <md5> <time>     puts the real checksum and time into the entry
//   node .github/release/release.mjs entry <field>          prints one field of the entry (checksum, sourceUrl)
//   node .github/release/release.mjs marker <dll>           refuses a DLL not built for Let's Encrypt production
//
// MANIFEST and CSPROJ may point elsewhere (the tests use copies).

import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..');
const manifestPath = process.env.MANIFEST || path.join(root, 'manifest.json');
const csprojPath = process.env.CSPROJ || path.join(root, 'Jellyfin.Plugin.Trailhead', 'Jellyfin.Plugin.Trailhead.csproj');
export const PLACEHOLDER = '00000000000000000000000000000000';
const GUID = 'e88e0913-0a07-4904-bcdc-80f925458cac';

function fail(message) {
    console.error('::error::' + message);
    process.exit(1);
}

// The csproj <Version> is the one place the version lives. Three parts there, four in Jellyfin's manifest.
export function csprojVersion(text) {
    const all = [...text.matchAll(/<Version>\s*([^<]*?)\s*<\/Version>/g)].map((m) => m[1]);
    if (all.length !== 1) throw new Error('the csproj has ' + all.length + ' <Version> elements, not one');
    if (!/^\d+\.\d+\.\d+$/.test(all[0])) throw new Error('<Version>' + all[0] + '</Version> is not three numbers');
    return all[0];
}

function readManifest() {
    const list = JSON.parse(fs.readFileSync(manifestPath, 'utf8'));
    const pkg = Array.isArray(list) && list.length === 1 ? list[0] : null;
    if (!pkg || pkg.guid !== GUID) throw new Error('manifest.json must hold exactly the Trailhead package');
    return { list, pkg };
}

function entryFor(pkg, version) {
    const found = pkg.versions.filter((v) => v.version === version);
    if (found.length !== 1) throw new Error('manifest.json has ' + found.length + ' entries for ' + version + ', not one');
    return found[0];
}

function current() {
    const three = csprojVersion(fs.readFileSync(csprojPath, 'utf8'));
    const four = three + '.0';
    const { list, pkg } = readManifest();
    return { three, four, list, pkg, entry: entryFor(pkg, four) };
}

// 0.x is beta: a pre-release on GitHub, and never announced to the catalog, which offers what it lists to everyone.
export function channelOf(three) {
    return three.startsWith('0.') ? 'beta' : 'stable';
}

function check(tag) {
    const { three, four, entry } = current();
    if (!tag || tag !== 'v' + three) fail('Tag ' + tag + ' does not match <Version>' + three + '</Version>. Bump the csproj and tag again.');
    if (entry.checksum !== PLACEHOLDER) fail(four + ' already has checksum ' + entry.checksum + '. A released version is never rebuilt.');
    if (!entry.changelog || !entry.changelog.trim()) fail('The ' + four + ' entry has no changelog.');
    const channel = channelOf(three);
    if (channel === 'beta' && !entry.changelog.startsWith('Beta.')) fail('A 0.x entry is a beta, and its changelog must start with "Beta."');
    // The catalog shows this changelog to everyone it offers the version to.
    if (channel === 'stable' && entry.changelog.startsWith('Beta.')) fail('The ' + four + ' entry is stable, but its changelog starts with "Beta."');
    const want = 'https://github.com/AHouseOfBards/Trailhead/releases/download/v' + three + '/trailhead_' + four + '.zip';
    if (entry.sourceUrl !== want) fail('The ' + four + ' sourceUrl is ' + entry.sourceUrl + ', expected ' + want);
    if (!/^\d+\.\d+\.\d+\.\d+$/.test(entry.targetAbi || '')) fail('The ' + four + ' entry has no four-part targetAbi.');
    console.log('version=' + four);
    console.log('zip=trailhead_' + four + '.zip');
    console.log('channel=' + channel);
    console.log('prerelease=' + (channel === 'beta'));
}

// Jellyfin writes its own meta.json from the repository entry on install (PluginManager.SaveManifest), and reads the
// zip's when it is dropped in by hand. Same fields either way, taken from the one manifest entry.
function meta(dir, time) {
    const { pkg, entry } = current();
    const out = {
        category: pkg.category,
        changelog: entry.changelog,
        description: pkg.description,
        guid: pkg.guid,
        name: pkg.name,
        overview: pkg.overview,
        owner: pkg.owner,
        targetAbi: entry.targetAbi,
        timestamp: time || entry.timestamp,
        version: entry.version,
        status: 'Active',
        autoUpdate: true,
        assemblies: [],
    };
    fs.writeFileSync(path.join(dir, 'meta.json'), JSON.stringify(out, null, 2) + '\n');
}

function notes(file) {
    fs.writeFileSync(file, current().entry.changelog.trim() + '\n');
}

function stamp(md5, time) {
    if (!/^[0-9a-f]{32}$/.test(md5 || '') || md5 === PLACEHOLDER) fail('"' + md5 + '" is not a real MD5.');
    if (!/^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ$/.test(time || '')) fail('"' + time + '" is not a UTC time.');
    const { four, list, entry } = current();
    if (entry.checksum !== PLACEHOLDER) fail(four + ' on this branch is already stamped (' + entry.checksum + ').');
    entry.checksum = md5;
    entry.timestamp = time;
    fs.writeFileSync(manifestPath, JSON.stringify(list, null, 2) + '\n');
    const again = entryFor(readManifest().pkg, four);
    if (again.checksum !== md5) fail('The manifest says ' + again.checksum + ' after stamping ' + md5 + '.');
}

// The csproj writes the switch into the DLL as AssemblyMetadata("TrailheadLetsEncrypt", value). In the attribute's
// blob each string is its UTF-8 bytes after a one-byte length, so the key and value sit side by side. grep can't be
// used: the length of "production" is 10, a newline, and grep matches line by line.
export function markerOf(bytes) {
    const key = Buffer.from('TrailheadLetsEncrypt');
    const found = [];
    for (let at = bytes.indexOf(key); at >= 0; at = bytes.indexOf(key, at + 1)) {
        if (bytes[at - 1] !== key.length) continue;
        const len = bytes[at + key.length];
        found.push(bytes.subarray(at + key.length + 1, at + key.length + 1 + len).toString('utf8'));
    }
    return found;
}

function marker(dll) {
    const found = markerOf(fs.readFileSync(dll));
    if (found.length !== 1 || found[0] !== 'production') {
        fail(dll + ' says TrailheadLetsEncrypt=' + (found.join(',') || 'nothing') + '. A release must be built with -p:TrailheadLetsEncrypt=production.');
    }
    console.log('TrailheadLetsEncrypt=production');
}

function field(name) {
    const value = current().entry[name];
    if (typeof value !== 'string') fail('The entry has no ' + name + '.');
    console.log(value);
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
    const [command, a, b] = process.argv.slice(2);
    try {
        if (command === 'check') check(a);
        else if (command === 'meta') meta(a, b);
        else if (command === 'notes') notes(a);
        else if (command === 'stamp') stamp(a, b);
        else if (command === 'entry') field(a);
        else if (command === 'marker') marker(a);
        else fail('Unknown command ' + command + '.');
    } catch (e) {
        fail(e.message);
    }
}
