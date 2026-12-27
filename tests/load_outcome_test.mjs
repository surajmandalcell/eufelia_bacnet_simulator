// Run with node --test tests/load_outcome_test.mjs. The panel runs with an in-memory DOM and HTTP responses.
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';
import { setImmediate } from 'node:timers/promises';
import { runInNewContext } from 'node:vm';
import { webcrypto } from 'node:crypto';

const script = readFileSync(new URL('../src/Eufelia.BacnetSimulator/Runtime/LabPanelJs.cs', import.meta.url), 'utf8')
    .split('"""')[1];
const noop = () => {};
class Element {
    value = '';
    textContent = '';
    children = [];
    dataset = {};
    style = { setProperty: noop };
    classList = { toggle: noop, add: noop, contains: () => false };
    get lastChild() { return this.children.at(-1); }
    get rows() { return this.children; }
    append(...nodes) { this.children.push(...nodes); }
    replaceChildren(...nodes) { this.children = nodes; }
    prepend(...nodes) {
        for (const node of nodes) node.remove = () => this.children.splice(this.children.indexOf(node), 1);
        this.children.unshift(...nodes);
    }
    querySelector() { return new Element(); }
    querySelectorAll() { return []; }
    matches() { return false; }
    addEventListener() {}
    setAttribute() {}
    getContext() {}
    after() {}
    focus() {}
}

function panel(fetch) {
    const elements = new Map();
    const document = Object.assign(new Element(), {
        hidden: true, body: new Element(), createElement: () => new Element(),
        getElementById(id) {
            if (!elements.has(id)) elements.set(id, new Element());
            return elements.get(id);
        }
    });
    class Observer { observe() {} disconnect() {} }
    const api = runInNewContext(script + '\n({$, showWire, loadSite, poll, dirty, readCurrent, showTemplate})', {
        document, crypto: webcrypto, performance, fetch, AbortSignal, location: { origin: 'offline' },
        ResizeObserver: Observer, IntersectionObserver: Observer, getComputedStyle: noop,
        innerWidth: 1200, innerHeight: 800, matchMedia: () => ({ matches: true }),
        setTimeout: noop, setInterval: noop, clearTimeout: noop, addEventListener: noop,
        console: { warn: error => { throw error; } }
    });
    document.hidden = false;
    return api;
}

const site = { id: 'same', name: 'Test', custom: true, deviceCount: 1 };
const snapshot = loadId => Response.json({ loadId, template: site, controllers: [], packets: [], health: { rx: 0, tx: 0 } });
const busy = () => Response.json({ error: 'Busy' }, { status: 503, headers: { 'Retry-After': '1' } });
const oversized = () => Response.json({ error: "The active site exceeds this server's response size limit." }, { status: 503 });

test('a lost reply stays uncertain through a busy snapshot and is confirmed without repeating the load', async () => {
    let id, posts = 0, polls = 0;
    const { $, loadSite, poll, dirty } = panel((path, { headers }) => {
        if (path === '/api/templates/load') {
            posts++;
            id = headers['X-Load-Id'];
            throw Error('Reply lost');
        }
        if (path === '/api/snapshot') return ++polls === 1 ? busy() : snapshot(id);
        return Response.json({ presets: [] });
    });
    $('json').value = 'draft';
    await loadSite({ templateJson: 'draft' }, 'Test');
    await setImmediate();
    assert.match(id, /^[a-f0-9]{32}$/);
    assert.match($('toast').textContent, /unconfirmed/);
    assert.equal(dirty(), true);
    await poll();
    assert.equal(posts, 1);
    assert.equal(dirty(), false);
    assert.match($('jsonstate').textContent, /Matches/);
});

test('an unrelated version with the same template ID and count cannot confirm an interrupted upload', async () => {
    const { $, loadSite, dirty } = panel(path => {
        if (path === '/api/templates/load') return new Response('{');
        if (path === '/api/snapshot') return snapshot('another');
        return Response.json({ presets: [] });
    });
    $('json').value = 'my edits';
    await loadSite({ templateJson: 'my edits' }, 'Test');
    await setImmediate();
    assert.match($('toast').textContent, /Could not confirm.*Test/);
    assert.equal($('json').value, 'my edits');
    assert.equal(dirty(), true);
});

test('an oversized first snapshot still allows a preset from the menu and the studio', async () => {
    let posted;
    const preset = { id: 'small', name: 'Small', deviceCount: 2 };
    const { $, poll } = panel((path, { body }) => {
        if (path === '/api/snapshot') return posted ? snapshot(null) : oversized();
        if (path === '/api/templates/load') {
            posted = JSON.parse(body);
            return Response.json({ template: preset });
        }
        return Response.json({ active: site, presets: [preset] });
    });
    await poll();
    assert.match($('nonetext').textContent, /smaller preset/);
    assert.equal($('templates').children[0].disabled, false);
    const button = $('presets').children[0].lastChild.lastChild;
    assert.equal(button.disabled, false);
    button.onclick();
    await setImmediate();
    assert.deepEqual(posted, { presetId: 'small' });
    assert.doesNotMatch($('nonetext').textContent, /smaller preset/);
});

test('the packet list follows partial expiry, an empty snapshot and a restarted sequence', () => {
    const { $, showWire } = panel();
    const packet = seq => ({ seq, utc: new Date(1000 * seq).toISOString() });
    const visible = () => $('packets').rows.map(row => row.seq);
    showWire([3, 2, 1].map(packet));
    const retained = $('packets').rows[0];
    showWire([3, 2].map(packet));
    assert.deepEqual(visible(), [3, 2]);
    assert.equal($('packets').rows[0], retained);
    showWire([4, 3].map(packet));
    assert.deepEqual(visible(), [4, 3]);
    showWire([]);
    assert.deepEqual(visible(), []);
    showWire([packet(4)]);
    assert.deepEqual(visible(), [4]);
    showWire([{ seq: 4, utc: new Date(8000).toISOString() }]);
    assert.equal($('packets').rows[0].utc, new Date(8000).toISOString());
});

test('the built-in presets remain available when the oversized site also loses its catalog reply', async () => {
    const { $, poll } = panel(path => {
        if (path === '/api/snapshot') return oversized();
        throw Error('No catalog');
    });
    await poll();
    assert.equal($('templates').children[0].disabled, false);
    assert.equal($('presets').children[0].lastChild.lastChild.disabled, false);
    assert.equal($('reload').disabled, true);
});

test('an old export cannot overwrite a new draft or a later successful load', async () => {
    const old = Promise.withResolvers();
    const { $, showTemplate, readCurrent, loadSite } = panel(path => {
        if (path === '/api/templates/current') return old.promise;
        if (path === '/api/templates/load') return Response.json({ template: site });
        if (path === '/api/snapshot') return snapshot(null);
        return Response.json({ presets: [] });
    });
    showTemplate(site);
    $('json').value = 'new draft';
    const read = readCurrent();
    await loadSite({ templateJson: 'new draft' }, 'Test');
    old.resolve(new Response('previous site'));
    await read;
    assert.equal($('json').value, 'new draft');
    assert.match($('jsonstate').textContent, /Matches/);
});

test('a size rejection is definite and leaves the JSON editor unchanged', async () => {
    const { $, loadSite, dirty } = panel(path => {
        if (path === '/api/templates/load')
            return Response.json({ error: 'Too large', code: 'templateResponseTooLarge' }, { status: 503 });
        return busy();
    });
    $('json').value = 'draft';
    await loadSite({ templateJson: 'draft' }, 'Test');
    assert.match($('toast').textContent, /was not loaded/);
    assert.equal($('json').value, 'draft');
    assert.equal(dirty(), true);
});

test('the catalog confirms a lost load when the snapshot is too large and preserves later edits', async () => {
    let loadId;
    const { $, loadSite, dirty } = panel((path, { headers }) => {
        if (path === '/api/templates/load') {
            loadId = headers['X-Load-Id'];
            throw Error('Disconnected');
        }
        if (path === '/api/snapshot') return oversized();
        return Response.json({ active: site, presets: [site], loadId });
    });
    $('json').value = 'submitted';
    const load = loadSite({ templateJson: 'submitted' }, 'Test');
    $('json').value = 'later edits';
    await load;
    await setImmediate();
    assert.match($('toast').textContent, /Test runs now/);
    assert.equal($('json').value, 'later edits');
    assert.equal(dirty(), true);
    assert.equal($('templates').children[0].disabled, false);
});
