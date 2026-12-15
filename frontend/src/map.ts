import { drawFocus, drawUpgrade, MarchRoutes } from './map-effects';
import { armyFigureCount, armyFigures, armyFigureLayout, armyFlagCount, armyFlagSlots, combineBattleSide, isDemolishing, isSmoking, type CombinedArmyMember } from './army-visual';
import { BattleClash } from './battle-clash';
import { combatAudibility, type CombatSound } from './audio-events';
import { VillageFire, VillageSmoke } from './village-fire';
import {ArmyLayout} from './army-layout';
import { drawCamp } from './camp-art';
import { biomeAt, drawLandscape, previewRegions, type BiomeRegion, type Landscape } from "./landscape";
import { settlementArt, settlementStage } from "./settlements";
import { t, currentLanguage } from "./locale";
import type { Muster, Report, Cargo } from "./intelligence";
import type { MarketOffer } from "./market";
import { Application, ColorMatrixFilter, Container, Graphics, Sprite, Text } from "pixi.js";
import { loadUnitArt, unitSprite } from './unit-art';
import { loadArt, oasisSprite } from "./art";
import { biomeDustColor, buildAtmosphereOverlay, dustPuffTexture, groundBlendTexture, makeContactShadow, oasisBiomeTint, warmGlowTexture } from './visual-fx';

export interface Point { x: number; y: number }
export interface MapPlayer { tribe?: string; id: string; name: string; villageId: string | null; position: Point | null; level: number | null; ruined?: boolean; flagColor?: string; isBot?: boolean; team?: number; spawnSlot?: number | null; effectiveSpawnSlot?: number | null; relocateTarget?: Point | null; aiStance?: string | null }
export interface ArmyView { id: string; ownerId: string; homeVillageId: string; position: Point; destination: Point; order: string; soldiers: number; wagons: number; speed: number; wheat: number | null; capacity: number; autoSupply: boolean; supplyWagons: number; escorts: number; supplyStatus: string | null; targetId: string | null; actionSeconds: number }
export interface ConvoyView { id: string; ownerId: string; targetArmyId: string | null; position: Point; destination: Point; returning: boolean; wagons: number; escorts: number; wheat: number | null; speed: number; cargo: Cargo | null; recipientId: string | null }
export interface OasisView { id: string; name: string; position: Point; resource: string; ownerId: string | null; villageId: string | null; defenders: number; stock: Cargo | null; capacity: number; productionPerMinute: Cargo; autoTransport: boolean | null; transportStatus: string | null; convoyId: string | null; wallLevel: number; wallHealth: number; wallMaximum: number; wallUpgradeCost: Cargo | null; underAttack: boolean; blockaded:boolean; siegeReportId:string|null; wheatUpkeepPerMinute:number|null; garrison?: Record<string, number> | null; level: number; levelUpgradeCost: Cargo | null; burnedRemainingSeconds: number; burningProgress: number }
export interface ArmyView { supplyVillageId: string; formation: Record<string, number> | null; mapFigures?:Record<string,number>|null; loot: Cargo | null }
export interface ArmyView { afterAttack: string; tribe: string; defendingSiteId: string | null; supportedOwnerId: string | null; campRadius: number | null; scoutedUntil?: number | null; objective?: string | null; wounded?: number; dead?: number; fled?: number; aiMission?: string | null }
export interface ConvoyView { kind: "Supply" | "Trade" | "Oasis" | "Shipment"; inBattle: boolean }
export interface SettlementView { id: string; ownerId: string; tribe: string; position: Point; level: number; ruined: boolean; besieged: boolean; relocateIn: number; biome: string; smokeSeconds?: number; relocateTarget?: Point | null }
export interface RankView { playerId: string; score: number; castleSeconds: number; settlements: number; kills: number; dead: number; wounded: number; fled: number; eliminated: boolean }
export interface BattleView { id: string; position: Point; attackerId: string; defenderId: string; attackerOwner: string; defenderOwner: string; defenderKind: string; elapsed: number; round: number; attackerTroops: number; defenderTroops: number; status: string; winner: string | null; attackerArmyIds:string[];defenderArmyIds:string[] }
export interface SiegeView { id: string; armyId: string; villageId: string; attackerOwner: string; defenderOwner: string; position: Point; elapsed: number; wall: number; gate: number; loyalty: number; status: string; armyIds: string[]; objective:string; phase:string; remainingBuildingLevels:number; progress:number }
export interface WarfareView { settlements: SettlementView[]; battles: BattleView[]; sieges: SiegeView[]; rankings: RankView[]; castle: { id: string; position: Point; active: boolean; controllerId: string | null; claimantId: string | null; captureProgress: number; contested: boolean } }
export interface ImportantAlert { id: number; at: number; text: string; kind: string; targetId: string | null }
export interface OasisSiegeView { id:string; armyId:string; oasisId:string; attackerOwner:string; defenderOwner:string; position:Point; elapsed:number; mode:string; wall:number; wallMaximum:number; round:number; armyIds:string[];attackerOwners:string[] }
export interface WorldView { oasisSieges?: OasisSiegeView[]; alerts?: ImportantAlert[]; marketOffers?: MarketOffer[]; regions?: BiomeRegion[];  muster?: Muster; reports?: Report[]; armies: ArmyView[]; convoys: ConvoyView[]; oases: OasisView[]; notices: { id: number; at: number; text: string; kind: string; endsAt: number | null }[]; warfare?: WarfareView; threats?: { armyId: string; ownerId: string; targetId: string; arrivesAt: number }[]; villageGarrisons?: Record<string, Record<string, number>> }
export interface MapSelection { id: string; kind: "village" | "army" | "convoy" | "oasis" | "ground" | "castle" | "battle"; name: string; position: Point; ownerId?: string | null }
const colors = [0xe11d48, 0x2563eb, 0xfacc15, 0x9333ea, 0x06b6d4, 0xf97316, 0xf8fafc, 0x18181b, 0xec4899, 0x10b981, 0x78350f, 0x84cc16, 0x1e3a8a, 0x0f766e, 0xf43f5e, 0xd97706];
const parseColor = (value: string) => /^#[0-9a-f]{6}$/i.test(value) ? Number.parseInt(value.slice(1), 16) : null;
export const project = (point: Point) => ({ x: point.x, y: point.y * .65 });
const label = (text: string, size = 12, color = 0xfff0cc) => new Text({ text: t(text), style: { fontFamily: "Tahoma, sans-serif", fontSize: size, fontWeight: "bold", fill: color, stroke: { color: 0x243f30, width: 3 }, align: "center" } });

// The same framed resource symbols appear on every interactive oasis, never on scenery.
function resourceBadge(resource: string): Container {
  const root = new Container();
  const g = new Graphics().circle(0, 0, 16).fill(0x203e35).circle(0, 0, 16).stroke({ color: 0xf1d596, width: 2 });
  if (resource === 'Wood') {
    g.roundRect(-9, -4, 18, 8, 3).fill(0xb78d56).circle(6, 0, 4).fill(0xe5bf7e).circle(6, 0, 2).stroke({ color: 0x876039, width: 1 });
    g.moveTo(-7, -1).lineTo(1, -1).stroke({ color: 0x775735, width: 1.5 });
  } else if (resource === 'Wheat') {
    g.moveTo(0, 10).lineTo(0, -10).stroke({ color: 0xf0d18a, width: 2 });
    for (const y of [-6, 0, 6]) g.ellipse(-4, y - 2, 4, 2.5).ellipse(4, y - 4, 4, 2.5).fill(0xe5bb60);
  } else if (resource === 'Iron') {
    g.poly([-10, 4, -6, -5, 3, -9, 10, -1, 6, 8, -4, 9]).fill(0x97acb4)
      .poly([-6, -5, 3, -9, 1, 0, -10, 4]).fill(0xd2e0df).moveTo(1, 0).lineTo(6, 8).stroke({ color: 0x546977, width: 2 });
  } else {
    g.roundRect(-10, -2, 13, 10, 2).fill(0x9c9e92).roundRect(-3, -8, 13, 10, 2).fill(0xdbd6bd)
      .moveTo(-1, -5).lineTo(7, -5).stroke({ color: 0xf6ecd0, width: 2 });
  }
  root.addChild(g); return root;
}

interface MovingFigure { sprite: Sprite; x: number; y: number; baseScaleX: number; baseScaleY: number; isHeavy: boolean }
interface MovingNode { root: Container; from: Point; to: Point; dest?: Point; at: number; duration: number; label: Text; kind: "army" | "convoy"; artworkKey?: string; party?: Container; partyY?: number; dust?: Graphics; dustPuffs?: Sprite[]; flags?: Graphics[]; marching?: boolean; battleSide?: -1 | 0 | 1; hitFlashUntil?: number; dustTint?: number; figures?: MovingFigure[]; lastSoldiers?: number; lastEscorts?: number; wasFighting?: boolean; }
interface MovingSettlement { id: string; root: Container; plate: Container; wagons: { sprite: Sprite; baseY: number }[]; dust: Graphics; from: Point; to: Point; dest?: Point; at: number; duration: number; moving: boolean; }
interface LossIndicator { root: Container; caption: Text; at: number; duration: number; startX: number; startY: number; jitterX: number; targetArmyId?: string; }
export class WorldMap {
  private armyLayout=new ArmyLayout();
  private app = new Application();
  private world = new Container();
  private terrain = new Container();
  private landscape: Landscape | null = null;
  private showBoundaries = false;
  private hovered: MapSelection | null = null;
  private oasisMarkers = new Map<string, { ring: Graphics; badge: Container; plate: Container; ownerId: string | null }>();
  private secondaryLabels: Text[] = [];
  private oasisRipples:Graphics[]=[];
  private settlements = new Container();
  private lobbyRings = new Graphics();
  private castleLayer = new Container();
  private nameplates = new Container();
  private paths = new MarchRoutes();
  private flight?: { at: number; x: number; y: number; zoom: number; target: Point; endZoom: number };
  private camps = new Graphics();
  private units = new Container();
  private warfare = new Container();
  private effects: Container[] = [];
  private selection = new Graphics();
  private sky = new Container();
  private atmosphere = new Container();
  private atmosphereSprite: Sprite | null = null;
  private clouds: Container[] = [];
  private flags: Graphics[] = [];
  private ownerColors=new Map<string,number>();
  private clashes=new Map<string,{effect:BattleClash;battle?:BattleView;siege?:SiegeView;pick:MapSelection}>();
  private battleLayer=new Container();
  private lossLayer=new Container();
  private losses: LossIndicator[] = [];
  private burningVillages=new Map<string,VillageFire>();
  private smokingVillages=new Map<string,VillageSmoke>();
  private burningOases=new Map<string,VillageFire>();
  private smokingOases=new Map<string,VillageSmoke>();
  private fireLayer=new Container();
  private smoke: {sprite:Graphics; origin:Point; phase:number}[]=[];
  private celebrations: {root:Container; at:number; ring:Graphics; caption:Text}[]=[];
  private moving = new Map<string, MovingNode>();
  private mergedHostByEntityId = new Map<string, string>();
  private entityStrength = new Map<string, { count: number; wasFighting: boolean }>();
  private movingSettlements = new Map<string, MovingSettlement>();
  private picks: MapSelection[] = [];
  private players: MapPlayer[] = [];
  private viewer = "preview";
  private isLobby = false;
  private lobbyOpenSpots: { slot: number; position: Point }[] = [];
  private alliedOwners = new Set<string>();
  private signature = "";
  private terrainSignature = "";
  private lastRegionsRef: BiomeRegion[] | undefined;
  private lastSnapshotAt = 0;
  private lastFrameAt = 0;
  private lastWorldElapsed = -1;
  private snapshotIntervalMs = 550;
  private scale = 1;
  private skyWidth = 0;
  private skyHeight = 0;
  private viewportCenterY = 650;
  private zoomFactor = 1;
  private pan = { x: 0, y: 0 };
  private static readonly DESTROY_OPTS = { children: true, context: true, style: true } as const;
  private ready = false;
  private reduced = matchMedia("(prefers-reduced-motion: reduce)").matches;
  private selected: MapSelection | null = null;
  private selectedArmyIds = new Set<string>();
  private selectedHomeVillageIds = new Set<string>();
  private tutorialBeacon: { id?: string; position?: Point } | null = null;
  private hoverHandler?: (target: MapSelection | null, client: Point | null) => void;
  private rightClickHandler?: (target: MapSelection, client: Point) => void;
  private cameraMoveHandler?: () => void;
  private pendingFocus: { point: Point; zoom: number } | null = null;
  private last: { world: WorldView | null; players: MapPlayer[]; viewer: string; lobbyCapacity?: number } | null = null;
  private dragging: { x: number; y: number; panX: number; panY: number; moved: boolean; pointerId: number; longPressTimer: number; longPressed: boolean } | null = null;
  private activeTouchPointers = new Map<number, { x: number; y: number; at: number }>();
  private pinch: { startDist: number; startZoom: number; anchorWorld: Point } | null = null;
  private suppressTapUntil = 0;
  constructor(private host: HTMLElement, private onSelect: (selection: MapSelection, modifiers: { ctrl: boolean; shift: boolean; client?: Point }) => void) {}

  async init() {
    await Promise.all([loadArt(), loadUnitArt()]);
    await this.app.init({ resizeTo: this.host, backgroundAlpha: 0, antialias: true, resolution: Math.min(devicePixelRatio, 2), autoDensity: true, preference: "webgl" });
    this.host.appendChild(this.app.canvas);
    this.app.canvas.setAttribute("aria-label", "Interactive world map. Drag to pan, scroll to zoom, click to select. Arrow keys pan; plus and minus zoom.");
    this.app.canvas.tabIndex = 0;
    this.app.stage.addChild(this.sky, this.world, this.atmosphere);
    this.atmosphere.eventMode = 'none';
    this.lossLayer.eventMode = 'none';
    this.world.addChild(this.terrain, this.camps, this.paths, this.lobbyRings, this.selection, this.settlements, this.castleLayer, this.units, this.fireLayer, this.warfare, this.nameplates, this.battleLayer, this.lossLayer);
    this.settlements.sortableChildren = true; this.units.sortableChildren=true;
    this.ready = true;
    const pending = this.last;
    this.update(null, [], "preview");
    this.bind();
    matchMedia("(prefers-reduced-motion: reduce)").addEventListener("change",event=>{this.reduced=event.matches;});
    new ResizeObserver(() => this.fit()).observe(this.host);
    this.app.ticker.add(() => this.animate());
    this.fit();
    if (pending) this.update(pending.world, pending.players, pending.viewer, pending.lobbyCapacity);
    if (this.pendingFocus) {
      const target = this.pendingFocus;
      this.pendingFocus = null;
      this.focus(target.point, target.zoom);
    }
  }
  private applyCamera(keepCenter = false) {
    if (!this.ready) return;
    const width = this.host.clientWidth, height = this.host.clientHeight;
    if (width < 1 || height < 1) return;
    const bottom = Number.parseFloat(getComputedStyle(document.documentElement).getPropertyValue('--command-height')) || 220;
    const topPad = height < 540 ? 48 : 105;
    const available = Math.max(120, height - topPad - bottom - (height < 540 ? 10 : 25));
    this.viewportCenterY = topPad + available / 2;
    const previousScale = this.scale;
    this.scale = Math.min(Math.max(120, width - 60) / 4500, available / 2925) * this.zoomFactor;
    if (keepCenter) {
      this.pan.x *= this.scale / previousScale;
      this.pan.y *= this.scale / previousScale;
    }
    this.pan.x = Math.max(-8500, Math.min(8500, this.pan.x));
    this.pan.y = Math.max(-5800, Math.min(5800, this.pan.y));
    this.world.scale.set(this.scale);
    this.world.position.set((width - 4500 * this.scale) / 2 + this.pan.x, this.viewportCenterY - 1462.5 * this.scale + this.pan.y);
    this.updateDetail();
  }
  private fit() {
    if (!this.ready) return;
    const width = this.host.clientWidth, height = this.host.clientHeight;
    if (width < 1 || height < 1) return;
    const resized = width !== this.skyWidth || height !== this.skyHeight;
    if (resized) {
      this.skyWidth = width;
      this.skyHeight = height;
      this.app.renderer.resize(width, height);
    }
    this.applyCamera(resized);
    if (!resized) return;
    this.sky.removeChildren().forEach(child => child.destroy(WorldMap.DESTROY_OPTS)); this.clouds = [];
    const sky = new Graphics();
    for (let i = 0; i < 30; i++) {
      const t = i / 30; const r = Math.round(157 + t * 68), gg = Math.round(210 + t * 24), b = Math.round(225 - t * 18);
      sky.rect(0, height * t, width, height / 30 + 1).fill((r << 16) | (gg << 8) | b);
    }
    sky.circle(width - 95, 57, 31).fill({ color: 0xffedbb, alpha: .45 }).circle(width - 95, 57, 23).fill(0xfff3c6);
    sky.poly([0, 160, width * .12, 57, width * .26, 163, width * .48, 45, width * .72, 164, width * .9, 69, width, 155, width, height, 0, height]).fill({ color: 0x86b6ad, alpha: .45 });
    this.sky.addChild(sky);
    for (let i = 0; i < 5; i++) {
      const cloud = new Container(); cloud.position.set((i + .2) * width / 5, 25 + (i % 2) * 35);
      cloud.addChild(new Graphics().ellipse(0, 5, 35, 10).circle(-17, 0, 13).circle(3, -5, 18).circle(22, 1, 12).fill({ color: 0xffffff, alpha: .7 }));
      this.sky.addChild(cloud); this.clouds.push(cloud);
    }
    if (this.atmosphereSprite && !this.atmosphereSprite.destroyed) {
      this.atmosphereSprite.destroy({ texture: true, textureSource: true });
    }
    this.atmosphere.removeChildren();
    this.atmosphereSprite = buildAtmosphereOverlay(width, height);
    this.atmosphere.addChild(this.atmosphereSprite);
  }
  refreshLanguage() { this.signature = ""; this.terrainSignature = ""; const view = this.last; if(view)this.update(view.world,view.players,view.viewer,view.lobbyCapacity); }
  zoom(delta: number) {
    this.flight = undefined;
    const prevZoom = this.zoomFactor;
    const nextZoom = Math.max(.55, Math.min(8, prevZoom + delta));
    if (nextZoom === prevZoom) return;
    const ratio = nextZoom / prevZoom;
    this.zoomFactor = nextZoom;
    this.pan.x = Math.max(-8500, Math.min(8500, this.pan.x * ratio));
    this.pan.y = Math.max(-5800, Math.min(5800, this.pan.y * ratio));
    this.applyCamera();
    this.cameraMoveHandler?.();
  }
  home() { this.flight = undefined; this.zoomFactor = 1; this.pan = { x: 0, y: 0 }; this.applyCamera(); this.cameraMoveHandler?.(); }
  focus(point: Point, zoom = 3.2) {
    if (!this.ready) {
      this.pendingFocus = { point, zoom };
      return;
    }
    const at = performance.now();
    this.flight = { at, x: this.pan.x / this.scale, y: this.pan.y / this.scale,
      zoom: this.zoomFactor, target: project(point), endZoom: zoom };
    this.advanceCamera(at);
    this.cameraMoveHandler?.();
  }
  private advanceCamera(now: number) {
    const f = this.flight!;
    const t = this.reduced ? 1 : Math.min(1, (now - f.at) / 440);
    const ease = t * t * (3 - 2 * t);
    const zoom = f.zoom + (f.endZoom - f.zoom) * ease;
    const scale = this.scale * zoom / this.zoomFactor;
    this.pan.x = (f.x + (2250 - f.target.x - f.x) * ease) * scale;
    this.pan.y = (f.y + (1462.5 - f.target.y - f.y) * ease) * scale;
    this.zoomFactor = zoom;
    this.applyCamera();
    if (t === 1) this.flight = undefined;
  }
  select(selection: MapSelection | null) { this.selected = selection; this.updateDetail(); }
  setSelectedArmies(armyIds: string[], villageIds: string[]) {
    this.selectedArmyIds = new Set(armyIds);
    this.selectedHomeVillageIds = new Set(villageIds);
    if (this.selected?.kind === "army" && this.selected.ownerId === this.viewer && !this.selectedArmyIds.has(this.selected.id)) {
      this.selected = null;
    }
    this.updateDetail();
  }
  setTutorialBeacon(target: { id?: string; position?: Point } | null) { this.tutorialBeacon = target; }
  setInteractionHandlers(handlers: { onHover?: (target: MapSelection | null, client: Point | null) => void; onRightClick?: (target: MapSelection, client: Point) => void; onCameraMove?: () => void }) {
    this.hoverHandler = handlers.onHover; this.rightClickHandler = handlers.onRightClick; this.cameraMoveHandler = handlers.onCameraMove;
  }
  setAlliances(alliances: { firstPlayerId: string; secondPlayerId: string }[], viewer: string) {
    this.alliedOwners = new Set(alliances.flatMap(a => a.firstPlayerId === viewer ? [a.secondPlayerId] : a.secondPlayerId === viewer ? [a.firstPlayerId] : []));
  }
  combatSounds():CombatSound[]{
    const view=this.last?.world;if(!this.ready||!view)return [];
    const positions:Point[]=[...this.clashes.values()].filter(c=>!c.effect.root.destroyed&&c.siege?.phase!=='Blockading').map(c=>({x:c.effect.root.x,y:c.effect.root.y}));
    for(const siege of view.warfare?.sieges??[])if(siege.status==='Active'&&siege.phase!=='Blockading'&&siege.position)positions.push(project(siege.position));
    for(const siege of view.oasisSieges??[])if(siege.mode!=='Blockade'&&siege.position)positions.push(project(siege.position));
    const distinct=positions.filter((p,i)=>!positions.slice(0,i).some(q=>Math.hypot(p.x-q.x,p.y-q.y)<75));
    return distinct.flatMap(p=>{
      const screen=this.world.toGlobal(p),sound=combatAudibility(screen.x,screen.y,this.host.clientWidth,this.host.clientHeight);
      return sound?[sound]:[];
    });
  }
  toggleBoundaries() { this.showBoundaries = !this.showBoundaries; this.landscape?.setBoundaries(this.showBoundaries); return this.showBoundaries; }
  private resolveMovingNode(id: string | undefined): MovingNode | undefined {
    if (!id) return undefined;
    return this.moving.get(id) ?? this.moving.get(this.mergedHostByEntityId.get(id) ?? '');
  }
  private isEntityFocused(hostId: string): boolean {
    if (this.selected?.id === hostId || this.hovered?.id === hostId || this.selectedArmyIds.has(hostId)) return true;
    for (const [memberId, mappedHost] of this.mergedHostByEntityId) {
      if (mappedHost !== hostId) continue;
      if (this.selected?.id === memberId || this.hovered?.id === memberId || this.selectedArmyIds.has(memberId)) return true;
    }
    return false;
  }
  private updateDetail() {
    this.landscape?.setDetail(this.scale);
    this.secondaryLabels.forEach(text => { text.visible = this.isLobby || this.scale >= .55; });
    for (const [id, node] of this.moving) {
      if (node.label && !node.label.destroyed) {
        node.label.visible = this.scale >= 0.44 || this.isEntityFocused(id);
      }
    }
    for (const [id, marker] of this.oasisMarkers) {
      const selected = this.selected?.id === id, hovered = this.hovered?.id === id;
      marker.plate.visible = this.scale >= .58 || selected || hovered;
      marker.badge.scale.set(Math.max(1, Math.min(3.5, .65 / this.scale)));
      marker.ring.clear().ellipse(0, 12, 65, 29).fill({ color: 0x274b3c, alpha: selected || hovered ? .2 : .09 })
        .ellipse(0, 12, 65, 29).stroke({ color: selected ? 0xfff4c4 : hovered ? 0xffe5a0 : marker.ownerId === this.viewer ? 0x80d6a6 : marker.ownerId ? 0xe49d85 : 0xe4cc93, width: selected || hovered ? 3 : 1.7, alpha: selected || hovered ? 1 : .7 });
    }
  }
  private colorFor(ownerId: string) {
    const assigned=this.ownerColors.get(ownerId);if(assigned!==undefined)return assigned;
    let hash=0;for(let i=0;i<ownerId.length;i++)hash=(hash*31+ownerId.charCodeAt(i))>>>0;
    return colors[hash%colors.length]!;
  }
  private drawFlagAccent(g: Graphics, color: number, big: boolean) {
    const idx = colors.indexOf(color);
    if (idx < 8) return;
    const pattern = idx - 8;
    const horiz = big ? [0, 8.5, 39, 11, 36, 15, 39, 19.5, 0, 16.5] : [0, 3.3, -18.5, 4.8, -16, 6.5, -18.5, 8.5, 0, 7.3];
    const vert = big ? [12, 1.1, 20, 1.9, 20, 25.4, 12, 24.8] : [-6, 0.7, -11, 1.3, -11, 11.3, -6, 10.9];
    const diamond = big ? [19, 6.5, 27, 13.5, 19, 20.5, 11, 13.5] : [-9.5, 2.8, -14, 6.2, -9.5, 9.6, -5, 6.2];
    const bottomHalf = big ? [0, 12, 37.8, 13.5, 36, 15, 43, 27, 0, 24] : [0, 5.2, -17.5, 6, -16, 6.5, -21, 12, 0, 10.5];
    const topBand = big ? [0, 3.5, 41, 7, 40, 10, 0, 7] : [0, 1.5, -19.5, 3.5, -18.5, 5, 0, 3.2];
    const bottomBand = big ? [0, 17, 40, 19.5, 41, 23, 0, 20.5] : [0, 7.2, -18.5, 8.5, -19.5, 10, 0, 8.9];
    const accent = pattern === 2 || pattern === 5 ? 0xfde047 : pattern === 3 ? 0x18181b : 0xffffff;
    if (pattern === 0 || pattern === 2) g.poly(horiz).fill(accent);
    else if (pattern === 1) g.poly(vert).fill(accent);
    else if (pattern === 3 || pattern === 4) g.poly(horiz).fill(accent).poly(vert).fill(accent);
    else if (pattern === 5) g.poly(diamond).fill(accent);
    else if (pattern === 6) g.poly(bottomHalf).fill(accent);
    else g.poly(topBand).fill(accent).poly(bottomBand).fill(accent);
  }
  private flag(root: Container, color: number, height=0, x=16) {
    const top=-80-height;
    root.addChild(new Graphics()
      .moveTo(x,-20-height).lineTo(x,top-2).stroke({color:0x203126,width:4})
      .moveTo(x,-20-height).lineTo(x,top-2).stroke({color:0xd8ba79,width:2})
      .circle(x,top-3,2.7).fill(0xffe2a0).stroke({color:0x354331,width:.9}));
    const poly = [0,0,43,4,36,15,43,27,0,24];
    const flag = new Graphics().poly(poly).fill(color);
    this.drawFlagAccent(flag, color, true);
    flag.poly(poly).stroke({color:0x17251b,width:2.5})
      .moveTo(4,4).lineTo(34,7).stroke({color:0xffffff,alpha:.45,width:1.5});
    flag.label='owner-flag';
    const holder = new Container();
    holder.position.set(x, top);
    holder.scale.set(0.76);
    holder.addChild(flag);
    root.addChild(holder); this.flags.push(flag);
  }
  private unitFlagShaft(root: Container, top = -50, baseY = -10, x = -13) {
    root.addChild(new Graphics()
      .moveTo(x, baseY).lineTo(x, top - 1).stroke({ color: 0x203126, width: 2.8 })
      .moveTo(x, baseY).lineTo(x, top - 1).stroke({ color: 0xd8ba79, width: 1.5 }));
  }
  private unitFlagPennant(root: Container, color: number, top = -50, x = -13): Graphics {
    root.addChild(new Graphics()
      .moveTo(x, top + 11).lineTo(x, top - 1).stroke({ color: 0x203126, width: 2.8 })
      .moveTo(x, top + 11).lineTo(x, top - 1).stroke({ color: 0xd8ba79, width: 1.5 })
      .circle(x, top - 2.5, 2.2).fill(0xffe2a0).stroke({ color: 0x354331, width: .9 }));
    const poly = [0, 0, -21, 2.5, -16, 6.5, -21, 12, 0, 10.5];
    const flag = new Graphics().poly(poly).fill(color);
    this.drawFlagAccent(flag, color, false);
    flag.poly(poly).stroke({ color: 0x17251b, width: 1.6 })
      .moveTo(-2, 2.2).lineTo(-15, 4).stroke({ color: 0xffffff, alpha: .45, width: 1.1 });
    flag.label = 'owner-flag';
    flag.position.set(x, top); root.addChild(flag);
    return flag;
  }
  update(world: WorldView | null, players: MapPlayer[], viewer: string, lobbyCapacity?: number, worldElapsedSeconds?: number) {
    this.last = { world, players, viewer, lobbyCapacity };
    if (!this.ready) return;
    try {
    const isPreview = !world;
    const isWelcomePreview = isPreview && players.length === 0;
    const isLobbyPreview = isPreview && !isWelcomePreview;
    this.isLobby = isLobbyPreview;
    if (!world) {
      this.lastSnapshotAt = 0;
      this.lastWorldElapsed = -1;
      this.snapshotIntervalMs = 550;
      if (isWelcomePreview) {
        players = Array.from({ length: 8 }, (_, i) => ({ id: `preview-${i}`, villageId: `v-${i}`, tribe: ["Romans","Germans","Greeks","Mongols","Persians"][i % 5], name: ["Your new beginning", "Willowbrook", "Golden Fields", "Rosewood", "Suncove", "Windfall", "Oakridge", "Bluehaven"][i]!, level: i === 0 ? 6 : 1,
          position: { x: 2250 + Math.cos(i * Math.PI / 4) * 1750, y: 2250 + Math.sin(i * Math.PI / 4) * 1750 } }));
        viewer = "preview-0";
      }
      world = { regions:previewRegions, armies: [], convoys: [], oases: isWelcomePreview ? [{ id: "preview-oasis", name: "Wood oasis", resource: "Wood", position: { x: 1500, y: 785 }, ownerId: null, villageId: null, defenders: 0, stock:null, capacity:15000, productionPerMinute:{wood:240,iron:120,stone:120,wheat:120}, autoTransport:null, transportStatus:null, convoyId:null, wallLevel:0, wallHealth:0, wallMaximum:0, wallUpgradeCost:null, underAttack:false,blockaded:false,siegeReportId:null,wheatUpkeepPerMinute:null, level: 0, levelUpgradeCost: null, burnedRemainingSeconds: 0, burningProgress: 0 }] : [], notices: [] };
    }
    for(const player of players){const color=player.flagColor?parseColor(player.flagColor):null;if(color!==null)this.ownerColors.set(player.id,color);}
    if (world.warfare) players = world.warfare.settlements.filter(city=>!city.ruined).map(city => {
      const orig = players.find(player => player.id === city.ownerId);
      return { id: city.ownerId, villageId: city.id, position: city.position, level: city.level, ruined: city.ruined, tribe: city.tribe, relocateTarget: city.relocateTarget ?? null, name: orig?.name ?? "Settlement", flagColor: orig?.flagColor, aiStance: orig?.aiStance };
    });
    const nowMs = performance.now();
    // Detect same-timestamp snapshots (e.g. immediate Resume after SendCommand) so clicking buttons
    // NEVER zeroes out army movement velocity or freezes armies mid-stride while animations keep running!
    const sameWorldTick = !isPreview && worldElapsedSeconds !== undefined && this.lastWorldElapsed >= 0
      && Math.abs(worldElapsedSeconds - this.lastWorldElapsed) < 1e-6;
    let longSnapshotGap = false;
    if (!isPreview && !sameWorldTick) {
      if (this.lastSnapshotAt > 0) {
        const gap = nowMs - this.lastSnapshotAt;
        if (gap > 1800) longSnapshotGap = true;
        if (gap >= 300 && gap <= 2500) {
          this.snapshotIntervalMs = this.snapshotIntervalMs * 0.7 + gap * 0.3;
        }
      }
      this.lastSnapshotAt = nowMs;
      if (worldElapsedSeconds !== undefined) this.lastWorldElapsed = worldElapsedSeconds;
    }
    const lobbyClearings: Point[] = [];
    const lobbyOpenSpots: { slot: number; position: Point }[] = [];
    if (isLobbyPreview && lobbyCapacity) {
      const ringSize = Math.max(2, lobbyCapacity);
      const occupiedSlots = new Set(players.map(p => p.effectiveSpawnSlot ?? p.spawnSlot).filter((s): s is number => s != null));
      for (let slot = 0; slot < ringSize; slot++) {
        if (occupiedSlots.has(slot)) continue;
        const angle = (slot * Math.PI * 2) / ringSize;
        const pos = { x: 2250 + Math.cos(angle) * 1750, y: 2250 + Math.sin(angle) * 1750 };
        lobbyClearings.push(pos);
        lobbyOpenSpots.push({ slot, position: pos });
      }
    }
    this.lobbyOpenSpots = lobbyOpenSpots;
    const landscapeSettlements = [...players.filter(p => !p.relocateTarget).flatMap(p => p.position ? [p.position] : []), ...lobbyClearings];
    // During a live match, lock terrainSignature to static biomes + oases so razing a village or Mongol relocation
    // NEVER triggers a 2-second main-thread terrain rebuild mid-game!
    const regionSig = (world.regions ?? []).map(r => `${r.id}:${r.kind}:${Math.round(r.center.x)},${Math.round(r.center.y)}`).join(';');
    const oasisSig = world.oases.map(c => `${Math.round(c.position.x)},${Math.round(c.position.y)}`).join(';');
    const terrainKey = isPreview
      ? `preview|${regionSig}|${players.map(p => `${Math.round(p.position?.x ?? 0)},${Math.round(p.position?.y ?? 0)}`).join(';')}|${lobbyClearings.length}|${oasisSig}`
      : `live|${regionSig}|${oasisSig}`;
    if(world.regions?.length && (terrainKey !== this.terrainSignature || (this.lastRegionsRef && this.lastRegionsRef.length !== world.regions.length))){
      this.terrainSignature=terrainKey; this.lastRegionsRef = world.regions; this.landscape?.destroy();
      this.landscape=drawLandscape(this.terrain,world.regions,landscapeSettlements,world.oases.map(c=>c.position));
      this.landscape.setBoundaries(this.showBoundaries);
    }
    this.players = players; this.viewer = viewer;
    const signature = JSON.stringify([isLobbyPreview, lobbyCapacity ?? null, viewer, ...players.map(x => [x.id, x.villageId ?? null, x.name, x.level, x.relocateTarget ? 'moving' : x.position, !!x.relocateTarget, x.tribe, x.ruined, x.flagColor, x.isBot, x.team, x.effectiveSpawnSlot])]) + JSON.stringify(world.oases.map(x => [x.id,x.position,x.resource,x.ownerId,x.villageId,x.wallLevel,x.wallHealth>0,x.level,(x.burnedRemainingSeconds??0)>0,(x.burningProgress??0)>0]));
    this.picks = [];
    if (signature !== this.signature) {
      this.signature = signature; this.smoke=[]; this.movingSettlements.clear();
      this.settlements.removeChildren().forEach(child => child.destroy(WorldMap.DESTROY_OPTS)); this.nameplates.removeChildren().forEach(child=>child.destroy(WorldMap.DESTROY_OPTS)); this.flags = []; this.oasisRipples = [];
      this.oasisMarkers.clear(); this.secondaryLabels = [];

      // Number villages per owner (#1, #2, ...) and count attached non-burned oases per village so multi-village owners are unmistakable
      const ownerVillageOrder = new Map<string, string[]>();
      for (const pl of players) {
        if (!pl.villageId || pl.ruined) continue;
        const list = ownerVillageOrder.get(pl.id) ?? [];
        if (!list.includes(pl.villageId)) list.push(pl.villageId);
        ownerVillageOrder.set(pl.id, list);
      }
      const villageIndexById = new Map<string, { index: number; total: number }>();
      for (const list of ownerVillageOrder.values()) {
        list.forEach((vid, idx) => villageIndexById.set(vid, { index: idx + 1, total: list.length }));
      }
      const oasisCountByVillage = new Map<string, number>();
      for (const o of world.oases) {
        if (o.ownerId && o.villageId && (o.burnedRemainingSeconds ?? 0) <= 0) {
          oasisCountByVillage.set(o.villageId, (oasisCountByVillage.get(o.villageId) ?? 0) + 1);
        }
      }
      players.forEach((player,playerIndex) => {
        if (!player.position || (!isPreview && !player.villageId)) return;
        const root = new Container(); const p = project(player.position); root.position.set(p.x, p.y); root.scale.set(1.5);
        root.zIndex = p.y;
        const color = this.colorFor(player.id);
        const relocating = !!player.relocateTarget;
        const dust = relocating ? new Graphics() : null;
        if (dust) root.addChild(dust);

        if (relocating) {
          root.addChild(new Graphics().ellipse(0, 8, 56, 26).stroke({ color: 0xf4cf77, width: 1.5, alpha: .55 }));
        }
        const wagons: { sprite: Sprite; baseY: number }[] = [];
        const wagonPoints = relocating ? Array.from({ length: 10 }, (_, wi) => {
          const a = (wi / 10) * Math.PI * 2 + 0.15;
          return { x: Math.cos(a) * 52, y: 6 + Math.sin(a) * 25 };
        }) : [];
        wagonPoints.filter(pt => pt.y < 6).forEach(pt => {
          const s = unitSprite(`${(player.tribe ?? 'Mongols').toLowerCase()}-wagon`, 34);
          s.position.set(pt.x, pt.y);
          root.addChild(s);
          wagons.push({ sprite: s, baseY: pt.y });
        });

        root.addChild(settlementArt(player.tribe ?? 'Romans', player.level ?? 1, player.id === viewer));
        wagonPoints.filter(pt => pt.y >= 6).forEach(pt => {
          const s = unitSprite(`${(player.tribe ?? 'Mongols').toLowerCase()}-wagon`, 36);
          s.position.set(pt.x, pt.y);
          root.addChild(s);
          wagons.push({ sprite: s, baseY: pt.y });
        });
        this.flag(root, color);
        for(let i=0;i<3;i++){
          const puff=new Graphics().circle(0,0,4).fill(0xe5ddbd);puff.alpha=0;
          root.addChild(puff);this.smoke.push({sprite:puff,origin:{x:-12,y:-43},phase:i/3+playerIndex*.17});
        }
        const stage=settlementStage(player.level??1);
        const vInfo = player.villageId ? villageIndexById.get(player.villageId) : undefined;
        const multiNumTag = !isLobbyPreview && vInfo && vInfo.total > 1 ? ` #${vInfo.index}` : '';
        const attachedOasisCount = (!isLobbyPreview && player.villageId) ? (oasisCountByVillage.get(player.villageId) ?? 0) : 0;
        const oasisBadgeText = attachedOasisCount > 0 ? ` · 🌴${attachedOasisCount}` : '';
        const displayName = (player.id === viewer && !isLobbyPreview)
          ? `YOUR ${stage.toUpperCase()}${multiNumTag}`
          : `${player.name.slice(0, 14)}${multiNumTag}`;
        const isAr = currentLanguage() === 'ar';
        const subText = isLobbyPreview
          ? `${player.isBot ? (isAr ? "بوت" : "Bot") : (player.id === viewer ? (isAr ? "أنت" : "You") : (isAr ? "لاعب" : "Player"))} · ${isAr ? t(player.tribe ?? 'Romans') : (player.tribe ?? 'Romans')}${player.team ? (isAr ? ` · حلف ${player.team}` : ` · T${player.team}`) : ""}`
          : relocating ? `${isAr ? 'قافلة ترحيل' : 'Relocating caravan'} · ${stage}`
          : player.aiStance ? `${stage} / LV ${player.level}${oasisBadgeText} · ${player.aiStance}`
          : `${stage} / LV ${player.level}${oasisBadgeText}`;
        const plateW = Math.max(isLobbyPreview ? 140 : relocating ? 132 : 116, Math.max(displayName.length * 7.5, subText.length * 5.6) + 18);
        const plate = new Container(); plate.position.copyFrom(root.position); plate.scale.set(1.36);
        plate.addChild(new Graphics().roundRect(-plateW/2,36,plateW,31,5).fill({color:0x173529,alpha:.9}).roundRect(-plateW/2,36,plateW,31,5).stroke({color:relocating?0xf4cf77:player.id===viewer?0xe4c27a:0x9dab83,width:relocating||(player.id===viewer&&isLobbyPreview)?1.6:1,alpha:.8}));
        const name = label(displayName, 12); name.anchor.set(.5, 0); name.position.set(0, 39); plate.addChild(name);
        const level=label(subText,9,relocating?0xffe49e:0xd2d6b2);level.anchor.set(.5,0);level.position.set(0,54);plate.addChild(level);
        this.secondaryLabels.push(level);
        this.nameplates.addChild(plate);
        this.settlements.addChild(root);
        if (relocating && player.villageId && dust) {
          this.movingSettlements.set(player.villageId, {
            id: player.villageId, root, plate, wagons, dust,
            from: p, to: p, dest: player.relocateTarget ? project(player.relocateTarget) : undefined,
            at: nowMs, duration: Math.max(950, Math.min(1450, this.snapshotIntervalMs)), moving: false
          });
        }
      });
      if (isLobbyPreview && lobbyCapacity) {
        const ringSize = Math.max(2, lobbyCapacity);
        const occupiedSlots = new Set(players.map(p => p.effectiveSpawnSlot ?? p.spawnSlot).filter((s): s is number => s != null));
        const isAr = currentLanguage() === 'ar';
        for (let slot = 0; slot < ringSize; slot++) {
          if (occupiedSlots.has(slot)) continue;
          const angle = (slot * Math.PI * 2) / ringSize;
          const pos = { x: 2250 + Math.cos(angle) * 1750, y: 2250 + Math.sin(angle) * 1750 };
          const p = project(pos);
          const root = new Container(); root.position.set(p.x, p.y); root.zIndex = p.y - 5;
          root.addChild(new Graphics().ellipse(0, 8, 56, 28).fill({ color: 0x1b3428, alpha: .42 }).stroke({ color: 0xd9c393, width: 2, alpha: .65 }));
          const badgeText = label(`#${slot + 1}`, 15, 0xffe9ab); badgeText.anchor.set(.5, .5); badgeText.position.set(0, 6);
          root.addChild(badgeText);
          this.settlements.addChild(root);
          const plate = new Container(); plate.position.copyFrom(root.position);
          const captionText = isAr ? `موقع متاح #${slot + 1}` : `Open spot #${slot + 1}`;
          plate.addChild(new Graphics().roundRect(-60, 34, 120, 22, 5).fill({ color: 0x162b21, alpha: .8 }).stroke({ color: 0xd9c393, width: 1, alpha: .45 }));
          const cap = label(captionText, 11, 0xe9ddb8); cap.anchor.set(.5, 0); cap.position.set(0, 38); plate.addChild(cap);
          this.nameplates.addChild(plate);
        }
      }
      for (const oasis of world.oases) {
        const root = new Container(); const p = project(oasis.position); root.position.set(p.x, p.y);
        root.zIndex = p.y;
        const isBurned = (oasis.burnedRemainingSeconds ?? 0) > 0;
        const isBurning = (oasis.burningProgress ?? 0) > 0;

        // Soft feathered biome-adapted ground-blend pad + contact shadow integrate the oasis naturally into any biome.
        const oasisBiome = world.regions?.length ? biomeAt(world.regions, oasis.position)?.kind : undefined;
        const blend = new Sprite(groundBlendTexture('oasis'));
        blend.anchor.set(0.5);
        blend.position.set(0, 8);
        blend.width = 186;
        blend.height = 92;
        blend.alpha = isBurned ? 0.35 : 0.85;
        blend.tint = isBurned ? 0x5c4438 : oasisBiomeTint(oasisBiome);
        root.addChild(blend);

        const shadow = makeContactShadow(146, 64, isBurned ? 0.62 : 0.50);
        shadow.position.set(6, 10);
        root.addChild(shadow);

        const ring = new Graphics(); root.addChild(ring);
        const oasisArtSprite = oasisSprite(oasis.resource ?? 'Wood', 137);
        // Deterministically mirror half of oases so neighboring same-resource oases feel organic, not stamped clones.
        const mirrorSeed = Math.abs(Math.round(oasis.position.x * 13 + oasis.position.y * 7)) % 2;
        if (mirrorSeed === 1) oasisArtSprite.scale.x *= -1;
        if (isBurned) {
          const charred = new ColorMatrixFilter();
          charred.desaturate();
          charred.brightness(0.46, true);
          oasisArtSprite.filters = [charred];
          oasisArtSprite.tint = 0x7b5c50;
        }
        root.addChild(oasisArtSprite);
        if (oasis.wallLevel > 0) {
          const wall = new Graphics();
          const intact = oasis.wallHealth > 0;
          wall.ellipse(2, 15, 71, 32).stroke({ color: 0x221e16, width: intact ? 9 : 4, alpha: .35 });
          wall.ellipse(0, 12, 69, 30).stroke({ color: intact ? 0x8f8065 : 0x5a5243, width: intact ? 7.5 : 3.2, alpha: .96 });
          if (intact) {
            wall.ellipse(0, 11, 69, 30).stroke({ color: 0xddd0b0, width: 1.6, alpha: .65 });
            for (let i = 0; i < 14; i++) {
              const a = i / 14 * Math.PI * 2;
              const bx = Math.cos(a) * 69, by = Math.sin(a) * 30 + 10;
              wall.roundRect(bx - 4.5, by - 5, 9, 10, 1.5).fill(0xaba084).stroke({ color: 0x453c2e, width: 1 });
              wall.rect(bx - 3.5, by - 4, 7, 3).fill(0xe4d9ba);
            }
          }
          root.addChild(wall); const level = label('' + oasis.wallLevel, 11); level.position.set(-61, 17); root.addChild(level);
        }
        if (isBurned) {
          const burnedOverlay = new Graphics();
          burnedOverlay.ellipse(0, 15, 62, 27).stroke({ color: 0xe6532e, width: 2, alpha: 0.72 });
          root.addChild(burnedOverlay);
        }
        // Position pond shimmer directly over the blue water pool at the front-bottom of oases-v5.png.
        const ripple = new Graphics(); ripple.position.set(0, 18); root.addChild(ripple);
        if (!isBurned) this.oasisRipples.push(ripple);
        const badge = resourceBadge(oasis.resource ?? 'Wood'); badge.position.set(48, 14); root.addChild(badge);
        if (oasis.ownerId && !isBurned) {
          this.flag(root, this.colorFor(oasis.ownerId), 18, 56);
        }
        const isAr = currentLanguage() === 'ar';
        const localizedName = isAr ? t(oasis.name) : oasis.name;
        const levelTag = oasis.level > 0 ? (isAr ? ` (مستوى ${oasis.level})` : ` (Lvl ${oasis.level})`) : '';
        const linkedVInfo = (!isBurned && oasis.ownerId && oasis.villageId) ? villageIndexById.get(oasis.villageId) : undefined;
        const villageNumTag = linkedVInfo && linkedVInfo.total > 1 ? (isAr ? ` · قرية #${linkedVInfo.index}` : ` · V#${linkedVInfo.index}`) : '';
        const statusTag = isBurned ? (isAr ? ' 🔥 [محروقة]' : ' 🔥 [Burned]') : isBurning ? (isAr ? ' ⏳ [جاري الحرق]' : ' ⏳ [Burning]') : '';
        const nameStr = `${localizedName}${levelTag}${villageNumTag}${statusTag}`;
        const plateWidth = Math.max(116, nameStr.length * 8 + 18);
        const plate = new Container(); plate.position.copyFrom(root.position);
        plate.addChild(new Graphics().roundRect(-plateWidth/2,46,plateWidth,24,5).fill({color:isBurned?0x3e1f1a:0x213e32,alpha:.94}).roundRect(-plateWidth/2,46,plateWidth,24,5).stroke({color:isBurned?0xd95a43:0xd9c393,alpha:.6,width:1}));
        const name=label(nameStr,13,isBurned ? 0xff9988 : 0xffedbb);name.anchor.set(.5,0);name.position.y=50;plate.addChild(name);
        this.nameplates.addChild(plate); this.settlements.addChild(root);
        this.oasisMarkers.set(oasis.id, { ring, badge, plate, ownerId: oasis.ownerId });

      }
    }
    for (const player of players) if (player.position && (player.villageId || isLobbyPreview)) this.picks.push({ id: player.villageId ?? player.id, kind: "village", name: player.name, position: player.position, ownerId: player.id });
    if (isLobbyPreview && lobbyCapacity) {
      const ringSize = Math.max(2, lobbyCapacity);
      const occupiedSlots = new Set(players.map(p => p.effectiveSpawnSlot ?? p.spawnSlot).filter((s): s is number => s != null));
      const isAr = currentLanguage() === 'ar';
      for (let slot = 0; slot < ringSize; slot++) {
        if (occupiedSlots.has(slot)) continue;
        const angle = (slot * Math.PI * 2) / ringSize;
        const pos = { x: 2250 + Math.cos(angle) * 1750, y: 2250 + Math.sin(angle) * 1750 };
        this.picks.push({ id: `slot:${slot}`, kind: "village", name: isAr ? `موقع متاح #${slot + 1}` : `Open spot #${slot + 1}`, position: pos, ownerId: null });
      }
    }
    for (const oasis of world.oases) this.picks.push({ ...oasis, kind: "oasis" });
    const oasisIds = new Set(world.oases.map(o => o.id));
    const villageIds = new Set((world.warfare?.settlements ?? []).map(s => s.id));
    const liveNodes = new Set<string>();
    const liveEntities = new Set<string>();
    this.paths.clear(); this.camps.clear();
    for (const city of world.warfare?.settlements ?? []) {
      const ms = this.movingSettlements.get(city.id);
      if (ms && city.relocateTarget) {
        const interpDuration = Math.max(950, Math.min(1450, this.snapshotIntervalMs));
        const p = project(city.position);
        const dest = project(city.relocateTarget);
        ms.from = { x: ms.root.x, y: ms.root.y };
        ms.to = p;
        ms.dest = dest;
        ms.at = nowMs;
        ms.duration = interpDuration;
        ms.moving = !city.besieged && Math.hypot(city.position.x - city.relocateTarget.x, city.position.y - city.relocateTarget.y) > 0.5;
        if (city.ownerId === viewer || this.alliedOwners.has(city.ownerId)) {
          this.paths.draw(p, dest, 0xf4cf77, 2.2);
        }
      }
    }
    for(const army of world.armies)if(army.campRadius){const p=project(army.position);drawCamp(this.camps,p.x,p.y,army.campRadius,this.colorFor(army.ownerId));}

    // Collect visible armies & convoys, then group armies fighting on the same side of an active battle/siege
    // so reinforcements visually merge into one larger formation carrying every army's exact units and flags.
    const visibleEntities: (ArmyView | ConvoyView)[] = [];
    const visibleById = new Map<string, ArmyView | ConvoyView>();
    for (const entity of [...world.armies, ...world.convoys]) {
      const isArmy = "soldiers" in entity;
      if (isArmy && entity.order === "Guarding" && entity.defendingSiteId && (oasisIds.has(entity.defendingSiteId) || villageIds.has(entity.defendingSiteId))) continue;
      if (isArmy && entity.ownerId !== viewer && entity.order === "Scouting") continue;
      visibleEntities.push(entity);
      visibleById.set(entity.id, entity);
      liveEntities.add(entity.id);
    }

    this.mergedHostByEntityId.clear();
    const mergedGroupByHost = new Map<string, (ArmyView | ConvoyView)[]>();
    const absorbedIds = new Set<string>();
    const registerMergedSide = (rawIds: (string | undefined)[]) => {
      const uniqueIds = [...new Set(rawIds.filter((id): id is string => !!id && visibleById.has(id) && !absorbedIds.has(id) && !mergedGroupByHost.has(id)))];
      if (uniqueIds.length <= 1) return;
      const hostId = uniqueIds[0]!;
      const group = uniqueIds.map(id => visibleById.get(id)!);
      mergedGroupByHost.set(hostId, group);
      for (let i = 1; i < uniqueIds.length; i++) {
        absorbedIds.add(uniqueIds[i]!);
        this.mergedHostByEntityId.set(uniqueIds[i]!, hostId);
      }
    };
    for (const battle of world.warfare?.battles ?? []) {
      if (battle.status !== "Active") continue;
      registerMergedSide(battle.attackerArmyIds?.length ? battle.attackerArmyIds : [battle.attackerId]);
      registerMergedSide(battle.defenderArmyIds?.length ? battle.defenderArmyIds : [battle.defenderId]);
    }
    for (const siege of world.warfare?.sieges ?? []) {
      if (siege.status !== "Active") continue;
      registerMergedSide(siege.armyIds?.length ? siege.armyIds : [siege.armyId]);
    }
    for (const oSiege of world.oasisSieges ?? []) {
      registerMergedSide(oSiege.armyIds?.length ? oSiege.armyIds : [oSiege.armyId]);
    }

    const currentWorld = world;
    const entityFighting = (entity: ArmyView | ConvoyView): boolean => {
      const isArmy = "soldiers" in entity;
      return isArmy ? (
        entity.order === "Battle" || entity.order === "Sieging" ||
        (currentWorld.warfare?.battles.some(b => b.status === "Active" && (b.attackerArmyIds?.includes(entity.id) || b.defenderArmyIds?.includes(entity.id) || b.attackerId === entity.id || b.defenderId === entity.id)) ?? false) ||
        (currentWorld.warfare?.sieges.some(s => s.status === "Active" && (s.armyIds?.includes(entity.id) || s.armyId === entity.id)) ?? false) ||
        (currentWorld.oasisSieges?.some(s => s.armyIds?.includes(entity.id) || s.armyId === entity.id) ?? false)
      ) : (entity as ConvoyView).inBattle;
    };

    for (const entity of visibleEntities) {
      if (absorbedIds.has(entity.id)) continue;
      const isArmy = "soldiers" in entity;
      const group = mergedGroupByHost.get(entity.id);
      const isMerged = !!group && group.length > 1;
      const kind = isArmy ? "army" : "convoy";
      const color = this.colorFor(entity.ownerId);
      liveNodes.add(entity.id);
      const position = isArmy ? this.armyLayout.position(entity, world) : this.armyLayout.convoyPosition(entity.id, entity.position, world);
      let node = this.moving.get(entity.id);
      const interpDuration = Math.max(480, Math.min(1250, this.snapshotIntervalMs));
      const destPoint = entity.destination ? project(entity.destination) : undefined;
      if (!node) {
        const root = new Container();
        root.position.set(position.x, position.y);
        const text = label(isArmy ? `${entity.soldiers} troops` : "Supply", 11); text.anchor.set(.5, 0); text.position.set(0, 26); root.addChild(text);
        root.scale.set(1.25);
        node = { root, from: position, to: position, dest: destPoint, at: nowMs, duration: interpDuration, label: text, kind, lastSoldiers: isArmy ? entity.soldiers : undefined, lastEscorts: !isArmy ? entity.escorts : undefined }; this.moving.set(entity.id, node); this.units.addChild(root);
      } else if (!sameWorldTick || Math.hypot(node.to.x - position.x, node.to.y - position.y) > 2) {
        if (longSnapshotGap) {
          node.root.position.set(position.x, position.y);
        }
        node.from = { x: node.root.x, y: node.root.y }; node.to = position; node.dest = destPoint; node.at = nowMs; node.duration = interpDuration;
      } else {
        node.dest = destPoint;
      }

      let formation: string[];
      let wagonSprites: string[];
      let escortSprites: string[];
      let flagColors: number[];
      let totalSoldiers = isArmy ? entity.soldiers : 0;
      let totalWagons = entity.wagons;
      let totalEscorts = !isArmy ? entity.escorts : 0;

      if (isMerged && group) {
        const members: CombinedArmyMember[] = group.map(member => {
          const mIsArmy = "soldiers" in member;
          const mTribe = (mIsArmy ? member.tribe : players.find(p => p.id === member.ownerId)?.tribe ?? 'Romans').toLowerCase();
          return {
            id: member.id,
            ownerId: member.ownerId,
            tribe: mTribe,
            color: this.colorFor(member.ownerId),
            soldiers: mIsArmy ? member.soldiers : 0,
            wagons: member.wagons,
            escorts: !mIsArmy ? member.escorts : 0,
            isConvoy: !mIsArmy,
            formation: mIsArmy ? member.formation : null,
            mapFigures: mIsArmy ? member.mapFigures : null,
          };
        });
        const combined = combineBattleSide(members);
        formation = combined.figures;
        wagonSprites = combined.wagons;
        escortSprites = combined.escorts;
        flagColors = combined.flagColors;
        totalSoldiers = combined.totalSoldiers;
        totalWagons = combined.totalWagons;
        totalEscorts = combined.totalEscorts;
      } else {
        const tribe = (isArmy ? entity.tribe : players.find(p => p.id === entity.ownerId)?.tribe ?? 'Romans').toLowerCase();
        formation = isArmy ? armyFigures(entity.soldiers, tribe, entity.formation, entity.mapFigures) : [];
        const wagonCount = armyFigureCount(entity.wagons);
        const escortCount = !isArmy ? armyFigureCount(entity.escorts) : 0;
        wagonSprites = Array(wagonCount).fill(`${tribe}-wagon`);
        escortSprites = Array(escortCount).fill(`${tribe}-infantry`);
        const flagCount = isArmy ? armyFlagCount(entity.soldiers) : 1;
        flagColors = Array(flagCount).fill(color);
      }

      const artworkKey = formation.join(',') + `|w:${wagonSprites.join(',')}|e:${escortSprites.join(',')}|f:${flagColors.join(',')}|${isArmy && entity.campRadius && !isMerged ? 'camp' : ''}`;
      if (node.artworkKey !== artworkKey) {
        node.artworkKey=artworkKey;
        node.root.removeChildren().forEach(child=>{if(child!==node!.label)child.destroy(WorldMap.DESTROY_OPTS);});
        const party=new Container(),dust=new Graphics(),layout=armyFigureLayout(formation.length);
        const dustLayer = new Container();
        const dustPuffs: Sprite[] = [];
        for (let d = 0; d < 4; d++) {
          const puff = new Sprite(dustPuffTexture());
          puff.anchor.set(0.5);
          puff.alpha = 0;
          dustLayer.addChild(puff);
          dustPuffs.push(puff);
        }
        node.figures=[];
        const wagonLayout=armyFigureLayout(wagonSprites.length);
        const flagSlots=armyFlagSlots(flagColors.length,layout.points,layout.rows,layout.columns,wagonLayout.columns);
        const shadowLayer = new Container();
        party.addChild(shadowLayer);
        // Camped troops stand in the middle of the perimeter rather than above its centre point.
        node.partyY=isArmy&&entity.campRadius&&!isMerged?Math.max(0,layout.rows-1)*8.5+16:0;
        for(const slot of flagSlots)this.unitFlagShaft(party,slot.top,slot.base,slot.x);
        formation.forEach((id,index)=>{
          const point=layout.points[index]!,sprite=unitSprite(id,layout.width);sprite.position.set(point.x,point.y);
          const sh = makeContactShadow(sprite.width * 0.62, sprite.width * 0.24, 0.52);
          sh.position.set(point.x + 2, point.y + 1);
          shadowLayer.addChild(sh);
          sprite.label='army-unit';party.addChild(sprite);
          const isHeavy = id.endsWith('-catapult') || id.endsWith('-ram') || id.endsWith('-siegetower');
          node!.figures!.push({ sprite, x: point.x, y: point.y, baseScaleX: sprite.scale.x, baseScaleY: sprite.scale.y, isHeavy });
        });
        wagonSprites.forEach((wagonId, i) => {
          const supply=unitSprite(wagonId,isArmy?40:55);
          const point=wagonLayout.points[i]!;
          const wy = point.y+Math.max(0,wagonLayout.rows-1)*17+(formation.length?22:0);
          supply.position.set(point.x,wy);supply.label='army-wagon';
          const sh = makeContactShadow(supply.width * 0.72, supply.width * 0.28, 0.48);
          sh.position.set(point.x + 2, wy + 1);
          shadowLayer.addChild(sh);
          party.addChild(supply);
        });
        escortSprites.forEach((escortId, i) => {
          const ex = (i-(escortSprites.length-1)/2)*22;
          const escort=unitSprite(escortId,36);escort.position.set(ex,18);
          const sh = makeContactShadow(22, 9, 0.48);
          sh.position.set(ex + 1.5, 19);
          shadowLayer.addChild(sh);
          party.addChild(escort);
        });
        node.flags=flagSlots.map((slot, i)=>this.unitFlagPennant(party, flagColors[i] ?? color, slot.top, slot.x));
        node.party=party;node.dust=dust;node.dustPuffs=dustPuffs;node.label.y=(formation.length&&wagonSprites.length?42:27)+Math.max(0,wagonLayout.rows-1)*17+node.partyY;node.root.addChild(dustLayer,dust,party,node.label);
      }
      node.root.zIndex = position.y;
      const battleSide = this.armyLayout.activeBattleSide(entity.id, world);
      node.battleSide = battleSide;
      const biomeKind = world.regions?.length ? biomeAt(world.regions, entity.position)?.kind : undefined;
      node.dustTint = biomeDustColor(biomeKind);
      node.marching = battleSide === 0 && Math.hypot(entity.position.x - entity.destination.x, entity.position.y - entity.destination.y) > 4;
      if (node.party) {
        if (battleSide !== 0) node.party.scale.x = battleSide === -1 ? 1 : -1;
        else if (node.marching) node.party.scale.x = entity.destination.x < entity.position.x ? -1 : 1;
      }

      const ownerName = players.find(p => p.id === entity.ownerId)?.name ?? t("Settlement");
      if (isMerged && group) {
        const isAr = currentLanguage() === 'ar';
        const totalAll = totalSoldiers + totalWagons + totalEscorts;
        const unitStr = isAr ? `${totalAll} وحدة` : `${totalAll} units`;
        const armiesTag = isAr ? `${group.length} جيوش` : `${group.length} armies`;
        const viewerIncluded = group.some(m => m.ownerId === viewer);
        node.label.text = viewerIncluded
          ? `${unitStr} · ${armiesTag}`
          : `${ownerName.slice(0, 12)} +${group.length - 1} · ${unitStr}`;
      } else {
        const baseStatus = t(isArmy ? entity.order === "Camping" ? "Establishing camp" : entity.campRadius ? "Camped" : entity.order === "Guarding" ? "Guarding" : entity.order === "Reinforcing" ? "Reinforcing" : entity.order === "Merging" ? "Merging" : `${entity.soldiers + entity.wagons} units` : entity.inBattle ? "AMBUSH" : entity.returning ? "Returning" : entity.kind === "Oasis" ? "Oasis collection" : entity.kind === "Trade" ? "Trade" : entity.kind === "Shipment" ? "Resource shipment" : "Supply");
        const statusText = isArmy && entity.aiMission ? `${baseStatus} [${entity.aiMission}]` : baseStatus;
        node.label.text = isArmy ? (entity.ownerId === viewer ? statusText : `${ownerName.slice(0, 12)} · ${statusText}`) : `${ownerName.slice(0, 12)} · ${statusText}`;
      }

      // Track casualties across every member in this formation (single or merged battle side)
      const trackedMembers = group ?? [entity];
      let combinedLoss = 0;
      let anyFighting = false;
      for (const member of trackedMembers) {
        const mIsArmy = "soldiers" in member;
        const curCount = mIsArmy ? member.soldiers : member.escorts;
        const mFighting = entityFighting(member);
        if (mFighting) anyFighting = true;
        const prev = this.entityStrength.get(member.id);
        if (prev !== undefined) {
          const diff = prev.count - curCount;
          if (diff > 0 && (mFighting || prev.wasFighting)) combinedLoss += diff;
        }
        this.entityStrength.set(member.id, { count: curCount, wasFighting: mFighting });
      }
      if (combinedLoss > 0) {
        this.showLoss(entity.id, position, combinedLoss);
      }
      if (isArmy) node.lastSoldiers = totalSoldiers;
      else node.lastEscorts = totalEscorts;
      node.wasFighting = anyFighting;

      const pickTarget = (isMerged && group ? group.find(m => m.ownerId === viewer) ?? entity : entity);
      const pickIsArmy = "soldiers" in pickTarget;
      this.picks.push({ id: pickTarget.id, kind: pickIsArmy ? "army" : "convoy", name: pickIsArmy ? "Expedition" : "Supply convoy", position: pickTarget.position, ownerId: pickTarget.ownerId });
      const friendly = (ownerId: string | null | undefined) => ownerId === viewer || !!ownerId && this.alliedOwners.has(ownerId);
      const attackingFriendly = isArmy && !friendly(entity.ownerId) && (
        world.threats?.some(th => th.armyId === entity.id) ||
        (entity.order === "Capturing" && friendly(world.warfare?.castle?.controllerId)) ||
        (["Approaching", "Attacking", "Occupying", "Blockading", "Intercepting", "Burning"].includes(entity.order) && (
          world.oases.some(o => o.id === entity.targetId && friendly(o.ownerId)) ||
          world.warfare?.settlements.some(c => c.id === entity.targetId && friendly(c.ownerId)) ||
          world.armies.some(a => a.id === entity.targetId && friendly(a.ownerId)) ||
          world.convoys.some(c => c.id === entity.targetId && friendly(c.ownerId))
        ))
      );
      const involvesFriendly = friendly(entity.ownerId) ||
        (isArmy && entity.order === "Reinforcing" && friendly(entity.supportedOwnerId)) ||
        (!isArmy && friendly(entity.recipientId));
      const offensiveOrder = isArmy && ["Approaching", "Attacking", "Occupying", "Blockading", "Intercepting", "Burning", "Capturing"].includes(entity.order);
      if (attackingFriendly) {
        const targetCity = world.warfare?.settlements.find(c => c.id === entity.targetId && friendly(c.ownerId));
        const targetOasis = world.oases.find(o => o.id === entity.targetId && friendly(o.ownerId));
        const dest = targetCity?.position ?? targetOasis?.position ?? entity.destination;
        if (dest && Math.hypot(entity.position.x - dest.x, entity.position.y - dest.y) > 4)
          this.paths.draw(position, project(dest), 0xe83b2e, 2.8);
      } else if (involvesFriendly && entity.destination && Math.hypot(entity.position.x - entity.destination.x, entity.position.y - entity.destination.y) > 4) {
        const lineColor = !isArmy ? 0xfff3b2
          : entity.order === "Reinforcing" ? 0x4ade80
          : offensiveOrder ? 0x60a5fa
          : 0xf8fafc;
        this.paths.draw(position, project(entity.destination), lineColor);
      }
    }
    this.armyLayout.retain(world, liveEntities);
    for (const [id, prev] of this.entityStrength) if (!liveEntities.has(id)) {
      const stillAlive = world.armies.some(a => a.id === id && a.soldiers > 0);
      const existingNode = this.moving.get(id);
      if (prev.wasFighting && prev.count > 0 && !stillAlive && existingNode && !existingNode.root.destroyed) {
        this.showLoss(undefined, { x: existingNode.root.x, y: existingNode.root.y }, prev.count);
      }
      this.entityStrength.delete(id);
    }
    for (const [id, node] of this.moving) if (!liveNodes.has(id)) {
      node.root.destroy(WorldMap.DESTROY_OPTS); this.moving.delete(id);
    }
    if (!isPreview && this.selected) {
      if ((this.selected.kind === "army" || this.selected.kind === "convoy") && !liveEntities.has(this.selected.id)) {
        this.selected = null;
      } else if (this.selected.kind === "village" && !players.some(p => p.villageId === this.selected!.id)) {
        this.selected = null;
      }
    }
    this.castleLayer.removeChildren().forEach(child => child.destroy(WorldMap.DESTROY_OPTS));
    this.flags = this.flags.filter(flag => !flag.destroyed);
    this.warfare.removeChildren().forEach(child => child.destroy(WorldMap.DESTROY_OPTS)); this.effects = [];
    const war = world.warfare;
    const demolitions=new Set<string>();
    for(const siege of war?.sieges.filter(isDemolishing)??[]){
      demolitions.add(siege.villageId);
      let fire=this.burningVillages.get(siege.villageId);
      if(!fire){fire=new VillageFire();this.burningVillages.set(siege.villageId,fire);this.fireLayer.addChild(fire.root);}
      const position=project(siege.position);fire.root.position.set(position.x,position.y);
    }
    for(const [id,fire] of this.burningVillages)if(!demolitions.has(id)){fire.destroy();this.burningVillages.delete(id);}
    const smoking=new Set<string>();
    for(const city of war?.settlements.filter(s=>isSmoking(s)&&!demolitions.has(s.id))??[]){
      smoking.add(city.id);
      let smoke=this.smokingVillages.get(city.id);
      if(!smoke){smoke=new VillageSmoke();this.smokingVillages.set(city.id,smoke);this.fireLayer.addChild(smoke.root);}
      const position=project(city.position);smoke.root.position.set(position.x,position.y);
    }
    for(const [id,smoke] of this.smokingVillages)if(!smoking.has(id)){smoke.destroy();this.smokingVillages.delete(id);}
    const burningOasisIds = new Set<string>();
    const smokingOasisIds = new Set<string>();
    for (const oasis of world.oases) {
      const isBurned = (oasis.burnedRemainingSeconds ?? 0) > 0;
      const isBurning = (oasis.burningProgress ?? 0) > 0;
      if (isBurning) {
        burningOasisIds.add(oasis.id);
        let fire = this.burningOases.get(oasis.id);
        if (!fire) {
          fire = new VillageFire();
          this.burningOases.set(oasis.id, fire);
          this.fireLayer.addChild(fire.root);
        }
        const p = project(oasis.position);
        fire.root.position.set(p.x, p.y + 12);
      } else if (isBurned) {
        smokingOasisIds.add(oasis.id);
        let smoke = this.smokingOases.get(oasis.id);
        if (!smoke) {
          smoke = new VillageSmoke();
          this.smokingOases.set(oasis.id, smoke);
          this.fireLayer.addChild(smoke.root);
        }
        const p = project(oasis.position);
        smoke.root.position.set(p.x, p.y + 12);
      }
    }
    for (const [id, fire] of this.burningOases) {
      if (!burningOasisIds.has(id)) {
        fire.destroy();
        this.burningOases.delete(id);
      }
    }
    for (const [id, smoke] of this.smokingOases) {
      if (!smokingOasisIds.has(id)) {
        smoke.destroy();
        this.smokingOases.delete(id);
      }
    }
    if (war?.castle.active) {
      const root = new Container(); const p = project(war.castle.position); root.position.set(p.x, p.y);
      const color = war.castle.controllerId ? this.colorFor(war.castle.controllerId) : 0xe4b758;

      // Grounded 2.5D citadel shadow + warm golden capture aura
      const aura = new Sprite(warmGlowTexture());
      aura.anchor.set(0.5);
      aura.position.set(0, 16);
      aura.width = 250;
      aura.height = 132;
      aura.alpha = war.castle.contested ? 0.45 : 0.62;
      aura.tint = war.castle.contested ? 0xff7b54 : 0xffe48c;
      root.addChild(aura);

      const keepShadow = makeContactShadow(212, 94, 0.56);
      keepShadow.position.set(10, 22);
      root.addChild(keepShadow);

      const g = new Graphics()
        // Stepped stone courtyard terrace
        .ellipse(0, 16, 64, 30).fill({ color: 0xa49675, alpha: .92 }).stroke({ color: 0x4b4230, width: 1.8 })
        .ellipse(0, 13, 56, 25).fill({ color: 0xd6c8a2, alpha: .95 }).stroke({ color: 0xf4e4b5, width: 1.2, alpha: .7 })
        // Main shaded curtain wall & sunlit left face
        .roundRect(-40, -28, 80, 44, 3).fill(0xdccfa9).stroke({ color: 0x3b3326, width: 1.6 })
        .rect(0, -27, 39, 42).fill({ color: 0x262015, alpha: .12 })
        .rect(-38, -26, 76, 6).fill({ color: 0xf6ebd0, alpha: .75 });
      // Crenellations along main wall
      for (let cx = -34; cx <= 28; cx += 11) {
        g.rect(cx, -33, 6, 6).fill(0xebe0be).stroke({ color: 0x3b3326, width: 1 });
      }
      // Corner stone bastion towers with shaded right halves & conical royal roofs
      for (const x of [-45, 27]) {
        g.roundRect(x, -50, 18, 66, 2).fill(0xcfc4a6).stroke({ color: 0x3b3326, width: 1.5 })
          .rect(x + 9, -49, 8, 64).fill({ color: 0x262015, alpha: .14 })
          .rect(x + 2, -38, 4, 8).fill(0x3a2f22)
          .poly([x - 5, -50, x + 9, -72, x + 23, -50]).fill(color).stroke({ color: 0x1e251c, width: 1.5 })
          .poly([x - 4, -50, x + 9, -71, x + 9, -50]).fill({ color: 0xffffff, alpha: .18 });
      }
      // Arched portcullis gateway & warm golden keystone
      g.roundRect(-13, -12, 26, 28, 11).fill(0x3a2e20).stroke({ color: 0x6f6148, width: 1.8 });
      for (let gx = -8; gx <= 8; gx += 4) g.moveTo(gx, -10).lineTo(gx, 15).stroke({ color: 0x736756, width: 1.1 });
      g.moveTo(-11, 2).lineTo(11, 2).stroke({ color: 0x736756, width: 1.1 });
      // Central grand keep spire & royal roof
      g.roundRect(-14, -64, 28, 40, 2).fill(0xe9dfc0).stroke({ color: 0x3b3326, width: 1.6 })
        .rect(0, -63, 13, 38).fill({ color: 0x262015, alpha: .12 })
        .roundRect(-4, -52, 8, 12, 3).fill(0x403324)
        .poly([-19, -64, 0, -90, 19, -64]).fill(color).stroke({ color: 0x1e251c, width: 1.6 })
        .poly([-18, -64, 0, -89, 0, -64]).fill({ color: 0xffffff, alpha: .22 })
        .circle(0, -92, 3.2).fill(0xffe184).stroke({ color: 0x3b3326, width: 1 });
      g.scale.set(1.68);
      root.addChild(g);
      if (war.castle.controllerId) this.flag(root, color, 58, 24);
      const isAr = currentLanguage() === 'ar';
      const titleText = war.castle.contested
        ? (isAr ? "قلعة التاج · متنازع عليها" : "CROWN KEEP · CONTESTED")
        : (isAr ? "قلعة التاج" : "CROWN KEEP");
      const progressSec = Math.max(0, Math.ceil(war.castle.captureProgress));
      const subText = war.castle.controllerId
        ? `${Math.floor(progressSec / 60)}:${String(progressSec % 60).padStart(2, '0')} / 5:00${war.castle.contested ? (isAr ? ' (متوقف)' : ' (Paused)') : ''}`
        : (isAr ? 'مفتوحة للهجوم والسيطرة' : 'Open for capture');
      const plateW = Math.max(150, Math.max(titleText.length, subText.length) * 8 + 26);
      const plate = new Container(); plate.position.copyFrom(p);
      plate.addChild(new Graphics().roundRect(-plateW / 2, 54, plateW, 40, 6).fill({ color: war.castle.contested ? 0x4b1e1b : 0x1e382b, alpha: .94 }).stroke({ color: 0xf1d18a, width: 1.5, alpha: .85 }));
      const name = label(titleText, 14, war.castle.contested ? 0xffb3a7 : 0xffe9ab); name.anchor.set(.5, 0); name.position.y = 58;
      const sub = label(subText, 11, 0xd8e0be); sub.anchor.set(.5, 0); sub.position.y = 76;
      plate.addChild(name, sub);
      this.castleLayer.addChild(root);
      this.warfare.addChild(plate); if (war.castle.position) this.picks.push({ id: war.castle.id, kind: "castle", name: "Crown Keep", position: war.castle.position });
    }
    for (const siege of war?.sieges.filter(x => ["Active"].includes(x.status)) ?? []) {
      if (!siege.position) continue;
      const p = project(siege.position); const ring = new Graphics().ellipse(p.x, p.y + 4, 100, 58).stroke({ color: 0xe88552, width: 4, alpha: .8 });
      this.warfare.addChild(ring);

      const name = label(siege.phase === "Persuading" ? `${t("Persuasion in progress")} ${Math.ceil(siege.progress)}%` : siege.phase === "Demolishing" ? `${t("Demolition in progress")} ${Math.ceil(siege.progress)}%` : t("Siege in progress"), 10); name.anchor.set(.5, 0); name.position.set(p.x, p.y - 110); this.warfare.addChild(name);
    }
    for(const siege of war?.sieges.filter(s=>["Active"].includes(s.status))??[]) if (siege.position) this.picks.push({id:siege.id,kind:"battle",name:"Siege in progress",position:{x:siege.position.x,y:siege.position.y-110/.65}});
    const activeClashes = new Set<string>();
    for (const battle of war?.battles.filter(x => x.status === "Active") ?? []) {
      activeClashes.add(battle.id);
      let clash = this.clashes.get(battle.id);
      if (!clash) {
        clash = { effect: new BattleClash(), battle, pick: { id: battle.id, kind: 'battle', name: 'Battle in progress', position: battle.position ?? { x: 2250, y: 1462.5 } } };
        this.clashes.set(battle.id, clash); this.battleLayer.addChild(clash.effect.root);
      }
      clash.battle = battle; clash.siege = undefined; this.positionClash(clash); this.picks.push(clash.pick);
    }
    for (const siege of war?.sieges.filter(x => ["Active"].includes(x.status)) ?? []) {
      activeClashes.add(siege.id);
      let clash = this.clashes.get(siege.id);
      if (!clash) {
        clash = { effect: new BattleClash(), siege, pick: { id: siege.id, kind: 'battle', name: 'Siege in progress', position: siege.position ?? { x: 2250, y: 1462.5 } } };
        this.clashes.set(siege.id, clash); this.battleLayer.addChild(clash.effect.root);
      }
      clash.siege = siege; clash.battle = undefined; this.positionClash(clash); this.picks.push(clash.pick);
    }
    for (const [id, clash] of this.clashes) if (!activeClashes.has(id)) { clash.effect.destroy(); this.clashes.delete(id); }
    for (const siege of world.oasisSieges ?? []) {
      if (!siege.position) continue;
      const p = project(siege.position), root = new Container();
      root.position.set(p.x, p.y - 83);
      this.warfare.addChild(new Graphics().ellipse(p.x, p.y + 4, 76, 42).stroke({color:0xe8754b,width:4,alpha:.85}));
      root.addChild(new Graphics().circle(0,0,17).fill(0xb94432).moveTo(-8,-8).lineTo(8,8).moveTo(8,-8).lineTo(-8,8).stroke({color:0xffefbf,width:4}));
      const name = label(siege.mode === "Blockade" ? "Oasis blockade" : "Oasis battle", 11);
      name.anchor.set(.5,1); name.position.y=-23; root.addChild(name);
      this.warfare.addChild(root); this.effects.push(root);
      this.picks.push({id:siege.id,kind:"battle",name:"Battle in progress",position:{x:siege.position.x,y:siege.position.y-83/.65}});
    }
    this.updateDetail();
    } catch (err) {
      console.error("Map update error:", err);
    }
  }
  private positionClash(clash:{effect:BattleClash;battle?:BattleView;siege?:SiegeView;pick:MapSelection}) {
    const {battle,siege,effect,pick}=clash;
    if (effect.root.destroyed) return;
    const collectNodes = (ids: string[] | undefined, fallbackId: string | undefined) => {
      const ordered = [...new Set([...(ids ?? []), ...(fallbackId ? [fallbackId] : [])])];
      const seenHosts = new Set<MovingNode>();
      const nodes: Point[] = [];
      for (const id of ordered) {
        const node = this.resolveMovingNode(id);
        if (node && !node.root.destroyed && !seenHosts.has(node)) {
          seenHosts.add(node);
          nodes.push({ x: node.root.x, y: node.root.y });
        }
      }
      return nodes;
    };
    if (battle) {
      const world = this.last?.world ?? undefined;
      const fallback = project(battle.position ?? { x: 2250, y: 1462.5 });
      const attackerNodes = collectNodes(battle.attackerArmyIds, battle.attackerId);
      const defenderNodes = collectNodes(battle.defenderArmyIds, battle.defenderId);
      const attacker = attackerNodes[0] ?? fallback;
      const defender = defenderNodes[0] ?? fallback;
      effect.root.position.set((attacker.x + defender.x) / 2, (attacker.y + defender.y) / 2 - 25);
      const attackerSide = this.armyLayout.battleOrientation(battle, world);
      const defenderSide: -1 | 1 = attackerSide === -1 ? 1 : -1;
      const attackerBadges = attackerNodes.length
        ? attackerNodes.map(pos => ({ x: pos.x - attackerSide * 56, y: pos.y - 23 }))
        : [{ x: effect.root.x + attackerSide * 32, y: effect.root.y + 2 }];
      const defenderBadges = defenderNodes.length
        ? defenderNodes.map(pos => ({ x: pos.x - defenderSide * 56, y: pos.y - 23 }))
        : [{ x: effect.root.x - attackerSide * 32, y: effect.root.y + 2 }];
      effect.setRoleBadges(attackerBadges, defenderBadges);
      effect.setCombatStyle(Math.hypot(attacker.x - defender.x, attacker.y - defender.y) * 0.45, false);
      pick.position = { x: effect.root.x, y: effect.root.y / .65 };
    } else if (siege) {
      const world = this.last?.world ?? undefined;
      const villagePos = project(siege.position ?? { x: 2250, y: 1462.5 });
      const attackerNodes = collectNodes(siege.armyIds, siege.armyId);
      const siegeSide = this.armyLayout.siegeOrientation(siege, world);
      const leadAttacker = attackerNodes[0] ?? { x: villagePos.x + siegeSide * 88, y: villagePos.y };
      effect.root.position.set((leadAttacker.x + villagePos.x) / 2, (leadAttacker.y + villagePos.y) / 2 - 25);
      const attackerBadges = attackerNodes.length
        ? attackerNodes.map(pos => ({ x: pos.x - siegeSide * 56, y: pos.y - 23 }))
        : [{ x: effect.root.x + siegeSide * 32, y: effect.root.y + 2 }];
      const defenderBadges = [{ x: effect.root.x - siegeSide * 32, y: effect.root.y + 2 }];
      effect.setRoleBadges(attackerBadges, defenderBadges);
      effect.setCombatStyle(Math.hypot(leadAttacker.x - villagePos.x, leadAttacker.y - villagePos.y) * 0.48, siege.phase !== 'Blockading');
      pick.position = { x: effect.root.x, y: effect.root.y / .65 };
    }
  }
  showLoss(armyId: string | undefined, pos: Point, count: number) {
    if (!this.ready || document.hidden || count <= 0) return;
    if (armyId) {
      const hitNode = this.resolveMovingNode(armyId);
      if (hitNode) hitNode.hitFlashUntil = performance.now() + 170;
    }
    const root = new Container();
    root.eventMode = 'none';
    const jitterX = (Math.random() - 0.5) * 16;
    root.position.set(pos.x + jitterX, pos.y - 38);
    const caption = new Text({
      text: `-${count}`,
      style: {
        fontFamily: "Tahoma, 'Segoe UI', system-ui, sans-serif",
        fontSize: 16,
        fontWeight: "bold",
        fill: 0xff3838,
        stroke: { color: 0x1f0202, width: 4 },
        align: "center",
      }
    });
    caption.anchor.set(0.5, 0.5);
    root.addChild(caption);
    this.lossLayer.addChild(root);
    this.losses.push({
      root,
      caption,
      at: performance.now(),
      duration: 1500,
      startX: pos.x,
      startY: pos.y - 38,
      jitterX,
      targetArmyId: armyId,
    });
  }
  celebrate(position:Point, message:string){
    if(!this.ready||document.hidden)return;
    if(this.celebrations.length>=5)this.celebrations.shift()!.root.destroy(WorldMap.DESTROY_OPTS);
    const root=new Container(),ring=new Graphics(),caption=label(message,18,0xffdf91);
    const p=project(position);root.position.set(p.x,p.y);root.eventMode='none';caption.anchor.set(.5);caption.y=-145;
    root.addChild(ring,caption);this.world.addChild(root);this.celebrations.push({root,ring,caption,at:performance.now()});
  }
  private animate() {
    try {
      const now = performance.now();
      const dt = this.lastFrameAt > 0 ? Math.min(0.05, Math.max(0.001, (now - this.lastFrameAt) / 1000)) : 0.016;
      this.lastFrameAt = now;
      if (this.flight) this.advanceCamera(now);
      this.paths.animate(now, this.scale, this.reduced);
      const smoothAlpha = 1 - Math.exp(-dt * 11);
      for (const node of this.moving.values()) {
        if (node.root.destroyed) continue;
        const duration = Math.max(250, node.duration);
        let t = (now - node.at) / duration;
        if (t > 1) t = 1 + Math.min(0.35, t - 1);
        let nx = node.from.x + (node.to.x - node.from.x) * t;
        let ny = node.from.y + (node.to.y - node.from.y) * t;
        if (t > 1 && node.dest) {
          const dx = node.to.x - node.from.x, dy = node.to.y - node.from.y;
          const remainX = node.dest.x - node.to.x, remainY = node.dest.y - node.to.y;
          if (dx * remainX + dy * remainY <= 0) {
            nx = node.to.x; ny = node.to.y;
          } else {
            const maxOvershoot = Math.hypot(remainX, remainY);
            const curOvershoot = Math.hypot(nx - node.to.x, ny - node.to.y);
            if (curOvershoot > maxOvershoot && curOvershoot > 0.001) {
              const ratio = maxOvershoot / curOvershoot;
              nx = node.to.x + (nx - node.to.x) * ratio;
              ny = node.to.y + (ny - node.to.y) * ratio;
            }
          }
        }
        const jumpDist = Math.hypot(nx - node.root.x, ny - node.root.y);
        if (jumpDist > 180 || jumpDist < 0.05) {
          node.root.position.set(nx, ny);
        } else {
          node.root.position.set(
            node.root.x + (nx - node.root.x) * smoothAlpha,
            node.root.y + (ny - node.root.y) * smoothAlpha
          );
        }
        const animateMotion = !this.reduced && !document.hidden;
        const fighting = (node.battleSide ?? 0) !== 0;
        const flashActive = animateMotion && (node.hitFlashUntil ?? 0) > now;
        node.figures?.forEach((fig, i) => {
          const { sprite, x, y, baseScaleX, baseScaleY, isHeavy } = fig;
          if (sprite.destroyed) return;
          if (node.marching && animateMotion) {
            // Calm, smooth marching cadence with subtle weight transfer — no pogo-bouncing or cardboard rocking.
            const stride = now / 245 + i * 0.85;
            const step = 0.5 - 0.5 * Math.cos(stride * 2);
            sprite.x = x;
            sprite.y = y - step * (isHeavy ? 0.45 : 1.45);
            sprite.rotation = 0;
            const stretch = isHeavy ? 0.01 : 0.028;
            sprite.scale.set(
              baseScaleX * (1 - (step - 0.5) * stretch * 0.7),
              baseScaleY * (1 + (step - 0.5) * stretch)
            );
          } else if (fighting && animateMotion) {
            // Staggered forward melee step (golden-ratio phase so soldiers strike naturally, not in lockstep).
            const phase = (now / 540 + i * 0.6180339) % 1;
            const strike = phase < 0.42 ? Math.sin((phase / 0.42) * Math.PI) : 0;
            if (isHeavy) {
              sprite.x = x - strike * 1.3;
              sprite.y = y;
              sprite.scale.set(baseScaleX * (1 - strike * 0.02), baseScaleY * (1 + strike * 0.02));
            } else {
              sprite.x = x + strike * 2.8;
              sprite.y = y - strike * 0.6;
              sprite.scale.set(baseScaleX * (1 + strike * 0.025), baseScaleY * (1 - strike * 0.018));
            }
            sprite.rotation = 0;
          } else {
            // Calm, grounded idle breathing
            const breath = animateMotion && !isHeavy ? Math.sin(now / 1250 + i * 0.75) * 0.012 : 0;
            sprite.x = x;
            sprite.y = y;
            sprite.rotation = 0;
            sprite.scale.set(baseScaleX * (1 - breath * 0.5), baseScaleY * (1 + breath));
          }
          sprite.tint = flashActive ? 0xffd2be : 0xffffff;
        });
        if (node.party && !node.party.destroyed) {
          // Keep the formation container grounded so shadows and banner poles never hop off the earth.
          node.party.x = 0;
          node.party.y = node.partyY ?? 0;
        }
        if (animateMotion) {
          node.flags?.forEach((flag, i) => {
            if (!flag.destroyed) {
              flag.scale.x = .95 + Math.sin(now / 520 + i * .75) * .05;
              flag.skew.y = Math.sin(now / 460 + i * .9) * .04;
            }
          });
        }
        if (node.dust && !node.dust.destroyed) node.dust.clear();
        if (node.dustPuffs) {
          const dir = (node.party?.scale.x ?? 1) < 0 ? -1 : 1;
          const tint = node.dustTint ?? 0xdac48e;
          node.dustPuffs.forEach((puff, i) => {
            if (puff.destroyed) return;
            if (node.marching && animateMotion) {
              const phase = (now / 1150 + i / node.dustPuffs!.length) % 1;
              puff.visible = true;
              puff.tint = tint;
              puff.position.set(-dir * (8 + phase * 24), 7 + (i % 2 === 0 ? -2 : 3) - phase * 4);
              const sc = 0.20 + phase * 0.36;
              puff.scale.set(sc * 1.25, sc * 0.85);
              puff.alpha = Math.sin(phase * Math.PI) * 0.34;
            } else {
              puff.visible = false;
            }
          });
        }
      }
      for (const ms of this.movingSettlements.values()) {
        if (ms.root.destroyed) continue;
        const duration = Math.max(250, ms.duration);
        let t = (now - ms.at) / duration;
        if (t > 1) t = 1 + Math.min(0.4, t - 1);
        let nx = ms.from.x + (ms.to.x - ms.from.x) * t;
        let ny = ms.from.y + (ms.to.y - ms.from.y) * t;
        if (t > 1 && ms.dest) {
          const dx = ms.to.x - ms.from.x, dy = ms.to.y - ms.from.y;
          const remainX = ms.dest.x - ms.to.x, remainY = ms.dest.y - ms.to.y;
          if (dx * remainX + dy * remainY <= 0) {
            nx = ms.to.x; ny = ms.to.y;
          } else {
            const maxOvershoot = Math.hypot(remainX, remainY);
            const curOvershoot = Math.hypot(nx - ms.to.x, ny - ms.to.y);
            if (curOvershoot > maxOvershoot && curOvershoot > 0.001) {
              const ratio = maxOvershoot / curOvershoot;
              nx = ms.to.x + (nx - ms.to.x) * ratio;
              ny = ms.to.y + (ny - ms.to.y) * ratio;
            }
          }
        }
        ms.root.position.set(nx, ny);
        ms.root.zIndex = ny;
        if (!ms.plate.destroyed) ms.plate.position.set(nx, ny);
        const dir = ms.dest ? (ms.dest.x < nx ? -1 : 1) : 1;
        ms.wagons.forEach(({ sprite, baseY }, i) => {
          if (!sprite.destroyed) {
            sprite.y = baseY + (ms.moving && !this.reduced && !document.hidden ? Math.sin(now / 150 + i * 0.9) * 1.4 : 0);
            sprite.scale.x = Math.abs(sprite.scale.x) * dir;
          }
        });
        if (!ms.dust.destroyed) {
          ms.dust.clear();
          if (ms.moving && !this.reduced && !document.hidden) {
            for (let i = 0; i < 4; i++) {
              const phase = (now / 1200 + i / 4) % 1;
              ms.dust.ellipse(-dir * phase * 28, 12 + phase * 6, 4 + phase * 8, 2 + phase * 4).fill({ color: 0xdac48e, alpha: (1 - phase) * .25 });
            }
          }
        }
      }
      if (!this.reduced && !document.hidden && this.host.clientWidth>0) {
        this.landscape?.animate(now);
        this.smoke.forEach(({sprite,origin,phase})=>{
          if (!sprite.destroyed) {
            const progress=(now/4200+phase)%1;sprite.position.set(origin.x+progress*13,origin.y-progress*29);sprite.scale.set(.5+progress);sprite.alpha=Math.sin(progress*Math.PI)*.19;
          }
        });
        this.oasisRipples.forEach((ripple,i)=>{
          if (!ripple.destroyed) {
            const phase=(now/3600+i*.27)%1;
            const glint = Math.max(0, Math.sin(now / 520 + i * 2.1));
            ripple.clear()
              .ellipse(0, 0, 5 + phase * 15, 2.2 + phase * 6.5).stroke({ color: 0xe3f8ea, width: 1.2, alpha: Math.sin(phase * Math.PI) * .36 });
            if (glint > 0.4) {
              const ga = (glint - 0.4) * 1.1;
              ripple.circle(-7 + (i % 3) * 6, -2 + (i % 2) * 3, 1.5).fill({ color: 0xfffce3, alpha: ga * 0.78 });
              ripple.circle(9 - (i % 2) * 5, 2, 1.2).fill({ color: 0xd8f8ff, alpha: ga * 0.65 });
            }
          }
        });
        this.effects.forEach((effect, i) => { if (!effect.destroyed) effect.scale.set(1 + Math.sin(now / 160 + i) * .12); });
        this.flags.forEach((flag, i) => {
          if (!flag.destroyed) {
            flag.scale.x = .94 + Math.sin(now / 440 + i) * .07;
            flag.skew.y = Math.sin(now / 380 + i * 1.1) * .055;
          }
        });
        this.clouds.forEach((cloud, i) => { if (!cloud.destroyed) { cloud.x += .04 + i * .01; if (cloud.x > this.host.clientWidth + 50) cloud.x = -50; } });
      }
      if(!document.hidden)for(const fire of this.burningVillages.values())fire.animate(now,this.reduced);
      if(!document.hidden)for(const fire of this.burningOases.values())fire.animate(now,this.reduced);
      if(!document.hidden)for(const smoke of this.smokingVillages.values())smoke.animate(now,this.reduced);
      if(!document.hidden)for(const smoke of this.smokingOases.values())smoke.animate(now,this.reduced);
      for(const clash of this.clashes.values()){
        this.positionClash(clash);
        if(!document.hidden && !clash.effect.root.destroyed)clash.effect.animate(now,this.reduced);
      }
      if(this.reduced){this.smoke.forEach(({sprite})=>{ if (!sprite.destroyed) sprite.alpha=0; });}
      for(const effect of [...this.celebrations]){
        if (effect.root.destroyed) { this.celebrations.splice(this.celebrations.indexOf(effect),1); continue; }
        const progress=(now-effect.at)/2100;
        if(progress>=1){effect.root.destroy(WorldMap.DESTROY_OPTS);this.celebrations.splice(this.celebrations.indexOf(effect),1);continue;}
        effect.root.alpha=Math.min(1,(1-progress)*3);effect.caption.y = -145 - (this.reduced ? 0 : progress * 30);
        effect.caption.scale.set(Math.min(2, Math.max(1, .8 / this.scale)));
        drawUpgrade(effect.ring, progress, this.reduced);
      }
      for (const loss of [...this.losses]) {
        if (loss.root.destroyed) { this.losses.splice(this.losses.indexOf(loss), 1); continue; }
        const elapsed = now - loss.at;
        const progress = elapsed / loss.duration;
        if (progress >= 1) {
          loss.root.destroy(WorldMap.DESTROY_OPTS);
          this.losses.splice(this.losses.indexOf(loss), 1);
          continue;
        }
        let scale = 1.0;
        if (elapsed < 120) {
          scale = 0.75 + (elapsed / 120) * 0.5;
        } else if (elapsed < 240) {
          scale = 1.25 - ((elapsed - 120) / 120) * 0.25;
        }
        loss.root.scale.set(scale);

        const floatOffset = this.reduced ? 10 : 40 * Math.pow(Math.min(1, progress), 0.7);
        const armyNode = loss.targetArmyId ? this.resolveMovingNode(loss.targetArmyId) : null;
        const baseX = (armyNode && !armyNode.root.destroyed ? armyNode.root.x : loss.startX) + loss.jitterX;
        const baseY = (armyNode && !armyNode.root.destroyed ? armyNode.root.y - 38 : loss.startY) - floatOffset;
        loss.root.position.set(baseX, baseY);
        loss.root.alpha = progress < 0.6 ? 1 : Math.max(0, 1 - (progress - 0.6) / 0.4);
      }
      this.selection.clear();
      this.lobbyRings.clear();
      const pulse = this.reduced ? .5 : .5 + .5 * Math.sin(now / 310);
      const drawnSelected = new Set<string>();
      const drawArmyRing = (armyId: string, color: number) => {
        const moving = this.resolveMovingNode(armyId);
        if (!moving || moving.root.destroyed) return;
        const hostId = this.mergedHostByEntityId.get(armyId) ?? armyId;
        if (drawnSelected.has(hostId)) return;
        drawnSelected.add(hostId);
        drawnSelected.add(armyId);
        const pos = { x: moving.root.x, y: moving.root.y };
        if (moving.party && !moving.party.destroyed) {
          try {
            const bounds = moving.party.getLocalBounds(), w = bounds.width * moving.root.scale.x, d = Math.max(18, (bounds.height - 35) * moving.root.scale.y);
            drawFocus(this.selection, pos.x, pos.y - d / 2 + 12, w / 2 + 7, d / 2 + 13, color, pulse);
            return;
          } catch { /* fallback below */ }
        }
        drawFocus(this.selection, pos.x, pos.y + 5, 26, 14, color, pulse);
      };
      for (const armyId of this.selectedArmyIds) drawArmyRing(armyId, 0x56f09b);
      if (this.isLobby) {
        const invScale = Math.min(2.6, Math.max(1, 0.65 / Math.max(0.1, this.scale)));
        const drawSelectablePulse = (pt: Point, idx: number, isHovered: boolean) => {
          const baseColor = isHovered ? 0x6ef7b2 : 0xffe07a;
          const brightColor = isHovered ? 0xd4ffea : 0xfff7cc;
          if (this.reduced) {
            this.lobbyRings
              .ellipse(pt.x, pt.y + 10, 94, 48)
              .fill({ color: baseColor, alpha: isHovered ? 0.24 : 0.14 })
              .stroke({ color: baseColor, width: 3 * invScale, alpha: isHovered ? 0.95 : 0.85 });
            return;
          }
          const phase = idx * 0.45;
          const breathe = 0.5 + 0.5 * Math.sin(now / 420 + phase);
          const rx1 = 78 + breathe * 42;
          const ry1 = 39 + breathe * 21;
          const breathe2 = 0.5 + 0.5 * Math.sin(now / 420 + phase + Math.PI * 0.65);
          const rx2 = 64 + breathe2 * 30;
          const ry2 = 32 + breathe2 * 15;
          this.lobbyRings
            .ellipse(pt.x, pt.y + 10, rx1, ry1)
            .fill({ color: baseColor, alpha: (isHovered ? 0.22 : 0.1) + breathe * (isHovered ? 0.16 : 0.1) })
            .stroke({ color: baseColor, width: (isHovered ? 4.2 : 3.1) * invScale, alpha: (isHovered ? 0.72 : 0.48) + breathe * 0.48 });
          this.lobbyRings
            .ellipse(pt.x, pt.y + 10, rx2, ry2)
            .stroke({ color: brightColor, width: (isHovered ? 2.6 : 1.9) * invScale, alpha: 0.3 + breathe2 * 0.6 });
        };

        let pulseIndex = 0;
        for (const pl of this.players) {
          if (!pl.position) continue;
          const pt = project(pl.position);
          if (pl.id === this.viewer) {
            const mePulse = this.reduced ? 0.5 : 0.5 + 0.5 * Math.sin(now / 520);
            this.lobbyRings
              .ellipse(pt.x, pt.y + 10, 92 + mePulse * 20, 46 + mePulse * 10)
              .fill({ color: 0xffe48a, alpha: 0.12 + mePulse * 0.1 })
              .stroke({ color: 0xffe48a, width: 3 * invScale, alpha: 0.45 + mePulse * 0.48 })
              .ellipse(pt.x, pt.y + 10, 82, 41)
              .stroke({ color: 0xe7c673, width: 3.6 * invScale, alpha: 0.95 })
              .ellipse(pt.x, pt.y + 10, 72, 36)
              .stroke({ color: 0xfff5c2, width: 1.7 * invScale, alpha: 0.9 });
          } else if (pl.isBot) {
            const pickId = pl.villageId ?? pl.id;
            drawSelectablePulse(pt, pulseIndex++, this.hovered?.id === pickId);
          }
        }
        for (const spot of this.lobbyOpenSpots) {
          const pt = project(spot.position);
          drawSelectablePulse(pt, pulseIndex++, this.hovered?.id === `slot:${spot.slot}`);
        }
      }
      const settlementPos = (villageId: string, fallback: Point): Point => {
        const ms = this.movingSettlements.get(villageId);
        return ms && !ms.root.destroyed ? { x: ms.root.x, y: ms.root.y } : project(fallback);
      };
      for (const vid of this.selectedHomeVillageIds) {
        const p = this.players.find(pl => pl.villageId === vid)?.position;
        if (p) {
          const pt = settlementPos(vid, p);
          drawnSelected.add(vid);
          drawFocus(this.selection, pt.x, pt.y + 5, 104, 43, 0x56f09b, pulse);
        }
      }
      if (!this.isLobby && this.selected && !drawnSelected.has(this.selected.id) && !drawnSelected.has(this.mergedHostByEntityId.get(this.selected.id) ?? '')) {
        const isMobileEntity = this.selected.kind === "army" || this.selected.kind === "convoy";
        const moving = this.resolveMovingNode(this.selected.id);
        const position = isMobileEntity
          ? (moving && !moving.root.destroyed ? { x: moving.root.x, y: moving.root.y } : null)
          : this.selected.kind === "village" && this.selected.position
            ? settlementPos(this.selected.id, this.selected.position)
            : this.selected.position ? project(this.selected.position) : null;
        if (position) {
          if(moving?.party && !moving.party.destroyed){
            try {
              const bounds=moving.party.getLocalBounds(),width=bounds.width*moving.root.scale.x,depth=Math.max(18,(bounds.height-35)*moving.root.scale.y);
              drawFocus(this.selection, position.x,position.y-depth/2+12,width/2+6,depth/2+12, 0xfff8d1, pulse);
            } catch {
              drawFocus(this.selection, position.x, position.y + 5, 24, 13, 0xfff8d1, pulse);
            }
          } else if (this.selected.kind !== 'oasis') {
            const large = this.selected.kind === "village" || this.selected.kind === "castle";
            drawFocus(this.selection, position.x, position.y + 5, large ? 104 : 24, large ? 43 : 13, 0xfff8d1, pulse);
          }
        }
      }
      // Show a clean ground highlight ring beneath an army or convoy ONLY while hovered by the pointer.
      if (!this.isLobby && this.hovered && (this.hovered.kind === "army" || this.hovered.kind === "convoy") && !drawnSelected.has(this.hovered.id) && !drawnSelected.has(this.mergedHostByEntityId.get(this.hovered.id) ?? '') && this.selected?.id !== this.hovered.id) {
        const hoverMoving = this.resolveMovingNode(this.hovered.id);
        if (hoverMoving && !hoverMoving.root.destroyed) {
          const pos = { x: hoverMoving.root.x, y: hoverMoving.root.y };
          const ownerColor = this.hovered.ownerId ? this.colorFor(this.hovered.ownerId) : 0xffe8a3;
          if (hoverMoving.party && !hoverMoving.party.destroyed) {
            try {
              const bounds = hoverMoving.party.getLocalBounds(), w = bounds.width * hoverMoving.root.scale.x, d = Math.max(18, (bounds.height - 35) * hoverMoving.root.scale.y);
              this.selection.ellipse(pos.x, pos.y - d / 2 + 12, w / 2 + 6, d / 2 + 12)
                .fill({ color: ownerColor, alpha: 0.14 })
                .stroke({ color: 0xffe8a3, width: 2.2, alpha: 0.88 });
            } catch {
              this.selection.ellipse(pos.x, pos.y + 5, 26, 14)
                .fill({ color: ownerColor, alpha: 0.14 })
                .stroke({ color: 0xffe8a3, width: 2.2, alpha: 0.88 });
            }
          } else {
            this.selection.ellipse(pos.x, pos.y + 5, 26, 14)
              .fill({ color: ownerColor, alpha: 0.14 })
              .stroke({ color: 0xffe8a3, width: 2.2, alpha: 0.88 });
          }
        }
      }
      // Draw visual village <-> attached oasis ownership links when hovering or selecting ANY village or owned oasis
      if (!this.isLobby && this.last?.world) {
        const focusTarget = (this.hovered && (this.hovered.kind === "village" || this.hovered.kind === "oasis"))
          ? this.hovered
          : (this.selected && (this.selected.kind === "village" || this.selected.kind === "oasis"))
            ? this.selected
            : null;
        const drawSelectionLink = (from: Point, to: Point, color: number) => {
          const dx = to.x - from.x, dy = to.y - from.y;
          const dist = Math.hypot(dx, dy);
          if (dist < 10) return;
          const steps = Math.max(1, Math.floor(dist / 22));
          for (let s = 0; s < steps; s++) {
            const t0 = s / steps;
            const t1 = Math.min(1, (s + 0.55) / steps);
            this.selection.moveTo(from.x + dx * t0, from.y + dy * t0)
              .lineTo(from.x + dx * t1, from.y + dy * t1)
              .stroke({ color, width: 2.6, alpha: 0.85 });
          }
        };
        if (focusTarget?.kind === "village") {
          const vSettlement = this.last.world.warfare?.settlements.find(s => s.id === focusTarget.id && !s.ruined);
          if (vSettlement) {
            const vPt = settlementPos(vSettlement.id, vSettlement.position);
            const linkColor = this.colorFor(vSettlement.ownerId);
            for (const o of this.last.world.oases) {
              if (o.villageId === vSettlement.id && o.ownerId === vSettlement.ownerId && (o.burnedRemainingSeconds ?? 0) <= 0) {
                const oPt = project(o.position);
                drawSelectionLink(vPt, oPt, linkColor);
                this.selection.ellipse(oPt.x, oPt.y + 8, 66, 30).stroke({ color: 0xf6d365, width: 3, alpha: 0.9 });
                this.selection.ellipse(oPt.x, oPt.y + 8, 72, 34).stroke({ color: linkColor, width: 2, alpha: 0.75 });
              }
            }
          }
        } else if (focusTarget?.kind === "oasis") {
          const o = this.last.world.oases.find(x => x.id === focusTarget.id);
          if (o?.ownerId && o.villageId && (o.burnedRemainingSeconds ?? 0) <= 0) {
            const vSettlement = this.last.world.warfare?.settlements.find(s => s.id === o.villageId && !s.ruined);
            if (vSettlement) {
              const oPt = project(o.position);
              const vPt = settlementPos(vSettlement.id, vSettlement.position);
              const linkColor = this.colorFor(o.ownerId);
              drawSelectionLink(oPt, vPt, linkColor);
              this.selection.ellipse(vPt.x, vPt.y + 6, 84, 42).stroke({ color: 0xf6d365, width: 3, alpha: 0.88 });
              this.selection.ellipse(vPt.x, vPt.y + 6, 90, 46).stroke({ color: linkColor, width: 2, alpha: 0.7 });
            }
          }
        }
      }
      if (this.tutorialBeacon) {
        const moving = this.tutorialBeacon.id ? this.resolveMovingNode(this.tutorialBeacon.id) : undefined;
        const pos = moving && !moving.root.destroyed
          ? { x: moving.root.x, y: moving.root.y }
          : this.tutorialBeacon.position ? project(this.tutorialBeacon.position) : null;
        if (pos) {
          const wave = this.reduced ? .5 : (now / 1100) % 1;
          const rx = 56 + wave * 34;
          const ry = 28 + wave * 17;
          this.selection.ellipse(pos.x, pos.y + 4, 62, 31).stroke({ color: 0xf6d365, width: 3.5, alpha: 0.9 });
          this.selection.ellipse(pos.x, pos.y + 4, rx, ry).stroke({ color: 0xfff3b0, width: 2.5, alpha: Math.max(0.1, 1 - wave) });
        }
      }
    } catch (err) {
      console.error("Map animate error:", err);
    }
  }
  private resolveAtClient(clientX: number, clientY: number): MapSelection {
    const rect = this.app.canvas.getBoundingClientRect();
    const p = this.world.toLocal({ x: clientX - rect.left, y: clientY - rect.top });
    let target = this.pickAt(p);
    target ??= { id: "ground", kind: "ground", name: "Open meadow", position: { x: Math.round(Math.max(45, Math.min(4455, p.x))), y: Math.round(Math.max(45, Math.min(4455, p.y / .65))) } };
    if (target.kind === 'ground') target.name = (biomeAt(this.last?.world?.regions ?? [], target.position)?.kind ?? 'Meadow');
    return target;
  }
  private pickAt(p: Point): MapSelection | undefined {
    let selected: MapSelection | undefined, best = 1;
    for (const pick of this.picks) {
      const moving = this.resolveMovingNode(pick.id);
      const point = (moving && !moving.root.destroyed) ? moving.root.position : pick.position ? project(pick.position) : null;
      if (!point) continue;
      const dx = p.x - point.x, dy = p.y - point.y;
      let score = Math.hypot(dx, dy) / 42;
      if (pick.kind === 'army' || pick.kind === 'convoy') {
        score = Math.min(score, Math.hypot(dx / 46, (dy - 10) / 48));
      }
      if(moving?.party && !moving.party.destroyed){
        try {
          const local=moving.party.toLocal(p,this.world),bounds=moving.party.getLocalBounds();
          score=Math.min(score,Math.max(Math.abs(local.x-bounds.x-bounds.width/2)/(bounds.width/2+9),Math.abs(local.y-bounds.y-bounds.height/2)/(bounds.height/2+9)));
        } catch { /* ignore unmeasurable or destroyed party */ }
      }
      if ((pick.kind === 'army' || pick.kind === 'convoy') && score < 1) {
        score *= 0.85;
      }
      if (pick.kind === 'village') score = Math.min(Math.hypot(dx / 76, (dy + 28) / 88), Math.hypot(dx / 84, (dy - 58) / 26));
      if (pick.kind === 'castle') score = Math.min(Math.hypot(dx / 92, (dy + 35) / 108), Math.hypot(dx / 88, (dy - 74) / 28));
      if (pick.kind === 'oasis') {
        const marker = this.oasisMarkers.get(pick.id);
        score = Math.min(Math.hypot(dx / 68, (dy + 30) / 88), Math.hypot(dx - 48, dy - 14) / (18 * (marker?.badge.scale.x ?? 1)));
        if (marker?.plate.visible && Math.abs(dx) <= 58 && dy >= 46 && dy <= 70) score = Math.min(score, .8);
      }
      if(pick.kind==='battle')score=Math.hypot(dx,dy)<28?-1:Infinity;
      if (score < best) { best = score; selected = pick; }
    }
    return selected;
  }
  triggerRightClick(clientX: number, clientY: number) {
    if (!this.rightClickHandler) return;
    const target = this.resolveAtClient(clientX, clientY);
    this.rightClickHandler(target, { x: clientX, y: clientY });
  }
  private pruneStaleTouchPointers() {
    const cutoff = performance.now() - 3500;
    for (const [id, pt] of this.activeTouchPointers) {
      if (pt.at < cutoff) this.activeTouchPointers.delete(id);
    }
    if (this.activeTouchPointers.size < 2) this.pinch = null;
  }
  private releaseTouchPointer(pointerId: number) {
    if (!this.activeTouchPointers.delete(pointerId)) return;
    if (this.pinch && this.activeTouchPointers.size < 2) {
      this.pinch = null;
      this.suppressTapUntil = performance.now() + 260;
    }
  }
  private clearAllTouchGestures() {
    this.activeTouchPointers.clear();
    this.pinch = null;
    if (this.dragging?.longPressTimer) window.clearTimeout(this.dragging.longPressTimer);
    this.dragging = null;
  }
  private beginPinch(canvas: HTMLCanvasElement) {
    this.pruneStaleTouchPointers();
    const pts = [...this.activeTouchPointers.values()];
    if (pts.length < 2) return;
    const [a, b] = pts;
    const dist = Math.hypot(b!.x - a!.x, b!.y - a!.y);
    if (dist < 14) return;
    const rect = canvas.getBoundingClientRect();
    const cx = (a!.x + b!.x) / 2 - rect.left;
    const cy = (a!.y + b!.y) / 2 - rect.top;
    if (this.dragging?.longPressTimer) window.clearTimeout(this.dragging.longPressTimer);
    if (this.dragging) {
      try { if (canvas.hasPointerCapture(this.dragging.pointerId)) canvas.releasePointerCapture(this.dragging.pointerId); } catch { /* ignore */ }
      this.dragging = null;
    }
    this.pinch = {
      startDist: Math.max(14, dist),
      startZoom: this.zoomFactor,
      anchorWorld: this.world.toLocal({ x: cx, y: cy })
    };
    this.hoverHandler?.(null, null);
  }
  private updatePinch(canvas: HTMLCanvasElement) {
    this.pruneStaleTouchPointers();
    if (!this.pinch || this.activeTouchPointers.size < 2) return;
    const [a, b] = [...this.activeTouchPointers.values()];
    const dist = Math.hypot(b!.x - a!.x, b!.y - a!.y);
    const rect = canvas.getBoundingClientRect();
    const cx = (a!.x + b!.x) / 2 - rect.left;
    const cy = (a!.y + b!.y) / 2 - rect.top;
    const width = this.host.clientWidth, height = this.host.clientHeight;
    if (width < 1 || height < 1) return;
    const bottom = Number.parseFloat(getComputedStyle(document.documentElement).getPropertyValue('--command-height')) || 220;
    const topPad = height < 540 ? 48 : 105;
    const available = Math.max(120, height - topPad - bottom - (height < 540 ? 10 : 25));
    const baseScale = Math.min(Math.max(120, width - 60) / 4500, available / 2925);
    const nextZoom = Math.max(.55, Math.min(8, this.pinch.startZoom * (dist / this.pinch.startDist)));
    this.zoomFactor = nextZoom;
    this.scale = baseScale * this.zoomFactor;
    this.pan.x = Math.max(-8500, Math.min(8500, cx - this.pinch.anchorWorld.x * this.scale - (width - 4500 * this.scale) / 2));
    this.pan.y = Math.max(-5800, Math.min(5800, cy - this.pinch.anchorWorld.y * this.scale - (this.viewportCenterY - 1462.5 * this.scale)));
    this.world.scale.set(this.scale);
    this.world.position.set((width - 4500 * this.scale) / 2 + this.pan.x, this.viewportCenterY - 1462.5 * this.scale + this.pan.y);
    this.updateDetail();
    this.cameraMoveHandler?.();
  }
  private bind() {
    const canvas = this.app.canvas;
    canvas.style.touchAction = "none";
    canvas.addEventListener("contextmenu", event => {
      event.preventDefault();
      try {
        this.triggerRightClick(event.clientX, event.clientY);
      } catch (err) {
        console.error("Contextmenu error:", err);
      }
    });
    // Global touch/pointer guards prevent ghost pointers, stuck mouse drags, and phantom long-presses when lifting over HUD or outside canvas.
    const cancelOffCanvasDrag = (pointerId: number) => {
      if (!this.dragging || this.dragging.pointerId !== pointerId) return;
      if (this.dragging.longPressTimer) window.clearTimeout(this.dragging.longPressTimer);
      this.dragging = null;
      try { if (canvas.hasPointerCapture(pointerId)) canvas.releasePointerCapture(pointerId); } catch { /* ignore */ }
      canvas.style.cursor = this.hovered ? 'pointer' : 'grab';
    };
    window.addEventListener("pointerup", event => {
      if (event.target === canvas) return;
      if (event.pointerType === "touch") this.releaseTouchPointer(event.pointerId);
      cancelOffCanvasDrag(event.pointerId);
    }, true);
    window.addEventListener("pointercancel", event => {
      if (event.target === canvas) return;
      if (event.pointerType === "touch") this.releaseTouchPointer(event.pointerId);
      cancelOffCanvasDrag(event.pointerId);
    }, true);
    window.addEventListener("touchend", event => {
      if (event.target === canvas) return;
      if (event.touches.length === 0) {
        this.clearAllTouchGestures();
        this.suppressTapUntil = performance.now() + 260;
      } else if (event.touches.length < 2 && this.pinch) {
        this.pinch = null;
        this.suppressTapUntil = performance.now() + 260;
      }
    }, { passive: true, capture: true });
    window.addEventListener("touchcancel", () => {
      this.clearAllTouchGestures();
    }, { passive: true, capture: true });
    window.addEventListener("blur", () => this.clearAllTouchGestures());
    document.addEventListener("visibilitychange", () => {
      if (document.hidden) this.clearAllTouchGestures();
    });
    canvas.addEventListener("lostpointercapture", event => {
      if (event.pointerType === "touch") this.releaseTouchPointer(event.pointerId);
    });
    canvas.addEventListener("pointerdown", event => {
      this.flight = undefined;
      if (event.pointerType === "touch") {
        this.pruneStaleTouchPointers();
        this.activeTouchPointers.set(event.pointerId, { x: event.clientX, y: event.clientY, at: performance.now() });
        if (this.activeTouchPointers.size >= 2) {
          this.beginPinch(canvas);
          return;
        }
      }
      if (event.button !== 0) return;
      if (this.dragging?.longPressTimer) window.clearTimeout(this.dragging.longPressTimer);
      const startX = event.clientX, startY = event.clientY, pointerId = event.pointerId;
      const longPressTimer = event.pointerType === "touch"
        ? window.setTimeout(() => {
            if (this.pinch || !this.dragging || this.dragging.pointerId !== pointerId || this.dragging.moved) return;
            this.dragging.longPressed = true;
            try { navigator.vibrate?.(18); } catch { /* Optional haptic */ }
            try { this.triggerRightClick(startX, startY); } catch (err) { console.error("Long-press error:", err); }
          }, 420)
        : 0;
      this.dragging = { x: startX, y: startY, panX: this.pan.x, panY: this.pan.y, moved: false, pointerId, longPressTimer, longPressed: false };
    });
    canvas.addEventListener("pointermove", event => {
      try {
        if (event.pointerType === "touch" && this.activeTouchPointers.has(event.pointerId)) {
          this.activeTouchPointers.set(event.pointerId, { x: event.clientX, y: event.clientY, at: performance.now() });
          if (this.pinch && this.activeTouchPointers.size >= 2) {
            this.updatePinch(canvas);
            return;
          }
          if (!this.pinch && this.activeTouchPointers.size >= 2) {
            this.beginPinch(canvas);
            return;
          }
        }
        const rect = canvas.getBoundingClientRect(), p = this.world.toLocal({x:event.clientX-rect.left,y:event.clientY-rect.top});
        const target = this.pickAt(p) ?? null;
        const hover = target ? this.resolveMovingNode(target.id) : undefined;
        if(hover?.artworkKey)canvas.dataset.unit=hover.artworkKey.split('|')[0]?.split(',')[0]??'';else delete canvas.dataset.unit;
        if (target?.id !== this.hovered?.id) { this.hovered = target; this.updateDetail(); }
        canvas.style.cursor = this.dragging?.moved ? 'grabbing' : target ? 'pointer' : 'grab';
        if (!this.dragging) {
          this.hoverHandler?.(target ?? this.resolveAtClient(event.clientX, event.clientY), { x: event.clientX, y: event.clientY });
          return;
        }
        if (event.pointerId !== this.dragging.pointerId) return;
        if (event.pointerType === "mouse" && (event.buttons & 1) === 0) {
          cancelOffCanvasDrag(event.pointerId);
          return;
        }
        const dx = event.clientX - this.dragging.x, dy = event.clientY - this.dragging.y;
        if (!this.dragging.moved && Math.hypot(dx, dy) > 14) {
          this.dragging.moved = true;
          if (this.dragging.longPressTimer) {
            window.clearTimeout(this.dragging.longPressTimer);
            this.dragging.longPressTimer = 0;
          }
          try {
            canvas.setPointerCapture(this.dragging.pointerId);
          } catch { /* ignore */ }
        }
        if (this.dragging.moved) {
          this.hoverHandler?.(null, null);
          this.cameraMoveHandler?.();
          this.pan.x = Math.max(-8500, Math.min(8500, this.dragging.panX + dx)); this.pan.y = Math.max(-5800, Math.min(5800, this.dragging.panY + dy));
          this.world.position.set((this.host.clientWidth - 4500 * this.scale) / 2 + this.pan.x, this.viewportCenterY - 1462.5 * this.scale + this.pan.y);
        }
      } catch (err) {
        console.error("Pointermove error:", err);
      }
    });
    canvas.addEventListener("pointerup", event => {
      const wasPinching = !!this.pinch;
      if (event.pointerType === "touch") {
        this.releaseTouchPointer(event.pointerId);
        if (wasPinching) return;
      }
      if (!this.dragging || event.pointerId !== this.dragging.pointerId) return;
      if (this.dragging.longPressTimer) {
        window.clearTimeout(this.dragging.longPressTimer);
        this.dragging.longPressTimer = 0;
      }
      try {
        if (event.button === 0 && !this.dragging.moved && !this.dragging.longPressed && performance.now() > this.suppressTapUntil) {
          const selected = this.resolveAtClient(event.clientX, event.clientY);
          const isMultiMod = event.ctrlKey || event.metaKey || event.shiftKey;
          if (!isMultiMod) { this.selected = selected; this.updateDetail(); }
          this.onSelect(selected, { ctrl: event.ctrlKey || event.metaKey, shift: event.shiftKey, client: { x: event.clientX, y: event.clientY } });
        }
      } catch (err) {
        console.error("Pointerup error:", err);
      } finally {
        const dragPointerId = this.dragging.pointerId;
        this.dragging = null;
        try {
          if (canvas.hasPointerCapture(dragPointerId)) canvas.releasePointerCapture(dragPointerId);
        } catch { /* ignore */ }
        canvas.style.cursor = this.hovered ? 'pointer' : 'grab';
      }
    });
    canvas.addEventListener("pointercancel", event => {
      if (event.pointerType === "touch") this.releaseTouchPointer(event.pointerId);
      if (this.dragging?.longPressTimer) window.clearTimeout(this.dragging.longPressTimer);
      this.dragging = null;
      this.hoverHandler?.(null, null);
    });
    canvas.addEventListener("pointerleave", () => { this.hovered = null; delete canvas.dataset.unit; this.updateDetail(); this.hoverHandler?.(null, null); });
    canvas.addEventListener("wheel", event => { event.preventDefault(); this.zoom(event.deltaY > 0 ? -.12 : .12); }, { passive: false });
    canvas.addEventListener("keydown", event => {
      if (["+", "="].includes(event.key)) this.zoom(.2);
      else if (event.key === "-") this.zoom(-.2);
      else if (event.key === "Home") this.home();
      else if (event.key.startsWith("Arrow")) { this.flight = undefined; this.pan.x += event.key === "ArrowLeft" ? 25 : event.key === "ArrowRight" ? -25 : 0; this.pan.y += event.key === "ArrowUp" ? 25 : event.key === "ArrowDown" ? -25 : 0; this.applyCamera(); this.cameraMoveHandler?.(); }
      else return;
      event.preventDefault();
    });
  }
}
