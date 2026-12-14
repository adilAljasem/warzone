import { Graphics, Sprite, Texture } from 'pixi.js';

const cachedTextures = new Map<string, Texture>();

function getOrCreate(key: string, build: () => HTMLCanvasElement): Texture {
  const existing = cachedTextures.get(key);
  if (existing && !existing.destroyed) return existing;
  const tex = Texture.from(build());
  cachedTextures.set(key, tex);
  return tex;
}

/** Soft, warm-dark elliptical contact shadow used beneath buildings, oases, trees, and soldiers. */
export function softShadowTexture(): Texture {
  return getOrCreate('soft-shadow', () => {
    const c = document.createElement('canvas');
    c.width = 128;
    c.height = 64;
    const ctx = c.getContext('2d')!;
    ctx.save();
    ctx.scale(1, 0.5);
    const grad = ctx.createRadialGradient(64, 64, 6, 64, 64, 60);
    grad.addColorStop(0, 'rgba(20, 22, 16, 0.52)');
    grad.addColorStop(0.48, 'rgba(22, 24, 17, 0.28)');
    grad.addColorStop(0.8, 'rgba(22, 24, 17, 0.08)');
    grad.addColorStop(1, 'rgba(22, 24, 17, 0)');
    ctx.fillStyle = grad;
    ctx.fillRect(0, 0, 128, 128);
    ctx.restore();
    return c;
  });
}

/** Soft feathered ground pad texture to blend settlements and oases naturally into the map terrain. */
export function groundBlendTexture(kind: 'oasis' | 'Romans' | 'Germans' | 'Greeks' | 'Mongols' | 'Persians'): Texture {
  return getOrCreate(`ground-blend-${kind}`, () => {
    const c = document.createElement('canvas');
    c.width = 256;
    c.height = 128;
    const ctx = c.getContext('2d')!;

    const palettes: Record<typeof kind, [string, string, string]> = {
      oasis: ['rgba(94, 132, 68, 0.56)', 'rgba(126, 146, 82, 0.26)', 'rgba(126, 146, 82, 0)'],
      Romans: ['rgba(176, 159, 124, 0.56)', 'rgba(154, 138, 102, 0.28)', 'rgba(154, 138, 102, 0)'],
      Germans: ['rgba(116, 104, 72, 0.55)', 'rgba(92, 106, 66, 0.26)', 'rgba(92, 106, 66, 0)'],
      Greeks: ['rgba(196, 188, 162, 0.54)', 'rgba(164, 162, 132, 0.25)', 'rgba(164, 162, 132, 0)'],
      Mongols: ['rgba(148, 132, 92, 0.50)', 'rgba(130, 138, 88, 0.24)', 'rgba(130, 138, 88, 0)'],
      Persians: ['rgba(202, 174, 118, 0.56)', 'rgba(182, 152, 98, 0.26)', 'rgba(182, 152, 98, 0)'],
    };
    const [inner, mid, outer] = palettes[kind];

    ctx.save();
    ctx.scale(1, 0.5);
    const grad = ctx.createRadialGradient(128, 128, 22, 128, 128, 122);
    grad.addColorStop(0, inner);
    grad.addColorStop(0.55, mid);
    grad.addColorStop(1, outer);
    ctx.fillStyle = grad;
    ctx.fillRect(0, 0, 256, 256);

    // Subtle painterly speckles / stone flecks inside the center so the ground feels tactile.
    let seed = kind.split('').reduce((a, ch) => a + ch.charCodeAt(0) * 17, 91);
    const rand = () => {
      seed = (seed * 1664525 + 1013904223) >>> 0;
      return seed / 4294967296;
    };
    for (let i = 0; i < 42; i++) {
      const angle = rand() * Math.PI * 2;
      const dist = Math.sqrt(rand()) * 78;
      const px = 128 + Math.cos(angle) * dist;
      const py = 128 + Math.sin(angle) * dist;
      const r = 2 + rand() * 5;
      ctx.fillStyle = rand() > 0.5 ? 'rgba(255, 245, 214, 0.14)' : 'rgba(52, 42, 26, 0.12)';
      ctx.beginPath();
      ctx.arc(px, py, r, 0, Math.PI * 2);
      ctx.fill();
    }
    ctx.restore();
    return c;
  });
}

/** Soft billowing dust puff texture for marching armies, caravans, and combat impacts. */
export function dustPuffTexture(): Texture {
  return getOrCreate('dust-puff', () => {
    const c = document.createElement('canvas');
    c.width = 64;
    c.height = 64;
    const ctx = c.getContext('2d')!;
    const grad = ctx.createRadialGradient(32, 32, 4, 32, 32, 30);
    grad.addColorStop(0, 'rgba(255, 250, 235, 0.82)');
    grad.addColorStop(0.5, 'rgba(242, 228, 196, 0.45)');
    grad.addColorStop(1, 'rgba(242, 228, 196, 0)');
    ctx.fillStyle = grad;
    ctx.fillRect(0, 0, 64, 64);
    return c;
  });
}

/** Soft warm radial glow for sunlight, hearth/smithy warmth, and fiery siege impacts. */
export function warmGlowTexture(): Texture {
  return getOrCreate('warm-glow', () => {
    const c = document.createElement('canvas');
    c.width = 128;
    c.height = 128;
    const ctx = c.getContext('2d')!;
    const grad = ctx.createRadialGradient(64, 64, 4, 64, 64, 62);
    grad.addColorStop(0, 'rgba(255, 236, 178, 0.85)');
    grad.addColorStop(0.45, 'rgba(255, 196, 108, 0.35)');
    grad.addColorStop(1, 'rgba(255, 178, 86, 0)');
    ctx.fillStyle = grad;
    ctx.fillRect(0, 0, 128, 128);
    return c;
  });
}

/** Organic drifting cloud-shadow texture rendered softly over the world terrain. */
export function cloudShadowTexture(): Texture {
  return getOrCreate('cloud-shadow', () => {
    const c = document.createElement('canvas');
    c.width = 320;
    c.height = 180;
    const ctx = c.getContext('2d')!;
    const puffs: [number, number, number, number][] = [
      [110, 96, 78, 44],
      [165, 76, 86, 50],
      [216, 98, 74, 42],
      [152, 112, 92, 44],
      [82, 108, 56, 32],
    ];
    for (const [x, y, rx, ry] of puffs) {
      ctx.save();
      ctx.translate(x, y);
      ctx.scale(1, ry / rx);
      const grad = ctx.createRadialGradient(0, 0, rx * 0.12, 0, 0, rx);
      grad.addColorStop(0, 'rgba(18, 34, 28, 0.42)');
      grad.addColorStop(0.55, 'rgba(18, 34, 28, 0.18)');
      grad.addColorStop(1, 'rgba(18, 34, 28, 0)');
      ctx.fillStyle = grad;
      ctx.beginPath();
      ctx.arc(0, 0, rx, 0, Math.PI * 2);
      ctx.fill();
      ctx.restore();
    }
    return c;
  });
}

/**
 * Tileable fine organic painterly detail texture overlaid subtly onto the upscaled biome canvas
 * so zoomed-in ground stays crisp and tactile rather than blurry.
 */
export function terrainDetailTexture(): Texture {
  return getOrCreate('terrain-detail-tile', () => {
    const size = 256;
    const c = document.createElement('canvas');
    c.width = size;
    c.height = size;
    const ctx = c.getContext('2d')!;

    let seed = 7331;
    const rand = () => {
      seed = (seed * 1664525 + 1013904223) >>> 0;
      return seed / 4294967296;
    };

    const stampWrap = (draw: (ox: number, oy: number) => void) => {
      for (const ox of [-size, 0, size]) {
        for (const oy of [-size, 0, size]) draw(ox, oy);
      }
    };

    // Soft painterly brushstrokes for micro variation
    for (let i = 0; i < 160; i++) {
      const x = rand() * size;
      const y = rand() * size;
      const rx = 5 + rand() * 14;
      const ry = 2 + rand() * 5;
      const light = rand() > 0.48;
      ctx.fillStyle = light ? 'rgba(255, 248, 218, 0.085)' : 'rgba(34, 44, 28, 0.075)';
      stampWrap((ox, oy) => {
        ctx.beginPath();
        ctx.ellipse(x + ox, y + oy, rx, ry, (rand() - 0.5) * 0.4, 0, Math.PI * 2);
        ctx.fill();
      });
    }

    // Fine pebble & grass-tuft flecks
    for (let i = 0; i < 240; i++) {
      const x = rand() * size;
      const y = rand() * size;
      const r = 0.8 + rand() * 1.6;
      ctx.fillStyle = rand() > 0.5 ? 'rgba(252, 244, 210, 0.11)' : 'rgba(28, 38, 24, 0.11)';
      ctx.fillRect(x, y, r * 1.4, r);
    }

    return c;
  });
}

/** Creates a grounded soft shadow sprite positioned directly beneath a visual object. */
export function makeContactShadow(width: number, height = width * 0.46, alpha = 0.55): Sprite {
  const s = new Sprite(softShadowTexture());
  s.anchor.set(0.5);
  s.width = width;
  s.height = height;
  s.alpha = alpha;
  return s;
}

/** Creates a screen-space atmospheric lighting overlay (subtle warm top-left sun wash + soft edge vignette). */
export function buildAtmosphereOverlay(width: number, height: number): Sprite {
  const c = document.createElement('canvas');
  c.width = Math.max(2, Math.min(1024, Math.round(width / 2)));
  c.height = Math.max(2, Math.min(1024, Math.round(height / 2)));
  const ctx = c.getContext('2d')!;
  const w = c.width;
  const h = c.height;

  // Gentle warm sunlight wash from upper-left
  const sun = ctx.createRadialGradient(w * 0.14, h * 0.08, 10, w * 0.14, h * 0.08, Math.max(w, h) * 0.78);
  sun.addColorStop(0, 'rgba(255, 240, 186, 0.13)');
  sun.addColorStop(0.45, 'rgba(255, 232, 168, 0.04)');
  sun.addColorStop(1, 'rgba(255, 232, 168, 0)');
  ctx.fillStyle = sun;
  ctx.fillRect(0, 0, w, h);

  // Delicate dark-forest edge vignette that frames the map into the HUD
  const vig = ctx.createRadialGradient(w * 0.5, h * 0.5, Math.min(w, h) * 0.36, w * 0.5, h * 0.5, Math.hypot(w, h) * 0.56);
  vig.addColorStop(0, 'rgba(12, 24, 18, 0)');
  vig.addColorStop(0.72, 'rgba(12, 24, 18, 0.04)');
  vig.addColorStop(1, 'rgba(10, 22, 16, 0.24)');
  ctx.fillStyle = vig;
  ctx.fillRect(0, 0, w, h);

  const sprite = new Sprite(Texture.from(c));
  sprite.width = width;
  sprite.height = height;
  sprite.eventMode = 'none';
  return sprite;
}

/** Biome-specific marching dust tint. */
export function biomeDustColor(kind: string | undefined): number {
  if (kind === 'Desert') return 0xe5c786;
  if (kind === 'Highlands') return 0xb8b8aa;
  if (kind === 'Woodland') return 0x9aa47d;
  return 0xd6c38d;
}

/** Biome-specific tint for oasis ground-blending pads so desert/highland oases blend seamlessly. */
export function oasisBiomeTint(kind: string | undefined): number {
  if (kind === 'Desert') return 0xd8c98e;
  if (kind === 'Highlands') return 0xa8b09a;
  if (kind === 'Woodland') return 0x8fb382;
  return 0xb8cf92;
}

/** Soft 2.5D shaded rolling-hill relief texture (sunlit top-left, shaded bottom-right, feathered edges). */
export function hillMoundTexture(): Texture {
  return getOrCreate('hill-mound', () => {
    const c = document.createElement('canvas');
    c.width = 256;
    c.height = 140;
    const ctx = c.getContext('2d')!;

    // Cast shadow on bottom-right slope
    ctx.save();
    ctx.translate(144, 84);
    ctx.scale(1, 0.48);
    const sh = ctx.createRadialGradient(0, 0, 12, 0, 0, 102);
    sh.addColorStop(0, 'rgba(26, 32, 20, 0.30)');
    sh.addColorStop(0.58, 'rgba(26, 32, 20, 0.12)');
    sh.addColorStop(1, 'rgba(26, 32, 20, 0)');
    ctx.fillStyle = sh;
    ctx.beginPath();
    ctx.arc(0, 0, 102, 0, Math.PI * 2);
    ctx.fill();
    ctx.restore();

    // Sunlit warm crest on top-left slope
    ctx.save();
    ctx.translate(108, 60);
    ctx.scale(1, 0.52);
    const hi = ctx.createRadialGradient(0, 0, 8, 0, 0, 96);
    hi.addColorStop(0, 'rgba(255, 248, 212, 0.30)');
    hi.addColorStop(0.55, 'rgba(255, 242, 196, 0.11)');
    hi.addColorStop(1, 'rgba(255, 242, 196, 0)');
    ctx.fillStyle = hi;
    ctx.beginPath();
    ctx.arc(0, 0, 96, 0, Math.PI * 2);
    ctx.fill();
    ctx.restore();

    return c;
  });
}

export type ScrubBiome = 'Grassland' | 'Woodland' | 'Highlands' | 'Desert';

/**
 * Hand-painted stylized low grass, meadow fern, heather, and desert-scrub clumps
 * that fill open interior spaces naturally at any zoom level without miniature-tree scale mismatch.
 */
export function grassClumpTexture(biome: ScrubBiome, variant: 0 | 1): Texture {
  return getOrCreate(`grass-clump-${biome}-${variant}`, () => {
    const c = document.createElement('canvas');
    c.width = 128;
    c.height = 96;
    const ctx = c.getContext('2d')!;

    let seed = biome.charCodeAt(0) * 131 + variant * 977 + 19;
    const rand = () => {
      seed = (seed * 1664525 + 1013904223) >>> 0;
      return seed / 4294967296;
    };

    const palettes: Record<ScrubBiome, { shadow: string; dark: string; mid: string; light: string; tip: string; flower?: string }> = {
      Grassland: {
        shadow: 'rgba(38, 56, 26, 0.24)',
        dark: '#4a6e34',
        mid: '#689242',
        light: '#8eb554',
        tip: '#bad470',
        flower: variant === 0 ? '#fff2b2' : '#f7d16e',
      },
      Woodland: {
        shadow: 'rgba(24, 42, 22, 0.28)',
        dark: '#32522d',
        mid: '#476f3b',
        light: '#648f4c',
        tip: '#86ad62',
        flower: variant === 1 ? '#e9f2c4' : undefined,
      },
      Highlands: {
        shadow: 'rgba(38, 44, 34, 0.24)',
        dark: '#526046',
        mid: '#6d7c5b',
        light: '#8b9972',
        tip: '#acb58b',
      },
      Desert: {
        shadow: 'rgba(96, 72, 36, 0.22)',
        dark: '#8d7a44',
        mid: '#a89352',
        light: '#c2ad65',
        tip: '#dcc882',
      },
    };
    const pal = palettes[biome];

    // Soft grounded base shadow beneath the grass cluster
    ctx.save();
    ctx.translate(64, 72);
    ctx.scale(1, 0.42);
    const sh = ctx.createRadialGradient(0, 0, 8, 0, 0, 52);
    sh.addColorStop(0, pal.shadow);
    sh.addColorStop(1, 'rgba(0,0,0,0)');
    ctx.fillStyle = sh;
    ctx.beginPath();
    ctx.arc(0, 0, 52, 0, Math.PI * 2);
    ctx.fill();
    ctx.restore();

    // Draw clustered tufts (3-4 overlapping organic grass/bush sub-clumps)
    const tufts = variant === 0
      ? [{ x: 42, y: 66, s: 0.85 }, { x: 82, y: 68, s: 0.8 }, { x: 62, y: 74, s: 1.05 }]
      : [{ x: 36, y: 70, s: 0.78 }, { x: 64, y: 64, s: 0.96 }, { x: 88, y: 72, s: 0.84 }, { x: 56, y: 76, s: 0.86 }];

    for (const tuft of tufts) {
      // Soft leafy bush cushion behind blades for volume
      for (let b = 0; b < 5; b++) {
        const bx = tuft.x + (rand() - 0.5) * 26 * tuft.s;
        const by = tuft.y - (4 + rand() * 11) * tuft.s;
        const br = (7 + rand() * 6) * tuft.s;
        ctx.fillStyle = b < 2 ? pal.dark : b < 4 ? pal.mid : pal.light;
        ctx.beginPath();
        ctx.ellipse(bx, by, br * 1.15, br * 0.75, (rand() - 0.5) * 0.4, 0, Math.PI * 2);
        ctx.fill();
      }

      // Painterly curved grass blades fanning upward
      const bladeCount = biome === 'Desert' ? 9 : 13;
      for (let i = 0; i < bladeCount; i++) {
        const t = i / (bladeCount - 1) - 0.5;
        const bx = tuft.x + t * 28 * tuft.s + (rand() - 0.5) * 4;
        const by = tuft.y + (rand() - 0.5) * 6;
        const lean = t * 22 * tuft.s + (rand() - 0.5) * 8;
        const h = (16 + rand() * 18) * tuft.s * (1 - Math.abs(t) * 0.45);
        ctx.strokeStyle = i % 3 === 0 ? pal.dark : i % 3 === 1 ? pal.mid : pal.light;
        ctx.lineWidth = (2.1 + rand() * 1.4) * tuft.s;
        ctx.lineCap = 'round';
        ctx.beginPath();
        ctx.moveTo(bx, by);
        ctx.quadraticCurveTo(bx + lean * 0.45, by - h * 0.65, bx + lean, by - h);
        ctx.stroke();

        // Sunlit blade tip highlight
        if (i % 2 === 0) {
          ctx.strokeStyle = pal.tip;
          ctx.lineWidth = 1.2 * tuft.s;
          ctx.beginPath();
          ctx.moveTo(bx + lean * 0.55, by - h * 0.6);
          ctx.lineTo(bx + lean, by - h);
          ctx.stroke();
        }
      }

      // Delicate meadow wildflowers on grassland/woodland clumps
      if (pal.flower) {
        for (let f = 0; f < 3; f++) {
          const fx = tuft.x + (rand() - 0.5) * 28 * tuft.s;
          const fy = tuft.y - (8 + rand() * 14) * tuft.s;
          ctx.fillStyle = pal.flower;
          ctx.beginPath();
          ctx.arc(fx, fy, 1.9 * tuft.s, 0, Math.PI * 2);
          ctx.fill();
        }
      }
    }

    return c;
  });
}

/** Draws a tiny V-shaped soaring bird silhouette on a Graphics object. */
export function drawBird(g: Graphics, x: number, y: number, flap: number, scale = 1, alpha = 0.55) {
  const wingY = Math.sin(flap) * 3.2 * scale;
  g.moveTo(x - 6 * scale, y + wingY)
    .quadraticCurveTo(x - 2.5 * scale, y - 2.2 * scale, x, y)
    .quadraticCurveTo(x + 2.5 * scale, y - 2.2 * scale, x + 6 * scale, y + wingY)
    .stroke({ color: 0x263529, width: 1.4 * scale, alpha, cap: 'round' });
}
