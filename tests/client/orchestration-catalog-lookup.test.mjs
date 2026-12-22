import assert from 'node:assert/strict';
import { test } from 'node:test';
import { readFile } from 'node:fs/promises';
import { setImmediate } from 'node:timers/promises';

const source = await readFile(new URL('../../src/Krackend.Sagas.Orchestrations.ControlPlane.WebUI/wwwroot/js/orchestration-catalog-lookup.js', import.meta.url), 'utf8');
const { OrchestrationCatalogLookup } = await import(`data:text/javascript;base64,${Buffer.from(source).toString('base64')}`);
const sales = { id: 'domain-sales', key: 'sales', displayName: 'Sales' };
const ops = { id: 'domain-ops', key: 'ops', displayName: 'Operations' };

// A minimal DOM port supplies actual EventTarget dispatch and observable form/ARIA state.
class Element extends EventTarget {
    constructor(document) {
        super(); this.ownerDocument = document; this.value = ''; this.children = [];
        this.attributes = new Map(); this.textContent = '';
        const classes = new Set();
        this.classList = {
            add: value => classes.add(value), remove: value => classes.delete(value), contains: value => classes.has(value),
            toggle: (value, enabled) => enabled ? classes.add(value) : classes.delete(value)
        };
    }
    setAttribute(key, value) { this.attributes.set(key, value); }
    getAttribute(key) { return this.attributes.get(key); }
    removeAttribute(key) { this.attributes.delete(key); }
    replaceChildren(...children) { this.children = children; }
    append(child) { this.children.push(child); }
}

function fixture(loadRows = async () => [sales, ops]) {
    const document = { createElement: () => new Element(document) };
    const input = new Element(document), idInput = new Element(document), suggestions = new Element(document), error = new Element(document), status = new Element(document);
    suggestions.id = 'domains';
    const lookup = new OrchestrationCatalogLookup({ input, idInput, suggestions, error, status, loadRows });
    return { input, idInput, suggestions, error, status, lookup,
        async type(text) { input.value = text; input.dispatchEvent(new Event('input')); await setImmediate(); },
        key(key) { const event = new Event('keydown', { cancelable: true }); event.key = key; input.dispatchEvent(event); return event; }
    };
}

test('typing an exact key resolves its identifier and clears the stale required error', async () => {
    const f = fixture();
    f.error.textContent = 'Domain is required.';
    f.input.classList.add('is-invalid');
    await f.type('sales');
    assert.equal(f.idInput.value, 'domain-sales');
    assert.equal(f.error.textContent, '');
    assert.equal(f.input.classList.contains('is-invalid'), false);
});

test('keyboard navigation selects a suggestion and updates combobox accessibility state', async () => {
    const f = fixture();
    await f.type('s');
    assert.equal(f.input.getAttribute('aria-expanded'), 'true');
    assert.equal(f.key('ArrowDown').defaultPrevented, true);
    assert.equal(f.input.getAttribute('aria-activedescendant'), 'domains-option-0');
    f.key('ArrowDown');
    assert.equal(f.key('Enter').defaultPrevented, true);
    assert.equal(f.idInput.value, 'domain-ops');
    assert.equal(f.input.value, 'Operations (ops)');
    assert.equal(f.input.getAttribute('aria-expanded'), 'false');
});

test('replacing or clearing a selection immediately removes the old identifier', async () => {
    const f = fixture();
    await f.type('sales');
    await f.type('other');
    assert.equal(f.idInput.value, '');
    await f.type('');
    assert.equal(f.idInput.value, '');
    assert.equal(f.input.getAttribute('aria-expanded'), 'false');
});

test('an older search cannot replace newer suggestions', async () => {
    const pending = new Map();
    const f = fixture(text => new Promise(resolve => pending.set(text, resolve)));
    await f.type('old'); await f.type('new');
    pending.get('new')([ops]); await setImmediate();
    pending.get('old')([sales]); await setImmediate();
    f.key('ArrowDown'); f.key('Enter');
    assert.equal(f.idInput.value, 'domain-ops');
});

test('closing the list invalidates an in-flight response', async () => {
    let resolve;
    const f = fixture(() => new Promise(callback => { resolve = callback; }));
    await f.type('sales');
    f.key('Escape'); resolve([sales]); await setImmediate();
    assert.equal(f.input.getAttribute('aria-expanded'), 'false');
    assert.equal(f.idInput.value, '');
});

test('click selection clears the old error without requiring a form submission', async () => {
    const f = fixture();
    await f.type('s');
    f.error.textContent = 'Domain is required.';
    f.suggestions.children[0].dispatchEvent(new Event('click'));
    assert.equal(f.idInput.value, 'domain-sales');
    assert.equal(f.error.textContent, '');
});

test('transport failure keeps the selection empty and explains recovery', async () => {
    const f = fixture(async () => { throw new Error('private-network-detail'); });
    await f.type('sales');
    assert.equal(f.idInput.value, '');
    assert.equal(f.input.getAttribute('aria-expanded'), 'false');
    assert.equal(f.suggestions.children.length, 0);
    assert.equal(f.status.hidden, false);
    assert.match(f.status.textContent, /Suggestions are unavailable/);
    assert.doesNotMatch(f.status.textContent, /private-network-detail/);
});

test('Escape on a closed combobox remains available to its parent dialog', () => {
    const f = fixture();
    assert.equal(f.key('Escape').defaultPrevented, false);
});
