/* Live rows of runs (dashboard, history). Every element with data-jobs-live is a live area of its own, with rows tr[data-job-id] that carry
   their state in data-job-status; a page may hold several areas, none touches the rows of another.
   - data-jobs-live="running" (dashboard): the area lists every run that runs or waits, so one that starts, waits or ends reloads the page (its
     figures and lists change with it). Otherwise only the rows of runs that are not finished are asked for (?ids=); a page of finished runs
     polls nothing.
   - No poll in a hidden tab or while the connection is down (window.MatBuConnection); at once when the tab or the connection is back.
   - 401: the session has ended, to the sign-in. Any other failure marks the area as not current (is-stale) until the next answer. */
(() => {
  'use strict';

  const INTERVAL = 2000;
  const TIMEOUT = 10000;
  const MIN_RELOAD_GAP = 5000;
  const loadedAt = Date.now();

  // Runs in these states do not change any more; a failed run ("Fehler") may still be resumed by its job.
  const FINAL = new Set(['Completed', 'Abgebrochen', 'Cancelled']);
  const ACTIVE = new Set(['Running', 'Queued']);
  // The words of the states, as Controls/RunUi.cs StateLabel says them.
  const STATE_LABELS = { Queued: 'Wartet', Running: 'Läuft', Completed: 'Erfolgreich', Failed: 'Fehler', Cancelled: 'Abgebrochen', Expired: 'Abgelaufen' };
  const stateLabel = state => STATE_LABELS[state] || state;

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
  const formatTimestamp = value => { const p = timeParts(value); return `${p.day}.${p.month}.${p.year.slice(-2)} ${p.hour}:${p.minute}:${p.second}`; };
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
  const pipeline = job => {
    if (!isDeduplicated(job)) return `Gelesen ${formatBytes(job.bytesRead)} · übertragen ${formatBytes(job.bytesTransferred)} · geschrieben ${formatBytes(job.bytesWritten)}`;
    if ((job.sourceObjectKind || '').toLowerCase() === 'backupversion') return `Wiederhergestellt ${formatBytes(job.bytesTransferred)}`;
    if (comparedBytes(job) === 0 && isFromProxmox(job) && (job.state === 'Running' || job.state === 'Queued')) return 'Proxmox sichert selbst, die Zahlen folgen je Gast';
    return `Verglichen ${formatBytes(comparedBytes(job))}${job.bytesRead > 0 ? ` · gelesen ${formatBytes(job.bytesRead)}` : ''} · neu gespeichert ${formatBytes(newBytes(job))}`;
  };
  const completedBytes = job => isDeduplicated(job) ? job.bytesTransferred : job.bytesWritten > 0 ? Math.min(job.bytesTransferred, job.bytesWritten) : job.bytesTransferred;
  const share = (value, total) => total > 0 ? Math.min(100, Math.max(0, Math.floor(value * 100 / total))) : 0;
  const formatRemaining = job => {
    if (job.state === 'Fehler' || job.state === 'Failed') return 'Fehlgeschlagen';
    if (job.state === 'Abgebrochen' || job.state === 'Cancelled') return 'Abgebrochen';
    if (job.state === 'Completed') return 'Fertig';
    if (!job.totalBytes) return '—';
    const completed = completedBytes(job);
    if (completed >= job.totalBytes) return 'Fertig';
    return job.speedBytesPerSecond > 0 ? formatDuration((job.totalBytes - completed) / job.speedBytesPerSecond) : '—';
  };
  // The tones of Controls/RunUi.cs: the pill of a state and the colour of its progress bar.
  const statePill = state => {
    if (state === 'Completed') return 'mat-pill--ok';
    if (state === 'Running' || state === 'Queued') return 'mat-pill--info mat-pill--busy';
    if (state === 'Geplant') return 'mat-pill--info';
    if (state === 'Fehler' || state === 'Failed') return 'mat-pill--error';
    if (state === 'Abgebrochen' || state === 'Cancelled') return 'mat-pill--warn';
    return '';
  };
  const meterTone = state => state === 'Completed' ? 'ok' : state === 'Fehler' || state === 'Failed' ? 'error' : state === 'Abgebrochen' || state === 'Cancelled' ? 'warn' : '';
  const compressionName = value => ({ Fast: 'Brotli schnell', Balanced: 'Brotli ausgewogen', Maximum: 'Brotli maximal' })[value] || 'Unkomprimiert';
  const rate = (value, total) => total > 0 ? `${number(Math.min(100, Math.max(0, value * 100 / total)), 1)}%` : '—';
  const efficiency = job => {
    if (job.method === 'Full' || job.method === 0) return `${compressionName(job.compression)} · geschätzt ${formatBytes(job.estimatedStoredBytes)} · Rate ${job.sourceBytes > 0 ? `${number(job.storedBytes * 100 / job.sourceBytes, 1)}%` : '—'}`;
    if (job.method === 'ProxmoxNative') return 'Native PBS-Deduplizierung / CBT';
    if (job.method === 'TimeMachine') return 'Time Machine';
    if (job.method === 'Deduplicated') return `Neu gespeichert ${formatBytes(job.storedBytes)} · Schon vorhanden ${formatBytes(job.reusedBytes)}`;
    if (['ForwardIncremental', 'Differential', 'ReverseIncremental'].includes(job.method)) return `Wiederverwendet ${formatBytes(job.reusedBytes)} · Effizienz ${rate(job.reusedBytes, job.sourceBytes)}`;
    return '—';
  };
  const offline = () => window.MatBuConnection !== undefined && !window.MatBuConnection.online;

  function updateRow(row, job) {
    const set = (selector, text) => { const element = row.querySelector(selector); if (element) element.textContent = text; };
    const progress = share(completedBytes(job), job.totalBytes);
    // The bar is a MatUi meter: its width is data (data-value, the property the toolkit reads), its tone follows the state.
    const bar = row.querySelector('[data-job-bar]');
    if (bar) {
      bar.dataset.value = String(progress);
      bar.style.setProperty('--mat-meter', `${progress}%`);
      const tone = meterTone(job.state);
      if (tone) bar.dataset.tone = tone; else delete bar.dataset.tone;
      bar.parentElement?.setAttribute('aria-valuenow', String(progress));
    }
    const progressText = row.querySelector('[data-job-progress]');
    if (progressText) {
      progressText.textContent = isSizeUnknown(job) ? '—' : progressText.dataset.jobProgressMode === 'compact'
        ? `${progress}%`
        : `${progress}% (${formatBytes(completedBytes(job))} / ${formatBytes(job.totalBytes)})`;
    }
    set('[data-job-speed]', formatSpeed(job.speedBytesPerSecond));
    set('[data-job-pipeline]', pipeline(job));
    set('[data-job-rates]', `Lesen ${formatSpeed(job.readSpeedBytesPerSecond)} · Schreiben ${formatSpeed(job.writeSpeedBytesPerSecond)}`);
    set('[data-job-remaining]', formatRemaining(job));
    set('[data-job-sizes]', `Quelle ${formatBytes(job.sourceBytes)} · gespeichert ${formatBytes(job.storedBytes)}`);
    set('[data-job-efficiency]', efficiency(job));
    set('[data-job-estimate]', `≈ ${formatBytes(job.estimatedStoredBytes)} gespeichert`);

    const state = row.querySelector('[data-job-pill]');
    if (state) {
      state.textContent = stateLabel(job.state);
      state.className = `mat-pill ${statePill(job.state)}`.trim();
    }
    row.dataset.jobStatus = job.state;
    const warnings = row.querySelector('[data-job-warnings]');
    if (warnings) {
      warnings.textContent = job.warningCount === 1 ? '1 Hinweis' : `${number(job.warningCount || 0, 0)} Hinweise`;
      warnings.hidden = !job.warningCount;
    }

    const phase = row.querySelector('[data-job-phase]');
    if (phase) {
      const label = ACTIVE.has(job.state) && job.phase && job.phase.trim() ? job.phase : '';
      phase.textContent = label;
      phase.hidden = !label;
      phase.classList.toggle('is-paused', label.includes('pausiert'));
    }

    for (const button of row.querySelectorAll('[data-job-cancel]')) button.hidden = !ACTIVE.has(job.state) || job.cancelRequested === true;

    const destination = row.querySelector('[data-job-destination] code');
    if (destination && job.resolvedDestination) {
      destination.textContent = job.resolvedDestination;
      destination.closest('[title]')?.setAttribute('title', job.resolvedDestination);
    }

    const updated = row.querySelector('[data-job-updated]');
    if (updated) updated.textContent = updated.dataset.jobUpdated === 'time' ? formatTime(job.updateDate) : formatTimestamp(job.updateDate);
  }

  function watch(area) {
    const runningMode = area.dataset.jobsLive === 'running';
    let busy = false;
    let leaving = false;
    let changed = false;
    const rows = () => Array.from(area.querySelectorAll('tr[data-job-id]'));

    const address = () => {
      if (runningMode) return '/api/transfer-jobs?state=Running,Queued';
      const ids = rows().filter(row => !FINAL.has(row.dataset.jobStatus)).map(row => row.dataset.jobId);
      return ids.length > 0 ? `/api/transfer-jobs?ids=${ids.map(encodeURIComponent).join(',')}` : null;
    };

    const leave = url => {
      leaving = true;
      if (url) location.href = url; else location.reload();
    };

    function apply(jobs) {
      const byId = new Map(jobs.map(job => [String(job.id), job]));
      if (runningMode) {
        const shown = rows();
        changed ||= shown.length !== byId.size || shown.some(row => byId.get(row.dataset.jobId)?.state !== row.dataset.jobStatus);
        // A run started, waits or ended: the figures, the chart and the lists of the page are no longer right.
        if (changed && Date.now() - loadedAt >= MIN_RELOAD_GAP) { leave(); return; }
      }
      for (const row of rows()) {
        const job = byId.get(row.dataset.jobId);
        if (job) updateRow(row, job);
      }
    }

    async function refresh() {
      if (busy || leaving || document.hidden || offline()) return;
      const url = address();
      if (!url) return;
      busy = true;
      const controller = new AbortController();
      const timeout = window.setTimeout(() => controller.abort(), TIMEOUT);
      try {
        const response = await fetch(url, { headers: { Accept: 'application/json' }, cache: 'no-store', credentials: 'same-origin', signal: controller.signal });
        if (response.status === 401) { leave('/Login'); return; }
        if (!response.ok) throw new Error(`HTTP ${response.status}`);
        apply(await response.json());
        area.classList.remove('is-stale');
      } catch {
        area.classList.add('is-stale');
      } finally {
        window.clearTimeout(timeout);
        busy = false;
      }
    }

    area.addEventListener('click', async event => {
      const button = event.target.closest('[data-job-cancel]');
      if (!button || !area.contains(button)) return;
      event.preventDefault();
      // The question and the answers are dialogs and toasts of the toolkit (never the browser's).
      const ok = await window.MatUi.confirm('Diese Ausführung wirklich abbrechen?', { danger: true, ok: 'Ausführung abbrechen', cancel: 'Weiterlaufen lassen' });
      if (!ok) return;
      button.disabled = true;
      try {
        const response = await fetch(`/api/transfer-jobs/${encodeURIComponent(button.dataset.jobCancel)}/cancel`, {
          method: 'POST', headers: { Accept: 'application/json' }, credentials: 'same-origin',
        });
        if (response.status === 401) { leave('/Login'); return; }
        if (!response.ok) {
          const body = await response.json().catch(() => null);
          window.MatUi.toast(body && body.message ? body.message : 'Die Ausführung konnte nicht abgebrochen werden.', { tone: 'danger' });
          button.disabled = false;
          return;
        }
        button.hidden = true;
        window.MatUi.toast('Abbruch angefordert. Die Ausführung endet, sobald der laufende Schritt anhält.', { tone: 'success' });
        refresh();
      } catch {
        window.MatUi.toast('Keine Verbindung zu MatBu. Bitte erneut versuchen, sobald die Verbindung zurück ist.', { tone: 'danger' });
        button.disabled = false;
      }
    });

    document.addEventListener('visibilitychange', () => { if (!document.hidden) refresh(); });
    document.addEventListener('matbu:online', () => refresh());
    // Without a connection the values of unfinished runs are no longer current; finished ones are.
    document.addEventListener('matbu:offline', () => { if (address()) area.classList.add('is-stale'); });
    window.setInterval(refresh, INTERVAL);
    refresh();
  }

  for (const area of document.querySelectorAll('[data-jobs-live]')) watch(area);
})();
