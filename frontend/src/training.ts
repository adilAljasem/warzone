import { HubConnectionBuilder, HubConnectionState, LogLevel } from "@microsoft/signalr";
import { currentLanguage } from "./locale";
import "./training.css";

interface Settings { name: string; count: number; speed: number; threads: number; device: number }
interface WorkerNode {
    settings: Settings;
    online: boolean;
    assigned: number;
    lastHour: number;
    completed: number;
    metrics: {
        devices: { name: string; speedup: number }[];
        device: number; cores: number; active: number; speed: number; minutes: number;
        cpu: number; memoryMb: number; economy: number; world: number; bots: number; spatial: number;
        openClIssue: string | null; warning: string | null; gpuBatches: number;
    };
}
interface Score { wins: number; games: number; draws: number; averageScoreGap: number }
interface Status {
    failed: boolean;
    nodes: WorkerNode[];
    activeTrials: number[];
    promotionsToday: number;
    progress: {
        generation: number; championGeneration: number; championBaselineWins: number | null;
        completed: number; promotions: number; trials: { id: number; baseline: Score; validation: Score | null }[];
        history: { candidates: number; best: number; generation: number; baselineWins: number; championWins: number | null; promoted: boolean }[];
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
<button id="select">${l("تحديد المتصل","Select online")}</button>
<button id="apply" class="primary">${l("تطبيق الاختيارات","Apply selection")}</button>
<button id="stop" class="danger">${l("إيقاف الكل","Stop all")}</button></div>
<p>${l("التطبيق يشغّل المحدد ويوقف غير المحدد. لكل مباراة ٨ بوتات. لكل مرشح ١٠٠ مباراة ضد الأصل، ويتأهل كل من يفوز بـ٦٠ منها لمواجهة المعتمد في ١٠٠ مباراة جديدة. تبدأ الخانات المتاحة مرشحين جدد أثناء التحقق. الإيقاف يلغي المباريات غير المكتملة.","Apply starts checked servers and stops unchecked ones. Each candidate plays 100 games of 8 bots. Every candidate with 60 wins plays 100 more against the champion. Spare slots test new candidates. Stopping drops unfinished games.")}</p>
<section id="nodes"></section>
<p>${l("تسريع OpenCL اختياري لحساب المسافات فقط. معامل أقل من ×1 يعني أن المعالج أسرع في الاختبار. النسب الزمنية تخص المحاكاة، وحساب المسافات جزء من قرارات البوتات.","OpenCL is optional for distance calculations only. Below ×1 the CPU was faster in the test. Simulation timings include distances within bot decisions.")}</p>
<section id="evaluation"></section>
<h2>${l("آخر النتائج","Recent results")}</h2>
<section id="history"></section>`;
const element = (id: string) => document.getElementById(id)!;
const button = (id: string) => element(id) as HTMLButtonElement;
const controls = (card: HTMLElement) => ({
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
        <label>${l("المباريات","Games")}<input name="count" type="number" min="1" max="100" required value="5"></label>
        <label>${l("السرعة","Speed")}<select name="speed" dir="ltr">${[1,5,10,20].map(n=>`<option value="${n}">×${n}</option>`).join("")}</select></label>
        <label>${l("خيوط المعالج","CPU threads")}<input name="threads" type="number" min="1" value="1" required></label>
        <label class="wide">${l("جهاز الحساب","Compute device")}<select name="device" dir="ltr"></select></label></div>
        <div class="live"></div><progress max="30" value="0"></progress>
        <p class="usage"></p><p class="timing"></p><p class="warning"></p>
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
        case "kernel": return l("تعذّر تشغيل اختبار OpenCL بالدقة المزدوجة. راجع سجل العامل.","OpenCL double-precision test failed. Check worker logs.");
        default: return l("لم يكتشف OpenCL كرتًا متوافقًا. تحقق من التعريف والصلاحيات.","No compatible OpenCL GPU. Check driver and permissions.");
    }
}

function updateCard(node: WorkerNode) {
    const { settings: s, metrics: m, online } = node;
    const card = cards.get(s.name) ?? createCard(s.name);
    const c = controls(card);
    const devices = JSON.stringify(m.devices);
    if (card.dataset.devices !== devices) {
        c.device.replaceChildren(new Option("CPU", "-1"));
        m.devices.forEach((d,i) => c.device.add(new Option(`OpenCL · ${d.name} (×${d.speedup.toFixed(2)})`, String(i))));
        card.dataset.devices = devices;
        c.device.value = String(s.device);
    }
    c.threads.max = String(Math.max(1,m.cores));
    if (!card.dataset.dirty && card.dataset.settings !== JSON.stringify(s)) {
        c.enabled.checked = s.count > 0;
        c.count.value = String(s.count || 5);
        c.speed.value = String(s.speed);
        c.threads.value = String(s.threads);
        c.device.value = String(s.device);
        card.dataset.settings = JSON.stringify(s);
    }
    card.classList.toggle("offline", !online);
    card.classList.toggle("running", online && !!s.count);
    card.querySelector(".head span")!.textContent = !online ? l("غير متصل","Offline") : s.count && !node.assigned ? l("بانتظار مهمة","Waiting for work") : s.count ? l("قيد التدريب","Enabled") : l("جاهز","Ready");
    card.querySelectorAll<HTMLInputElement | HTMLButtonElement | HTMLSelectElement>("input,select,button.primary")
        .forEach(control => control.disabled = !online || !!latest?.failed);
    card.querySelector<HTMLButtonElement>(".danger")!.disabled = s.count === 0;
    card.querySelector(".live")!.textContent = `${l("نشط","Active")} ${online ? m.active : 0} · ${l("موزّع","Assigned")} ${node.assigned} / ${s.count} · ${l("مكتمل","Finished")} ${node.completed} · ${l("آخر ساعة","Last hour")} ${node.lastHour}`;
    card.querySelector("progress")!.value = online ? m.minutes : 0;
    card.querySelector(".usage")!.textContent = online
        ? `×${m.speed.toFixed(1)} · ${m.minutes.toFixed(1)}/30 min · CPU ${m.cpu.toFixed(1)}% · ${m.memoryMb} MiB · ${m.cores} ${l("خيوط","threads")}` : "—";
    card.querySelector(".timing")!.textContent = online && m.active
        ? `${l("قرارات","AI")} ${m.bots.toFixed()}% · ${l("العالم","World")} ${m.world.toFixed()}% · ${l("الاقتصاد","Economy")} ${m.economy.toFixed()}% · ${l("المسافات","Distances")} ${m.spatial.toFixed(1)}%` : "";
    card.querySelector(".warning")!.textContent = !online ? "" : m.warning ??
        (m.device >= 0 ? `OpenCL · ${m.gpuBatches} ${l("دفعة","batches")}` : !m.devices.length ? gpuIssue(m.openClIssue) : "CPU");
}

function render(s: Status) {
    latest = s;
    main.hidden = false;
    element("updated").textContent = l("آخر تحديث ","Updated ") + new Date().toLocaleTimeString();
    const p = s.progress;
    const stat = (title: string, value: string | number) => `<div>${title}<strong>${value}</strong></div>`;
    const online = s.nodes.filter(n => n.online);
    const capacity = online.reduce((sum,n) => sum + n.settings.count, 0);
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
        + stat(l("قيد التحقق","Validating"), validating.length - waiting)
        + stat(l("بانتظار التحقق","Queued for validation"), waiting)
        + stat(l("ترقيات آخر ٢٤ ساعة","Promotions in 24h"), s.promotionsToday);
    for (const [name,card] of cards) if (!s.nodes.some(n=>n.settings.name===name)) { card.remove(); cards.delete(name); }
    s.nodes.forEach(updateCard);
    const score = (title: string, r: Score) => `<article><h2>${title}</h2>
        <strong>${r.games ? (100*r.wins/r.games).toFixed(1)+"%" : "—"}</strong>
        <progress value="${r.games}" max="100"></progress>
        ${r.games}/100 · ${l("فوز","Wins")} ${r.wins} · ${l("تعادل","Draws")} ${r.draws} · ${l("فرق النقاط لكل بوت","Score gap per bot")} ${r.averageScoreGap.toFixed(1)}</article>`;
    element("evaluation").innerHTML = p.trials.map(t => {
        if (!t.validation) return score(l(`المرشح ${t.id} ضد الأصل`, `Candidate ${t.id} vs baseline`), t.baseline);
        const stage = s.activeTrials.includes(t.id) ? l("ضد المعتمد", "vs champion") : l("بانتظار التحقق", "queued");
        return score(`#${t.id} · ${stage} · ${l("الأصل", "Baseline")} ${t.baseline.wins}%`, t.validation);
    }).join("");
    element("history").innerHTML = `<p>${l("الترقية تتطلب ٦٠ فوزًا في كل مرحلة. فوز المعتمد ضد الأصل عند الترقية","Promotion requires 60 wins in each stage. Champion vs baseline at promotion")} ${p.championBaselineWins == null ? "—" : p.championBaselineWins+"%"}</p>`
        + [...p.history].reverse().map(h=>`<div><b>#${h.generation}${h.candidates > 1 ? ` · ${l("الأفضل","Best")} ${h.best}/${h.candidates}` : ""}</b><span>${l("الأصل","Baseline")} ${h.baselineWins}%</span><span>${l("المعتمد","Champion")} ${h.championWins == null ? "—" : h.championWins+"%"}</span><b>${h.promoted ? "✓" : "—"}</b></div>`).join("");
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
            threads:Number(c.threads.value), device:Number(c.device.value)});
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
        main.hidden = true;
        message.textContent = String(e).includes("admin:") ? l("فعّل وضع الأدمن داخل اللعبة أولًا.","Enable admin mode in game first.") : l("بانتظار الاتصال…","Waiting for connection…");
    } finally { polling = false; }
}
void refresh();
setInterval(refresh, 3000);
