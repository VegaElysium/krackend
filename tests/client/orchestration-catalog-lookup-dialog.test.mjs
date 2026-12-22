import assert from 'node:assert/strict';
import { test } from 'node:test';
import { readFile, access } from 'node:fs/promises';
import { join } from 'node:path';
import vm from 'node:vm';
import { setImmediate } from 'node:timers/promises';

const source = await readFile(new URL('../../src/Krackend.Sagas.Orchestrations.ControlPlane.WebUI/wwwroot/js/orchestration-catalog-lookup.js', import.meta.url), 'utf8');
const { OrchestrationCatalogLookup } = await import(`data:text/javascript;base64,${Buffer.from(source).toString('base64')}`);
// Bind to the actual resolved Foundation dependency, not a copied parent handler.
// Restore the .NET test project first to populate assets and the NuGet package.
const assets = JSON.parse(await readFile(new URL('../../src/Krackend.Sagas.Orchestrations.ControlPlane.WebUI/obj/project.assets.json', import.meta.url), 'utf8'));
const [foundationName, foundation] = Object.entries(assets.libraries).find(([name]) => name.startsWith('Zoorce.Web.UI.Foundation/')) ?? [];
assert.ok(foundation, 'Restore the Control Plane WebUI Foundation dependency before running dialog integration tests.');
let parentSource;
for (const root of Object.keys(assets.packageFolders)) {
    const file = join(root, foundation.path, 'staticwebassets/js/zoorce-foundation-controls.js');
    try { await access(file); parentSource = await readFile(file, 'utf8'); break; } catch { /* Try the next restored package folder. */ }
}
assert.ok(parentSource, 'The actual resolved Foundation dialog script is required.');

// This DOM port bubbles real Event objects through ancestors so the actual
// published parent handler participates. It is not a real browser/visual QA run.
class Element {
    constructor(document) {
        this.ownerDocument = document; this.children = []; this.listeners = new Map(); this.attributes = new Map();
        this.value = ''; this.textContent = ''; this.hidden = false; this.dataset = {}; this.parentElement = null;
        const classes = new Set();
        this.classList = { add: value => classes.add(value), remove: value => classes.delete(value),
            toggle: (value, enabled) => enabled ? classes.add(value) : classes.delete(value) };
    }
    addEventListener(type, listener) {
        if (!this.listeners.has(type)) this.listeners.set(type, []);
        this.listeners.get(type).push(listener);
    }
    dispatchEvent(event) {
        for (const listener of this.listeners.get(event.type) ?? []) listener.call(this, event);
        if (event.bubbles && !event.cancelBubble) this.parentElement?.dispatchEvent(event);
        return !event.defaultPrevented;
    }
    setAttribute(key, value) { this.attributes.set(key, value); }
    getAttribute(key) { return this.attributes.get(key); }
    removeAttribute(key) { this.attributes.delete(key); }
    append(...children) { for (const child of children) { child.parentElement = this; this.children.push(child); } }
    replaceChildren(...children) { for (const child of this.children) child.parentElement = null; this.children = []; this.append(...children); }
    focus() { this.ownerDocument.activeElement = this; }
    querySelectorAll() { return []; }
    contains(element) { return this === element || this.children.some(child => child.contains(element)); }
}

function dialogFixture(loadRows = async () => [{ id: 'sales-id', key: 'sales', displayName: 'Sales' }]) {
    const document = { activeElement: null, createElement: () => new Element(document), addEventListener() {},
        querySelectorAll: selector => selector === '[data-z-component-dialog]' ? [root] : [] };
    const root = new Element(document), panel = new Element(document), opener = new Element(document);
    root.id = 'orchestration-dialog'; root.hidden = true;
    root.querySelector = selector => selector === '[data-z-dialog-focus]' ? panel : null;
    root.append(panel);
    vm.runInNewContext(parentSource, { document, HTMLElement: Element, CustomEvent, getComputedStyle: () => ({ visibility: 'visible' }) });
    const input = new Element(document), idInput = new Element(document), suggestions = new Element(document),
        error = new Element(document), status = new Element(document);
    suggestions.id = 'suggestions'; status.setAttribute('role', 'status');
    panel.append(input, idInput, suggestions, error, status);
    new OrchestrationCatalogLookup({ input, idInput, suggestions, error, status, loadRows });
    root.open(opener); input.focus();
    return { root, opener, input, idInput, suggestions, status, document,
        async type(value) { input.value = value; input.dispatchEvent(new Event('input', { bubbles: true })); await setImmediate(); },
        escape() { const event = new Event('keydown', { bubbles: true, cancelable: true }); event.key = 'Escape'; input.dispatchEvent(event); return event; }
    };
}

test(`expanded lookup consumes Escape before the actual ${foundationName} dialog handler`, async () => {
    const f = dialogFixture();
    await f.type('sa');
    assert.equal(f.input.getAttribute('aria-expanded'), 'true');
    const first = f.escape();
    assert.equal(first.defaultPrevented, true);
    assert.equal(first.cancelBubble, true);
    assert.equal(f.input.getAttribute('aria-expanded'), 'false');
    assert.equal(f.root.hidden, false, 'The first Escape must keep the orchestration form open.');
    const second = f.escape();
    assert.equal(second.cancelBubble, false);
    assert.equal(f.root.hidden, true, 'Closed lookup Escape must reach the parent dialog.');
    assert.equal(f.document.activeElement, f.opener);
});

for (const failure of [false, true]) {
    test(`${failure ? 'failed' : 'empty'} suggestions announce status outside a closed listbox`, async () => {
        const f = dialogFixture(async () => { if (failure) throw new Error('private-network-detail'); return []; });
        await f.type('unknown');
        assert.equal(f.input.getAttribute('aria-expanded'), 'false');
        assert.equal(f.suggestions.children.length, 0);
        assert.equal(f.suggestions.contains(f.status), false);
        assert.equal(f.status.hidden, false);
        assert.match(f.status.textContent, failure ? /Suggestions are unavailable/ : /No matches/);
        assert.doesNotMatch(f.status.textContent, /private-network-detail/);
        f.escape();
        assert.equal(f.root.hidden, true);
    });
}
