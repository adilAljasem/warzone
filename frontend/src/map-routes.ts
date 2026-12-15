import type { ArmyView, ConvoyView, Point, WorldView } from './map';

const attacks = new Set(['Approaching', 'Attacking', 'Occupying', 'Blockading', 'Intercepting', 'Burning', 'Capturing']);
type Route = { destination: Point; color: number; width?: number };

export function visibleRoute(entity: ArmyView | ConvoyView, world: WorldView, viewer: string, allies: ReadonlySet<string>): Route | null {
    const own = entity.ownerId === viewer;
    const destination = entity.destination;
    if (!('soldiers' in entity)) return own ? { destination, color: 0xfff3b2 } : null;
    if (entity.order === 'Reinforcing') {
        return own || entity.supportedOwnerId === viewer ? { destination, color: 0x4ade80 } : null;
    }
    if (own) return { destination, color: attacks.has(entity.order) ? 0x60a5fa : 0xf8fafc };

    // Alliance membership shares incoming threats, never the ally's outgoing orders.
    if (allies.has(entity.ownerId) || !attacks.has(entity.order)) return null;
    const protectedOwner = (id?: string | null) => !!id && (id === viewer || allies.has(id));
    const target = entity.targetId;
    const site = world.warfare?.settlements.find(c => c.id === target && protectedOwner(c.ownerId))
        ?? world.oases.find(o => o.id === target && protectedOwner(o.ownerId));
    const incoming = site || world.threats?.some(t => t.armyId === entity.id)
        || (entity.order === 'Capturing' && protectedOwner(world.warfare?.castle.controllerId))
        || world.armies.some(a => a.id === target && protectedOwner(a.ownerId))
        || world.convoys.some(c => c.id === target && protectedOwner(c.ownerId));
    return incoming ? { destination: site?.position ?? destination, color: 0xe83b2e, width: 2.8 } : null;
}
