import type { Point } from './map';

export interface March {
    start: Point;
    end: Point;
    at: number;
    duration: number;
    correction?: Point & { since: number };
}

// Keep the render clock steady when consecutive server ticks arrive unevenly.
export function motionTimestamp(previous: number, now: number, lastTick: number,
    tick: number | undefined, rate: number, reconnect: boolean) {
    if (reconnect || lastTick < 0 || tick === undefined || tick < lastTick || rate <= 0) return now;
    if (tick === lastTick) return previous;
    const expected = previous + (tick - lastTick) * 1000 / rate;
    const error = now - expected;
    return Math.abs(error) > 500 ? now : expected + error * 0.05;
}

function projected({ start, end, at, duration }: March, now: number): Point {
    if (!duration) return start;
    // Early packets still describe the same continuous route. Sample slightly
    // before their timestamp instead of freezing until the local clock catches up.
    // Allow one missed half-second broadcast, then wait for authoritative data.
    const elapsed = Math.min(1050, Math.max(-250, now - at));
    if (elapsed >= duration) return end;
    const t = elapsed / duration;
    return { x: start.x + (end.x - start.x) * t, y: start.y + (end.y - start.y) * t };
}

// Only ease the discrepancy between snapshots. Easing the entire march every
// frame makes the apparent speed depend on frame timing.
export function reconcileMarch(previous: March, next: March, now: number) {
    const current = marchPosition(previous, now);
    const target = projected(next, now);
    const x = current.x - target.x, y = current.y - target.y;
    const distance = Math.hypot(x, y);
    if (distance > 0.001 && distance < 180) next.correction = { x, y, since: now };
}

export function marchPosition(march: March, now: number): Point {
    const point = projected(march, now);
    const offset = march.correction;
    if (!offset) return point;
    const weight = Math.exp(-(now - offset.since) / 175);
    return { x: point.x + offset.x * weight, y: point.y + offset.y * weight };
}
