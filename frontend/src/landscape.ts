import { Container, Graphics, Sprite, Text, Texture, TilingSprite } from 'pixi.js';
import { t } from './locale';
import { terrainSprite, groundTexture } from './art';
import { cloudShadowTexture, drawBird, grassClumpTexture, hillMoundTexture, makeContactShadow, terrainDetailTexture, type ScrubBiome } from './visual-fx';
export interface BiomeRegion { id: number; kind: string; center: {x:number;y:number}; boundary:{x:number;y:number}[]; wood:number; iron:number; stone:number; wheat:number }

export function biomeAt(regions: BiomeRegion[], point: {x:number;y:number}) {
    return regions.find(r=>{let inside=false;for(let i=0,j=r.boundary.length-1;i<r.boundary.length;j=i++){const a=r.boundary[i]!,b=r.boundary[j]!;if((a.y>point.y)!==(b.y>point.y)&&point.x<(b.x-a.x)*(point.y-a.y)/(b.y-a.y)+a.x)inside=!inside;}return inside;})??[...regions].sort((a,b)=>Math.hypot(a.center.x-point.x,a.center.y-point.y)-Math.hypot(b.center.x-point.x,b.center.y-point.y))[0];
}
type Point = { x: number; y: number };
export interface Landscape {
    animate(time: number): void;
    setDetail(scale: number): void;
    setBoundaries(visible: boolean): void;
    destroy(): void;
}
export function riverX(y: number) { return 2205 + Math.sin(y / 480) * 225 + Math.sin(y / 1012) * 90; }
const bridgeYs = [600, 1470, 2325];
const riverWidth = (y: number) => {
    // Narrow slightly near bridges so crossings look architecturally grounded, and widen into scenic basins between them.
    const bridgePinch = bridgeYs.reduce((min, by) => Math.min(min, Math.min(1, Math.abs(y - by) / 140)), 1);
    const organic = 24 + Math.sin(y / 210) * 8 + Math.sin(y / 93 + 1.1) * 4.5 + Math.cos(y / 430) * 6;
    return Math.max(19, organic * (0.76 + 0.24 * bridgePinch));
};
const project = (p: Point): Point => ({ x: p.x, y: p.y * .65 });
const distance = (a: Point, b: Point) => Math.hypot(a.x - b.x, a.y - b.y);

// Route roads along each bank with gentle organic curvature and cross only at a bridge. Roads remain decorative.
function roadRoute(a: Point, b: Point): Point[] {
    const sideA = Math.sign(a.x - riverX(a.y)) || 1;
    const sideB = Math.sign(b.x - riverX(b.y)) || 1;
    const approach = (from: Point, to: Point, side: number) => {
        const len = distance(from, to);
        const steps = Math.max(6, Math.ceil(len / 28));
        const dx = to.x - from.x, dy = to.y - from.y;
        const normLen = Math.max(1, Math.hypot(dx, dy));
        const nx = -dy / normLen, ny = dx / normLen;
        const phase = ((from.x * 0.013 + from.y * 0.017 + to.x * 0.007) % (Math.PI * 2));
        const swayAmp = Math.min(95, len * 0.11);
        return Array.from({ length: steps + 1 }, (_, i) => {
            const t = i / steps;
            const envelope = Math.sin(t * Math.PI);
            const curve = envelope * swayAmp * (Math.sin(t * Math.PI * 2 + phase) * 0.65 + Math.sin(t * Math.PI + phase * 1.7) * 0.45);
            const baseY = from.y + dy * t + ny * curve;
            const baseOffset = (from.x - riverX(from.y)) * (1 - t) + (to.x - riverX(to.y)) * t + nx * curve;
            const safeX = riverX(baseY) + side * Math.max(riverWidth(baseY) + 28, Math.abs(baseOffset));
            return { x: safeX, y: baseY };
        });
    };
    if (sideA === sideB) return [a, ...approach(a, b, sideA), b];
    const bridgeY = [...bridgeYs].sort((y1, y2) => {
        const cost = (y: number) => distance(a, { x: riverX(y) + sideA * 66, y }) + distance(b, { x: riverX(y) + sideB * 66, y });
        return cost(y1) - cost(y2);
    })[0]!;
    const near = { x: riverX(bridgeY) + sideA * 66, y: bridgeY };
    const far = { x: riverX(bridgeY) + sideB * 66, y: bridgeY };
    return [a, ...approach(a, near, sideA), far, ...approach(far, b, sideB), b];
}

// Cache the expensive 4096x2662 blurred biome canvas across landscape redraws (e.g. lobby slot changes)
// so the browser main thread never suffers a 2-second CPU freeze re-baking identical biomes.
let cachedBiomeKey = '';
let cachedBiomeTexture: Texture | null = null;

function buildOrReuseBiomeTexture(regions: BiomeRegion[], WORLD_LEFT: number, WORLD_TOP: number, WORLD_W: number, WORLD_H: number, TERRAIN_SCALE: number, TERRAIN_W: number, TERRAIN_H: number, palette: Record<string, number>): Texture {
    const key = regions.map(r => `${r.id}:${r.kind}:${Math.round(r.center.x)},${Math.round(r.center.y)}`).join('|');
    if (cachedBiomeTexture && !cachedBiomeTexture.destroyed && cachedBiomeKey === key)
        return cachedBiomeTexture;
    if (cachedBiomeTexture && !cachedBiomeTexture.destroyed)
        cachedBiomeTexture.destroy(true);

    const terrainCanvas = document.createElement('canvas');
    terrainCanvas.width = TERRAIN_W; terrainCanvas.height = TERRAIN_H;
    const terrainContext = terrainCanvas.getContext('2d')!;
    const layerCanvas = document.createElement('canvas');
    layerCanvas.width = terrainCanvas.width; layerCanvas.height = terrainCanvas.height;
    const layerContext = layerCanvas.getContext('2d')!;
    const maskCanvas = document.createElement('canvas');
    maskCanvas.width = terrainCanvas.width; maskCanvas.height = terrainCanvas.height;
    const maskContext = maskCanvas.getContext('2d')!;
    for (const region of regions) {
        const texture = groundTexture(region.kind === 'Desert' ? 3 : region.kind === 'Highlands' ? 2 : 0);
        const frame = texture.frame, tile = document.createElement('canvas');
        tile.width = Math.max(64, Math.round(frame.width * .14)); tile.height = Math.max(64, Math.round(frame.height * .14));
        tile.getContext('2d')!.drawImage(texture.source.resource as CanvasImageSource, frame.x, frame.y, frame.width, frame.height, 0, 0, tile.width, tile.height);
        layerContext.clearRect(0, 0, terrainCanvas.width, terrainCanvas.height);
        layerContext.fillStyle = layerContext.createPattern(tile, 'repeat')!;
        layerContext.fillRect(0, 0, terrainCanvas.width, terrainCanvas.height);
        layerContext.globalAlpha = region.kind === 'Woodland' ? .36 : .18;
        layerContext.fillStyle = '#' + (palette[region.kind] ?? 0xa8b77c).toString(16).padStart(6, '0');
        layerContext.fillRect(0, 0, terrainCanvas.width, terrainCanvas.height); layerContext.globalAlpha = 1;
        maskContext.clearRect(0, 0, terrainCanvas.width, terrainCanvas.height);
        maskContext.filter = 'blur(12px)'; maskContext.fillStyle = '#ffffff'; maskContext.beginPath();
        region.boundary.forEach((p, i) => {
            const wx = p.x <= 46 ? WORLD_LEFT : p.x >= 4454 ? WORLD_LEFT + WORLD_W : p.x;
            const wy = p.y <= 46 ? WORLD_TOP : p.y >= 4454 ? WORLD_TOP + WORLD_H : p.y * .65;
            const x = (wx - WORLD_LEFT) / TERRAIN_SCALE;
            const y = (wy - WORLD_TOP) / TERRAIN_SCALE;
            if (i) maskContext.lineTo(x, y); else maskContext.moveTo(x, y);
        });
        maskContext.closePath(); maskContext.fill();
        layerContext.globalCompositeOperation = 'destination-in'; layerContext.drawImage(maskCanvas, 0, 0);
        layerContext.globalCompositeOperation = 'source-over'; terrainContext.drawImage(layerCanvas, 0, 0);
    }
    layerCanvas.width = maskCanvas.width = 1;
    cachedBiomeKey = key;
    cachedBiomeTexture = Texture.from(terrainCanvas);
    return cachedBiomeTexture;
}

export function drawLandscape(root: Container, regions: BiomeRegion[], settlements: Point[], oases: Point[] = []): Landscape {
    root.removeChildren().forEach(c => c.destroy({ children: true, context: true, style: true }));
    let seed = regions.reduce((s, r) => s + Math.floor(r.center.x + r.center.y), 43);
    const random = () => { seed = (seed * 1664525 + 1013904223) >>> 0; return seed / 4294967296; };
    const kindAt = (x: number, y: number) => biomeAt(regions, { x, y: y / .65 })?.kind;
    const palette: Record<string, number> = { Woodland: 0x536e49, Highlands: 0x939183, Grassland: 0xa8b77c, Desert: 0xdac18b };
    const WORLD_LEFT = -6966, WORLD_TOP = -4527, TERRAIN_SCALE = 4.5, TERRAIN_W = 4096, TERRAIN_H = 2662;
    const WORLD_W = TERRAIN_W * TERRAIN_SCALE, WORLD_H = TERRAIN_H * TERRAIN_SCALE;
    const ownedTextures: Texture[] = [];
    const base = new TilingSprite({ texture: groundTexture(0), width: WORLD_W, height: WORLD_H });
    base.position.set(WORLD_LEFT, WORLD_TOP); base.tileScale.set(.6); base.tint = 0xd6dfbc; root.addChild(base);
    // Reuse the baked 4096px GPU biome texture whenever regions are unchanged (eliminates 2s mid-game/lobby freeze).
    const terrainTexture = buildOrReuseBiomeTexture(regions, WORLD_LEFT, WORLD_TOP, WORLD_W, WORLD_H, TERRAIN_SCALE, TERRAIN_W, TERRAIN_H, palette);
    const terrain = new Sprite(terrainTexture); terrain.position.set(WORLD_LEFT, WORLD_TOP); terrain.scale.set(TERRAIN_SCALE); root.addChild(terrain);

    // Crisp fine-grain painterly detail overlay removes the blurriness of the 4.5x upscaled biome canvas.
    const detailTile = new TilingSprite({ texture: terrainDetailTexture(), width: WORLD_W, height: WORLD_H });
    detailTile.position.set(WORLD_LEFT, WORLD_TOP);
    detailTile.tileScale.set(1.15);
    detailTile.alpha = 0.85;
    root.addChild(detailTile);

    const ground = new Graphics(), details = new Graphics(); root.addChild(ground, details);
    // Soft 2.5D rolling-hill mounds give the playfield tangible elevation & sunlit/shaded topography.
    const relief = new Container();
    relief.eventMode = 'none';
    for (let i = 0; i < 46; i++) {
        const hx = 180 + random() * 4140;
        const hy = 120 + random() * 2680;
        if (Math.abs(hx - riverX(hy)) < 140) continue;
        const hKind = kindAt(hx, hy);
        const mound = new Sprite(hillMoundTexture());
        mound.anchor.set(0.5);
        const w = (hKind === 'Highlands' ? 230 : 185) + random() * 145;
        mound.width = w;
        mound.height = w * (0.48 + random() * 0.14);
        mound.position.set(hx, hy);
        mound.alpha = hKind === 'Highlands' ? 0.62 : hKind === 'Desert' ? 0.55 : 0.44;
        if (hKind === 'Desert') mound.tint = 0xffe4b3;
        else if (hKind === 'Woodland') mound.tint = 0xcfe0c0;
        relief.addChild(mound);
    }
    root.addChild(relief);
    // Low relief and ground cover establish biome identity without looking collectible.
    for (let i = 0; i < 6200; i++) {
        const x = -2200 + random() * 8900, y = -1500 + random() * 5925, kind = kindAt(x, y);
        if (kind === 'Desert') {
            const w = 22 + random() * 68, h = 5 + random() * 12;
            ground.moveTo(x - w, y).quadraticCurveTo(x, y - h * 2.1, x + w, y + h)
                .quadraticCurveTo(x, y - h * 0.9, x - w, y).fill({ color: 0xb18e58, alpha: .12 });
            details.moveTo(x - w * .82, y - 1).quadraticCurveTo(x, y - h * 1.55, x + w * .82, y + h * .65)
                .stroke({ color: 0xffe9b5, alpha: .26, width: 1.5 });
        } else if (kind === 'Highlands') {
            ground.ellipse(x, y, 20 + random() * 38, 7 + random() * 13).fill({ color: 0x626758, alpha: .09 });
            details.poly([x - 4, y, x - 2, y - 4, x + 3, y - 3, x + 5, y + 1]).fill({ color: 0x616b5d, alpha: .25 });
            if (i % 7 === 0) {
                details.poly([x - 3, y - 2, x - 1, y - 4, x + 2, y - 2]).fill({ color: 0xbfc2b2, alpha: .26 });
            }
        } else {
            ground.ellipse(x, y, 14 + random() * 32, 5 + random() * 11).fill({ color: kind === 'Woodland' ? 0x3b5d3a : 0xd5d090, alpha: .09 });
            details.moveTo(x - 3, y).lineTo(x - 5, y - 4).moveTo(x, y).lineTo(x, y - 6).moveTo(x + 2, y).lineTo(x + 5, y - 3)
                .stroke({ color: kind === 'Woodland' ? 0x42663c : 0x527546, alpha: .24, width: 1.1 });
            if (kind === 'Grassland' && i % 11 === 0) {
                const flowerColor = i % 22 === 0 ? 0xfbf0be : 0xf4d27c;
                details.circle(x + 3, y - 4, 1.35).fill({ color: flowerColor, alpha: .42 });
            }
        }
    }

    const towns = settlements.map(project), springs = oases.map(project);
    // Minimum spanning tree of route distances: connected nearby settlements, no list-order ring.
    const edges = towns.flatMap((a, i) => towns.slice(i + 1).map((b, offset) => {
        const route = roadRoute(a, b);
        return { a: i, b: i + offset + 1, route, length: route.reduce((sum, p, k) => sum + (k ? distance(route[k - 1]!, p) : 0), 0) };
    })).sort((a, b) => a.length - b.length);
    const groups = towns.map((_, i) => i), routes: Point[][] = [];
    for (const edge of edges) {
        const from = groups[edge.a]!, to = groups[edge.b]!;
        if (from === to) continue;
        routes.push(edge.route);
        groups.forEach((group, i) => { if (group === to) groups[i] = from; });
    }
    const roads = new Graphics(); root.addChild(roads);
    for (const route of routes) {
        for (const [width, color, alpha] of [[22, 0x61563b, .14], [14, 0x998661, .42], [9, 0xc3ae84, .68], [4, 0xe2cfa6, .52]] as const) {
            roads.moveTo(route[0]!.x, route[0]!.y);
            route.slice(1).forEach(p => roads.lineTo(p.x, p.y));
            roads.stroke({ color, width, alpha, join: 'round', cap: 'round' });
        }
    }
    const roadPoints = routes.flat();
    const usedBridgeYs = bridgeYs.filter(y => routes.some(route => route.some((p, i) => {
        const next = route[i + 1];
        return next && p.y === y && next.y === y && (p.x - riverX(y)) * (next.x - riverX(y)) < 0;
    })));
    const river = new Graphics();
    // Soft mossy shoreline -> sandy bank -> wet edge -> deep turquoise channel -> bright sunlit water center.
    for (const [extra, color, alpha] of [
        [30, 0x6c885a, .20],
        [18, 0xa8ac7e, .55],
        [10, 0xc9ba8f, .96],
        [4, 0x3b6e6d, .95],
        [1, 0x4b8d89, 1],
        [-4, 0x5ea59f, .92],
        [-10, 0x7bc0b4, .75],
        [-15, 0x9bd4c5, .42],
    ] as const) {
        const left: number[] = [], right: number[] = [];
        for (let y = WORLD_TOP; y <= WORLD_TOP + WORLD_H; y += 16) {
            const width = Math.max(4, riverWidth(y) + extra);
            left.push(riverX(y) - width, y); right.unshift(riverX(y) + width, y);
        }
        river.poly([...left, ...right]).fill({ color, alpha });
    }
    // Natural sandbars & tiny grassy islets nestled in the wider river basins (away from bridges).
    for (const iy of [240, 1020, 1890, 2680]) {
        if (usedBridgeYs.some(by => Math.abs(by - iy) < 120)) continue;
        const w = riverWidth(iy);
        if (w < 26) continue;
        const ix = riverX(iy) + (iy % 2 === 0 ? -3 : 4);
        const rx = Math.min(13, w * 0.34), ry = 24 + (iy % 13);
        river.ellipse(ix + 1, iy + 2, rx + 4, ry + 5).fill({ color: 0x3b6e6d, alpha: .38 });
        river.ellipse(ix, iy, rx + 2, ry + 2).fill({ color: 0xcab98b, alpha: .95 });
        river.ellipse(ix - 0.5, iy - 1, Math.max(4, rx - 2.5), Math.max(10, ry - 4)).fill({ color: 0x7ea062, alpha: .85 });
        river.circle(ix - 1, iy - 4, 2.2).fill({ color: 0x4b7440, alpha: .7 });
        river.circle(ix + 2, iy + 5, 1.8).fill({ color: 0xb2ab92, alpha: .85 });
    }
    // Riverside reeds, mossy pebbles, and sandy shoals break up the mathematical smoothness of the banks.
    for (let y = -1200; y <= 4100; y += 34) {
        if (usedBridgeYs.some(by => Math.abs(by - y) < 42)) continue;
        for (const side of [-1, 1] as const) {
            if (random() < 0.45) continue;
            const bx = riverX(y) + side * (riverWidth(y) + 8 + random() * 10);
            if (random() < 0.55) {
                river.ellipse(bx, y + 1, 5 + random() * 5, 2.2 + random() * 2).fill({ color: 0x4b6e44, alpha: .38 });
                river.moveTo(bx - 2, y).lineTo(bx - 3, y - 6).moveTo(bx, y).lineTo(bx + 1, y - 8).moveTo(bx + 2, y).lineTo(bx + 4, y - 5)
                    .stroke({ color: 0x3d633b, width: 1.3, alpha: .55 });
            } else {
                const rx = 3 + random() * 4;
                river.ellipse(bx + 1, y + 2, rx * 1.1, rx * 0.55).fill({ color: 0x3a473a, alpha: .25 });
                river.ellipse(bx, y, rx, rx * 0.6).fill({ color: 0xa6a088, alpha: .85 });
                river.ellipse(bx - rx * 0.25, y - rx * 0.2, rx * 0.45, rx * 0.25).fill({ color: 0xd9d2b8, alpha: .55 });
            }
        }
    }
    root.addChild(river);
    const water = new Graphics(); root.addChild(water);
    // Painterly stone-and-timber arched bridges aligned with the road centerline and casting soft shadows onto the water.
    const bridges = new Graphics();
    for (const y of usedBridgeYs) {
        const x = riverX(y);
        // Cast shadow over the river water (sun from top-left)
        bridges.roundRect(x - 62, y + 6, 134, 24, 6).fill({ color: 0x183834, alpha: .36 });
        // Stone abutments anchored into both banks
        for (const ax of [x - 74, x + 52]) {
            bridges.roundRect(ax, y - 16, 22, 32, 4).fill(0x8e836a).stroke({ color: 0x4c4435, width: 1.4 });
            bridges.roundRect(ax + 2, y - 14, 18, 10, 2).fill({ color: 0xc2b595, alpha: .65 });
        }
        // Arched stone foundation & timber roadway deck
        bridges.roundRect(x - 66, y - 13, 132, 26, 4).fill(0x7c6e55).stroke({ color: 0x423828, width: 1.5 });
        bridges.roundRect(x - 62, y - 9, 124, 18, 2).fill(0xb99869);
        // Sunlit warm plank highlight down the middle
        bridges.rect(x - 60, y - 7, 120, 7).fill({ color: 0xd4b684, alpha: .6 });
        for (let dx = -56; dx < 58; dx += 8) {
            bridges.moveTo(x + dx, y - 9).lineTo(x + dx, y + 9).stroke({ color: 0x6f5737, width: 1.2, alpha: .55 });
        }
        // Sculpted stone parapets (top sunlit wall & bottom shaded wall)
        bridges.roundRect(x - 68, y - 15, 136, 6, 2).fill(0x9a8f74).stroke({ color: 0x494030, width: 1.2 })
            .moveTo(x - 65, y - 14).lineTo(x + 65, y - 14).stroke({ color: 0xefe3be, width: 1.8, alpha: .9 });
        bridges.roundRect(x - 68, y + 9, 136, 7, 2).fill(0x736954).stroke({ color: 0x3b3326, width: 1.2 })
            .moveTo(x - 65, y + 10).lineTo(x + 65, y + 10).stroke({ color: 0xd3c49d, width: 1.5, alpha: .8 });
        // Corner stone pillars with warm lantern capstones
        for (const dx of [-66, -24, 20, 60]) {
            for (const dy of [-18, 7]) {
                bridges.roundRect(x + dx, y + dy, 8, 10, 2).fill(0xa99e82).stroke({ color: 0x453d2e, width: 1.1 });
                bridges.rect(x + dx + 1, y + dy + 1, 6, 3).fill(0xeee2bd);
            }
        }
    }
    root.addChild(bridges);

    const scenery = new Container(); scenery.sortableChildren = true; root.addChild(scenery);
    const swaying: { sprite: Sprite; phase: number }[] = [];
    const placed: { x: number; y: number; width: number }[] = [];
    // Keep all trees, boulders, and mountains outside/behind the village perimeter so nothing stands between villages,
    // while maintaining wide clearings around outer settlements, oases, roads, and the river.
    const villageOuterRadius = Math.max(1750, ...settlements.map(s => distance(s, { x: 2250, y: 2250 }))) + 260;
    const clear = (x: number, y: number, size: number) => {
        const visual = { x, y: y - size * .42 };
        const outsideVillageRing = (pt: Point) => Math.hypot(pt.x - 2250, pt.y / .65 - 2250) >= villageOuterRadius;
        const clearOf = (p: Point, r: number) => distance(p, { x, y }) >= r && distance(p, visual) >= r;
        return outsideVillageRing({ x, y }) && outsideVillageRing(visual) &&
            towns.every(p => clearOf(p, 260 + size * .55) &&
                !(Math.abs(x - p.x) < 175 + size * .4 && y > p.y - 20 && y < p.y + 155 + size * .5)) &&
            springs.every(p => clearOf(p, 230 + size * .55) &&
                !(Math.abs(x - p.x) < 140 + size * .35 && y > p.y - 20 && y < p.y + 135 + size * .45)) &&
            Math.abs(x - riverX(y)) > riverWidth(y) + 48 + size * .4 &&
            !roadPoints.some(p => distance(p, { x, y }) < 34 + size * .45 || distance(p, visual) < 30 + size * .4) &&
            clearOf({ x: 2250, y: 1462.5 }, 220 + size * .5);
    };
    const clearInterior = (x: number, y: number, size: number) => {
        const visual = { x, y: y - size * .42 };
        const clearOf = (p: Point, r: number) => distance(p, { x, y }) >= r && distance(p, visual) >= r;
        return x > 260 && x < 4240 && y > 180 && y < 2740 &&
            towns.every(p => clearOf(p, 215 + size * .55) &&
                !(Math.abs(x - p.x) < 155 + size * .35 && y > p.y - 25 && y < p.y + 145 + size * .45)) &&
            springs.every(p => clearOf(p, 175 + size * .55) &&
                !(Math.abs(x - p.x) < 125 + size * .3 && y > p.y - 20 && y < p.y + 125 + size * .4)) &&
            Math.abs(x - riverX(y)) > riverWidth(y) + 38 + size * .38 &&
            !roadPoints.some(p => distance(p, { x, y }) < 42 + size * .45 || distance(p, visual) < 36 + size * .4) &&
            clearOf({ x: 2250, y: 1462.5 }, 235 + size * .5);
    };
    const placeSprite = (index: number, size: number, x: number, y: number, kind: string, checkFn: (x: number, y: number, size: number) => boolean) => {
        if (!checkFn(x, y, size) || kindAt(x, y) !== kind || placed.some(p => distance(p, { x, y }) < (p.width + size) * .28)) return;
        const shadow = makeContactShadow(size * 0.92, size * 0.36, 0.36);
        shadow.position.set(x + size * 0.08, y - size * 0.02);
        shadow.zIndex = y - 1;
        scenery.addChild(shadow);
        const sprite = terrainSprite(index, size, x, y); sprite.zIndex = y;
        if (random() < .5) sprite.scale.x *= -1;
        sprite.tint = kind === 'Woodland' ? 0xb4c8a8 : kind === 'Highlands' ? 0xc8cab8 : kind === 'Desert' ? 0xe5d3ae : 0xd4dcbe;
        sprite.alpha = .92;
        scenery.addChild(sprite); placed.push({ x, y, width: size });
        if (index < 2) swaying.push({ sprite, phase: random() * Math.PI * 2 });
    };
    const place = (index: number, size: number, x: number, y: number, kind: string) => placeSprite(index, size, x, y, kind, clear);
    // Paint low, ground-blended boulder clusters directly into ground/details so rocks match the biome palette
    // and form natural organic formations instead of stamped straight-line rows of alpine icons.
    const drawOutcrop = (cx: number, cy: number, kind: string, span: number) => {
        if (!clear(cx, cy, span * 1.4) || kindAt(cx, cy) !== kind || placed.some(p => distance(p, { x: cx, y: cy }) < (p.width + span) * .45)) return;
        const palette = kind === 'Desert'
            ? { base: 0xa67e49, mid: 0xc2975e, hi: 0xdbba83, rim: 0x6f512f }
            : { base: 0x6c6e60, mid: 0x878879, hi: 0xa4a393, rim: 0x4b4e42 };
        const count = 3 + Math.floor(random() * 4);
        ground.ellipse(cx, cy + span * .12, span * .72, span * .34).fill({ color: palette.rim, alpha: .14 });
        const stones = Array.from({ length: count }, (_, idx) => {
            const a = random() * Math.PI * 2, d = Math.sqrt(random()) * span * .48;
            return {
                x: cx + Math.cos(a) * d,
                y: cy + Math.sin(a) * d * .62,
                r: (idx === 0 ? .52 : .24 + random() * .26) * span * .55,
            };
        }).sort((a, b) => a.y - b.y);
        for (const s of stones) {
            const w = s.r * (1.05 + random() * .35), h = s.r * (.62 + random() * .32);
            ground.ellipse(s.x + w * .12, s.y + h * .28, w * .98, h * .46).fill({ color: palette.rim, alpha: .18 });
            ground.poly([
                s.x - w, s.y + h * .18,
                s.x - w * .68, s.y - h * .65,
                s.x - w * .08, s.y - h * .95,
                s.x + w * .64, s.y - h * .58,
                s.x + w, s.y + h * .15,
                s.x + w * .38, s.y + h * .38,
                s.x - w * .45, s.y + h * .35,
            ]).fill({ color: palette.base, alpha: .85 }).stroke({ color: palette.rim, alpha: .24, width: 1.2 });
            ground.poly([
                s.x - w * .68, s.y - h * .65,
                s.x - w * .08, s.y - h * .95,
                s.x + w * .45, s.y - h * .55,
                s.x + w * .06, s.y - h * .18,
                s.x - w * .52, s.y - h * .22,
            ]).fill({ color: palette.hi, alpha: .66 });
            ground.poly([
                s.x + w * .06, s.y - h * .18,
                s.x + w * .64, s.y - h * .58,
                s.x + w, s.y + h * .15,
                s.x + w * .38, s.y + h * .38,
            ]).fill({ color: palette.mid, alpha: .58 });
        }
        placed.push({ x: cx, y: cy, width: span * 1.1 });
    };
    for (let i = 0; i < 640; i++) {
        const x = -2100 + random() * 8700, y = -1400 + random() * 5725, kind = kindAt(x, y);
        const worldDist = Math.hypot(x - 2250, y / .65 - 2250);
        if (kind === 'Woodland') {
            const span = 110 + random() * 60;
            for (let j = 0; j < 20; j++) {
                const angle = random() * Math.PI * 2, radius = Math.sqrt(random());
                place(j % 4 === 0 ? 0 : 1, 44 + random() * 26, x + Math.cos(angle) * radius * span, y + Math.sin(angle) * radius * span * .65, kind);
            }
        } else if (kind === 'Highlands') {
            if (i % 3 === 0) {
                const clusterCount = 2 + Math.floor(random() * 3);
                for (let j = 0; j < clusterCount; j++) {
                    const a = random() * Math.PI * 2, dist = 35 + random() * 85;
                    drawOutcrop(x + Math.cos(a) * dist, y + Math.sin(a) * dist * .62, kind, 36 + random() * 28);
                }
            }
            if (worldDist > 2650 && i % 24 === 0) {
                place(2, 118 + random() * 36, x, y, kind);
            }
        } else if (kind === 'Desert' && i % 4 === 0) {
            drawOutcrop(x, y, kind, 28 + random() * 24);
            if (worldDist > 2450 && i % 20 === 0) {
                place(4, 62 + random() * 22, x + (random() - .5) * 90, y + (random() - .5) * 60, kind);
            }
        }
    }
    // Curated non-blocking interior nature pockets give the central playfield handcrafted 2.5D charm
    // without ever obscuring villages, oases, roads, or the central Crown Keep.
    const drawInteriorOutcrop = (cx: number, cy: number, kind: string, span: number) => {
        if (!clearInterior(cx, cy, span * 1.4) || kindAt(cx, cy) !== kind || placed.some(p => distance(p, { x: cx, y: cy }) < (p.width + span) * .6)) return;
        const pal = kind === 'Desert'
            ? { base: 0xa67e49, mid: 0xc2975e, hi: 0xdfc18a, rim: 0x6f512f }
            : { base: 0x6c6e60, mid: 0x878879, hi: 0xa9a898, rim: 0x4b4e42 };
        ground.ellipse(cx + 3, cy + span * .14, span * .72, span * .34).fill({ color: pal.rim, alpha: .20 });
        for (let idx = 0; idx < 3; idx++) {
            const a = idx * 2.1 + random() * 0.7, d = idx === 0 ? 0 : span * 0.36;
            const sx = cx + Math.cos(a) * d, sy = cy + Math.sin(a) * d * .6;
            const w = (idx === 0 ? 0.56 : 0.30) * span, h = w * 0.65;
            ground.poly([sx - w, sy + h * .2, sx - w * .65, sy - h * .65, sx - w * .05, sy - h * .92, sx + w * .65, sy - h * .55, sx + w, sy + h * .15, sx + w * .35, sy + h * .38, sx - w * .45, sy + h * .34])
                .fill({ color: pal.base, alpha: .88 }).stroke({ color: pal.rim, alpha: .28, width: 1.1 });
            ground.poly([sx - w * .65, sy - h * .65, sx - w * .05, sy - h * .92, sx + w * .42, sy - h * .52, sx + w * .05, sy - h * .18, sx - w * .5, sy - h * .2])
                .fill({ color: pal.hi, alpha: .68 });
        }
        placed.push({ x: cx, y: cy, width: span * 1.2 });
    };
    const placeGrassClump = (x: number, y: number, width: number, kind: string) => {
        if (!clearInterior(x, y, width) || kindAt(x, y) !== kind || placed.some(p => distance(p, { x, y }) < (p.width + width) * .30)) return;
        const biome: ScrubBiome = (kind === 'Woodland' || kind === 'Highlands' || kind === 'Desert') ? kind : 'Grassland';
        const variant: 0 | 1 = random() < 0.5 ? 0 : 1;
        const sprite = new Sprite(grassClumpTexture(biome, variant));
        sprite.anchor.set(0.5, 0.8);
        sprite.width = width;
        sprite.height = width * 0.75;
        sprite.position.set(x, y);
        sprite.zIndex = y;
        if (random() < 0.5) sprite.scale.x *= -1;
        sprite.alpha = 0.88;
        scenery.addChild(sprite);
        placed.push({ x, y, width });
        swaying.push({ sprite, phase: random() * Math.PI * 2 });
    };
    for (let i = 0; i < 165; i++) {
        const ix = 340 + random() * 3820, iy = 220 + random() * 2480;
        const kind = kindAt(ix, iy);
        if (!kind) continue;
        if (kind === 'Woodland') {
            const count = 2 + Math.floor(random() * 3);
            for (let j = 0; j < count; j++) {
                placeGrassClump(ix + (random() - 0.5) * 76, iy + (random() - 0.5) * 48, 38 + random() * 18, kind);
            }
        } else if (kind === 'Grassland') {
            placeGrassClump(ix, iy, 36 + random() * 18, kind);
            if (random() < 0.6) placeGrassClump(ix + (random() - 0.5) * 48, iy + (random() - 0.5) * 30, 30 + random() * 14, kind);
        } else if (kind === 'Highlands') {
            drawInteriorOutcrop(ix, iy, kind, 24 + random() * 18);
            if (random() < 0.55) placeGrassClump(ix + (random() - 0.5) * 52, iy + (random() - 0.5) * 32, 34 + random() * 14, kind);
        } else if (kind === 'Desert') {
            if (random() < 0.55) placeGrassClump(ix, iy, 34 + random() * 16, kind);
            else drawInteriorOutcrop(ix, iy, kind, 22 + random() * 16);
        }
    }
    // Lush riverbank grass & reed clumps scattered along the river's outer edges to soften the channel naturally.
    for (let y = 240; y <= 2680; y += 95) {
        if (usedBridgeYs.some(by => Math.abs(by - y) < 105)) continue;
        const side = random() < 0.5 ? -1 : 1;
        const rx = riverX(y) + side * (riverWidth(y) + 42 + random() * 26);
        const rKind = kindAt(rx, y);
        if (rKind) {
            placeGrassClump(rx, y, 36 + random() * 16, rKind);
        }
    }
    const names = new Container(); root.addChild(names);
    for (const region of regions) {
        const candidates = [region.center, ...Array.from({ length: 65 }, () => ({ x: 320 + random() * 3860, y: 260 + random() * 3980 }))]
            .filter(p => biomeAt(regions, p)?.id === region.id);
        const clearance = (p: Point) => {
            const point = project(p);
            return Math.min(...towns.map(s => distance(s, point) - 145), ...springs.map(s => distance(s, point) - 115),
                ...placed.map(s => distance(s, point) - s.width * .55), Math.abs(point.x - riverX(point.y)) - 65);
        };
        const spot = candidates.sort((a, b) => clearance(b) - clearance(a))[0] ?? region.center;
        const name = new Text({ text: t(region.kind), style: { fontFamily: 'Tahoma, sans-serif', fontSize: 24, fontWeight: 'bold', fill: 0xf6edd2, stroke: { color: 0x515e42, width: 2 } } });
        name.anchor.set(.5); name.position.set(spot.x, spot.y * .65); name.alpha = .76; names.addChild(name);
    }
    const boundaries = new Graphics(); boundaries.visible = false; root.addChild(boundaries);
    const seen = new Set<string>();
    for (const region of regions) for (let i = 0; i < region.boundary.length; i++) {
        const a = region.boundary[i]!, b = region.boundary[(i + 1) % region.boundary.length]!;
        if (a.x === b.x && (a.x === 45 || a.x === 4455) || a.y === b.y && (a.y === 45 || a.y === 4455)) continue;
        const key = [a, b].map(p => `${p.x.toFixed(4)},${p.y.toFixed(4)}`).sort().join(':');
        if (seen.has(key)) continue; seen.add(key);
        boundaries.moveTo(a.x, a.y * .65).lineTo(b.x, b.y * .65).stroke({ color: 0x384936, width: 5, alpha: .7 })
            .moveTo(a.x, a.y * .65).lineTo(b.x, b.y * .65).stroke({ color: 0xf9e4a7, width: 2, alpha: .95 });
    }
    // Soft drifting cloud shadows and tiny soaring birds give the map living diorama depth.
    const cloudLayer = new Container();
    cloudLayer.eventMode = 'none';
    const cloudShadows: { sprite: Sprite; vx: number; vy: number }[] = [];
    for (let i = 0; i < 8; i++) {
        const s = new Sprite(cloudShadowTexture());
        s.anchor.set(0.5);
        const sc = 3.2 + (i % 3) * 1.15;
        s.scale.set(sc, sc * 0.82);
        s.alpha = 0.22 + (i % 3) * 0.05;
        s.position.set(-400 + (i * 760) % 5400, -200 + ((i * 590) % 3400));
        cloudLayer.addChild(s);
        cloudShadows.push({ sprite: s, vx: 0.012 + (i % 3) * 0.004, vy: 0.003 + (i % 2) * 0.002 });
    }
    root.addChild(cloudLayer);

    const birds = new Graphics();
    birds.eventMode = 'none';
    root.addChild(birds);
    const birdFlocks = [
        { ox: 420, oy: 480, vx: 0.032, vy: 0.009, phase: 0.4 },
        { ox: 2650, oy: 1240, vx: 0.026, vy: -0.007, phase: 2.1 },
        { ox: 1480, oy: 2180, vx: 0.029, vy: 0.006, phase: 4.3 },
    ];

    return {
        setBoundaries(visible) { boundaries.visible = visible; },
        setDetail(scale) { details.visible = scale >= .56; names.alpha = scale < .38 ? .6 : 1; },
        destroy() { root.removeChildren().forEach(c => c.destroy({ children: true, context: true, style: true })); ownedTextures.forEach(texture => texture.destroy(true)); },
        animate(time) {
            swaying.forEach(({ sprite, phase }) => { sprite.skew.x = Math.sin(time / 3200 + phase) * .011; });
            // Flowing river currents & sparkling sun-glints along the water channel
            water.clear();
            for (let i = 0; i < 84; i++) {
                const y = ((i * 62 + time * .019) % 4400) - 650;
                if (usedBridgeYs.some(bridge => Math.abs(bridge - y) < 26)) continue;
                const w = riverWidth(y);
                const offset = Math.sin(i * 2.37) * Math.max(4, w - 9);
                const x = riverX(y) + offset;
                const len = 7 + (i % 4) * 2.5;
                water.moveTo(x - 1.5, y - len * 0.5).quadraticCurveTo(x + 1.5, y, x - 0.5, y + len * 0.5)
                    .stroke({ color: 0xe6f7ea, width: 1.4, alpha: .26 });
                // Periodic sun sparkle glint on the river surface
                if (i % 3 === 0) {
                    const sparkle = Math.max(0, Math.sin(time / 480 + i * 1.9));
                    if (sparkle > 0.55) {
                        const sa = (sparkle - 0.55) * 1.45;
                        water.circle(x + 3, y, 1.8).fill({ color: 0xfffbe0, alpha: sa * 0.72 });
                    }
                }
            }
            // Gently drifting world cloud shadows
            for (const c of cloudShadows) {
                if (c.sprite.destroyed) continue;
                c.sprite.x = ((c.sprite.x + 1100 + c.vx * 16) % 6800) - 1100;
                c.sprite.y = ((c.sprite.y + 700 + c.vy * 16) % 4400) - 700;
            }
            // Peaceful soaring bird pairs with subtle ground shadows
            birds.clear();
            for (const f of birdFlocks) {
                const bx = ((f.ox + time * f.vx) % 5200) - 350;
                const by = ((f.oy + time * f.vy + 3600) % 3400) - 200;
                for (let b = 0; b < 2; b++) {
                    const px = bx + b * 16;
                    const py = by + b * 9;
                    const flap = time / 240 + f.phase + b * 1.3;
                    drawBird(birds, px + 18, py + 34, flap, 0.85, 0.14);
                    drawBird(birds, px, py, flap, 0.95, 0.48);
                }
            }
        }
    };
}
export const previewRegions:BiomeRegion[]=[
    {id:0,kind:'Desert',center:{x:1035,y:1148},boundary:[{x:45,y:45},{x:2138,y:45},{x:2430,y:1778},{x:45,y:2542}],wood:1,iron:1,stone:1.15,wheat:1.15},
    {id:1,kind:'Highlands',center:{x:3398,y:1102},boundary:[{x:2138,y:45},{x:4455,y:45},{x:4455,y:2115},{x:2430,y:1778}],wood:1,iron:1.25,stone:1.2,wheat:1},
    {id:2,kind:'Woodland',center:{x:3442,y:3420},boundary:[{x:2430,y:1778},{x:4455,y:2115},{x:4455,y:4455},{x:2362,y:4455}],wood:1.3,iron:1,stone:1,wheat:1},
    {id:3,kind:'Grassland',center:{x:1058,y:3398},boundary:[{x:45,y:2542},{x:2430,y:1778},{x:2362,y:4455},{x:45,y:4455}],wood:1,iron:1,stone:1,wheat:1.25}
];

