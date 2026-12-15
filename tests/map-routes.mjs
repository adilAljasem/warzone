import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import ts from '../frontend/node_modules/typescript/lib/typescript.js';

const source = await readFile(new URL('../frontend/src/map-routes.ts', import.meta.url), 'utf8');
const js = ts.transpileModule(source, { compilerOptions: { target: ts.ScriptTarget.ES2022, module: ts.ModuleKind.ES2022 } }).outputText;
const { visibleRoute } = await import('data:text/javascript;base64,' + Buffer.from(js).toString('base64'));

const allies = new Set(['ally', 'friend']);
const destination = { x: 50, y: 60 };
const city = { id: 'city', ownerId: 'ally', position: { x: 100, y: 200 } };
const world = {
    warfare: { settlements: [city], castle: { controllerId: 'friend' } },
    armies: [{ id: 'army', ownerId: 'me' }, { id: 'other', ownerId: 'stranger' }],
    convoys: [{ id: 'wagon', ownerId: 'ally' }],
    oases: [{ id: 'oasis', ownerId: 'friend', position: destination }]
};
const route = entity => visibleRoute({ destination, ...entity }, world, 'me', allies);
const army = (ownerId, order, targetId, supportedOwnerId) => route({ ownerId, order, targetId, supportedOwnerId, soldiers: 10 });
for (const order of ['Attacking', 'Approaching', 'Marching', 'Returning', 'Capturing', 'Occupying']) {
    assert.equal(army('ally', order, 'other'), null);
}
for (const returning of [false, true]) {
    for (const recipientId of ['me', 'ally', 'stranger', null]) {
        assert.equal(route({ ownerId: 'ally', recipientId, returning }), null);
        assert.equal(route({ ownerId: 'me', recipientId, returning }).color, 0xfff3b2);
    }
}
assert.equal(army('ally', 'Reinforcing', 'home', 'me').color, 0x4ade80);
assert.equal(army('ally', 'Reinforcing', 'oasis', 'friend'), null);
assert.equal(army('stranger', 'Reinforcing', 'city', 'ally'), null);
assert.equal(army('me', 'Reinforcing', 'city', 'ally').color, 0x4ade80);
assert.equal(army('me', 'Attacking', 'other').color, 0x60a5fa);
assert.equal(army('me', 'Returning').color, 0xf8fafc);
assert.equal(army('enemy', 'Attacking', 'other'), null);
assert.deepEqual(army('enemy', 'Approaching', 'city'), { destination: city.position, color: 0xe83b2e, width: 2.8 });
for (const [order, target] of [['Attacking', 'army'], ['Intercepting', 'wagon'], ['Capturing', 'keep'], ['Burning', 'oasis']]) {
    assert.equal(army('enemy', order, target).color, 0xe83b2e);
}
allies.clear();
assert.equal(army('enemy', 'Approaching', 'city'), null);
console.log('Passed player, alliance, convoy, reinforcement and incoming attack route checks.');
