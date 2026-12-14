import { Container, Graphics, Sprite } from 'pixi.js';
import { buildingSprite, terrainSprite } from './art';
import { groundBlendTexture, makeContactShadow, warmGlowTexture } from './visual-fx';

export const settlementStage = (level: number) => level >= 12 ? 'City' : level >= 6 ? 'Town' : 'Village';

export interface SettlementBuildingSlot {
  building: string;
  x: number;
  y: number;
  width: number;
  unlockLevel: number;
}

const MILESTONE_SLOTS: readonly SettlementBuildingSlot[] = [
  { building: 'Barracks', x: -26, y: -34, width: 50, unlockLevel: 5 },
  { building: 'Stable', x: 28, y: -34, width: 50, unlockLevel: 10 },
  { building: 'Smithy', x: -66, y: -2, width: 52, unlockLevel: 15 },
  { building: 'Hospital', x: 66, y: -3, width: 52, unlockLevel: 20 },
  { building: 'SiegeWorkshop', x: -56, y: 28, width: 50, unlockLevel: 25 },
  { building: 'Warehouse', x: 57, y: 27, width: 52, unlockLevel: 30 }
];

/** Returns one additional exterior building for every 5 levels of the Main Hall (levels 5, 10, 15, 20, 25, 30). */
export function settlementMilestoneBuildings(level: number): SettlementBuildingSlot[] {
  const count = Math.min(MILESTONE_SLOTS.length, Math.floor(Math.max(0, level) / 5));
  return MILESTONE_SLOTS.slice(0, count);
}

function cottage(tribe: string, x: number, y: number, size = 1) {
  const sprite = buildingSprite('Warehouse', tribe, 62 * size);
  sprite.position.set(x, y);
  return sprite;
}

export function settlementArt(tribe: string, level: number, own: boolean) {
  const root = new Container();
  const stage = settlementStage(level);
  const milestones = settlementMilestoneBuildings(level);
  const baseRadius = stage === 'Village' ? 45 : stage === 'Town' ? 58 : 71;
  const radius = baseRadius + milestones.length * 4;

  // Soft tribe-themed feathered ground pad blends the settlement seamlessly into the terrain.
  const tribeKey = (['Romans', 'Germans', 'Greeks', 'Mongols', 'Persians'].includes(tribe) ? tribe : 'Romans') as
    'Romans' | 'Germans' | 'Greeks' | 'Mongols' | 'Persians';
  const groundPad = new Sprite(groundBlendTexture(tribeKey));
  groundPad.anchor.set(0.5);
  groundPad.position.set(0, 7);
  groundPad.width = (radius + 26) * 2;
  groundPad.height = (radius + 26) * 0.96;
  groundPad.alpha = 0.85;
  root.addChild(groundPad);

  // Warm ambient ground ring & subtle inner courtyard path lines.
  const plaza = new Graphics()
    .ellipse(0, 9, radius + 3, radius * .44).stroke({ color: own ? 0xf2dc94 : 0xc6bc96, width: own ? 1.8 : 1.1, alpha: own ? .72 : .18 });
  if (stage !== 'Village') {
    plaza.ellipse(0, 6, radius * 0.52, radius * 0.23).fill({ color: 0xe6d6ad, alpha: 0.14 });
  }
  root.addChild(plaza);

  const pieces: { sprite: Sprite; y: number; width: number; building?: string }[] = [];
  const push = (sprite: Sprite, building?: string) => pieces.push({ sprite, y: sprite.y, width: sprite.width, building });

  for (const slot of milestones) {
    const sprite = buildingSprite(slot.building, tribe, slot.width);
    sprite.position.set(slot.x, slot.y);
    push(sprite, slot.building);
  }

  if (stage === 'Village') {
    push(cottage(tribe, -17, -7, .9));
    push(cottage(tribe, 23, 10, .7));
    push(cottage(tribe, -27, 22, .6));
    push(terrainSprite(6, 39, 38, 22));
  } else {
    const hall = buildingSprite('MainHall', tribe, stage === 'Town' ? 100 : 123);
    hall.position.set(0, -3);
    push(hall, 'MainHall');
    push(cottage(tribe, -44, 15, .75));
    push(cottage(tribe, 44, 12, .72));
    if (stage === 'City') {
      push(cottage(tribe, -47, -17, .65));
      push(cottage(tribe, 45, -19, .65));
      const wall = buildingSprite('Wall', tribe, 99);
      wall.position.set(1, 34);
      push(wall, 'Wall');
    } else {
      push(terrainSprite(6, 43, 41, 28));
    }
  }

  pieces.sort((a, b) => a.y - b.y);
  // Render unified cast contact shadows beneath every building first so buildings sit firmly on the earth.
  const shadows = new Container();
  for (const piece of pieces) {
    const shadow = makeContactShadow(piece.width * 0.96, piece.width * 0.36, 0.44);
    shadow.position.set(piece.sprite.x + piece.width * 0.06, piece.sprite.y + 1);
    shadows.addChild(shadow);
  }
  root.addChild(shadows);

  for (const piece of pieces) {
    root.addChild(piece.sprite);
    if (piece.building === 'Smithy') {
      const forgeGlow = new Sprite(warmGlowTexture());
      forgeGlow.anchor.set(0.5);
      forgeGlow.position.set(piece.sprite.x - 2, piece.sprite.y - 10);
      forgeGlow.width = 40;
      forgeGlow.height = 30;
      forgeGlow.alpha = 0.45;
      root.addChild(forgeGlow);
    }
  }
  return root;
}
