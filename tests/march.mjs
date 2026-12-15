import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import ts from '../frontend/node_modules/typescript/lib/typescript.js';

const source = await readFile(new URL('../frontend/src/march.ts', import.meta.url), 'utf8');
const js = ts.transpileModule(source, { compilerOptions: { target: ts.ScriptTarget.ES2022, module: ts.ModuleKind.ES2022 } }).outputText;
const { marchPosition, motionTimestamp, reconcileMarch } = await import('data:text/javascript;base64,' + Buffer.from(js).toString('base64'));

for (const rate of [1, 2, 4]) {
    let at = 1000, last = 0;
    for (const [ms, jitter] of [[500, 28], [750, -15], [1000, 12], [1500, -22], [2500, 34]]) {
        const tick = ms * rate / 1000;
        at = motionTimestamp(at, 1000 + ms + jitter, last, tick, rate, false);
        assert.ok(Math.abs(at - 1000 - ms) < 10, 'clock filters network jitter');
        assert.equal(motionTimestamp(at, at + 120, tick, tick, rate, false), at);
        last = tick;
    }
}
const route = { at: 1000, duration: 5000, start: {x: 10, y: 0}, end: {x: 110, y: 50} };
const early = { ...route, at: 1500, start: { x: 20, y: 5 }, duration: 4500 };
reconcileMarch(route, early, 1440);
for (const ms of [1440, 1460, 1490, 1500, 1520]) {
    assert.ok(Math.abs(marchPosition(route, ms).x - marchPosition(early, ms).x) < 1e-8);
}
for (let frame = 0; frame <= 60; frame++) {
    const p = marchPosition(route, 1000 + frame * 1000 / 60);
    assert.ok(Math.abs(p.x - 10 - frame / 3) < 1e-8);
    assert.ok(Math.abs(p.y - frame / 6) < 1e-8);
}
assert.deepEqual(marchPosition(route, 6000), marchPosition(route, 2050));
const corrected = { ...route, at: 1500, start: { x: 21, y: 5 }, duration: 4500 };
reconcileMarch(route, corrected, 1510);
assert.deepEqual(marchPosition(route, 1510), marchPosition(corrected, 1510));
assert.ok(Math.abs(marchPosition(corrected, 2400).x - 38.8) < 0.01);
assert.deepEqual(marchPosition({...route, duration: 120}, 1500), route.end);
assert.deepEqual(marchPosition({...route, duration: 0}, 1500), route.start);
assert.equal(motionTimestamp(1000, 6500, 1, 5, 1, true), 6500);
console.log('Passed march timing, steady movement, missed updates, stopping, arrival and reconnect checks.');
