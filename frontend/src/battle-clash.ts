import { Container, Graphics, Sprite } from 'pixi.js';
import { dustPuffTexture } from './visual-fx';

function drawSword(blade: number, guard: number): Graphics {
  return new Graphics()
    .roundRect(-2.5, -24, 5, 30, 2).fill(blade).stroke({ color: 0x3b3532, width: 1 })
    .rect(-8, 4, 16, 4).fill(guard)
    .rect(-2, 8, 4, 9).fill(0x5d3d28)
    .circle(0, 18, 2.5).fill(guard);
}

/** Draws animated crossed steel swords, churning battle dust, 2.5D arcing arrow/siege volleys with ground shadows, and role badges. */
export class BattleClash {
  readonly root = new Container();
  private readonly dustLayer = new Container();
  private readonly dustPuffs: Sprite[] = [];
  private readonly left = drawSword(0xf1f4f8, 0xd8b15f);
  private readonly right = drawSword(0xe3e8ef, 0xc79d4b);
  private readonly projectiles = new Graphics();
  private readonly sparks = new Graphics();
  private readonly badgesLayer = new Container();
  private readonly attackerBadges: Container[] = [];
  private readonly defenderBadges: Container[] = [];
  private volleySpan = 74;
  private isSiege = false;

  constructor() {
    for (let i = 0; i < 6; i++) {
      const puff = new Sprite(dustPuffTexture());
      puff.anchor.set(0.5);
      puff.tint = 0xdec896;
      puff.alpha = 0;
      this.dustLayer.addChild(puff);
      this.dustPuffs.push(puff);
    }
    this.left.position.set(-4, 2);
    this.right.position.set(4, 2);
    this.left.rotation = -.62;
    this.right.rotation = .62;
    this.root.addChild(this.dustLayer, this.projectiles, this.left, this.right, this.sparks, this.badgesLayer);
    this.root.eventMode = 'none';
  }

  /** Configures projectile span and siege fire boulders for active combat juice. */
  setCombatStyle(span: number, isSiege: boolean) {
    this.volleySpan = Math.max(46, Math.min(130, span));
    this.isSiege = isSiege;
  }

  /** Positions small red crossed swords in front of every attacking army and a red shield in front of every defending army. */
  setRoleBadges(attackerWorldPoints: { x: number; y: number }[], defenderWorldPoints: { x: number; y: number }[]) {
    while (this.attackerBadges.length < attackerWorldPoints.length) {
      const badge = this.drawSmallRedSwords();
      this.attackerBadges.push(badge);
      this.badgesLayer.addChild(badge);
    }
    for (let i = 0; i < this.attackerBadges.length; i++) {
      const badge = this.attackerBadges[i]!;
      const pt = attackerWorldPoints[i];
      if (!pt) {
        badge.visible = false;
      } else {
        badge.visible = true;
        badge.position.set(pt.x - this.root.x, pt.y - this.root.y);
      }
    }

    while (this.defenderBadges.length < defenderWorldPoints.length) {
      const badge = this.drawRedShield();
      this.defenderBadges.push(badge);
      this.badgesLayer.addChild(badge);
    }
    for (let i = 0; i < this.defenderBadges.length; i++) {
      const badge = this.defenderBadges[i]!;
      const pt = defenderWorldPoints[i];
      if (!pt) {
        badge.visible = false;
      } else {
        badge.visible = true;
        badge.position.set(pt.x - this.root.x, pt.y - this.root.y);
      }
    }
  }

  /** Fallback single-side helper for tests or 1v1 positioning. */
  setSides(attackerSide?: -1 | 1) {
    if (!attackerSide) {
      this.setRoleBadges([], []);
      return;
    }
    this.setRoleBadges(
      [{ x: this.root.x + attackerSide * 32, y: this.root.y + 2 }],
      [{ x: this.root.x - attackerSide * 32, y: this.root.y + 2 }]
    );
  }

  private drawSmallRedSwords(): Container {
    const group = new Container();
    for (const dir of [-1, 1] as const) {
      const g = new Graphics()
        .moveTo(0, 7.5).lineTo(0, -9).stroke({ color: 0x2a0707, width: 4.2, cap: 'round' })
        .moveTo(0, 7.5).lineTo(0, -9).stroke({ color: 0xff3b30, width: 2.6, cap: 'round' })
        .moveTo(0, 6).lineTo(0, -8.5).stroke({ color: 0xffc1ba, width: 0.9, cap: 'round' })
        .rect(-4.2, 2.5, 8.4, 2.2).fill(0x8b1414).stroke({ color: 0x2a0707, width: 0.9 })
        .circle(0, 8, 1.7).fill(0xff3b30).stroke({ color: 0x2a0707, width: 0.8 });
      g.rotation = dir * 0.62;
      group.addChild(g);
    }
    group.visible = false;
    return group;
  }

  private drawRedShield(): Container {
    const group = new Container();
    const g = new Graphics()
      .moveTo(-7, -7.5)
      .lineTo(7, -7.5)
      .lineTo(7, -0.5)
      .quadraticCurveTo(7, 6, 0, 9.5)
      .quadraticCurveTo(-7, 6, -7, -0.5)
      .closePath()
      .fill(0xe02828)
      .stroke({ color: 0x2a0707, width: 2.2 })
      .moveTo(-6, -6.5)
      .lineTo(6, -6.5)
      .lineTo(6, -0.5)
      .quadraticCurveTo(6, 5, 0, 8.2)
      .quadraticCurveTo(-6, 5, -6, -0.5)
      .closePath()
      .stroke({ color: 0xffb3ad, width: 1.2 })
      .moveTo(0, -4.5)
      .lineTo(0, 5.5)
      .moveTo(-3.5, -1)
      .lineTo(3.5, -1)
      .stroke({ color: 0x7c1010, width: 1.4 });
    group.addChild(g);
    group.visible = false;
    return group;
  }

  animate(now: number, reduced: boolean) {
    if (this.root.destroyed) return;
    if (reduced) {
      this.sparks.clear();
      this.projectiles.clear();
      this.dustPuffs.forEach(p => { if (!p.destroyed) p.visible = false; });
      return;
    }
    const swing = Math.sin(now / 145) * .22;
    this.left.rotation = -.62 + swing;
    this.right.rotation = .62 - swing;

    // Swirling battlefield dust clouds kicking up beneath the melee
    this.dustPuffs.forEach((puff, i) => {
      if (puff.destroyed) return;
      const phase = (now / 1700 + i / this.dustPuffs.length) % 1;
      const angle = i * 1.15 + phase * 1.6;
      const rad = 14 + phase * Math.min(48, this.volleySpan * 0.55);
      puff.visible = true;
      puff.position.set(Math.cos(angle) * rad, 24 + Math.sin(angle) * rad * 0.34 - phase * 12);
      const sc = 0.55 + phase * 0.85;
      puff.scale.set(sc * 1.3, sc * 0.72);
      puff.alpha = Math.sin(phase * Math.PI) * 0.36;
    });

    // Crossed-steel impact sparks & golden shockwave ring
    this.sparks.clear();
    const flash = Math.abs(Math.sin(now / 145));
    if (flash > .70) {
      const intensity = (flash - .70) / .30;
      this.sparks.circle(0, -4, 4 + (1 - intensity) * 12)
        .stroke({ color: 0xffe896, width: 1.8, alpha: intensity * 0.65 });
      for (let i = 0; i < 6; i++) {
        const a = (i / 6) * Math.PI * 2 + now / 170;
        const r0 = 3 + (1 - intensity) * 2;
        const r1 = 12 + intensity * 8;
        this.sparks.moveTo(Math.cos(a) * r0, Math.sin(a) * r0 - 4)
          .lineTo(Math.cos(a) * r1, Math.sin(a) * r1 - 4)
          .stroke({ color: i % 2 === 0 ? 0xfff6c8 : 0xffbe55, width: 2.0, alpha: intensity * 0.95, cap: 'round' });
      }
    }

    // 2.5D Arcing arrow volleys WITH ground shadows gliding underneath (creates unmistakable height perception!)
    this.projectiles.clear();
    const halfSpan = this.volleySpan;
    const arrowCount = 8;
    for (let i = 0; i < arrowCount; i++) {
      const dir = i % 2 === 0 ? 1 : -1;
      const cycle = ((now / 940) + i * 0.137) % 1;
      const sx = -dir * halfSpan;
      const ex = dir * halfSpan;
      const baseY = 20 + ((i % 3) - 1) * 10;
      const arcH = 42 + (i % 3) * 13;

      const evalPt = (t: number) => ({
        x: sx + (ex - sx) * t,
        y: baseY - 4 * arcH * t * (1 - t),
      });
      const head = evalPt(cycle);
      const tail = evalPt(Math.max(0, cycle - 0.13));
      const trailAlpha = Math.sin(cycle * Math.PI) * 0.82;
      if (trailAlpha > 0.05) {
        // Ground shadow directly beneath the airborne arrow
        this.projectiles.ellipse(head.x, baseY + 6, 4.5, 1.8).fill({ color: 0x161b12, alpha: trailAlpha * 0.28 });
        // Sunlit arrow arc & steel tip
        this.projectiles.moveTo(tail.x, tail.y).lineTo(head.x, head.y)
          .stroke({ color: 0xfff3c4, width: 1.75, alpha: trailAlpha, cap: 'round' });
        this.projectiles.circle(head.x, head.y, 1.6).fill({ color: 0xffffff, alpha: trailAlpha });
      }
      if (cycle > 0.89) {
        const pop = (1 - cycle) / 0.11;
        this.projectiles.circle(ex, baseY, 2.5 + (1 - pop) * 7)
          .stroke({ color: 0xffe29c, width: 1.3, alpha: pop * 0.65 });
      }
    }

    if (this.isSiege) {
      for (let b = 0; b < 2; b++) {
        const cycle = ((now / 1600) + b * 0.5) % 1;
        const sx = -halfSpan * 1.05;
        const ex = halfSpan * 0.92;
        const baseY = 18 + b * 8;
        const arcH = 66 + b * 16;
        const x = sx + (ex - sx) * cycle;
        const y = baseY - 4 * arcH * cycle * (1 - cycle);
        const tPrev = Math.max(0, cycle - 0.11);
        const tx = sx + (ex - sx) * tPrev;
        const ty = baseY - 4 * arcH * tPrev * (1 - tPrev);
        const a = Math.sin(cycle * Math.PI);
        if (a > 0.04) {
          // Moving ground shadow below the airborne flaming boulder
          this.projectiles.ellipse(x, baseY + 8, 8.5, 3.6).fill({ color: 0x151811, alpha: a * 0.34 });
          this.projectiles.moveTo(tx, ty).lineTo(x, y)
            .stroke({ color: 0xff8b2b, width: 3.8, alpha: a * 0.65, cap: 'round' });
          this.projectiles.circle(x, y, 4.4).fill({ color: 0xff6e14, alpha: a * 0.94 });
          this.projectiles.circle(x, y, 2.3).fill({ color: 0xfff2a8, alpha: a });
        }
        if (cycle > 0.87) {
          const burst = (1 - cycle) / 0.13;
          this.projectiles.circle(ex, baseY, 6 + (1 - burst) * 18)
            .fill({ color: 0xff8c2e, alpha: burst * 0.42 })
            .stroke({ color: 0xffe494, width: 2.1, alpha: burst * 0.8 });
        }
      }
    }
  }

  destroy() { if (!this.root.destroyed) this.root.destroy({ children: true, context: true, style: true }); }
}
