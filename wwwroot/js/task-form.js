/* The job form (Pages/Tasks/Edit). What a single field decides is MatUi's data-show-if (chunk size, compression, the parts of the schedule, the
   choice of contents); this script does what needs more than one field or a request:
   - who starts: only Proxmox leaves a choice (and none when MatBu cannot reach its API); data-for names what the source needs of the form
   - the method: the native Proxmox method exists only for the route Proxmox -> Proxmox Backup Server and is the method there; the hint follows the method
   - the consistency card (administrators): only for Full, its fields by the mode; a hidden field is disabled and not sent
   - the schedule: the line that says it in words, the limit of the interval by its unit, at least one weekday
   - the retry delay: shown only with more than one attempt (it is still sent, so it keeps its value)
   - the folder picker: a MatUi tree in a dialog whose folders are loaded when they open (?handler=BrowseSource). A ticked folder covers everything
     below it, so the choice is the smallest set of paths; a folder that holds a chosen one shows a dash. */
(function () {
  'use strict';

  const form = document.getElementById('task-form');
  if (!form) return;
  const byId = id => document.getElementById(id);
  const kindOf = select => (select && select.selectedOptions[0] && select.selectedOptions[0].dataset.kind) || '';
  const instanceOf = select => (select && select.selectedOptions[0] && select.selectedOptions[0].dataset.instance) || '';
  const changed = element => element.dispatchEvent(new Event('change', { bubbles: true }));

  const source = byId('source-object');
  const target = byId('target-object');
  const method = byId('backup-method');

  // ---- the method
  const methodHelp = byId('backup-method-help');
  const nativeOption = byId('proxmox-native-option');
  const helpTexts = {
    Deduplicated: 'Jede Version ist vollständig, gespeichert werden nur neue Blöcke. Verschobene oder doppelte Dateien werden nicht noch einmal übertragen.',
    ReverseIncremental: 'Aktueller Stand bleibt direkt lesbar; nur geänderte Blöcke werden übertragen.',
    ForwardIncremental: 'Jede Version speichert die Änderungen zur unmittelbar vorherigen Version.',
    Differential: 'Jede Version speichert die Änderungen seit dem letzten Full-Stand.',
    ProxmoxNative: 'Proxmox erstellt das Backup nativ und übergibt es an den konfigurierten PBS-Speicher.',
    Full: 'Jeder Lauf erzeugt ein vollständiges, optional komprimiertes Archiv.'
  };

  const dumpHelp = 'Proxmox schreibt Dump-Dateien, die MatBu dann kopiert. Dafür braucht das Object den Dump-Ordner.';

  // ---- who starts
  const startsHere = byId('starts-here');
  const startsAtSource = byId('starts-at-source');
  const methodTab = byId('task-tabs-tab-method');
  const patience = byId('warn-after-days');

  function updateStart() {
    const kind = kindOf(source);
    const toServer = kindOf(target) === 'ProxmoxBackupServer';
    const proxmox = kind === 'Proxmox';
    const mac = kind === 'Mac';
    if (startsHere && startsAtSource) {
      const reachable = source.selectedOptions[0] && source.selectedOptions[0].dataset.reachable === 'true';
      startsHere.disabled = proxmox && !reachable;
      startsAtSource.disabled = !proxmox || toServer;
      if (startsHere.disabled && !startsAtSource.disabled) startsAtSource.checked = true;
      if (startsAtSource.disabled && !startsHere.disabled) startsHere.checked = true;
    }
    const push = mac || proxmox && !!startsAtSource && startsAtSource.checked;
    const shown = { choice: proxmox && !toServer, pull: !push, push, mac, 'not-mac': !mac, proxmox };
    form.querySelectorAll('[data-for]').forEach(element => element.classList.toggle('matbu-is-off', !shown[element.dataset.for]));
    if (methodTab) methodTab.classList.toggle('matbu-is-off', push || proxmox && toServer);
    return push;
  }

  function updateRoute() {
    if (!method) return;
    const push = updateStart();
    if (push && method.value !== 'Deduplicated') {
      method.value = 'Deduplicated';
      changed(method);
    }
    const native = kindOf(source) === 'Proxmox' && kindOf(target) === 'ProxmoxBackupServer';
    if (nativeOption) {
      nativeOption.hidden = !native;
      nativeOption.disabled = !native;
    }
    const before = method.value;
    if (native) method.value = 'ProxmoxNative';
    else if (method.value === 'ProxmoxNative') method.value = 'Deduplicated';
    if (method.value !== before) changed(method);
    else updateMethod();
  }

  // ---- the consistency card (only for administrators)
  const consistency = byId('consistency-card');
  const mode = byId('consistency-mode');

  function enable(element, on) {
    element.hidden = !on;
    element.querySelectorAll('input, select, textarea').forEach(control => { control.disabled = !on; });
  }

  function updateConsistency() {
    if (!consistency || !mode || !method) return;
    const full = method.value === 'Full';
    enable(consistency, full);
    if (!full) return;
    const on = mode.value !== 'None';
    const exec = mode.value === 'DockerExec';
    consistency.querySelectorAll('[data-consistency-detail]').forEach(element => enable(element, on));
    consistency.querySelectorAll('[data-consistency-exec]').forEach(element => enable(element, exec));
  }

  function updateMethod() {
    if (methodHelp && method) methodHelp.textContent = kindOf(source) === 'Proxmox' && !['Deduplicated', 'ProxmoxNative'].includes(method.value) ? dumpHelp : helpTexts[method.value] || '';
    updateConsistency();
    updateProxmox();
  }

  // ---- Proxmox had better be where the target is; of one that MatBu does not reach nobody knows where it is
  function updateProxmox() {
    const on = !!method && method.value === 'Deduplicated' && kindOf(source) === 'Proxmox' && source.selectedOptions[0].dataset.reachable === 'true';
    const warning = byId('proxmox-route-warning');
    if (warning) warning.hidden = !on || !instanceOf(target) || instanceOf(source) === instanceOf(target);
  }

  method && method.addEventListener('change', updateMethod);
  mode && mode.addEventListener('change', updateConsistency);
  source && source.addEventListener('change', () => {
    updateRoute();
    // A Mac may be away for a few days; a number somebody has chosen stays.
    if (patience && ['2', '7'].includes(patience.value)) patience.value = kindOf(source) === 'Mac' ? '7' : '2';
  });
  target && target.addEventListener('change', updateRoute);
  [startsHere, startsAtSource].forEach(input => input && input.addEventListener('change', () => { updateRoute(); updateSchedule(); }));
  updateRoute();

  // ---- the schedule
  const kinds = [...form.querySelectorAll('input[name="ScheduleKind"]')];
  const interval = byId('ScheduleInterval');
  const unit = byId('schedule-interval-unit');
  const time = byId('schedule-time');
  const weekdays = [...form.querySelectorAll('input[type="checkbox"][name="ScheduleWeekdays"]')];
  const summary = byId('schedule-summary');

  function updateSchedule() {
    if (updateStart()) {
      if (weekdays[0]) weekdays[0].setCustomValidity('');
      if (summary) summary.textContent = kindOf(source) === 'Mac' ? 'Der Mac startet' : 'Proxmox startet';
      return;
    }
    const kind = (kinds.find(input => input.checked) || {}).value || 'Daily';
    if (interval && unit) interval.max = unit.value === 'Minutes' ? '1440' : '168';
    const days = weekdays.filter(input => input.checked).map(input => input.getAttribute('aria-label') || input.value);
    if (weekdays[0]) weekdays[0].setCustomValidity(kind === 'Weekly' && days.length === 0 ? 'Bitte mindestens einen Wochentag auswählen.' : '');
    if (!summary) return;
    if (kind === 'Interval') {
      const unitText = unit && unit.selectedOptions[0] ? unit.selectedOptions[0].textContent : 'Stunden';
      summary.textContent = `Alle ${(interval && interval.value) || '1'} ${unitText}`;
    } else if (kind === 'Weekly') {
      summary.textContent = `${days.join(', ') || 'Keine Tage'} · ${(time && time.value) || '03:00'} Uhr`;
    } else {
      summary.textContent = `Täglich · ${(time && time.value) || '02:00'} Uhr`;
    }
  }

  kinds.forEach(input => input.addEventListener('change', updateSchedule));
  unit && unit.addEventListener('change', updateSchedule);
  interval && interval.addEventListener('input', updateSchedule);
  time && time.addEventListener('input', updateSchedule);
  // 'input' comes before the check of the toolkit, which then sees the weekday as valid and clears its message
  weekdays.forEach(input => input.addEventListener('input', updateSchedule));
  updateSchedule();
  source && source.addEventListener('change', updateSchedule);
  target && target.addEventListener('change', updateSchedule);

  // ---- the retry delay
  const attempts = byId('max-retry-attempts');
  const delayField = byId('retry-delay-field');
  if (attempts && delayField) {
    const updateDelay = () => { delayField.hidden = Number(attempts.value) <= 1; };
    attempts.addEventListener('input', updateDelay);
    attempts.addEventListener('change', updateDelay);
    updateDelay();
  }

  // ---- the folder picker
  const dialog = byId('source-picker-dialog');
  const opener = byId('source-picker-open');
  const host = byId('source-tree');
  const inputs = byId('selected-source-inputs');
  if (!source || !dialog || !opener || !host || !inputs || !window.MatUi) return;

  const pickerTitle = byId('source-picker-title');
  const pickerSummary = byId('source-picker-summary');
  const objectLine = byId('source-picker-object');
  const count = byId('source-picker-count');
  const error = byId('source-picker-error');
  const errorText = byId('source-picker-error-text');
  const supported = new Set(['LocalFolder', 'Smb', 'DockerVolume', 'Proxmox']);
  const icons = {
    folder: '<svg class="mat-icon" aria-hidden="true" focusable="false"><use href="#mat-i-folder"></use></svg>' +
      '<svg class="mat-icon" aria-hidden="true" focusable="false"><use href="#mat-i-folder-open"></use></svg>',
    guest: '<svg class="mat-icon" aria-hidden="true" focusable="false"><use href="#mat-i-server"></use></svg>'
  };

  let selected = new Set([...inputs.querySelectorAll('input[name="SelectedSourcePaths"]')].map(input => input.value));
  let draft = new Set(selected);
  let tree = null;
  let opening = 0;

  const covered = path => [...draft].some(value => path === value || path.startsWith(value + '/'));
  const holdsChosen = path => [...draft].some(value => value.startsWith(path + '/'));

  function updateSummary() {
    const values = [...selected].sort((a, b) => a.localeCompare(b, 'de'));
    pickerTitle.textContent = values.length ? `${values.length} Ordner ausgewählt` : 'Gesamtes Object';
    pickerSummary.textContent = values.length ? values.join(' · ') : 'Alle Ordner und Dateien werden gesichert';
    inputs.replaceChildren(...values.map(path => {
      const input = document.createElement('input');
      input.type = 'hidden';
      input.name = 'SelectedSourcePaths';
      input.value = path;
      return input;
    }));
  }

  // the ticks of the tree follow the choice: a covered folder is ticked, one that holds a chosen folder shows a dash
  function paint() {
    if (tree) {
      tree.querySelectorAll('.mat-tree__item').forEach(item => {
        const path = item.dataset.value;
        item.setAttribute('aria-checked', covered(path) ? 'true' : holdsChosen(path) ? 'mixed' : 'false');
      });
    }
    count.textContent = draft.size ? `${draft.size} Ordner ausgewählt` : 'Keine Einschränkung';
  }

  // ticking a folder chooses it instead of what lies below it; unticking takes it out (a folder below a chosen one stays covered)
  function choose(path, on) {
    if (on) {
      for (const value of [...draft]) if (value.startsWith(path + '/')) draft.delete(value);
      draft.add(path);
    } else {
      draft.delete(path);
    }
  }

  function showError(message) {
    errorText.textContent = message;
    error.hidden = !message;
  }

  function note(text) {
    const p = document.createElement('p');
    p.className = 'mat-muted';
    p.textContent = text;
    return p;
  }

  async function load(path) {
    const response = await fetch(`?handler=BrowseSource&objectId=${encodeURIComponent(source.value)}&path=${encodeURIComponent(path)}`, { headers: { Accept: 'application/json' } });
    let payload = null;
    try { payload = await response.json(); } catch { payload = null; }
    if (!response.ok || !payload) throw new Error((payload && payload.message) || 'Ordner konnten nicht geladen werden.');
    return payload.entries || [];
  }

  // an item of the tree; names and paths go in as text, never as markup
  function item(entry, guests) {
    const li = document.createElement('li');
    li.className = 'mat-tree__item';
    li.dataset.value = entry.path;
    if (entry.hasChildren !== false) li.setAttribute('data-lazy', '');
    const row = document.createElement('div');
    row.className = 'mat-tree__row';
    const icon = document.createElement('span');
    icon.className = guests ? 'mat-tree__icon' : 'mat-tree__icon mat-tree__icon--folder';
    icon.innerHTML = guests ? icons.guest : icons.folder;
    const label = document.createElement('span');
    label.className = 'mat-tree__label';
    label.textContent = entry.name;
    row.append(icon, label);
    li.append(row);
    return li;
  }

  async function open() {
    showError('');
    if (!source.value || !supported.has(kindOf(source))) {
      tree = null;
      host.replaceChildren();
      objectLine.textContent = '';
      showError(source.value ? 'Dieser Quelltyp bietet keine Inhaltsauswahl.' : 'Bitte zuerst ein Quell-Object auswählen.');
      window.MatUi.dialog.open(dialog, opener);
      return;
    }

    const guests = kindOf(source) === 'Proxmox';
    const name = source.selectedOptions[0].textContent.trim();
    const run = ++opening;
    draft = new Set(selected);
    tree = null;
    objectLine.textContent = `Quelle: ${name}`;
    host.replaceChildren(note('Ordner werden geladen …'));
    paint();
    window.MatUi.dialog.open(dialog, opener);
    try {
      const entries = await load('');
      if (run !== opening) return;
      if (!entries.length) {
        host.replaceChildren(note('Keine Unterordner'));
        return;
      }

      const list = document.createElement('ul');
      list.className = 'mat-tree';
      list.id = 'source-tree-list';
      list.dataset.guests = guests ? 'true' : 'false';
      list.setAttribute('data-tree', '');
      list.setAttribute('data-multiple', '');
      list.setAttribute('aria-label', `Inhalte von ${name}`);
      entries.forEach(entry => list.append(item(entry, guests)));
      host.replaceChildren(list);
      window.MatUi.tree.init(list);
      tree = list;
      paint();
    } catch (reason) {
      if (run !== opening) return;
      host.replaceChildren();
      showError(reason.message);
    }
  }

  // a folder that opens for the first time asks for its children
  document.addEventListener('mat:tree-load', async event => {
    if (!tree || event.detail.tree !== tree) return;
    const parent = event.detail.item;
    const list = tree;
    try {
      const entries = await load(parent.dataset.value);
      const holder = document.createElement('ul');
      entries.forEach(entry => holder.append(item(entry, list.dataset.guests === 'true')));
      window.MatUi.tree.setChildren(parent, holder.innerHTML);
    } catch (reason) {
      window.MatUi.tree.setChildren(parent, null);
      if (list === tree) showError(reason.message);
    }
    if (list === tree) paint();
  });

  document.addEventListener('mat:tree-select', event => {
    if (!tree || event.detail.tree !== tree) return;
    choose(event.detail.item.dataset.value, event.detail.item.getAttribute('aria-checked') === 'true');
    paint();
  });

  opener.addEventListener('click', open);
  byId('source-picker-all').addEventListener('click', () => { draft.clear(); paint(); });
  byId('source-picker-apply').addEventListener('click', () => {
    selected = new Set(draft);
    updateSummary();
    window.MatUi.dialog.close(dialog);
  });
  // another source has other folders: the choice starts again
  source.addEventListener('change', () => { selected.clear(); updateSummary(); });
  updateSummary();
})();
