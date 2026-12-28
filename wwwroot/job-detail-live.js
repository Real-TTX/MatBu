/* The live run page (Pages/Jobs/Details). Every [data-job-detail] root follows its own run (data-job-id) and touches only what is inside it.
   - Polls every second while the run is active, every 15 s while it waits for a resume (Fehler), not at all once it is finished.
   - A run that ends or resumes changes more than the live values (destination, checksum, figures, actions): the page loads again, so
     nothing on it is older than the run. The open tab is kept in the address (#log).
   - No poll in a hidden tab or while the connection is down (window.MatBuConnection); at once when the tab or the connection is back.
   - 401: the session has ended, to the sign-in. Any other failure marks the live values as not current (is-stale) until the next answer. */
(() => {
  'use strict';

  const FAST = 1000;
  const SLOW = 15000;
  const TIMEOUT = 10000;
  const FINAL = new Set(['Completed', 'Abgebrochen', 'Cancelled']);
  const ACTIVE = new Set(['Running', 'Queued']);
  // The words of the states, as Controls/RunUi.cs StateLabel and StepLabel say them.
  const STATE_LABELS = { Queued: 'Wartet', Running: 'Läuft', Completed: 'Erfolgreich', Failed: 'Fehler', Cancelled: 'Abgebrochen', Expired: 'Abgelaufen' };
  const STEP_LABELS = { Started: 'Gestartet', Resumed: 'Fortgesetzt', Queued: 'Wartet', Running: 'Läuft', Completed: 'Erledigt', Failed: 'Fehler', Cancelled: 'Abgebrochen', Warning: 'Warnung' };
  const stateLabel = state => STATE_LABELS[state] || state;
  const stepLabel = state => STEP_LABELS[state] || state;

  // The same numbers and words as Logic/RunFormat.cs, so a value does not change its look when the script takes it over.
  const number = (value, digits) => new Intl.NumberFormat('de-DE', { minimumFractionDigits: digits, maximumFractionDigits: digits }).format(value);
  const formatBytes = value => {
    value = value || 0;
    if (value >= 1024 ** 4) return `${number(value / 1024 ** 4, 2)} TiB`;
    if (value >= 1024 ** 3) return `${number(value / 1024 ** 3, 2)} GiB`;
    if (value >= 1024 ** 2) return `${number(value / 1024 ** 2, 1)} MiB`;
    if (value >= 1024) return `${number(value / 1024, 1)} KiB`;
    return `${Math.max(0, value)} B`;
  };
  const formatSpeed = value => !value || value <= 0 ? '—' : value >= 1024 * 1024 ? `${number(value / 1024 / 1024, 1)} MB/s` : `${number(value / 1024, 1)} KB/s`;
  // A time in the zone of the settings (data-time-zone of the page), the zone the server writes its times in, not the browser's.
  const timeParts = (() => {
    const options = { year: 'numeric', month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit', second: '2-digit', hourCycle: 'h23' };
    let format;
    try { format = new Intl.DateTimeFormat('de-DE', { ...options, timeZone: document.documentElement.dataset.timeZone || undefined }); }
    catch { format = new Intl.DateTimeFormat('de-DE', options); }
    return value => Object.fromEntries(format.formatToParts(new Date(value)).map(part => [part.type, part.value]));
  })();
  const formatTime = value => { const p = timeParts(value); return `${p.hour}:${p.minute}:${p.second}`; };
  const formatDateTime = value => { const p = timeParts(value); return `${p.day}.${p.month}.${p.year} ${p.hour}:${p.minute}:${p.second}`; };
  const formatDuration = seconds => {
    if (!isFinite(seconds) || seconds <= 0) return '—';
    seconds = Math.ceil(seconds);
    const days = Math.floor(seconds / 86400); seconds %= 86400;
    const hours = Math.floor(seconds / 3600); seconds %= 3600;
    const minutes = Math.floor(seconds / 60); seconds %= 60;
    if (days > 0) return `${days}T ${hours}Std`;
    if (hours > 0) return `${hours}Std ${minutes}Min`;
    return minutes > 0 ? `${minutes}Min ${seconds}Sek` : `${seconds}Sek`;
  };
  // A deduplicated run compares the source with the target and writes only what is new there (Logic/RunFormat.cs).
  const isDeduplicated = job => job.method === 'Deduplicated';
  const isFromProxmox = job => job.sourceObjectKind === 'Proxmox';
  const comparedBytes = job => Math.max(job.bytesTransferred || 0, job.state === 'Completed' || isFromProxmox(job) ? job.sourceBytes || 0 : 0);
  // A first version is read before its size is known: no percentage then, neither 0 nor 100.
  const isSizeUnknown = job => isDeduplicated(job) && job.state === 'Running' && !job.totalBytes;
  const newBytes = job => Math.max(job.bytesWritten || 0, job.storedBytes || 0);
  const share = (value, total) => total > 0 ? Math.min(100, Math.max(0, Math.floor(value * 100 / total))) : 0;
  // The tones of Controls/RunUi.cs: the pill of a run's or a step's state and the point of a step on the timeline.
  const PILL_TONES = ['mat-pill--ok', 'mat-pill--info', 'mat-pill--busy', 'mat-pill--error', 'mat-pill--warn'];
  const statePill = state => {
    if (state === 'Completed') return 'mat-pill--ok';
    if (state === 'Running' || state === 'Queued') return 'mat-pill--info mat-pill--busy';
    if (state === 'Geplant') return 'mat-pill--info';
    if (state === 'Fehler' || state === 'Failed') return 'mat-pill--error';
    if (state === 'Abgebrochen' || state === 'Cancelled') return 'mat-pill--warn';
    return '';
  };
  const stepPill = state => {
    if (state === 'Completed') return 'mat-pill--ok';
    if (state === 'Failed') return 'mat-pill--error';
    if (state === 'Cancelled' || state === 'Warning') return 'mat-pill--warn';
    return ['Started', 'Queued', 'Resumed', 'Running'].includes(state) ? 'mat-pill--info' : '';
  };
  const stepPoint = state => state === 'Completed' ? 'mat-timeline__ok' : state === 'Failed' ? 'mat-timeline__error' : state === 'Cancelled' || state === 'Warning' ? 'mat-timeline__warn' : '';
  const offline = () => window.MatBuConnection !== undefined && !window.MatBuConnection.online;

  function element(tag, className, text) {
    const result = document.createElement(tag);
    if (className) result.className = className;
    if (text !== undefined) result.textContent = text;
    return result;
  }

  function icon(name) {
    const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
    svg.setAttribute('class', 'mat-icon');
    svg.setAttribute('aria-hidden', 'true');
    svg.setAttribute('focusable', 'false');
    const use = document.createElementNS('http://www.w3.org/2000/svg', 'use');
    use.setAttribute('href', `#mat-i-${name}`);
    svg.append(use);
    return svg;
  }

  // A step as the page renders it (a point of the MatUi timeline); every value goes in as text (messages and paths come from the backed-up data).
  function stepItem(step) {
    const item = element('li', stepPoint(step.state));
    item.id = `step-${step.id}`;
    item.dataset.stepId = step.id;
    const heading = element('div', 'matbu-step__head');
    heading.append(element('strong', '', step.stage || ''), element('span', `mat-pill ${stepPill(step.state)}`.trim(), stepLabel(step.state || '')));
    const meta = element('div', 'matbu-step__meta');
    if (step.instanceName) {
      const instance = element('span');
      instance.append(icon('server'), document.createTextNode(step.instanceName));
      meta.append(instance);
    }
    if (step.location) meta.append(element('code', 'matbu-path', step.location));
    if (step.totalBytes > 0) meta.append(element('span', 'mat-mono', `${step.bytesTransferred} / ${step.totalBytes} Bytes`));
    item.append(element('span', 'mat-timeline__time', formatDateTime(step.createDate)), heading, element('p', 'matbu-message', step.message || ''), meta);
    return item;
  }

  // The tabs of the page: #log (or #step-…, a link from the protocol) opens the protocol, and the open tab survives a reload.
  function keepTab(root) {
    const tabs = root.querySelector('[data-tabs]');
    if (!tabs) return;
    const hash = location.hash;
    if (hash === '#log' || hash.startsWith('#step-')) {
      tabs.querySelector('[data-tab="log"]')?.click();
      if (hash.startsWith('#step-')) document.getElementById(hash.slice(1))?.scrollIntoView({ block: 'center' });
    }
    tabs.addEventListener('click', event => {
      const tab = event.target.closest('[data-tab]');
      if (!tab) return;
      history.replaceState(history.state, '', tab.dataset.tab === 'log' ? '#log' : location.pathname + location.search);
    });
  }

  function follow(root) {
    const jobId = root.dataset.jobId;
    const isCross = root.dataset.jobCross === '1';
    const renderedActive = ACTIVE.has(root.dataset.jobStatus);
    let state = root.dataset.jobStatus;
    let busy = false;
    let leaving = false;
    let gone = false;
    let timer = null;

    const all = selector => root.querySelectorAll(selector);
    const set = (selector, text) => { for (const target of all(selector)) target.textContent = text; };
    // A bar is a MatUi meter: its width is data (data-value and the property the toolkit reads), its value is told to screen readers.
    const bar = (selector, percent) => {
      for (const target of all(selector)) {
        target.dataset.value = String(percent);
        target.style.setProperty('--mat-meter', `${percent}%`);
        target.parentElement?.setAttribute('aria-valuenow', String(percent));
      }
    };
    const leave = url => { leaving = true; if (url) location.href = url; else location.reload(); };

    function stage(name, value, total, speed) {
      const percent = share(value, total);
      set(`[data-stage-${name}-percent]`, `${percent}%`);
      bar(`[data-stage-${name}-bar]`, percent);
      set(`[data-stage-${name}-bytes]`, `${formatBytes(value)} / ${formatBytes(total)}`);
      set(`[data-stage-${name}-speed]`, formatSpeed(speed));
    }

    function overall(job) {
      const estimate = job.estimatedStoredBytes || job.totalBytes || 0;
      // The stage at the front drives the overall bar, each in its own unit: read counts source bytes, transfer and write stored bytes.
      let produced = 0;
      let target = estimate;
      if (isDeduplicated(job)) { produced = comparedBytes(job); target = isSizeUnknown(job) ? 0 : Math.max(produced, job.totalBytes || 0); }
      else if (job.bytesWritten > 0) { produced = job.bytesWritten; }
      else if (isCross && job.bytesTransferred > 0) { produced = job.bytesTransferred; }
      else if (job.bytesRead > 0) { produced = job.bytesRead; target = job.estimatedSourceBytes || 0; }

      const percent = job.state === 'Completed' ? 100 : share(produced, target);
      set('[data-job-overall-percent]', isSizeUnknown(job) ? '—' : `${percent}%`);
      bar('[data-job-overall-bar]', percent);
      set('[data-job-overall-bytes]', isSizeUnknown(job) ? isFromProxmox(job) ? 'Proxmox sichert selbst, die Zahlen folgen je Gast' : `${formatBytes(produced)}, der Umfang wird noch gezählt` : isDeduplicated(job) ? `${formatBytes(produced)} / ${formatBytes(target)}` : `${formatBytes(job.bytesWritten)} / ${formatBytes(estimate)}`);

      // The average of the front stage since the start ("what was written in the time that passed").
      const elapsed = (Date.now() - new Date(job.createDate).getTime()) / 1000;
      const average = elapsed > 0 ? produced / elapsed : 0;
      set('[data-job-overall-speed]', average > 0 ? `Ø ${formatSpeed(average)}` : '—');
      let remaining = '—';
      if (job.state === 'Completed') remaining = 'Fertig';
      else if (job.state === 'Abgebrochen' || job.state === 'Cancelled') remaining = 'Abgebrochen';
      else if (job.state === 'Fehler' || job.state === 'Failed') remaining = 'Fehlgeschlagen';
      else if (target > 0 && average > 0 && target > produced) remaining = `noch ${formatDuration((target - produced) / average)}`;
      set('[data-job-remaining]', remaining);
    }

    function appendSteps(steps) {
      const list = root.querySelector('[data-job-timeline]');
      if (!list) return;
      const known = new Set(Array.from(list.querySelectorAll('li[data-step-id]'), item => item.dataset.stepId));
      let added = 0;
      for (const step of steps) {
        if (known.has(String(step.id))) continue;
        list.append(stepItem(step));
        added++;
      }
      if (added > 0) {
        list.hidden = false;
        for (const empty of all('[data-timeline-empty]')) empty.hidden = true;
      }
      set('[data-step-count]', String(list.querySelectorAll('li[data-step-id]').length));
    }

    function apply(job, steps) {
      state = job.state;
      root.dataset.jobStatus = job.state;
      for (const badge of all('[data-job-state]')) {
        badge.textContent = stateLabel(job.state);
        badge.classList.remove(...PILL_TONES);
        badge.classList.add(...statePill(job.state).split(' ').filter(Boolean));
      }
      const phase = job.phase && job.phase.trim() ? job.phase : job.state;
      for (const badge of all('[data-job-phase]')) {
        badge.textContent = phase;
        badge.classList.toggle('is-paused', phase.includes('pausiert'));
      }

      // Cancel only while the run runs or waits and was not asked to stop yet (the dangerous button of the button row with the space before it, or a row button).
      const cancellable = ACTIVE.has(job.state) && job.cancelRequested !== true;
      for (const cancel of all('[data-job-actions] .mat-btn--danger, [data-job-actions] .mat-btn-row__spacer, [data-job-cancel]')) cancel.hidden = !cancellable;

      overall(job);
      if (isDeduplicated(job)) {
        stage('read', job.bytesRead, comparedBytes(job), job.readSpeedBytesPerSecond);
        stage('write', newBytes(job), comparedBytes(job), job.writeSpeedBytesPerSecond);
      } else {
        stage('read', job.bytesRead, job.estimatedSourceBytes, job.readSpeedBytesPerSecond);
        if (isCross) stage('transfer', job.bytesTransferred, job.estimatedStoredBytes, job.speedBytesPerSecond);
        stage('write', job.bytesWritten, job.estimatedStoredBytes, job.writeSpeedBytesPerSecond);
      }
      set('[data-job-updated]', formatTime(job.updateDate));
      set('[data-job-source]', formatBytes(job.sourceBytes));
      set('[data-job-stored]', formatBytes(job.storedBytes));
      set('[data-job-estimated]', formatBytes(job.estimatedStoredBytes));

      const error = job.error && job.error.trim() ? job.error : '';
      for (const panel of all('[data-job-error-panel]')) panel.hidden = !error;
      set('[data-job-error]', error);

      if (Array.isArray(steps)) appendSteps(steps);
    }

    async function refresh() {
      if (busy || leaving || gone || document.hidden || offline()) return;
      busy = true;
      const controller = new AbortController();
      const timeout = window.setTimeout(() => controller.abort(), TIMEOUT);
      try {
        const response = await fetch(`/api/transfer-jobs/${encodeURIComponent(jobId)}`, {
          headers: { Accept: 'application/json' }, cache: 'no-store', credentials: 'same-origin', signal: controller.signal,
        });
        if (response.status === 401) { leave('/Login'); return; }
        if (response.status === 404) { gone = true; root.classList.add('is-stale'); return; }
        if (!response.ok) throw new Error(`HTTP ${response.status}`);
        const payload = await response.json();
        const job = payload && payload.job;
        if (!job) throw new Error('Keine Ausführung in der Antwort.');
        if (ACTIVE.has(job.state) !== renderedActive) { leave(); return; }
        apply(job, payload.steps);
        for (const target of all('[data-job-limit]')) {
          target.hidden = !payload.limit;
          if (payload.limit) target.textContent = ` · begrenzt auf ${payload.limit} Mbit/s`;
        }
        root.classList.remove('is-stale');
      } catch {
        root.classList.add('is-stale');
      } finally {
        window.clearTimeout(timeout);
        busy = false;
      }
    }

    function schedule() {
      window.clearTimeout(timer);
      if (FINAL.has(state) || gone || leaving) return;
      timer = window.setTimeout(async () => { await refresh(); schedule(); }, ACTIVE.has(state) ? FAST : SLOW);
    }

    // A finished run does not change any more: nothing to ask for.
    const now = () => { if (!FINAL.has(state)) refresh().then(schedule); };
    document.addEventListener('visibilitychange', () => { if (!document.hidden) now(); });
    document.addEventListener('matbu:online', now);
    document.addEventListener('matbu:offline', () => { if (!FINAL.has(state)) root.classList.add('is-stale'); });
    now();
  }

  for (const root of document.querySelectorAll('[data-job-detail]')) {
    keepTab(root);
    follow(root);
  }
})();
