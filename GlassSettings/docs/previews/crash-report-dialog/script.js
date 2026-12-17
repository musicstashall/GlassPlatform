"use strict";

// Product copy is localized here so the reusable preview remains independent of application resources.
const copy = {
  eyebrow: "GLASSSETTINGS / HTML-ПРЕВЬЮ",
  heading: "Разбор минидампа",
  intro: "Два варианта без журнала: только текущее действие и зелёные галочки у завершённых шагов.",
  replay: "Воспроизвести",
  dark: "Тёмная тема",
  light: "Светлая тема",
  scenarioDownload: "Загрузка символов",
  scenarioUnknown: "Размер неизвестен",
  scenarioComplete: "Готово",
  variantA: "Список этапов",
  variantADescription: "Линейная последовательность; удобно следить за ходом анализа.",
  variantB: "Компактная сетка",
  variantBDescription: "Меньше высоты; все этапы видны одновременно.",
  recommended: "Рекомендую",
  select: "Выбрать",
  selected: "Выбрано",
  title: "Отчёт о падении —",
  file: "taskhostw.exe.6336.dmp",
  close: "Закрыть",
  analyzing: "Анализ минидампа",
  elapsed: "Прошло",
  stage: "Шаг {0} из {1}",
  transfer: "Загрузка символов",
  waiting: "Ожидание ответа от сервера символов…",
  sizeUnknown: "Размер неизвестен",
  ready: "Отчёт готов",
  cancel: "Отмена",
  done: "Завершён",
  active: "Выполняется",
  pending: "Ожидает",
  skipped: "Пропущен",
  footer: "Интерактивное демо; данные не из реального анализа.",
  legendDone: "Выполнен",
  legendActive: "Текущий шаг",
  legendPending: "Ожидает",
  nativeSkip: "Пропущен: WinDbg вернул пригодный стек",
  managedSkip: "Пропущен: расширенный контекст .NET отключён",
  stages: [
    "Запуск анализатора",
    "Чтение метаданных",
    "Поиск символов",
    "Анализ WinDbg / cdb",
    "Встроенный анализ DbgHelp",
    "Проверка .NET",
    "Формирование отчёта",
    "Готово"
  ],
  operations: [
    "Запуск изолированного анализатора…",
    "Чтение метаданных дампа…",
    "Проверка кэша: GlassCompat.pdb",
    "Загрузка символов: combase.pdb",
    "Восстановление стека DbgHelp…",
    "Проверка диагностики .NET…",
    "Формирование текстового отчёта…",
    "Отчёт готов"
  ]
};

const icons = {
  check: '<svg class="marker-check" aria-hidden="true"><use href="#i-check"/></svg>',
  skip: '<svg class="marker-skip" aria-hidden="true"><use href="#i-minus"/></svg>',
  spinner: '<span class="marker-spinner" aria-hidden="true"></span>',
  close: '<svg aria-hidden="true"><use href="#i-close"/></svg>',
  clock: '<svg aria-hidden="true"><use href="#i-clock"/></svg>',
  download: '<svg aria-hidden="true"><use href="#i-download"/></svg>',
  pulse: '<svg aria-hidden="true"><use href="#i-pulse"/></svg>',
  checkPlain: '<svg aria-hidden="true"><use href="#i-check"/></svg>'
};

const stagePercents = [3, 12, 25, 47, 65, 78, 90, 100];
const stageTimes = ["00:01", "00:04", "00:09", "00:47", "00:53", "00:58", "01:04", "01:12"];
const variantNames = ["a", "b"];
const state = { scenario: "download", selected: null, theme: "dark", timer: null, playback: false, initial: true };
const elements = new Map();

function setCopy(root = document) {
  root.querySelectorAll("[data-copy]").forEach((element) => {
    const value = copy[element.dataset.copy];
    if (value) element.textContent = value;
  });
  root.querySelectorAll("[data-label]").forEach((element) => {
    const value = copy[element.dataset.label];
    if (value) { element.setAttribute("aria-label", value); element.title = value; }
  });
}

function getState(stage, index, skipped) {
  if (skipped.includes(index)) return "skipped";
  if (index < stage || stage === 7) return "done";
  return index === stage ? "active" : "pending";
}

function renderVariant(name) {
  const isA = name === "a";
  const variant = document.createElement("article");
  variant.className = "variant";
  variant.dataset.variant = name;
  variant.innerHTML = `
    <div class="variant-heading">
      <div class="variant-title"><span class="variant-letter">${name.toUpperCase()}</span><div><h2>${isA ? copy.variantA : copy.variantB}${isA ? `<span class="recommended">${copy.recommended}</span>` : ""}</h2><p>${isA ? copy.variantADescription : copy.variantBDescription}</p></div></div>
      <button type="button" class="select-variant" data-select="${name}" aria-pressed="false">${copy.select} ${name.toUpperCase()}</button>
    </div>
    <section class="dialog" aria-label="${isA ? copy.variantA : copy.variantB}">
      <header class="dialog-header"><div><h3 class="dialog-title">${copy.title}</h3><div class="dialog-filename">${copy.file}</div></div><button type="button" class="close" aria-label="${copy.close}" title="${copy.close}">${icons.close}</button></header>
      <div class="dialog-body">
        <div class="analysis-heading"><span>${copy.analyzing}</span><span class="elapsed" aria-label="${copy.elapsed}">${icons.clock}<span class="elapsed-value">00:47</span></span></div>
        <div class="progress-meta"><span class="stage-caption"></span><span class="overall"></span></div>
        <div class="overall-track" role="progressbar" aria-label="${copy.analyzing}" aria-valuemin="0" aria-valuemax="100"><div class="overall-fill"></div></div>
        <div class="operation" data-state="download"><span class="operation-icon">${icons.download}</span><div class="operation-copy" aria-live="polite" aria-atomic="true"></div><span class="transfer-value"></span></div>
        <ol class="steps" aria-label="${copy.variantA}">${copy.stages.map((label, index) => `<li class="step" data-index="${index}" data-state="pending"><span class="step-marker" aria-hidden="true"><span class="marker-number">${String(index + 1).padStart(2, "0")}</span>${icons.check}${icons.skip}${icons.spinner}</span><span class="step-label">${label}</span></li>`).join("")}</ol>
      </div>
      <footer class="dialog-footer"><button type="button" class="cancel">${copy.cancel}</button></footer>
    </section>`;
  document.querySelector("#variants").append(variant);
  elements.set(name, {
    root: variant,
    steps: [...variant.querySelectorAll(".step")],
    fill: variant.querySelector(".overall-fill"),
    track: variant.querySelector(".overall-track"),
    overall: variant.querySelector(".overall"),
    stage: variant.querySelector(".stage-caption"),
    operation: variant.querySelector(".operation"),
    operationIcon: variant.querySelector(".operation-icon"),
    operationCopy: variant.querySelector(".operation-copy"),
    transfer: variant.querySelector(".transfer-value"),
    elapsed: variant.querySelector(".elapsed-value"),
    cancel: variant.querySelector(".cancel")
  });
  variant.querySelector("[data-select]").addEventListener("click", () => selectVariant(name));
  variant.querySelector(".close").addEventListener("click", () => flash(variant));
  variant.querySelector(".cancel").addEventListener("click", () => flash(variant));
}

function selectVariant(name) {
  state.selected = name;
  for (const variant of variantNames) {
    const root = elements.get(variant).root;
    const button = root.querySelector("[data-select]");
    const selected = variant === name;
    root.classList.toggle("selected", selected);
    button.textContent = selected ? `${copy.selected} ${variant.toUpperCase()}` : `${copy.select} ${variant.toUpperCase()}`;
    button.setAttribute("aria-pressed", String(selected));
  }
  try { localStorage.setItem("glass-crash-dialog-preview", name); } catch { /* storage is optional */ }
}

function flash(variant) {
  const dialog = variant.querySelector(".dialog");
  dialog.animate([{ opacity: 1 }, { opacity: .55 }, { opacity: 1 }], { duration: 280 });
}

function operationText(stage, scenario) {
  if (scenario === "unknown" && stage === 3) return copy.waiting;
  return copy.operations[stage];
}

function operationIcon(stage, scenario) {
  if (stage === 7) return icons.checkPlain;
  if (scenario === "download" && stage === 3) return icons.download;
  return icons.pulse;
}

function operationMode(stage, scenario) {
  if (stage === 7) return "complete";
  if (scenario === "unknown" && stage === 3) return "waiting";
  if (scenario === "download" && stage === 3) return "download";
  return "working";
}

function renderState({ stage, percent, elapsed, scenario, skipped = [], transfer = null, animate = true }) {
  for (const name of variantNames) {
    const el = elements.get(name);
    el.fill.style.width = `${percent}%`;
    el.track.setAttribute("aria-valuenow", String(percent));
    el.overall.textContent = `${percent}%`;
    el.stage.textContent = copy.stage.replace("{0}", String(stage + 1)).replace("{1}", String(copy.stages.length));
    el.elapsed.textContent = elapsed;
    el.cancel.textContent = stage === 7 ? copy.close : copy.cancel;

    el.steps.forEach((row, index) => {
      const next = getState(stage, index, skipped);
      const previous = row.dataset.state;
      row.dataset.state = next;
      row.classList.remove("just-completed");
      if (animate && next === "done" && previous !== "done") {
        void row.offsetWidth;
        row.classList.add("just-completed");
      }
      row.setAttribute("aria-label", `${copy.stages[index]} — ${copy[next] || copy.pending}`);
      row.title = index === 4 && skipped.includes(index) ? copy.nativeSkip : index === 5 && skipped.includes(index) ? copy.managedSkip : "";
    });

    const text = operationText(stage, scenario);
    const mode = operationMode(stage, scenario);
    el.operation.dataset.state = mode;
    el.operationIcon.innerHTML = operationIcon(stage, scenario);
    if (el.operationCopy.textContent !== text) {
      el.operationCopy.textContent = text;
      if (text.includes("combase.pdb")) el.operationCopy.innerHTML = text.replace("combase.pdb", "<strong>combase.pdb</strong>");
      else if (text.includes("GlassCompat.pdb")) el.operationCopy.innerHTML = text.replace("GlassCompat.pdb", "<strong>GlassCompat.pdb</strong>");
      el.operationCopy.classList.remove("changing");
      if (animate) { void el.operationCopy.offsetWidth; el.operationCopy.classList.add("changing"); }
    }
    el.operationCopy.title = text;
    if (transfer && transfer.percent !== null) {
      el.transfer.classList.remove("indeterminate");
      el.transfer.innerHTML = `<span>${transfer.percent}%</span><span class="mini-track" aria-hidden="true"><i class="mini-fill" style="width:${transfer.percent}%"></i></span><small>${transfer.bytes}</small>`;
      el.transfer.setAttribute("aria-label", `${transfer.percent}%, ${transfer.bytes}`);
    } else if (mode === "waiting") {
      el.transfer.classList.add("indeterminate");
      el.transfer.innerHTML = `<span>—</span><span class="mini-track" aria-hidden="true"><i class="mini-fill"></i></span><small>${copy.sizeUnknown}</small>`;
      el.transfer.setAttribute("aria-label", copy.sizeUnknown);
    } else {
      el.transfer.classList.remove("indeterminate");
      el.transfer.textContent = "";
      el.transfer.removeAttribute("aria-label");
    }
  }
}

function scenarioState(scenario, animate = true) {
  if (scenario === "download") return renderState({ stage: 3, percent: 47, elapsed: "00:47", scenario, transfer: { percent: 42, bytes: "1,2 / 2,8 МиБ" }, animate });
  if (scenario === "unknown") return renderState({ stage: 3, percent: 47, elapsed: "00:47", scenario, animate });
  return renderState({ stage: 7, percent: 100, elapsed: "01:12", scenario, skipped: [4, 5], animate });
}

function stopPlayback() {
  if (state.timer) { clearInterval(state.timer); state.timer = null; }
  state.playback = false;
}

function setScenario(scenario, animate = true) {
  stopPlayback();
  state.scenario = scenario;
  document.querySelectorAll("[data-scenario]").forEach((button) => {
    const active = button.dataset.scenario === scenario;
    button.classList.toggle("active", active);
    button.setAttribute("aria-pressed", String(active));
  });
  scenarioState(scenario, animate);
}

function replay() {
  stopPlayback();
  state.playback = true;
  document.querySelectorAll("[data-scenario]").forEach((button) => { button.classList.remove("active"); button.setAttribute("aria-pressed", "false"); });
  let stage = 0;
  let transferPercent = 0;
  const tick = () => {
    const transfer = stage === 3 ? { percent: transferPercent, bytes: `${(transferPercent * 2.8 / 100).toFixed(1).replace(".", ",")} / 2,8 МиБ` } : null;
    renderState({ stage, percent: stagePercents[stage], elapsed: stageTimes[stage], scenario: stage === 3 ? "download" : "playback", transfer, animate: true });
    if (stage === 3 && transferPercent < 100) { transferPercent += 25; return; }
    if (stage === 7) { stopPlayback(); return; }
    stage += 1;
  };
  tick();
  state.timer = setInterval(tick, 760);
}

function setTheme(theme) {
  state.theme = theme;
  document.body.dataset.theme = theme;
  document.querySelectorAll("[data-theme-choice]").forEach((button) => button.setAttribute("aria-pressed", String(button.dataset.themeChoice === theme)));
}

setCopy();
document.title = `GlassSettings — ${copy.heading}`;
variantNames.forEach(renderVariant);
document.querySelectorAll("[data-scenario]").forEach((button) => button.addEventListener("click", () => setScenario(button.dataset.scenario)));
document.querySelectorAll("[data-theme-choice]").forEach((button) => button.addEventListener("click", () => setTheme(button.dataset.themeChoice)));
document.querySelector("#replay").addEventListener("click", replay);
let selected = "a";
try { const saved = localStorage.getItem("glass-crash-dialog-preview"); if (variantNames.includes(saved)) selected = saved; } catch { /* storage is optional */ }
selectVariant(selected);
setScenario("download", false);
state.initial = false;
