// Copyright (C) 2026 Eric Cadow
// SPDX-License-Identifier: GPL-3.0-or-later

import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { test } from 'node:test';

const source = await readFile(new URL('../UzzuJellyfinPlugin/Config/config.js', import.meta.url), 'utf8');
const { default: loadPage } = await import(`data:text/javascript;base64,${Buffer.from(source).toString('base64')}`);

async function setup({ failLookup = false, failGuideOnce = false, existingGuide } = {}) {
    const requests = [];
    const tuners = existingGuide ? [{ Id: 'tuner-1', Type: 'uzzu-tv' }] : [];
    const guides = existingGuide ? [existingGuide] : [];
    const fields = new Map();
    let submit;
    function field(id) {
        if (!fields.has(id)) fields.set(id, { style: {}, addEventListener: (_, fn) => { submit = fn; } });
        return fields.get(id);
    }
    globalThis.Dashboard = { showLoadingMsg() {}, hideLoadingMsg() {}, alert() {} };
    globalThis.ApiClient = {
        getPluginConfiguration: async () => ({ Email: 'example@example.test', Password: 'test-only' }),
        updatePluginConfiguration: async () => {},
        getUrl: (path) => path,
        async ajax({ type, url, data }) {
            requests.push([type, url]);
            if (type === 'GET' && url === 'System/Configuration/LiveTv') {
                if (failLookup) throw new Error('Configuration unavailable');
                return { TunerHosts: tuners.slice(), ListingProviders: guides.slice() };
            }
            if (type === 'POST' && url === 'LiveTv/TunerHosts') {
                const entry = { ...JSON.parse(data), Id: 'tuner-1' };
                tuners.push(entry);
                return entry;
            }
            if (type === 'POST' && url.split('?')[0] === 'LiveTv/ListingProviders') {
                if (failGuideOnce) {
                    failGuideOnce = false;
                    throw new Error('Temporary guide error');
                }
                const payload = JSON.parse(data);
                const index = guides.findIndex(entry => entry.Id === payload.Id);
                const entry = { ...payload, Id: index < 0 ? `guide-${guides.length + 1}` : payload.Id };
                if (index < 0) guides.push(entry);
                else guides[index] = entry;
                return entry;
            }
            throw new Error(`Unexpected endpoint: ${type} ${url}`);
        }
    };
    loadPage({ querySelector: field });
    await new Promise(setImmediate);
    return {
        requests, tuners, guides, result: field('#uzzuSaveResult'),
        async save() {
            submit({ preventDefault() {} });
            await new Promise(setImmediate);
        }
    };
}

test('saving twice creates one tuner and one guide scoped to that tuner', async () => {
    const page = await setup();
    await page.save();
    await page.save();
    assert.equal(page.tuners.length, 1);
    assert.equal(page.guides.length, 1);
    assert.equal(page.guides[0].EnableAllTuners, false);
    assert.deepEqual(page.guides[0].EnabledTuners, ['tuner-1']);
    assert.match(page.result.textContent, /Live TV configured/);
});

test('a failed lookup never creates Live TV entries', async () => {
    const page = await setup({ failLookup: true });
    await page.save();
    assert.equal(page.requests.filter(([method]) => method === 'POST').length, 0);
    assert.match(page.result.textContent, /read Live TV configuration/);
});

test('retrying after a guide failure reuses the registered tuner', async () => {
    const page = await setup({ failGuideOnce: true });
    await page.save();
    assert.match(page.result.textContent, /register the guide provider/);
    await page.save();
    assert.equal(page.tuners.length, 1);
    assert.equal(page.guides.length, 1);
});

test('an existing guide is updated in place without losing manual channel mappings', async () => {
    const mappings = [{ Name: 'tuner-channel', Value: 'guide-channel' }];
    const page = await setup({ existingGuide: {
        Id: 'existing-guide', Type: 'UzzuListingsProvider', EnableAllTuners: true, ChannelMappings: mappings
    } });
    await page.save();
    assert.equal(page.tuners.length, 1);
    assert.deepEqual(page.guides, [{
        Id: 'existing-guide', Type: 'UzzuListingsProvider', EnableAllTuners: false,
        ChannelMappings: mappings, EnabledTuners: ['tuner-1']
    }]);
});
