import { Container, Graphics } from 'pixi.js';
import type { Point } from './map';

interface Route { to: Point; dx: number; dy: number; length: number; color: number }

export class MarchRoutes extends Container {
  private lines = new Graphics();
  private arrows = new Graphics();
  private routes: Route[] = [];
  private staticScale = 0;

  constructor() {
    super();
    this.eventMode = 'none';
    this.addChild(this.lines, this.arrows);
  }

  clear() {
    this.staticScale = 0;
    this.routes.length = 0;
    this.lines.clear();
    this.arrows.clear();
  }

  draw(from: Point, to: Point, color: number, width = 2) {
    const length = Math.hypot(to.x - from.x, to.y - from.y);
    if (length < 1) return;
    const dx = (to.x - from.x) / length, dy = (to.y - from.y) / length;
    this.routes.push({ to, dx, dy, length, color });
    this.lines.moveTo(from.x, from.y).lineTo(to.x, to.y)
      .stroke({ color: 0x1b2726, width: width + 3, alpha: .44 });
    for (let d = 0; d < length; d += 15) {
      const end = Math.min(d + 8, length);
      this.lines.moveTo(to.x - dx * d, to.y - dy * d).lineTo(to.x - dx * end, to.y - dy * end);
    }
    this.lines.stroke({ color, width: width + .6, alpha: .95, cap: 'round' });
  }

  animate(now: number, scale: number, reduced: boolean) {
    if (!this.routes.length || (reduced && this.staticScale === scale)) return;
    this.staticScale = reduced ? scale : 0;
    const g = this.arrows.clear();
    const size = Math.min(18, Math.max(8, 7 / scale));
    let budget = 96;
    for (const { to, dx, dy, length, color } of this.routes) {
      const spacing = Math.max(120, size * 13);
      // Anchor to destination so snapshots never restart the flow.
      const start = length < spacing ? length / 2 : spacing * (1 - (reduced ? .5 : now / 2400 % 1));
      for (let d = start; d < length; d += spacing) {
        const alpha = Math.min(1, d / size / 2, (length - d) / size / 2);
        if (alpha < .15) continue;
        const x = to.x - dx * d, y = to.y - dy * d;
        const a = size * dx, b = size * dy;
        g.moveTo(x + a * .6, y + b * .6)
          .lineTo(x - a * .6 + b * .72, y - b * .6 - a * .72)
          .lineTo(x - a * .3, y - b * .3)
          .lineTo(x - a * .6 - b * .72, y - b * .6 + a * .72).closePath()
          .fill({ color, alpha }).stroke({ color: 0x172627, width: size * .16, alpha });
        if (--budget === 0) return;
      }
    }
  }
}

export function drawFocus(g: Graphics, x: number, y: number, w: number, h: number, color: number, pulse: number) {
  g.ellipse(x, y, w, h).stroke({ color: 0x18382d, width: 6, alpha: .65 })
    .ellipse(x, y, w, h).stroke({ color, width: 2.8 })
    .ellipse(x, y, w + 5, h + 3).stroke({ color, width: 1.5, alpha: .35 + pulse * .4 });
  for (const side of [-1, 1]) {
    const cx = x + side * (w + 6 + pulse * 3);
    g.moveTo(cx - 7, y).lineTo(cx, y - 5).lineTo(cx + 7, y).lineTo(cx, y + 5).closePath()
      .fill(color).stroke({ color: 0x43311f, width: 1.6 });
  }
}

export function drawUpgrade(g: Graphics, t: number, reduced: boolean) {
  const lift = reduced ? 0 : 1 - (1 - t) ** 4;
  g.clear().moveTo(-60 - 54 * lift, 8)
    .bezierCurveTo(-60 - 54 * lift, 44 + 35 * lift, 60 + 54 * lift, 44 + 35 * lift, 60 + 54 * lift, 8)
    .stroke({ color: 0xffdb88, width: 3, alpha: 1 - t });
  if (reduced) return;
  for (let i = 0; i < 24; i++) {
    const p = (t - (i % 5) * .04) * 1.25;
    if (p <= 0 || p >= 1) continue;
    const angle = i * 2.4;
    const x = Math.cos(angle) * (61 + 37 * p);
    const y = 12 + Math.sin(angle) * 32 - (58 + i % 7 * 9) * p;
    const r = Math.sin(Math.PI * p) * (2 + i % 4);
    g.moveTo(x, y - r * 1.8).lineTo(x + r * .65, y).lineTo(x, y + r * 1.8)
      .lineTo(x - r * .65, y).closePath().fill(i % 3 ? 0xffd15b : 0xfff8cd);
  }
}
