const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const test = require('node:test');
const vm = require('node:vm');

const root = path.resolve(__dirname, '../../../..');

function retryWarning(enabled, value) {
    const source = fs.readFileSync(path.join(root, 'src/Krackend.Sagas.Orchestrations.ControlPlane.WebUI/wwwroot/js/orchestration-designer.js'), 'utf8');
    const start = source.indexOf('const warnZeroRetries = ');
    const end = source.indexOf('const taskWizard = ', start);
    assert.ok(start >= 0 && end > start);
    let warning;
    let stateChanged;
    const listeners = new Map();
    const retries = { value, addEventListener: (name, callback) => listeners.set(name, callback) };
    const policy = { state: { value: enabled }, element: { append: () => {} }, onStateChanged: callback => { stateChanged = callback; } };
    const context = { el: (tag, className, text) => warning = { tag, className, textContent: text, dataset: {}, setAttribute: () => {} } };
    vm.runInNewContext(`${source.slice(start, end)}; this.warn = warnZeroRetries;`, context);
    context.warn(policy, retries);
    return { warning, retries, setEnabled: value => { policy.state.value = value; stateChanged(); }, input: value => { retries.value = value; listeners.get('input')(); } };
}

test('an enabled zero-retry policy visibly warns without changing the configured value', () => {
    const fixture = retryWarning(true, '0');
    assert.equal(fixture.warning.hidden, false);
    assert.match(fixture.warning.textContent, /Only the original attempt/);
    assert.equal(fixture.retries.value, '0');
});

test('warning follows policy enablement', () => {
    const fixture = retryWarning(false, '0');
    assert.equal(fixture.warning.hidden, true);
    fixture.setEnabled(true);
    assert.equal(fixture.warning.hidden, false);
    fixture.setEnabled(false);
    assert.equal(fixture.warning.hidden, true);
});

test('correcting retry count clears the warning and returning to zero restores it', () => {
    const fixture = retryWarning(true, '0');
    fixture.input('3');
    assert.equal(fixture.warning.hidden, true);
    assert.equal(fixture.retries.value, '3');
    fixture.input('0');
    assert.equal(fixture.warning.hidden, false);
});

for (const [name, file, symbol] of [
    ['runtime pull', 'src/Krackend.Sagas.Orchestrations.Runtime.WebUI/wwwroot/js/orchestrator-runtime-pull.js', 'typeLabel'],
    ['control-plane promotion', 'src/Krackend.Sagas.Orchestrations.ControlPlane.WebUI/Areas/OrchestratorDistribution/Pages/Promotions/Index.cshtml', 'artifactTypeLabel']
]) {
    const source = fs.readFileSync(path.join(root, file), 'utf8');
    const start = source.indexOf(`const ${symbol} = `);
    const end = source.indexOf(';', start) + 1;
    assert.ok(start >= 0 && end > start);
    const context = {};
    vm.runInNewContext(`${source.slice(start, end)} this.label = ${symbol};`, context);
    test(`${name} distinguishes all existing artifact types`, () => {
        for (const [type, expected] of [
            ['orchestration-version.new', 'New version'],
            ['orchestration-version-snapshot', 'Snapshot'],
            ['orchestration-version.deprecated', 'Deprecated'],
            ['orchestration-version.archived', 'Archived']
        ]) assert.equal(context.label(type), expected);
    });
    test(`${name} preserves an unknown artifact type rather than falsely labeling it New version`, () => {
        assert.equal(context.label('custom-artifact'), 'custom-artifact');
    });
}
