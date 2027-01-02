'use strict';

(() => {
  const STORAGE_KEY = 'timer-app.state.v1';
  const isWebView2 = Boolean(window.chrome && window.chrome.webview);

  const DEFAULT_STATE = () => {
    const now = Date.now();
    const defaultTaskId = 'task-default-1';
    return {
      theme: 'light',
      mode: 'stopwatch',
      period: 'month',
      soundEnabled: true,
      timerMinutes: 25,
      activeTaskId: defaultTaskId,
      tasks: [{ id: defaultTaskId, name: 'Основная задача', createdAt: now }],
      sessions: [],
      activeRun: {
        mode: 'stopwatch',
        taskId: defaultTaskId,
        status: 'idle', // idle | running | paused | done
        accumulatedMs: 0,
        startedAt: null,
        targetMs: 25 * 60 * 1000,
      },
    };
  };

  // DOM элементы
  const statusPill = document.getElementById('status-pill');
  const statusText = document.getElementById('status-text');
  const themeToggle = document.getElementById('theme-toggle');
  const miniBtn = document.getElementById('mini-btn');
  const pinBtn = document.getElementById('pin-btn');
  const winControls = document.getElementById('win-controls');
  const winMinBtn = document.getElementById('win-min-btn');
  const winCloseBtn = document.getElementById('win-close-btn');

  const miniBar = document.getElementById('mini-bar');
  const miniTaskName = document.getElementById('mini-task-name');
  const miniClock = document.getElementById('mini-clock');
  const miniStartPauseBtn = document.getElementById('mini-start-pause-btn');
  const miniPlayIcon = document.getElementById('mini-play-icon');
  const miniPauseIcon = document.getElementById('mini-pause-icon');
  const miniStopBtn = document.getElementById('mini-stop-btn');
  const miniPinBtn = document.getElementById('mini-pin-btn');
  const miniExpandBtn = document.getElementById('mini-expand-btn');
  const miniProgressTrack = document.getElementById('mini-progress-track');
  const miniProgressFill = document.getElementById('mini-progress-fill');

  const modeSwitch = document.querySelector('.mode-switch');
  const tabStopwatch = document.getElementById('tab-stopwatch');
  const tabTimer = document.getElementById('tab-timer');

  const taskPickerBtn = document.getElementById('task-picker-btn');
  const taskPickerLabel = document.getElementById('task-picker-label');
  const taskDropdownMenu = document.getElementById('task-dropdown-menu');
  const addTaskToggle = document.getElementById('add-task-toggle');
  const addTaskForm = document.getElementById('add-task-form');
  const newTaskInput = document.getElementById('new-task-input');

  const periodRangeEl = document.getElementById('period-range');
  const periodBtn = document.getElementById('period-btn');
  const periodLabel = document.getElementById('period-label');
  const periodMenu = document.getElementById('period-menu');

  const heroValue = document.getElementById('hero-value');
  const heroUnit = document.getElementById('hero-unit');
  const activeTaskName = document.getElementById('active-task-name');

  const timerConfig = document.getElementById('timer-config');
  const presetRow = document.getElementById('preset-row');
  const customMinutesInput = document.getElementById('custom-minutes');
  const timerProgress = document.getElementById('timer-progress');

  const sessionLabel = document.getElementById('session-label');
  const sessionClock = document.getElementById('session-clock');
  const startPauseBtn = document.getElementById('start-pause-btn');
  const startPauseLabel = document.getElementById('start-pause-label');
  const playIcon = document.getElementById('play-icon');
  const pauseIcon = document.getElementById('pause-icon');
  const stopBtn = document.getElementById('stop-btn');

  const doneBanner = document.getElementById('timer-done-banner');
  const doneText = document.getElementById('timer-done-text');
  const doneDismissBtn = document.getElementById('done-dismiss-btn');

  const soundBtn = document.getElementById('sound-btn');
  const soundOnIcon = document.getElementById('sound-on-icon');
  const soundOffIcon = document.getElementById('sound-off-icon');
  const shortcutsBtn = document.getElementById('shortcuts-btn');
  const shortcutsPanel = document.getElementById('shortcuts-panel');
  const historyEmpty = document.getElementById('history-empty');
  const historyList = document.getElementById('history-list');

  let state = loadState();
  let expandedTaskId = null;
  let renamingTaskId = null;
  let confirmDeleteTaskId = null;
  let isPinned = false;
  let isMiniMode = false;
  let lastTrayKey = '';
  let pipWindow = null;
  let audioCtx = null;
  let tickTimer = null;

  // Связь с нативным окном Timer.exe (WebView2)
  function postNative(payload) {
    if (isWebView2) {
      window.chrome.webview.postMessage(payload);
    }
  }

  const presetEditor = document.getElementById('preset-editor');
  const presetList = document.getElementById('preset-editor-list');
  const presetFields = document.getElementById('preset-editor-fields');
  const presetName = document.getElementById('preset-editor-name');
  const presetMinutes = document.getElementById('preset-editor-minutes');
  const presetFeedback = document.getElementById('preset-editor-feedback');
  const presetAdd = document.getElementById('preset-editor-add');
  const presetDelete = document.getElementById('preset-editor-delete');
  let presetDraft = [];
  let selectedPreset = -1;
  let presetLimit = 8;

  function editPreset(index) {
    selectedPreset = index;
    presetFields.hidden = index < 0;
    presetName.disabled = presetMinutes.disabled = index < 0;
    presetName.value = presetDraft[index]?.Name ?? '';
    presetMinutes.value = index < 0 ? '' : String(presetDraft[index].Seconds / 60);
    presetAdd.disabled = presetDraft.length >= presetLimit;
    presetDelete.disabled = index < 0;
    presetList.replaceChildren(...presetDraft.map((preset, row) => {
      const button = document.createElement('button');
      button.type = 'button';
      button.className = 'dropdown-item';
      button.setAttribute('aria-pressed', String(row === index));
      button.textContent = preset.Name + ' · ' + preset.Seconds / 60 + ' мин';
      button.addEventListener('click', () => { if (savePresetFields()) editPreset(row); });
      return button;
    }));
  }

  function savePresetFields() {
    if (selectedPreset < 0) return true;
    const name = presetName.value.trim();
    if (!name || !presetMinutes.reportValidity()) {
      if (!name) { presetFeedback.textContent = 'Укажите название пресета.'; presetName.focus(); }
      return false;
    }
    presetFeedback.textContent = '';
    presetDraft[selectedPreset] = { Name: name, Seconds: presetMinutes.valueAsNumber * 60 };
    return true;
  }

  presetAdd.addEventListener('click', () => {
    if (!savePresetFields() || presetDraft.length >= presetLimit) return;
    presetDraft.push({ Name: 'Новый пресет', Seconds: 300 });
    editPreset(presetDraft.length - 1);
    presetName.focus();
    presetName.select();
  });
  presetDelete.addEventListener('click', () => {
    if (selectedPreset < 0) return;
    presetDraft.splice(selectedPreset, 1);
    presetFeedback.textContent = '';
    editPreset(Math.min(selectedPreset, presetDraft.length - 1));
  });
  document.getElementById('preset-editor-close').addEventListener('click', () => presetEditor.close());
  document.getElementById('preset-editor-form').addEventListener('submit', event => {
    event.preventDefault();
    if (savePresetFields()) postNative({type:'savePresets', items:presetDraft});
  });

  if (isWebView2) {
    document.body.classList.add('is-desktop');
    winControls.hidden = false;
    document.getElementById('fork-presets').addEventListener('click', () => postNative({type: 'openRing'}));
    document.getElementById('fork-cards').addEventListener('click', () => postNative({type: 'openCards'}));

    window.chrome.webview.addEventListener('message', (event) => {
      const msg = event.data;
      if (!msg || typeof msg !== 'object') return;
      if (msg.type === 'init') {
        if (msg.state && typeof msg.state === 'object') {
          state = sanitizeState(msg.state);
          persistLocalOnly();
          applyTheme();
          renderAll();
        } else {
          // Первый запуск с уже существующим localStorage — синхронизируем в data.json
          saveState();
        }
        if (typeof msg.topMost === 'boolean') {
          setPinnedUi(msg.topMost);
        }
        if (typeof msg.miniMode === 'boolean') {
          setMiniModeUi(msg.miniMode);
        }
        postNative({ type: 'theme', theme: state.theme });
        syncTrayStatus();
      } else if (msg.type === 'presetEditor') {
        presetDraft = msg.items;
        presetLimit = msg.limit;
        editPreset(presetDraft.length ? 0 : -1);
        presetFeedback.textContent = msg.warning || '';
        if (!presetEditor.open) presetEditor.showModal();
      } else if (msg.type === 'presetSaved') {
        presetEditor.close();
      } else if (msg.type === 'presetError') {
        presetFeedback.textContent = msg.message;
      } else if (msg.type === 'forkPreset') {
        if (state.activeRun.status === 'running' || state.activeRun.status === 'paused') {
          postNative({type: 'presetBusy'});
          return;
        }
        if (!Number.isInteger(msg.minutes) || msg.minutes < 1 || msg.minutes > 240) return;
        switchMode('timer');
        setTimerMinutes(msg.minutes);
        startOrPause();
        postNative({type: 'presetStarted'});
      } else if (msg.type === 'forkTaskControl') {
        if (state.activeRun.taskId === msg.id && state.activeRun.status === msg.status &&
            (state.activeRun.startedAt || 0) === msg.started &&
            state.activeRun.accumulatedMs === msg.accumulated &&
            ['running', 'paused'].includes(state.activeRun.status)) {
          if (msg.stop) stopAndSave();
          else startOrPause();
        }
        postNative({type: 'taskControlDone'});
      } else if (msg.type === 'topMostChanged') {
        setPinnedUi(Boolean(msg.value));
      } else if (msg.type === 'windowState') {
        if (typeof msg.topMost === 'boolean') setPinnedUi(msg.topMost);
        if (typeof msg.miniMode === 'boolean') setMiniModeUi(msg.miniMode);
      } else if (msg.type === 'command') {
        if (msg.action === 'startPause') {
          startOrPause();
        } else if (msg.action === 'stop' && !stopBtn.disabled) {
          stopAndSave();
        }
      }
    });
  }

  function generateId() {
    if (typeof crypto !== 'undefined' && typeof crypto.randomUUID === 'function') {
      return crypto.randomUUID();
    }
    return `id-${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 8)}`;
  }

  function sanitizeState(raw) {
    const fallback = DEFAULT_STATE();
    if (!raw || typeof raw !== 'object') return fallback;

    const tasks = Array.isArray(raw.tasks)
      ? raw.tasks.filter((t) => t && typeof t.id === 'string' && typeof t.name === 'string' && t.name.trim())
      : fallback.tasks;

    const sessions = Array.isArray(raw.sessions)
      ? raw.sessions.filter(
          (s) =>
            s &&
            typeof s.id === 'string' &&
            typeof s.taskId === 'string' &&
            typeof s.durationMs === 'number' &&
            Number.isFinite(s.durationMs) &&
            s.durationMs > 0
        )
      : [];

    const activeTaskId =
      tasks.some((t) => t.id === raw.activeTaskId)
        ? raw.activeTaskId
        : tasks[0]?.id || null;

    const timerMinutes =
      typeof raw.timerMinutes === 'number' && raw.timerMinutes >= 1 && raw.timerMinutes <= 240
        ? Math.round(raw.timerMinutes)
        : 25;

    const mode = raw.mode === 'timer' ? 'timer' : 'stopwatch';
    const period = ['today', 'week', 'month', 'all'].includes(raw.period) ? raw.period : 'month';
    const theme = raw.theme === 'dark' ? 'dark' : 'light';

    const rawRun = raw.activeRun && typeof raw.activeRun === 'object' ? raw.activeRun : {};
    const runStatus = ['idle', 'running', 'paused', 'done'].includes(rawRun.status)
      ? rawRun.status
      : 'idle';

    return {
      theme,
      mode,
      period,
      soundEnabled: raw.soundEnabled !== false,
      timerMinutes,
      activeTaskId,
      tasks,
      sessions,
      activeRun: {
        mode: rawRun.mode === 'timer' ? 'timer' : mode,
        taskId: tasks.some((t) => t.id === rawRun.taskId) ? rawRun.taskId : activeTaskId,
        status: runStatus,
        accumulatedMs:
          typeof rawRun.accumulatedMs === 'number' && Number.isFinite(rawRun.accumulatedMs) && rawRun.accumulatedMs >= 0
            ? rawRun.accumulatedMs
            : 0,
        startedAt:
          runStatus === 'running' && typeof rawRun.startedAt === 'number'
            ? rawRun.startedAt
            : null,
        targetMs:
          typeof rawRun.targetMs === 'number' && rawRun.targetMs >= 60_000
            ? rawRun.targetMs
            : timerMinutes * 60 * 1000,
      },
    };
  }

  function loadState() {
    try {
      const raw = localStorage.getItem(STORAGE_KEY);
      if (!raw) return DEFAULT_STATE();
      return sanitizeState(JSON.parse(raw));
    } catch {
      return DEFAULT_STATE();
    }
  }

  function persistLocalOnly() {
    try {
      localStorage.setItem(STORAGE_KEY, JSON.stringify(state));
    } catch {
      // Игнорируем ошибку квоты
    }
  }

  function saveState() {
    persistLocalOnly();
    postNative({ type: 'saveState', state });
  }

  // Форматирование времени и дат
  function pad2(n) {
    return String(n).padStart(2, '0');
  }

  function formatHms(ms) {
    const totalSec = Math.max(0, Math.floor(ms / 1000));
    const h = Math.floor(totalSec / 3600);
    const m = Math.floor((totalSec % 3600) / 60);
    const s = totalSec % 60;
    return `${pad2(h)}:${pad2(m)}:${pad2(s)}`;
  }

  function formatTimerClock(ms) {
    const totalSec = Math.max(0, Math.ceil(ms / 1000));
    const h = Math.floor(totalSec / 3600);
    const m = Math.floor((totalSec % 3600) / 60);
    const s = totalSec % 60;
    return h > 0 ? `${pad2(h)}:${pad2(m)}:${pad2(s)}` : `${pad2(m)}:${pad2(s)}`;
  }

  function pluralize(n, forms) {
    const abs = Math.abs(Math.floor(n));
    const mod10 = abs % 10;
    const mod100 = abs % 100;
    if (mod10 === 1 && mod100 !== 11) return forms[0];
    if (mod10 >= 2 && mod10 <= 4 && (mod100 < 12 || mod100 > 14)) return forms[1];
    return forms[2];
  }

  function formatHeroMetric(ms) {
    const totalMin = Math.floor(ms / 60000);
    if (totalMin >= 60) {
      const hours = Math.floor(totalMin / 60);
      return { value: String(hours), unit: pluralize(hours, ['час', 'часа', 'часов']) };
    }
    return { value: String(totalMin), unit: pluralize(totalMin, ['минута', 'минуты', 'минут']) };
  }

  function formatShortDate(date) {
    return `${pad2(date.getDate())}.${pad2(date.getMonth() + 1)}.${String(date.getFullYear()).slice(-2)}`;
  }

  function formatSessionDate(ts) {
    const d = new Date(ts);
    return `${pad2(d.getDate())}.${pad2(d.getMonth() + 1)} ${pad2(d.getHours())}:${pad2(d.getMinutes())}`;
  }

  function getPeriodBounds(period) {
    const now = new Date();
    const end = now.getTime();
    if (period === 'today') {
      const start = new Date(now.getFullYear(), now.getMonth(), now.getDate());
      return { startMs: start.getTime(), label: 'Сегодня', rangeText: `Сегодня, ${formatShortDate(now)}` };
    }
    if (period === 'week') {
      const start = new Date(now);
      start.setDate(start.getDate() - 6);
      start.setHours(0, 0, 0, 0);
      return { startMs: start.getTime(), label: 'Неделя', rangeText: `${formatShortDate(start)} – ${formatShortDate(now)}` };
    }
    if (period === 'month') {
      const start = new Date(now);
      start.setMonth(start.getMonth() - 1);
      start.setHours(0, 0, 0, 0);
      return { startMs: start.getTime(), label: 'Месяц', rangeText: `${formatShortDate(start)} – ${formatShortDate(now)}` };
    }
    return { startMs: 0, label: 'Всё время', rangeText: `За всё время · до ${formatShortDate(now)}`, endMs: end };
  }

  // Расчёт текущей сессии
  function getRunElapsedMs(now = Date.now()) {
    const run = state.activeRun;
    if (run.status === 'running' && run.startedAt) {
      return run.accumulatedMs + Math.max(0, now - run.startedAt);
    }
    return run.accumulatedMs;
  }

  function getTaskTotalMs(taskId, startMs) {
    let total = 0;
    for (const s of state.sessions) {
      if (s.taskId === taskId && (s.endedAt || s.startedAt) >= startMs) {
        total += s.durationMs;
      }
    }
    // Добавляем живое время текущей незавершённой сессии этой задачи
    if (
      state.activeRun.taskId === taskId &&
      (state.activeRun.status === 'running' || state.activeRun.status === 'paused')
    ) {
      const elapsed = getRunElapsedMs();
      total += state.activeRun.mode === 'timer'
        ? Math.min(elapsed, state.activeRun.targetMs)
        : elapsed;
    }
    return total;
  }

  // Мягкий встроенный звук (Web Audio API)
  function playSoftChime() {
    if (!state.soundEnabled) return;
    try {
      const AudioCtx = window.AudioContext || window.webkitAudioContext;
      if (!AudioCtx) return;
      if (!audioCtx) audioCtx = new AudioCtx();
      if (audioCtx.state === 'suspended') {
        audioCtx.resume().catch(() => {});
      }

      const now = audioCtx.currentTime;
      const notes = [523.25, 659.25, 783.99]; // C5 - E5 - G5 (мягкое трезвучие)
      notes.forEach((freq, idx) => {
        const osc = audioCtx.createOscillator();
        const gain = audioCtx.createGain();
        osc.type = 'sine';
        osc.frequency.setValueAtTime(freq, now + idx * 0.16);

        gain.gain.setValueAtTime(0.0001, now + idx * 0.16);
        gain.gain.linearRampToValueAtTime(0.14, now + idx * 0.16 + 0.04);
        gain.gain.exponentialRampToValueAtTime(0.0001, now + idx * 0.16 + 1.15);

        osc.connect(gain);
        gain.connect(audioCtx.destination);
        osc.start(now + idx * 0.16);
        osc.stop(now + idx * 0.16 + 1.2);
      });
    } catch {
      // Без звука, если аудиоконтекст заблокирован
    }
  }

  function sendCompletionNotification(taskName, minutes) {
    const title = 'Таймер завершён';
    const body = `${taskName}: ${minutes} ${pluralize(minutes, ['минута', 'минуты', 'минут'])} записано в историю.`;

    if (isWebView2) {
      postNative({ type: 'notify', title, body });
      return;
    }

    if ('Notification' in window) {
      if (Notification.permission === 'granted') {
        new Notification(title, { body });
      } else if (Notification.permission !== 'denied') {
        Notification.requestPermission().then((perm) => {
          if (perm === 'granted') new Notification(title, { body });
        }).catch(() => {});
      }
    }
  }

  // Управление таймером / секундомером
  function ensureActiveTask() {
    if (state.activeTaskId && state.tasks.some((t) => t.id === state.activeTaskId)) {
      return state.tasks.find((t) => t.id === state.activeTaskId);
    }
    const task = { id: generateId(), name: 'Новая задача', createdAt: Date.now() };
    state.tasks.unshift(task);
    state.activeTaskId = task.id;
    return task;
  }

  function startOrPause() {
    const run = state.activeRun;

    // Разблокируем Web Audio на жесте пользователя
    if (state.soundEnabled && !audioCtx) {
      const AudioCtx = window.AudioContext || window.webkitAudioContext;
      if (AudioCtx) {
        try { audioCtx = new AudioCtx(); } catch {}
      }
    }
    if (!isWebView2 && 'Notification' in window && Notification.permission === 'default') {
      Notification.requestPermission().catch(() => {});
    }

    if (run.status === 'running') {
      run.accumulatedMs = getRunElapsedMs();
      run.startedAt = null;
      run.status = 'paused';
      saveState();
      renderAll();
      return;
    }

    const task = ensureActiveTask();
    doneBanner.hidden = true;

    if (run.status === 'idle' || run.status === 'done') {
      run.mode = state.mode;
      run.taskId = task.id;
      run.accumulatedMs = 0;
      run.targetMs = state.timerMinutes * 60 * 1000;
    }

    run.startedAt = Date.now();
    run.status = 'running';
    saveState();
    renderAll();
  }

  function stopAndSave() {
    const run = state.activeRun;
    const elapsed = getRunElapsedMs();
    const recordMs = run.mode === 'timer' ? Math.min(elapsed, run.targetMs) : elapsed;

    if (recordMs >= 1000 && run.taskId && state.tasks.some((t) => t.id === run.taskId)) {
      const now = Date.now();
      state.sessions.unshift({
        id: generateId(),
        taskId: run.taskId,
        mode: run.mode,
        startedAt: now - recordMs,
        endedAt: now,
        durationMs: recordMs,
      });
    }

    state.activeRun = {
      mode: state.mode,
      taskId: state.activeTaskId,
      status: 'idle',
      accumulatedMs: 0,
      startedAt: null,
      targetMs: state.timerMinutes * 60 * 1000,
    };
    doneBanner.hidden = true;
    saveState();
    renderAll();
  }

  function completeTimer() {
    const run = state.activeRun;
    const now = Date.now();
    const task = state.tasks.find((t) => t.id === run.taskId);
    const durationMs = run.targetMs;

    if (task) {
      state.sessions.unshift({
        id: generateId(),
        taskId: task.id,
        mode: 'timer',
        startedAt: now - durationMs,
        endedAt: now,
        durationMs,
      });
    }

    state.activeRun = {
      mode: 'timer',
      taskId: state.activeTaskId,
      status: 'done',
      accumulatedMs: 0,
      startedAt: null,
      targetMs: state.timerMinutes * 60 * 1000,
    };

    const mins = Math.round(durationMs / 60000);
    const taskLabel = task ? task.name : 'Задача';
    doneText.textContent = `Таймер (${mins} мин) завершён — записано в «${taskLabel}».`;
    doneBanner.hidden = false;

    saveState();
    renderAll();
    playSoftChime();
    sendCompletionNotification(taskLabel, mins);
  }

  function switchMode(newMode) {
    if (state.mode === newMode) return;
    if (state.activeRun.status === 'running' || state.activeRun.status === 'paused') {
      // Фиксируем текущую сессию перед сменой режима, чтобы не потерять время
      stopAndSave();
    }
    state.mode = newMode;
    state.activeRun.mode = newMode;
    state.activeRun.status = 'idle';
    state.activeRun.targetMs = state.timerMinutes * 60 * 1000;
    doneBanner.hidden = true;
    saveState();
    renderAll();
  }

  function selectTask(taskId) {
    if (!state.tasks.some((t) => t.id === taskId)) return;
    if (
      state.activeRun.taskId !== taskId &&
      (state.activeRun.status === 'running' || state.activeRun.status === 'paused')
    ) {
      stopAndSave();
    }
    state.activeTaskId = taskId;
    state.activeRun.taskId = taskId;
    saveState();
    renderAll();
  }

  function setTimerMinutes(minutes) {
    const clamped = Math.max(1, Math.min(240, Math.round(minutes)));
    state.timerMinutes = clamped;
    if (state.activeRun.status === 'idle' || state.activeRun.status === 'done') {
      state.activeRun.targetMs = clamped * 60 * 1000;
    }
    saveState();
    renderAll();
  }

  // Тема
  function applyTheme() {
    document.documentElement.setAttribute('data-theme', state.theme);
    themeToggle.setAttribute('aria-checked', String(state.theme === 'dark'));
    postNative({ type: 'theme', theme: state.theme });
  }

  function toggleTheme() {
    state.theme = state.theme === 'dark' ? 'light' : 'dark';
    applyTheme();
    saveState();
    syncPipTheme();
  }

  // «Поверх всех окон» и «Мини-режим»
  function setPinnedUi(pinned) {
    isPinned = pinned;
    const title = pinned ? 'Открепить окно (P)' : 'Поверх всех окон (P)';
    for (const btn of [pinBtn, miniPinBtn]) {
      btn.setAttribute('aria-pressed', String(pinned));
      btn.classList.toggle('is-pinned', pinned);
      btn.title = title;
    }
  }

  function setMiniModeUi(mini) {
    isMiniMode = mini;
    document.body.classList.toggle('is-mini', mini);
    miniBar.hidden = !mini;
    miniBtn.setAttribute('aria-pressed', String(mini));
    miniBtn.classList.toggle('is-pinned', mini);
    closeAllMenus();
  }

  function toggleMiniMode() {
    if (isWebView2) {
      postNative({ type: 'toggleMiniMode' });
      return;
    }
    setMiniModeUi(!isMiniMode);
  }

  function computeTrayBadge(status, mode, remainingMs, elapsedMs) {
    if (status === 'idle') return '';
    if (status === 'done') return '0';
    if (mode === 'timer') {
      const remSec = Math.max(0, Math.ceil(remainingMs / 1000));
      if (remSec < 60) return String(remSec);
      const remMin = Math.ceil(remSec / 60);
      if (remMin <= 99) return String(remMin);
      return `${Math.ceil(remMin / 60)}ч`;
    }
    const elSec = Math.max(0, Math.floor(elapsedMs / 1000));
    if (elSec < 60) return String(elSec);
    const elMin = Math.floor(elSec / 60);
    if (elMin <= 99) return String(elMin);
    return `${Math.floor(elMin / 60)}ч`;
  }

  function syncTrayStatus(now = Date.now()) {
    if (!isWebView2) return;
    const run = state.activeRun;
    const status = run.status;
    const mode = status === 'idle' ? state.mode : run.mode;
    const activeTask = state.tasks.find((t) => t.id === (status === 'idle' ? state.activeTaskId : run.taskId));
    const taskName = activeTask ? activeTask.name : 'Без задачи';

    const target = status === 'running' || status === 'paused'
      ? run.targetMs
      : state.timerMinutes * 60 * 1000;
    const elapsed = status === 'running' || status === 'paused' ? getRunElapsedMs(now) : 0;
    const remaining = Math.max(0, target - elapsed);
    const progress = mode === 'timer' && target > 0 ? Math.min(1, elapsed / target) : 0;

    const clockText = mode === 'timer' ? formatTimerClock(remaining) : formatHms(elapsed);
    let tooltip = `Трекер времени • ${taskName}`;
    if (status === 'running') {
      tooltip = `${mode === 'timer' ? 'Таймер' : 'Секундомер'} ${clockText} • ${taskName}`;
    } else if (status === 'paused') {
      tooltip = `Пауза ${clockText} • ${taskName}`;
    } else if (status === 'done') {
      tooltip = `Таймер завершён • ${taskName}`;
    }

    const badge = computeTrayBadge(status, mode, remaining, elapsed);
    const progressStep = mode === 'timer' ? Math.round(progress * 36) : 0;
    const key = `${status}|${mode}|${badge}|${progressStep}|${tooltip}`;
    if (key === lastTrayKey) return;
    lastTrayKey = key;

    postNative({
      type: 'trayUpdate',
      status,
      mode,
      badge,
      progress,
      tooltip,
    });
  }

  async function togglePin() {
    if (isWebView2) {
      postNative({ type: 'toggleTopMost' });
      return;
    }
    // Фоллбэк для обычного Chromium-браузера: Document Picture-in-Picture
    if (pipWindow && !pipWindow.closed) {
      pipWindow.close();
      pipWindow = null;
      setPinnedUi(false);
      return;
    }
    if ('documentPictureInPicture' in window) {
      try {
        pipWindow = await window.documentPictureInPicture.requestWindow({ width: 300, height: 150 });
        renderPipContent();
        setPinnedUi(true);
        pipWindow.addEventListener('pagehide', () => {
          pipWindow = null;
          setPinnedUi(false);
        });
      } catch {
        setPinnedUi(false);
      }
    }
  }

  function renderPipContent() {
    if (!pipWindow || pipWindow.closed) return;
    const doc = pipWindow.document;
    doc.body.textContent = '';
    const style = doc.createElement('style');
    style.textContent = `
      body { margin:0; height:100vh; display:flex; flex-direction:column; justify-content:center; align-items:center; gap:8px;
             font-family:"Segoe UI",system-ui,sans-serif; background:${state.theme === 'dark' ? '#1e2027' : '#edeae4'};
             color:${state.theme === 'dark' ? '#eceef3' : '#252528'}; }
      .t { font-size:12px; opacity:.7; max-width:260px; overflow:hidden; text-overflow:ellipsis; white-space:nowrap; }
      .c { font-size:32px; font-weight:700; font-variant-numeric:tabular-nums; }
      .b { display:flex; gap:8px; }
      button { border:none; border-radius:999px; padding:6px 16px; font-weight:600; cursor:pointer;
               background:${state.theme === 'dark' ? '#2c303b' : '#fff'}; color:inherit; }
    `;
    doc.head.replaceChildren(style);

    const task = state.tasks.find((t) => t.id === state.activeTaskId);
    const titleEl = doc.createElement('div');
    titleEl.className = 't';
    titleEl.textContent = task ? task.name : 'Трекер времени';

    const clockEl = doc.createElement('div');
    clockEl.className = 'c';
    clockEl.id = 'pip-clock';
    clockEl.textContent = sessionClock.textContent;

    const btnRow = doc.createElement('div');
    btnRow.className = 'b';
    const toggleBtn = doc.createElement('button');
    toggleBtn.id = 'pip-toggle';
    toggleBtn.textContent = state.activeRun.status === 'running' ? 'Пауза' : 'Старт';
    toggleBtn.addEventListener('click', () => startOrPause());

    const stopPipBtn = doc.createElement('button');
    stopPipBtn.textContent = 'Стоп';
    stopPipBtn.addEventListener('click', () => stopAndSave());

    btnRow.append(toggleBtn, stopPipBtn);
    doc.body.append(titleEl, clockEl, btnRow);
  }

  function syncPipTheme() {
    if (pipWindow && !pipWindow.closed) {
      renderPipContent();
    }
  }

  function updatePipClock() {
    if (!pipWindow || pipWindow.closed) return;
    const clockEl = pipWindow.document.getElementById('pip-clock');
    const toggleBtn = pipWindow.document.getElementById('pip-toggle');
    if (clockEl) clockEl.textContent = sessionClock.textContent;
    if (toggleBtn) toggleBtn.textContent = state.activeRun.status === 'running' ? 'Пауза' : 'Старт';
  }

  // Рендеринг интерфейса
  function updateLiveClocks() {
    const run = state.activeRun;
    const now = Date.now();

    if (run.status === 'running' && run.mode === 'timer') {
      const elapsed = getRunElapsedMs(now);
      if (elapsed >= run.targetMs) {
        completeTimer();
        return;
      }
    }

    const activeTask = state.tasks.find((t) => t.id === state.activeTaskId);
    const { startMs } = getPeriodBounds(state.period);

    if (activeTask) {
      const totalMs = getTaskTotalMs(activeTask.id, startMs);
      const metric = formatHeroMetric(totalMs);
      heroValue.textContent = metric.value;
      heroUnit.textContent = metric.unit;
    } else {
      heroValue.textContent = '0';
      heroUnit.textContent = 'часов';
    }

    if (state.mode === 'timer') {
      const target = run.status === 'running' || run.status === 'paused'
        ? run.targetMs
        : state.timerMinutes * 60 * 1000;
      const elapsed = run.mode === 'timer' && (run.status === 'running' || run.status === 'paused')
        ? getRunElapsedMs(now)
        : 0;
      const remaining = Math.max(0, target - elapsed);
      const clockText = formatTimerClock(remaining);
      sessionClock.textContent = clockText;
      miniClock.textContent = clockText;
      const pct = target > 0 ? Math.min(100, (elapsed / target) * 100) : 0;
      const widthStr = `${pct.toFixed(1)}%`;
      timerProgress.style.width = widthStr;
      miniProgressFill.style.width = widthStr;
    } else {
      const elapsed = run.mode === 'stopwatch' && (run.status === 'running' || run.status === 'paused')
        ? getRunElapsedMs(now)
        : 0;
      const clockText = formatHms(elapsed);
      sessionClock.textContent = clockText;
      miniClock.textContent = clockText;
    }

    // Обновляем живое время активной задачи в списке истории
    if (activeTask && run.status === 'running') {
      const timeEl = historyList.querySelector(`[data-task-time="${CSS.escape(activeTask.id)}"]`);
      if (timeEl) {
        timeEl.textContent = formatHms(getTaskTotalMs(activeTask.id, startMs));
      }
    }

    updatePipClock();
    syncTrayStatus(now);
  }

  function renderDropdownTasks() {
    taskDropdownMenu.textContent = '';
    if (state.tasks.length === 0) {
      const empty = document.createElement('div');
      empty.className = 'dropdown-empty';
      empty.textContent = 'Нет задач';
      taskDropdownMenu.append(empty);
      return;
    }
    for (const task of state.tasks) {
      const btn = document.createElement('button');
      btn.type = 'button';
      btn.className = `dropdown-item${task.id === state.activeTaskId ? ' is-selected' : ''}`;
      btn.setAttribute('role', 'option');
      btn.setAttribute('aria-selected', String(task.id === state.activeTaskId));

      const nameSpan = document.createElement('span');
      nameSpan.textContent = task.name;
      btn.append(nameSpan);

      if (task.id === state.activeTaskId) {
        const dot = document.createElement('span');
        dot.textContent = '●';
        dot.style.fontSize = '10px';
        btn.append(dot);
      }

      btn.addEventListener('click', () => {
        selectTask(task.id);
        closeAllMenus();
      });
      taskDropdownMenu.append(btn);
    }
  }

  function renderHistory() {
    const { startMs } = getPeriodBounds(state.period);
    historyEmpty.hidden = state.tasks.length > 0;
    historyList.textContent = '';

    for (const task of state.tasks) {
      const li = document.createElement('li');
      const isExpanded = expandedTaskId === task.id;
      const isActive = state.activeTaskId === task.id;
      li.className = `history-item${isExpanded ? ' is-expanded' : ''}${isActive ? ' is-active-task' : ''}`;

      const rowBtn = document.createElement('button');
      rowBtn.type = 'button';
      rowBtn.className = 'history-row';
      rowBtn.setAttribute('aria-expanded', String(isExpanded));

      const left = document.createElement('div');
      left.className = 'history-row__left';

      const marker = document.createElement('span');
      marker.className = 'active-marker';
      marker.setAttribute('aria-hidden', 'true');

      const nameSpan = document.createElement('span');
      nameSpan.className = 'history-row__name';
      nameSpan.textContent = task.name;

      left.append(marker, nameSpan);

      const right = document.createElement('div');
      right.className = 'history-row__right';

      const timeSpan = document.createElement('span');
      timeSpan.className = 'history-row__time';
      timeSpan.dataset.taskTime = task.id;
      timeSpan.textContent = formatHms(getTaskTotalMs(task.id, startMs));

      const chevron = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
      chevron.setAttribute('viewBox', '0 0 24 24');
      chevron.setAttribute('class', 'chevron');
      chevron.setAttribute('aria-hidden', 'true');
      const path = document.createElementNS('http://www.w3.org/2000/svg', 'path');
      path.setAttribute('d', 'm6 9 6 6 6-6');
      chevron.append(path);

      right.append(timeSpan, chevron);
      rowBtn.append(left, right);

      rowBtn.addEventListener('click', () => {
        expandedTaskId = isExpanded ? null : task.id;
        renamingTaskId = null;
        confirmDeleteTaskId = null;
        renderHistory();
      });

      const details = document.createElement('div');
      details.className = 'history-details';
      details.hidden = !isExpanded;

      if (isExpanded) {
        const actionsBar = document.createElement('div');
        actionsBar.className = 'task-actions-bar';

        if (!isActive) {
          const selectBtn = document.createElement('button');
          selectBtn.type = 'button';
          selectBtn.className = 'mini-btn';
          selectBtn.textContent = 'Сделать активной';
          selectBtn.addEventListener('click', () => selectTask(task.id));
          actionsBar.append(selectBtn);
        }

        const renameBtn = document.createElement('button');
        renameBtn.type = 'button';
        renameBtn.className = 'mini-btn';
        renameBtn.textContent = renamingTaskId === task.id ? 'Отмена' : 'Переименовать';
        renameBtn.addEventListener('click', () => {
          renamingTaskId = renamingTaskId === task.id ? null : task.id;
          confirmDeleteTaskId = null;
          renderHistory();
        });
        actionsBar.append(renameBtn);

        const delBtn = document.createElement('button');
        delBtn.type = 'button';
        const isConfirm = confirmDeleteTaskId === task.id;
        delBtn.className = `mini-btn mini-btn--danger${isConfirm ? ' is-confirm' : ''}`;
        delBtn.textContent = isConfirm ? 'Точно удалить?' : 'Удалить';
        delBtn.addEventListener('click', () => {
          if (!isConfirm) {
            confirmDeleteTaskId = task.id;
            renderHistory();
            return;
          }
          deleteTask(task.id);
        });
        actionsBar.append(delBtn);

        details.append(actionsBar);

        if (renamingTaskId === task.id) {
          const renameForm = document.createElement('form');
          renameForm.className = 'rename-row';
          const input = document.createElement('input');
          input.type = 'text';
          input.maxLength = 48;
          input.value = task.name;
          input.required = true;

          const okBtn = document.createElement('button');
          okBtn.type = 'submit';
          okBtn.className = 'mini-btn';
          okBtn.textContent = 'Сохранить';

          renameForm.append(input, okBtn);
          renameForm.addEventListener('submit', (e) => {
            e.preventDefault();
            const val = input.value.trim();
            if (!val) return;
            task.name = val;
            renamingTaskId = null;
            saveState();
            renderAll();
          });
          details.append(renameForm);
          setTimeout(() => input.focus(), 0);
        }

        const taskSessions = state.sessions
          .filter((s) => s.taskId === task.id && (s.endedAt || s.startedAt) >= startMs)
          .slice(0, 8);

        if (taskSessions.length === 0) {
          const p = document.createElement('p');
          p.className = 'no-sessions';
          p.textContent = 'Сессий за выбранный период пока нет.';
          details.append(p);
        } else {
          const ul = document.createElement('ul');
          ul.className = 'sessions-sublist';
          for (const s of taskSessions) {
            const sLi = document.createElement('li');
            sLi.className = 'session-entry';

            const meta = document.createElement('div');
            meta.className = 'session-entry__meta';
            const dateSpan = document.createElement('span');
            dateSpan.textContent = formatSessionDate(s.endedAt || s.startedAt);
            const tag = document.createElement('span');
            tag.className = 'session-tag';
            tag.textContent = s.mode === 'timer' ? 'Таймер' : 'Секундомер';
            meta.append(dateSpan, tag);

            const sRight = document.createElement('div');
            sRight.className = 'session-entry__right';
            const durSpan = document.createElement('span');
            durSpan.textContent = formatHms(s.durationMs);

            const delSessionBtn = document.createElement('button');
            delSessionBtn.type = 'button';
            delSessionBtn.className = 'session-del-btn';
            delSessionBtn.title = 'Удалить запись';
            delSessionBtn.setAttribute('aria-label', 'Удалить запись сессии');
            delSessionBtn.innerHTML = '<svg viewBox="0 0 24 24"><path d="M6 6l12 12M18 6 6 18"/></svg>';
            delSessionBtn.addEventListener('click', () => {
              state.sessions = state.sessions.filter((item) => item.id !== s.id);
              saveState();
              renderAll();
            });

            sRight.append(durSpan, delSessionBtn);
            sLi.append(meta, sRight);
            ul.append(sLi);
          }
          details.append(ul);
        }
      }

      li.append(rowBtn, details);
      historyList.append(li);
    }
  }

  function deleteTask(taskId) {
    if (state.activeRun.taskId === taskId) {
      state.activeRun = {
        mode: state.mode,
        taskId: null,
        status: 'idle',
        accumulatedMs: 0,
        startedAt: null,
        targetMs: state.timerMinutes * 60 * 1000,
      };
    }
    state.tasks = state.tasks.filter((t) => t.id !== taskId);
    state.sessions = state.sessions.filter((s) => s.taskId !== taskId);
    if (state.activeTaskId === taskId) {
      state.activeTaskId = state.tasks[0]?.id || null;
      state.activeRun.taskId = state.activeTaskId;
    }
    expandedTaskId = null;
    confirmDeleteTaskId = null;
    renamingTaskId = null;
    saveState();
    renderAll();
  }

  function renderAll() {
    const run = state.activeRun;
    const isRunning = run.status === 'running';
    const isPaused = run.status === 'paused';
    miniBtn.hidden = !isRunning && !isPaused;

    // Статус в шапке и мини-режиме
    statusPill.dataset.state = run.status;
    miniBar.dataset.state = run.status;
    if (isRunning) {
      statusText.textContent = run.mode === 'timer' ? 'Таймер идёт' : 'Идёт учёт времени';
    } else if (isPaused) {
      statusText.textContent = 'На паузе';
    } else if (run.status === 'done') {
      statusText.textContent = 'Время вышло';
    } else {
      statusText.textContent = 'Учёт времени не идёт';
    }

    // Режим
    modeSwitch.dataset.mode = state.mode;
    tabStopwatch.classList.toggle('is-active', state.mode === 'stopwatch');
    tabTimer.classList.toggle('is-active', state.mode === 'timer');
    tabStopwatch.setAttribute('aria-selected', String(state.mode === 'stopwatch'));
    tabTimer.setAttribute('aria-selected', String(state.mode === 'timer'));

    timerConfig.hidden = state.mode !== 'timer';
    miniProgressTrack.hidden = state.mode !== 'timer';
    sessionLabel.textContent = state.mode === 'timer' ? 'ОСТАЛОСЬ' : 'СЕССИЯ';

    // Пресеты таймера
    const lockTimerPresets = isRunning || isPaused;
    customMinutesInput.value = String(state.timerMinutes);
    customMinutesInput.disabled = lockTimerPresets;
    presetRow.querySelectorAll('.preset-chip').forEach((chip) => {
      const m = Number(chip.dataset.minutes);
      chip.classList.toggle('is-active', m === state.timerMinutes);
      chip.disabled = lockTimerPresets;
    });

    // Активная задача и период
    const activeTask = state.tasks.find((t) => t.id === state.activeTaskId);
    const taskTitle = activeTask ? activeTask.name : 'Без задачи';
    activeTaskName.textContent = taskTitle;
    miniTaskName.textContent = taskTitle;
    taskPickerLabel.textContent = activeTask ? activeTask.name : 'Задачи';

    const { label, rangeText } = getPeriodBounds(state.period);
    periodLabel.textContent = label;
    periodRangeEl.textContent = rangeText;
    periodMenu.querySelectorAll('.dropdown-item').forEach((item) => {
      item.classList.toggle('is-selected', item.dataset.period === state.period);
    });

    // Кнопки Старт / Пауза / Стоп
    startPauseBtn.classList.toggle('is-running', isRunning);
    startPauseLabel.textContent = isRunning ? 'Пауза' : isPaused ? 'Дальше' : 'Старт';
    playIcon.toggleAttribute('hidden', isRunning);
    pauseIcon.toggleAttribute('hidden', !isRunning);
    stopBtn.disabled = !(isRunning || isPaused);

    miniStartPauseBtn.classList.toggle('is-running', isRunning);
    miniStartPauseBtn.title = isRunning ? 'Пауза (Space)' : isPaused ? 'Продолжить (Space)' : 'Старт (Space)';
    miniPlayIcon.toggleAttribute('hidden', isRunning);
    miniPauseIcon.toggleAttribute('hidden', !isRunning);
    miniStopBtn.disabled = !(isRunning || isPaused);

    // Звук
    soundBtn.setAttribute('aria-pressed', String(state.soundEnabled));
    soundOnIcon.toggleAttribute('hidden', !state.soundEnabled);
    soundOffIcon.toggleAttribute('hidden', state.soundEnabled);

    renderDropdownTasks();
    renderHistory();
    updateLiveClocks();
  }

  function closeAllMenus() {
    taskDropdownMenu.hidden = true;
    taskPickerBtn.setAttribute('aria-expanded', 'false');
    periodMenu.hidden = true;
    periodBtn.setAttribute('aria-expanded', 'false');
  }

  // Обработчики событий
  themeToggle.addEventListener('click', toggleTheme);
  miniBtn.addEventListener('click', toggleMiniMode);
  document.getElementById('fork-edit').addEventListener('click', () => postNative({type:'editPresets'}));
  pinBtn.addEventListener('click', togglePin);
  miniPinBtn.addEventListener('click', togglePin);
  miniExpandBtn.addEventListener('click', toggleMiniMode);
  miniStartPauseBtn.addEventListener('click', startOrPause);
  miniStopBtn.addEventListener('click', stopAndSave);
  winMinBtn.addEventListener('click', () => {
    winMinBtn.blur();
    postNative({ type: 'minimize' });
  });
  winCloseBtn.addEventListener('click', () => {
    saveState();
    postNative({ type: 'close' });
  });

  // Перетаскивание безрамочного окна за шапку
  document.addEventListener('mousedown', (event) => {
    if (!isWebView2 || event.button !== 0) return;
    if (!event.target.closest('[data-drag-region]')) return;
    if (event.target.closest('button, input, a, summary')) return;
    postNative({ type: 'drag' });
  });

  tabStopwatch.addEventListener('click', () => switchMode('stopwatch'));
  tabTimer.addEventListener('click', () => switchMode('timer'));

  taskPickerBtn.addEventListener('click', (event) => {
    event.stopPropagation();
    const open = taskDropdownMenu.hidden;
    closeAllMenus();
    taskDropdownMenu.hidden = !open;
    taskPickerBtn.setAttribute('aria-expanded', String(open));
  });

  periodBtn.addEventListener('click', (event) => {
    event.stopPropagation();
    const open = periodMenu.hidden;
    closeAllMenus();
    periodMenu.hidden = !open;
    periodBtn.setAttribute('aria-expanded', String(open));
  });

  periodMenu.addEventListener('click', (event) => {
    const btn = event.target.closest('[data-period]');
    if (!btn) return;
    state.period = btn.dataset.period;
    closeAllMenus();
    saveState();
    renderAll();
  });

  document.addEventListener('click', (event) => {
    if (!event.target.closest('.dropdown') && !event.target.closest('.period-wrap')) {
      closeAllMenus();
    }
  });

  addTaskToggle.addEventListener('click', () => {
    const show = addTaskForm.hidden;
    addTaskForm.hidden = !show;
    addTaskToggle.setAttribute('aria-expanded', String(show));
    if (show) {
      newTaskInput.value = '';
      newTaskInput.focus();
    }
  });

  addTaskForm.addEventListener('submit', (event) => {
    event.preventDefault();
    const name = newTaskInput.value.trim();
    if (!name) {
      newTaskInput.focus();
      return;
    }
    const task = { id: generateId(), name, createdAt: Date.now() };
    state.tasks.unshift(task);
    selectTask(task.id);
    addTaskForm.hidden = true;
    addTaskToggle.setAttribute('aria-expanded', 'false');
    newTaskInput.value = '';
  });

  presetRow.addEventListener('click', (event) => {
    const chip = event.target.closest('.preset-chip');
    if (!chip || chip.disabled) return;
    setTimerMinutes(Number(chip.dataset.minutes));
  });

  customMinutesInput.addEventListener('change', () => {
    const val = Number(customMinutesInput.value);
    if (Number.isFinite(val) && val >= 1) {
      setTimerMinutes(val);
    } else {
      customMinutesInput.value = String(state.timerMinutes);
    }
  });

  startPauseBtn.addEventListener('click', startOrPause);
  stopBtn.addEventListener('click', stopAndSave);
  doneDismissBtn.addEventListener('click', () => {
    doneBanner.hidden = true;
    if (state.activeRun.status === 'done') {
      state.activeRun.status = 'idle';
      saveState();
      renderAll();
    }
  });

  soundBtn.addEventListener('click', () => {
    state.soundEnabled = !state.soundEnabled;
    saveState();
    renderAll();
    if (state.soundEnabled) playSoftChime();
  });

  shortcutsBtn.addEventListener('click', () => {
    const open = shortcutsPanel.hidden;
    shortcutsPanel.hidden = !open;
    shortcutsBtn.setAttribute('aria-expanded', String(open));
  });

  // Горячие клавиши
  document.addEventListener('keydown', (event) => {
    if (presetEditor.open) return;
    const tag = document.activeElement?.tagName;
    if (tag === 'INPUT' || tag === 'TEXTAREA') {
      if (event.key === 'Escape') {
        addTaskForm.hidden = true;
        addTaskToggle.setAttribute('aria-expanded', 'false');
        document.activeElement.blur();
      }
      return;
    }

    if (event.code === 'Space') {
      event.preventDefault();
      startOrPause();
    } else if (event.code === 'KeyS') {
      if (!stopBtn.disabled) stopAndSave();
    } else if (event.code === 'KeyN') {
      event.preventDefault();
      addTaskForm.hidden = false;
      addTaskToggle.setAttribute('aria-expanded', 'true');
      newTaskInput.focus();
    } else if (event.code === 'Digit1') {
      switchMode('stopwatch');
    } else if (event.code === 'Digit2') {
      switchMode('timer');
    } else if (event.code === 'KeyT') {
      toggleTheme();
    } else if (event.code === 'KeyP') {
      togglePin();
    } else if (event.code === 'KeyM') {
      toggleMiniMode();
    } else if (event.key === 'Escape') {
      closeAllMenus();
    }
  });

  window.addEventListener('beforeunload', () => {
    persistLocalOnly();
  });

  // Инициализация
  applyTheme();
  renderAll();
  postNative({ type: 'ready' });

  tickTimer = setInterval(() => {
    if (state.activeRun.status === 'running') {
      updateLiveClocks();
    }
  }, 250);
})();
