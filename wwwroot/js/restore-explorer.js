/* The restore explorer (Pages/Restore/Explorer). The toolkit marks the chosen rows and works the check for all (data-selectable on the list);
   this script adds what only a restore has: the path the restore writes to (target and subfolder), the number of chosen entries and the
   restore button (the primary one of the bar under the list), which waits until something is chosen and is not sent twice. */
(() => {
  'use strict';

  for (const form of document.querySelectorAll('[data-restore-form]')) {
    const target = form.querySelector('[data-restore-target]');
    const folder = form.querySelector('[data-restore-folder]');
    const preview = form.querySelector('[data-restore-preview]');
    const count = form.querySelector('[data-selection-count]');
    const submit = form.querySelector('.mat-actions .mat-btn--primary[type="submit"]');
    const all = form.querySelector('[data-restore-all]');
    const selections = Array.from(form.querySelectorAll('input[data-select-row]'));

    const updatePreview = () => {
      if (!target || !folder || !preview) return;
      const option = target.selectedOptions[0];
      const location = option?.dataset.location || '';
      const instance = option?.dataset.instance || '';
      const separator = option?.dataset.kind === 'DockerVolume' ? ':/' : (location.includes('\\') ? '\\' : '/');
      preview.textContent = `${instance} · ${location.replace(/[\\/]+$/, '')}${separator}${folder.value.trim()}`;
    };

    const updateSelection = () => {
      const selected = selections.filter(item => item.checked).length;
      const nothing = selected === 0 && !all?.checked;
      if (count) count.textContent = all?.checked ? 'ganze Version' : `${selected} ausgewählt`;
      if (submit) {
        submit.disabled = nothing;
        if (nothing) submit.setAttribute('data-tip', 'Zuerst Dateien oder Ordner auswählen');
        else submit.removeAttribute('data-tip');
      }
    };

    // The toolkit's listener on the document has ticked the rows already when this one runs (it was added first).
    document.addEventListener('change', event => {
      if (form.contains(event.target) && event.target.matches('input[data-select-row], input[data-select-all], input[data-restore-all]')) updateSelection();
    });
    target?.addEventListener('change', updatePreview);
    folder?.addEventListener('input', updatePreview);

    // A restore runs until it is done: the button says so and is not sent twice.
    form.addEventListener('submit', event => {
      if (event.defaultPrevented || !submit || event.submitter !== submit) return;
      submit.disabled = true;
      submit.classList.add('is-loading');
      submit.lastElementChild.textContent = 'Wird wiederhergestellt …';
    });

    updatePreview();
    updateSelection();
  }
})();
