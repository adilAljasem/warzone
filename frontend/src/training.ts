import { HubConnectionBuilder, HubConnectionState, LogLevel } from "@microsoft/signalr";
import { currentLanguage } from "./locale";
import "./training.css";

interface Settings { name: string; count: number; speed: number; threads: number; device: number; dedicated: boolean; autoTune: boolean }
interface WorkerNode {
    settings: Settings;
    online: boolean;
    target: number;
    assigned: number;
    lastHour: number;
    lastMinute: number;
    completed: number;
    metrics: {
        devices: { name: string; speedup: number; backend: string }[];
        profile: { threadLimit: number; peakThreads: number; averageThreads: number; protected: boolean;
            stepsPerSecond: number; pollMs: number; queueMs: number; gpuWaitMs: number; gcPauseMsPerSecond: number;
            allocatedMiBPerSecond: number; collections: number; pendingResults: number } | null;
        device: number; cores: number; active: number; speed: number; minutes: number;
        cpu: number; memoryMb: number; economy: number; world: number; bots: number; spatial: number;
        gpu: { percent: number; usedMiB: number; totalMiB: number } | null;
        batch: { pairsPerSecond: number; batchesPerSecond: number; roomsPerBatch: number; milliseconds: number } | null;
        openClIssue: string | null; warning: string | null; gpuBatches: number;
    };
}
interface Score { wins: number; games: number; draws: number; averageScoreGap: number }
interface TribeScore { games: number; wins: number; draws: number; gap: number }
interface Trial { id: number; baseline: Score; validation: Score | null; confirmation: Score | null; method: string; focusTribe?: number | null }
interface Status {
    failed: boolean;
    nodes: WorkerNode[];
    activeTrials: number[];
    promotionsToday: number;
    progress: {
        generation: number; championGeneration: number; championBaselineWins: number | null;
        completed: number; promotions: number; trials: Trial[];
        elites: Trial[]; previous: { id: number; baselineWins: number|null }[];
        sincePromotion: number; tribeTotals: TribeScore[]|null; championTribes: TribeScore[]|null;
        methods: Record<string,{finished:number;qualified:number;promoted:number}>;
        champion: Record<string,Record<string,number> & {tactics: Record<string,number|null>|null}>;
        history: { candidates: number; best: number; generation: number; baselineWins: number; baselineGames?: number; championWins: number | null; validationGames?: number | null; confirmationWins: number|null; confirmationGames?: number | null; promoted: boolean; method?: string; focusTribe?: number | null }[];
        benchmarks?: { evaluationVersion?: number; generation: number; baselineWins: number; baselineGames?: number }[];
    };
}

const ar = currentLanguage() === "ar";
const l = (arabic: string, english: string) => ar ? arabic : english;
document.documentElement.lang = ar ? "ar" : "en";
document.documentElement.dir = ar ? "rtl" : "ltr";
const main = document.querySelector("main")!;
const message = document.querySelector<HTMLElement>("#message")!;
const connection = new HubConnectionBuilder().withUrl("/game").configureLogging(LogLevel.Error).withAutomaticReconnect().build();
const cards = new Map<string, HTMLElement>();
let busy = false;
let polling = false;
let latest: Status | undefined;

main.innerHTML = `
<header><b dir="ltr">WARZONE <i>/</i> ADMIN</b><a href="/">${l("العودة للعبة","Back to game")}</a></header>
<div class="intro"><h1>${l("مركز تدريب البوتات","Bot training center")}</h1><span id="updated"></span></div>
<section id="summary"></section>
<div class="controls"><h2>${l("سيرفرات التدريب","Training servers")}</h2>
<button id="pair">${l("ربط جهاز Windows","Pair Windows PC")}</button>
<button id="select">${l("تحديد المتصل","Select online")}</button>
<button id="apply" class="primary">${l("تطبيق الاختيارات","Apply selection")}</button>
<button id="stop" class="danger">${l("إيقاف الكل","Stop all")}</button></div>
<div id="pairing" hidden>
<p>${l("الصق الرمز في WarzoneTrainer على جهاز واحد خلال ٥ دقائق. ولّد رمزًا جديدًا لكل جهاز.","Paste in WarzoneTrainer on one PC within 5 minutes. Generate a new code for each PC.")}</p>
<input id="code" readonly dir="ltr" size="34" autocomplete="off">
<button id="hide-code">${l("إخفاء","Hide")}</button>
</div>
<p>${l("التطبيق يشغّل المحدد ويوقف غير المحدد. حتى ٥٠٠ مباراة لكل جهاز، و٨ بوتات لكل مباراة ببذور مقترنة متبادلة. بعد أول ترقية تنتقل مرشحات تحسين المعتمد والـ ES مباشرة لمواجهة المعتمد (حتى ٨٠ مباراة بعتبة ٥٣٫٧٥٪، ثم حتى ٢٠٠ مباراة تأكيد بعتبة ٥٩٪) مع إيقاف مبكر إحصائي SPRT، بينما يُقاس المعتمد الجديد ضد الأصل تلقائيًا في ٦٠ مباراة. الإيقاف يلغي المباريات غير المكتملة.","Apply starts checked servers and stops unchecked ones. Up to 500 games per machine, 8 bots per match using mirrored seed pairs. After the first promotion, ES and champion perturbations test directly vs the champion (up to 80 validation games at 53.75%, then up to 200 confirmation games at 59%) with SPRT early stopping, while each new champion is benchmarked vs baseline in 60 games. Stopping drops unfinished games.")}</p>
<p>${l("الجهاز المخصص يتجاوز تخفيض الحمل عند اتصال اللاعبين. الضبط التلقائي يجرّب أعدادًا مختلفة حتى السقف المحدد ويقارن عدد خطوات المحاكاة بالثانية.","Dedicated mode bypasses player load protection. Auto-tune compares simulation steps per second up to the configured game limit.")}</p>
<section id="nodes"></section>
<p>${l("السرعة المفتوحة تزيل انتظار المحاكاة وقد ترفع الحمل. يحسب الكرت المسافات وأوزان التهديد ودرجات القرب للأهداف. الاستهلاك والذاكرة للكرت كاملًا عند توفر قراءات NVIDIA. المعامل بجوار الكرت يخص اختبار الدفعة فقط.","Unlimited removes pacing and can increase load. GPU batches compute distances, threat weights and target proximity scores. NVIDIA load and VRAM cover the whole card when available. The multiplier benchmarks a batch only.")}</p>
<section id="evaluation"></section>
<section id="insights">
<article id="curve"></article>
<article><h2>${l("نتائج طرق التوليد","Generation methods")}</h2><div id="methods"></div></article>
<article><h2>${l("القبائل ضد الأصل","Tribes vs baseline")}</h2>
<p>${l("نقارن نقاط كل بوت بنظيره من نفس القبيلة والشخصية. آخر عمود يخص المعتمد وقت تأهله.","Each bot is compared by score to its matching tribe and personality. Last column shows the champion at qualification.")}</p>
<div id="tribes"></div></article>
<article><h2>${l("أفضل ١٠ مرشحين حسب التقييم","Top 10 by evaluation score")}</h2><div id="elites"></div></article>
<article><details><summary>${l("مقارنة الأوزان لكل قبيلة","Compare weights by tribe")}</summary>
<select id="tribe" aria-label="${l("القبيلة","Tribe")}"></select><p>${l("الأوزان إضافات على سلوك البوت. افتراضي يعني أن اللعبة تحدد القيمة.","Weights adjust bot behavior. Default means game logic determines the value.")}</p>
<div id="weights"></div></details></article>
<article><h2>${l("الإصدارات المعتمدة السابقة","Previous champions")}</h2>
<select id="versions" aria-label="${l("الإصدار","Version")}"></select>
<button class="danger" id="restore">${l("استرجاع للمباريات الجديدة","Restore for new games")}</button></article>
</section>
<h2>${l("آخر النتائج","Recent results")}</h2>
<section id="history"></section>`;
const element = (id: string) => document.getElementById(id)!;
const button = (id: string) => element(id) as HTMLButtonElement;
const controls = (card: HTMLElement) => ({
    dedicated: card.querySelector<HTMLInputElement>("[name=dedicated]")!,
    autoTune: card.querySelector<HTMLInputElement>("[name=autoTune]")!,
    enabled: card.querySelector<HTMLInputElement>("[name=enabled]")!,
    count: card.querySelector<HTMLInputElement>("[name=count]")!,
    speed: card.querySelector<HTMLSelectElement>("[name=speed]")!,
    threads: card.querySelector<HTMLInputElement>("[name=threads]")!,
    device: card.querySelector<HTMLSelectElement>("[name=device]")!
});

function createCard(name: string) {
    const card = document.createElement("article");
    card.innerHTML = `<div class="head"><label><input type="checkbox" name="enabled"><bdi></bdi></label><span></span></div>
        <div class="fields">
        <label>${l("المباريات","Games")}<input name="count" type="number" min="1" max="500" required value="5"></label>
        <label>${l("السرعة","Speed")}<select name="speed" dir="ltr">${[1,5,10,20].map(n=>`<option value="${n}">×${n}</option>`).join("")}<option value="0">${l("مفتوحة","Unlimited")}</option></select></label>
        <label>${l("خيوط المعالج","CPU threads")}<input name="threads" type="number" min="1" value="1" required></label>
        <label class="wide">${l("جهاز الحساب","Compute device")}<select name="device" dir="ltr"></select></label></div>
        <div class="modes">
        <label><input name="dedicated" type="checkbox">${l("جهاز مخصص للتدريب","Dedicated training")}</label>
        <label><input name="autoTune" type="checkbox">${l("ضبط المباريات تلقائيًا","Auto-tune games")}</label>
        </div>
        <div class="live"></div><progress max="30" value="0"></progress>
        <p class="usage"></p><p class="timing"></p><p class="warning"></p>
        <p class="hardware"></p><p class="batch"></p>
        <details class="profiler" open><summary>${l("تحليل الأداء","Performance Profiler")} <small>${ar?"Performance Profiler":""}</small></summary>
        <div class="profile-data"></div></details>
        <footer><button class="primary">${l("تشغيل / تحديث","Start / update")}</button>
        <button class="danger">${l("إيقاف","Stop")}</button></footer>`;
    card.querySelector("bdi")!.textContent = name;
    card.oninput = () => card.dataset.dirty = "1";
    card.querySelector<HTMLButtonElement>(".primary")!.onclick = () => void apply([name], "start");
    card.querySelector<HTMLButtonElement>(".danger")!.onclick = () => void apply([name], "stop");
    cards.set(name, card);
    element("nodes").append(card);
    return card;
}

function gpuIssue(issue: string | null) {
    switch (issue) {
        case "no-render": return l("العامل لا يرى جهاز الرسوميات. تحقق من تمرير /dev/dri/renderD* إلى الحاوية.","GPU not visible. Check the container’s /dev/dri/renderD* device mapping.");
        case "no-icd": return l("لم يجد العامل تعريف OpenCL في /etc/OpenCL/vendors.","OpenCL driver missing from /etc/OpenCL/vendors.");
        case "access": return l("تعذّر الوصول إلى ملفات جهاز الرسوميات.","Cannot access GPU device files.");
        case "kernel": return l("تعذّر تشغيل اختبار GPU بالدقة المزدوجة. راجع سجل العامل.","GPU double-precision test failed. Check worker logs.");
        default: return l("لم يكتشف العامل كرتًا متوافقًا. تحقق من التعريف والصلاحيات.","No compatible GPU. Check driver and permissions.");
    }
}

function renderProfiler(card: HTMLElement, node: WorkerNode) {
    const { settings: s, metrics: m } = node;
    const out = card.querySelector<HTMLElement>(".profile-data")!;
    const p = m.profile;
    if (!node.online || !p || !s.count) {
        out.textContent = l("تظهر القياسات أثناء التدريب.", "Metrics appear during training.");
        return;
    }
    const reasons = [];
    if (p.protected) reasons.push(l("حماية اللاعبين مفعّلة","Player protection active"));
    if (s.speed) reasons.push(l("سرعة محددة","Paced speed")+" ×"+s.speed);
    if (s.autoTune) reasons.push(l("الهدف التلقائي","Auto target")+" "+node.target+" / "+s.count);
    if (node.assigned > node.target) reasons.push(l("إنهاء المباريات الزائدة","Draining excess games"));
    if (s.threads < m.cores) reasons.push(l("حد الخيوط اليدوي","Manual thread limit"));
    if (m.warning) reasons.push(l("راجع تحذير العامل","Check worker warning"));
    const cell = (label: string, value: string) => `<span>${label}<b dir="ltr">${value}</b></span>`;
    const ms = (value: number) => value.toFixed(2)+" ms";
    out.innerHTML = `<p class="limits">${reasons.join(" · ") || l("لا يوجد قيد سرعة نشط","No active pacing limit")}</p>
        <div class="readings">
        ${cell(l("خطوات/ثانية","Steps/s"),Math.round(p.stepsPerSecond).toLocaleString())}
        ${cell(l("مكتمل آخر دقيقة","Last minute"),String(node.lastMinute))}
        ${cell(l("خيوط مطلوبة / متاحة","Requested / effective"),s.threads+" / "+p.threadLimit)}
        ${cell(l("خيوط مشغولة / ذروة","Busy avg / peak"),p.averageThreads.toFixed(1)+" / "+p.peakThreads)}
        ${cell(l("انتظار دور المعالج","CPU queue"),ms(p.queueMs))}
        ${cell(l("انتظار دفعة الكرت","GPU wait"),m.device < 0 ? "—" : ms(p.gpuWaitMs))}
        ${cell(l("رد المنسق","Coordinator RTT"),ms(p.pollMs))}
        ${cell(l("نتائج قيد الإرسال","Pending results"),String(p.pendingResults))}
        ${cell(l("توقفات GC","GC pauses"),ms(p.gcPauseMsPerSecond)+"/s")}
        ${cell(l("تخصيص الذاكرة","Allocations"),p.allocatedMiBPerSecond.toFixed(1)+" MiB/s")}
        ${cell(l("تخصيص لكل خطوة","Allocated per step"),p.stepsPerSecond > 0 ? (p.allocatedMiBPerSecond * 1024 / p.stepsPerSecond).toFixed(1)+" KiB" : "—")}
        ${cell(l("نسبة وقت توقف GC","GC pause share"),(p.gcPauseMsPerSecond / 10).toFixed(1)+"%")}
        </div>
        <p>${l("متوسط الانتظار لكل دور أو دفعة. الاتصال يعمل بالتوازي. دورات GC في العينة","Wait per turn or batch. Polls overlap simulation. GC cycles this sample")} ${p.collections}</p>`;
}

function updateCard(node: WorkerNode) {
    const { settings: s, metrics: m, online } = node;
    const card = cards.get(s.name) ?? createCard(s.name);
    const c = controls(card);
    const devices = JSON.stringify(m.devices);
    if (card.dataset.devices !== devices) {
        c.device.replaceChildren(new Option("CPU", "-1"));
        m.devices.forEach((d,i) => c.device.add(new Option(`${d.backend} · ${d.name} (×${d.speedup.toFixed(2)})`, String(i))));
        card.dataset.devices = devices;
        c.device.value = String(s.device);
    }
    c.threads.max = String(Math.max(1,m.cores));
    if (!card.dataset.dirty && card.dataset.settings !== JSON.stringify(s)) {
        c.enabled.checked = s.count > 0;
        c.dedicated.checked = s.dedicated;
        c.autoTune.checked = s.autoTune;
        c.count.value = String(s.count || 5);
        c.speed.value = String(s.speed);
        c.threads.value = String(s.threads);
        c.device.value = String(s.device);
        card.dataset.settings = JSON.stringify(s);
    }
    renderProfiler(card,node);
    card.classList.toggle("offline", !online);
    card.classList.toggle("running", online && !!s.count);
    card.querySelector(".head span")!.textContent = !online ? l("غير متصل","Offline") : s.count && !node.assigned ? l("بانتظار مهمة","Waiting for work") : s.count ? l("قيد التدريب","Enabled") : l("جاهز","Ready");
    card.querySelectorAll<HTMLInputElement | HTMLButtonElement | HTMLSelectElement>("input,select,button.primary")
        .forEach(control => control.disabled = !online || !!latest?.failed);
    card.querySelector<HTMLButtonElement>(".danger")!.disabled = s.count === 0;
    card.querySelector(".live")!.textContent = `${l("نشط","Active")} ${online ? m.active : 0} · ${l("موزّع","Assigned")} ${node.assigned} / ${s.count} · ${l("مكتمل","Finished")} ${node.completed} · ${l("آخر دقيقة","Last minute")} ${node.lastMinute} · ${l("آخر ساعة","Last hour")} ${node.lastHour}`;
    card.querySelector("progress")!.value = online ? m.minutes : 0;
    card.querySelector(".usage")!.textContent = online
        ? `×${m.speed.toFixed(1)} · ${m.minutes.toFixed(1)}/30 min · CPU ${m.cpu.toFixed(1)}% · ${m.memoryMb} MiB · ${m.cores} ${l("خيوط","threads")}` : "—";
    card.querySelector(".timing")!.textContent = online && m.active
        ? `${l("قرارات","AI")} ${m.bots.toFixed()}% · ${l("العالم","World")} ${m.world.toFixed()}% · ${l("الاقتصاد","Economy")} ${m.economy.toFixed()}% · ${l("خريطة التهديد","Threat map")} ${m.spatial.toFixed(1)}%` : "";
    const b = m.batch, g = m.gpu;
    card.querySelector(".hardware")!.textContent = online && m.device >= 0
        ? g ? `GPU ${g.percent}% · VRAM ${g.usedMiB} / ${g.totalMiB} MiB` : l("قراءة استهلاك الكرت غير متاحة","GPU counters unavailable") : "";
    card.querySelector(".batch")!.textContent = online && m.device >= 0 && b
        ? `${b.roomsPerBatch.toFixed(1)} ${l("مباراة/دفعة","games/batch")} · ${b.milliseconds.toFixed(3)} ms · ${b.batchesPerSecond.toFixed(1)} ${l("دفعة/ث","batches/s")} · ${Math.round(b.pairsPerSecond).toLocaleString()} ${l("زوج/ث","pairs/s")}` : "";
    card.querySelector(".warning")!.textContent = !online ? "" : m.warning ??
        (m.device >= 0 ? `${m.devices[m.device]?.backend ?? "GPU"} · ${m.gpuBatches} ${l("دفعة","batches")}` : !m.devices.length ? gpuIssue(m.openClIssue) : "CPU");
}

const tribeKeys = ["romans","germans","greeks","mongols","persians"];
const tribeNames = ar ? ["الرومان","الجرمان","الإغريق","المغول","الفرس"] : ["Romans","Germans","Greeks","Mongols","Persians"];
const methods = new Map([
    ["es",l("التطور الاستراتيجي (ES)","ES (CMA)")],["es-mean",l("متوسط التطور (ES)","ES Mean")],
    ["refine",l("تحسين المعتمد","Refine")],["cross",l("دمج النخبة","Crossover")],
    ["tribe",l("قبيلة واحدة","One tribe")],["skill",l("مهارة واحدة","One skill")],
    ["explore",l("استكشاف","Explore")],["benchmark",l("قياس المعتمد","Benchmark")],
    ["legacy",l("النظام السابق","Legacy")]
]);
const pct = (wins: number, games: number) => games ? (100*wins/games).toFixed(1)+"%" : "—";
const rate = (wins: number, games: number) => games ? 100 * wins / games : 0;
const table = (titles: string[], rows: (string|number)[][]) =>
    '<table><thead><tr>'+titles.map(t=>`<th>${t}</th>`).join("")+'</tr></thead><tbody>'+
    rows.map(row=>"<tr>"+row.map(v=>`<td>${v}</td>`).join("")+"</tr>").join("")+"</tbody></table>";

function analysis(p: Status["progress"]) {
    const benchmarks = p.benchmarks ?? [];
    const benchList = benchmarks.filter(b => b.evaluationVersion === benchmarks.at(-1)?.evaluationVersion);
    const usingBenchmarks = benchList.length > 0;
    const series = usingBenchmarks
        ? benchList.map(b => ({ generation: b.generation, pct: rate(b.baselineWins, b.baselineGames ?? 60), gold: true }))
        : p.history
            .filter(h => (h.baselineGames ?? 100) > 0)
            .map(h => ({ generation: h.generation, pct: rate(h.baselineWins, h.baselineGames ?? 100), gold: h.promoted || h.method === "benchmark" }));
    const x = (i: number) => 45 + 720*i/Math.max(1,series.length-1);
    const y = (value: number) => 170-1.5*value;
    const points = series.map((pt,i)=>[x(i),y(pt.pct)].join(",")).join(" ");
    const curveTitle = usingBenchmarks
        ? l("تطور المعتمد ضد الأصل (قياسات المعتمد)", "Champion progress vs baseline (benchmarks)")
        : l("الفوز ضد الأصل بترتيب اكتمال التقييم", "Baseline win rate in completion order");
    element("curve").innerHTML = `<h2>${curveTitle}</h2>
        <p>${l("آخر","Last")} ${series.length} · ${usingBenchmarks ? l("كل نقطة تمثل ٦٠ مباراة ضد الأصل · القياسات الجديدة على الصعب","60 games per benchmark vs baseline · new benchmarks use Hard") : l("الذهبي للترقيات وقياس المعتمد","Gold marks promotions & champion benchmarks")} ·
        ${l("مرشحون مكتملون منذ آخر ترقية أو بدء القياس","Finished since promotion or tracking start")} <b>${p.sincePromotion}</b></p>
        <svg viewBox="-8 0 816 200" role="img" aria-label="${l("نسب الفوز","Win rates")}" dir="ltr">
        ${[0,55,100].map(v=>`<text x="0" y="${y(v)+5}">${v}%</text><path d="M45 ${y(v)}h720" stroke="${v===55?"#bf9650":"#395263"}" stroke-dasharray="5 4"/>`).join("")}
        <polyline fill="none" stroke="${usingBenchmarks?"#f0cb86":"#67dbc2"}" stroke-width="2" points="${points}"/>
        ${series.map((pt,i)=>`<circle cx="${x(i)}" cy="${y(pt.pct)}" r="${pt.gold?4.5:3}" fill="${pt.gold?"#f0cb86":"#67dbc2"}"><title>#${pt.generation} · ${pt.pct.toFixed(1)}%</title></circle>`).join("")}
        ${series.length ? `<text x="45" y="195">#${series[0]!.generation}</text><text x="765" y="195" text-anchor="end">#${series.at(-1)!.generation}</text>` : ""}
        </svg>`;
    element("methods").innerHTML = table([l("الطريقة","Method"),l("مكتمل","Finished"),l("تأهل","Qualified"),l("ترقيات","Promotions"),l("نسبة الترقية","Rate")],
        [...methods].filter(([key])=>key!=="benchmark").map(([key,label])=>{
            const stats = p.methods[key] ?? {finished:0,qualified:0,promoted:0};
            return [label,stats.finished,stats.qualified,stats.promoted,pct(stats.promoted,stats.finished)];
        }));
    element("tribes").innerHTML = table([l("القبيلة","Tribe"),l("مقارنات","Pairs"),l("تفوّق","Ahead"),l("تعادل","Draws"),l("فرق النقاط","Mean gap"),l("تفوّق المعتمد","Champion ahead")],
        tribeNames.map((name,i)=>{
            const t = p.tribeTotals?.[i], c = p.championTribes?.[i];
            return [name,t?.games??0,t?pct(t.wins,t.games):"—",t?.draws??0,t?.games?(t.gap/t.games).toFixed(1):"—",c?pct(c.wins,c.games):"—"];
        }));
    element("elites").innerHTML = table([l("المرشح","Candidate"),l("الطريقة","Method"),l("الأصل","Baseline"),l("المعتمد حينها","Then champion"),l("التأكيد","Confirmation")],
        p.elites.map(t=>["#"+t.id,methods.get(t.method)??"—",t.baseline.games?pct(t.baseline.wins,t.baseline.games):"—",t.validation?pct(t.validation.wins,t.validation.games):"—",t.confirmation?pct(t.confirmation.wins,t.confirmation.games):"—"]));
    const versions = element("versions") as HTMLSelectElement;
    const items = [...p.previous].reverse();
    const ids = items.map(v=>v.id).join(",");
    if (ids !== versions.dataset.ids) {
        versions.replaceChildren(...items.map(v=>new Option("#"+v.id+" · "+(v.baselineWins==null?"—":v.baselineWins+"%"),String(v.id))));
        versions.dataset.ids = ids;
    }
    button("restore").disabled = !items.length || !!latest?.failed;
    versions.disabled = !items.length;
    showWeights();
}

const tribe = element("tribe") as HTMLSelectElement;
tribe.replaceChildren(...tribeNames.map((name,i)=>new Option(name,tribeKeys[i])));
tribe.onchange = showWeights;
function showWeights() {
    if (!latest) return;
    const bot = latest.progress.champion[tribe.value];
    const keys = ["economy","military","defense","oasis","raid","siege","attackDelay","attackInterval","reserveShare","cavalryShare","spearShare","mainHall","warehouse","barracks","stable","siegeWorkshop","smithy","hospital","wall","market","siegePowerMultiplier","boomWindowMultiplier","retreatBias","diplomacyBias","preservation","patience","opportunism","leaderPressure"];
    const labels = ["الاقتصاد","الجيش","الدفاع","الواحات","الغارات","الحصار","تأخير الهجوم (ث)","فاصل الهجوم (ث)","احتياطي الدفاع","حصة الفرسان","حصة الرماح","المبنى الرئيسي","المخزن","الثكنة","الإسطبل","ورشة الحصار","الحداد","المستشفى","السور","السوق","معامل قوة الحصار","معامل نافذة النمو","ميل الانسحاب","ميل الدبلوماسية","حفظ القوة","الصبر","استغلال الفرص","الضغط على المتصدر"];
    const values = {...bot, ...bot?.tactics};
    const base = l("افتراضي","Default");
    element("weights").innerHTML = table([l("المتغير","Parameter"),l("الأصل","Baseline"),l("المعتمد","Champion")],
        keys.map((key,i)=>[ar?labels[i]!:key,i<6?"0":base,typeof values[key]==="number"?values[key].toFixed(3):base]));
}
button("restore").onclick = async () => {
    if (!latest || busy) return;
    const id = Number((element("versions") as HTMLSelectElement).value);
    if (!confirm(l(`استرجاع النسخة #${id} للمباريات الجديدة؟ سيُعاد التحقق من المتأهلين من البداية.`,`Restore #${id} for new games? All champion tests will restart.`))) return;
    busy = true;
    try {
        await connection.invoke("AdminRestoreChampion",id,latest.progress.championGeneration);
        render(await connection.invoke<Status>("AdminTraining"));
        message.textContent = l("تم الاسترجاع","Restored");
    } catch { message.textContent = l("تعذّر الاسترجاع، راجع النسخة الحالية","Restore failed. Check the current version."); }
    finally { busy=false; }
};

function render(s: Status) {
    latest = s;
    main.hidden = false;
    element("updated").textContent = l("آخر تحديث ","Updated ") + new Date().toLocaleTimeString();
    const p = s.progress;
    const stat = (title: string, value: string | number) => `<div>${title}<strong>${value}</strong></div>`;
    const online = s.nodes.filter(n => n.online);
    const capacity = online.reduce((sum,n) => sum + Math.max(n.target,n.assigned), 0);
    const active = online.reduce((sum,n) => sum + Math.min(n.metrics.active, n.assigned), 0);
    const validating = p.trials.filter(t => t.validation);
    const waiting = validating.filter(t => !s.activeTrials.includes(t.id)).length;
    element("summary").innerHTML = stat(l("السيرفرات المتصلة","Online servers"), `${online.length} / ${s.nodes.length}`)
        + stat(l("مباريات نشطة","Active games"), `${active} / ${capacity}`)
        + stat(l("إجمالي المكتمل","Total finished"), p.completed) + stat(l("أحدث مرشح","Latest candidate"), p.generation)
        + stat(l("النسخة المعتمدة","Champion"), p.championGeneration) + stat(l("الترقيات","Promotions"), p.promotions)
        + stat(l("إشغال الخانات","Slot usage"), capacity ? Math.round(active * 100 / capacity) + "%" : "—")
        + stat(l("مكتمل آخر ساعة","Finished last hour"), s.nodes.reduce((sum,n) => sum + n.lastHour, 0))
        + stat(l("مرشحون نشطون","Active candidates"), s.activeTrials.length)
        + stat(l("تحقق أو تأكيد","Testing champion"), validating.length - waiting)
        + stat(l("بانتظار التحقق","Queued for validation"), waiting)
        + stat(l("ترقيات آخر ٢٤ ساعة","Promotions in 24h"), s.promotionsToday);
    element("summary").innerHTML += stat(l("مكتمل آخر دقيقة","Finished last minute"), s.nodes.reduce((sum,n) => sum + n.lastMinute, 0));
    for (const [name,card] of cards) if (!s.nodes.some(n=>n.settings.name===name)) { card.remove(); cards.delete(name); }
    s.nodes.forEach(updateCard);
    const score = (title: string, r: Score, target = 100) => `<article><h2>${title}</h2>
        <strong>${r.games ? (100*r.wins/r.games).toFixed(1)+"%" : "—"}</strong>
        <progress value="${r.games}" max="${target}"></progress>
        ${r.games}/${target} · ${l("فوز","Wins")} ${r.wins} · ${l("تعادل","Draws")} ${r.draws} · ${l("فرق النقاط لكل بوت","Score gap per bot")} ${r.averageScoreGap.toFixed(1)}</article>`;
    element("evaluation").innerHTML = p.trials.map(t => {
        const focus = t.focusTribe != null && tribeNames[t.focusTribe] ? ` · ${tribeNames[t.focusTribe]}` : "";
        const label = `#${t.id} · ${methods.get(t.method)??"—"}${focus}`;
        const baseTag = t.baseline.games ? ` · ${l("الأصل", "Baseline")} ${pct(t.baseline.wins, t.baseline.games)}` : "";
        if (!t.validation) return score(label+" · "+l("ضد الأصل","vs baseline"), t.baseline, 60);
        if (t.confirmation) return score(label+" · "+l("تأكيد","Confirmation")+baseTag+" · "+l("المعتمد","Champion")+" "+pct(t.validation.wins,t.validation.games), t.confirmation, 200);
        const stage = s.activeTrials.includes(t.id) ? l("ضد المعتمد", "vs champion") : l("بانتظار التحقق", "queued");
        return score(`${label} · ${stage}${baseTag}`, t.validation, 80);
    }).join("");
    analysis(p);
    element("history").innerHTML = `<p>${l("فوز المعتمد ضد الأصل عند الترقية","Champion vs baseline at promotion")} ${p.championBaselineWins == null ? "—" : p.championBaselineWins+"%"}</p>`
        + p.history.slice(-10).reverse().map(h=>`<div><b>#${h.generation}${h.method==="benchmark"?` · ${l("قياس","Bench")}`:""}${h.candidates > 1 ? ` · ${l("الأفضل","Best")} ${h.best}/${h.candidates}` : ""}</b><span>${l("الأصل","Baseline")} ${(h.baselineGames ?? 100) ? pct(h.baselineWins, h.baselineGames ?? 100) : "—"}</span><span>${l("المعتمد","Champion")} ${h.championWins == null ? "—" : pct(h.championWins, h.validationGames ?? 100)}</span><span>${l("التأكيد","Confirmation")} ${h.confirmationWins==null?"—":`${h.confirmationWins}/${h.confirmationGames ?? 300}`}</span><b>${h.promoted ? "✓" : "—"}</b></div>`).join("");
    button("apply").disabled = s.failed || !s.nodes.some(n=>n.online);
    if (s.failed) message.textContent = l("تعذر حفظ أو تحميل التدريب. راجع سجل السيرفر.","Training storage error. Check server logs.");
}

async function apply(names: string[], action: "start"|"stop"|"selection") {
    if (busy || !latest) return;
    const changes: Settings[] = [];
    for (const name of names) {
        const c = controls(cards.get(name)!);
        const start = action === "start" || action === "selection" && c.enabled.checked;
        if (start && (!c.count.reportValidity() || !c.threads.reportValidity())) return;
        changes.push({name, count:start ? Number(c.count.value) : 0, speed:Number(c.speed.value),
            threads:Number(c.threads.value), device:Number(c.device.value),
            dedicated:c.dedicated.checked, autoTune:c.autoTune.checked});
    }
    if (!changes.length) return;
    busy = true;
    try {
        await connection.invoke("AdminSetTraining", changes);
        for (const name of names) {
            const card = cards.get(name)!;
            delete card.dataset.dirty;
            delete card.dataset.settings;
        }
        render(await connection.invoke<Status>("AdminTraining"));
        message.textContent = l("تم تطبيق الإعدادات","Settings applied");
    } catch { message.textContent = l("تعذر التطبيق. راجع الاتصال والحدود.","Apply failed. Check connectivity and limits."); }
    finally { busy = false; }
}
let hideTimer = 0;
function hideCode() {
    element("pairing").hidden = true;
    (element("code") as HTMLInputElement).value = "";
    window.clearTimeout(hideTimer);
}
button("hide-code").onclick = hideCode;
button("pair").onclick = async () => {
    hideCode();
    button("pair").disabled = true;
    try {
        const input = element("code") as HTMLInputElement;
        input.value = await connection.invoke<string>("AdminPairDesktop");
        element("pairing").hidden = false;
        input.select();
        hideTimer = window.setTimeout(hideCode, 300000);
    } catch { message.textContent = l("تعذّر إنشاء رمز الربط","Could not generate pairing code"); }
    finally { button("pair").disabled = false; }
};
button("select").onclick = () => cards.forEach(card=>{
    const c = controls(card);
    if (!c.enabled.disabled) { c.enabled.checked = true; card.dataset.dirty = "1"; }
});
button("apply").onclick = () => void apply(latest?.nodes.filter(n=>n.online).map(n=>n.settings.name) ?? [],"selection");
button("stop").onclick = () => void apply([...cards.keys()],"stop");

async function refresh() {
    if (busy || polling) return;
    polling = true;
    try {
        if (connection.state === HubConnectionState.Disconnected) await connection.start();
        const status = await connection.invoke<Status>("AdminTraining");
        if (busy) return;
        message.textContent = "";
        render(status);
    } catch (e) {
        hideCode();
        main.hidden = true;
        message.textContent = String(e).includes("admin:") ? l("فعّل وضع الأدمن داخل اللعبة أولًا.","Enable admin mode in game first.") : l("بانتظار الاتصال…","Waiting for connection…");
    } finally { polling = false; }
}
void refresh();
setInterval(refresh, 3000);
