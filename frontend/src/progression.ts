import type { Point } from './map';
import { unitArtwork } from './unit-art';

interface ProgressTarget { id:string; name:string; kind:string; level:number; unlocked:boolean; trainingBuilding?:string; unitId?:string; trainedCount:number }
interface ProgressState {
    id:string; you:string;
    economy:{villageId:string;targets:ProgressTarget[]}|null;
    world:{
        warfare?:{settlements:{id:string;position:Point}[]}}|null;
}

// Anchor outside the scrolling strip so the rising artwork isn't clipped.
function buildingEffect(building: string, unitId?: string, quantity = 0) {
    const deck = document.getElementById('command-deck');
    const strip = document.getElementById('building-strip');
    if (!deck || !strip || document.hidden || !deck.offsetWidth) return;
    const card = strip.querySelector<HTMLElement>(`[data-building-name="${CSS.escape(building)}"]`);
    if (!card) return;
    if (!unitId) {
        deck.querySelectorAll<HTMLElement>('.upgrade-arrows').forEach(previous => {
            if (previous.dataset.building === building) previous.remove();
        });
    }
    const effect = document.createElement('span');
    effect.className = 'building-effect ' + (unitId ? 'recruits-ready' : 'upgrade-arrows');
    effect.setAttribute('aria-hidden', 'true');
    effect.dataset.noTranslate = '';
    effect.dataset.building = building;
    effect.dir = 'ltr';
    if (unitId) {
        effect.innerHTML = unitArtwork(unitId);
        effect.append('+' + quantity);
    } else {
        effect.innerHTML = '<svg viewBox="0 0 40 42" width="40" height="42"><path d="M3 16 20 2l17 14v9L20 12 3 25Z"/><path d="M3 31 20 17l17 14v9L20 27 3 40Z"/></svg>';
    }
    const follow = () => {
        if (!effect.isConnected) return;
        const bounds = deck.getBoundingClientRect(), scale = bounds.width / deck.offsetWidth;
        const rect = card.getBoundingClientRect(), clip = strip.getBoundingClientRect();
        const x = rect.left + rect.width / 2;
        if (!rect.width || !scale || x < clip.left || x > clip.right || document.hidden) {
            effect.remove();
            return;
        }
        effect.style.left = (x - bounds.left) / scale + 'px';
        effect.style.top = (rect.top - bounds.top) / scale + 'px';
        requestAnimationFrame(follow);
    };
    deck.append(effect);
    effect.onanimationend = () => effect.remove();
    window.setTimeout(() => effect.remove(), 2000);
    follow();
}

export class ProgressFeedback {
    constructor(private celebrate:(position:Point,message:string)=>void) {}
    update(previous:ProgressState|null,next:ProgressState|null){
        if(previous?.id!==next?.id || previous?.economy?.villageId!==next?.economy?.villageId)
            document.querySelectorAll('.building-effect').forEach(node=>node.remove());
        if (!next || previous?.id !== next.id) return;
        if(!previous?.world||!next.world)return;
        const before=previous.economy,after=next.economy;
        const home=next.world.warfare?.settlements.find(c=>c.id===after?.villageId);
        if(before&&after&&before.villageId===after.villageId){
            const prior = new Map(before.targets.map(target => [target.id, target]));
            for(const target of after.targets){
                const old=prior.get(target.id);
                if (!old) continue;
                if (target.kind === 'Training' && target.trainingBuilding && target.unitId) {
                    const ready = target.trainedCount - old.trainedCount;
                    if (ready > 0) buildingEffect(target.trainingBuilding, target.unitId, ready);
                }
                if(target.kind!=='Building'||old.level>=target.level)continue;
                buildingEffect(target.name);
                document.querySelector(`[data-action="building"][data-id="${target.id}"]`)?.closest('.building-card')?.classList.add('level-up');
                if(home)this.celebrate(home.position,`Level ${target.level}`);
            }
        }
    }
}
