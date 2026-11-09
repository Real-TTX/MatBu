/* The behaviour of the shared controls (Pages/Shared/_Tabs, _Toolbar). Every control works inside its own element, so a page may hold several. */
(function () {
  'use strict';

  // ---- tabs: <nav data-tabs="id"> with <button data-tab="key">, panels <section data-tab-panel="key" data-tabs-for="id"> ----------------
  function panelsOf(tabs) {
    return document.querySelectorAll('[data-tabs-for="' + CSS.escape(tabs.dataset.tabs) + '"][data-tab-panel]');
  }

  function show(tabs, key, focus) {
    for (const button of tabs.querySelectorAll('[data-tab]')) {
      const active = button.dataset.tab === key;
      button.classList.toggle('active', active);
      button.setAttribute('aria-selected', active ? 'true' : 'false');
      button.tabIndex = active ? 0 : -1;
      if (active && focus) button.focus();
    }
    for (const panel of panelsOf(tabs)) panel.hidden = panel.dataset.tabPanel !== key;
  }

  for (const tabs of document.querySelectorAll('[data-tabs]')) {
    const buttons = Array.from(tabs.querySelectorAll('[data-tab]'));
    if (buttons.length === 0) continue; // link tabs: plain navigation

    tabs.addEventListener('click', event => {
      const button = event.target.closest('[data-tab]');
      if (button) show(tabs, button.dataset.tab, false);
    });
    tabs.addEventListener('keydown', event => {
      const index = buttons.indexOf(document.activeElement);
      if (index < 0 || (event.key !== 'ArrowRight' && event.key !== 'ArrowLeft')) return;
      const next = buttons[(index + (event.key === 'ArrowRight' ? 1 : buttons.length - 1)) % buttons.length];
      show(tabs, next.dataset.tab, true);
      event.preventDefault();
    });

    // A field the browser or the server found invalid opens its tab, so the message is never hidden.
    const panels = Array.from(panelsOf(tabs));
    for (const panel of panels) {
      panel.addEventListener('invalid', () => show(tabs, panel.dataset.tabPanel, false), true);
    }
    const withError = panels.find(panel => panel.querySelector('.input-validation-error, .field-validation-error:not(:empty), .field-error:not(:empty)'));
    if (withError) show(tabs, withError.dataset.tabPanel, false);
  }

  // ---- toolbar: a changed filter or sort applies at once ----------------------------------------------------------------------------
  document.addEventListener('change', event => {
    const select = event.target.closest('[data-toolbar-autosubmit]');
    if (select && select.form) select.form.requestSubmit();
  });
})();
